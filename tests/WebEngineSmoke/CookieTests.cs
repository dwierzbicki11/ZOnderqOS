using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ZonderqOS.SystemCore.Networking;
using ZonderqOS.Web;

/// <summary>Host tests for the browser cookie jar (parser, matching, policy, bounds, threads).</summary>
internal static class CookieTests
{
    private static Action<bool, string> _check;
    private static void Check(bool ok, string what) { _check(ok, "cookie: " + what); }
    private static void Eq(string expected, string actual, string what)
    {
        Check(expected == actual, what + " (expected '" + expected + "', got '" + actual + "')");
    }

    private sealed class Clock
    {
        public long Ms = 1000;
        public DateTime Utc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    }

    private static WebCookieJar NewJar(Clock c) { return new WebCookieJar(() => c.Ms, () => c.Utc); }

    private static HttpRequestInfo Req(string url, string site = null, bool top = true)
    {
        bool https = url.StartsWith("https://");
        string rest = url.Substring(https ? 8 : 7);
        int slash = rest.IndexOf('/');
        string host = slash < 0 ? rest : rest.Substring(0, slash);
        string path = slash < 0 ? "/" : rest.Substring(slash);
        int q = path.IndexOf('?'); if (q >= 0) path = path.Substring(0, q);
        return new HttpRequestInfo
        {
            Scheme = https ? "https" : "http", Host = host, Port = https ? 443 : 80, Path = path, Method = "GET",
            IsSecure = https, SiteForCookies = site == null ? host : site == "" ? null : site, IsTopLevelNavigation = top
        };
    }

    private static void Set(WebCookieJar j, string url, params string[] headers)
    {
        j.StoreResponseCookies(Req(url), new List<string>(headers));
    }

    private static string Get(WebCookieJar j, string url, string site = null, bool top = true)
    {
        return j.GetCookieHeader(Req(url, site, top));
    }

    public static void Run(Action<bool, string> check)
    {
        _check = check;
        var logs = new List<string>();
        WebCookieJar.LogSink = m => { lock (logs) logs.Add(m); };
        Rules(); Parsing(); Matching(); Policy(); ThirdParty(); Redirects(); Expiry(); Limits(); Security(); Threads();
        string all; lock (logs) all = string.Join("\n", logs);
        Check(!all.Contains("SECRETVALUE"), "log never contains cookie values");
        Check(all.Contains("accepted"), "log has accept lines");
        WebCookieJar.LogSink = null;
    }

    private static void Rules()
    {
        Eq("example.com", WebCookieRules.RegistrableDomain("www.example.com"), "registrable www.example.com");
        Eq("example.co.uk", WebCookieRules.RegistrableDomain("a.b.example.co.uk"), "registrable co.uk");
        Eq("user.github.io", WebCookieRules.RegistrableDomain("user.github.io"), "github.io private suffix");
        Eq("b.github.io", WebCookieRules.RegistrableDomain("a.b.github.io"), "github.io deeper");
        Eq("10.0.2.2", WebCookieRules.RegistrableDomain("10.0.2.2"), "IP exact");
        Eq("localhost", WebCookieRules.RegistrableDomain("localhost"), "single label");
        Eq("foo.com.pl", WebCookieRules.RegistrableDomain("www.foo.com.pl"), "com.pl");
        Eq("foo.co.xx", WebCookieRules.RegistrableDomain("a.foo.co.xx"), "fallback co.xx");
        Check(WebCookieRules.IsPublicSuffix("com") && WebCookieRules.IsPublicSuffix("co.uk") && WebCookieRules.IsPublicSuffix("github.io")
              && WebCookieRules.IsPublicSuffix("qqq"), "suffixes");
        Check(!WebCookieRules.IsPublicSuffix("example.com") && !WebCookieRules.IsPublicSuffix("1.2.3.4"), "non suffixes");
        Check(WebCookieRules.SameSite("a.example.com", "b.example.com") && !WebCookieRules.SameSite("a.github.io", "b.github.io")
              && !WebCookieRules.SameSite("10.0.2.2", "10.0.2.3") && WebCookieRules.SameSite("10.0.2.2", "10.0.2.2"), "same site");
        Check(WebCookieRules.DomainMatches("a.example.com", "example.com") && !WebCookieRules.DomainMatches("badexample.com", "example.com")
              && !WebCookieRules.DomainMatches("1.2.3.4", "2.3.4") && WebCookieRules.DomainMatches("1.2.3.4", "1.2.3.4"), "domain match");
        Check(WebCookieRules.PathMatches("/a/b", "/a") && WebCookieRules.PathMatches("/a/", "/a/") && WebCookieRules.PathMatches("/a", "/a")
              && !WebCookieRules.PathMatches("/ab", "/a") && WebCookieRules.PathMatches("/anything", "/") && !WebCookieRules.PathMatches("/", "/a"), "path match");
        Eq("/", WebCookieRules.DefaultPath("/x"), "default path /x");
        Eq("/a", WebCookieRules.DefaultPath("/a/b"), "default path /a/b");
        Eq("/a/b", WebCookieRules.DefaultPath("/a/b/"), "default path /a/b/");
        Eq("/", WebCookieRules.DefaultPath(""), "default path empty");
        Eq("/", WebCookieRules.DefaultPath("x"), "default path relative");
    }

    private static void Dates()
    {
        DateTime d;
        Check(WebCookieRules.TryParseDate("Sun, 06 Nov 1994 08:49:37 GMT", out d) && d == new DateTime(1994, 11, 6, 8, 49, 37), "date rfc1123");
        Check(WebCookieRules.TryParseDate("Sunday, 06-Nov-94 08:49:37 GMT", out d) && d == new DateTime(1994, 11, 6, 8, 49, 37), "date rfc850 2-digit year");
        Check(WebCookieRules.TryParseDate("Sun Nov  6 08:49:37 1994", out d) && d == new DateTime(1994, 11, 6, 8, 49, 37), "date asctime");
        Check(WebCookieRules.TryParseDate("Wed, 09-Jun-2027 10:18:14 GMT", out d) && d.Year == 2027, "date dd-Mon-yyyy");
        Check(WebCookieRules.TryParseDate("1 jan 2030 0:0:0", out d) && d.Year == 2030, "date lax");
        Check(WebCookieRules.TryParseDate("Thu, 01 Jan 69 00:00:00 GMT", out d) && d.Year == 2069, "year 69 -> 2069");
        Check(WebCookieRules.TryParseDate("Thu, 01 Jan 70 00:00:00 GMT", out d) && d.Year == 1970, "year 70 -> 1970");
        Check(!WebCookieRules.TryParseDate("garbage", out d) && !WebCookieRules.TryParseDate("32 Jan 2030 00:00:00", out d)
              && !WebCookieRules.TryParseDate("30 Feb 2030 00:00:00", out d) && !WebCookieRules.TryParseDate("1 Jan 2030 25:00:00", out d)
              && !WebCookieRules.TryParseDate("", out d) && !WebCookieRules.TryParseDate(null, out d), "bad dates");
    }

    private static void Parsing()
    {
        Dates();
        var c = new Clock(); var j = NewJar(c);
        Set(j, "http://a.test/", "k=v=w=x");
        Eq("k=v=w=x", Get(j, "http://a.test/"), "value may contain =");
        j.Clear();
        Set(j, "http://a.test/", "  spaced  =  val ue  ; Path=/");
        Eq("spaced=val ue", Get(j, "http://a.test/"), "whitespace trimmed, inner kept");
        j.Clear();
        Set(j, "http://a.test/", "novalue");
        Eq("novalue", Get(j, "http://a.test/"), "nameless cookie sends value only");
        j.Clear();
        Set(j, "http://a.test/", "=", "", ";;;");
        Check(j.Count == 0, "empty cookies rejected");
        Set(j, "http://a.test/", "x=");
        Eq("x=", Get(j, "http://a.test/"), "empty value allowed");
        j.Clear();
        Set(j, "http://a.test/", "a=1; PATH=/p; HTTPONLY; secure; SAMESITE=strict; Max-Age=100");
        Check(j.Count == 0, "Secure over http rejected");
        Set(j, "https://a.test/p/q", "a=1; PATH=/p; HTTPONLY; secure; SAMESITE=strict; Max-Age=100");
        List<WebCookie> s = j.Snapshot();
        Check(s.Count == 1 && s[0].HttpOnly && s[0].Secure && s[0].SameSite == WebSameSite.Strict && s[0].Path == "/p" && s[0].HostOnly, "attributes case-insensitive, flags kept");
        j.Clear();
        Set(j, "http://a.test/dir/page", "d=1");
        Eq("/dir", j.Snapshot()[0].Path, "default path");
        j.Clear();
        Set(j, "http://a.test/", "p=1; Path=relative", "q=1; Path=");
        Eq("/", j.Snapshot()[0].Path, "invalid Path -> default");
        j.Clear();
        Set(j, "http://a.test/", "a=1; Max-Age=abc; Max-Age=50x");
        Check(j.Count == 1 && j.Snapshot()[0].ExpiryMs == long.MaxValue, "bad Max-Age ignored");
        j.Clear();
        Set(j, "http://a.test/", "a=1; Path=/x; Path=/y");
        Eq("/y", j.Snapshot()[0].Path, "last attribute wins");
    }

    private static void Matching()
    {
        var c = new Clock(); var j = NewJar(c);
        Set(j, "https://www.example.com/", "host=1", "dom=2; Domain=.Example.COM", "pth=3; Path=/app", "root=4; Path=/");
        Eq("host=1; dom=2; root=4", Get(j, "https://www.example.com/"), "host-only and domain, path / only");
        Eq("pth=3; host=1; dom=2; root=4", Get(j, "https://www.example.com/app/x"), "longer path first, then creation");
        Eq("dom=2", Get(j, "https://sub.example.com/", "sub.example.com"), "domain cookie reaches subdomain");
        Eq("dom=2", Get(j, "https://example.com/"), "Domain cookie also reaches the parent host; host-only does not");
        Eq("host=1; dom=2; root=4", Get(j, "https://www.example.com/appx"), "path /app not for /appx");
        Eq("dom=2", Get(j, "https://a.b.example.com/"), "deep subdomain");
        Eq(null, Get(j, "https://badexample.com/"), "no suffix-string match");
        Set(j, "https://www.example.com/", "evil=1; Domain=other.com");
        Set(j, "https://www.example.com/", "evil=1; Domain=sub.www.example.com");
        Check(j.Count == 4, "foreign / narrower Domain rejected");
        Set(j, "https://www.example.com/", "up=1; Domain=example.com");
        Check(Get(j, "https://www.example.com/").Contains("up=1"), "parent domain accepted");
        // IP hosts: Domain attribute equal to the IP -> host-only; partial rejected
        j.Clear();
        Set(j, "http://10.0.2.2/", "ip=1; Domain=10.0.2.2", "bad=1; Domain=0.2.2");
        Check(j.Count == 1 && j.Snapshot()[0].HostOnly, "IP domain host-only, partial rejected");
        Eq("ip=1", Get(j, "http://10.0.2.2/"), "IP cookie sent to the IP");
        Eq(null, Get(j, "http://10.0.2.3/"), "IP cookie not to another IP");
        // public suffixes
        j.Clear();
        Set(j, "https://a.example.com/", "s1=1; Domain=com", "s2=1; Domain=.com");
        Set(j, "https://a.example.co.uk/", "s3=1; Domain=co.uk");
        Set(j, "https://user.github.io/", "s4=1; Domain=github.io");
        Set(j, "https://x.qqq/", "s5=1; Domain=qqq");
        Check(j.Count == 0, "public suffix Domain rejected (com, co.uk, github.io, unknown TLD)");
        Set(j, "https://github.io/", "s6=1; Domain=github.io");
        Check(j.Count == 1 && j.Snapshot()[0].HostOnly, "host == suffix becomes host-only");
        j.Clear();
        Set(j, "https://a.example.co.uk/", "ok=1; Domain=example.co.uk");
        Check(j.Count == 1, "registrable co.uk domain accepted");
    }

    private static void Policy()
    {
        var c = new Clock(); var j = NewJar(c);
        Set(j, "https://s.test/", "sec=1; Secure", "plain=2");
        Eq("sec=1; plain=2", Get(j, "https://s.test/"), "Secure sent on https");
        Eq("plain=2", Get(j, "http://s.test/"), "Secure not sent on http");
        // insecure response cannot overwrite a Secure cookie
        Set(j, "http://s.test/", "sec=evil");
        Eq("sec=1; plain=2", Get(j, "https://s.test/"), "http cannot overwrite Secure");
        // insecure deletion of Secure cookie is ignored too
        Set(j, "http://s.test/", "sec=; Max-Age=0");
        Eq("sec=1; plain=2", Get(j, "https://s.test/"), "http cannot delete Secure");
        Set(j, "https://s.test/", "sec=; Max-Age=0");
        Eq("plain=2", Get(j, "https://s.test/"), "https deletes Secure");
        j.Clear();
        // SameSite None
        Set(j, "https://s.test/", "n1=1; SameSite=None", "n2=2; SameSite=None; Secure");
        Eq("n2=2", Get(j, "https://s.test/"), "SameSite=None needs Secure");
        j.Clear();
        // prefixes
        Set(j, "http://s.test/", "__Secure-a=1");
        Set(j, "https://s.test/", "__Secure-b=1", "__secure-c=1");
        Check(j.Count == 0, "__Secure- needs Secure (case-insensitive)");
        Set(j, "https://s.test/", "__Secure-d=1; Secure");
        Check(j.Count == 1, "__Secure- accepted");
        j.Clear();
        Set(j, "https://s.test/", "__Host-a=1; Secure; Path=/; Domain=s.test", "__Host-b=1; Secure; Path=/x", "__Host-c=1; Path=/", "__Host-e=1; Secure");
        Check(j.Count == 0 || (j.Count == 1 && j.Snapshot()[0].Name == "__Host-e") , "__Host- with Domain/Path/Secure violations rejected");
        j.Clear();
        Set(j, "https://s.test/", "__Host-ok=1; Secure; Path=/");
        Check(j.Count == 1, "__Host- accepted");
        j.Clear();
        Set(j, "https://s.test/", "__Host-x=1; Secure; Path=/; Domain=s.test");
        Check(j.Count == 0, "__Host- with Domain rejected");
        Set(j, "https://s.test/", "__Host-y=1; Secure; Path=/sub");
        Check(j.Count == 0, "__Host- with other path rejected");
        // replacement keeps one cookie and creation order
        j.Clear();
        Set(j, "http://r.test/", "a=1", "b=1");
        Set(j, "http://r.test/", "a=2");
        Eq("a=2; b=1", Get(j, "http://r.test/"), "replace keeps creation order");
        Set(j, "http://r.test/", "a=3; Path=/x");
        Eq("a=3; a=2; b=1", Get(j, "http://r.test/x"), "same name other path coexists");
        // cookie names are case-sensitive
        Set(j, "http://r.test/", "A=up");
        Check(j.Count == 4, "names case-sensitive");
        // SameSite flags never block same-site/top-level here
        j.Clear();
        Set(j, "https://q.test/", "st=1; SameSite=Strict", "lx=1; SameSite=Lax");
        Eq("st=1; lx=1", Get(j, "https://q.test/"), "Strict/Lax sent same-site");
        Eq("st=1; lx=1", Get(j, "https://q.test/img.png", "q.test", false), "Strict/Lax sent to same-site subresource");
    }

    private static void ThirdParty()
    {
        var c = new Clock(); var j = NewJar(c);
        Set(j, "https://tracker.test/", "t=1");
        Eq("t=1", Get(j, "https://tracker.test/"), "own cookie via navigation");
        Eq(null, Get(j, "https://tracker.test/px.gif", "news.test", false), "third-party subresource gets none");
        Eq(null, Get(j, "https://tracker.test/px.gif", "", false), "subresource without page site gets none");
        Eq("t=1", Get(j, "https://tracker.test/px.gif", "www.tracker.test", false), "same-site subresource (other subdomain) gets cookie");
        j.StoreResponseCookies(Req("https://tracker.test/px.gif", "news.test", false), new List<string> { "t2=1", "t3=1" });
        Check(j.Count == 1, "third-party Set-Cookie ignored");
        j.StoreResponseCookies(Req("https://cdn.example.com/a.css", "www.example.com", false), new List<string> { "c=1; Domain=example.com" });
        Eq("c=1", Get(j, "https://www.example.com/"), "same-site subresource may set domain cookie");
        Eq(null, Get(j, "https://a.github.io/", "b.github.io", false), "github.io pages are separate sites");
        j.StoreResponseCookies(Req("http://10.0.2.3/i.png", "10.0.2.2", false), new List<string> { "ipx=1" });
        Eq(null, Get(j, "http://10.0.2.3/"), "IP subresource of other IP ignored");
    }

    private static void Redirects()
    {
        var c = new Clock(); var j = NewJar(c);
        // hop 0: A sets a cookie and redirects to B (top-level); B sets its own; request to B carries no A cookie
        Set(j, "https://a.test/start", "ca=1; Domain=a.test");
        string toB = Get(j, "https://b.test/landing");
        Eq(null, toB, "A cookie not sent to B after redirect");
        Set(j, "https://b.test/landing", "cb=1");
        Eq("cb=1", Get(j, "https://b.test/x"), "B own cookie");
        Eq("ca=1", Get(j, "https://a.test/again"), "A cookie only to A");
        // same-site cross-host hop
        Set(j, "https://www.a.test/", "cw=1");
        Eq("ca=1", Get(j, "https://sub.a.test/"), "sibling host gets only the domain cookie, not host-only");
        // a redirect chain simulated: each hop uses a fresh info
        string[] hosts = { "h1.test", "h2.test", "h3.test" };
        foreach (string h in hosts) Set(j, "https://" + h + "/", "id=" + h);
        foreach (string h in hosts)
        {
            string got = Get(j, "https://" + h + "/");
            Eq("id=" + h, got, "hop " + h + " only own cookie");
        }
        // top-level navigation to a host sets that host's cookie even when SiteForCookies differs from previous page
        var info = Req("https://dest.test/");
        info.RedirectHop = 2;
        j.StoreResponseCookies(info, new List<string> { "d=1" });
        Eq("d=1", Get(j, "https://dest.test/"), "cross-site redirect during top-level sets destination cookie");
        // subresource redirected to a third-party host
        Eq(null, Get(j, "https://dest.test/", "page.test", false), "subresource redirect to other site: none");
    }

    private static void Expiry()
    {
        var c = new Clock(); var j = NewJar(c);
        Set(j, "http://e.test/", "ma=1; Max-Age=10", "sess=1");
        Eq("ma=1; sess=1", Get(j, "http://e.test/"), "before expiry");
        c.Ms += 9999;
        Eq("ma=1; sess=1", Get(j, "http://e.test/"), "just before Max-Age");
        c.Ms += 2;
        Eq("sess=1", Get(j, "http://e.test/"), "after Max-Age");
        Check(j.Count == 1, "expired purged lazily");
        Set(j, "http://e.test/", "sess=; Max-Age=0");
        Eq(null, Get(j, "http://e.test/"), "Max-Age=0 deletes");
        Set(j, "http://e.test/", "n=1", "n=; Max-Age=-5");
        Eq(null, Get(j, "http://e.test/"), "Max-Age negative deletes");
        // Expires with plausible clock
        Set(j, "http://e.test/", "ex=1; Expires=Mon, 01 Jun 2026 12:00:10 GMT");
        Eq("ex=1", Get(j, "http://e.test/"), "Expires future");
        c.Ms += 9000; Eq("ex=1", Get(j, "http://e.test/"), "Expires 1s before");
        c.Ms += 2000; Eq(null, Get(j, "http://e.test/"), "Expires reached (monotonic)");
        Set(j, "http://e.test/", "past=1; Expires=Thu, 01 Jan 1970 00:00:01 GMT");
        Eq(null, Get(j, "http://e.test/"), "Expires in the past is not stored");
        // Max-Age beats Expires
        Set(j, "http://e.test/", "both=1; Expires=Thu, 01 Jan 1970 00:00:01 GMT; Max-Age=100");
        Eq("both=1", Get(j, "http://e.test/"), "Max-Age wins over past Expires");
        Set(j, "http://e.test/", "both2=1; Max-Age=1; Expires=Thu, 01 Jan 2099 00:00:01 GMT");
        c.Ms += 1500;
        Eq("both=1", Get(j, "http://e.test/"), "Max-Age wins over far Expires");
        // implausible RTC: Expires-only cookies become session cookies
        var bad = new Clock { Utc = new DateTime(1970, 1, 1, 0, 0, 5, DateTimeKind.Utc) };
        var j2 = NewJar(bad);
        Set(j2, "http://e.test/", "ex=1; Expires=Mon, 01 Jun 2099 12:00:10 GMT", "old=1; Expires=Thu, 01 Jan 1971 00:00:01 GMT", "ma=1; Max-Age=5");
        Eq("ex=1; old=1; ma=1", Get(j2, "http://e.test/"), "implausible clock: Expires-only is session");
        bad.Ms += 6000;
        Eq("ex=1; old=1", Get(j2, "http://e.test/"), "Max-Age still honoured with bad RTC");
        // very long lifetime is capped (400 days) and is not a session cookie
        var j3 = NewJar(new Clock());
        Set(j3, "http://e.test/", "long=1; Max-Age=99999999999");
        Check(j3.Snapshot()[0].ExpiryMs < long.MaxValue, "huge Max-Age is capped");
    }

    private static void Limits()
    {
        var c = new Clock(); var j = NewJar(c);
        string big = new string('x', 4096);
        Set(j, "http://l.test/", "a=" + big);                       // 1 + 1 + 4096 > 4096
        Check(j.Count == 0, "name+value over 4096 rejected");
        Set(j, "http://l.test/", "a=" + new string('x', 4095));
        Check(j.Count == 1, "name+value exactly 4096 accepted");
        j.Clear();
        Set(j, "http://l.test/", "a=1; Path=/" + new string('p', 9000));
        Check(j.Count == 0, "attributes over 8 KB rejected");
        // per-domain 50
        for (int i = 0; i < 80; i++) { Set(j, "http://l.test/", "k" + i + "=v"); }
        Check(j.Count == 50, "per-domain limit 50 (got " + j.Count + ")");
        string h = Get(j, "http://l.test/");
        Check(h.Contains("k79=v") && !h.Contains("k0=v;") && !h.StartsWith("k0=v"), "oldest evicted first");
        // LRU: touch k30 by sending, then add more; k30 should survive longer than untouched older ones
        j.Clear();
        for (int i = 0; i < 50; i++) Set(j, "http://l.test/", "k" + i + "=v");
        Get(j, "http://l.test/x"); // touches all
        Set(j, "http://l.test/", "k0=v2");  // refresh k0 -> newest
        Set(j, "http://l.test/", "new=1");  // evicts LRU = k1
        string h2 = Get(j, "http://l.test/");
        Check(h2.Contains("k0=v2") && !h2.Contains("k1=v;") && h2.Contains("new=1"), "LRU eviction prefers least recently used");
        // total 600
        j.Clear();
        for (int d = 0; d < 40; d++)
            for (int i = 0; i < 30; i++)
                Set(j, "http://d" + d + ".test/", "k" + i + "=v");
        Check(j.Count == WebCookieJar.MaxCookies, "total limit 600 (got " + j.Count + ")");
        // bytes bound
        j.Clear();
        string mid = new string('v', 3000);
        for (int d = 0; d < 60; d++)
            for (int i = 0; i < 4; i++)
                Set(j, "http://m" + d + ".test/", "k" + i + "=" + mid);
        Check(j.TotalCost <= WebCookieJar.MaxTotalCost && j.Count > 10, "byte bound honoured (cost " + j.TotalCost + ", count " + j.Count + ")");
        // expired evicted before live ones
        j.Clear();
        Set(j, "http://x.test/", "gone=1; Max-Age=1");
        for (int i = 0; i < 49; i++) Set(j, "http://x.test/", "k" + i + "=v");
        c.Ms += 5000;
        Set(j, "http://x.test/", "fresh=1");
        Check(j.Count == 50 && Get(j, "http://x.test/").Contains("k0=v"), "expired purged before LRU eviction");
        // header bound
        j.Clear();
        for (int i = 0; i < 50; i++) Set(j, "http://hb.test/", "n" + i + "=" + new string('z', 1000));
        string hb = Get(j, "http://hb.test/");
        Check(hb != null && hb.Length <= WebCookieJar.MaxHeaderBytes && hb.Length > 6000, "Cookie header bounded at 8 KB (" + (hb == null ? -1 : hb.Length) + ")");
        // more than 64 Set-Cookie per response: only the first 64 considered
        j.Clear();
        var many = new List<string>();
        for (int i = 0; i < 100; i++) many.Add("m" + i + "=1");
        j.StoreResponseCookies(Req("http://many.test/"), many);
        Check(j.Count == 50, "bounded by domain cap even for 100 headers");
    }

    private static void Security()
    {
        var c = new Clock(); var j = NewJar(c);
        Set(j, "http://x.test/", "a=b\r\nSet-Cookie: evil=1", "c=d\ne=f", "g=h\0", "i=\u007f", "ok=1");
        Eq("ok=1", Get(j, "http://x.test/"), "control characters rejected");
        Set(j, "http://x.test/", "tab=a\tb");
        string h = Get(j, "http://x.test/");
        Check(h.IndexOf('\r') < 0 && h.IndexOf('\n') < 0, "no CR/LF in header");
        Set(j, "http://x.test/", "a=1; Path=/\r\nX: y");
        Check(!Get(j, "http://x.test/").Contains("X"), "CRLF in attributes rejects the cookie");
        // null / garbage input never throws
        j.StoreResponseCookies(null, null);
        j.StoreResponseCookies(new HttpRequestInfo(), new List<string> { null, "a=b" });
        j.StoreResponseCookies(Req("http://x.test/"), new List<string> { null, new string(';', 20000), "=;=;=" });
        Check(j.GetCookieHeader(null) == null && j.GetCookieHeader(new HttpRequestInfo()) == null, "null requests are safe");
        // value is opaque: quotes, unicode, special chars
        j.Clear();
        Set(j, "http://x.test/", "q=\"quoted\"", "u=zażółć");
        Eq("q=\"quoted\"; u=zażółć", Get(j, "http://x.test/"), "opaque values");
        // logging never contains values
        Set(j, "http://x.test/", "tok=SECRETVALUE; Path=/", "bad=SECRETVALUE; Secure");
    }

    private static void Threads()
    {
        var j = new WebCookieJar();
        int errors = 0;
        var tasks = new List<Task>();
        for (int t = 0; t < 8; t++)
        {
            int id = t;
            tasks.Add(Task.Run(() =>
            {
                try
                {
                    for (int i = 0; i < 400; i++)
                    {
                        string host = "t" + (id % 4) + ".test";
                        j.StoreResponseCookies(Req("http://" + host + "/"), new List<string> { "c" + (i % 70) + "=" + i, "s=1; Max-Age=" + (i % 3) });
                        string h = j.GetCookieHeader(Req("http://" + host + "/p"));
                        if (h != null && (h.IndexOf('\n') >= 0 || h.Length > WebCookieJar.MaxHeaderBytes)) Interlocked.Increment(ref errors);
                        if (i % 97 == 0) { int n = j.Count; j.Snapshot(); }
                    }
                }
                catch { Interlocked.Increment(ref errors); }
            }));
        }
        Task.WaitAll(tasks.ToArray());
        Check(errors == 0, "concurrent use has no errors");
        Check(j.Count <= 4 * WebCookieJar.MaxCookiesPerDomain && j.TotalCost <= WebCookieJar.MaxTotalCost, "concurrent use stays bounded (" + j.Count + ")");
        j.Clear();
        Check(j.Count == 0 && j.TotalCost == 0, "Clear empties the jar and the cost");
    }
}
