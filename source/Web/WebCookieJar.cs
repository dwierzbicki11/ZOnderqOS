#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using ZonderqOS.SystemCore.Networking;

namespace ZonderqOS.Web
{
    public enum WebSameSite { Default, Lax, Strict, None }

    /// <summary>One stored cookie. The value is opaque data and is never logged.</summary>
    public sealed class WebCookie
    {
        public string Name;
        public string Value;
        public string Domain;          // lower case, no leading dot
        public string Path;
        public bool HostOnly;
        public bool Secure;
        public bool HttpOnly;
        public WebSameSite SameSite;   // Default is treated as Lax
        public long ExpiryMs;          // monotonic clock (ms); long.MaxValue = session cookie
        public long Created;           // sequence number: creation order
        public long LastAccess;        // sequence number: LRU order
        public int Cost;               // approximate bytes held
    }

    /// <summary>
    /// Bounded, thread-safe, in-memory cookie jar for the browser (session lifetime, no persistence).
    ///
    /// Clock: the RTC may be wrong, so wall-clock time is used only to convert an absolute
    /// "Expires" into a duration, and only when it looks plausible (year >= 2025); otherwise a cookie
    /// that has only Expires becomes a session cookie. Max-Age and all later expiry checks use a
    /// monotonic clock (Stopwatch), which cannot jump. LRU order uses a sequence counter.
    ///
    /// Policy: third-party cookies are blocked (subresource whose host is not the same site as the
    /// top-level page: nothing sent, Set-Cookie ignored). A top-level navigation (address bar, link,
    /// form, and its redirects) uses its own host, so SameSite cannot see the initiating site: it is
    /// treated as same-site there (a documented simplification; Lax cookies are sent on a top-level POST).
    /// Matching is always by the host of the hop, so a cookie of host A never reaches host B.
    /// </summary>
    public sealed class WebCookieJar : IHttpCookieStore
    {
        public const int MaxNameValueBytes = 4096;
        public const int MaxAttributeBytes = 8192;
        public const int MaxCookiesPerDomain = 50;
        public const int MaxCookies = 600;
        public const int MaxTotalCost = 512 * 1024;
        public const int MaxHeaderBytes = 8192;
        public const int MaxSetCookiesPerResponse = 64;
        private const int PlausibleYear = 2025;

        /// <summary>The browser's shared jar.</summary>
        public static readonly WebCookieJar Shared = new WebCookieJar();

        /// <summary>Diagnostic sink (names and reasons only, never values). Set by the OS; null in tests.</summary>
        public static Action<string> LogSink;

        private readonly object _lock = new object();
        private readonly List<WebCookie> _cookies = new List<WebCookie>();
        private readonly Func<long> _monoMs;
        private readonly Func<DateTime> _utcNow;
        private long _seq;
        private int _totalCost;

        public WebCookieJar() : this(null, null) { }

        /// <summary>Test constructor: injectable monotonic clock (ms) and wall clock.</summary>
        public WebCookieJar(Func<long> monotonicMs, Func<DateTime> utcNow)
        {
            long t0 = Stopwatch.GetTimestamp();
            _monoMs = monotonicMs ?? (() => (Stopwatch.GetTimestamp() - t0) * 1000L / Stopwatch.Frequency);
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        public int Count { get { lock (_lock) { PurgeExpiredLocked(); return _cookies.Count; } } }
        public int TotalCost { get { lock (_lock) { return _totalCost; } } }

        public void Clear()
        {
            lock (_lock) { _cookies.Clear(); _totalCost = 0; }
        }

        /// <summary>A copy of the live cookies (for tests and a future UI).</summary>
        public List<WebCookie> Snapshot()
        {
            lock (_lock)
            {
                PurgeExpiredLocked();
                var copy = new List<WebCookie>(_cookies.Count);
                foreach (WebCookie c in _cookies)
                    copy.Add((WebCookie)MemberwiseCopy(c));
                return copy;
            }
        }

        private static WebCookie MemberwiseCopy(WebCookie c)
        {
            return new WebCookie
            {
                Name = c.Name, Value = c.Value, Domain = c.Domain, Path = c.Path, HostOnly = c.HostOnly,
                Secure = c.Secure, HttpOnly = c.HttpOnly, SameSite = c.SameSite, ExpiryMs = c.ExpiryMs,
                Created = c.Created, LastAccess = c.LastAccess, Cost = c.Cost
            };
        }

        private static void Log(string msg)
        {
            try { LogSink?.Invoke(msg); } catch { }
        }

        private static bool IsThirdParty(HttpRequestInfo r)
        {
            if (r.IsTopLevelNavigation) return false;
            if (string.IsNullOrEmpty(r.SiteForCookies)) return true;   // unknown page: be conservative
            return !WebCookieRules.SameSite(r.Host, r.SiteForCookies);
        }

        // ------------------------------------------------------------ sending

        public string GetCookieHeader(HttpRequestInfo request)
        {
            try
            {
                if (request == null || string.IsNullOrEmpty(request.Host)) return null;
                if (IsThirdParty(request)) return null;
                string host = request.Host.ToLowerInvariant();
                string path = string.IsNullOrEmpty(request.Path) ? "/" : request.Path;
                bool secure = request.IsSecure;
                var matches = new List<WebCookie>();
                lock (_lock)
                {
                    PurgeExpiredLocked();
                    foreach (WebCookie c in _cookies)
                    {
                        if (c.HostOnly ? !string.Equals(c.Domain, host, StringComparison.Ordinal)
                                       : !WebCookieRules.DomainMatches(host, c.Domain)) continue;
                        if (!WebCookieRules.PathMatches(path, c.Path)) continue;
                        if (c.Secure && !secure) continue;
                        // Strict/Lax/None only differ cross-site; every request reaching here is same-site
                        // (third-party was refused above, top-level counts as same-site), so all pass.
                        matches.Add(c);
                    }
                    if (matches.Count == 0) return null;
                    matches.Sort((a, b) =>
                    {
                        int p = b.Path.Length.CompareTo(a.Path.Length);
                        return p != 0 ? p : a.Created.CompareTo(b.Created);
                    });
                    var sb = new StringBuilder();
                    StringBuilder names = LogSink != null ? new StringBuilder() : null;
                    int sent = 0;
                    foreach (WebCookie c in matches)
                    {
                        int add = (c.Name.Length == 0 ? 0 : c.Name.Length + 1) + c.Value.Length + (sb.Length > 0 ? 2 : 0);
                        if (sb.Length + add > MaxHeaderBytes) break;
                        if (sb.Length > 0) sb.Append("; ");
                        if (c.Name.Length > 0) sb.Append(c.Name).Append('=');
                        sb.Append(c.Value);
                        c.LastAccess = ++_seq;
                        sent++;
                        if (names != null && names.Length < 300) names.Append(names.Length > 0 ? "," : "").Append(c.Name.Length > 40 ? c.Name.Substring(0, 40) : c.Name);
                    }
                    if (names != null && sent > 0)
                        Log("cookie: sending " + sent + " to " + host + request.Path + " (names: " + names + ")");
                    return sb.Length == 0 ? null : sb.ToString();
                }
            }
            catch
            {
                return null;
            }
        }

        // ------------------------------------------------------------ storing

        public void StoreResponseCookies(HttpRequestInfo request, IReadOnlyList<string> setCookieHeaders)
        {
            try
            {
                if (request == null || setCookieHeaders == null || setCookieHeaders.Count == 0) return;
                if (IsThirdParty(request))
                {
                    Log("cookie: ignored " + setCookieHeaders.Count + " Set-Cookie from third party " + request.Host);
                    return;
                }
                int n = Math.Min(setCookieHeaders.Count, MaxSetCookiesPerResponse);
                for (int i = 0; i < n; i++)
                {
                    try { StoreOne(request, setCookieHeaders[i]); }
                    catch (Exception ex) { Log("cookie: rejected (error " + ex.GetType().Name + ")"); }
                }
            }
            catch
            {
            }
        }

        private static bool HasControl(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if ((c < 0x20 && c != '\t') || c == 0x7F) return true;
            }
            return false;
        }

        private static bool Starts(string s, string prefix)
        {
            return s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private void StoreOne(HttpRequestInfo req, string header)
        {
            string host = req.Host.ToLowerInvariant();
            if (header == null) return;
            if (HasControl(header)) { Log("cookie: rejected from " + host + " (control character)"); return; }

            int semi = header.IndexOf(';');
            string pair = semi < 0 ? header : header.Substring(0, semi);
            string attrs = semi < 0 ? "" : header.Substring(semi + 1);
            string name, value;
            int eq = pair.IndexOf('=');
            if (eq < 0) { name = ""; value = pair.Trim(' ', '\t'); }
            else { name = pair.Substring(0, eq).Trim(' ', '\t'); value = pair.Substring(eq + 1).Trim(' ', '\t'); }
            string logName = name.Length > 64 ? name.Substring(0, 64) : name;
            if (name.Length == 0 && value.Length == 0) { Log("cookie: rejected from " + host + " (empty)"); return; }
            if (name.Length + value.Length > MaxNameValueBytes) { Log("cookie: rejected '" + logName + "' from " + host + " (too large)"); return; }
            if (attrs.Length > MaxAttributeBytes) { Log("cookie: rejected '" + logName + "' from " + host + " (attributes too large)"); return; }

            bool secure = false, httpOnly = false;
            WebSameSite sameSite = WebSameSite.Default;
            string domainAttr = null, pathAttr = null;
            bool haveMaxAge = false; long maxAgeSec = 0;
            bool haveExpires = false; DateTime expires = default;
            foreach (string raw in attrs.Split(';'))
            {
                string a = raw.Trim(' ', '\t');
                if (a.Length == 0) continue;
                string an, av;
                int e = a.IndexOf('=');
                if (e < 0) { an = a; av = ""; }
                else { an = a.Substring(0, e).Trim(' ', '\t'); av = a.Substring(e + 1).Trim(' ', '\t'); }
                switch (an.ToLowerInvariant())
                {
                    case "secure": secure = true; break;
                    case "httponly": httpOnly = true; break;
                    case "domain": domainAttr = av; break;
                    case "path": pathAttr = av; break;
                    case "samesite":
                        string sv = av.ToLowerInvariant();
                        sameSite = sv == "strict" ? WebSameSite.Strict : sv == "none" ? WebSameSite.None
                                 : sv == "lax" ? WebSameSite.Lax : WebSameSite.Default;
                        break;
                    case "max-age":
                        if (TryParseDeltaSeconds(av, out long ma)) { haveMaxAge = true; maxAgeSec = ma; }
                        break;
                    case "expires":
                        if (WebCookieRules.TryParseDate(av, out DateTime dt)) { haveExpires = true; expires = dt; }
                        break;
                }
            }

            // Secure rules
            if (secure && !req.IsSecure) { Log("cookie: rejected '" + logName + "' from " + host + " (Secure over http)"); return; }
            if (sameSite == WebSameSite.None && !secure) { Log("cookie: rejected '" + logName + "' from " + host + " (SameSite=None needs Secure)"); return; }

            // Domain
            string domain;
            bool hostOnly;
            string d = domainAttr == null ? "" : domainAttr.TrimStart('.').ToLowerInvariant();
            if (d.Length == 0)
            {
                domain = host; hostOnly = true;
            }
            else
            {
                if (WebCookieRules.IsPublicSuffix(d))
                {
                    if (!string.Equals(d, host, StringComparison.Ordinal))
                    { Log("cookie: rejected '" + logName + "' from " + host + " (public suffix domain)"); return; }
                    domain = host; hostOnly = true;           // 6265: treat as host-only
                }
                else if (!WebCookieRules.DomainMatches(host, d))
                { Log("cookie: rejected '" + logName + "' from " + host + " (domain mismatch)"); return; }
                else if (WebCookieRules.IsIpLiteral(host))
                { domain = host; hostOnly = true; }
                else { domain = d; hostOnly = false; }
            }

            // Path
            string path = (pathAttr == null || pathAttr.Length == 0 || pathAttr[0] != '/')
                ? WebCookieRules.DefaultPath(req.Path) : pathAttr;

            // Prefixes
            string checkName = name.Length == 0 ? value : name;
            if (Starts(checkName, "__Secure-") && (!secure))
            { Log("cookie: rejected '" + logName + "' from " + host + " (__Secure- prefix without Secure)"); return; }
            if (Starts(checkName, "__Host-") && (!secure || !hostOnly || path != "/" || domainAttr != null && domainAttr.Length > 0))
            { Log("cookie: rejected '" + logName + "' from " + host + " (__Host- prefix rules)"); return; }

            // Expiry
            long now = _monoMs();
            long expiryMs = long.MaxValue;
            bool delete = false;
            if (haveMaxAge)
            {
                if (maxAgeSec <= 0) delete = true;
                else expiryMs = maxAgeSec > 400L * 86400 ? now + 400L * 86400 * 1000 : now + maxAgeSec * 1000;
            }
            else if (haveExpires)
            {
                DateTime wall = _utcNow();
                if (wall.Year >= PlausibleYear)
                {
                    double ms = (expires - wall).TotalMilliseconds;
                    if (ms <= 0) delete = true;
                    else expiryMs = ms > 400.0 * 86400 * 1000 ? now + 400L * 86400 * 1000 : now + (long)ms;
                }
                // implausible clock: Expires-only cookie stays a session cookie
            }

            lock (_lock)
            {
                PurgeExpiredLocked();
                int existing = FindLocked(name, domain, path);
                if (delete)
                {
                    if (existing >= 0 && (!_cookies[existing].Secure || req.IsSecure))
                    {
                        RemoveAtLocked(existing);
                        Log("cookie: deleted '" + logName + "' for " + domain);
                    }
                    else Log("cookie: delete of unknown '" + logName + "' from " + host + " ignored");
                    return;
                }
                // an insecure response must not overwrite or shadow a Secure cookie
                if (!req.IsSecure && ShadowsSecureLocked(name, host, path))
                { Log("cookie: rejected '" + logName + "' from " + host + " (would replace a Secure cookie)"); return; }

                var c = new WebCookie
                {
                    Name = name, Value = value, Domain = domain, Path = path, HostOnly = hostOnly,
                    Secure = secure, HttpOnly = httpOnly, SameSite = sameSite, ExpiryMs = expiryMs,
                    Cost = (name.Length + value.Length + domain.Length + path.Length) * 2 + 48
                };
                if (existing >= 0)
                {
                    c.Created = _cookies[existing].Created;
                    RemoveAtLocked(existing);
                }
                else c.Created = ++_seq;
                c.LastAccess = ++_seq;
                _cookies.Add(c);
                _totalCost += c.Cost;
                EvictLocked(c);
                Log("cookie: accepted '" + logName + "' for " + domain + (hostOnly ? " (host-only)" : "") + path
                    + (expiryMs == long.MaxValue ? " session" : " persistent")
                    + (secure ? " Secure" : "") + (httpOnly ? " HttpOnly" : "")
                    + (sameSite != WebSameSite.Default ? " SameSite=" + sameSite : ""));
            }
        }

        private static bool TryParseDeltaSeconds(string s, out long v)
        {
            v = 0;
            if (string.IsNullOrEmpty(s)) return false;
            int i = 0; bool neg = false;
            if (s[0] == '-') { neg = true; i = 1; }
            if (i >= s.Length) return false;
            for (; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch < '0' || ch > '9') return false;
                if (v < 100000000000L) v = v * 10 + (ch - '0');
            }
            if (neg) v = -v;
            return true;
        }

        // ------------------------------------------------------------ internals (lock held)

        private int FindLocked(string name, string domain, string path)
        {
            for (int i = 0; i < _cookies.Count; i++)
            {
                WebCookie c = _cookies[i];
                if (string.Equals(c.Name, name, StringComparison.Ordinal)
                    && string.Equals(c.Domain, domain, StringComparison.Ordinal)
                    && string.Equals(c.Path, path, StringComparison.Ordinal))
                    return i;
            }
            return -1;
        }

        private bool ShadowsSecureLocked(string name, string host, string path)
        {
            foreach (WebCookie c in _cookies)
            {
                if (!c.Secure || !string.Equals(c.Name, name, StringComparison.Ordinal)) continue;
                if (!WebCookieRules.DomainMatches(host, c.Domain) && !WebCookieRules.DomainMatches(c.Domain, host)) continue;
                if (WebCookieRules.PathMatches(path, c.Path) || WebCookieRules.PathMatches(c.Path, path)) return true;
            }
            return false;
        }

        private void RemoveAtLocked(int index)
        {
            _totalCost -= _cookies[index].Cost;
            int last = _cookies.Count - 1;
            _cookies[index] = _cookies[last];     // order is irrelevant: sends sort explicitly
            _cookies.RemoveAt(last);
        }

        private void PurgeExpiredLocked()
        {
            long now = _monoMs();
            for (int i = _cookies.Count - 1; i >= 0; i--)
                if (_cookies[i].ExpiryMs <= now) RemoveAtLocked(i);
        }

        private int OldestLocked(WebCookie keep, string domain)
        {
            int best = -1;
            for (int i = 0; i < _cookies.Count; i++)
            {
                WebCookie c = _cookies[i];
                if (c == keep) continue;
                if (domain != null && !string.Equals(c.Domain, domain, StringComparison.Ordinal)) continue;
                if (best < 0 || c.LastAccess < _cookies[best].LastAccess) best = i;
            }
            return best;
        }

        private void EvictLocked(WebCookie keep)
        {
            // expired ones are already gone (PurgeExpiredLocked ran first); now LRU
            while (true)
            {
                int count = 0;
                foreach (WebCookie c in _cookies)
                    if (string.Equals(c.Domain, keep.Domain, StringComparison.Ordinal)) count++;
                if (count <= MaxCookiesPerDomain) break;
                int v = OldestLocked(keep, keep.Domain);
                if (v < 0) break;
                Log("cookie: evicted '" + _cookies[v].Name + "' of " + keep.Domain + " (per-domain limit)");
                RemoveAtLocked(v);
            }
            while (_cookies.Count > MaxCookies || _totalCost > MaxTotalCost)
            {
                int v = OldestLocked(keep, null);
                if (v < 0) break;
                Log("cookie: evicted '" + _cookies[v].Name + "' of " + _cookies[v].Domain + " (jar limit)");
                RemoveAtLocked(v);
            }
        }
    }
}
