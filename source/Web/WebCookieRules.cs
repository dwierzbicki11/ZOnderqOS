#nullable disable
using System;
using System.Collections.Generic;

namespace ZonderqOS.Web
{
    /// <summary>
    /// Host-name rules for cookies: public suffixes, registrable domain ("site"), domain and path
    /// matching, the default-path algorithm and the tolerant cookie date parser (RFC 6265 5.1).
    /// Pure functions, no state, no Cosmos dependencies (tested on the host).
    /// </summary>
    public static class WebCookieRules
    {
        // REDUCED public suffix list. The real Public Suffix List has ~9000 entries; this holds the
        // most common generic/country TLDs plus common multi-label suffixes and "private" suffixes
        // (hosting platforms where every customer is a different site). Fallbacks for everything
        // that is not listed: (1) a name with a single label is a suffix (every TLD, listed or not),
        // (2) "<2-letter ccTLD>" preceded by co/com/org/net/gov/edu/ac/or/ne/go/gob/gouv/nom/ltd/plc
        // is a suffix (co.xx, com.xx ...). Unknown multi-label suffixes therefore err on the side
        // of treating a host as its own site only one label below the TLD.
        private static readonly HashSet<string> Suffixes = new HashSet<string>(StringComparer.Ordinal)
        {
            // generic
            "com","org","net","edu","gov","mil","int","info","biz","name","pro","mobi","app","dev","io","ai","co","me","tv","cc","xyz","online","site","tech","store","shop","blog","cloud","page","top","club","live","news","link","wiki","art","one",
            // country codes (common)
            "pl","de","fr","uk","us","ca","au","nz","jp","cn","kr","in","ru","ua","by","cz","sk","hu","ro","bg","gr","tr","it","es","pt","nl","be","lu","ch","at","se","no","dk","fi","is","ie","ee","lv","lt","si","hr","rs","ba","br","ar","cl","mx","co","pe","ve","za","ng","ke","eg","il","ae","sa","ir","pk","bd","id","my","sg","th","vn","ph","hk","tw","eu","su","io","sh","ly","gg","je","im",
            // multi-label country suffixes
            "co.uk","org.uk","ac.uk","gov.uk","me.uk","ltd.uk","plc.uk","net.uk","sch.uk",
            "com.au","net.au","org.au","edu.au","gov.au","co.nz","org.nz","net.nz","govt.nz","ac.nz",
            "co.jp","or.jp","ne.jp","ac.jp","go.jp","ad.jp","co.kr","or.kr","go.kr","ac.kr",
            "com.cn","net.cn","org.cn","gov.cn","edu.cn","com.tw","org.tw","com.hk","org.hk","com.sg","edu.sg",
            "co.in","net.in","org.in","gov.in","ac.in","co.id","or.id","co.th","in.th","com.my","com.vn","com.ph",
            "com.br","net.br","org.br","gov.br","com.ar","gob.ar","com.mx","gob.mx","com.co","com.pe","com.ve","cl.gob",
            "co.za","org.za","gov.za","ac.za","co.il","org.il","ac.il","com.tr","org.tr","gov.tr","edu.tr",
            "com.pl","net.pl","org.pl","edu.pl","gov.pl","waw.pl","wroc.pl","krakow.pl","poznan.pl","gda.pl","gdansk.pl","lodz.pl","katowice.pl","com.ua","org.ua","com.ru","com.eg","com.sa","com.pk","com.bd","com.ng","co.ke",
            // private suffixes (platforms hosting unrelated sites)
            "github.io","githubusercontent.com","gitlab.io","pages.dev","workers.dev","netlify.app","vercel.app","herokuapp.com","appspot.com","web.app","firebaseapp.com","azurewebsites.net","cloudfront.net","amazonaws.com","s3.amazonaws.com","blogspot.com","blogspot.co.uk","wordpress.com","tumblr.com","weebly.com","wixsite.com","myshopify.com","onrender.com","fly.dev","glitch.me","repl.co","surge.sh","neocities.org","readthedocs.io","bitbucket.io","nip.io","sslip.io","duckdns.org","no-ip.org","dyndns.org","ddns.net","ngrok.io","trycloudflare.com","fastly.net","akamaihd.net","azureedge.net","elasticbeanstalk.com","compute.amazonaws.com"
        };

        private static readonly HashSet<string> CcSecondLevel = new HashSet<string>(StringComparer.Ordinal)
        {
            "co","com","org","net","gov","edu","ac","or","ne","go","gob","gouv","nom","ltd","plc","mil","sch"
        };

        /// <summary>True for a dotted IPv4 literal or anything containing ':' (IPv6) or in brackets.</summary>
        public static bool IsIpLiteral(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            if (host.IndexOf(':') >= 0 || host[0] == '[') return true;
            int dots = 0;
            for (int i = 0; i < host.Length; i++)
            {
                char c = host[i];
                if (c == '.') dots++;
                else if (c < '0' || c > '9') return false;
            }
            return dots == 3;
        }

        /// <summary>True when <paramref name="name"/> (lower case, no dots at the ends) is a public suffix.</summary>
        public static bool IsPublicSuffix(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            if (IsIpLiteral(name)) return false;
            if (name.IndexOf('.') < 0) return true;              // any single label: a TLD
            if (Suffixes.Contains(name)) return true;
            int dot = name.IndexOf('.');
            // fallback: co.xx, com.xx ... with a two-letter country code
            if (name.IndexOf('.', dot + 1) < 0 && name.Length - dot - 1 == 2 && CcSecondLevel.Contains(name.Substring(0, dot)))
                return true;
            return false;
        }

        /// <summary>
        /// The "site" of a host: its registrable domain (public suffix plus one label); an IP literal,
        /// a single-label host and a host that is itself a public suffix stay as they are.
        /// </summary>
        public static string RegistrableDomain(string host)
        {
            if (string.IsNullOrEmpty(host)) return "";
            host = host.ToLowerInvariant();
            if (host.Length > 1 && host[host.Length - 1] == '.') host = host.Substring(0, host.Length - 1);
            if (IsIpLiteral(host) || host.IndexOf('.') < 0) return host;
            if (IsPublicSuffix(host)) return host;
            // walk from the left: the first suffix that is public marks the cut (longest suffix wins)
            int pos = 0;
            int prev = -1;
            while (pos >= 0)
            {
                string cand = host.Substring(pos);
                if (IsPublicSuffix(cand))
                    return prev < 0 ? host : host.Substring(prev);
                prev = pos;
                int dot = host.IndexOf('.', pos);
                pos = dot < 0 ? -1 : dot + 1;
            }
            return host;
        }

        public static bool SameSite(string hostA, string hostB)
        {
            if (string.IsNullOrEmpty(hostA) || string.IsNullOrEmpty(hostB)) return false;
            return string.Equals(RegistrableDomain(hostA), RegistrableDomain(hostB), StringComparison.Ordinal);
        }

        /// <summary>RFC 6265 5.1.3 domain-match (both lower case). IP hosts match only exactly.</summary>
        public static bool DomainMatches(string host, string domain)
        {
            if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(domain)) return false;
            if (string.Equals(host, domain, StringComparison.Ordinal)) return true;
            if (IsIpLiteral(host)) return false;
            return host.Length > domain.Length
                && host[host.Length - domain.Length - 1] == '.'
                && host.EndsWith(domain, StringComparison.Ordinal);
        }

        /// <summary>RFC 6265 5.1.4 path-match.</summary>
        public static bool PathMatches(string requestPath, string cookiePath)
        {
            if (string.IsNullOrEmpty(requestPath)) requestPath = "/";
            if (string.IsNullOrEmpty(cookiePath)) cookiePath = "/";
            if (string.Equals(requestPath, cookiePath, StringComparison.Ordinal)) return true;
            if (!requestPath.StartsWith(cookiePath, StringComparison.Ordinal)) return false;
            return cookiePath[cookiePath.Length - 1] == '/' || requestPath[cookiePath.Length] == '/';
        }

        /// <summary>RFC 6265 5.1.4 default-path.</summary>
        public static string DefaultPath(string requestPath)
        {
            if (string.IsNullOrEmpty(requestPath) || requestPath[0] != '/') return "/";
            int q = requestPath.IndexOfAny(new[] { '?', '#' });
            if (q >= 0) requestPath = requestPath.Substring(0, q);
            int last = requestPath.LastIndexOf('/');
            return last <= 0 ? "/" : requestPath.Substring(0, last);
        }

        private static bool IsDelimiter(char c)
        {
            return c == 0x09 || (c >= 0x20 && c <= 0x2F) || (c >= 0x3B && c <= 0x40)
                || (c >= 0x5B && c <= 0x60) || (c >= 0x7B && c <= 0x7E);
        }

        private static readonly string[] Months =
            { "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec" };

        /// <summary>
        /// Tolerant cookie date parser (RFC 6265 5.1.1): handles "Wdy, DD Mon YYYY HH:MM:SS GMT",
        /// "Weekday, DD-Mon-YY HH:MM:SS GMT" and asctime "Wdy Mon D HH:MM:SS YYYY" (and sloppy variants).
        /// Returns false when no valid date is found.
        /// </summary>
        public static bool TryParseDate(string text, out DateTime utc)
        {
            utc = default;
            if (string.IsNullOrEmpty(text) || text.Length > 100) return false;
            bool haveTime = false, haveDay = false, haveMonth = false, haveYear = false;
            int hour = 0, min = 0, sec = 0, day = 0, month = 0, year = 0;
            int i = 0;
            while (i < text.Length)
            {
                while (i < text.Length && IsDelimiter(text[i])) i++;
                int start = i;
                while (i < text.Length && !IsDelimiter(text[i])) i++;
                if (i == start) continue;
                string tok = text.Substring(start, i - start);
                if (!haveTime && TryTime(tok, out hour, out min, out sec)) { haveTime = true; continue; }
                if (!haveDay && TryLeadingDigits(tok, 1, 2, out int d)) { day = d; haveDay = true; continue; }
                if (!haveMonth && tok.Length >= 3)
                {
                    string m = tok.Substring(0, 3).ToLowerInvariant();
                    int idx = Array.IndexOf(Months, m);
                    if (idx >= 0) { month = idx + 1; haveMonth = true; continue; }
                }
                if (!haveYear && TryLeadingDigits(tok, 2, 4, out int y)) { year = y; haveYear = true; continue; }
            }
            if (!(haveTime && haveDay && haveMonth && haveYear)) return false;
            if (year >= 70 && year <= 99) year += 1900;
            else if (year >= 0 && year <= 69) year += 2000;
            if (day < 1 || day > 31 || year < 1601 || hour > 23 || min > 59 || sec > 59) return false;
            if (day > DateTime.DaysInMonth(year > 9999 ? 9999 : year, month)) return false;
            if (year > 9999) { utc = DateTime.MaxValue; return true; }
            utc = new DateTime(year, month, day, hour, min, sec, DateTimeKind.Utc);
            return true;
        }

        // token starts with up to maxDigits digits, followed by nothing or a non-digit
        private static bool TryLeadingDigits(string tok, int minDigits, int maxDigits, out int value)
        {
            value = 0;
            int n = 0;
            while (n < tok.Length && tok[n] >= '0' && tok[n] <= '9') n++;
            if (n < minDigits || n > maxDigits) return false;
            for (int k = 0; k < n; k++) value = value * 10 + (tok[k] - '0');
            return true;
        }

        private static bool TryTime(string tok, out int h, out int m, out int s)
        {
            h = m = s = 0;
            int p1 = tok.IndexOf(':');
            if (p1 < 1) return false;
            int p2 = tok.IndexOf(':', p1 + 1);
            if (p2 < 0) return false;
            string a = tok.Substring(0, p1), b = tok.Substring(p1 + 1, p2 - p1 - 1);
            string c = tok.Substring(p2 + 1);
            int cEnd = 0;
            while (cEnd < c.Length && c[cEnd] >= '0' && c[cEnd] <= '9') cEnd++;
            c = c.Substring(0, cEnd);
            return Small(a, out h) && Small(b, out m) && Small(c, out s);
        }

        private static bool Small(string t, out int v)
        {
            v = 0;
            if (t.Length < 1 || t.Length > 2) return false;
            foreach (char ch in t)
            {
                if (ch < '0' || ch > '9') return false;
                v = v * 10 + (ch - '0');
            }
            return true;
        }
    }
}
