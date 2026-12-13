using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.X509;

namespace ZonderqOS.SystemCore.Networking
{
    public sealed class HttpDownloadOptions
    {
        public int TimeoutMs { get; set; } = 15000;
        public int MaxRedirects { get; set; } = 5;
        public long MaxBytes { get; set; } = 64L * 1024L * 1024L;
        public bool AllowInsecureHttp { get; set; } = false;
        public Func<string, string> DnsResolver { get; set; } = null;
        public X509Certificate ExtraTrustedRoot { get; set; } = null;
        public string UserAgent { get; set; } = "ZonderqOS-OTA/1.0";
        /// <summary>The Accept header (image requests name the formats they decode, e.g. WebP).</summary>
        public string Accept { get; set; } = "*/*";
        /// <summary>
        /// When set, the first request is a POST with this already URL-encoded body
        /// (application/x-www-form-urlencoded). A 301/302/303 redirect continues with
        /// GET, as browsers do; 307/308 repeat the POST.
        /// </summary>
        public string PostBody { get; set; } = null;
        /// <summary>SHA-256 of the body into HttpDownloadResult.Sha256Hex (OTA needs it; a browser does not).</summary>
        public bool ComputeSha256 { get; set; } = true;
        /// <summary>When set, the time spent in each phase is added to it (over all redirect hops).</summary>
        public HttpTimings Timings { get; set; } = null;
        /// <summary>
        /// When set and cancelled, the download stops at its next step (before a redirect,
        /// after DNS, connect, TLS and headers, and after every block of the body) and
        /// returns Error = HttpCancellation.CancelledError. A read that is waiting for
        /// data ends at the next data or at the timeout.
        /// </summary>
        public HttpCancellation Cancellation { get; set; } = null;
        /// <summary>
        /// Opt-in HTTP/1.1 persistent connections from the bounded HttpConnectionPool (browser loads). Default false:
        /// one connection per request with "Connection: close", exactly as OTA needs it. Ignored when ExtraTrustedRoot is set.
        /// </summary>
        public bool ReuseConnections { get; set; } = false;
        /// <summary>Cookie store consulted on every hop (null: no cookies are sent or kept, as for OTA).</summary>
        public IHttpCookieStore Cookies { get; set; } = null;
        /// <summary>Host of the top-level page a subresource is loaded for; null for a top-level navigation.</summary>
        public string SiteForCookies { get; set; } = null;
        /// <summary>True when this download is the page itself (navigation), false for style sheets, images...</summary>
        public bool IsTopLevelNavigation { get; set; } = false;
    }

    /// <summary>A cancel flag one thread sets and a download checks.</summary>
    public sealed class HttpCancellation
    {
        public const string CancelledError = "Cancelled.";
        private volatile bool _cancelled;
        public bool IsCancelled => _cancelled;
        public void Cancel() => _cancelled = true;

        internal void ThrowIfCancelled()
        {
            if (_cancelled)
                throw new HttpCancelledException();
        }
    }

    internal sealed class HttpCancelledException : Exception
    {
        public HttpCancelledException() : base(HttpCancellation.CancelledError) { }
    }

    /// <summary>Milliseconds spent per phase of a download, summed over redirect hops.</summary>
    public sealed class HttpTimings
    {
        public long DnsMs;
        public long ConnectMs;      // TCP connect
        public long TlsMs;          // TLS handshake
        public long WaitMs;         // request sent until the response headers are read
        public long BodyMs;         // reading the body
        public int Hops;
        public int Connects;        // TCP connections opened (a reused connection opens none)
        public int TlsHandshakes;   // TLS handshakes performed (full + resumed)
        public int TlsResumed;      // of those, abbreviated handshakes that resumed a session
        public int Reused;          // requests served on a connection from the pool
    }

    public sealed class HttpDownloadResult
    {
        public bool Success { get; set; }
        public int StatusCode { get; set; }
        public long BytesReceived { get; set; }
        public string Sha256Hex { get; set; } = string.Empty;
        public string FinalUrl { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
        /// <summary>The Content-Type header of the final response ("" when absent).</summary>
        public string ContentType { get; set; } = string.Empty;
    }

    /// <summary>
    /// Bounded, streaming HTTP/1.1 + HTTPS (BouncyCastle TLS 1.2/1.3) client
    /// designed for low-RAM Cosmos Gen3 kernels and host-side regression tests.
    /// Uses a reusable 16 KiB transfer buffer and incremental SHA-256 hashing.
    /// </summary>
    public static class HttpStreamClient
    {
        private const int MaxHeaderBytes = 32 * 1024;
        private const int TransferBufferSize = 16 * 1024;
        private const int ReaderBufferSize = 4096;

        // Single-slot reusable buffers eliminate 20 KiB of heap churn per HTTP/HTTPS request.
        private static byte[] s_pooledTransferBuffer;
        private static byte[] s_pooledReaderBuffer;

        private static byte[] RentTransferBuffer()
        {
            return Interlocked.Exchange(ref s_pooledTransferBuffer, null) ?? new byte[TransferBufferSize];
        }

        private static void ReturnTransferBuffer(byte[] buf)
        {
            if (buf != null && buf.Length == TransferBufferSize)
                Interlocked.Exchange(ref s_pooledTransferBuffer, buf);
        }

        private static byte[] RentReaderBuffer()
        {
            return Interlocked.Exchange(ref s_pooledReaderBuffer, null) ?? new byte[ReaderBufferSize];
        }

        private static void ReturnReaderBuffer(byte[] buf)
        {
            if (buf != null && buf.Length == ReaderBufferSize)
                Interlocked.Exchange(ref s_pooledReaderBuffer, buf);
        }

        public static HttpDownloadResult DownloadBytes(string url, HttpDownloadOptions options,
            out byte[] data, Action<long, long> onProgress = null)
        {
            data = null;
            HttpDownloadOptions opts = options ?? new HttpDownloadOptions();
            long maxAllowed = opts.MaxBytes > 0 ? Math.Min(opts.MaxBytes, 4L * 1024L * 1024L) : 1024L * 1024L;

            using (var ms = new MemoryStream())
            {
                HttpDownloadResult res = ExecuteGet(url, opts, maxAllowed, ms, onProgress);
                if (res.Success)
                    data = ms.ToArray();
                return res;
            }
        }

        public static HttpDownloadResult DownloadToFile(string url, string destinationPath,
            string expectedSha256Hex, HttpDownloadOptions options, Action<long, long> onProgress = null)
        {
            HttpDownloadOptions opts = options ?? new HttpDownloadOptions();
            if (string.IsNullOrWhiteSpace(destinationPath))
            {
                return new HttpDownloadResult { Success = false, Error = "Destination path is empty." };
            }

            string dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string partPath = destinationPath + ".part";
            TryDeleteFile(partPath);
            // MaxBytes <= 0 means "use the default cap" here, never unlimited:
            // a hostile or broken server must not fill the disk without bound.
            long maxAllowed = opts.MaxBytes > 0 ? opts.MaxBytes : 64L * 1024L * 1024L;

            HttpDownloadResult result;
            try
            {
                using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write))
                {
                    result = ExecuteGet(url, opts, maxAllowed, fs, onProgress);
                    fs.Flush();
                }

                if (!result.Success)
                {
                    TryDeleteFile(partPath);
                    return result;
                }

                if (!string.IsNullOrEmpty(expectedSha256Hex) &&
                    !string.Equals(result.Sha256Hex, expectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(partPath);
                    result.Success = false;
                    result.Error = "SHA-256 mismatch: expected " + expectedSha256Hex + ", got " + result.Sha256Hex + ".";
                    return result;
                }

                if (File.Exists(destinationPath))
                    File.Delete(destinationPath);
                File.Move(partPath, destinationPath);
                return result;
            }
            catch (Exception ex)
            {
                TryDeleteFile(partPath);
                return new HttpDownloadResult
                {
                    Success = false,
                    Error = "File transfer failed: " + ex.Message
                };
            }
        }

        private static HttpDownloadResult ExecuteGet(string initialUrl, HttpDownloadOptions opts,
            long maxBytes, Stream sink, Action<long, long> onProgress)
        {
            if (!OtaUrlParser.TryParse(initialUrl, opts.AllowInsecureHttp, out ParsedOtaUrl current, out string parseError))
            {
                return new HttpDownloadResult { Success = false, Error = parseError };
            }

            int maxHops = Math.Max(0, Math.Min(opts.MaxRedirects, 10));
            string postBody = opts.PostBody;
            HttpCancellation cancel = opts.Cancellation;
            if (cancel != null)
            {
                // Every body read reports progress: check the flag there too.
                Action<long, long> inner = onProgress;
                onProgress = (got, total) =>
                {
                    cancel.ThrowIfCancelled();
                    inner?.Invoke(got, total);
                };
            }

            for (int hop = 0; hop <= maxHops; hop++)
            {
                if (cancel != null && cancel.IsCancelled)
                    return new HttpDownloadResult { Success = false, Error = HttpCancellation.CancelledError };
                // Reset sink between redirect hops in case anything wrote (redirects never write body).
                HttpDownloadResult hopResult = ExecuteSingleHop(current, opts, postBody, maxBytes, sink, onProgress, hop, out string redirectLocation);
                if (hopResult.StatusCode != 307 && hopResult.StatusCode != 308)
                    postBody = null;
                hopResult.FinalUrl = current.ToString();

                if (redirectLocation != null)
                {
                    if (hop == maxHops)
                    {
                        hopResult.Success = false;
                        hopResult.Error = "Too many HTTP redirects (limit " + maxHops + ").";
                        return hopResult;
                    }

                    if (!OtaUrlParser.TryResolveRedirect(current, redirectLocation, opts.AllowInsecureHttp,
                            out ParsedOtaUrl next, out string redirErr))
                    {
                        hopResult.Success = false;
                        hopResult.Error = redirErr;
                        return hopResult;
                    }

                    current = next;
                    continue;
                }

                return hopResult;
            }

            return new HttpDownloadResult { Success = false, Error = "Redirect loop terminated." };
        }

        private static long Lap(ref long t)
        {
            long now = Stopwatch.GetTimestamp();
            long ms = (now - t) * 1000 / Stopwatch.Frequency;
            t = now;
            return ms;
        }

        /// <summary>The cookie store's view of one hop (null when no store is set).</summary>
        private static HttpRequestInfo DescribeForCookies(ParsedOtaUrl target, HttpDownloadOptions opts, bool post, int hop)
        {
            if (opts.Cookies == null)
                return null;
            string path = target.PathAndQuery ?? "/";
            int q = path.IndexOf('?');
            if (q >= 0) path = path.Substring(0, q);
            int h = path.IndexOf('#');
            if (h >= 0) path = path.Substring(0, h);
            if (path.Length == 0 || path[0] != '/') path = "/" + path;
            string host = (target.Host ?? string.Empty).ToLowerInvariant();
            return new HttpRequestInfo
            {
                Scheme = target.IsHttps ? "https" : "http",
                Host = host,
                Port = target.Port,
                Path = path,
                Method = post ? "POST" : "GET",
                IsSecure = target.IsHttps,
                SiteForCookies = string.IsNullOrEmpty(opts.SiteForCookies) ? host : opts.SiteForCookies.ToLowerInvariant(),
                IsTopLevelNavigation = opts.IsTopLevelNavigation,
                RedirectHop = hop
            };
        }

        private static string CookieHeaderLine(HttpRequestInfo info, HttpDownloadOptions opts)
        {
            if (info == null)
                return string.Empty;
            string value;
            try { value = opts.Cookies.GetCookieHeader(info); }
            catch { value = null; }
            if (string.IsNullOrEmpty(value) || value.IndexOf('\r') >= 0 || value.IndexOf('\n') >= 0)
                return string.Empty;
            return "Cookie: " + value + "\r\n";
        }

        private static HttpDownloadResult ExecuteSingleHop(ParsedOtaUrl target, HttpDownloadOptions opts,
            string postBody, long maxBytes, Stream sink, Action<long, long> onProgress, int hop, out string redirectLocation)
        {
            // A reused connection that the server already closed fails before any response byte: one transparent
            // retry on a fresh connection, for GET only (a POST may already have been processed).
            bool pooled = opts.ReuseConnections && opts.ExtraTrustedRoot == null;
            bool mayRetry = pooled && postBody == null;
            for (int attempt = 0; ; attempt++)
            {
                HttpDownloadResult r = ExecuteAttempt(target, opts, postBody, maxBytes, sink, onProgress, hop,
                    pooled, forceFresh: attempt > 0, allowStaleRetry: mayRetry && attempt == 0,
                    out redirectLocation, out bool retry);
                if (!retry)
                    return r;
                HttpConnectionPool.CountStaleRetry();
            }
        }

        private static bool HasToken(string headerValue, string token)
        {
            if (string.IsNullOrEmpty(headerValue))
                return false;
            string[] parts = headerValue.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                if (string.Equals(parts[i].Trim(), token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>Largest response body of a redirect or error that is read just to keep the connection.</summary>
        private const long MaxDrainBytes = 64 * 1024;

        /// <summary>
        /// Reads the (small) body of a redirect or error response so the connection can be reused.
        /// True only when the response ended exactly at its framing boundary with nothing left over.
        /// </summary>
        private static bool DrainForReuse(BufferedHttpReader reader, Dictionary<string, string> headers, int statusCode, byte[] buf)
        {
            if (statusCode == 204 || statusCode == 304)
                return reader.Buffered == 0;
            bool chunked = headers.TryGetValue("transfer-encoding", out string te) &&
                           te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;
            if (chunked)
            {
                return ReadChunkedBody(reader, Stream.Null, null, buf, MaxDrainBytes, null, out _, out _, out bool clean) &&
                       clean && reader.Buffered == 0;
            }
            if (headers.TryGetValue("content-length", out string clStr) &&
                long.TryParse(clStr.Trim(), out long len) && len >= 0 && len <= MaxDrainBytes)
            {
                while (len > 0)
                {
                    int read = reader.Read(buf, 0, len < buf.Length ? (int)len : buf.Length);
                    if (read <= 0)
                        return false;
                    len -= read;
                }
                return reader.Buffered == 0;
            }
            return false;
        }

        private static HttpDownloadResult ExecuteAttempt(ParsedOtaUrl target, HttpDownloadOptions opts,
            string postBody, long maxBytes, Stream sink, Action<long, long> onProgress, int hop,
            bool pooled, bool forceFresh, bool allowStaleRetry, out string redirectLocation, out bool retry)
        {
            redirectLocation = null;
            retry = false;
            HttpTimings tm = opts.Timings;
            long t0 = Stopwatch.GetTimestamp();
            if (tm != null && !forceFresh) tm.Hops++;

            int timeoutMs = Math.Max(1000, Math.Min(opts.TimeoutMs, 60000));
            HttpConnection conn = null;
            bool reused = false;
            bool reserved = false;
            string key = null;
            BufferedHttpReader reader = null;
            byte[] buf = null;
            bool reusable = false;
            long requestSentAt = 0;

            try
            {
                if (pooled)
                {
                    key = (target.IsHttps ? "https://" : "http://") + (target.Host ?? string.Empty).ToLowerInvariant() + ":" + target.Port;
                    conn = HttpConnectionPool.Acquire(key, opts.Cancellation, timeoutMs, forceFresh, out reserved);
                    reused = conn != null;
                }

                if (reused)
                {
                    HttpConnectionPool.CountReuse();
                    if (tm != null) tm.Reused++;
                    try
                    {
                        if (conn.Tcp.Client != null)
                        {
                            conn.Tcp.Client.ReceiveTimeout = timeoutMs;
                            conn.Tcp.Client.SendTimeout = timeoutMs;
                        }
                    }
                    catch { }
                    opts.Cancellation?.ThrowIfCancelled();
                }
                else
                {
                    conn = new HttpConnection { Key = key, Counted = reserved, Generation = reserved ? HttpConnectionPool.CurrentGeneration : 0 };

                    List<IPAddress> remoteIps = ResolveHosts(target.Host, opts.DnsResolver, out string dnsError);
                    if (remoteIps == null || remoteIps.Count == 0)
                        return new HttpDownloadResult { Success = false, Error = dnsError };

                    if (tm != null) tm.DnsMs += Lap(ref t0);
                    opts.Cancellation?.ThrowIfCancelled();

                    // Try every resolved address: with several A records the first one
                    // may be dead while a later one works. A single address keeps the
                    // historical two-attempt retry (transient SYN loss on weak links).
                    Exception connectError = null;
                    for (int a = 0; a < remoteIps.Count; a++)
                    {
                        try
                        {
                            conn.Tcp = ConnectWithRetry(remoteIps[a], target.Port, timeoutMs,
                                remoteIps.Count > 1 ? 1 : 2, opts.Cancellation);
                            connectError = null;
                            break;
                        }
                        catch (HttpCancelledException) { throw; }
                        catch (Exception ex) { connectError = ex; }
                        opts.Cancellation?.ThrowIfCancelled();
                    }
                    if (conn.Tcp == null)
                        throw connectError ?? new SocketException();
                    HttpConnectionPool.CountConnect();
                    if (tm != null) tm.Connects++;
                    conn.Net = conn.Tcp.GetStream();
                    if (tm != null) tm.ConnectMs += Lap(ref t0);
                    opts.Cancellation?.ThrowIfCancelled();

                    conn.Io = conn.Net;
                    if (target.IsHttps)
                    {
                        conn.Tls = ManagedTlsConnection.Connect(conn.Net, target.Host, opts.ExtraTrustedRoot, pooled);
                        conn.Io = conn.Tls.Stream;
                        HttpConnectionPool.CountTls(conn.Tls.Resumed);
                        if (tm != null) { tm.TlsHandshakes++; if (conn.Tls.Resumed) tm.TlsResumed++; }
                        if (tm != null) tm.TlsMs += Lap(ref t0);
                        opts.Cancellation?.ThrowIfCancelled();
                    }
                }
                Stream ioStream = conn.Io;

                bool post = postBody != null;
                HttpRequestInfo cookieInfo = DescribeForCookies(target, opts, post, hop);
                string requestText =
                    (post ? "POST " : "GET ") + target.PathAndQuery + " HTTP/1.1\r\n" +
                    "Host: " + target.HostHeader + "\r\n" +
                    "User-Agent: " + (string.IsNullOrEmpty(opts.UserAgent) ? "ZonderqOS-OTA/1.0" : opts.UserAgent) + "\r\n" +
                    "Accept: " + (string.IsNullOrEmpty(opts.Accept) ? "*/*" : opts.Accept) + "\r\n" +
                    "Accept-Encoding: identity\r\n" +
                    CookieHeaderLine(cookieInfo, opts) +
                    (post ? "Content-Type: application/x-www-form-urlencoded\r\nContent-Length: " +
                            Encoding.ASCII.GetByteCount(postBody) + "\r\n" : string.Empty) +
                    (pooled ? "Connection: keep-alive\r\n\r\n" : "Connection: close\r\n\r\n") +
                    (post ? postBody : string.Empty);

                byte[] requestBytes = Encoding.ASCII.GetBytes(requestText);
                requestSentAt = Stopwatch.GetTimestamp();
                HttpConnectionPool.CountRequest();
                ioStream.Write(requestBytes, 0, requestBytes.Length);
                ioStream.Flush();

                reader = new BufferedHttpReader(ioStream, RentReaderBuffer(), opts.Cancellation);
                if (!TryReadResponseHeaders(reader, out int statusCode, out Dictionary<string, string> headers,
                        out List<string> setCookies, out bool http11, out string hdrErr))
                {
                    if (reused && allowStaleRetry && reader.StreamBytes == 0 && !IsCancelled(opts) && !LooksLikeTimeout(requestSentAt, timeoutMs))
                    {
                        retry = true;
                        return null;
                    }
                    return new HttpDownloadResult { Success = false, Error = hdrErr };
                }
                if (cookieInfo != null && setCookies != null && setCookies.Count > 0)
                {
                    try { opts.Cookies.StoreResponseCookies(cookieInfo, setCookies); }
                    catch { }
                }
                if (tm != null) tm.WaitMs += Lap(ref t0);
                opts.Cancellation?.ThrowIfCancelled();

                bool isChunked = headers.TryGetValue("transfer-encoding", out string te) &&
                                 te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;
                // Only a response that frames its body exactly may leave the connection open.
                bool canKeep = pooled && http11 && statusCode >= 200 &&
                               !(headers.TryGetValue("connection", out string connHdr) && HasToken(connHdr, "close")) &&
                               !(isChunked && headers.ContainsKey("content-length"));

                if (statusCode == 301 || statusCode == 302 || statusCode == 303 ||
                    statusCode == 307 || statusCode == 308)
                {
                    if (canKeep)
                    {
                        buf = RentTransferBuffer();
                        reusable = DrainForReuse(reader, headers, statusCode, buf);
                    }
                    if (headers.TryGetValue("location", out string loc) && !string.IsNullOrWhiteSpace(loc))
                    {
                        redirectLocation = loc;
                        return new HttpDownloadResult { Success = false, StatusCode = statusCode };
                    }
                    return new HttpDownloadResult
                    {
                        Success = false,
                        StatusCode = statusCode,
                        Error = "HTTP " + statusCode + " redirect missing Location header."
                    };
                }

                if (statusCode != 200)
                {
                    if (canKeep)
                    {
                        buf = RentTransferBuffer();
                        reusable = DrainForReuse(reader, headers, statusCode, buf);
                    }
                    return new HttpDownloadResult
                    {
                        Success = false,
                        StatusCode = statusCode,
                        Error = "HTTP server returned status " + statusCode + "."
                    };
                }

                long contentLength = -1;
                if (!isChunked && headers.TryGetValue("content-length", out string clStr))
                {
                    if (!long.TryParse(clStr.Trim(), out contentLength) || contentLength < 0)
                    {
                        return new HttpDownloadResult
                        {
                            Success = false,
                            StatusCode = statusCode,
                            Error = "Invalid Content-Length header."
                        };
                    }
                    if (maxBytes > 0 && contentLength > maxBytes)
                    {
                        return new HttpDownloadResult
                        {
                            Success = false,
                            StatusCode = statusCode,
                            Error = "Remote file (" + contentLength + " bytes) exceeds maximum allowed size (" + maxBytes + " bytes)."
                        };
                    }
                }

                Sha256Digest sha = opts.ComputeSha256 ? new Sha256Digest() : null;
                buf = RentTransferBuffer();
                long totalReceived = 0;
                bool framedExactly = false;

                if (isChunked)
                {
                    if (!ReadChunkedBody(reader, sink, sha, buf, maxBytes, onProgress, out totalReceived, out string chunkErr, out bool cleanEnd))
                    {
                        return new HttpDownloadResult
                        {
                            Success = false,
                            StatusCode = statusCode,
                            BytesReceived = totalReceived,
                            Error = chunkErr
                        };
                    }
                    framedExactly = cleanEnd;
                }
                else if (contentLength >= 0)
                {
                    long remaining = contentLength;
                    while (remaining > 0)
                    {
                        int toRead = remaining < buf.Length ? (int)remaining : buf.Length;
                        int read = reader.Read(buf, 0, toRead);
                        if (read <= 0)
                        {
                            return new HttpDownloadResult
                            {
                                Success = false,
                                StatusCode = statusCode,
                                BytesReceived = totalReceived,
                                Error = "Connection closed prematurely (" + totalReceived + "/" + contentLength + " bytes)."
                            };
                        }
                        sink.Write(buf, 0, read);
                        sha?.BlockUpdate(buf, 0, read);
                        totalReceived += read;
                        remaining -= read;
                        onProgress?.Invoke(totalReceived, contentLength);
                    }
                    framedExactly = true;
                }
                else
                {
                    while (true)
                    {
                        int read = reader.Read(buf, 0, buf.Length);
                        if (read <= 0)
                            break;
                        if (maxBytes > 0 && totalReceived + read > maxBytes)
                        {
                            return new HttpDownloadResult
                            {
                                Success = false,
                                StatusCode = statusCode,
                                BytesReceived = totalReceived,
                                Error = "Response body exceeded maximum allowed size (" + maxBytes + " bytes)."
                            };
                        }
                        sink.Write(buf, 0, read);
                        sha?.BlockUpdate(buf, 0, read);
                        totalReceived += read;
                        onProgress?.Invoke(totalReceived, -1);
                    }
                }

                string shaHex = string.Empty;
                if (sha != null)
                {
                    byte[] digest = new byte[sha.GetDigestSize()];
                    sha.DoFinal(digest, 0);
                    shaHex = ToLowerHex(digest);
                }
                if (tm != null) tm.BodyMs += Lap(ref t0);

                reusable = canKeep && framedExactly && reader.Buffered == 0;
                return new HttpDownloadResult
                {
                    Success = true,
                    StatusCode = statusCode,
                    BytesReceived = totalReceived,
                    Sha256Hex = shaHex,
                    ContentType = headers.TryGetValue("content-type", out string ct) ? ct : string.Empty
                };
            }
            catch (HttpCancelledException)
            {
                return new HttpDownloadResult { Success = false, Error = HttpCancellation.CancelledError };
            }
            catch (Exception ex)
            {
                // A reused connection that broke before the response started (reset, closed by the server).
                if (reused && allowStaleRetry && (reader == null || reader.StreamBytes == 0) && !IsCancelled(opts) &&
                    !LooksLikeTimeout(requestSentAt, timeoutMs))
                {
                    retry = true;
                    return null;
                }
                return new HttpDownloadResult
                {
                    Success = false,
                    Error = "HTTP/TLS error: " + ex.Message
                };
            }
            finally
            {
                if (buf != null)
                    ReturnTransferBuffer(buf);
                if (reader != null)
                    ReturnReaderBuffer(reader.DetachBuffer());
                if (conn != null)
                {
                    if (reusable && pooled)
                        HttpConnectionPool.Release(conn);
                    else
                        HttpConnectionPool.Discard(conn);
                }
            }
        }

        private static bool IsCancelled(HttpDownloadOptions opts) => opts.Cancellation != null && opts.Cancellation.IsCancelled;

        /// <summary>A failure that took (nearly) the whole timeout was a stalled server, not a closed connection: no retry.</summary>
        private static bool LooksLikeTimeout(long requestSentAt, int timeoutMs)
        {
            if (requestSentAt == 0)
                return false;
            long ms = (Stopwatch.GetTimestamp() - requestSentAt) * 1000 / Stopwatch.Frequency;
            return ms >= timeoutMs * 8L / 10;
        }

        private static TcpClient ConnectWithRetry(IPAddress remoteIp, int port, int timeoutMs, int attempts, HttpCancellation cancel)
        {
            Exception lastError = null;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                cancel?.ThrowIfCancelled();
                var candidate = new TcpClient();
                try
                {
                    if (candidate.Client != null)
                    {
                        candidate.Client.ReceiveTimeout = timeoutMs;
                        candidate.Client.SendTimeout = timeoutMs;
                    }
                    candidate.Connect(remoteIp, port);
                    return candidate;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    // Deterministic cleanup of failed SYN_SENT socket in Cosmos SocketPlug.s_tcpStateMachines.
                    SafeCloseTcpClient(candidate);
                    if (attempt + 1 < attempts)
                    {
                        cancel?.ThrowIfCancelled();
                        Thread.Sleep(150);
                    }
                }
            }
            throw lastError ?? new SocketException();
        }

        private static void SafeCloseTcpClient(TcpClient client) => HttpConnectionPool.SafeCloseTcpClient(client);

        /// <summary>All IPv4 addresses for a host, in resolver order (at most 4). Empty list: <paramref name="error"/> says why.</summary>
        private static List<IPAddress> ResolveHosts(string host, Func<string, string> customResolver, out string error)
        {
            error = string.Empty;
            var result = new List<IPAddress>(2);
            if (OtaUrlParser.IsIPv4Literal(host))
            {
                if (IPAddress.TryParse(host, out IPAddress literal))
                    result.Add(literal);
                return result;
            }

            if (customResolver != null)
            {
                string resolved = customResolver(host);
                if (!string.IsNullOrEmpty(resolved) && IPAddress.TryParse(resolved, out IPAddress customIp))
                    result.Add(customIp);
                else
                    error = "DNS resolution failed for '" + host + "'.";
                return result;
            }

            try
            {
                IPAddress[] addrs = Dns.GetHostAddresses(host);
                if (addrs != null)
                {
                    for (int i = 0; i < addrs.Length && result.Count < 4; i++)
                    {
                        if (addrs[i] != null && addrs[i].AddressFamily == AddressFamily.InterNetwork)
                            result.Add(addrs[i]);
                    }
                }
            }
            catch { }

            if (result.Count == 0)
                error = "DNS resolution failed for '" + host + "'.";
            return result;
        }

        /// <summary>Maximum Set-Cookie headers kept from one response (the rest are dropped).</summary>
        private const int MaxSetCookieHeaders = 64;

        private static bool TryReadResponseHeaders(BufferedHttpReader reader, out int statusCode,
            out Dictionary<string, string> headers, out List<string> setCookies, out bool http11, out string error)
        {
            statusCode = 0;
            http11 = false;
            setCookies = null;
            headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            error = string.Empty;

            int bytesRead = 0;
            string statusLine = reader.ReadLineAscii(MaxHeaderBytes, ref bytesRead);
            if (string.IsNullOrEmpty(statusLine))
            {
                error = "Empty HTTP status line.";
                return false;
            }

            // Expected: HTTP/1.1 200 OK
            http11 = statusLine.StartsWith("HTTP/1.1", StringComparison.OrdinalIgnoreCase);
            int sp1 = statusLine.IndexOf(' ');
            if (sp1 <= 0 || !statusLine.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            {
                error = "Malformed HTTP status line.";
                return false;
            }

            int codeStart = sp1 + 1;
            while (codeStart < statusLine.Length && statusLine[codeStart] == ' ')
                codeStart++;
            int sp2 = statusLine.IndexOf(' ', codeStart);
            string codeStr = sp2 > codeStart ? statusLine.Substring(codeStart, sp2 - codeStart) : statusLine.Substring(codeStart);
            if (!int.TryParse(codeStr, out statusCode) || statusCode < 100 || statusCode > 599)
            {
                error = "Invalid HTTP status code.";
                return false;
            }

            while (true)
            {
                string line = reader.ReadLineAscii(MaxHeaderBytes, ref bytesRead);
                if (bytesRead > MaxHeaderBytes)
                {
                    error = "HTTP response headers exceed 32 KiB limit.";
                    return false;
                }
                if (line == null)
                {
                    error = "Unexpected EOF while reading HTTP headers.";
                    return false;
                }
                if (line.Length == 0)
                    return true;

                int colon = line.IndexOf(':');
                if (colon <= 0)
                    continue;
                string name = line.Substring(0, colon).Trim().ToLowerInvariant();
                string val = line.Substring(colon + 1).Trim();
                if (name == "set-cookie")
                {
                    // Never comma-joined: an Expires date contains a comma.
                    if (setCookies == null) setCookies = new List<string>(4);
                    if (setCookies.Count < MaxSetCookieHeaders) setCookies.Add(val);
                    continue;
                }
                if (!headers.ContainsKey(name))
                    headers[name] = val;
                else
                    headers[name] = headers[name] + ", " + val;
            }
        }

        private static bool ReadChunkedBody(BufferedHttpReader reader, Stream sink, Sha256Digest sha,
            byte[] buf, long maxBytes, Action<long, long> onProgress, out long totalReceived, out string error, out bool cleanEnd)
        {
            totalReceived = 0;
            cleanEnd = false;
            error = string.Empty;
            int lineBudget = 0;

            while (true)
            {
                string sizeLine = reader.ReadLineAscii(4096, ref lineBudget);
                if (sizeLine == null)
                {
                    error = "Unexpected EOF reading chunk size.";
                    return false;
                }
                int semi = sizeLine.IndexOf(';');
                if (semi >= 0)
                    sizeLine = sizeLine.Substring(0, semi);
                sizeLine = sizeLine.Trim();
                if (sizeLine.Length == 0 || !TryParseHexLong(sizeLine, out long chunkSize) || chunkSize < 0)
                {
                    error = "Malformed HTTP chunked length.";
                    return false;
                }

                if (chunkSize == 0)
                {
                    // Drain optional trailer lines until empty line.
                    // cleanEnd: the final empty line was seen, so the response ended exactly here.
                    int trailerBudget = 0;
                    for (int t = 0; t < 64; t++)
                    {
                        string trailer = reader.ReadLineAscii(4096, ref trailerBudget);
                        if (trailer == null)
                            break;
                        if (trailer.Length == 0)
                        {
                            cleanEnd = trailerBudget <= 64 * 1024;
                            break;
                        }
                    }
                    return true;
                }

                if (maxBytes > 0 && totalReceived + chunkSize > maxBytes)
                {
                    error = "Chunked body exceeded maximum allowed size (" + maxBytes + " bytes).";
                    return false;
                }

                long remaining = chunkSize;
                while (remaining > 0)
                {
                    int toRead = remaining < buf.Length ? (int)remaining : buf.Length;
                    int read = reader.Read(buf, 0, toRead);
                    if (read <= 0)
                    {
                        error = "Unexpected EOF inside HTTP chunk.";
                        return false;
                    }
                    sink.Write(buf, 0, read);
                    sha?.BlockUpdate(buf, 0, read);
                    totalReceived += read;
                    remaining -= read;
                    onProgress?.Invoke(totalReceived, -1);
                }

                // Consume trailing CRLF after chunk payload.
                int crlfBudget = 0;
                string sep = reader.ReadLineAscii(16, ref crlfBudget);
                if (sep == null || sep.Length != 0)
                {
                    error = "Malformed HTTP chunk terminator.";
                    return false;
                }
                lineBudget = 0;
            }
        }

        private static bool TryParseHexLong(string text, out long value)
        {
            value = 0;
            if (string.IsNullOrEmpty(text) || text.Length > 15)
                return false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                int digit;
                if (c >= '0' && c <= '9') digit = c - '0';
                else if (c >= 'a' && c <= 'f') digit = 10 + (c - 'a');
                else if (c >= 'A' && c <= 'F') digit = 10 + (c - 'A');
                else return false;
                value = (value << 4) | (uint)digit;
            }
            return true;
        }

        private static string ToLowerHex(byte[] bytes)
        {
            const string hex = "0123456789abcdef";
            char[] chars = new char[bytes.Length * 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                chars[i * 2] = hex[(bytes[i] >> 4) & 0xF];
                chars[i * 2 + 1] = hex[bytes[i] & 0xF];
            }
            return new string(chars);
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }

        private sealed class BufferedHttpReader
        {
            private readonly Stream stream;
            private readonly HttpCancellation cancel;
            private byte[] buffer;
            private int pos;
            private int len;

            public BufferedHttpReader(Stream stream, byte[] rentedBuffer, HttpCancellation cancel)
            {
                this.stream = stream;
                this.buffer = rentedBuffer ?? new byte[ReaderBufferSize];
                this.cancel = cancel;
            }

            /// <summary>Bytes taken from the stream so far (0: the peer sent nothing yet).</summary>
            public long StreamBytes { get; private set; }

            /// <summary>Bytes read from the stream but not yet consumed.</summary>
            public int Buffered => len - pos;

            public byte[] DetachBuffer()
            {
                byte[] b = buffer;
                buffer = null;
                return b;
            }

            public int Read(byte[] dst, int offset, int count)
            {
                if (pos < len)
                {
                    int avail = len - pos;
                    int copy = count < avail ? count : avail;
                    Buffer.BlockCopy(buffer, pos, dst, offset, copy);
                    pos += copy;
                    return copy;
                }
                // Checked before every refill, so a cancel lands during the headers
                // and chunk-size lines too, not only at progress callbacks. A read
                // already blocked on the socket still ends at its socket timeout.
                cancel?.ThrowIfCancelled();
                int n = stream.Read(dst, offset, count);
                if (n > 0) StreamBytes += n;
                return n;
            }

            public string ReadLineAscii(int maxTotalBytes, ref int totalBytes)
            {
                var sb = new StringBuilder(128);
                while (true)
                {
                    int b = ReadByte();
                    if (b < 0)
                        return sb.Length > 0 ? sb.ToString() : null;

                    totalBytes++;
                    if (totalBytes > maxTotalBytes)
                        return null; // oversized line: an error for every caller, never a truncated line that still parses

                    if (b == '\n')
                    {
                        if (sb.Length > 0 && sb[sb.Length - 1] == '\r')
                            sb.Length--;
                        return sb.ToString();
                    }

                    sb.Append((char)b);
                }
            }

            private int ReadByte()
            {
                if (pos >= len)
                {
                    cancel?.ThrowIfCancelled();
                    pos = 0;
                    len = stream.Read(buffer, 0, buffer.Length);
                    if (len <= 0)
                    {
                        len = 0;
                        return -1;
                    }
                    StreamBytes += len;
                }
                return buffer[pos++];
            }
        }
    }
}
