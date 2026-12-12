#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using ZonderqOS.SystemCore.Networking;

namespace ZonderqOS.Web
{
    /// <summary>
    /// Loads a page for the browser over the system HTTP/HTTPS client
    /// (HttpStreamClient: DNS, TCP, managed TLS 1.2/1.3, redirects, chunked
    /// bodies). HTML and plain text are shown; other types get an info page.
    /// </summary>
    public static class WebFetcher
    {
        static WebFetcher()
        {
            // Cookie diagnostics (names and reasons, never values) go to the system log.
            WebCookieJar.LogSink = msg =>
            {
                global::ZonderqOS.SystemLogger.LogBuffered(global::ZonderqOS.SystemLogLevel.Debug, "WEB-COOKIE", msg);
#if !ZONDERQ_ARCH_ARM64
                // Also on the serial port so the QEMU tests can read it (names and reasons only, never values).
                global::ZonderqOS.Platform.X64.SerialMemoryTelemetry.WriteAscii("[WEB_COOKIE] " + msg + "\n");
#endif
            };
        }

        public const long MaxPageBytes = 3L * 1024 * 1024;
        public const string UserAgent = "Mozilla/5.0 (compatible; ZonderqOS-Web/0.1; text browser)";

        /// <summary>Loads <paramref name="url"/>; with <paramref name="postBody"/> it is a form POST.</summary>
        public enum RequestKind { Page, StyleSheet, Image }

        /// <summary>
        /// The one place the browser's HTTP options are made (page, style sheets, images).
        /// <paramref name="pageUrl"/> is the page itself for a navigation, else the page the
        /// subresource belongs to (its host is the "site for cookies").
        /// </summary>
        internal static HttpDownloadOptions NewOptions(RequestKind kind, WebUrl pageUrl, long maxBytes, HttpCancellation cancel)
        {
            var options = new HttpDownloadOptions
            {
                ComputeSha256 = false,  // only OTA updates need the body's digest
                Cancellation = cancel,
                AllowInsecureHttp = true,
                MaxBytes = maxBytes,
                MaxRedirects = kind == RequestKind.Page ? 8 : 4,
                TimeoutMs = kind == RequestKind.Page ? 20000 : 15000,
                UserAgent = UserAgent,
                // The system DNS client (cache + DHCP-provided server); the .NET
                // Dns fallback in HttpStreamClient does not resolve on Cosmos.
                DnsResolver = global::ZonderqOS.Network.ResolveDns,
                IsTopLevelNavigation = kind == RequestKind.Page,
                Cookies = WebCookieJar.Shared,
                SiteForCookies = kind == RequestKind.Page ? null : pageUrl?.Host
            };
            options.ReuseConnections = true;   // persistent connections from the bounded pool
            if (kind == RequestKind.Image)
                options.Accept = "image/webp,image/png,image/jpeg,image/gif;q=0.9,*/*;q=0.5";
            return options;
        }

        public static WebPage Load(WebUrl url, string postBody = null, HttpCancellation cancel = null)
            => Load(url, postBody, cancel, out _);

        /// <summary>
        /// Like <see cref="Load(WebUrl, string, HttpCancellation)"/>; when the response is a file the browser
        /// cannot show (or a GET larger than a page may be), <paramref name="offer"/> says what to save and the
        /// returned page only tells the user the file goes to the Downloads folder.
        /// </summary>
        public static WebPage Load(WebUrl url, string postBody, HttpCancellation cancel, out WebDownloadOffer offer)
        {
            offer = null;
            if (url == null)
                return WebPage.Error(null, "Invalid address", "The address could not be understood.");
            if (url.IsAbout)
                return WebPage.About(url);

            long start = Stopwatch.GetTimestamp();
            var timings = new HttpTimings();
            HttpDownloadOptions options = NewOptions(RequestKind.Page, url, MaxPageBytes, cancel);
            options.Timings = timings;
            options.PostBody = postBody;

            HttpDownloadResult result;
            byte[] data;
            try
            {
                result = HttpStreamClient.DownloadBytes(url.DocumentUrl, options, out data);
            }
            catch (Exception ex)
            {
                return WebPage.Error(url, "Could not load the page", ex.Message);
            }

            // After redirects, links resolve against the final address.
            WebUrl finalUrl = url;
            if (result != null && !string.IsNullOrEmpty(result.FinalUrl) && WebUrl.TryParse(result.FinalUrl, out WebUrl f))
                finalUrl = url.Fragment != null && f.Fragment == null ? f.Resolve("#" + url.Fragment) : f;

            if (result != null && result.Error == HttpCancellation.CancelledError)
                return null; // stopped by a newer navigation, Stop or closing the window

            if (result == null || !result.Success || data == null)
            {
                string why = result == null ? "No response." : result.Error;
                if (result != null && result.StatusCode == 200 && postBody == null && IsSizeLimitError(why))
                {
                    // Too big for a page: the user's choice is to save it (streamed, up to the download limit).
                    offer = new WebDownloadOffer { Url = finalUrl, Data = null, ContentType = string.Empty };
                    return DownloadNotice(finalUrl, null);
                }
                if (result != null && result.StatusCode >= 400)
                    return WebPage.Error(finalUrl, "HTTP " + result.StatusCode + " " + StatusText(result.StatusCode), why);
                return WebPage.Error(finalUrl, "Could not load the page", string.IsNullOrEmpty(why) ? "Unknown network error." : why);
            }

            string contentType = (result.ContentType ?? string.Empty).ToLowerInvariant();
            string headerCharset = WebTextDecoder.CharsetFromContentType(contentType);
            bool html = contentType.Length == 0 || contentType.StartsWith("text/html") ||
                        contentType.StartsWith("application/xhtml");
            bool text = contentType.StartsWith("text/") || contentType.StartsWith("application/json") ||
                        contentType.StartsWith("application/xml") || contentType.StartsWith("application/javascript");

            if (html || text)
            {
                long t = Stopwatch.GetTimestamp();
                string decoded = WebTextDecoder.Decode(data, headerCharset, out string used);
                long decodeMs = Ms(t);
                t = Stopwatch.GetTimestamp();
                WebPage p = html
                    ? WebPage.FromHtml(finalUrl, decoded, used, data.Length)
                    : WebPage.FromPlainText(finalUrl, decoded, used, data.Length);
                long parseMs = Ms(t);
                data = null;     // the raw bytes are no longer needed while style sheets load
                decoded = null;

                string cssTiming = string.Empty;
                if (html && p.HasStyles)
                {
                    t = Stopwatch.GetTimestamp();
                    List<CssStyleSheet> sheets = LoadStyleSheets(p, finalUrl, cancel, out int fetched, out int cached);
                    if (sheets == null)
                        return null; // cancelled
                    p.StyleSheets = sheets;
                    cssTiming = ", css " + Sec(Ms(t)) + " (" + fetched + " fetched" + (cached > 0 ? ", " + cached + " cached" : string.Empty) + ")";
                }
                p.LoadMs = Ms(start);
                p.LoadTiming =
                    "DNS " + Sec(timings.DnsMs) + ", connect " + Sec(timings.ConnectMs) +
                    (timings.TlsMs > 0 ? ", TLS " + Sec(timings.TlsMs) : string.Empty) +
                    ", server " + Sec(timings.WaitMs) + ", download " + Sec(timings.BodyMs) +
                    (timings.Hops > 1 ? " (" + timings.Hops + " requests)" : string.Empty) +
                    ", decode " + Sec(decodeMs) + ", parse " + Sec(parseMs) + cssTiming +
                    ", page conn " + timings.Connects + " tls " + timings.TlsHandshakes + (timings.Reused > 0 ? " reused " + timings.Reused : string.Empty);
                return p;
            }

            // An image opened by its own address: a page holding just that image, from the
            // bytes already downloaded (a data: URI, so it is not fetched twice).
            WebImageFormat imageFormat = WebImageCodec.Sniff(data);
            if (data.Length <= MaxImageBytes && imageFormat != WebImageFormat.Unknown &&
                imageFormat != WebImageFormat.Svg && imageFormat != WebImageFormat.Bmp)
            {
                string mime = imageFormat == WebImageFormat.Jpeg ? "image/jpeg" : imageFormat == WebImageFormat.Png ? "image/png" :
                              imageFormat == WebImageFormat.Gif ? "image/gif" : "image/webp";
                string name = finalUrl.Path ?? string.Empty;
                int slash = name.LastIndexOf('/');
                if (slash >= 0) name = name.Substring(slash + 1);
                if (name.Length == 0) name = finalUrl.Host;
                WebImageCodec.ReadSize(data, out int iw, out int ih);
                string title = WebPage.Escape(name) + (iw > 0 ? " (" + iw + " x " + ih + ")" : string.Empty);
                string imageHtml = "<!DOCTYPE html><html><head><title>" + title + "</title></head><body>" +
                                   "<img src=\"data:" + mime + ";base64," + Convert.ToBase64String(data) + "\" alt=\"" +
                                   WebPage.Escape(name) + "\"></body></html>";
                data = null;
                WebPage imagePage = WebPage.FromHtml(finalUrl, imageHtml, "utf-8", imageHtml.Length);
                imagePage.LoadMs = Ms(start);
                imagePage.LoadTiming = "DNS " + Sec(timings.DnsMs) + ", connect " + Sec(timings.ConnectMs) +
                    (timings.TlsMs > 0 ? ", TLS " + Sec(timings.TlsMs) : string.Empty) +
                    ", download " + Sec(timings.BodyMs) + ", image " + mime;
                return imagePage;
            }

            if (postBody == null)
            {
                offer = new WebDownloadOffer { Url = finalUrl, Data = data, ContentType = contentType };
                return DownloadNotice(finalUrl, contentType);
            }
            return WebPage.Error(finalUrl, "Cannot show this file",
                "The server sent " + (contentType.Length > 0 ? contentType : "an unknown type") + " (" + data.Length +
                " bytes). The browser shows HTML and text pages.");
        }

        private static bool IsSizeLimitError(string why)
            => why != null && (why.StartsWith("Remote file (", StringComparison.Ordinal) ||
                               why.StartsWith("Response body exceeded", StringComparison.Ordinal) ||
                               why.StartsWith("Chunked body exceeded", StringComparison.Ordinal));

        /// <summary>The page shown in the tab while a file is saved (the download itself is on the Downloads list).</summary>
        private static WebPage DownloadNotice(WebUrl url, string contentType)
        {
            string name = WebDownloadNames.FromUrl(url, contentType);
            string html = "<html><head><title>Download: " + WebPage.Escape(name) + "</title></head><body>" +
                "<h1>Download</h1><p>The browser cannot show this file, so it is saved to your Downloads folder as <b>" +
                WebPage.Escape(name) + "</b> (Ctrl+J shows the list). It is never opened or run automatically.</p>" +
                "<p>Address: <code>" + WebPage.Escape(url.ToString()) + "</code></p>" +
                "<p><a href=\"about:home\">Go to the start page</a></p></body></html>";
            return WebPage.FromHtml(url, html, "utf-8", html.Length);
        }

        private static long Ms(long since) => (Stopwatch.GetTimestamp() - since) * 1000 / Stopwatch.Frequency;

        // ---- images -----------------------------------------------------------

        public const long MaxImageBytes = 2L * 1024 * 1024;

        /// <summary>
        /// Loads the page's pending images one by one, in document order, until none is left
        /// or the load is cancelled. <paramref name="onImage"/> runs after each one.
        /// Transparent pixels are laid over <paramref name="background"/>.
        /// </summary>
        public static void LoadImages(WebPage page, uint background, HttpCancellation cancel, Action onImage)
        {
            WebImageSet set = page.Images;
            int loaded = 0, failed = 0;
            long started = Stopwatch.GetTimestamp();
            long connects0 = HttpConnectionPool.TcpConnects, tls0 = HttpConnectionPool.TlsFullHandshakes + HttpConnectionPool.TlsResumedHandshakes;
            long requests0 = HttpConnectionPool.Requests, reused0 = HttpConnectionPool.ReusedConnections;
            WebImage img;
            while ((img = set.NextPending()) != null)
            {
                if (cancel != null && cancel.IsCancelled)
                    return;
                byte[] data = img.InlineData;
                string error = null;
                if (data == null)
                {
                    HttpDownloadOptions options = NewOptions(RequestKind.Image, page.Url, MaxImageBytes, cancel);
                    try
                    {
                        HttpDownloadResult r = HttpStreamClient.DownloadBytes(img.Url.DocumentUrl, options, out data);
                        if (r != null && r.Error == HttpCancellation.CancelledError)
                            return;
                        if (r == null || !r.Success || data == null)
                        {
                            error = r?.Error ?? "download failed";
                            data = null;
                        }
                    }
                    catch (Exception ex)
                    {
                        error = ex.Message;
                        data = null;
                    }
                }
                if (cancel != null && cancel.IsCancelled)
                    return;
                if (data == null)
                {
                    img.FailReason = error;
                    img.State = WebImageState.Failed;
                    set.Touch();
                    failed++;
                }
                else if (WebImageLoader.Finish(set, img, data, background))
                    loaded++;
                else
                    failed++;
                data = null;
                onImage?.Invoke();
            }
            ImageSummary = loaded + failed == 0 ? string.Empty
                : "images " + loaded + (failed > 0 ? " (+" + failed + " not shown)" : string.Empty) + " in " + Sec(Ms(started)) +
                  " (conn " + (HttpConnectionPool.TcpConnects - connects0) + " tls " + (HttpConnectionPool.TlsFullHandshakes + HttpConnectionPool.TlsResumedHandshakes - tls0) +
                  " reqs " + (HttpConnectionPool.Requests - requests0) + " reused " + (HttpConnectionPool.ReusedConnections - reused0) + ")";
        }

        /// <summary>The last LoadImages run, for the status bar.</summary>
        public static volatile string ImageSummary = string.Empty;

        // ---- style sheets -----------------------------------------------------

        public const int MaxLinkedSheets = 6;
        public const long MaxSheetBytes = 1024 * 1024;
        /// <summary>Parsed linked sheets kept between pages (a site's sheets are the same on every page).</summary>
        public const long SheetCacheBudgetBytes = 4L * 1024 * 1024;

        private static readonly object SheetLock = new object();
        private static readonly List<KeyValuePair<string, CssStyleSheet>> SheetCache = new List<KeyValuePair<string, CssStyleSheet>>();

        /// <summary>
        /// The page's sheets in document order: inline ones parsed, linked ones from the
        /// cache or downloaded (at most MaxLinkedSheets). Null when the load was cancelled.
        /// A sheet that fails to load is left out.
        /// </summary>
        private static List<CssStyleSheet> LoadStyleSheets(WebPage page, WebUrl baseUrl, HttpCancellation cancel, out int fetched, out int cached)
        {
            fetched = 0;
            cached = 0;
            var sheets = new List<CssStyleSheet>();
            int linked = 0;
            foreach (HtmlStyleSource src in page.Document.StyleSources)
            {
                if (cancel != null && cancel.IsCancelled)
                    return null;
                if (src.Text != null)
                {
                    sheets.Add(CssStyleSheet.Parse(src.Text));
                    continue;
                }
                if (linked >= MaxLinkedSheets)
                    continue;
                WebUrl url = baseUrl?.Resolve(src.Href);
                if (url == null || url.IsAbout)
                    continue;
                linked++;
                string key = url.DocumentUrl;
                CssStyleSheet sheet = CachedSheet(key);
                if (sheet != null)
                {
                    cached++;
                    sheets.Add(sheet);
                    continue;
                }
                HttpDownloadOptions options = NewOptions(RequestKind.StyleSheet, page.Url, MaxSheetBytes, cancel);
                HttpDownloadResult r;
                byte[] data;
                try
                {
                    r = HttpStreamClient.DownloadBytes(key, options, out data);
                }
                catch
                {
                    continue;
                }
                if (r != null && r.Error == HttpCancellation.CancelledError)
                    return null;
                if (r == null || !r.Success || data == null)
                    continue;
                string type = (r.ContentType ?? string.Empty).ToLowerInvariant();
                if (type.Length > 0 && !type.StartsWith("text/css") && !type.StartsWith("text/plain"))
                    continue;
                string css = WebTextDecoder.Decode(data, WebTextDecoder.CharsetFromContentType(type) ?? "utf-8", out _);
                sheet = CssStyleSheet.Parse(css);
                fetched++;
                sheets.Add(sheet);
                RememberSheet(key, sheet);
            }
            return sheets;
        }

        private static CssStyleSheet CachedSheet(string key)
        {
            lock (SheetLock)
            {
                for (int i = 0; i < SheetCache.Count; i++)
                {
                    if (SheetCache[i].Key != key)
                        continue;
                    KeyValuePair<string, CssStyleSheet> hit = SheetCache[i];
                    SheetCache.RemoveAt(i);
                    SheetCache.Add(hit);   // most recently used last
                    return hit.Value;
                }
                return null;
            }
        }

        private static void RememberSheet(string key, CssStyleSheet sheet)
        {
            if (sheet.EstimatedBytes > SheetCacheBudgetBytes / 2)
                return;
            lock (SheetLock)
            {
                sheet.Shared = true;
                SheetCache.Add(new KeyValuePair<string, CssStyleSheet>(key, sheet));
                long total = 0;
                foreach (var e in SheetCache) total += e.Value.EstimatedBytes;
                while (total > SheetCacheBudgetBytes && SheetCache.Count > 1)
                {
                    total -= SheetCache[0].Value.EstimatedBytes;
                    SheetCache.RemoveAt(0);
                }
            }
        }

        /// <summary>Memory held by the style sheet cache.</summary>
        public static long SheetCacheBytes
        {
            get
            {
                lock (SheetLock)
                {
                    long total = 0;
                    foreach (var e in SheetCache) total += e.Value.EstimatedBytes;
                    return total;
                }
            }
        }

        /// <summary>Milliseconds as seconds with one decimal ("2.3 s"), without culture formatting.</summary>
        public static string Sec(long ms)
        {
            if (ms < 0) ms = 0;
            return (ms / 1000) + "." + (ms % 1000 / 100) + " s";
        }

        private static string StatusText(int code)
        {
            switch (code)
            {
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 410: return "Gone";
                case 429: return "Too Many Requests";
                case 500: return "Internal Server Error";
                case 502: return "Bad Gateway";
                case 503: return "Service Unavailable";
                case 504: return "Gateway Timeout";
                default: return string.Empty;
            }
        }
    }
}
