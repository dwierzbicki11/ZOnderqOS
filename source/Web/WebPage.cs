#nullable disable
using System;
using System.Text;

namespace ZonderqOS.Web
{
    /// <summary>A loaded page: its document and a layout cached per width.</summary>
    public sealed class WebPage
    {
        public WebUrl Url { get; }
        public string Title { get; }
        public HtmlDocument Document { get; }
        public string Charset { get; }
        public long Bytes { get; }
        public bool IsError { get; }
        /// <summary>Where the load time went, e.g. "DNS 0.1 s, TLS 2.0 s, download 3.4 s, parse 1.2 s" ("" for built-in pages).</summary>
        public string LoadTiming { get; set; } = string.Empty;
        /// <summary>Total milliseconds from the start of the request until the page was parsed.</summary>
        public long LoadMs { get; set; }
        /// <summary>Milliseconds the first layout took (built on the loading thread).</summary>
        public long LayoutMs { get; set; }

        private WebForms _forms;
        private WebLayout _layout;
        private int _layoutWidth = -1;

        private WebPage(WebUrl url, HtmlDocument doc, string charset, long bytes, bool isError)
        {
            Url = url;
            Document = doc;
            Charset = charset;
            Bytes = bytes;
            IsError = isError;
            string title = WebText.ToDisplayable(doc.Title);
            Title = title.Length > 0 ? title : (url != null ? url.Host.Length > 0 ? url.Host : url.ToString() : "Untitled");
        }

        /// <summary>The page's forms and the state of their controls (kept across relayouts).</summary>
        public WebForms Forms => _forms ?? (_forms = WebForms.Build(Document));

        public WebLayout GetLayout(int width, IWebTextMeasurer measurer)
        {
            if (_layout == null || _layoutWidth != width)
            {
                _layout = WebLayoutEngine.Build(Document, Url, width, measurer, Forms);
                _layoutWidth = width;
            }
            return _layout;
        }

        public static WebPage FromHtml(WebUrl url, string html, string charset, long bytes)
            => new WebPage(url, HtmlParser.Parse(html), charset, bytes, false);

        public static WebPage FromPlainText(WebUrl url, string text, string charset, long bytes)
            => new WebPage(url, HtmlParser.Parse("<pre>" + Escape(text) + "</pre>"), charset, bytes, false);

        public static WebPage Error(WebUrl url, string heading, string detail)
        {
            string html =
                "<html><head><title>" + Escape(heading) + "</title></head><body>" +
                "<h1>" + Escape(heading) + "</h1>" +
                "<p>" + Escape(detail) + "</p>" +
                (url != null && !url.IsAbout ? "<p>Address: <code>" + Escape(url.ToString()) + "</code></p>" : string.Empty) +
                "<ul><li>Check the address for typing errors.</li>" +
                "<li>Check the network connection in Network Center.</li>" +
                "<li><a href=\"about:home\">Go to the start page</a></li></ul>" +
                "</body></html>";
            return new WebPage(url, HtmlParser.Parse(html), "utf-8", 0, true);
        }

        /// <summary>Built-in pages: about:home, about:blank, about:help.</summary>
        public static WebPage About(WebUrl url)
        {
            string html;
            switch (url.Path)
            {
                case "blank":
                    html = "<html><head><title>New tab</title></head><body></body></html>";
                    break;
                case "help":
                    html = HelpPage;
                    break;
                case "home":
                    html = HomePage;
                    break;
                default:
                    return Error(url, "Page not found", "ZonderqOS has no built-in page called about:" + url.Path + ".");
            }
            return new WebPage(url, HtmlParser.Parse(html), "utf-8", html.Length, false);
        }

        public static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            var sb = new StringBuilder(s.Length + 16);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append("&quot;"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        private const string HomePage =
            "<html><head><title>Start page</title></head><body>" +
            "<h1>ZonderqOS Web</h1>" +
            "<p>Type an address in the bar above and press Enter, or search the web:</p>" +
            "<form action=\"https://lite.duckduckgo.com/lite/\" method=\"get\">" +
            "<input type=\"text\" name=\"q\" size=\"44\" placeholder=\"Search with DuckDuckGo\"> " +
            "<input type=\"submit\" value=\"Search\"></form>" +
            "<h2>Start here</h2>" +
            "<ul>" +
            "<li><a href=\"https://lite.duckduckgo.com/lite/\">DuckDuckGo Lite</a> - web search</li>" +
            "<li><a href=\"https://en.m.wikipedia.org/wiki/Main_Page\">Wikipedia (English)</a></li>" +
            "<li><a href=\"https://pl.m.wikipedia.org/wiki/Wikipedia:Strona_g%C5%82%C3%B3wna\">Wikipedia (polski)</a></li>" +
            "<li><a href=\"https://text.npr.org/\">NPR text-only news</a></li>" +
            "<li><a href=\"https://lite.cnn.com/\">CNN Lite</a></li>" +
            "<li><a href=\"https://news.ycombinator.com/\">Hacker News</a></li>" +
            "<li><a href=\"https://github.com/dwierzbicki11/ZOnderqOS\">ZonderqOS on GitHub</a></li>" +
            "<li><a href=\"http://example.com/\">example.com</a> - a simple test page over plain HTTP</li>" +
            "</ul>" +
            "<h2>Keys</h2>" +
            "<ul>" +
            "<li><b>Ctrl+L</b> or <b>F6</b> - edit the address</li>" +
            "<li><b>Alt+Left</b> / <b>Alt+Right</b> or <b>Backspace</b> - back / forward</li>" +
            "<li><b>F5</b> - reload, <b>Esc</b> - stop</li>" +
            "<li><b>Up</b>, <b>Down</b>, <b>Page Up</b>, <b>Page Down</b>, <b>Space</b>, <b>Home</b>, <b>End</b> - scroll</li>" +
            "<li><b>Tab</b> - next form field, <b>Enter</b> in a field - send the form</li>" +
            "</ul>" +
            "<p><a href=\"about:help\">What this browser can and cannot do</a></p>" +
            "</body></html>";

        private const string HelpPage =
            "<html><head><title>About ZonderqOS Web</title></head><body>" +
            "<h1>About ZonderqOS Web</h1>" +
            "<p>A small, fast text browser built into ZonderqOS.</p>" +
            "<h2>Supported</h2>" +
            "<ul><li>HTTP and HTTPS (TLS 1.2/1.3), redirects</li>" +
            "<li>HTML text, headings, paragraphs, lists, quotes, tables, preformatted text</li>" +
            "<li>Links, history, anchors (#section)</li>" +
            "<li>Forms: text fields, check boxes, lists and buttons, sent with GET or POST</li>" +
            "<li>UTF-8, ISO-8859-2 and Windows-1250 pages (Polish letters)</li></ul>" +
            "<h2>Not yet</h2>" +
            "<ul><li>CSS styling and images</li><li>JavaScript (not planned)</li><li>Downloads and cookies</li></ul>" +
            "<p><a href=\"about:home\">Back to the start page</a></p>" +
            "</body></html>";
    }
}
