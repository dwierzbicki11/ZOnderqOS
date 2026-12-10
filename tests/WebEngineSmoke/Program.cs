using System;
using System.Collections.Generic;
using System.Text;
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
        if (args.Length >= 2 && args[0] == "dump")
        {
            byte[] data = System.IO.File.ReadAllBytes(args[1]);
            WebUrl.TryParse(args.Length > 2 ? args[2] : "http://localhost/", out WebUrl u);
            int max = args.Length > 3 ? int.Parse(args[3]) : 120;
            // Warm-up rounds first (JIT), then the best of 5 timed rounds of each phase.
            for (int w = 0; w < 3; w++)
                WebPage.FromHtml(u, WebTextDecoder.Decode(data, null, out _), "utf-8", data.Length).GetLayout(840, M);
            long tDecode = long.MaxValue, tParse = long.MaxValue, tLayout = long.MaxValue;
            string html = null; string cs = null; WebLayout dl = null;
            for (int r = 0; r < 5; r++)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                html = WebTextDecoder.Decode(data, null, out cs);
                long a = sw.ElapsedTicks;
                WebPage dp = WebPage.FromHtml(u, html, cs, data.Length);
                long b = sw.ElapsedTicks;
                dl = dp.GetLayout(840, M);
                long c = sw.ElapsedTicks;
                tDecode = Math.Min(tDecode, a); tParse = Math.Min(tParse, b - a); tLayout = Math.Min(tLayout, c - b);
            }
            double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            Console.WriteLine("time ms (best of 5): decode=" + (int)(tDecode * f) + " parse=" + (int)(tParse * f) + " layout=" + (int)(tLayout * f));
            Console.WriteLine("lines=" + dl.Lines.Count + " links=" + dl.Links.Count + " height=" + dl.ContentHeight + " charset=" + cs);
            for (int i = 0; i < dl.Lines.Count && i < max; i++)
            {
                var sb = new StringBuilder(new string(' ', Math.Max(0, (dl.Lines[i].Runs.Count > 0 ? dl.Lines[i].Runs[0].X : 0) / 6)));
                if (dl.Lines[i].IsRule) sb.Append("----------------");
                foreach (WebRun r in dl.Lines[i].Runs)
                    sb.Append(r.LinkIndex >= 0 ? "[" + r.Text + "]" : r.Text).Append(' ');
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
        Robustness();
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
        Equal("a&b <c", HtmlEntities.Decode("a&ampb &ltc"), "legacy references without ';'");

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
