using System;
using System.Collections.Generic;
using System.Text;
using System.IO;
using System.Diagnostics;
using ZonderqOS.Web;

// Host tests for the ZonderqOS browser engine (source/Web): HTML parsing,
// character references and encodings, URL resolution, layout and hit testing.
internal static class Program
{
    private static int _checks;
    private static int _failures;

    private static void Check(bool ok, string what)
    {
        _checks++;
        if (!ok)
        {
            _failures++;
            Console.WriteLine("FAIL: " + what);
        }
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        bool ok = EqualityComparer<T>.Default.Equals(expected, actual);
        Check(ok, what + " (expected '" + expected + "', got '" + actual + "')");
    }

    /// <summary>Fixed-pitch stand-in for the system font: 7 px per char at Body.</summary>
    private sealed class FakeMeasurer : IWebTextMeasurer
    {
        private static readonly int[] CharW = { 6, 7, 9, 12 };
        private static readonly int[] LineH = { 13, 16, 20, 26 };
        public int Width(string text, WebFont font) => text.Length * CharW[(int)font];
        public int LineHeight(WebFont font) => LineH[(int)font];
    }

    private static readonly FakeMeasurer M = new FakeMeasurer();

    /// <summary>
    /// dotnet run -- dump FILE.html [URL] [LINES]: lays out a saved page at 840 px and
    /// prints its first lines (links in [brackets]), to check real pages without QEMU.
    /// </summary>
    private static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "perf") return BrowserAuditTests.Perf();
        if (args.Length >= 2 && args[0] == "imgcheck")
        {
            // imgcheck file... : decode each and compare with file.rgb (raw RGB from a reference decoder).
            foreach (string f in args[1..])
            {
                byte[] data = File.ReadAllBytes(f);
                var sw = Stopwatch.StartNew();
                WebBitmap bmp = WebImageCodec.Decode(data);
                long ms = sw.ElapsedMilliseconds;
                if (bmp == null) { Console.WriteLine($"{Path.GetFileName(f)}: NOT DECODED"); continue; }
                if (File.Exists(f + ".rgba"))
                {
                    byte[] rgba = File.ReadAllBytes(f + ".rgba");
                    if (rgba.Length != bmp.Width * bmp.Height * 4) { Console.WriteLine($"{Path.GetFileName(f)}: {bmp.Width}x{bmp.Height} size differs from the reference"); continue; }
                    long s4 = 0; int m4 = 0;
                    for (int i = 0; i < bmp.Width * bmp.Height; i++)
                    {
                        uint p = (uint)bmp.Pixels[i];
                        int[] mine = { (int)((p >> 16) & 0xFF), (int)((p >> 8) & 0xFF), (int)(p & 0xFF), (int)(p >> 24) };
                        int a = rgba[i * 4 + 3];
                        for (int ch = 0; ch < 4; ch++)
                        {
                            if (ch < 3 && a == 0) continue; // colour under full transparency does not matter
                            int diff = Math.Abs(mine[ch] - rgba[i * 4 + ch]);
                            s4 += diff; if (diff > m4) m4 = diff;
                        }
                    }
                    Console.WriteLine($"{Path.GetFileName(f)}: {bmp.Width}x{bmp.Height} {ms} ms mean={s4 / (4.0 * bmp.Width * bmp.Height):F3} max={m4}");
                    continue;
                }
                byte[] rgb = File.Exists(f + ".rgb") ? File.ReadAllBytes(f + ".rgb") : null;
                if (rgb == null || rgb.Length != bmp.Width * bmp.Height * 3) { Console.WriteLine($"{Path.GetFileName(f)}: {bmp.Width}x{bmp.Height} no/odd reference"); continue; }
                long sum = 0; int max = 0, transparent = 0;
                for (int i = 0; i < bmp.Width * bmp.Height; i++)
                {
                    uint p = (uint)bmp.Pixels[i];
                    if (p >> 24 == 0) { transparent++; continue; }
                    for (int ch = 0; ch < 3; ch++)
                    {
                        int mine = (int)((p >> (16 - ch * 8)) & 0xFF);
                        int diff = Math.Abs(mine - rgb[i * 3 + ch]);
                        sum += diff; if (diff > max) max = diff;
                    }
                }
                Console.WriteLine($"{Path.GetFileName(f)}: {bmp.Width}x{bmp.Height} {ms} ms mean={sum / (3.0 * bmp.Width * bmp.Height):F2} max={max} transparent={transparent}");
            }
            return 0;
        }
        if (args.Length >= 5 && args[0] == "svgraw")
            return SvgTests.RenderRaw(args);
        if (args.Length >= 2 && args[0] == "ydump") return LayoutTests.YDump(args);
        if (args.Length >= 2 && args[0] == "dump")
        {
            byte[] data = System.IO.File.ReadAllBytes(args[1]);
            WebUrl.TryParse(args.Length > 2 ? args[2] : "http://localhost/", out WebUrl u);
            int max = args.Length > 3 ? int.Parse(args[3]) : 120;
            // Further arguments: CSS files standing in for the page's <link>ed sheets
            // (READER=1 in the environment lays out without styles).
            var external = new List<CssStyleSheet>();
            long tCss = long.MaxValue;
            for (int r = 0; r < 3; r++)
            {
                var csw = System.Diagnostics.Stopwatch.StartNew();
                external.Clear();
                for (int k = 4; k < args.Length; k++)
                    external.Add(CssStyleSheet.Parse(System.IO.File.ReadAllText(args[k])));
                tCss = Math.Min(tCss, csw.ElapsedTicks);
            }
            bool styled = Environment.GetEnvironmentVariable("READER") != "1";
            WebPage Load(string text, string charset)
            {
                WebPage pg = WebPage.FromHtml(u, text, charset, data.Length);
                if (external.Count > 0)
                {
                    var all = new List<CssStyleSheet>(pg.StyleSheets);
                    all.AddRange(external);
                    pg.StyleSheets = all;
                }
                return pg;
            }
            // Warm-up rounds first (JIT), then the best of 5 timed rounds of each phase.
            for (int w = 0; w < 3; w++)
                Load(WebTextDecoder.Decode(data, null, out _), "utf-8").GetLayout(840, M, styled);
            long tDecode = long.MaxValue, tParse = long.MaxValue, tLayout = long.MaxValue;
            string html = null; string cs = null; WebLayout dl = null; WebPage dp = null;
            for (int r = 0; r < 5; r++)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                html = WebTextDecoder.Decode(data, null, out cs);
                long a = sw.ElapsedTicks;
                dp = Load(html, cs);
                long b = sw.ElapsedTicks;
                dl = dp.GetLayout(840, M, styled);
                long c = sw.ElapsedTicks;
                tDecode = Math.Min(tDecode, a); tParse = Math.Min(tParse, b - a); tLayout = Math.Min(tLayout, c - b);
            }
            double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            Console.WriteLine("time ms (best of 5): decode=" + (int)(tDecode * f) + " parse=" + (int)(tParse * f) + " layout=" + (int)(tLayout * f) +
                (external.Count > 0 ? " css-parse=" + (int)(tCss * f) : string.Empty));
            Console.WriteLine("lines=" + dl.Lines.Count + " links=" + dl.Links.Count + " height=" + dl.ContentHeight + " charset=" + cs +
                " styled=" + dl.Styled + " page-bg=" + dl.PageBackground.ToString("X8") + " boxes=" + dl.Boxes.Count);
            {
                int imgRuns = 0, imgPixels = 0;
                foreach (var line in dl.Lines) foreach (var r in line.Runs) if (r.Image != null) { imgRuns++; imgPixels += r.Width * r.ImageHeight; }
                Console.WriteLine("images registered=" + dp.Images.Count + " shown=" + imgRuns + " waits=" + dl.WaitsForImages +
                    " display-pixels=" + imgPixels + " (" + imgPixels * 4 / 1024 + " KB)");
            }
            for (int i = 0; i < dl.Lines.Count && i < max; i++)
            {
                var sb = new StringBuilder(new string(' ', Math.Max(0, (dl.Lines[i].Runs.Count > 0 ? dl.Lines[i].Runs[0].X : 0) / 6)));
                if (dl.Lines[i].IsRule) sb.Append("----------------");
                foreach (WebRun r in dl.Lines[i].Runs)
                {
                    sb.Append(r.LinkIndex >= 0 ? "[" + r.Text + "]" : r.Text);
                    if (r.Color != 0 || r.Background != 0)
                        sb.Append("{").Append(r.Color != 0 ? (r.Color & 0xFFFFFF).ToString("x6") : "-")
                          .Append(r.Background != 0 ? "/" + (r.Background & 0xFFFFFF).ToString("x6") + (r.OwnBackground ? "*" : string.Empty) : string.Empty).Append("}");
                    if (r.Font != WebFont.Body) sb.Append("<").Append(r.Font.ToString()[0]).Append(">");
                    sb.Append(' ');
                }
                Console.WriteLine(sb.ToString());
            }
            return 0;
        }

        Parsing();
        Entities();
        Encodings();
        Urls();
        Layout();
        ReaderLayout();
        Forms();
        History();
        Css();
        ParallelImageDecoders();
        Images();
        Floats();
        LayoutTests.Run(Check);
        SvgTests.Run(Check);
        CssLayoutTests.Run(Check);
        Robustness();
        CookieTests.Run(Check);
        UxTests.Run(Check);
        BrowserAuditTests.Run(Check);
        Console.WriteLine(_failures == 0
            ? "WebEngineSmoke: PASS (" + _checks + " checks)"
            : "WebEngineSmoke: FAIL (" + _failures + " of " + _checks + " checks)");
        return _failures == 0 ? 0 : 1;
    }

    private static void Parsing()
    {
        HtmlDocument d = HtmlParser.Parse(
            "<!DOCTYPE html><html><head><title> Hello &amp; welcome </title>" +
            "<meta charset=\"ISO-8859-2\"><script>if (a < b) { document.write('<p>no</p>'); }</script>" +
            "<style>p { color: red }</style></head>" +
            "<body><p>one<p>two<ul><li>a<li>b</ul><!-- hidden --><noscript>shown</noscript>" +
            "<a href='/x' HREF=\"/ignored\">link</a><br/><img src=x alt=\"pic\"></body></html>");
        Equal("Hello & welcome", d.Title, "title text, collapsed and decoded");
        Equal("iso-8859-2", d.MetaCharset, "meta charset");
        HtmlNode body = d.Root.Find("body");
        Check(body != null, "body element");
        string text = body.InnerText();
        Check(!text.Contains("no"), "script content dropped: " + text);
        Check(!text.Contains("color"), "style content dropped");
        Check(text.Contains("shown"), "noscript content rendered (no JavaScript)");
        Check(!text.Contains("hidden"), "comment dropped");

        int ps = 0, lis = 0;
        foreach (HtmlNode c in body.Children)
            if (c.Tag == "p") ps++;
        Equal(2, ps, "implied </p> makes two sibling paragraphs");
        HtmlNode ul = body.Find("ul");
        foreach (HtmlNode c in ul.Children)
            if (c.Tag == "li") lis++;
        Equal(2, lis, "implied </li> makes two sibling items");
        Equal("/x", body.Find("a").GetAttribute("href"), "first duplicate attribute wins");
        Equal("pic", body.Find("img").GetAttribute("alt"), "unquoted attribute value");

        HtmlDocument stray = HtmlParser.Parse("<div>a</span></b>b<i>c</div>d");
        Equal("a b c d".Replace(" ", ""), stray.Root.InnerText().Replace(" ", ""), "stray end tags ignored, unclosed tags closed");

        HtmlDocument lt = HtmlParser.Parse("<p>1 < 2 and 3 <> 4</p>");
        Check(lt.Root.InnerText().Contains("1 < 2"), "a lone '<' is text: " + lt.Root.InnerText());

        HtmlDocument table = HtmlParser.Parse("<table><tr><td>a<td>b<tr><td>c</table>");
        HtmlNode tbl = table.Root.Find("table");
        int trs = 0;
        foreach (HtmlNode c in tbl.Children) if (c.Tag == "tr") trs++;
        Equal(2, trs, "implied </tr> and </td>");
    }

    private static void Entities()
    {
        Equal("a & b < c > \"d\" 'e'", HtmlEntities.Decode("a &amp; b &lt; c &gt; &quot;d&quot; &apos;e&apos;"), "named references");
        Equal("Ż ż €", HtmlEntities.Decode("&#379; &#x17c; &euro;"), "numeric references");
        Equal("€", HtmlEntities.Decode("&#128;"), "numeric 0x80 maps through Windows-1252");
        Equal("AT&T &unknown; & x", HtmlEntities.Decode("AT&T &unknown; & x"), "unknown references kept");
        Equal("a& b < c", HtmlEntities.Decode("a&amp b &lt c"), "legacy references without ';' with boundary");
        Equal("?a=1&copy=2&ampb=3", HtmlEntities.Decode("?a=1&copy=2&ampb=3"), "legacy references do not corrupt URL query params");

        Equal("\"quoted\" - it's... EUR 5", WebText.ToDisplayable("„quoted” – it’s… € 5").Replace("–", "-"),
            "typographic characters get stand-ins");
        Equal("zażółć gęślą jaźń", WebText.ToDisplayable("zażółć gęślą jaźń"), "Polish letters kept");
        Equal("cafe Munchen", WebText.ToDisplayable("café München"), "other accents dropped");
        Equal("a b", WebText.ToDisplayable("a b"), "nbsp becomes a space");
        Equal("?", WebText.ToDisplayable("\U0001F600"), "emoji become '?'");
    }

    private static void Encodings()
    {
        string pl = "Zażółć gęślą jaźń ĄĆĘŁŃÓŚŹŻ";
        string got = WebTextDecoder.Decode(Encoding.UTF8.GetBytes(pl), "utf-8", out string cs);
        Equal(pl, got, "UTF-8");
        Equal("utf-8", cs, "UTF-8 charset");

        byte[] bom = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'o', (byte)'k' };
        Equal("ok", WebTextDecoder.Decode(bom, "windows-1250", out _), "a UTF-8 BOM wins over the header");

        // "zażółć" in Windows-1250 and ISO-8859-2
        byte[] cp1250 = { 0x7A, 0x61, 0xBF, 0xF3, 0xB3, 0xE6 };
        byte[] iso2 = { 0x7A, 0x61, 0xBF, 0xF3, 0xB3, 0xE6 };
        Equal("zażółć", WebTextDecoder.Decode(cp1250, "windows-1250", out _), "Windows-1250");
        Equal("zażółć", WebTextDecoder.Decode(iso2, "ISO-8859-2", out _), "ISO-8859-2");
        byte[] sl = { 0xB6, 0x9C };
        Equal("śś", WebTextDecoder.Decode(new byte[] { 0xB6 }, "iso-8859-2", out _) + WebTextDecoder.Decode(new byte[] { 0x9C }, "windows-1250", out _),
            "ś differs between ISO-8859-2 (0xB6) and Windows-1250 (0x9C)");

        byte[] metaOnly = Encoding.ASCII.GetBytes("<meta http-equiv=\"Content-Type\" content=\"text/html; charset=iso-8859-2\"><p>\xB1</p>".Replace("\xB1", "?"));
        metaOnly[metaOnly.Length - 5] = 0xB1; // ą in ISO-8859-2
        Check(WebTextDecoder.Decode(metaOnly, null, out string metaCs).Contains("ą"), "charset sniffed from a meta tag");
        Equal("iso-8859-2", metaCs, "sniffed charset");

        byte[] legacy = { 0x6A, 0x61, 0x9F, 0x6E }; // "jaźn" in Windows-1250, invalid UTF-8
        Equal("jaźn", WebTextDecoder.Decode(legacy, null, out string guess), "invalid UTF-8 falls back to Windows-1250");
        Equal("windows-1250", guess, "fallback charset");

        Equal("utf-8", WebTextDecoder.CharsetFromContentType("text/html; charset=\"UTF-8\""), "Content-Type charset");
        Equal(null, WebTextDecoder.CharsetFromContentType("text/html"), "no charset");
    }

    private static void Urls()
    {
        Check(WebUrl.TryParse("http://a/b/c/d;p?q", out WebUrl b), "parse base");
        // RFC 3986 5.4.1 normal examples
        string[,] cases =
        {
            { "g", "http://a/b/c/g" }, { "./g", "http://a/b/c/g" }, { "g/", "http://a/b/c/g/" },
            { "/g", "http://a/g" }, { "//g", "http://g/" }, { "?y", "http://a/b/c/d;p?y" },
            { "g?y", "http://a/b/c/g?y" }, { "#s", "http://a/b/c/d;p?q#s" }, { "g#s", "http://a/b/c/g#s" },
            { "..", "http://a/b/" }, { "../", "http://a/b/" }, { "../g", "http://a/b/g" },
            { "../..", "http://a/" }, { "../../g", "http://a/g" }, { "../../../g", "http://a/g" },
            { ".", "http://a/b/c/" }, { "", "http://a/b/c/d;p?q" },
        };
        for (int i = 0; i < cases.GetLength(0); i++)
            Equal(cases[i, 1], b.Resolve(cases[i, 0])?.ToString(), "resolve '" + cases[i, 0] + "'");

        Equal(null, b.Resolve("mailto:x@y.z"), "mailto is not followed");
        Equal(null, b.Resolve("javascript:alert(1)"), "javascript is not followed");
        Equal("https://example.org/", b.Resolve("HTTPS://Example.ORG")?.ToString(), "absolute, scheme and host lower-cased");

        Check(WebUrl.TryParse("https://user:pw@host.pl:8443/p?x=1#f", out WebUrl u), "parse full");
        Equal("host.pl", u.Host, "host without credentials");
        Equal(8443, u.Port, "explicit port");
        Equal("x=1", u.Query, "query");
        Equal("f", u.Fragment, "fragment");
        Equal("https://host.pl:8443/p?x=1", u.DocumentUrl, "document URL drops the fragment");
        Check(!WebUrl.TryParse("ftp://x/", out _), "ftp is not supported");
        Check(!WebUrl.TryParse("http://host:99999/", out _), "bad port refused");

        Equal("http://example.com/", WebUrl.FromUserInput("example.com")?.ToString(), "a bare host gets http://");
        Equal("https://lite.duckduckgo.com/lite/?q=zonderq+os", WebUrl.FromUserInput("zonderq os")?.ToString(), "words become a search");
        Equal("https://lite.duckduckgo.com/lite/?q=%C5%BC%C3%B3%C5%82w", WebUrl.FromUserInput("żółw")?.ToString(), "search text is UTF-8 percent-encoded");
        Equal("about:home", WebUrl.FromUserInput("about:home")?.ToString(), "about: pages");
        Equal("https://pl.wikipedia.org/wiki/%C5%BB%C3%B3%C5%82w%20b?q=%C4%85", b.Resolve("https://pl.wikipedia.org/wiki/Żółw b?q=ą")?.ToString(),
            "non-ASCII and spaces are percent-encoded as UTF-8");
        Equal("http://a/b/c/x%20y", b.Resolve("x y")?.ToString(), "relative reference with a space");
    }

    private static void Layout()
    {
        WebUrl.TryParse("https://site.pl/dir/page.html", out WebUrl baseUrl);
        string words = string.Join(" ", new string[60]).Replace(" ", "word ");
        string html =
            "<h1>Title</h1><p>" + words + "</p>" +
            "<p>Go <a href=\"other.html\">to other</a> or <a href=\"#sec\">down</a>.</p>" +
            "<ul><li>first<li>second</ul><ol start=3><li>three</ol>" +
            "<pre>line one\n  line two\n\nline four</pre>" +
            "<div style=\"display: none\">invisible</div><p hidden>also invisible</p>" +
            "<h2 id=\"sec\">Section</h2><table><tr><th>A<th>B<tr><td>1<td>2</table><hr>" +
            "<p>" + new string('x', 200) + "</p>";
        WebPage page = WebPage.FromHtml(baseUrl, html, "utf-8", html.Length);
        WebLayout l = page.GetLayout(400, M);

        Check(ReferenceEquals(l, page.GetLayout(400, M)), "layout cached for the same width");
        Check(!ReferenceEquals(l, page.GetLayout(300, M)), "new layout for a new width");
        l = page.GetLayout(400, M);

        int maxRight = 0;
        var all = new StringBuilder();
        foreach (WebLine line in l.Lines)
        {
            foreach (WebRun r in line.Runs)
            {
                maxRight = Math.Max(maxRight, r.X + r.Width);
                all.Append(r.Text).Append('|');
            }
            all.Append('\n');
        }
        string dump = all.ToString();
        Check(maxRight <= 400 - WebLayoutEngine.Margin, "every run fits the width (right edge " + maxRight + ")");
        Check(!dump.Contains("invisible"), "display:none and hidden are not laid out");
        Check(dump.Contains("•|first|"), "bullet marker: " + Excerpt(dump, "first"));
        Check(dump.Contains("3.|three|"), "ordered list honours start=3: " + Excerpt(dump, "three"));
        Check(dump.Contains("line one|\n") && dump.Contains("  line two|\n"), "pre keeps line breaks and spaces");
        Check(dump.Contains("A|B|") || dump.Contains("A|") && dump.Contains("B|"), "table header cells");

        WebRun firstWord = l.Lines[0].Runs[0];
        Equal("Title", firstWord.Text, "first run is the heading");
        Equal(WebFont.Heading, firstWord.Font, "h1 uses the heading face");

        Equal(2, l.Links.Count, "two links");
        Equal("https://site.pl/dir/other.html", l.Links[0].Target?.ToString(), "link resolved against the page");
        Equal("https://site.pl/dir/page.html#sec", l.Links[1].Target?.ToString(), "fragment link");
        Check(l.Anchors.ContainsKey("sec"), "id anchor recorded");

        // Hit test the first link
        WebRun linkRun = null;
        WebLine linkLine = null;
        foreach (WebLine line in l.Lines)
            foreach (WebRun r in line.Runs)
                if (r.LinkIndex == 0) { linkRun = r; linkLine = line; }
        Check(linkRun != null && linkRun.Text == "to other", "link text is one merged run");
        if (linkRun != null)
        {
            Equal(0, l.LinkAt(linkRun.X + 2, linkLine.Y + 2), "hit test finds the link");
            Equal(-1, l.LinkAt(linkRun.X - 30, linkLine.Y + 2), "hit test outside the link");
        }

        // Words are merged into runs: far fewer runs than words
        int runs = 0;
        foreach (WebLine line in l.Lines) runs += line.Runs.Count;
        Check(runs < 60, "words merge into runs (" + runs + " runs)");

        // Lines are ordered and do not overlap
        for (int i = 1; i < l.Lines.Count; i++)
            Check(l.Lines[i].Y >= l.Lines[i - 1].Y + l.Lines[i - 1].Height, "line " + i + " below line " + (i - 1));
        Check(l.ContentHeight > l.Lines[l.Lines.Count - 1].Y, "content height covers the last line");
        Equal(l.Lines.Count, l.FirstLineAtOrBelow(l.ContentHeight + 100), "no line below the content");

        // Built-in pages
        WebUrl.TryParse("about:home", out WebUrl home);
        WebPage hp = WebPage.About(home);
        Check(!hp.IsError && hp.GetLayout(500, M).Links.Count >= 5, "about:home has links");
        WebUrl.TryParse("about:nothing", out WebUrl none);
        Check(WebPage.About(none).IsError, "unknown about: page is an error page");
        Check(WebPage.Error(baseUrl, "Error <x>", "detail & more").GetLayout(500, M).Lines.Count > 2, "error page lays out");
        Check(WebPage.FromPlainText(baseUrl, "a <b>\nc", "utf-8", 7).GetLayout(300, M).Lines.Count == 2, "plain text is preformatted and escaped");
    }

    private static string Dump(WebLayout l)
    {
        var all = new StringBuilder();
        foreach (WebLine line in l.Lines)
        {
            if (line.IsRule) all.Append("---");
            foreach (WebRun r in line.Runs) all.Append(r.Text).Append('|');
            all.Append('\n');
        }
        return all.ToString();
    }

    private static void ReaderLayout()
    {
        // A list item that starts with a block keeps its bullet on the text's line.
        string toc = "<ul><li><a href=\"#a\"><div>Intro</div></a><ul><li><div>Sub</div></li></ul></li><li></li><li>After</li></ul>";
        string d = Dump(WebPage.FromHtml(null, toc, "utf-8", toc.Length).GetLayout(400, M));
        Check(d.Contains("•|Intro|"), "bullet and block content share a line: " + d.Replace("\n", "\\n"));
        Check(d.Contains("–|Sub|"), "nested bullet and block content share a line: " + d.Replace("\n", "\\n"));
        Check(d.Contains("•|\n•|After|"), "an empty item ends its own line: " + d.Replace("\n", "\\n"));

        // Script-only controls (outside a form) are left out; form controls stay.
        string ctl = "<p><input type=checkbox><label>Appearance</label><button>hide</button></p>" +
                     "<form><input name=q placeholder=Search><button>Go</button></form><span aria-hidden=\"true\">deco</span>";
        d = Dump(WebPage.FromHtml(null, ctl, "utf-8", ctl.Length).GetLayout(400, M));
        Check(!d.Contains("[ ]") && !d.Contains("hide"), "controls outside a form dropped: " + d.Replace("\n", "\\n"));
        WebLayout cl = WebPage.FromHtml(null, ctl, "utf-8", ctl.Length).GetLayout(400, M);
        int boxes = 0;
        foreach (WebLine line in cl.Lines) foreach (WebRun r in line.Runs) if (r.ControlIndex >= 0) boxes++;
        Check(boxes == 2, "form controls become boxes (" + boxes + ")");
        Check(!d.Contains("deco"), "aria-hidden content dropped");

        string menu = "<div><input type=checkbox id=l><label for=l>149 languages</label><div><ul><li>Deutsch</li></ul></div></div><p><input type=checkbox> keep me</p>";
        d = Dump(WebPage.FromHtml(null, menu, "utf-8", menu.Length).GetLayout(400, M));
        Check(!d.Contains("Deutsch") && !d.Contains("languages") && d.Contains("keep me"), "CSS checkbox menu dropped, ordinary text kept: " + d.Replace("\n", "\\n"));

        string hn = "<table><tr><td><span>1.</span></td><td><center><a href=x><div></div></a></center></td><td><span><a href=y>Story</a></span></td></tr></table><div>a</div><div>b</div>x<div></div>y";
        d = Dump(WebPage.FromHtml(null, hn, "utf-8", hn.Length).GetLayout(400, M));
        Check(d.Contains("1.|Story|"), "an empty block does not break the line: " + d.Replace("\n", "\\n"));
        Check(d.Contains("a|\nb|\nx|\ny|"), "blocks still break the line (an empty div too, as in browsers): " + d.Replace("\n", "\\n"));

        // <main> comes first, then a rule, then the rest of the page once.
        string article = string.Join(" ", new string[60]).Replace(" ", "text ");
        string page = "<header><a href=/>Logo</a> menu</header><main><h1 id=t>Article</h1><p>" + article + "</p></main><footer>Footer</footer>";
        WebLayout ml = WebPage.FromHtml(null, page, "utf-8", page.Length).GetLayout(400, M);
        d = Dump(ml);
        int art = d.IndexOf("Article", StringComparison.Ordinal), rule = d.IndexOf("---", StringComparison.Ordinal), logo = d.IndexOf("Logo", StringComparison.Ordinal);
        Check(art >= 0 && rule > art && logo > rule, "main first, rule, then header: " + d.Substring(0, Math.Min(80, d.Length)).Replace("\n", "\\n"));
        Check(d.IndexOf("Article", art + 1, StringComparison.Ordinal) < 0, "main is laid out once");
        Check(ml.Anchors.TryGetValue("t", out int ty) && ty < 40, "anchor inside main points to the top");
        string shortMain = "<nav>Nav</nav><main>tiny</main>";
        d = Dump(WebPage.FromHtml(null, shortMain, "utf-8", shortMain.Length).GetLayout(400, M));
        Check(d.IndexOf("Nav", StringComparison.Ordinal) < d.IndexOf("tiny", StringComparison.Ordinal) && !d.Contains("---"), "a short main keeps document order");
    }

    private static void Forms()
    {
        WebUrl.TryParse("https://site.pl/search/page?old=1#x", out WebUrl pageUrl);
        string html =
            "<form action=\"/find\" method=get>" +
            "<input type=hidden name=lang value=pl>" +
            "<input name=q value=\"start\" size=30><input name=off disabled value=x><input value=noname>" +
            "<label><input type=checkbox name=safe checked> safe</label><input type=checkbox name=img>" +
            "<input type=radio name=r value=a checked><input type=radio name=r value=b>" +
            "<select name=s><option>One<optgroup><option value=2 selected>Two</optgroup></select>" +
            "<textarea name=t>hello</textarea>" +
            "<input type=submit name=go value=Search><button name=other value=o>Other</button><input type=reset>" +
            "</form><form method=POST><input name=user><button>Log in</button></form><form action=\"about:home\"><input name=z></form>";
        WebPage page = WebPage.FromHtml(pageUrl, html, "utf-8", html.Length);
        WebForms forms = page.Forms;
        Equal(3, forms.Forms.Count, "three forms");
        WebForm f = forms.Forms[0];
        Check(!f.IsPost && f.Controls.Count == 13, "first form: GET with 13 controls (" + f.Controls.Count + ")");
        Check(ReferenceEquals(page.Forms, forms), "forms built once per page");

        WebControl q = f.Controls[1];
        Check(q.Type == WebControlType.Text && q.Value == "start" && q.Size == 30, "text field with value and size");
        q.Value = "zażółć gęślą";
        WebControl go = f.Controls[10];
        Check(go.Type == WebControlType.Submit && go.Label == "Search", "submit button");
        WebSubmission sub = WebForms.Submit(f, go, pageUrl);
        Equal("https://site.pl/find?lang=pl&q=za%C5%BC%C3%B3%C5%82%C4%87+g%C4%99%C5%9Bl%C4%85&safe=on&r=a&s=2&t=hello&go=Search",
            sub?.Url?.ToString(), "GET submission: UTF-8, checked boxes, select value, only the pressed button");
        Check(sub.PostBody == null, "GET has no body");

        // Radio group: picking b unchecks a. Select cycles. Checkbox toggles.
        forms.Toggle(f.Controls[7]);
        Check(!f.Controls[6].Checked && f.Controls[7].Checked, "radio group is exclusive");
        forms.Toggle(f.Controls[8]);
        Equal("One", f.Controls[8].SelectedLabel, "select cycles to the next option");
        forms.Toggle(f.Controls[4]);
        sub = WebForms.Submit(f, null, pageUrl);
        Check(sub.Url.Query.Contains("r=b") && sub.Url.Query.Contains("s=One") && !sub.Url.Query.Contains("safe") && !sub.Url.Query.Contains("go="),
            "Enter submits without a button: " + sub.Url.Query);

        // POST to the page itself (no action): body, URL without fragment.
        WebForm login = forms.Forms[1];
        login.Controls[0].Value = "a&b=c";
        sub = WebForms.Submit(login, null, pageUrl);
        Check(sub != null && sub.PostBody == "user=a%26b%3Dc" && sub.Url.ToString() == "https://site.pl/search/page?old=1",
            "POST body and action default: " + sub?.PostBody + " " + sub?.Url);
        Equal("Log in", login.Controls[1].Label, "button caption from its content");
        Check(WebForms.Submit(forms.Forms[2], null, pageUrl) == null, "about: actions are not submitted");

        string passwordGetHtml = "<form method=get><input type=password name=p value=secret><button>Send</button></form>";
        WebPage passwordGetPage = WebPage.FromHtml(pageUrl, passwordGetHtml, "utf-8", passwordGetHtml.Length);
        WebSubmission passwordGet = WebForms.Submit(passwordGetPage.Forms.Forms[0], null, pageUrl);
        Check(passwordGet != null && passwordGet.Url == null && passwordGet.PostBody == null &&
              !string.IsNullOrEmpty(passwordGet.Error), "password GET submission is blocked before creating a URL");

        // Layout: boxes for visible controls, none for hidden; values survive a relayout.
        WebLayout l = page.GetLayout(600, M);
        int boxes = 0, maxRight = 0;
        foreach (WebLine line in l.Lines)
            foreach (WebRun r in line.Runs)
                if (r.ControlIndex >= 0) { boxes++; maxRight = Math.Max(maxRight, r.X + r.Width); }
        Equal(15, boxes, "a box per visible control (hidden input left out)");
        Check(maxRight <= 600 - WebLayoutEngine.Margin, "boxes fit the width");
        int ctl = l.ControlAt(l.Lines[0].Runs[0].X + 2, l.Lines[0].Y + 2);
        Check(ctl == 1, "ControlAt finds the first visible field (" + ctl + ")");
        Check(l.ControlTop(1) == l.Lines[0].Y, "ControlTop");
        page.GetLayout(300, M);
        Equal("zażółć gęślą", page.Forms.Controls[1].Value, "typed value survives a relayout");
        Check(page.GetLayout(120, M).Lines.Count > 0, "very narrow layout with boxes");
    }

    private static WebPage BigPage(string name, int kb)
    {
        string text = new string('x', 100);
        var sb = new StringBuilder("<title>" + name + "</title>");
        for (int i = 0; i < kb * 1024 / 220; i++) sb.Append("<p>").Append(text).Append("</p>");
        WebUrl.TryParse("https://site.pl/" + name, out WebUrl u);
        return WebPage.FromHtml(u, sb.ToString(), "utf-8", sb.Length);
    }

    private static void History()
    {
        // Memory estimate: grows with the content, and the layout adds to it.
        WebPage small = BigPage("s", 10), big = BigPage("b", 400);
        Check(big.EstimatedBytes > small.EstimatedBytes * 20, "estimate grows with the page (" + small.EstimatedBytes + " / " + big.EstimatedBytes + ")");
        long before = big.EstimatedBytes;
        big.GetLayout(600, M);
        Check(big.EstimatedBytes > before, "layout is counted");
        big.ReleaseLayout();
        Equal(before, big.EstimatedBytes, "ReleaseLayout drops the layout's share");

        // Entry limit.
        var h = new WebHistory();
        for (int i = 0; i < 150; i++) h.Push(WebUrl.FromUserInput("http://h" + i + ".pl/"), null);
        Equal(WebHistory.MaxEntries, h.Count, "history keeps at most MaxEntries entries");
        Equal(WebHistory.MaxEntries - 1, h.Index, "index follows the dropped oldest entries");
        Equal("h149.pl", h.Current.Url.Host, "newest entry is current");
        Equal("h50.pl", h[0].Url.Host, "oldest entries were dropped");

        // Byte budget: the current page always stays; nearest pages are kept first.
        h = new WebHistory();
        var pages = new List<WebPage>();
        for (int i = 0; i < 10; i++) pages.Add(BigPage("p" + i, 300));
        long one = pages[0].EstimatedBytes;
        h.CacheBudgetBytes = one * 3 + one / 2;
        foreach (WebPage p in pages) h.Push(p.Url, p);
        Check(h.CachedBytes <= h.CacheBudgetBytes, "cache stays within the budget (" + h.CachedBytes + " <= " + h.CacheBudgetBytes + ")");
        Equal(3, h.CachedPages, "three pages fit the budget");
        Check(h[9].Page != null && h[8].Page != null && h[7].Page != null && h[6].Page == null, "the newest pages are the cached ones");
        h.Go(-5);
        h.SetCurrentPage(pages[4]);
        // Pages 3 and 5 were dropped earlier (trimming never reloads); of the cached 7, 8, 9
        // the farthest from the current entry goes first.
        Check(h.Current.Page != null && h[7].Page != null && h[8].Page != null && h[9].Page == null,
            "after going back, the page farthest from the current one is dropped first");
        Check(h.CachedBytes <= h.CacheBudgetBytes, "budget holds after moving");
        h.CacheBudgetBytes = 1;
        h.Trim();
        Check(h.Current.Page != null && h.CachedPages == 1, "the current page is kept even over the budget");

        // Forward entries are dropped by a new navigation.
        h = new WebHistory();
        for (int i = 0; i < 5; i++) h.Push(WebUrl.FromUserInput("http://f" + i + ".pl/"), null);
        h.Go(-2);
        h.Push(WebUrl.FromUserInput("http://new.pl/"), null);
        Check(h.Count == 4 && !h.CanGoForward && h.Current.Url.Host == "new.pl", "a new page after Back drops the forward entries");

        // A page reached by fragment shares its document: counted once, never dropped with the current page.
        h = new WebHistory();
        WebPage doc = BigPage("doc", 300);
        h.CacheBudgetBytes = doc.EstimatedBytes + 1000;
        h.Push(doc.Url, doc);
        h.Push(doc.Url.Resolve("#part"), doc);
        Check(h[0].Page != null && h[1].Page != null && h.CachedBytes == doc.EstimatedBytes * 2, "a shared page is kept for both entries");

        // POST: kept for a confirmed resend, never with a password.
        h = new WebHistory();
        WebHistoryEntry plain = h.Push(WebUrl.FromUserInput("https://s.pl/search"), null, "q=x", false);
        Check(plain.IsPost && plain.CanResend && plain.PostBody == "q=x", "a POST without a password can be resent");
        WebHistoryEntry login = h.Push(WebUrl.FromUserInput("https://s.pl/login"), null, "user=a&pw=secret", true);
        Check(login.IsPost && !login.CanResend && login.PostBody == null, "a POST with a password is not kept");
        WebHistoryEntry get = h.Push(WebUrl.FromUserInput("https://s.pl/"), null);
        Check(!get.IsPost && !get.CanResend, "a GET is not a POST");
        h.Clear();
        Check(h.Count == 0 && h.Current == null, "Clear forgets everything");

        // The form submission reports a password.
        WebUrl.TryParse("https://s.pl/", out WebUrl su);
        string html = "<form method=post><input name=u><input type=password name=p><button>Go</button></form>";
        WebPage fp = WebPage.FromHtml(su, html, "utf-8", html.Length);
        WebForm f = fp.Forms.Forms[0];
        Check(!WebForms.Submit(f, null, su).HasPassword, "an empty password field is not a password");
        f.Controls[1].Value = "secret";
        WebSubmission sub = WebForms.Submit(f, null, su);
        Check(sub.HasPassword && sub.PostBody.Contains("p=secret"), "a typed password is reported");
    }

    private static WebLayout Styled(string html, int width = 600)
    {
        WebUrl.TryParse("https://css.test/", out WebUrl u);
        return WebPage.FromHtml(u, html, "utf-8", html.Length).GetLayout(width, M);
    }

    private static WebRun FindRun(WebLayout l, string text)
    {
        foreach (WebLine line in l.Lines)
            foreach (WebRun r in line.Runs)
                if (r.Text != null && r.Text.Contains(text)) return r;
        return null;
    }

    private static WebLine LineOf(WebLayout l, string text)
    {
        foreach (WebLine line in l.Lines)
            foreach (WebRun r in line.Runs)
                if (r.Text != null && r.Text.Contains(text)) return line;
        return null;
    }

    private static void Css()
    {
        // Colours.
        uint c;
        Check(CssValues.Color("#abc", out c) && c == 0xFFAABBCC, "#rgb");
        Check(CssValues.Color("#102030", out c) && c == 0xFF102030, "#rrggbb");
        Check(CssValues.Color("rgb(1, 2, 3)", out c) && c == 0xFF010203, "rgb() with commas");
        Check(CssValues.Color("rgb(255 0 0 / 50%)", out c) && (c & 0xFFFFFF) == 0xFF0000 && (c >> 24) == 128, "rgb() with a slash alpha: " + c.ToString("X8"));
        Check(CssValues.Color("hsl(120, 100%, 25%)", out c) && c == 0xFF008000, "hsl(): " + c.ToString("X8"));
        Check(CssValues.Color("SteelBlue", out c) && c == 0xFF4682B4, "named colour, any case");
        Check(!CssValues.Color("notacolour", out c), "unknown colour is rejected");
        Equal(24, CssValues.LengthPx("1.5em", 16, 16, -1), "em length");
        Equal(32, CssValues.LengthPx("2rem", 10, 16, -1), "rem length uses the root size");
        Equal(-1, CssValues.LengthPx("calc(1px + 2em)", 16, 16, -1), "calc() is not guessed");

        // Selectors and specificity.
        CssSelector sel = CssSelectorParser.Parse("div.a > p.b#c:first-child");
        Check(sel != null && sel.Parts.Length == 2 && sel.Combinators[0] == '>', "compound and child combinator");
        Equal(1 * 65536 + 3 * 256 + 2, sel.Specificity, "specificity (1 id, 2 classes + 1 pseudo, 2 tags)");
        Check(CssSelectorParser.Parse("p::before") == null, "pseudo-elements not matched");
        Check(CssSelectorParser.Parse("a + b") != null && CssSelectorParser.Parse("a:hover") != null,
            "sibling combinators and interactive pseudo-classes parse");
        Check(CssSelectorParser.Parse("a ~ b") != null, "general sibling combinator parses");

        // Cascade: specificity, order, !important, inline style, inheritance.
        WebLayout l = Styled("<style>p{color:#111111} .x{color:#222222} p{color:#333333} #i{color:#444444}" +
                             ".imp{color:#555555 !important} body{color:#666666}</style>" +
                             "<p>plain</p><p class=x>classy</p><p class=x id=i>idd</p>" +
                             "<p class=imp style='color:#777777'>important</p><p style='color:#888888'>inline</p><div>inherited</div>");
        Check(l.Styled, "a page with a style sheet is styled");
        Equal(0xFF333333u, FindRun(l, "plain").Color, "the later of two equal rules wins");
        Equal(0xFF222222u, FindRun(l, "classy").Color, "a class beats a tag");
        Equal(0xFF444444u, FindRun(l, "idd").Color, "an id beats a class");
        Equal(0xFF555555u, FindRun(l, "important").Color, "!important beats an inline style");
        Equal(0xFF888888u, FindRun(l, "inline").Color, "an inline style beats rules");
        Equal(0xFF666666u, FindRun(l, "inherited").Color, "colour is inherited");

        // Custom properties and media queries.
        l = Styled("<style>:root{--main:#123456;--alias:var(--main)} p{color:var(--alias)} " +
                   "span{color:var(--missing, #654321)} @media (min-width:1000px){p{color:red}} " +
                   "@media screen and (max-width:900px){div{color:#0000ff}} @media print{div{color:red}}</style>" +
                   "<p>var</p><span>fallback</span><div>media</div>", 600);
        Equal(0xFF123456u, FindRun(l, "var").Color, "var() through another var()");
        Equal(0xFF654321u, FindRun(l, "fallback").Color, "var() fallback");
        Equal(0xFF0000FFu, FindRun(l, "media").Color, "@media max-width applies, min-width and print do not");

        // Hiding.
        l = Styled("<style>.gone{display:none} .sr{position:absolute;clip:rect(0 0 0 0);width:1px;height:1px} " +
                   ".skip{position:absolute;left:-9999px} .ghost{visibility:hidden}</style>" +
                   "<p>shown <span class=gone>GONE</span><span class=sr>SR</span><a class=skip href=#x>SKIP</a><b class=ghost>GHOST</b></p>");
        string text = AllText(l);
        Check(text.Contains("shown") && !text.Contains("GONE") && !text.Contains("SR") && !text.Contains("SKIP") && !text.Contains("GHOST"),
            "display:none, visually hidden, off-screen and invisible elements are left out: " + text);

        // Inline menus, list markers, alignment.
        l = Styled("<style>ul.menu li{display:inline} ul.plain{list-style:none} h1{text-align:center}</style>" +
                   "<ul class=menu><li>One</li><li>Two</li></ul><ul class=plain><li>Bare</li></ul><h1>Mid</h1>", 600);
        WebLine menu = LineOf(l, "One");
        Check(menu != null && ReferenceEquals(menu, LineOf(l, "Two")), "display:inline list items share a line");
        Check(!AllText(l).Contains("•"), "no bullets for inline items or list-style:none: " + AllText(l));
        WebRun mid = FindRun(l, "Mid");
        Check(mid != null && mid.X > 150, "text-align:center moves the heading right (x=" + (mid?.X ?? -1) + ")");

        // Backgrounds, page background, link colour, fonts.
        l = Styled("<style>body{background:#fafafa;color:#222} .box{background-color:#ffeeaa;padding:6px} mark{background:yellow} " +
                   "p.small{font-size:11px} h1{font-size:2em}</style>" +
                   "<div class=box>inside <a href=/x>link</a></div><p>a <mark>marked</mark> word</p><p class=small>tiny</p><h1>Big</h1>");
        Equal(0xFFFAFAFAu, l.PageBackground, "page background from body");
        Check(l.Boxes.Count == 1 && l.Boxes[0].Color == 0xFFFFEEAA && l.Boxes[0].Height > 0, "a block background becomes a box");
        Equal(0xFFFFEEAAu, FindRun(l, "inside").Background, "text in the box is drawn on its colour");
        Equal(0u, FindRun(l, "link").Color, "a link does not inherit the text colour");
        WebRun marked = FindRun(l, "marked");
        Check(marked.OwnBackground && marked.Background == 0xFFFFFF00, "an inline background is the run's own");
        Equal(WebFont.Small, FindRun(l, "tiny").Font, "font-size 11px uses the small face");
        Equal(WebFont.Heading, FindRun(l, "Big").Font, "h1 at 2em uses the heading face");

        // Presentational attributes and table rows (Hacker News style).
        l = Styled("<style>td{color:#828282}</style><center><table bgcolor=#f6f6ef><tr><td bgcolor=ff6600>banner</td></tr>" +
                   "<tr><td>1.</td><td><a href=/a>title</a></td></tr><tr><td bgcolor=#eeeeee>cell</td><td>other</td></tr></table></center>" +
                   "<p align=right>right</p><font color=green>green</font>");
        Check(l.Boxes.Exists(b => b.Color == 0xFFF6F6EF) && l.Boxes.Exists(b => b.Color == 0xFFFF6600 && b.Height > 0),
            "bgcolor on a table and on a row's only cell make boxes");
        Check(ReferenceEquals(LineOf(l, "1."), LineOf(l, "title")), "cells of a row stay on one line inside <center>");
        Check(FindRun(l, "1.").X < 100, "a table inside <center> starts left-aligned (x=" + FindRun(l, "1.").X + ")");
        Check(FindRun(l, "cell").OwnBackground && !FindRun(l, "other").OwnBackground, "a cell beside others has its own background");
        Check(FindRun(l, "right").X > 300, "align=right on a paragraph");
        Equal(0xFF008000u, FindRun(l, "green").Color, "<font color>");

        // Width and centring of a column.
        l = Styled("<style>.col{max-width:300px;margin:0 auto}</style><div class=col>column text</div>", 800);
        WebRun col = FindRun(l, "column");
        Check(col.X >= 240 && col.X <= 260, "max-width with auto margins centres the column (x=" + col.X + ")");

        // example.com: background on html via light-dark(), a centred body column.
        l = Styled("<html><style>html{color-scheme:light dark;background:light-dark(#eee,#222)}" +
                   "body{font:16px/1.6 system-ui,sans-serif;max-width:26em;margin:auto;padding:25vh 2em 2em;text-align:center}</style>" +
                   "<body><p>This domain is for use in documentation examples without needing permission.</p></body></html>", 840);
        Equal(0xFFEEEEEEu, l.PageBackground, "light-dark() picks the light colour; html background fills the page");
        int minX = int.MaxValue, maxX = 0;
        foreach (WebLine line in l.Lines) foreach (WebRun r in line.Runs) { minX = Math.Min(minX, r.X); maxX = Math.Max(maxX, r.X + r.Width); }
        Check(minX >= 200 && maxX <= 640, "body max-width with margin:auto makes a centred column (" + minX + ".." + maxX + ")");

        // The reader view ignores the page's style.
        WebUrl.TryParse("https://css.test/", out WebUrl u);
        string html = "<style>p{color:#ff0000} .h{display:none}</style><p>red</p><p class=h>hidden by css</p>";
        WebLayout reader = WebPage.FromHtml(u, html, "utf-8", html.Length).GetLayout(600, M, false);
        Check(!reader.Styled && FindRun(reader, "red").Color == 0 && AllText(reader).Contains("hidden by css"), "reader view: no page colours or CSS hiding");

        // Style sources: media, rel, document order.
        HtmlDocument d = HtmlParser.Parse("<link rel=stylesheet href=/a.css><style media=print>p{}</style><link rel='alternate stylesheet' href=/b.css>" +
                                          "<style>q{}</style><link rel=stylesheet media=print href=/c.css><link rel=icon href=/i.png>");
        Check(d.StyleSources.Count == 2 && d.StyleSources[0].Href == "/a.css" && d.StyleSources[1].Text == "q{}",
            "style sources: screen sheets in order, print and alternate ones left out (" + d.StyleSources.Count + ")");

        // Robustness: broken style sheets never throw and keep what they can.
        foreach (string bad in new[] { "{{{", "}}}p{color:red", "p{color:\"unterminated}", "@media (min-width:{", "a{b:c;;;d}", "/* open comment",
                                       "@font-face{src:url(x)} p{color:#010101}", "p{background:url(data:image/png;base64,AA==) #020202}" })
        {
            CssStyleSheet sh = CssStyleSheet.Parse(bad);
            Check(sh != null, "broken CSS parses without throwing: " + bad);
        }
        Equal(1, CssStyleSheet.Parse("@font-face{src:url(x)} p{color:#010101}").Rules.Count, "@font-face is skipped, the next rule kept");
        CssStyleSheet bgs = CssStyleSheet.Parse("p{background:url(data:image/png;base64,AA==) #020202}");
        Check(bgs.Rules.Count == 1 && bgs.Rules[0].Declarations[0].Value.EndsWith("#020202"), "a data: URL with ';' stays one declaration");
    }

    // 24x16: left half red (200,30,40), right half blue (20,60,220).
    private const string JpegB64 = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAIBAQEBAQIBAQECAgICAgQDAgICAgUEBAMEBgUGBgYFBgYGBwkIBgcJBwYGCAsICQoKCgoKBggLDAsKDAkKCgr/2wBDAQICAgICAgUDAwUKBwYHCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgr/wAARCAAQABgDAREAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwD5Hr8fP9UDn/HX/Lr/AMD/APZa/t76G3/M8/7lv/dg/hX6an/Mh/7mv/dc5+v7eP4VPQK/xDP91Dn/AB1/y6/8D/8AZa/t76G3/M8/7lv/AHYP4V+mp/zIf+5r/wB1zn6/t4/hU//Z";
    private const string ProgressiveJpegB64 = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAIBAQEBAQIBAQECAgICAgQDAgICAgUEBAMEBgUGBgYFBgYGBwkIBgcJBwYGCAsICQoKCgoKBggLDAsKDAkKCgr/2wBDAQICAgICAgUDAwUKBwYHCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgr/wgARCAAQABgDASIAAhEBAxEB/8QAFgABAQEAAAAAAAAAAAAAAAAABQAH/8QAFgEBAQEAAAAAAAAAAAAAAAAACAMH/9oADAMBAAIQAxAAAAHIz0D77afUpyh//8QAFhABAQEAAAAAAAAAAAAAAAAABBAA/9oACAEBAAEFAs6un//EABoRAAAHAAAAAAAAAAAAAAAAAAIEBxA2grP/2gAIAQMBAT8BUuEmqaAb/8QAGhEAAAcAAAAAAAAAAAAAAAAAAgQHEDaCs//aAAgBAgEBPwFOJmVvmNv/xAAWEAEBAQAAAAAAAAAAAAAAAAACEAD/2gAIAQEABj8Cxpn/xAAWEAEBAQAAAAAAAAAAAAAAAADBEAD/2gAIAQEAAT8hzlcn/9oADAMBAAIAAwAAABAMD//EABQRAQAAAAAAAAAAAAAAAAAAABD/2gAIAQMBAT8QDv/EABQRAQAAAAAAAAAAAAAAAAAAABD/2gAIAQIBAT8QFv/EABQQAQAAAAAAAAAAAAAAAAAAACD/2gAIAQEAAT8QRF//2Q==";
    // 10x3 PNG, 2-bit palette: white, crimson, blue, transparent black.
    private const string PngB64 = "iVBORw0KGgoAAAANSUhEUgAAAAoAAAADAgMAAADXU3bmAAAADFBMVEX////cFDwAAP8AAABDiEZmAAAABHRSTlP///8AQCqp9AAAABRJREFUeJxjlGb4ymLF8JvxCcMfABQnBCyFBwctAAAAAElFTkSuQmCC";
    // 4x2 GIF: red, green, blue(transparent), red / blue, green, red, blue.
    // WebP made by libwebp (Pillow): 16x12 lossy with an ALPH plane, 12x8 lossless; hashes of
    // libwebp's own decode (FNV-1a over RGBA, colour zeroed under full transparency).
    private const string WebpLossyAlphaB64 = "UklGRrgAAABXRUJQVlA4WAoAAAAQAAAADwAACwAAQUxQSBkAAAABD/Ct/4iIQBZg8u6cQiqxBR9CRP9bkFkuAFZQOCB4AAAAMAIAnQEqEAAMAAKAQiWwAnQwUAGHqqO/IUAA/uI6vFwPzehGzM6hA4qH+Gc12SDZ/VE3wvEUDzpZUWcRwB0WP/xd/nn6a3GPv+SaiC2SPwM+4P+6dlmVGrLa/Rmr/+JgjhHt4/kOcNbPvHmJ+74abf3UaPm4AAAA";
    private const uint WebpLossyAlphaHash = 0x33afcd06;
    private const string WebpLosslessB64 = "UklGRoIAAABXRUJQVlA4THYAAAAvC8ABELkyRPQ/dhHR/wCSSLay6vdPxWBRdMChKPD4GZRGkhR11SWAxr5hEiensCSAVhpJUhxuNzHweNLB4SDItqnn+M75Dyi8Lcs0VBSEfPNwkTiSdhkhhKLn2+iQiQ4ZaDBQiz4MhB/9sMTBRdFJIfFQdMIG";
    private const uint WebpLosslessHash = 0x267f615e;

    private static uint RgbaHash(WebBitmap b)
    {
        uint h = 0x811C9DC5;
        foreach (int px in b.Pixels)
        {
            uint p = (uint)px, a = p >> 24;
            uint[] v = a != 0 ? new[] { (p >> 16) & 0xFF, (p >> 8) & 0xFF, p & 0xFF, a } : new uint[] { 0, 0, 0, 0 };
            foreach (uint x in v) { h ^= x; h *= 0x01000193; }
        }
        return h;
    }

    private const string GifB64 = "R0lGODlhBAACAIEAAP8AAAD/AAAA/wAAACH5BAEAAAIALAAAAAAEAAIAAAgLAAEEEABAQICCAQEAOw==";

    private static bool Near(int argb, int r, int g, int b, int tolerance = 12) =>
        Math.Abs(((argb >> 16) & 0xFF) - r) <= tolerance && Math.Abs(((argb >> 8) & 0xFF) - g) <= tolerance && Math.Abs((argb & 0xFF) - b) <= tolerance;

    private static WebRun FindImage(WebLayout l, int nth = 0)
    {
        foreach (WebLine line in l.Lines)
            foreach (WebRun r in line.Runs)
                if (r.Image != null && nth-- == 0) return r;
        return null;
    }

    private static void ParallelImageDecoders()
    {
        byte[][] inputs = Array.ConvertAll(new[] { PngB64, JpegB64, ProgressiveJpegB64,
            WebpLossyAlphaB64, WebpLosslessB64, GifB64 }, Convert.FromBase64String);
        var outputs = new WebBitmap[4, inputs.Length];
        var workers = new System.Threading.Thread[outputs.GetLength(0)];
        using var start = new System.Threading.Barrier(workers.Length);
        for (int i = 0; i < workers.Length; i++)
        {
            int worker = i;
            workers[i] = new System.Threading.Thread(() =>
            {
                start.SignalAndWait();
                for (int pass = 0; pass < 8; pass++)
                    for (int j = 0; j < inputs.Length; j++)
                        outputs[worker, j] = WebImageCodec.DecodeBounded(inputs[j], WebImageCodec.MaxDecodePixels);
            });
            workers[i].Start();
        }
        foreach (var worker in workers) worker.Join();
        for (int i = 0; i < inputs.Length; i++)
        {
            WebBitmap expected = WebImageCodec.Decode(inputs[i]);
            int pixels = expected.Width * expected.Height;
            Check(WebImageCodec.TryGetDecodeMemory(inputs[i], pixels, out long bytes) && bytes >= 4L * pixels,
                "bounded decoder reserves at least the retained bitmap");
            Check(WebImageCodec.DecodeBounded(inputs[i], pixels - 1) == null, "bounded decoder enforces the pixel limit");
            for (int worker = 0; worker < workers.Length; worker++)
            {
                WebBitmap output = outputs[worker, i];
                Check(output != null && output.Width == expected.Width && output.Height == expected.Height &&
                    output.Pixels.AsSpan().SequenceEqual(expected.Pixels), "parallel decode matches desktop pixels");
            }
        }

        byte[] tinyCanvas = (byte[])inputs[3].Clone();
        tinyCanvas[24] = tinyCanvas[27] = 0;
        Check(WebImageCodec.ReadSize(tinyCanvas, out int w, out int h) && w == 1 && h == 1 &&
            !WebImageCodec.TryGetDecodeMemory(tinyCanvas, 1, out _), "WebP admission checks frame size behind VP8X canvas");

        // A 1x1 lossless stream references Huffman group 32, so all 33 groups would be allocated.
        byte[] manyGroups = Convert.FromBase64String("UklGRmoAAABXRUJQVlA4TF0AAAAvAAAAAISCREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREREBAAA");
        Check(WebImageCodec.Decode(manyGroups) != null && WebImageCodec.DecodeBounded(manyGroups, 1) == null,
            "bounded WebP limits Huffman groups while desktop decode accepts them");
    }

    private static void Images()
    {
        // Decoders.
        foreach (string b64 in new[] { JpegB64, ProgressiveJpegB64 })
        {
            byte[] data = Convert.FromBase64String(b64);
            Equal(WebImageFormat.Jpeg, WebImageCodec.Sniff(data), "JPEG is recognised");
            Check(WebImageCodec.ReadSize(data, out int w, out int h) && w == 24 && h == 16, "JPEG size from the header");
            WebBitmap bmp = WebImageCodec.Decode(data);
            Check(bmp != null && bmp.Width == 24 && bmp.Height == 16, "JPEG decodes");
            Check(Near(bmp.Pixels[3 * 24 + 3], 200, 30, 40) && Near(bmp.Pixels[10 * 24 + 20], 20, 60, 220),
                "JPEG colours: " + bmp.Pixels[3 * 24 + 3].ToString("X8") + " " + bmp.Pixels[10 * 24 + 20].ToString("X8"));
            // Broken data never throws.
            for (int cut = 20; cut < data.Length; cut += 97)
            {
                byte[] part = new byte[cut];
                Array.Copy(data, part, cut);
                WebImageCodec.Decode(part);
            }
            var rnd = new Random(7);
            for (int i = 0; i < 40; i++)
            {
                byte[] bad = (byte[])data.Clone();
                for (int k = 0; k < 6; k++) bad[rnd.Next(bad.Length)] = (byte)rnd.Next(256);
                WebImageCodec.Decode(bad);
            }
        }
        Check(true, "truncated and corrupted JPEGs decode without exceptions");
        byte[] gif = Convert.FromBase64String(GifB64);
        WebBitmap g = WebImageCodec.Decode(gif);
        Check(g != null && g.Width == 4 && g.Height == 2, "GIF decodes");
        Check(Near(g.Pixels[0], 255, 0, 0, 0) && Near(g.Pixels[1], 0, 255, 0, 0) && ((uint)g.Pixels[2] >> 24) == 0 && Near(g.Pixels[5], 0, 255, 0, 0),
            "GIF palette and transparency");
        // WebP: lossy with alpha, and lossless, bit-exact with libwebp.
        foreach (var (b64, w0, h0, hash, what) in new[] {
            (WebpLossyAlphaB64, 16, 12, WebpLossyAlphaHash, "lossy WebP with alpha"),
            (WebpLosslessB64, 12, 8, WebpLosslessHash, "lossless WebP") })
        {
            byte[] data = Convert.FromBase64String(b64);
            Equal(WebImageFormat.WebP, WebImageCodec.Sniff(data), what + " is recognised");
            Check(WebImageCodec.ReadSize(data, out int ww, out int wh) && ww == w0 && wh == h0, what + " size from the header");
            WebBitmap wb = WebImageCodec.Decode(data);
            Check(wb != null && wb.Width == w0 && wb.Height == h0, what + " decodes");
            Check(wb != null && RgbaHash(wb) == hash, what + " matches libwebp pixel for pixel (hash " + (wb == null ? "-" : RgbaHash(wb).ToString("x8")) + ")");
            for (int cut = 12; cut < data.Length; cut += 5)
            {
                byte[] part = new byte[cut];
                Array.Copy(data, part, cut);
                WebImageCodec.Decode(part);
            }
            var wr = new Random(11);
            for (int i = 0; i < 300; i++)
            {
                byte[] bad = (byte[])data.Clone();
                for (int k = 0; k < 3; k++) bad[20 + wr.Next(bad.Length - 20)] = (byte)wr.Next(256);
                WebImageCodec.Decode(bad);
            }
        }
        Check(true, "truncated and corrupted WebP files decode without exceptions");
        {
            // A WebP on a page (here as a data: URI, as for an image opened by its address) is shown.
            WebUrl.TryParse("https://example.org/a.webp", out WebUrl pageUrl);
            WebPage wp = WebPage.FromHtml(pageUrl, "<html><body><img src=\"data:image/webp;base64," + WebpLosslessB64 + "\"></body></html>", "utf-8", 200);
            wp.GetLayout(400, M);
            WebImage wi = wp.Images.NextPending();
            Check(wi != null && WebImageLoader.Finish(wp.Images, wi, wi.InlineData, 0xFFFFFFFF) && wi.State == WebImageState.Ready,
                "a WebP image on a page is loaded (" + (wi == null ? "none pending" : wi.State + " " + wi.FailReason) + ")");
        }

        // PNG: a 2-bit palette 10 pixels wide (rows end mid-byte) with a transparent entry.
        byte[] png = Convert.FromBase64String(PngB64);
        WebBitmap pb = WebImageCodec.Decode(png);
        Check(pb != null && pb.Width == 10 && pb.Height == 3, "a 2-bit palette PNG decodes");
        Check(Near(pb.Pixels[1], 220, 20, 60, 0) && Near(pb.Pixels[2], 0, 0, 255, 0) && ((uint)pb.Pixels[3] >> 24) == 0 &&
              Near(pb.Pixels[19], 220, 20, 60, 0) && Near(pb.Pixels[21], 0, 0, 255, 0) && Near(pb.Pixels[29], 0, 0, 255, 0),
            "PNG rows that end mid-byte stay aligned (the Cosmos decoder shears them)");
        for (int cut = 8; cut < png.Length; cut += 7)
        {
            byte[] part = new byte[cut];
            Array.Copy(png, part, cut);
            WebImageCodec.Decode(part);
        }
        var prng = new Random(11);
        for (int i = 0; i < 200; i++)
        {
            byte[] bad = (byte[])png.Clone();
            for (int k = 0; k < 3; k++) bad[33 + prng.Next(bad.Length - 33)] = (byte)prng.Next(256);
            WebImageCodec.Decode(bad);
        }
        Check(true, "truncated and corrupted PNGs decode without exceptions");

        Check(WebImageCodec.Decode(new byte[] { 1, 2, 3 }) == null && WebImageCodec.Decode(Encoding.ASCII.GetBytes("<svg xmlns='x'></svg>....")) == null,
            "unknown data and SVG are not decoded");
        byte[] huge = Convert.FromBase64String(JpegB64);
        huge[huge.Length - 1] = huge[huge.Length - 1]; // keep the data, fake the header size:
        int sof = 2; while (!(huge[sof] == 0xFF && huge[sof + 1] == 0xC0)) sof++;
        huge[sof + 5] = 0x40; huge[sof + 7] = 0x40; // 16384 x 16384
        Check(WebImageCodec.Decode(huge) == null, "an image over the pixel limit is refused before decoding");
        int[] scaled = WebImageCodec.Scale(g, 2, 1, 0xFFFFFFFF);
        Check(scaled.Length == 2 && ((uint)scaled[1] >> 24) == 0xFF, "scaling makes transparent pixels opaque over the background");

        // Layout: declared sizes reserve space, unknown sizes show the alt text until loaded.
        string html = "<p>before <img src=/a.jpg width=120 height=80 alt=A> after</p>" +
                      "<p><img src=/b.gif alt=Bee></p><p><img src=/pixel.gif width=1 height=1></p>" +
                      "<p><img src=/wide.jpg width=2000 height=1000></p><p><img src='data:image/gif;base64," + GifB64 + "' alt=inline></p>" +
                      "<p><img src='data:image/gif;base64,AAAA' data-src=/lazy.jpg width=50 height=40></p>";
        WebUrl.TryParse("https://img.test/dir/page.html", out WebUrl u);
        WebPage page = WebPage.FromHtml(u, html, "utf-8", html.Length);
        WebLayout l = page.GetLayout(640, M);
        WebRun a = FindImage(l);
        Check(a != null && a.Width == 120 && a.ImageHeight == 80 && a.Image.Url.ToString() == "https://img.test/a.jpg", "declared size reserves the image's box");
        Check(LineOf(l, "before") != null && LineOf(l, "before").Height >= 80, "the line grows to the image");
        Check(AllText(l).Contains("[Bee]") && l.WaitsForImages, "an image of unknown size shows its alt text and waits");
        Check(!AllText(l).Contains("pixel"), "1x1 tracking pixels are left out");
        WebRun wide = FindImage(l, 1);
        Check(wide != null && wide.Width <= 640 - 2 * 8 && wide.ImageHeight == wide.Width / 2, "a too wide image is scaled down, keeping its shape (" + wide?.Width + "x" + wide?.ImageHeight + ")");
        Check(wide.Image.TargetWidth == wide.Width, "the loader is told the display size");
        WebRun lazy = FindImage(l, 2);
        Check(lazy != null && lazy.Image.Url != null && lazy.Image.Url.ToString().EndsWith("/lazy.jpg"), "data-src wins over a placeholder src");
        Equal(5, page.Images.Count, "images registered once each (no tracking pixel)");

        // Loading: the inline GIF, then a JPEG for /b.gif, then the page lays out again with real sizes.
        WebImage inline = null, bee = null;
        WebImage next;
        while ((next = page.Images.NextPending()) != null)
        {
            string url = next.Url?.ToString() ?? "inline";
            if (next.InlineData != null) { inline = next; WebImageLoader.Finish(page.Images, next, next.InlineData, 0xFFFFFFFF); }
            else if (url.EndsWith("/b.gif")) { bee = next; WebImageLoader.Finish(page.Images, next, Convert.FromBase64String(ProgressiveJpegB64), 0xFFFFFFFF); }
            else if (url.EndsWith("/a.jpg")) WebImageLoader.Finish(page.Images, next, Convert.FromBase64String(JpegB64), 0xFFFFFFFF);
            else WebImageLoader.Finish(page.Images, next, Encoding.ASCII.GetBytes("BM unsupported bitmap format, not decoded here"), 0xFFFFFFFF);
        }
        Check(inline != null && inline.State == WebImageState.Ready && inline.Width == 4, "a data: image loads without the network");
        Check(bee.State == WebImageState.Ready && bee.NaturalWidth == 24, "a loaded image knows its natural size");
        page.ReleaseLayout();
        l = page.GetLayout(640, M);
        Check(!l.WaitsForImages && !AllText(l).Contains("[Bee]"), "after loading, the alt text is replaced by the image");
        WebRun a2 = FindImage(l);
        int[] shown = a2.Image.PixelsAt(a2.Width, a2.ImageHeight);
        Check(shown == a2.Image.Pixels && Near(a2.Image.PixelAt(10, 10, 120, 80), 200, 30, 40) && Near(a2.Image.PixelAt(100, 40, 120, 80), 20, 60, 220),
            "display sampling scales without allocating a second bitmap");
        Check(page.Images.EstimatedBytes >= page.Images.PixelBytes && page.EstimatedBytes > page.Images.EstimatedBytes, "image memory counts towards the page");
        bool failedSvg = false;
        foreach (WebLine line in l.Lines) foreach (WebRun r in line.Runs)
            if (r.Image != null && r.Image.State == WebImageState.Failed && r.Image.FailReason.Contains("Bmp")) failedSvg = true;
        Check(failedSvg, "a failed image with a declared size keeps its box (drawn as a frame)");

        // Budget: visible cache entries are protected; offscreen entries can be evicted.
        var set = new WebImageSet();
        WebImage first = set.Get(u, "/1.jpg");
        first.TargetWidth = 2048; first.TargetHeight = 2048;
        WebImage big = set.Get(u, "/2.jpg");
        first.Pixels = new int[WebImageLoader.PagePixelBudgetBytes / 4 - 10];
        first.State = WebImageState.Ready;
        first.Visible = true;
        Check(!WebImageLoader.Finish(set, big, Convert.FromBase64String(JpegB64), 0xFFFFFFFF) && big.FailReason.Contains("budget"), "the page image budget is enforced");
        first.Visible = false;
        Check(WebImageLoader.Finish(set, big, Convert.FromBase64String(JpegB64), 0xFFFFFFFF) && first.Pixels == null && first.State == WebImageState.Pending,
            "offscreen least recently used pixels are reclaimed and reloadable");
        set.BeginVisibilityUpdate();
        set.MarkUsed(first, true, 0);
        Check(set.TryClaimNext(out WebImage claimed) && claimed == first && !set.TryClaimNext(out _), "claims deduplicate queued work");
        set.ReleaseClaim(first);
        Check(set.TryClaimNext(out claimed) && claimed == first, "cancelled claims can be scheduled again");
        set.ReleaseClaim(first);
        Check(WebImageMemory.TryReserve(WebImageMemory.GlobalBudgetBytes, out WebImageMemory.Lease lease), "global image reservation accepts exact budget");
        Check(!WebImageMemory.TryReserve(1, out _), "global image reservations reject oversubscription");
        Check(lease.TryResize(1024) && WebImageMemory.ReservedBytes == 1024, "reservation shrink returns capacity");
        lease.Dispose(); lease.Dispose();
        Equal(0L, WebImageMemory.ReservedBytes, "reservation retirement is idempotent");
        int count = 0;
        for (int i = 0; i < 300; i++) if (set.Get(u, "/many" + i + ".png") != null) count++;
        Equal(WebImageSet.MaxImages - 2, count, "at most MaxImages images per page");
    }

    private static void Floats()
    {
        string words = string.Join(" ", System.Linq.Enumerable.Repeat("lorem ipsum dolor", 60));
        WebLayout l = Styled("<style>.box{float:right;width:200px;background:#eeeeee} .clr{clear:both}</style>" +
                             "<div class=box><p>side note</p><a href=/x>boxlink</a><p>more side text here</p></div>" +
                             "<p>" + words + "</p><p class=clr>after clear</p>", 640);
        WebRun side = FindRun(l, "side note");
        Check(side != null && side.X >= 640 - 12 - 200 - 2, "float:right sits at the right edge (x=" + side?.X + ")");
        WebLine first = LineOf(l, "lorem");
        Check(first != null && first.Y <= LineOf(l, "side note").Y + 20, "the text starts beside the float, not below it (" + first?.Y + " vs " + LineOf(l, "side note").Y + ")");
        int maxBeside = 0, maxBelow = 0, floatBottom = 0;
        foreach (WebLine line in l.Lines)
            foreach (WebRun r in line.Runs)
                if (r.X >= 400) floatBottom = Math.Max(floatBottom, line.Y + line.Height);
        foreach (WebLine line in l.Lines)
            foreach (WebRun r in line.Runs)
                if (r.Text.Contains("lorem") || r.Text.Contains("dolor"))
                {
                    if (line.Y + line.Height <= floatBottom) maxBeside = Math.Max(maxBeside, r.X + r.Width);
                    else if (line.Y > floatBottom + 8) maxBelow = Math.Max(maxBelow, r.X + r.Width);
                }
        Check(maxBeside > 0 && maxBeside <= 640 - 12 - 200 - 12, "lines beside the float are shortened (" + maxBeside + ")");
        Check(maxBelow > 640 - 12 - 200, "lines below the float use the full width (" + maxBelow + ")");
        Check(LineOf(l, "after clear").Y >= floatBottom, "clear:both starts below the float");
        for (int i = 1; i < l.Lines.Count; i++)
            if (l.Lines[i].Y < l.Lines[i - 1].Y) { Check(false, "lines sorted by their top"); break; }
        WebRun link = FindRun(l, "boxlink");
        WebLine linkLine = LineOf(l, "boxlink");
        Check(l.LinkAt(link.X + 2, linkLine.Y + 3) == link.LinkIndex && link.LinkIndex >= 0, "links inside a float can be clicked");
        WebRun lorem = FindRun(l, "lorem");
        Check(l.LinkAt(lorem.X + 2, LineOf(l, "lorem").Y + 3) < 0 && l.FirstLineAtOrBelow(LineOf(l, "lorem").Y) <= l.Lines.IndexOf(LineOf(l, "lorem")),
            "the line lookup finds lines beside a float");
        Check(l.Boxes.Exists(b => b.Color == 0xFFEEEEEE && b.X >= 640 - 12 - 200 - 2 && b.Width <= 200), "the float's background box is in its rectangle");

        // Two left floats side by side (a gallery), text after them below.
        l = Styled("<style>.t{float:left;width:150px}</style><div class=t>one</div><div class=t>two</div><p style='clear:left'>text</p>", 640);
        Check(FindRun(l, "two").X > FindRun(l, "one").X + 150 && LineOf(l, "two").Y == LineOf(l, "one").Y, "left floats line up side by side");
        Check(FindRun(l, "text").X < 100 && LineOf(l, "text").Y > LineOf(l, "one").Y, "clear:left goes below them");

        // Menus: short floated items without a width, and items of a flex row, share a line.
        l = Styled("<style>.tabs li{float:left} .bar{display:flex} .col{display:flex;flex-direction:column}</style>" +
                   "<ul class=tabs><li><a href=/a>Article</a></li><li><a href=/t>Talk</a></li></ul>" +
                   "<div class=bar><div><a href=/1>Home</a></div><div><a href=/2>News</a></div></div>" +
                   "<div class=col><div>Up</div><div>Down</div></div>" +
                   "<div class=bar><div><p>A long paragraph of real content that should stay a block of its own.</p></div><div>side</div></div>");
        Check(ReferenceEquals(LineOf(l, "Article"), LineOf(l, "Talk")), "floated tabs without a width share a line");
        Check(LineOf(l, "Home").Y == LineOf(l, "News").Y, "short items of a flex row share a line");
        Check(!ReferenceEquals(LineOf(l, "Up"), LineOf(l, "Down")), "a flex column stays a column");
        Check(FindRun(l, "side").X > FindRun(l, "A long paragraph").X + 100, "flex items with real content are columns of the row");

        // Page indicators (Wikipedia): float:right without a width, a small icon and a short text.
        l = Styled("<style>.ind{float:right;display:flex}</style><div class=ind><img src=/lock.png width=20 height=20>" +
                   "<span><a href=/c>Coordinates</a>: 52°N 20°E</span></div><p>" + words + "</p>", 840);
        WebRun coord = FindRun(l, "Coordinates");
        Check(coord != null && coord.X > 500 && ReferenceEquals(LineOf(l, "Coordinates"), LineOf(l, "52°N")) || FindRun(l, "52°N").X > coord.X,
            "a small float is as wide as its short text, not as its icon (x=" + coord?.X + ")");
        Check(LineOf(l, "lorem").Y < 60, "text flows beside a small float (y=" + LineOf(l, "lorem").Y + ")");

        // A float too wide for the window stays in the flow; img align=right floats by its width.
        l = Styled("<style>.w{float:right;width:500px}</style><div class=w>wide</div><p>next</p>", 600);
        Check(LineOf(l, "next").Y > LineOf(l, "wide").Y && FindRun(l, "wide").X < 100, "a float wider than 70% of the column is laid out in the flow");
        l = Styled("<style>p{color:#111}</style><img src=/i.jpg width=120 height=90 align=right><p>" + words + "</p>", 640);
        WebRun im = FindImage(l);
        Check(im != null && im.X >= 640 - 12 - 120 - 2 && FindRun(l, "lorem").X < 100 && LineOf(l, "lorem").Y < 60,
            "img align=right floats with text beside it (img x=" + im?.X + ", text y=" + LineOf(l, "lorem")?.Y + ")");
    }

    private static string AllText(WebLayout l)
    {
        var sb = new StringBuilder();
        foreach (WebLine line in l.Lines)
            foreach (WebRun r in line.Runs)
                sb.Append(r.Text).Append(' ');
        return sb.ToString();
    }

    private static void Robustness()
    {
        var rnd = new Random(1234);
        string alphabet = "<>/=\"' abc&#;!-\n\tpdivlitable";
        for (int round = 0; round < 300; round++)
        {
            var sb = new StringBuilder();
            int len = rnd.Next(0, 400);
            for (int i = 0; i < len; i++) sb.Append(alphabet[rnd.Next(alphabet.Length)]);
            try
            {
                WebPage p = WebPage.FromHtml(null, sb.ToString(), "utf-8", len);
                p.GetLayout(rnd.Next(50, 900), M);
            }
            catch (Exception ex)
            {
                Check(false, "random markup threw " + ex.GetType().Name + ": " + ex.Message);
                return;
            }
        }
        Check(true, "300 random documents");

        // Deep nesting is bounded
        string deep = new StringBuilder().Insert(0, "<div>", 5000).Append("x").ToString();
        WebPage dp = WebPage.FromHtml(null, deep, "utf-8", deep.Length);
        Check(dp.GetLayout(400, M).Lines.Count == 1, "5000 nested divs");

        // Many lines are capped
        string many = new StringBuilder().Insert(0, "a<br>", WebLayoutEngine.MaxLines + 500).ToString();
        WebLayout ml = WebPage.FromHtml(null, many, "utf-8", many.Length).GetLayout(400, M);
        Check(ml.Truncated && ml.Lines.Count <= WebLayoutEngine.MaxLines, "line cap (" + ml.Lines.Count + ")");
    }

    private static string Excerpt(string s, string near)
    {
        int k = s.IndexOf(near, StringComparison.Ordinal);
        if (k < 0) return "<missing>";
        int a = Math.Max(0, k - 20);
        return s.Substring(a, Math.Min(s.Length - a, 40)).Replace("\n", "\\n");
    }
}
