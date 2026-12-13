using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using ZonderqOS.SystemCore.Networking;
using ZonderqOS.Web;

/// <summary>
/// Regression and audit tests for the browser's host-testable parts: malformed and
/// huge HTML, URL and redirect handling, UTF-8 decoding edges, memory limits,
/// repeated reloads and network-error pages. Companion to the findings in
/// docs/browser-audit.md. Nothing here changes the production engine.
/// </summary>
internal static class BrowserAuditTests
{
    private static Action<bool, string> _check;

    private static void Check(bool ok, string what) => _check(ok, "audit: " + what);

    private static void Equal<T>(T expected, T actual, string what)
        => Check(EqualityComparer<T>.Default.Equals(expected, actual),
                 what + " (expected '" + expected + "', got '" + actual + "')");

    private sealed class Measurer : IWebTextMeasurer
    {
        public int Width(string text, WebFont font) => text.Length * 7;
        public int LineHeight(WebFont font) => 16;
    }

    private static readonly Measurer M = new Measurer();

    private static WebPage Page(string html, string charset = "utf-8", string url = "https://audit.test/")
    {
        WebUrl.TryParse(url, out WebUrl u);
        return WebPage.FromHtml(u, html, charset, html?.Length ?? 0);
    }

    private static long CountNodes(HtmlNode root)
    {
        long n = 0;
        var stack = new Stack<HtmlNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            HtmlNode node = stack.Pop();
            n++;
            if (node.Children != null)
                for (int i = 0; i < node.Children.Count; i++) stack.Push(node.Children[i]);
        }
        return n;
    }

    public static void Run(Action<bool, string> check)
    {
        _check = check;
        HtmlParserEdges();
        MalformedMarkup();
        Utf8Edges();
        UrlEdges();
        RedirectResolution();
        MemoryLimits();
        HugeDocuments();
        ContentSniffing();
        ReloadCycles();
        NetworkErrorPages();
    }

    // ---------------------------------------------------------------- HTML parser

    private static void HtmlParserEdges()
    {
        // Unterminated comment and doctype swallow the rest without throwing.
        HtmlDocument d = HtmlParser.Parse("<p>before</p><!-- never closed <p>after");
        Check(d.Root.InnerText().Contains("before") && !d.Root.InnerText().Contains("after"),
            "unterminated comment drops the rest");
        Check(HtmlParser.Parse("<!DOCTYPE html").Root != null, "unterminated doctype");

        // A '>' inside a quoted attribute value does not end the tag.
        d = HtmlParser.Parse("<p title=\"a>b\" id=x>text</p>");
        Equal("x", d.Root.Find("p").GetAttribute("id"), "'>' inside quotes does not end the tag");
        Equal("text", d.Root.Find("p").InnerText(), "text after a quoted '>' arrives");

        // Attributes: no value, mixed case names, duplicate names, spaces around '='.
        d = HtmlParser.Parse("<a HREF = '/x' href=/y disabled>t</a>");
        Equal("/x", d.Root.Find("a").GetAttribute("href"), "spaces around '=' and first duplicate wins");
        Equal(string.Empty, d.Root.Find("a").GetAttribute("disabled"), "a valueless attribute has an empty value");

        // Unknown tags are kept as text containers, upper case is folded, but only
        // known attributes survive (memory policy).
        d = HtmlParser.Parse("<FOO data-x=1 CLASS=c>bar</FOO>");
        HtmlNode foo = d.Root.Find("foo");
        Check(foo != null && foo.InnerText() == "bar", "unknown element kept, name folded");
        Equal("c", foo.GetAttribute("class"), "class is kept");
        Equal(null, foo.GetAttribute("data-x"), "data-* is dropped by design");

        // Raw text elements with a tag-name prefix must not end early.
        d = HtmlParser.Parse("<style>p{color:red}</stylesheet><p>styled</p>");
        Check(d.StyleSources.Count > 0, "a style block is collected");
        d = HtmlParser.Parse("<script>if (a < b) x = '</scripty>';</script><p>after</p>");
        Check(d.Root.InnerText().Contains("after"), "a '</scripty>' string does not end the script early");
        // H-1: a raw-text end tag must be followed by whitespace, '/' or '>'.
        d = HtmlParser.Parse("<style>a{color:red}</stylex>b{color:blue}</style><p>t</p>");
        Check(d.StyleSources.Count == 1 && d.StyleSources[0].Text != null &&
              d.StyleSources[0].Text.IndexOf("stylex", StringComparison.Ordinal) >= 0 &&
              d.StyleSources[0].Text.IndexOf("color:blue", StringComparison.Ordinal) >= 0,
            "'</stylex>' does not close a style block (H-1)");
        d = HtmlParser.Parse("<style>a{color:red}</style ><p>t</p>");
        Equal(1, d.StyleSources.Count, "'</style >' still closes the block");

        // textarea and title keep entities and markup as text; pre keeps newlines.
        d = HtmlParser.Parse("<title>A &amp; B</title><textarea><b>x</b></textarea>");
        Equal("A & B", d.Title, "title decodes entities");
        Check(d.Root.Find("textarea").InnerText().Contains("<b>x</b>") ||
              d.Root.Find("textarea").Children.Count == 1, "textarea content is text, not markup");

        // Empty input, only whitespace, only text: no exceptions, sane tree.
        Check(HtmlParser.Parse("").Root.Children.Count == 0, "empty document");
        Check(HtmlParser.Parse("   \n\t ").Root != null, "whitespace-only document");
        Equal("plain", HtmlParser.Parse("plain").Root.InnerText(), "text-only document");

        // Self-closing syntax on a non-void element closes it immediately.
        d = HtmlParser.Parse("<div/>after");
        Check(d.Root.Find("div") != null && d.Root.InnerText().Contains("after"), "self-closed non-void element");
    }

    private static void MalformedMarkup()
    {
        // Targeted real-world mistakes.
        string[] corpus =
        {
            "<html><body><p>one<div>two</p>three</div>",
            "<table><tr><td>a</td><tr><td>b</table>",
            "<ul><li>a<ul><li>b</ul></ul>",
            "<b><i>x</b>y</i>",
            "<a href='x'><a href='y'>nested links</a>",
            "<p><p><p>many",
            "<div><span></div></span>",
            "<select><option>a<option>b<optgroup><option>c</select>",
            "<html><head><style>p{</style></head><body><p>x</p>",
            "<p>&amp &unknown; &#xZZ; &#0; &#xD800;</p>",
        };
        foreach (string html in corpus)
        {
            try
            {
                WebPage p = Page(html);
                p.GetLayout(420, M);
                Check(true, "malformed document lays out: " + Short(html));
            }
            catch (Exception ex)
            {
                Check(false, "malformed document threw " + ex.GetType().Name + ": " + Short(html));
            }
        }

        // Entity edge cases must not throw and must never consume beyond the run.
        Equal("\uFFFD", HtmlEntities.Decode("&#0;"), "numeric zero is replaced, not dropped");
        Check(HtmlEntities.Decode("&#x110000;") == "\uFFFD", "code point above U+10FFFF becomes U+FFFD");
        Check(HtmlEntities.Decode("&#xD800;") == "\uFFFD", "a surrogate code point becomes U+FFFD");
        Check(HtmlEntities.Decode(new string('a', 40) + "&") != null, "long text ending in '&'");

        // A tag name is never scanned past the end of the document.
        HtmlParser.Parse("<a href=\"unterminated");
        HtmlParser.Parse("<div class='x");
        HtmlParser.Parse("</");
        HtmlParser.Parse("<");
        Check(true, "truncated tags do not throw");

        // Randomised bytes-as-text: the parser and layout must stay total.
        // (300 random documents are already covered in Program.Robustness; this
        // corpus is wider and includes high-bit characters and NULs.)
        var rnd = new Random(20261213);
        string alphabet = "<>/=\"' abcdefghijklmnop&#;!-\n\t\r\0ąśż€😀";
        for (int round = 0; round < 400; round++)
        {
            var sb = new StringBuilder();
            int len = rnd.Next(0, 900);
            for (int i = 0; i < len; i++) sb.Append(alphabet[rnd.Next(alphabet.Length)]);
            try
            {
                Page(sb.ToString()).GetLayout(rnd.Next(40, 1000), M);
            }
            catch (Exception ex)
            {
                Check(false, "random wide-alphabet document threw " + ex.GetType().Name + ": " + ex.Message);
                return;
            }
        }
        Check(true, "400 random documents with high-bit text and NULs");
    }

    private static string Short(string s) => s.Length <= 40 ? s : s.Substring(0, 40) + "...";

    // ---------------------------------------------------------------- UTF-8

    private static void Utf8Edges()
    {
        // Valid sequences at the boundaries.
        byte[] ok4 = { 0xF0, 0x9F, 0x98, 0x80 }; // U+1F600
        Check(WebTextDecoder.IsValidUtf8(ok4), "4-byte UTF-8 accepted");
        Equal("\U0001F600", WebTextDecoder.Decode(ok4, null, out _), "astral character decodes");

        // Invalid forms that must be rejected by the UTF-8 validator.
        Check(!WebTextDecoder.IsValidUtf8(new byte[] { 0xC0, 0xAF }), "overlong 2-byte form rejected");
        Check(!WebTextDecoder.IsValidUtf8(new byte[] { 0xC3 }), "truncated 2-byte sequence rejected");
        Check(!WebTextDecoder.IsValidUtf8(new byte[] { 0xE2, 0x82 }), "truncated 3-byte sequence rejected");
        Check(!WebTextDecoder.IsValidUtf8(new byte[] { 0x80 }), "lone continuation byte rejected");
        Check(!WebTextDecoder.IsValidUtf8(new byte[] { 0xF5, 0x80, 0x80, 0x80 }), "byte 0xF5 rejected");
        Check(!WebTextDecoder.IsValidUtf8(new byte[] { 0xF0, 0x9F, 0x98, 0x41 }), "bad final continuation rejected");

        // A-1: overlong forms, surrogate code points and out-of-range 4-byte
        // forms are invalid UTF-8 and must be rejected.
        Check(!WebTextDecoder.IsValidUtf8(new byte[] { 0xE0, 0x80, 0x80 }), "overlong 3-byte form rejected");
        Check(!WebTextDecoder.IsValidUtf8(new byte[] { 0xED, 0xA0, 0x80 }), "encoded surrogate rejected");
        Check(!WebTextDecoder.IsValidUtf8(new byte[] { 0xF0, 0x80, 0x80, 0x80 }), "overlong 4-byte form rejected");
        Check(!WebTextDecoder.IsValidUtf8(new byte[] { 0xF4, 0x90, 0x80, 0x80 }), "code point above U+10FFFF rejected");
        Check(WebTextDecoder.IsValidUtf8(new byte[] { 0xE0, 0xA0, 0x80 }), "U+0800 boundary accepted");
        Check(WebTextDecoder.IsValidUtf8(new byte[] { 0xED, 0x9F, 0xBF }), "U+D7FF boundary accepted");
        Check(WebTextDecoder.IsValidUtf8(new byte[] { 0xF4, 0x8F, 0xBF, 0xBF }), "U+10FFFF boundary accepted");

        // The same bytes now fall back to Windows-1250 as legacy text.
        WebTextDecoder.Decode(new byte[] { 0xE0, 0x80, 0x80 }, null, out string cs);
        Equal("windows-1250", cs, "overlong bytes fall back to Windows-1250");

        // NUL bytes are preserved as characters (they are later made displayable).
        Equal("a\0b", WebTextDecoder.Decode(new byte[] { (byte)'a', 0, (byte)'b' }, "utf-8", out _), "NUL byte preserved");
        Equal("a?b", WebText.ToDisplayable("a\0b"), "NUL has no glyph and becomes '?'");

        // UTF-8 BOM detection wins over a conflicting header and is removed.
        byte[] bom = { 0xEF, 0xBB, 0xBF, (byte)'x' };
        Equal("x", WebTextDecoder.Decode(bom, "iso-8859-2", out string bomCs), "UTF-8 BOM wins and is removed");
        Equal("utf-8", bomCs, "BOM charset reported");

        // A-2: UTF-16 BOMs are recognised and the pairs are decoded directly.
        Equal("a", WebTextDecoder.Decode(new byte[] { 0xFF, 0xFE, (byte)'a', 0 }, null, out string u16cs), "UTF-16LE BOM decodes");
        Equal("utf-16le", u16cs, "UTF-16LE charset reported");
        Equal("a", WebTextDecoder.Decode(new byte[] { 0xFE, 0xFF, 0, (byte)'a' }, null, out string beCs), "UTF-16BE BOM decodes");
        Equal("utf-16be", beCs, "UTF-16BE charset reported");
        Equal("Za\u017c\u00f3\u0142w", WebTextDecoder.Decode(
            new byte[] { 0xFF, 0xFE, 0x5A, 0, 0x61, 0, 0x7C, 0x01, 0xF3, 0, 0x42, 0x01, 0x77, 0 }, null, out _),
            "UTF-16LE Polish text");
        Equal("a", WebTextDecoder.Decode(new byte[] { 0xFF, 0xFE, (byte)'a', 0, (byte)'b' }, null, out _), "an odd trailing UTF-16 byte is dropped");

        // The meta charset is sniffed only from the first 2 KiB.
        var late = new byte[4096];
        for (int i = 0; i < late.Length; i++) late[i] = (byte)' ';
        byte[] tag = Encoding.ASCII.GetBytes("<meta charset=iso-8859-2>");
        Array.Copy(tag, 0, late, 3000, tag.Length);
        WebTextDecoder.Decode(late, null, out string lateCs);
        Check(lateCs != "iso-8859-2", "a meta charset after 2 KiB is not used (" + lateCs + ")");

        // Unknown charset names fall back to Latin-1, never throw.
        Equal("ab", WebTextDecoder.Decode(Encoding.ASCII.GetBytes("ab"), "x-unknown-charset", out _), "unknown charset falls back without throwing");
        Equal(null, WebTextDecoder.CharsetFromContentType("text/html; charset="), "empty charset parameter is null");

        // Charset name with mixed case and quotes.
        Equal("windows-1250", WebTextDecoder.CharsetFromContentType("text/html; charset='Windows-1250'"), "quoted charset name is lower-cased");
    }

    // ---------------------------------------------------------------- URLs

    private static void UrlEdges()
    {
        // U-1: IPv6 literals are refused early, with the same rule as the fetch layer.
        Check(!WebUrl.TryParse("http://[::1]:8080/a?b#c", out _), "IPv6 literal refused by the URL parser");
        Check(WebUrl.FromUserInput("http://[::1]/")?.Host == "lite.duckduckgo.com", "an IPv6 address becomes a search");

        // Credentials are stripped, never used, and never sent.
        Check(WebUrl.TryParse("https://user:secret@host.test/x", out WebUrl cred), "credentials parse");
        Equal("host.test", cred.Host, "credentials stripped from the host");
        Check(!cred.ToString().Contains("secret"), "credentials do not survive in the URL string");

        // Percent-encoding round trip: existing escapes are not double-encoded,
        // raw spaces and non-ASCII text are encoded as UTF-8.
        Equal("https://h.test/a%20b?q=%C5%BC", WebUrl.TryParse("https://h.test/a b?q=ż", out WebUrl enc) ? enc.ToString() : null,
            "spaces and non-ASCII encoded once");
        Equal("https://h.test/a%20b", WebUrl.TryParse("https://h.test/a%20b", out WebUrl pre) ? pre.ToString() : null,
            "existing percent escapes kept");

        // Dot segments are removed in parsed and resolved paths.
        Equal("http://h.test/a/c", WebUrl.TryParse("http://h.test/a/./b/../c", out WebUrl dots) ? dots.ToString() : null, "dot segments removed");
        Equal("http://h.test/", WebUrl.TryParse("http://h.test/a/../../", out WebUrl root) ? root.ToString() : null, "parent above root stays at root");

        // Port boundaries.
        Equal("http://h.test/a/c", WebUrl.TryParse("http://h.test/a/./b/../c", out WebUrl nd) ? nd.ToString() : null,
            "initial dot segments are normalised");
        Check(!WebUrl.TryParse("http://h.test:0/", out _), "port 0 rejected");
        Check(!WebUrl.TryParse("http://h.test:65536/", out _), "port 65536 rejected");
        Check(WebUrl.TryParse("http://h.test:65535/", out _), "port 65535 accepted");

        // Empty references keep the document URL except the fragment.
        WebUrl.TryParse("https://h.test/a/b?q=1#frag", out WebUrl baseUrl);
        Equal("https://h.test/a/b?q=1", baseUrl.Resolve("")?.ToString(), "empty reference drops the fragment");
        Equal("https://h.test/a/b?q=1#other", baseUrl.Resolve("#other")?.ToString(), "fragment-only reference replaces the fragment");
        Equal("https://h.test/a/b?q=1", baseUrl.WithoutFragment().ToString(), "WithoutFragment keeps query");

        // A reference that looks like a scheme is not treated as a path.
        Equal(null, baseUrl.Resolve("data:text/html,hi"), "data: is not followed");
        Equal(null, baseUrl.Resolve("tel:+48123"), "tel: is not followed");

        // U-2: a non-ASCII host needs punycode, which this engine does not make;
        // refuse it in the parser instead of failing later in the network layer.
        Check(!WebUrl.TryParse("http://żółw.pl/", out _), "a Unicode host is refused by the URL parser");
        Check(WebUrl.FromUserInput("żółw.pl")?.Host == "lite.duckduckgo.com", "a Unicode host becomes a search");

        // U-3: control characters never enter the host (header-injection guard).
        Check(!WebUrl.TryParse("http://a\r\nb.test/x", out _), "CR/LF in the host is refused");
        Check(!WebUrl.TryParse("http://a\tb.test/x", out _), "TAB in the host is refused");
        Check(!WebUrl.TryParse("http://a b.test/x", out _), "space in the host is refused");
        Check(WebUrl.TryParse("http://a_b.test/x", out _), "underscore in the host is accepted");

        // about: pages ignore fragments and get a default page name.
        Check(WebUrl.TryParse("about:", out WebUrl aboutBlank) && aboutBlank.Path == "blank", "about: defaults to blank");
        Equal("about:help", WebUrl.TryParse("ABOUT:Help", out WebUrl aboutHelp) ? aboutHelp.ToString() : null, "about: is case-insensitive");

        // User input: garbage becomes a search, never a crash.
        Equal(null, WebUrl.FromUserInput("   "), "blank input gives null");
        Equal("http://localhost:8080/", WebUrl.FromUserInput("localhost:8080")?.ToString(), "localhost with a port");
        // U-4: "scheme://" with an unsupported scheme is a search, not a host.
        Equal("lite.duckduckgo.com", WebUrl.FromUserInput("ftp://example.com/x")?.Host,
            "an unsupported scheme with a dot becomes a search");
        Check(WebUrl.FromUserInput("javascript:alert(1)")?.Host == "lite.duckduckgo.com", "javascript: becomes a search");
        Check(WebUrl.FromUserInput("file:///etc/passwd")?.Host == "lite.duckduckgo.com", "file: becomes a search");
        Check(WebUrl.FromUserInput("http://")?.Host == "lite.duckduckgo.com", "a bare scheme becomes a search");

        // A very long URL parses but is refused by the fetch layer's 2048 limit.
        string longUrl = "http://h.test/" + new string('a', 3000);
        Check(WebUrl.TryParse(longUrl, out _), "a 3000-character URL parses in the engine");
        Check(!OtaUrlParser.TryParse(longUrl, true, out _, out string longErr) && longErr.Contains("maximum length"),
            "the fetch layer enforces the 2048-character limit");
    }

    // ---------------------------------------------------------------- redirects

    private static void RedirectResolution()
    {
        Check(OtaUrlParser.TryParse("http://h.test/a/b?q=1", true, out ParsedOtaUrl b, out _), "redirect base parses");

        // Normal relative forms.
        Check(OtaUrlParser.TryResolveRedirect(b, "c", true, out ParsedOtaUrl r1, out _), "relative redirect resolves");
        Equal("http://h.test/a/c", r1.ToString(), "relative redirect replaces the last segment");
        Check(OtaUrlParser.TryResolveRedirect(b, "/c", true, out ParsedOtaUrl r2, out _), "absolute-path redirect resolves");
        Equal("http://h.test/c", r2.ToString(), "absolute-path redirect");
        Check(OtaUrlParser.TryResolveRedirect(b, "//g.test/c", true, out ParsedOtaUrl r3, out _), "network-path redirect resolves");
        Equal("http://g.test/c", r3.ToString(), "network-path redirect keeps the scheme");
        Check(OtaUrlParser.TryResolveRedirect(b, "https://g.test/c", true, out ParsedOtaUrl r4, out _), "cross-host redirect resolves");
        Equal("https://g.test/c", r4.ToString(), "cross-host redirect");

        // Security: HTTPS -> HTTP downgrade is refused; HTTP -> HTTPS is allowed.
        Check(OtaUrlParser.TryParse("https://h.test/", true, out ParsedOtaUrl sec, out _), "HTTPS base parses");
        Check(!OtaUrlParser.TryResolveRedirect(sec, "http://h.test/", true, out _, out string downErr) &&
              downErr.Contains("downgrade"), "HTTPS -> HTTP redirect refused");
        Check(OtaUrlParser.TryResolveRedirect(b, "https://h.test/", true, out _, out _), "HTTP -> HTTPS redirect allowed");

        // Refused forms: empty, control characters, unsupported scheme.
        Check(!OtaUrlParser.TryResolveRedirect(b, " ", true, out _, out _), "empty Location refused");
        Check(!OtaUrlParser.TryResolveRedirect(b, "/a\r\nSet-Cookie: x=1", true, out _, out _), "CRLF injection in Location refused");
        // R-3: a Location with an unsupported scheme is refused, not treated as a path.
        Check(!OtaUrlParser.TryResolveRedirect(b, "ftp://h.test/x", true, out _, out string rftpErr) &&
              rftpErr.Contains("Unsupported redirect scheme"), "unsupported redirect scheme is refused");

        // A fragment in Location is dropped (it is not part of the request); the
        // fetcher re-applies the original navigation fragment.
        Check(OtaUrlParser.TryResolveRedirect(b, "/c#part", true, out ParsedOtaUrl rf, out _), "redirect with a fragment resolves");
        Equal("http://h.test/c", rf.ToString(), "redirect Location fragment is removed");

        // R-1: a query-only Location keeps the current path (RFC 3986 5.3).
        Check(OtaUrlParser.TryResolveRedirect(b, "?page=2", true, out ParsedOtaUrl rq, out _), "query-only redirect resolves");
        Equal("http://h.test/a/b?page=2", rq.ToString(), "query-only Location keeps the path");
        Check(OtaUrlParser.TryResolveRedirect(b, "#part", true, out ParsedOtaUrl rh, out _), "fragment-only redirect resolves");
        Equal("http://h.test/a/b?q=1", rh.ToString(), "fragment-only redirect keeps path and query");

        // R-2: dot segments are removed from every resolved path.
        Check(OtaUrlParser.TryResolveRedirect(b, "../c", true, out ParsedOtaUrl rd, out _), "'..' redirect resolves");
        Equal("http://h.test/c", rd.ToString(), "'..' is normalised out of the request path");
        Check(OtaUrlParser.TryResolveRedirect(b, "/a/./x/../c", true, out ParsedOtaUrl rdn, out _), "/./ and /../ normalise");
        Equal("http://h.test/a/c", rdn.ToString(), "dot segments removed from an absolute path");

        // Port and host normalisation.
        Check(OtaUrlParser.TryResolveRedirect(b, "HTTP://G.TEST:80/x", true, out ParsedOtaUrl rn, out _), "upper-case redirect host parses");
        Equal("http://g.test/x", rn.ToString(), "host is lower-cased and the default port is left out");
    }

    // ---------------------------------------------------------------- memory limits

    private static void MemoryLimits()
    {
        // Node cap: parsing stops at MaxNodes instead of growing without bound.
        var sb = new StringBuilder("<html><body>");
        for (int i = 0; i < HtmlParser.MaxNodes / 2 + 5000; i++) sb.Append("<b>x</b>");
        string capHtml = sb.ToString();
        var sw = Stopwatch.StartNew();
        HtmlDocument capped = HtmlParser.Parse(capHtml);
        sw.Stop();
        long nodes = CountNodes(capped.Root);
        Check(nodes <= HtmlParser.MaxNodes + 2, "node cap holds (" + nodes + " <= " + HtmlParser.MaxNodes + "+2)");
        Check(sw.Elapsed.TotalSeconds < 30, "node-cap parse finishes in " + sw.Elapsed.TotalSeconds.ToString("0.00") + " s");
        // M-1: the cut is now reported on the document.
        Check(nodes >= HtmlParser.MaxNodes - 2, "the cap cuts the document");
        Check(capped.Truncated, "a cut document sets Truncated");
        Check(!HtmlParser.Parse("<p>small</p>").Truncated, "a normal document is not marked truncated");

        // Depth cap: deeper nesting is flattened, not recursive without bound.
        string deep = new StringBuilder().Insert(0, "<div>", 20000).Append("x").ToString();
        WebLayout deepLayout = Page(deep).GetLayout(400, M);
        Check(deepLayout.Lines.Count == 1, "20000 nested divs stay one line");

        // Style source cap.
        var styles = new StringBuilder();
        for (int i = 0; i < 120; i++) styles.Append("<style>p{color:#").Append((i % 10)).Append("00000}</style>");
        HtmlDocument styleDoc = HtmlParser.Parse(styles.ToString());
        Equal(HtmlParser.MaxStyleSources, styleDoc.StyleSources.Count, "style source cap");

        // Style sheet rule cap (production CSS engine is only asserted, not changed).
        var css = new StringBuilder();
        for (int i = 0; i < CssStyleSheet.MaxRules + 500; i++) css.Append(".c").Append(i).Append("{color:#123456}");
        CssStyleSheet sheet = CssStyleSheet.Parse(css.ToString());
        Check(sheet.Rules.Count <= CssStyleSheet.MaxRules, "CSS rule cap (" + sheet.Rules.Count + " <= " + CssStyleSheet.MaxRules + ")");

        // Memory estimate is monotonic with content and includes the layout only
        // until ReleaseLayout.
        WebPage p = Page("<p>" + new string('x', 20000) + "</p>");
        long docOnly = p.EstimatedBytes;
        p.GetLayout(600, M);
        Check(p.EstimatedBytes > docOnly, "the estimate counts the layout");
        p.ReleaseLayout();
        Equal(docOnly, p.EstimatedBytes, "ReleaseLayout returns to the document's share");

        // Layout cache holds one layout: alternating widths do not accumulate.
        p = Page("<p>" + new string('y', 8000) + "</p>");
        p.GetLayout(800, M);
        long at800 = p.EstimatedBytes;
        for (int i = 0; i < 20; i++)
            p.GetLayout(i % 2 == 0 ? 400 : 800, M);
        p.GetLayout(800, M);
        Equal(at800, p.EstimatedBytes, "alternating layout widths keep one cached layout");
    }

    private static void HugeDocuments()
    {
        // ~3 MiB document, the page size the fetcher allows (WebFetcher.MaxPageBytes).
        const long pageLimit = 3L * 1024 * 1024;
        var sb = new StringBuilder("<html><body><title>huge</title>");
        string para = new string('x', 100);
        while (sb.Length < pageLimit) sb.Append("<p>").Append(para).Append("</p>");
        string html = sb.ToString();
        var sw = Stopwatch.StartNew();
        WebPage p = Page(html);
        WebLayout l = p.GetLayout(840, M);
        sw.Stop();
        Check(l.Lines.Count > 1000, "a 3 MiB document lays out (" + l.Lines.Count + " lines)");
        Check(sw.Elapsed.TotalSeconds < 60, "3 MiB parse+layout in " + sw.Elapsed.TotalSeconds.ToString("0.00") + " s");
        Check(p.EstimatedBytes > html.Length, "the estimate covers a multi-megabyte document");

        // One enormous text node: wrapping is cut by MaxLines, no exception.
        string giant = new string('z', 3 * 1024 * 1024);
        sw.Restart();
        WebLayout gl = Page(giant).GetLayout(600, M);
        sw.Stop();
        Check(gl.Truncated, "a single 3 MiB line is marked truncated");
        // M-2: an unbroken token (a long URL or minified text) must stop at MaxLines.
        Check(gl.Lines.Count <= WebLayoutEngine.MaxLines,
            "one unbroken word stops at the line cap (" + gl.Lines.Count + " <= " + WebLayoutEngine.MaxLines + ")");
        Check(sw.Elapsed.TotalSeconds < 60, "huge text node layout in " + sw.Elapsed.TotalSeconds.ToString("0.00") + " s");

        // Thousands of tiny paragraphs: bounded time and memory.
        sb.Clear();
        for (int i = 0; i < 40000; i++) sb.Append("<p>w</p>");
        string many = sb.ToString();
        sw.Restart();
        WebLayout ml = Page(many).GetLayout(600, M);
        sw.Stop();
        Check(ml.Lines.Count > 0 && sw.Elapsed.TotalSeconds < 60, "40000 paragraphs lay out in " + sw.Elapsed.TotalSeconds.ToString("0.00") + " s");

        // A megabyte-sized attribute value is decoded without runaway growth.
        string attr = "<div title=\"" + new string('a', 1024 * 1024) + "\">t</div>";
        sw.Restart();
        HtmlDocument ad = HtmlParser.Parse(attr);
        sw.Stop();
        Check(ad.Root != null && sw.Elapsed.TotalSeconds < 30, "1 MiB unknown attribute is skipped in " + sw.Elapsed.TotalSeconds.ToString("0.00") + " s");

        // Many entities: linear work, no exception. 99999 lone '&' stay text and
        // the final '&amp;' collapses, so the result is 100000 characters.
        string ent = new string('&', 100000) + "amp;";
        Equal(100000, HtmlEntities.Decode(ent).Length, "100000 '&' characters are kept as text");
    }

    // ---------------------------------------------------------------- reloads

    // ------------------------------------------------------------- content sniffing

    private static void ContentSniffing()
    {
        static byte[] Bytes(params int[] v)
        {
            byte[] b = new byte[v.Length];
            for (int i = 0; i < v.Length; i++) b[i] = (byte)v[i];
            return b;
        }
        static byte[] Ascii(string s)
        {
            byte[] b = new byte[s.Length];
            for (int i = 0; i < s.Length; i++) b[i] = (byte)s[i];
            return b;
        }

        // F-1: no Content-Type. Markup is a page; text without a type stays text;
        // a binary body is neither, so it is not parsed as HTML.
        Check(WebContentSniff.LooksLikeHtml(Ascii("<!DOCTYPE html><p>x")), "doctype is HTML");
        Check(WebContentSniff.LooksLikeHtml(Ascii("  \r\n\t<p>x")), "leading space before '<' is HTML");
        Check(WebContentSniff.LooksLikeHtml(Bytes(0xEF, 0xBB, 0xBF, '<', 'p', '>')), "UTF-8 BOM then '<' is HTML");
        Check(!WebContentSniff.LooksLikeHtml(Ascii("hello world")), "plain text is not HTML");
        Check(!WebContentSniff.LooksLikeHtml(Array.Empty<byte>()), "empty body is not HTML");
        Check(!WebContentSniff.LooksLikeHtml(null), "null body is not HTML");

        Check(WebContentSniff.LooksLikeText(Ascii("hello world\n")), "plain text is text");
        Check(WebContentSniff.LooksLikeText(Ascii("\xC5\xBC\xC3\xB3\xC5\x82w")), "UTF-8 text is text");
        Check(WebContentSniff.LooksLikeText(Array.Empty<byte>()), "empty body is text");

        Check(!WebContentSniff.LooksLikeText(Bytes(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)), "PNG header is not text");
        Check(!WebContentSniff.LooksLikeText(Bytes(0, 1, 2, 3, 4, 5, 6, 7)), "NUL bytes are not text");
        Check(!WebContentSniff.LooksLikeHtml(Bytes(0x89, 0x50, 0x4E, 0x47)), "PNG header is not HTML");

        // The decision used by WebFetcher: only HTML goes to the HTML parser.
        byte[] png = Bytes(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
        Check(!WebContentSniff.LooksLikeHtml(png) && !WebContentSniff.LooksLikeText(png),
            "a binary body without a type becomes an error page, not a page");
    }

    private static void ReloadCycles()
    {
        // Repeated load/layout/release of the same page must not grow the heap.
        var sb = new StringBuilder("<html><body>");
        for (int i = 0; i < 400; i++) sb.Append("<p>paragraph ").Append(i).Append(" with some words to wrap</p>");
        string html = sb.ToString();

        long baseline = 0;
        for (int round = 0; round < 40; round++)
        {
            WebPage p = Page(html);
            WebLayout l = p.GetLayout(840, M);
            Check(l.Lines.Count > 0, "reload round " + round + " lays out");
            p.ReleaseLayout();
            p = null;
            l = null;
            if (round % 10 == 9)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                long now = GC.GetTotalMemory(true);
                if (round == 9) baseline = now;
                Check(now - baseline < 16L * 1024 * 1024,
                    "repeated reloads keep the heap bounded (round " + (round + 1) + ": +" + ((now - baseline) / 1024) + " KiB)");
            }
        }

        // History: 500 pushes stay at MaxEntries and inside the cache budget.
        var h = new WebHistory { CacheBudgetBytes = 2L * 1024 * 1024 };
        for (int i = 0; i < 500; i++)
        {
            WebPage p = Page("<p>page " + i + " " + new string('h', 5000) + "</p>", url: "https://r.test/p" + i);
            h.Push(p.Url, p);
        }
        Equal(WebHistory.MaxEntries, h.Count, "history entry cap after 500 pushes");
        Check(h.CachedBytes <= h.CacheBudgetBytes, "history cache budget after 500 pushes (" + h.CachedBytes + " <= " + h.CacheBudgetBytes + ")");

        // The current page is always kept, even when it alone is over budget.
        h = new WebHistory { CacheBudgetBytes = 1 };
        WebPage current = Page("<p>" + new string('c', 10000) + "</p>", url: "https://r.test/current");
        h.Push(current.Url, current);
        h.Trim();
        Check(h.Current?.Page != null, "the current page survives an impossible budget");

        // Going back and forth over cached pages does not duplicate pages.
        h = new WebHistory();
        WebPage shared = Page("<p>shared</p>", url: "https://r.test/s");
        h.Push(shared.Url, shared);
        h.Push(shared.Url.Resolve("#a"), shared);
        long once = shared.EstimatedBytes;
        h.Go(-1);
        h.Go(1);
        Equal(once * 2, h.CachedBytes, "back/forward over a shared page does not duplicate it");
    }

    // ---------------------------------------------------------------- error pages

    private static void NetworkErrorPages()
    {
        WebUrl.TryParse("https://err.test/a", out WebUrl u);
        string[] details =
        {
            "DNS lookup failed for err.test",
            "Connection reset by peer\n(retry later)",
            new string('e', 4000),
            "Nie można połączyć się z serwerem — ąęćłńóśźż",
            "<script>alert(1)</script> & \"quotes\"",
        };
        foreach (string detail in details)
        {
            WebPage p = WebPage.Error(u, "Could not load the page", detail);
            WebLayout l = p.GetLayout(500, M);
            Check(p.IsError && l.Lines.Count > 2, "error page lays out: " + Short(detail));
            Check(p.Document.Root.Find("script") == null, "markup from a detail is escaped, not parsed");
            Check(p.Document.Root.Find("img") == null, "no element is created from an error detail");
            string text = AllText(l);
            Check(text.Length > 0, "error page has readable text");
        }

        WebPage noUrl = WebPage.Error(null, "Invalid address", "The address could not be understood.");
        Check(noUrl.GetLayout(400, M).Lines.Count > 0, "error page without a URL");

        // Cancelled and bad-network results have no page: the fetcher returns null
        // for a cancelled load and an error page otherwise. The host can only
        // check the error page side; the HTTP client tests cover the result codes.
        Check(WebPage.Error(u, "HTTP 404 Not Found", "the server said no").Title.Contains("404"), "status text reaches the title");
    }

    private static string AllText(WebLayout l)
    {
        var sb = new StringBuilder();
        foreach (WebLine line in l.Lines)
            foreach (WebRun r in line.Runs)
                sb.Append(r.Text).Append(' ');
        return sb.ToString();
    }

    // ---------------------------------------------------------------- perf / RAM

    /// <summary>
    /// dotnet run -c Release -- perf: time and memory for a fixed set of documents,
    /// plus a repeated-reload heap check. Machine-readable lines for the audit doc.
    /// </summary>
    public static int Perf()
    {
        (string name, string html)[] docs = BuildPerfDocs();
        Console.WriteLine("PERF columns: name bytes decode_ms parse_ms layout_ms lines page_kib alloc_kib");
        foreach (var (name, html) in docs)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(html);
            // Warm up the JIT and the static caches.
            for (int i = 0; i < 2; i++)
            {
                string warm = WebTextDecoder.Decode(bytes, null, out string wcs);
                WebPage wp = WebPage.FromHtml(null, warm, wcs, bytes.Length);
                wp.GetLayout(840, M);
            }
            GC.Collect();
            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            double bestDecode = double.MaxValue, bestParse = double.MaxValue, bestLayout = double.MaxValue;
            int lines = 0;
            long pageKiB = 0;
            for (int round = 0; round < 5; round++)
            {
                long t0 = Stopwatch.GetTimestamp();
                string text = WebTextDecoder.Decode(bytes, null, out string cs);
                long t1 = Stopwatch.GetTimestamp();
                WebPage p = WebPage.FromHtml(null, text, cs, bytes.Length);
                long t2 = Stopwatch.GetTimestamp();
                WebLayout l = p.GetLayout(840, M);
                long t3 = Stopwatch.GetTimestamp();
                bestDecode = Math.Min(bestDecode, Ms(t0, t1));
                bestParse = Math.Min(bestParse, Ms(t1, t2));
                bestLayout = Math.Min(bestLayout, Ms(t2, t3));
                lines = l.Lines.Count;
                pageKiB = p.EstimatedBytes / 1024;
            }
            long allocKiB = (GC.GetAllocatedBytesForCurrentThread() - alloc0) / 1024;
            Console.WriteLine("PERF " + name + " " + bytes.Length + " " +
                bestDecode.ToString("F2", CultureInfo.InvariantCulture) + " " +
                bestParse.ToString("F2", CultureInfo.InvariantCulture) + " " +
                bestLayout.ToString("F2", CultureInfo.InvariantCulture) + " " + lines + " " + pageKiB + " " + allocKiB);
        }

        // Repeated reloads: parse, lay out and drop the same 300 KiB page 30 times.
        string reloadHtml = docs[1].html;
        byte[] reloadBytes = Encoding.UTF8.GetBytes(reloadHtml);
        long before = 0;
        for (int round = 0; round < 30; round++)
        {
            string text = WebTextDecoder.Decode(reloadBytes, null, out string cs);
            WebPage p = WebPage.FromHtml(null, text, cs, reloadBytes.Length);
            p.GetLayout(840, M);
            p.ReleaseLayout();
            p = null;
            text = null;
            if (round == 4)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                before = GC.GetTotalMemory(true);
            }
        }
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        long after = GC.GetTotalMemory(true);
        Console.WriteLine($"RELOAD rounds=30 heap_before_kib={before / 1024} heap_after_kib={after / 1024} delta_kib={(after - before) / 1024}");

        // Layout at several widths, from one page, in both views.
        WebUrl.TryParse("https://perf.test/", out WebUrl pu);
        WebPage page = WebPage.FromHtml(pu, reloadHtml, "utf-8", reloadBytes.Length);
        foreach (int width in new[] { 320, 600, 840, 1280 })
        {
            long t0 = Stopwatch.GetTimestamp();
            page.GetLayout(width, M);
            Console.WriteLine("WIDTH " + width + " layout_ms=" + Ms(t0, Stopwatch.GetTimestamp()).ToString("F2", CultureInfo.InvariantCulture) +
                " lines=" + page.GetLayout(width, M).Lines.Count);
        }
        return 0;
    }

    private static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

    private static (string, string)[] BuildPerfDocs()
    {
        string small = "<html><head><title>small</title></head><body><h1>Title</h1><p>Hello <b>world</b>.</p></body></html>";

        var medium = new StringBuilder("<html><head><title>medium</title><style>p{margin:4px} h2{color:#334455}</style></head><body>");
        for (int i = 0; i < 800; i++)
            medium.Append("<h2>Section ").Append(i).Append("</h2><p>Some text with a <a href=\"/l").Append(i)
                  .Append("\">link</a> and   extra   spaces that wrap across lines in a narrow window.</p>");
        medium.Append("</body></html>");

        var large = new StringBuilder("<html><head><title>large</title></head><body>");
        string filler = new string('x', 120);
        while (large.Length < 2_700_000) large.Append("<p>").Append(filler).Append("</p>");
        large.Append("</body></html>");

        var malformed = new StringBuilder("<html><body>");
        for (int i = 0; i < 5000; i++)
            malformed.Append(i % 3 == 0 ? "<p>unclosed " : i % 3 == 1 ? "</span>stray " : "<div><b>");
        malformed.Append("</body>");

        var polish = new StringBuilder("<html><head><title>polish</title></head><body>");
        for (int i = 0; i < 2000; i++)
            polish.Append("<p>Zażółć gęślą jaźń — „cytaty” i € ").Append(i).Append("</p>");
        polish.Append("</body></html>");

        return new[]
        {
            ("small", small),
            ("medium", medium.ToString()),
            ("large", large.ToString()),
            ("malformed", malformed.ToString()),
            ("polish", polish.ToString()),
        };
    }
}
