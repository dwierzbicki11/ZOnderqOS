#nullable disable
using System;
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
        public const long MaxPageBytes = 3L * 1024 * 1024;
        public const string UserAgent = "Mozilla/5.0 (compatible; ZonderqOS-Web/0.1; text browser)";

        /// <summary>Loads <paramref name="url"/>; with <paramref name="postBody"/> it is a form POST.</summary>
        public static WebPage Load(WebUrl url, string postBody = null)
        {
            if (url == null)
                return WebPage.Error(null, "Invalid address", "The address could not be understood.");
            if (url.IsAbout)
                return WebPage.About(url);

            long start = Stopwatch.GetTimestamp();
            var timings = new HttpTimings();
            var options = new HttpDownloadOptions
            {
                ComputeSha256 = false,  // only OTA updates need the body's digest
                Timings = timings,
                AllowInsecureHttp = true,
                MaxBytes = MaxPageBytes,
                MaxRedirects = 8,
                TimeoutMs = 20000,
                UserAgent = UserAgent,
                PostBody = postBody,
                // The system DNS client (cache + DHCP-provided server); the .NET
                // Dns fallback in HttpStreamClient does not resolve on Cosmos.
                DnsResolver = global::ZonderqOS.Network.ResolveDns
            };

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

            if (result == null || !result.Success || data == null)
            {
                string why = result == null ? "No response." : result.Error;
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
                p.LoadMs = Ms(start);
                p.LoadTiming =
                    "DNS " + Sec(timings.DnsMs) + ", connect " + Sec(timings.ConnectMs) +
                    (timings.TlsMs > 0 ? ", TLS " + Sec(timings.TlsMs) : string.Empty) +
                    ", server " + Sec(timings.WaitMs) + ", download " + Sec(timings.BodyMs) +
                    (timings.Hops > 1 ? " (" + timings.Hops + " requests)" : string.Empty) +
                    ", decode " + Sec(decodeMs) + ", parse " + Sec(parseMs);
                return p;
            }

            return WebPage.Error(finalUrl, "Cannot show this file",
                "The server sent " + (contentType.Length > 0 ? contentType : "an unknown type") + " (" + data.Length +
                " bytes). The browser shows HTML and text pages.");
        }

        private static long Ms(long since) => (Stopwatch.GetTimestamp() - since) * 1000 / Stopwatch.Frequency;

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
