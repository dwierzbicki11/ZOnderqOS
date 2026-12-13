using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using ZonderqOS.SystemCore.Networking;

/// <summary>
/// Host tests of HttpStreamClient's persistent connections: framing, the bounded pool, stale detection,
/// the single transparent retry, timeouts, cancellation, concurrency, and (when the internet is reachable)
/// real HTTPS keep-alive. Everything runs against local servers written here.
///   cd tests/HttpClientSmoke && dotnet run -c Release [-- --no-network] [-- --no-idle-wait]
/// </summary>
internal static class Program
{
    private static int s_pass, s_fail;
    private static readonly object OutLock = new object();

    private static void Check(bool ok, string name, string detail = null)
    {
        lock (OutLock)
        {
            if (ok) { s_pass++; }
            else { s_fail++; Console.WriteLine("FAIL: " + name + (detail != null ? "  [" + detail + "]" : "")); }
        }
    }

    private static void Section(string name) { Console.WriteLine("-- " + name); }

    // ------------------------------------------------------------------ test server

    private sealed class Srv : IDisposable
    {
        private readonly TcpListener listener;
        private readonly Thread acceptThread;
        private volatile bool stop;
        public int Port;
        public int Accepted, Requests, Live, MaxLive;
        public readonly ConcurrentQueue<string> Raw = new ConcurrentQueue<string>();
        public readonly ConcurrentDictionary<string, int> PerPath = new ConcurrentDictionary<string, int>();

        public Srv()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(128);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptThread = new Thread(AcceptLoop) { IsBackground = true };
            acceptThread.Start();
        }

        public string Url(string path) { return "http://127.0.0.1:" + Port + path; }

        private void AcceptLoop()
        {
            while (!stop)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); } catch { return; }
                Interlocked.Increment(ref Accepted);
                int live = Interlocked.Increment(ref Live);
                int max;
                while (live > (max = MaxLive)) Interlocked.CompareExchange(ref MaxLive, live, max);
                new Thread(() => Handle(c)) { IsBackground = true }.Start();
            }
        }

        public void WaitLive(int n, int ms)
        {
            long end = Stopwatch.GetTimestamp() + ms * Stopwatch.Frequency / 1000;
            while (Volatile.Read(ref Live) != n && Stopwatch.GetTimestamp() < end) Thread.Sleep(10);
        }

        private static string ReadHead(Stream s)
        {
            var sb = new StringBuilder();
            while (true)
            {
                int b;
                try { b = s.ReadByte(); } catch { return null; }
                if (b < 0) return null;
                sb.Append((char)b);
                int n = sb.Length;
                if (n >= 4 && sb[n - 4] == '\r' && sb[n - 3] == '\n' && sb[n - 2] == '\r' && sb[n - 1] == '\n')
                    return sb.ToString();
            }
        }

        private static byte[] Pattern(int n)
        {
            var b = new byte[n];
            for (int i = 0; i < n; i++) b[i] = (byte)('a' + (i % 23));
            return b;
        }
        public static byte[] Body(int n) { return Pattern(n); }

        private static void Send(Stream s, string head, byte[] body)
        {
            byte[] h = Encoding.ASCII.GetBytes(head);
            s.Write(h, 0, h.Length);
            if (body != null && body.Length > 0) s.Write(body, 0, body.Length);
            s.Flush();
        }

        private static void Chunked(Stream s, byte[] body, int chunk, string trailers)
        {
            for (int i = 0; i < body.Length; i += chunk)
            {
                int n = Math.Min(chunk, body.Length - i);
                byte[] h = Encoding.ASCII.GetBytes(n.ToString("x") + (i == 0 ? ";ext=1" : "") + "\r\n");
                s.Write(h, 0, h.Length);
                s.Write(body, i, n);
                s.Write(new byte[] { 13, 10 }, 0, 2);
            }
            byte[] end = Encoding.ASCII.GetBytes("0\r\n" + (trailers ?? "") + "\r\n");
            s.Write(end, 0, end.Length);
            s.Flush();
        }

        private void Handle(TcpClient c)
        {
            bool dropNext = false;
            try
            {
                Stream s = c.GetStream();
                while (true)
                {
                    string head = ReadHead(s);
                    if (head == null) break;
                    int cl = 0;
                    foreach (string line in head.Split(new[] { "\r\n" }, StringSplitOptions.None))
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) cl = int.Parse(line.Substring(15).Trim());
                    for (int i = 0; i < cl; i++) if (s.ReadByte() < 0) return;
                    Raw.Enqueue(head);
                    Interlocked.Increment(ref Requests);
                    string path = head.Split(' ')[1];
                    PerPath.AddOrUpdate(path, 1, (k, v) => v + 1);
                    if (dropNext) break; // read the request, answer nothing, close
                    if (!Respond(s, path, head, ref dropNext)) break;
                }
            }
            catch { }
            finally
            {
                try { c.Close(); } catch { }
                Interlocked.Decrement(ref Live);
            }
        }

        // Returns false to close the connection afterwards.
        private bool Respond(Stream s, string path, string head, ref bool dropNext)
        {
            string cookies = "Set-Cookie: a=1\r\nSet-Cookie: b=2; Expires=Wed, 01 Jan 2031 00:00:00 GMT\r\n";
            switch (path)
            {
                case "/cl":
                    Send(s, "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n" + cookies + "Content-Length: 1000\r\n\r\n", Pattern(1000));
                    return true;
                case "/chunked":
                    Send(s, "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nTransfer-Encoding: chunked\r\n\r\n", null);
                    Chunked(s, Pattern(5000), 700, "X-Trailer: yes\r\nX-Other: 2\r\n");
                    return true;
                case "/chunked-notrailer":
                    Send(s, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n", null);
                    Chunked(s, Pattern(300), 100, null);
                    return true;
                case "/204":
                    Send(s, "HTTP/1.1 204 No Content\r\n\r\n", null);
                    return true;
                case "/304":
                    Send(s, "HTTP/1.1 304 Not Modified\r\nContent-Length: 1000\r\n\r\n", null); // a 304 has no body whatever it says
                    return true;
                case "/eof":
                    Send(s, "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n\r\n", Pattern(777));
                    return false;
                case "/close":
                    Send(s, "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 1000\r\n\r\n", Pattern(1000));
                    return false;
                case "/close-token":
                    Send(s, "HTTP/1.1 200 OK\r\nConnection: Keep-Alive, Close\r\nContent-Length: 1000\r\n\r\n", Pattern(1000));
                    return true; // the client must not reuse it even though the server stays open
                case "/http10":
                    Send(s, "HTTP/1.0 200 OK\r\nContent-Length: 1000\r\n\r\n", Pattern(1000));
                    return true;
                case "/garbage":
                    {
                        // Extra bytes in the same segment as the response: the client must notice and not reuse.
                        byte[] resp = Pattern(1000), extra = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\nabc");
                        byte[] all = new byte[resp.Length + extra.Length];
                        Buffer.BlockCopy(resp, 0, all, 0, resp.Length);
                        Buffer.BlockCopy(extra, 0, all, resp.Length, extra.Length);
                        Send(s, "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\n", all);
                    }
                    return true;
                case "/both":
                    Send(s, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Length: 5\r\n\r\n", null);
                    Chunked(s, Pattern(5), 5, null);
                    return true;
                case "/redir":
                    Send(s, "HTTP/1.1 302 Found\r\nLocation: /cl\r\nContent-Length: 20\r\n\r\n", Pattern(20));
                    return true;
                case "/redir-chunked":
                    Send(s, "HTTP/1.1 301 Moved\r\nLocation: /cl\r\nTransfer-Encoding: chunked\r\n\r\n", null);
                    Chunked(s, Pattern(50), 25, null);
                    return true;
                case "/redir-eof":
                    Send(s, "HTTP/1.1 302 Found\r\nLocation: /cl\r\n\r\n", Pattern(20));
                    return false;
                case "/404":
                    Send(s, "HTTP/1.1 404 Not Found\r\nContent-Length: 500\r\n\r\n", Pattern(500));
                    return true;
                case "/404-huge":
                    Send(s, "HTTP/1.1 404 Not Found\r\nContent-Length: 500000\r\n\r\n", Pattern(500000));
                    return true;
                case "/idleclose":
                    Send(s, "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\n", Pattern(1000));
                    Thread.Sleep(150);
                    return false;
                case "/dropnext":
                    Send(s, "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\n", Pattern(1000));
                    dropNext = true;
                    return true;
                case "/trunc":
                    Send(s, "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\n", Pattern(500));
                    return false;
                case "/midchunk":
                    Send(s, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n", null);
                    Send(s, "", Encoding.ASCII.GetBytes("100\r\n" + new string('x', 100)));
                    return false;
                case "/big":
                    Send(s, "HTTP/1.1 200 OK\r\nContent-Length: 200000\r\n\r\n", Pattern(200000));
                    return true;
                case "/loop":
                    Send(s, "HTTP/1.1 302 Found\r\nLocation: /loop\r\nContent-Length: 0\r\n\r\n", null);
                    return true;
                case "/303":
                    Send(s, "HTTP/1.1 303 See Other\r\nLocation: /method\r\nContent-Length: 0\r\n\r\n", null);
                    return true;
                case "/307":
                    Send(s, "HTTP/1.1 307 Temporary Redirect\r\nLocation: /method\r\nContent-Length: 0\r\n\r\n", null);
                    return true;
                case "/method":
                    {
                        string method = head.Split(' ')[0];
                        Send(s, "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: " + method.Length + "\r\n\r\n",
                            Encoding.ASCII.GetBytes(method));
                    }
                    return true;
                case "/relq":
                    Send(s, "HTTP/1.1 302 Found\r\nLocation: ?x=1\r\nContent-Length: 0\r\n\r\n", null);
                    return true;
                case "/reldots":
                    Send(s, "HTTP/1.1 302 Found\r\nLocation: ../cl\r\nContent-Length: 0\r\n\r\n", null);
                    return true;
                case "/redirfrag":
                    Send(s, "HTTP/1.1 302 Found\r\nLocation: /cl#f\r\nContent-Length: 0\r\n\r\n", null);
                    return true;
                case "/big2":
                    Send(s, "HTTP/1.1 200 OK\r\nContent-Length: 500000\r\n\r\n", Pattern(500000));
                    return true;
                case "/chunkbig":
                    Send(s, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n", null);
                    Chunked(s, Pattern(500000), 1000, null);
                    return true;
                case "/slow":
                    Thread.Sleep(3000);
                    Send(s, "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\n", Pattern(1000));
                    return true;
                case "/slow300":
                    Thread.Sleep(300);
                    Send(s, "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\n", Pattern(1000));
                    return true;
                case "/trickle":
                    Send(s, "HTTP/1.1 200 OK\r\nContent-Length: 100000\r\n\r\n", null);
                    for (int i = 0; i < 1000; i++) { Send(s, "", Pattern(100)); Thread.Sleep(100); }
                    return false;
                case "/hugeheader":
                    Send(s, "HTTP/1.1 200 OK\r\nX-Big: " + new string('y', 40000) + "\r\nContent-Length: 1\r\n\r\nz", null);
                    return false;
                default:
                    Send(s, "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\n", Pattern(1000));
                    return true;
            }
        }

        public void Dispose()
        {
            stop = true;
            try { listener.Stop(); } catch { }
        }
    }

    private sealed class CountingCookies : IHttpCookieStore
    {
        public int Gets, Stores, StoredItems;
        public string GetCookieHeader(HttpRequestInfo r) { Interlocked.Increment(ref Gets); return "k=v"; }
        public void StoreResponseCookies(HttpRequestInfo r, IReadOnlyList<string> items)
        {
            Interlocked.Increment(ref Stores);
            Interlocked.Add(ref StoredItems, items.Count);
        }
    }

    private static HttpDownloadOptions Opts(bool reuse, int timeoutMs = 5000, long maxBytes = 4L * 1024 * 1024)
    {
        return new HttpDownloadOptions
        {
            AllowInsecureHttp = true,
            ReuseConnections = reuse,
            ComputeSha256 = false,
            TimeoutMs = timeoutMs,
            MaxBytes = maxBytes,
            UserAgent = "HttpClientSmoke/1"
        };
    }

    private static HttpDownloadResult Get(string url, HttpDownloadOptions o, out byte[] data)
    {
        return HttpStreamClient.DownloadBytes(url, o, out data);
    }

    private static bool Same(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static int Main(string[] args)
    {
        bool network = Array.IndexOf(args, "--no-network") < 0;
        bool idleWait = Array.IndexOf(args, "--no-idle-wait") < 0;
        Stopwatch total = Stopwatch.StartNew();

        TestNonPooledBytes();
        TestFraming();
        TestRedirectsAndErrors();
        TestRedirectEdgeCases();
        TestStaleAndRetry();
        TestFailuresCloseConnection();
        TestTimeoutAndCancel();
        TestConcurrency();
        TestLimits();
        TestPoolAdmission();
        if (idleWait) TestIdleExpiry();
        TestResumption();
        if (network) TestNetwork();

        HttpConnectionPool.CloseAll();
        Check(HttpConnectionPool.OpenConnections == 0, "final: no pooled connection left open");
        Console.WriteLine("pool: " + HttpConnectionPool.Describe());
        Console.WriteLine((s_fail == 0 ? "PASS " : "FAIL ") + s_pass + " checks passed, " + s_fail + " failed in " + total.Elapsed.TotalSeconds.ToString("0.0") + " s");
        return s_fail == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ tests

    private static void TestNonPooledBytes()
    {
        Section("non-pooled requests stay Connection: close, byte for byte");
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var o = new HttpDownloadOptions { AllowInsecureHttp = true, ComputeSha256 = false };
            for (int i = 0; i < 3; i++)
            {
                var r = Get(srv.Url("/cl"), o, out byte[] d);
                Check(r.Success && Same(d, Srv.Body(1000)), "plain GET " + i + " body", r.Error);
            }
            Check(srv.Accepted == 3, "three requests = three connections (default options)", "accepted " + srv.Accepted);
            srv.Raw.TryDequeue(out string raw);
            string want = "GET /cl HTTP/1.1\r\nHost: 127.0.0.1:" + srv.Port + "\r\nUser-Agent: ZonderqOS-OTA/1.0\r\nAccept: */*\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n";
            Check(raw == want, "request text unchanged", raw);
            srv.WaitLive(0, 1000);
            Check(srv.Live == 0, "non-pooled connections are closed");
            Check(HttpConnectionPool.OpenConnections == 0, "non-pooled requests never enter the pool");
        }
    }

    private static void Sequential(Srv srv, string path, int n, byte[] want, out int accepted, bool reuse = true)
    {
        for (int i = 0; i < n; i++)
        {
            var r = Get(srv.Url(path), Opts(reuse), out byte[] d);
            Check(r.Success && Same(d, want), path + " #" + i + " ok", r.Error + " len=" + (d == null ? -1 : d.Length));
        }
        accepted = srv.Accepted;
    }

    private static void TestFraming()
    {
        Section("response framing decides reuse");
        HttpConnectionPool.CloseAll();
        long reused0 = HttpConnectionPool.ReusedConnections;
        using (var srv = new Srv())
        {
            Sequential(srv, "/cl", 10, Srv.Body(1000), out int acc);
            Check(acc == 1 && srv.Requests == 10, "Content-Length: 10 requests on 1 connection", "accepted " + acc);
            Check(HttpConnectionPool.ReusedConnections - reused0 == 9, "reuse counter +9");
            Check(HttpConnectionPool.IdleConnections == 1 && HttpConnectionPool.OpenConnections == 1, "one idle connection after the run");
        }
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            Sequential(srv, "/chunked", 6, Srv.Body(5000), out int acc);
            Check(acc == 1, "chunked with extension and trailers: 6 requests on 1 connection", "accepted " + acc);
            Sequential(srv, "/chunked-notrailer", 4, Srv.Body(300), out acc);
            Check(acc == 1, "chunked without trailers: still the same connection", "accepted " + acc);
        }
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            // 204 / 304 are reported as the non-200 results they always were, but keep the connection.
            var o = Opts(true);
            for (int i = 0; i < 3; i++)
            {
                var r = Get(srv.Url("/204"), o, out _);
                Check(!r.Success && r.StatusCode == 204, "204 result", r.Error);
                r = Get(srv.Url("/304"), o, out _);
                Check(!r.Success && r.StatusCode == 304, "304 result", r.Error);
            }
            var ok = Get(srv.Url("/cl"), o, out byte[] d);
            Check(ok.Success && Same(d, Srv.Body(1000)), "a normal request after 204/304");
            Check(srv.Accepted == 1, "204/304 (no body, even with a bogus Content-Length) keep the connection", "accepted " + srv.Accepted);
        }
        foreach (string p in new[] { "/eof", "/close", "/close-token", "/http10", "/garbage", "/both" })
        {
            HttpConnectionPool.CloseAll();
            using (var srv = new Srv())
            {
                byte[] want = p == "/eof" ? Srv.Body(777) : p == "/both" ? Srv.Body(5) : Srv.Body(1000);
                Sequential(srv, p, 3, want, out int acc);
                Check(acc == 3, p + ": never reused (3 requests, 3 connections)", "accepted " + acc);
                Check(HttpConnectionPool.IdleConnections <= (p == "/garbage" ? 1 : 0), p + ": nothing reusable left in the pool");
            }
        }
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            // The same pool serves many requests without growing.
            Sequential(srv, "/cl", 105, Srv.Body(1000), out int acc);
            Check(acc == 2, "100 requests per connection: 105 requests used 2 connections", "accepted " + acc);
        }
    }

    private static void TestRedirectsAndErrors()
    {
        Section("redirects and error responses");
        foreach (string redir in new[] { "/redir", "/redir-chunked" })
        {
            HttpConnectionPool.CloseAll();
            using (var srv = new Srv())
            {
                var r = Get(srv.Url(redir), Opts(true), out byte[] d);
                Check(r.Success && Same(d, Srv.Body(1000)) && r.FinalUrl.EndsWith("/cl"), redir + " followed", r.Error);
                Check(srv.Accepted == 1 && srv.Requests == 2, redir + ": both hops on one connection", "accepted " + srv.Accepted);
            }
        }
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var r = Get(srv.Url("/redir-eof"), Opts(true), out byte[] d);
            Check(r.Success && Same(d, Srv.Body(1000)), "redirect whose body is EOF-delimited still works", r.Error);
            Check(srv.Accepted == 2, "...on a second connection", "accepted " + srv.Accepted);
        }
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var o = Opts(true);
            var r = Get(srv.Url("/404"), o, out _);
            Check(!r.Success && r.StatusCode == 404, "404 result");
            r = Get(srv.Url("/cl"), o, out byte[] d);
            Check(r.Success && Same(d, Srv.Body(1000)), "request after a 404");
            Check(srv.Accepted == 1, "small error body is drained and the connection reused", "accepted " + srv.Accepted);
            r = Get(srv.Url("/404-huge"), o, out _);
            Check(!r.Success && r.StatusCode == 404, "huge 404");
            r = Get(srv.Url("/cl"), o, out d);
            Check(r.Success && Same(d, Srv.Body(1000)), "request after a huge 404");
            Check(srv.Accepted == 2, "a huge error body is not drained: connection closed", "accepted " + srv.Accepted);
        }
    }

    private static void TestRedirectEdgeCases()
    {
        Section("redirect edges: loops, methods, relative targets, size limits");

        // A redirect loop stops at MaxRedirects instead of spinning.
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var o = Opts(true);
            o.MaxRedirects = 5;
            var r = Get(srv.Url("/loop"), o, out _);
            Check(!r.Success && r.Error.Contains("Too many HTTP redirects"), "redirect loop is stopped", r.Error);
            srv.PerPath.TryGetValue("/loop", out int hits);
            Check(hits == 6, "six requests: the first plus five redirects", "hits " + hits);
        }
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var o = Opts(true);
            o.MaxRedirects = 0;
            var r = Get(srv.Url("/loop"), o, out _);
            Check(!r.Success && r.Error.Contains("Too many HTTP redirects"), "MaxRedirects = 0 refuses the first redirect", r.Error);
        }

        // 303 changes a POST into a GET; 307 keeps the method and the body.
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var o = Opts(true);
            o.PostBody = "a=1";
            var r = Get(srv.Url("/303"), o, out byte[] d);
            Check(r.Success && Encoding.ASCII.GetString(d) == "GET", "303 turns POST into GET", r.Error);
            o = Opts(true);
            o.PostBody = "a=1";
            r = Get(srv.Url("/307"), o, out d);
            Check(r.Success && Encoding.ASCII.GetString(d) == "POST", "307 keeps POST", r.Error);
        }

        // Relative Location forms. A fragment never reaches the request line.
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var o = Opts(true);
            var r = Get(srv.Url("/redirfrag"), o, out byte[] d);
            Check(r.Success && r.FinalUrl.EndsWith("/cl") && !r.FinalUrl.Contains("#"), "Location fragment is dropped from FinalUrl", r.FinalUrl);
            srv.PerPath.TryGetValue("/cl", out int clHits);
            Check(clHits == 1, "the redirect target without a fragment is requested", "hits " + clHits);

            // R-1: "?x=1" keeps the current path (RFC 3986 5.3).
            r = Get(srv.Url("/relq"), o, out d);
            Check(r.Success && r.FinalUrl.EndsWith("/relq?x=1"), "query-only Location keeps the path", r.FinalUrl);

            // R-2: dot segments in Location are removed before the request.
            r = Get(srv.Url("/reldots"), o, out d);
            Check(r.Success && r.FinalUrl.EndsWith("/cl"), "'..' in Location is normalised", r.FinalUrl);
        }

        // The page byte limit is enforced on both framing kinds.
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var o = Opts(true, 5000, 1000);
            var r = Get(srv.Url("/big2"), o, out _);
            Check(!r.Success && r.Error.Contains("exceeds maximum allowed size"), "Content-Length over MaxBytes is refused", r.Error);
            r = Get(srv.Url("/chunkbig"), o, out _);
            Check(!r.Success && r.Error.Contains("exceeded maximum allowed size"), "chunked body over MaxBytes is refused", r.Error);
            r = Get(srv.Url("/cl"), Opts(true, 5000, 1000), out byte[] d);
            Check(r.Success && d.Length == 1000, "a body exactly at MaxBytes is accepted", r.Error);
        }
    }

    private static void TestStaleAndRetry()
    {
        Section("stale connections and the single retry");
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var o = Opts(true);
            long retries0 = HttpConnectionPool.StaleRetries;
            var r = Get(srv.Url("/idleclose"), o, out _);
            Check(r.Success, "request before the server closes");
            Thread.Sleep(500);
            r = Get(srv.Url("/cl"), o, out byte[] d);
            Check(r.Success && Same(d, Srv.Body(1000)), "request after the server closed the idle connection", r.Error);
            Check(srv.Accepted == 2, "a closed idle connection is detected before reuse (no wasted request)", "accepted " + srv.Accepted);
            Check(HttpConnectionPool.StaleRetries == retries0, "...without a retry");
            Check(srv.Requests == 2, "server saw exactly 2 requests", "" + srv.Requests);
        }
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var cookies = new CountingCookies();
            var o = Opts(true);
            o.Cookies = cookies;
            long retries0 = HttpConnectionPool.StaleRetries;
            var r = Get(srv.Url("/dropnext"), o, out _);
            Check(r.Success, "first request");
            r = Get(srv.Url("/cl"), o, out byte[] d);
            Check(r.Success && Same(d, Srv.Body(1000)), "GET on a connection the server silently dropped is retried", r.Error);
            Check(HttpConnectionPool.StaleRetries - retries0 == 1, "exactly one retry");
            Check(srv.Accepted == 2 && srv.Requests == 3, "server: 2 connections, 3 requests seen", srv.Accepted + "/" + srv.Requests);
            Check(cookies.Gets == 3, "GetCookieHeader called again for the retried request (3 total)", "" + cookies.Gets);
            Check(cookies.Stores == 1 && cookies.StoredItems == 2, "StoreResponseCookies once per real response (not for the dropped one)", cookies.Stores + "/" + cookies.StoredItems);
        }
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var o = Opts(true);
            long retries0 = HttpConnectionPool.StaleRetries;
            Get(srv.Url("/dropnext"), o, out _);
            var po = Opts(true);
            po.PostBody = "a=1&b=2";
            var r = Get(srv.Url("/cl"), po, out _);
            Check(!r.Success, "POST on a dropped connection fails", r.Error);
            Check(HttpConnectionPool.StaleRetries == retries0, "POST is never retried");
            Check(srv.PerPath["/cl"] == 1, "the server saw the POST exactly once", "" + srv.PerPath["/cl"]);
            r = Get(srv.Url("/cl"), o, out byte[] d);
            Check(r.Success && Same(d, Srv.Body(1000)), "next GET works on a fresh connection");
        }
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            // A POST on a healthy reused connection keeps the framing intact too.
            var o = Opts(true);
            Get(srv.Url("/cl"), o, out _);
            var po = Opts(true);
            po.PostBody = "x=1";
            var r = Get(srv.Url("/cl"), po, out byte[] d);
            Check(r.Success && Same(d, Srv.Body(1000)), "POST over a reused connection");
            Check(srv.Accepted == 1, "POST reused the connection", "accepted " + srv.Accepted);
        }
    }

    private static void TestFailuresCloseConnection()
    {
        Section("a response that did not end at its boundary closes the connection");
        foreach (string p in new[] { "/trunc", "/midchunk", "/hugeheader" })
        {
            HttpConnectionPool.CloseAll();
            using (var srv = new Srv())
            {
                var o = Opts(true);
                var r = Get(srv.Url(p), o, out _);
                Check(!r.Success, p + " fails", r.Error);
                Check(HttpConnectionPool.OpenConnections == 0, p + ": connection discarded, none open", "" + HttpConnectionPool.OpenConnections);
                r = Get(srv.Url("/cl"), o, out byte[] d);
                Check(r.Success && Same(d, Srv.Body(1000)), p + ": next request fine");
                Check(srv.Accepted == 2, p + ": needed a new connection", "accepted " + srv.Accepted);
            }
        }
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var o = Opts(true, 5000, 1000);
            var r = Get(srv.Url("/big"), o, out _);
            Check(!r.Success && r.Error.Contains("exceeds"), "MaxBytes exceeded", r.Error);
            Check(HttpConnectionPool.OpenConnections == 0, "...connection closed, not returned to the pool");
            srv.WaitLive(0, 2000);
            Check(srv.Live == 0, "...and the server saw it close");
        }
    }

    private static void TestTimeoutAndCancel()
    {
        Section("timeouts and cancellation");
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var o = Opts(true, 1000);
            Get(srv.Url("/cl"), o, out _);
            long retries0 = HttpConnectionPool.StaleRetries;
            var sw = Stopwatch.StartNew();
            var r = Get(srv.Url("/slow"), o, out _);
            sw.Stop();
            Check(!r.Success, "slow server times out", r.Error);
            Check(sw.ElapsedMilliseconds < 2500, "timeout is not doubled by a retry", sw.ElapsedMilliseconds + " ms");
            Check(HttpConnectionPool.StaleRetries == retries0, "a timeout on a reused connection is not retried");
            Check(srv.PerPath["/slow"] == 1, "the slow request was sent once");
            Check(HttpConnectionPool.OpenConnections == 0, "timed out connection closed");
        }
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var cancel = new HttpCancellation();
            var o = Opts(true, 10000);
            o.Cancellation = cancel;
            var t = new Thread(() => { Thread.Sleep(600); cancel.Cancel(); });
            t.Start();
            var sw = Stopwatch.StartNew();
            var r = Get(srv.Url("/trickle"), o, out _);
            sw.Stop();
            t.Join();
            Check(!r.Success && r.Error == HttpCancellation.CancelledError, "cancelled download reports Cancelled", r.Error);
            Check(sw.ElapsedMilliseconds < 1500, "cancelled promptly", sw.ElapsedMilliseconds + " ms");
            Check(HttpConnectionPool.OpenConnections == 0, "cancelled connection is not pooled");
            srv.WaitLive(0, 2000);
            Check(srv.Live == 0, "server saw the socket close after cancel");
        }
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            // Cancelled before the request: nothing is sent, idle connection stays usable.
            var o = Opts(true);
            Get(srv.Url("/cl"), o, out _);
            var cancel = new HttpCancellation();
            cancel.Cancel();
            var co = Opts(true);
            co.Cancellation = cancel;
            var r = Get(srv.Url("/cl"), co, out _);
            Check(r.Error == HttpCancellation.CancelledError, "pre-cancelled request");
            Check(srv.Requests == 1, "pre-cancelled request sent nothing", "" + srv.Requests);
        }
    }

    private static void TestConcurrency()
    {
        Section("concurrency: bounded pool, no leaked connections");
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            int bad = 0;
            var threads = new List<Thread>();
            for (int t = 0; t < 16; t++)
            {
                var th = new Thread(() =>
                {
                    for (int i = 0; i < 12; i++)
                    {
                        var r = Get(srv.Url("/cl"), Opts(true), out byte[] d);
                        if (!r.Success || !Same(d, Srv.Body(1000))) Interlocked.Increment(ref bad);
                    }
                });
                threads.Add(th);
                th.Start();
            }
            foreach (var th in threads) th.Join();
            Check(bad == 0, "16 threads x 12 requests all correct", "bad " + bad);
            Check(srv.Requests == 192, "server saw 192 requests", "" + srv.Requests);
            Check(srv.MaxLive <= HttpConnectionPool.MaxConnectionsPerHost, "never more than 4 connections to the host", "max " + srv.MaxLive);
            Check(srv.Accepted <= 8, "connections stayed few (accepted " + srv.Accepted + " for 192 requests)");
            Check(HttpConnectionPool.OpenConnections == srv.Live && HttpConnectionPool.OpenConnections <= 4, "pool and server agree on open connections", HttpConnectionPool.OpenConnections + " vs " + srv.Live);
            HttpConnectionPool.CloseAll();
            srv.WaitLive(0, 2000);
            Check(srv.Live == 0 && HttpConnectionPool.OpenConnections == 0, "CloseAll leaves nothing open (no leaks)", "live " + srv.Live);
        }
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            // A mix of every response kind from many threads (/garbage excluded: bytes a server sends after a complete
            // response can arrive after the connection was checked, which no client can tell apart from the next response).
            string[] paths = { "/cl", "/chunked", "/204", "/404", "/redir", "/eof", "/close", "/http10", "/idleclose", "/dropnext", "/trunc", "/chunked-notrailer" };
            int bad = 0, done = 0;
            var threads = new List<Thread>();
            for (int t = 0; t < 10; t++)
            {
                int seed = t;
                var th = new Thread(() =>
                {
                    var rnd = new Random(seed);
                    for (int i = 0; i < 25; i++)
                    {
                        string p = paths[rnd.Next(paths.Length)];
                        var r = Get(srv.Url(p), Opts(true, 4000), out byte[] d);
                        Interlocked.Increment(ref done);
                        bool expectFail = p == "/204" || p == "/404" || p == "/trunc";
                        // /dropnext poisons the next request on its connection; GET retries make that invisible.
                        if (expectFail ? r.Success : !r.Success) { Interlocked.Increment(ref bad); Console.WriteLine("   unexpected " + p + ": " + r.Success + " " + r.StatusCode + " " + r.Error); }
                    }
                });
                threads.Add(th);
                th.Start();
            }
            foreach (var th in threads) th.Join();
            Check(bad == 0 && done == 250, "mixed responses from 10 threads all behave", "bad " + bad + " done " + done);
            Check(srv.MaxLive <= HttpConnectionPool.MaxConnectionsPerHost + 1, "mixed run: bounded connections", "max " + srv.MaxLive);
            HttpConnectionPool.CloseAll();
            srv.WaitLive(0, 3000);
            Check(srv.Live == 0 && HttpConnectionPool.OpenConnections == 0, "mixed run: nothing leaked", "live " + srv.Live + " open " + HttpConnectionPool.OpenConnections);
        }
    }

    private static void TestPoolAdmission()
    {
        Section("pool admission: saturation never opens private connections");
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            string key = "http://127.0.0.1:" + srv.Port;
            var held = new List<HttpConnection>();
            try
            {
                for (int i = 0; i < HttpConnectionPool.MaxConnectionsPerHost; i++)
                {
                    HttpConnectionPool.Acquire(key, null, 0, false, out bool reserved);
                    Check(reserved, "reserve host slot " + i);
                    held.Add(new HttpConnection { Key = key, Counted = reserved,
                        Generation = HttpConnectionPool.CurrentGeneration });
                }
                foreach (int wait in new[] { 0, 40 })
                {
                    var opts = Opts(true);
                    opts.PoolWaitTimeoutMs = wait;
                    var clock = Stopwatch.StartNew();
                    var result = Get(srv.Url("/cl"), opts, out _);
                    Check(!result.Success && result.Error == HttpStreamClient.PoolBusyError,
                        "saturated pool reports busy with wait " + wait, result.Error);
                    Check(clock.ElapsedMilliseconds < 1000, "pool wait is bounded " + wait);
                    Check(srv.Accepted == 0, "saturation opened no private connection");
                }
                var cancelled = new HttpCancellation();
                cancelled.Cancel();
                var cancelledOpts = Opts(true);
                cancelledOpts.Cancellation = cancelled;
                cancelledOpts.PoolWaitTimeoutMs = 0;
                var cancelledResult = Get(srv.Url("/cl"), cancelledOpts, out _);
                Check(cancelledResult.Error == HttpCancellation.CancelledError,
                    "cancelled admission preserves cancellation error", cancelledResult.Error);
            }
            finally
            {
                foreach (var connection in held) HttpConnectionPool.Discard(connection);
            }
            Check(HttpConnectionPool.OpenConnections == 0, "reservations returned after saturation");
            Check(Get(srv.Url("/cl"), Opts(true), out _).Success,
                "request succeeds after a slot becomes available");
        }
        HttpConnectionPool.CloseAll();
    }

    private static void TestLimits()
    {
        Section("limits: 4 per host (waiters queue), 8 idle in total");
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            int bad = 0;
            var threads = new List<Thread>();
            for (int t = 0; t < 10; t++)
            {
                var th = new Thread(() =>
                {
                    var r = Get(srv.Url("/slow300"), Opts(true, 10000), out byte[] d);
                    if (!r.Success || !Same(d, Srv.Body(1000))) Interlocked.Increment(ref bad);
                });
                threads.Add(th);
                th.Start();
            }
            foreach (var th in threads) th.Join();
            Check(bad == 0, "10 simultaneous slow requests to one host all succeed");
            Check(srv.MaxLive <= 4, "...over at most 4 connections", "max " + srv.MaxLive);
        }
        HttpConnectionPool.CloseAll();
        var servers = new List<Srv>();
        try
        {
            for (int i = 0; i < 3; i++) servers.Add(new Srv());
            var threads = new List<Thread>();
            foreach (Srv s in servers)
            {
                for (int k = 0; k < 4; k++)
                {
                    Srv srv = s;
                    var th = new Thread(() => Get(srv.Url("/slow300"), Opts(true, 10000), out _));
                    threads.Add(th);
                    th.Start();
                }
            }
            foreach (var th in threads) th.Join();
            Check(HttpConnectionPool.IdleConnections <= HttpConnectionPool.MaxIdleConnections, "idle connections capped at 8 (12 were released)", "" + HttpConnectionPool.IdleConnections);
            Check(HttpConnectionPool.OpenConnections <= HttpConnectionPool.MaxIdleConnections, "open connections capped too", "" + HttpConnectionPool.OpenConnections);
            int live = 0;
            Thread.Sleep(300);
            foreach (Srv s in servers) live += s.Live;
            Check(live == HttpConnectionPool.OpenConnections, "server-side live connections == pool's count (evicted ones really closed)", live + " vs " + HttpConnectionPool.OpenConnections);
            HttpConnectionPool.CloseAll();
            Thread.Sleep(300);
            live = 0;
            foreach (Srv s in servers) live += s.Live;
            Check(live == 0, "CloseAll closes the sockets", "" + live);
        }
        finally { foreach (Srv s in servers) s.Dispose(); }
        // CloseAll while a request is in flight: it finishes, then its connection is closed instead of pooled.
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            HttpDownloadResult r = null;
            var th = new Thread(() => r = Get(srv.Url("/slow300"), Opts(true, 10000), out _));
            th.Start();
            Thread.Sleep(100);
            HttpConnectionPool.CloseAll();
            th.Join();
            Check(r != null && r.Success, "request in flight during CloseAll completes");
            Check(HttpConnectionPool.OpenConnections == 0 && HttpConnectionPool.IdleConnections == 0, "...and its connection was not pooled afterwards");
            srv.WaitLive(0, 2000);
            Check(srv.Live == 0, "...but closed");
        }
    }

    private static void TestIdleExpiry()
    {
        Section("idle expiry (waits 16 s)");
        HttpConnectionPool.CloseAll();
        using (var srv = new Srv())
        {
            var o = Opts(true);
            Get(srv.Url("/cl"), o, out _);
            Check(HttpConnectionPool.IdleConnections == 1, "one idle connection");
            Thread.Sleep(HttpConnectionPool.IdleTimeoutMs + 1000);
            Check(srv.Live == 1, "still open before any pool operation (lazy sweep)", "live " + srv.Live);
            HttpConnectionPool.Sweep();
            srv.WaitLive(0, 2000);
            Check(HttpConnectionPool.IdleConnections == 0 && srv.Live == 0, "Sweep() closed the expired connection", "live " + srv.Live);
            var r = Get(srv.Url("/cl"), o, out byte[] d);
            Check(r.Success && Same(d, Srv.Body(1000)) && srv.Accepted == 2, "next request opens a new connection");
            Thread.Sleep(HttpConnectionPool.IdleTimeoutMs + 1000);
            // The sweep that runs inside every pool operation: a request to another host's server closes it.
            using (var other = new Srv())
            {
                Get(other.Url("/cl"), o, out _);
                srv.WaitLive(0, 2000);
                Check(srv.Live == 0, "any pool operation sweeps expired connections of other hosts", "live " + srv.Live);
            }
        }
    }


    // ------------------------------------------------------------------ TLS 1.2 session resumption (local openssl)

    private static void TestResumption()
    {
        Section("TLS session resumption (local openssl s_server)");
        string dir = Path.Combine(Path.GetTempPath(), "httpsmoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var procs = new List<Process>();
        try
        {
            if (Run("openssl", "req -x509 -newkey rsa:2048 -nodes -keyout " + dir + "/k.pem -out " + dir + "/c.pem -subj /CN=localhost -addext subjectAltName=DNS:localhost -days 2", null) != 0)
            { Console.WriteLine("   (openssl unavailable: skipped)"); return; }
            var parser = new Org.BouncyCastle.X509.X509CertificateParser();
            var root = parser.ReadCertificate(File.ReadAllBytes(PemToDer(dir + "/c.pem")));
            foreach (string ver in new[] { "-tls1_2", "-tls1_3" })
            {
                int port = ver == "-tls1_2" ? 14633 : 14634;
                var p = Process.Start(new ProcessStartInfo("openssl", "s_server -accept " + port + " -cert " + dir + "/c.pem -key " + dir + "/k.pem " + ver + " -www -quiet") { RedirectStandardOutput = true, RedirectStandardError = true });
                procs.Add(p);
                Thread.Sleep(700);
                var resumed = new List<bool>();
                for (int i = 0; i < 3; i++)
                {
                    using (var tcp = new TcpClient("127.0.0.1", port))
                    using (var tls = ManagedTlsConnection.Connect(tcp.GetStream(), "localhost", root, true))
                    {
                        byte[] w = Encoding.ASCII.GetBytes("GET / HTTP/1.0\r\n\r\n");
                        tls.Stream.Write(w, 0, w.Length);
                        tls.Stream.Read(new byte[100], 0, 100);
                        resumed.Add(tls.Resumed);
                    }
                }
                Console.WriteLine("   " + ver + ": resumed per connection = " + string.Join(",", resumed));
                if (ver == "-tls1_2")
                    Check(!resumed[0] && resumed[1] && resumed[2], "TLS 1.2: 2nd and 3rd handshake resume the session");
                else
                    Check(!resumed[0] && !resumed[1], "TLS 1.3: BouncyCastle 2.7.0 offers no resumable session: always a full verified handshake");

                // Separate servers make handshakes overlap instead of queuing in
                // openssl s_server's single-connection loop.
                int parallelFailures = 0;
                var parallel = new List<Thread>();
                for (int worker = 0; worker < 4; worker++)
                {
                    int workerPort = port + (ver == "-tls1_2" ? 100 : 200) + worker;
                    procs.Add(Process.Start(new ProcessStartInfo("openssl", "s_server -accept " + workerPort + " -cert " + dir + "/c.pem -key " + dir + "/k.pem " + ver + " -www -quiet") { RedirectStandardOutput = true, RedirectStandardError = true }));
                    parallel.Add(new Thread(() =>
                    {
                        try
                        {
                            for (int request = 0; request < 4; request++)
                            {
                                using (var tcp = new TcpClient("127.0.0.1", workerPort))
                                {
                                    tcp.ReceiveTimeout = 5000;
                                    tcp.SendTimeout = 5000;
                                    using (var tls = ManagedTlsConnection.Connect(tcp.GetStream(), "localhost", root, false))
                                    {
                                        byte[] w = Encoding.ASCII.GetBytes("GET / HTTP/1.0\r\n\r\n");
                                        tls.Stream.Write(w, 0, w.Length);
                                        byte[] response = new byte[100];
                                        int count = tls.Stream.Read(response, 0, response.Length);
                                        if (count == 0 || !Encoding.ASCII.GetString(response, 0, count).StartsWith("HTTP/"))
                                            Interlocked.Increment(ref parallelFailures);
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine("   parallel TLS: " + ex.Message);
                            Interlocked.Increment(ref parallelFailures);
                        }
                    }));
                }
                Thread.Sleep(500);
                foreach (var worker in parallel) worker.Start();
                foreach (var worker in parallel) worker.Join();
                Check(parallelFailures == 0, ver + ": 4 workers x 4 simultaneous TLS requests", "failures " + parallelFailures);

                if (ver == "-tls1_2")
                {
                    // Same server, other host name: the cached session must not be used and the host check must fail.
                    bool threw = false;
                    try
                    {
                        using (var tcp = new TcpClient("127.0.0.1", port))
                        using (var tls = ManagedTlsConnection.Connect(tcp.GetStream(), "other.example", root, true)) { }
                    }
                    catch { threw = true; }
                    Check(threw, "a session cached for 'localhost' is not used for another host name (full verification rejects it)");
                    // Without the extra root the same server is untrusted, with a warm cache for that root.
                    threw = false;
                    try
                    {
                        using (var tcp = new TcpClient("127.0.0.1", port))
                        using (var tls = ManagedTlsConnection.Connect(tcp.GetStream(), "localhost", null, true)) { }
                    }
                    catch { threw = true; }
                    Check(threw, "a session cached under an extra trusted root is not used when that root is not given");
                    Check(TlsSessionCache.Count <= TlsSessionCache.MaxEntries, "cache bounded");
                }
            }
        }
        finally
        {
            foreach (Process p in procs) { try { p.Kill(); } catch { } }
            try { Directory.Delete(dir, true); } catch { }
            TlsSessionCache.Clear();
        }
    }

    private static string PemToDer(string pemPath)
    {
        string t = File.ReadAllText(pemPath);
        int a = t.IndexOf("-----BEGIN CERTIFICATE-----") + 27, b = t.IndexOf("-----END CERTIFICATE-----");
        string der = pemPath + ".der";
        File.WriteAllBytes(der, Convert.FromBase64String(t.Substring(a, b - a).Replace("\n", "").Replace("\r", "")));
        return der;
    }

    private static int Run(string exe, string args, string unused)
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo(exe, args) { RedirectStandardOutput = true, RedirectStandardError = true });
            p.WaitForExit();
            return p.ExitCode;
        }
        catch { return -1; }
    }

    // ------------------------------------------------------------------ real HTTPS (needs the internet)

    private static void TestNetwork()
    {
        Section("real HTTPS: keep-alive");
        IPAddress ip = null;
        try { foreach (IPAddress a in Dns.GetHostAddresses("en.wikipedia.org")) if (a.AddressFamily == AddressFamily.InterNetwork) { ip = a; break; } }
        catch { }
        if (ip == null) { Console.WriteLine("   (offline: skipped)"); return; }

        HttpConnectionPool.CloseAll();
        long c0 = HttpConnectionPool.TcpConnects, f0 = HttpConnectionPool.TlsFullHandshakes, r0 = HttpConnectionPool.TlsResumedHandshakes, u0 = HttpConnectionPool.ReusedConnections;
        string[] urls = { "https://en.wikipedia.org/wiki/WebP", "https://en.wikipedia.org/wiki/PNG", "https://en.wikipedia.org/wiki/Poland" };
        var o = new HttpDownloadOptions { ReuseConnections = true, ComputeSha256 = false, TimeoutMs = 20000, MaxBytes = 3L * 1024 * 1024, UserAgent = "Mozilla/5.0 (compatible; HttpClientSmoke)", DnsResolver = h => ip.ToString() };
        foreach (string u in urls)
        {
            var tm = new HttpTimings();
            o.Timings = tm;
            var r = Get(u, o, out byte[] d);
            Console.WriteLine("   " + u + " -> " + (r.Success ? "ok " + d.Length + " B" : r.Error) + " | connects " + tm.Connects + " tls " + tm.TlsHandshakes + " resumed " + tm.TlsResumed + " reused " + tm.Reused);
            Check(r.Success && d.Length > 1000, "HTTPS GET " + u, r.Error);
        }
        Check(HttpConnectionPool.TcpConnects - c0 == 1, "3 HTTPS requests: 1 TCP connect", "" + (HttpConnectionPool.TcpConnects - c0));
        Check(HttpConnectionPool.TlsFullHandshakes - f0 == 1, "3 HTTPS requests: 1 TLS handshake", "" + (HttpConnectionPool.TlsFullHandshakes - f0));
        Check(HttpConnectionPool.ReusedConnections - u0 == 2, "2 requests reused the connection");

    }

    private static long TlsMs(HttpTimings t) { return t.TlsMs; }
}
