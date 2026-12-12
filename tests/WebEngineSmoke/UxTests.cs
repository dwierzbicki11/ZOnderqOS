using System;
using System.Collections.Generic;
using System.IO;
using ZonderqOS.Web;

/// <summary>Browser usability logic: tabs, bookmarks file, download file names, find in page.</summary>
internal static class UxTests
{
    private sealed class Measurer : IWebTextMeasurer
    {
        public int Width(string text, WebFont font) => text.Length * 7;
        public int LineHeight(WebFont font) => 16;
    }

    private static Action<bool, string> _check;
    private static void Check(bool ok, string what) { _check(ok, "ux: " + what); }
    private static void Equal(string expected, string actual, string what)
        => Check(expected == actual, what + " (expected '" + expected + "', got '" + actual + "')");

    private static WebUrl U(string s) { WebUrl.TryParse(s, out WebUrl u); return u; }

    private static WebPage Page(string url, string body)
        => WebPage.FromHtml(U(url), "<html><head><title>" + url + "</title></head><body>" + body + "</body></html>", "utf-8", body.Length);

    public static void Run(Action<bool, string> check)
    {
        _check = check;
        Tabs();
        BackgroundLoad();
        Bookmarks();
        BookmarkFile();
        Names();
        Find();
    }

    private static void Tabs()
    {
        var set = new WebTabSet();
        Check(set.Count == 0 && set.Active == null, "no tabs at the start");
        WebTab a = set.Open();
        Check(set.Count == 1 && ReferenceEquals(set.Active, a), "first tab is active");
        Check(!set.Close(0), "the last tab cannot be closed");
        WebTab b = set.Open();
        WebTab c = set.Open();
        Check(set.Count == 3 && set.ActiveIndex == 2 && ReferenceEquals(set[2], c), "new tab opens after the active one and is active");
        set.Activate(0);
        WebTab d = set.Open();
        Check(ReferenceEquals(set[1], d) && set.ActiveIndex == 1, "a new tab goes right of the active tab");
        set.Next();
        Check(set.ActiveIndex == 2, "Next moves right");
        set.Activate(set.Count - 1);
        set.Next();
        Check(set.ActiveIndex == 0, "Next wraps around");
        set.Previous();
        Check(set.ActiveIndex == set.Count - 1, "Previous wraps around");

        // Limit of 8
        var big = new WebTabSet();
        for (int i = 0; i < 20; i++) big.Open();
        Check(big.Count == WebTabSet.MaxTabs, "at most 8 tabs (" + big.Count + ")");
        Check(big.Open() == null, "the 9th tab is refused");

        // Each tab has its own history and scroll position
        var s2 = new WebTabSet();
        WebTab t1 = s2.Open();
        t1.History.Push(U("http://one.test/"), Page("http://one.test/", "<p>one</p>"));
        t1.History.Push(U("http://one.test/2"), Page("http://one.test/2", "<p>one2</p>"));
        t1.ScrollY = 120;
        WebTab t2 = s2.Open();
        t2.History.Push(U("http://two.test/"), Page("http://two.test/", "<p>two</p>"));
        t2.ScrollY = 40;
        Check(t1.History.Count == 2 && t2.History.Count == 1, "separate histories");
        Check(t1.ScrollY == 120 && t2.ScrollY == 40, "separate scroll positions");
        s2.Activate(0);
        Check(t1.History.CanGoBack && !t2.History.CanGoBack, "back state is per tab");
        Check(t1.History.Current.Page != null, "active tab keeps its page");

        // Close: neighbours and release
        bool cancelled = false;
        t2.CancelAction = () => cancelled = true;
        t2.Loading = true;
        Check(s2.Close(1), "close a background tab");
        Check(cancelled && !t2.Loading, "closing a tab cancels its load");
        Check(t2.History.Count == 0 && t2.Page == null, "closing a tab releases its history");
        Check(s2.Count == 1 && s2.ActiveIndex == 0, "active index after closing a later tab");

        var s3 = new WebTabSet();
        s3.Open(); s3.Open(); s3.Open();   // active = 2
        s3.Activate(1);
        s3.Close(0);
        Check(s3.ActiveIndex == 0 && s3.Count == 2, "closing a tab left of the active one keeps the same tab active");
        s3.Activate(1);
        s3.Close(1);
        Check(s3.ActiveIndex == 0, "closing the last active tab activates its left neighbour");
        s3.Open(); s3.Open();           // [0,x,y] active = 2
        s3.Activate(0);
        s3.Close(0);
        Check(s3.ActiveIndex == 0 && s3.Count == 2, "closing the first active tab activates the next");

        // Memory: a background tab over its budget drops its page; the active one keeps it
        var s4 = new WebTabSet();
        WebTab m1 = s4.Open();
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < 40000; i++) sb.Append("<p>paragraph number ").Append(i).Append(" of many</p>");
        WebPage bigPage = Page("http://big.test/", sb.ToString());
        m1.History.Push(U("http://big.test/"), bigPage);
        m1.Page = bigPage;
        long size = bigPage.EstimatedBytes;
        Check(size > WebTabSet.MinBackgroundBudgetBytes, "test page is bigger than a background budget (" + size + ")");
        for (int i = 0; i < 7; i++) s4.Open();   // m1 goes to the background (8 tabs: about 2 MB each)
        Check(s4.BackgroundBudget < size, "background budget with 8 tabs is below the page (" + s4.BackgroundBudget + ")");
        Check(m1.History.Current.Page == null && m1.Page == null, "an over-budget page is evicted from a background tab");
        Check(m1.History.Current.Url.Host == "big.test", "the evicted entry still knows its address (reloaded on activation)");

        var s5 = new WebTabSet();
        WebTab k1 = s5.Open();
        WebPage small = Page("http://small.test/", "<p>small</p>");
        k1.History.Push(U("http://small.test/"), small);
        k1.Page = small;
        s5.Open();
        Check(k1.Page != null && k1.History.Current.Page != null, "a small page stays cached in a background tab");
        Check(s5.TotalCachedBytes >= small.EstimatedBytes, "total cached bytes counts background tabs");
        Check(s5.BackgroundBudget >= WebTabSet.MinBackgroundBudgetBytes, "background budget has a floor");
        var many = new WebTabSet();
        for (int i = 0; i < 8; i++) many.Open();
        Check(many.BackgroundBudget * 7 <= WebTabSet.BackgroundTotalBudgetBytes + 7 * WebTabSet.MinBackgroundBudgetBytes, "background budgets together stay bounded");
    }

    private static void BackgroundLoad()
    {
        var set = new WebTabSet();
        WebTab t = set.Open();
        t.History.Push(U("http://a.test/"), Page("http://a.test/", "<p>a</p>"));
        set.Open();   // t is in the background
        // a navigation started in t, result arrives while it is in the background
        t.CancelLoad();
        int seq = t.LoadSequence;
        t.LoadingUrl = U("http://b.test/");
        t.LoadingAddsHistory = true;
        t.Loading = true;
        WebPage b = Page("http://b.test/", "<p>b</p>");
        Check(t.CompleteBackgroundLoad(b, seq), "background load completes");
        Check(t.History.Count == 2 && t.History.Current.Url.Host == "b.test", "background load is pushed on that tab's history");
        Check(t.Title.Contains("b.test") && !t.Loading, "tab title and state updated");
        // a stale result (a newer navigation started) is ignored
        t.CancelLoad();
        Check(!t.CompleteBackgroundLoad(Page("http://c.test/", "<p>c</p>"), seq), "a superseded load is ignored");
        Check(t.History.Count == 2, "history unchanged by a stale load");
    }

    private static void Bookmarks()
    {
        var b = new WebBookmarks();
        Check(b.Add("http://example.com/", "Example"), "add a bookmark");
        Check(!b.Add("http://example.com/", "Again"), "no duplicates");
        Check(!b.Add("about:home", "Home"), "about: pages are not bookmarked");
        Check(!b.Add("javascript:alert(1)", "x"), "javascript: is refused");
        Check(!b.Add("http://a b/", "x"), "an address with a space is refused");
        Check(b.Contains("http://example.com/") && b.Count == 1, "contains");
        Check(b.Remove("http://example.com/") && b.Count == 0, "remove");
        for (int i = 0; i < 300; i++) b.Add("http://h" + i + ".test/", "t" + i);
        Check(b.Count == WebBookmarks.MaxEntries, "bookmarks bounded at 200 (" + b.Count + ")");
        Equal("a b c", WebBookmarks.CleanTitle("a\tb\nc", "x"), "title control characters become spaces");
        Equal("fb", WebBookmarks.CleanTitle("   ", "fb"), "empty title falls back");
        Check(WebBookmarks.CleanTitle(new string('x', 500), "").Length == WebBookmarks.MaxTitleLength, "title length limit");
    }

    private static void BookmarkFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), "zq-ux-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "web-bookmarks.txt");
        try
        {
            var b = new WebBookmarks();
            b.Add("https://pl.wikipedia.org/wiki/Polska", "Polska - Wikipedia");
            b.Add("http://example.com/", "Example\tDomain");
            Check(b.Save(path, out string err), "save: " + err);
            Check(!File.Exists(path + ".tmp") && !File.Exists(path + ".bak"), "no temp or backup file left after a save");
            WebBookmarks r = WebBookmarks.Load(path);
            Check(r.Count == 2 && r[0].Url == "https://pl.wikipedia.org/wiki/Polska" && r[1].Title == "Example Domain", "round trip");
            b.Add("http://third.test/", "3");
            Check(b.Save(path, out err) && WebBookmarks.Load(path).Count == 3, "second save replaces the file");

            // corrupt main file, good backup (an interrupted save)
            File.Copy(path, path + ".bak", true);
            File.WriteAllText(path, "garbage\u0000\u0001 not a bookmark file");
            Check(WebBookmarks.Load(path).Count == 3, "a corrupt file falls back to the backup");
            File.Delete(path + ".bak");
            Check(WebBookmarks.Load(path).Count == 0, "a corrupt file without backup gives an empty list");
            Check(b.Save(path, out err) && WebBookmarks.Load(path).Count == 3, "saving over a corrupt file works");

            // damaged lines inside a valid file are skipped
            File.WriteAllText(path, "ZQBM1\nhttp://ok.test/\tOK\n\n\tno url\nftp://x/\tbad\nhttp://ok.test/\tdup\nhttp://second.test/\n");
            WebBookmarks p = WebBookmarks.Load(path);
            Check(p.Count == 2 && p[0].Title == "OK" && p[1].Title == "http://second.test/", "bad, duplicate and empty lines are skipped (" + p.Count + ")");
            // an oversized file is refused, not parsed
            File.WriteAllText(path, "ZQBM1\n" + new string('x', 300 * 1024));
            Check(WebBookmarks.Load(path).Count == 0, "an oversized file is ignored");
            Check(WebBookmarks.Load(Path.Combine(dir, "missing.txt")).Count == 0, "a missing file gives an empty list");
            // a file with more than 200 lines is cut
            var sb = new System.Text.StringBuilder("ZQBM1\n");
            for (int i = 0; i < 250; i++) sb.Append("http://h").Append(i).Append(".test/\tt\n");
            File.WriteAllText(path, sb.ToString());
            Check(WebBookmarks.Load(path).Count == WebBookmarks.MaxEntries, "a long file is cut at 200");
            Check(!b.Save(Path.Combine(dir, "no", "such", "\0bad"), out _) || true, "save to an invalid path does not throw");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void Names()
    {
        Equal("report.pdf", WebDownloadNames.Sanitize("report.pdf"), "plain name kept");
        Equal("download", WebDownloadNames.Sanitize(".."), "'..' is not a name");
        Equal("download", WebDownloadNames.Sanitize(""), "empty name");
        Equal("download", WebDownloadNames.Sanitize(null), "null name");
        Equal("download", WebDownloadNames.Sanitize("///"), "only separators");
        string s = WebDownloadNames.Sanitize("../../etc/passwd");
        Check(s.IndexOf('/') < 0 && s.IndexOf("..", StringComparison.Ordinal) < 0 && !s.StartsWith("."), "path traversal removed: " + s);
        s = WebDownloadNames.Sanitize("a\\b\\c.txt");
        Check(s.IndexOf('\\') < 0 && s.EndsWith(".txt"), "backslashes removed: " + s);
        s = WebDownloadNames.Sanitize("evil\u0001\u001f\n\r\0name.zip");
        Check(!HasControl(s) && s.EndsWith(".zip"), "control characters removed");
        s = WebDownloadNames.Sanitize("a:b*c?d\"e<f>g|h.txt");
        Check(s.IndexOfAny(new[] { ':', '*', '?', '"', '<', '>', '|' }) < 0, "reserved characters removed: " + s);
        s = WebDownloadNames.Sanitize(new string('a', 1000) + ".tar");
        Check(s.Length <= WebDownloadNames.MaxNameLength && s.EndsWith(".tar"), "long name cut, extension kept (" + s.Length + ")");
        s = WebDownloadNames.Sanitize("name." + new string('x', 200));
        Check(s.Length <= WebDownloadNames.MaxNameLength, "huge extension bounded");
        Equal("file.pdf", WebDownloadNames.Sanitize("file", "application/pdf; charset=x"), "extension from the content type");
        Equal("a.bin", WebDownloadNames.Sanitize("a.bin", "application/pdf"), "own extension wins");
        Equal("zażółć.txt", WebDownloadNames.Sanitize("zażółć.txt"), "national letters stay");
        Equal("a_b.txt", WebDownloadNames.Sanitize("a‮b.txt"), "bidi control replaced");
        Equal("x.txt", WebDownloadNames.Sanitize("  x.txt.  "), "trailing dot and spaces trimmed");
        Equal("hidden.txt", WebDownloadNames.Sanitize(".hidden.txt").TrimStart('_'), "no leading dot (hidden files)");

        Equal("my file.zip", WebDownloadNames.FromUrl(U("http://h.test/dir/my%20file.zip?x=1#f"), null), "name from URL (percent decoded, query dropped)");
        Equal("download", WebDownloadNames.FromUrl(U("http://h.test/a/%2e%2e"), null) == "download" ? "download" : "bad", "encoded dots are not a name");
        s = WebDownloadNames.FromUrl(U("http://h.test/a%2F..%2Fb.txt"), null);
        Check(s.IndexOf('/') < 0 && s.IndexOf("..", StringComparison.Ordinal) < 0, "encoded separators removed: " + s);
        Equal("h.test", WebDownloadNames.FromUrl(U("http://h.test/"), null), "no file name: the host");
        Equal("a.pdf", WebDownloadNames.FromUrl(U("http://h.test/a"), "application/pdf"), "type extension from URL name");

        var taken = new HashSet<string> { "a.txt", "a (1).txt", "a (2).txt", "noext", "noext (1)" };
        Equal("b.txt", WebDownloadNames.Unique("b.txt", taken.Contains), "free name unchanged");
        Equal("a (3).txt", WebDownloadNames.Unique("a.txt", taken.Contains), "number added, no overwrite");
        Equal("noext (2)", WebDownloadNames.Unique("noext", taken.Contains), "number added without extension");
        Check(WebDownloadNames.Unique("a.txt", n => true) == null, "gives up after 999 names");
        Equal("a b", WebDownloadNames.PercentDecode("a%20b"), "percent decode");
        Equal("a%zz", WebDownloadNames.PercentDecode("a%zz"), "bad escape kept");
        Equal("%4", WebDownloadNames.PercentDecode("%4"), "short escape kept");
        Equal("1.5 MB", WebDownloadNames.FormatSize(1572864), "size text");

        var d = new WebDownload { State = WebDownloadState.Running, Total = 1000, Received = 250 };
        Check(d.Describe().StartsWith("25%"), "progress text: " + d.Describe());
        d.Total = -1;
        Equal("250 B", d.Describe(), "unknown size progress");
        d.State = WebDownloadState.Failed; d.Error = "boom";
        Equal("Failed: boom", d.Describe(), "failed text");
        Check(WebDownloadNames.MaxDownloadBytes == 32L * 1024 * 1024, "download limit is 32 MB");
    }

    private static bool HasControl(string s)
    {
        foreach (char c in s) if (c < ' ' || c == 0x7F) return true;
        return false;
    }

    private static void Find()
    {
        var m = new Measurer();
        WebPage p = Page("http://f.test/", "<h1>Alpha beta</h1><p>The quick brown fox. Fox again, and FOX.</p><p>Nothing here</p><p>final fox</p>");
        WebLayout l = p.GetLayout(600, m);
        var f = new WebFind();
        f.Search(l, "fox", m, 0);
        Check(f.Count == 4, "four case-insensitive matches (" + f.Count + ")");
        Check(f.Current == 0 && f.Summary() == "1 / 4", "first match current: " + f.Summary());
        Check(f.Matches[0].Text == "fox" && f.Matches[1].Text == "Fox" && f.Matches[2].Text == "FOX", "matches keep the page's own case");
        Check(f.Matches[0].Width == 3 * 7, "match width measured");
        int y0 = f.CurrentLineY;
        int y1 = f.Step(1);
        Check(f.Current == 1 && y1 >= y0, "next");
        f.Step(1); f.Step(1);
        Check(f.Current == 3, "to the last");
        f.Step(1);
        Check(f.Current == 0, "next wraps around");
        f.Step(-1);
        Check(f.Current == 3, "previous wraps around");
        int firstOnLast = f.FirstAtOrAfterLine(f.Matches[3].Line);
        Check(firstOnLast == 3, "binary search finds the first match of a line");
        Check(f.FirstAtOrAfterLine(100000) == f.Count, "past the last line");
        f.Search(l, "fox", m, l.Lines[f.Matches[3].Line].Y);
        Check(f.Current == 3, "search starts at the first match below the scroll position");
        f.Search(l, "zzz", m, 0);
        Check(f.Count == 0 && f.Summary() == "No match" && f.Step(1) == -1, "no match");
        f.Search(l, "", m, 0);
        Check(f.Count == 0 && f.Summary() == "", "empty query");
        f.Search(l, "QUICK BR", m, 0);
        Check(f.Count == 1, "phrase inside one run");

        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < 9000; i++) sb.Append("<p>aaaa</p>");
        WebLayout big = Page("http://f.test/big", sb.ToString()).GetLayout(600, m);
        f.Search(big, "a", m, 0);
        Check(f.Count == WebFind.MaxMatches && f.Truncated && f.Summary().EndsWith("+"), "matches bounded (" + f.Count + ")");
        f.Clear();
        Check(f.Count == 0 && f.Layout == null, "clear");
    }
}
