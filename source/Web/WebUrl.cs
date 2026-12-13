#nullable disable
using System;
using System.Text;

namespace ZonderqOS.Web
{
    /// <summary>
    /// Absolute URLs for the browser: http, https and about: (built-in pages).
    /// Resolves relative references the way RFC 3986 section 5 does, and
    /// normalises what the user types in the address bar.
    /// </summary>
    public sealed class WebUrl
    {
        public string Scheme { get; }     // "http", "https" or "about"
        public string Host { get; }       // lower case, no port ("" for about:)
        public int Port { get; }          // explicit port or the scheme default (0 for about:)
        public string Path { get; }       // starts with '/' (for about: the page name)
        public string Query { get; }      // without '?', or null
        public string Fragment { get; }   // without '#', or null

        private WebUrl(string scheme, string host, int port, string path, string query, string fragment)
        {
            Scheme = scheme;
            Host = host;
            Port = port;
            Path = scheme == "about" ? path : EscapeUnsafe(path);
            Query = query == null ? null : EscapeUnsafe(query);
            Fragment = fragment;
        }

        /// <summary>Percent-encodes spaces, control and non-ASCII characters (as UTF-8) so the request line stays valid.</summary>
        public static string EscapeUnsafe(string s)
        {
            bool clean = true;
            foreach (char c in s)
            {
                if (c <= ' ' || c > '~' || c == '"' || c == '<' || c == '>' || c == '`' || c == '{' || c == '}' || c == '|' || c == '\\' || c == '^')
                {
                    clean = false;
                    break;
                }
            }
            if (clean)
                return s;
            var sb = new StringBuilder(s.Length + 16);
            foreach (byte b in Encoding.UTF8.GetBytes(s))
            {
                char c = (char)b;
                if (c <= ' ' || c > '~' || c == '"' || c == '<' || c == '>' || c == '`' || c == '{' || c == '}' || c == '|' || c == '\\' || c == '^')
                    sb.Append('%').Append(((int)b).ToString("X2"));
                else
                    sb.Append(c);
            }
            return sb.ToString();
        }

        public bool IsAbout => Scheme == "about";
        public bool IsHttps => Scheme == "https";
        public int DefaultPort => Scheme == "https" ? 443 : Scheme == "http" ? 80 : 0;

        /// <summary>The URL without the fragment (what is fetched).</summary>
        public string DocumentUrl => Build(false);

        public override string ToString() => Build(true);

        private string Build(bool withFragment)
        {
            var sb = new StringBuilder();
            sb.Append(Scheme).Append(':');
            if (!IsAbout)
            {
                sb.Append("//").Append(Host);
                if (Port != DefaultPort) sb.Append(':').Append(Port);
            }
            sb.Append(Path);
            if (Query != null) sb.Append('?').Append(Query);
            if (withFragment && Fragment != null) sb.Append('#').Append(Fragment);
            return sb.ToString();
        }

        public static bool TryParse(string text, out WebUrl url)
        {
            url = null;
            if (string.IsNullOrWhiteSpace(text))
                return false;
            text = text.Trim();

            int colon = text.IndexOf(':');
            if (colon <= 0)
                return false;
            string scheme = text.Substring(0, colon).ToLowerInvariant();

            if (scheme == "about")
            {
                string page = text.Substring(colon + 1).Trim().ToLowerInvariant();
                SplitFragment(ref page, out string frag);
                url = new WebUrl("about", string.Empty, 0, page.Length == 0 ? "blank" : page, null, frag);
                return true;
            }
            if (scheme != "http" && scheme != "https")
                return false;
            if (text.Length < colon + 3 || text[colon + 1] != '/' || text[colon + 2] != '/')
                return false;

            string rest = text.Substring(colon + 3);
            int pathStart = rest.IndexOfAny(new[] { '/', '?', '#' });
            string authority = pathStart < 0 ? rest : rest.Substring(0, pathStart);
            string tail = pathStart < 0 ? "/" : rest.Substring(pathStart);

            int at = authority.LastIndexOf('@');
            if (at >= 0) authority = authority.Substring(at + 1); // credentials are never used

            int port = scheme == "https" ? 443 : 80;
            string host = authority;
            int pc = authority.LastIndexOf(':');
            if (pc >= 0 && authority.IndexOf(']') < pc)
            {
                host = authority.Substring(0, pc);
                string portText = authority.Substring(pc + 1);
                if (portText.Length > 0 && (!int.TryParse(portText, out port) || port < 1 || port > 65535))
                    return false;
            }
            host = host.ToLowerInvariant();
            if (!IsValidHost(host))
                return false;

            SplitFragment(ref tail, out string fragment);
            string query = null;
            int q = tail.IndexOf('?');
            if (q >= 0)
            {
                query = tail.Substring(q + 1);
                tail = tail.Substring(0, q);
            }
            if (tail.Length == 0 || tail[0] != '/')
                tail = "/" + tail;

            url = new WebUrl(scheme, host, port, RemoveDotSegments(tail), query, fragment);
            return true;
        }

        /// <summary>
        /// A plain DNS name or IPv4 address: ASCII letters, digits, '.', '-' and '_'.
        /// This rejects control characters and CR/LF (header injection), spaces,
        /// Unicode (IDN needs punycode) and IPv6 literals (the network stack does
        /// not connect to them). The fetch layer enforces the same rules.
        /// </summary>
        private static bool IsValidHost(string host)
        {
            if (host.Length == 0)
                return false;
            foreach (char c in host)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_';
                if (!ok)
                    return false;
            }
            return true;
        }

        /// <summary>Resolves an href/src against this URL. Returns null for unsupported schemes (mailto:, javascript:, ...).</summary>
        public WebUrl Resolve(string reference)
        {
            if (reference == null)
                return null;
            reference = reference.Trim();
            if (reference.Length == 0)
                return this.WithoutFragment();

            int colon = reference.IndexOf(':');
            int firstDelim = reference.IndexOfAny(new[] { '/', '?', '#' });
            if (colon > 0 && (firstDelim < 0 || colon < firstDelim))
                return TryParse(reference, out WebUrl abs) ? abs : null;

            if (IsAbout)
                return null;

            if (reference.StartsWith("//", StringComparison.Ordinal))
                return TryParse(Scheme + ":" + reference, out WebUrl net) ? net : null;

            string path = Path;
            string query = Query;
            string fragment = null;
            string r = reference;
            SplitFragment(ref r, out fragment);

            if (r.Length == 0)
            {
                // "#frag" only
            }
            else if (r[0] == '?')
            {
                query = r.Substring(1);
            }
            else
            {
                int q = r.IndexOf('?');
                string rPath = q >= 0 ? r.Substring(0, q) : r;
                query = q >= 0 ? r.Substring(q + 1) : null;
                if (rPath.StartsWith("/", StringComparison.Ordinal))
                {
                    path = RemoveDotSegments(rPath);
                }
                else
                {
                    int slash = Path.LastIndexOf('/');
                    string dir = slash >= 0 ? Path.Substring(0, slash + 1) : "/";
                    path = RemoveDotSegments(dir + rPath);
                }
            }
            return new WebUrl(Scheme, Host, Port, path, query, fragment);
        }

        public WebUrl WithoutFragment() => Fragment == null ? this : new WebUrl(Scheme, Host, Port, Path, Query, null);

        /// <summary>
        /// What the user typed into a URL: adds http:// when there is no scheme,
        /// and treats text with spaces or without a dot as a search on DuckDuckGo Lite.
        /// </summary>
        public static WebUrl FromUserInput(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;
            text = text.Trim();
            if (TryParse(text, out WebUrl direct))
                return direct;

            // "scheme://..." with a scheme the browser does not speak (ftp:,
            // file:, javascript:) is a search, not a host with a dot in it.
            if (text.IndexOf("://", StringComparison.Ordinal) >= 0)
            {
                TryParse("https://lite.duckduckgo.com/lite/?q=" + EscapeQuery(text), out WebUrl fallbackSearch);
                return fallbackSearch;
            }

            bool looksLikeHost = text.IndexOf(' ') < 0 &&
                                 (text.IndexOf('.') > 0 || text.StartsWith("localhost", StringComparison.OrdinalIgnoreCase));
            if (looksLikeHost && TryParse("http://" + text, out WebUrl guessed))
                return guessed;

            TryParse("https://lite.duckduckgo.com/lite/?q=" + EscapeQuery(text), out WebUrl search);
            return search;
        }

        public static string EscapeQuery(string s)
        {
            var sb = new StringBuilder();
            foreach (byte b in Encoding.UTF8.GetBytes(s))
            {
                char c = (char)b;
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                    c == '-' || c == '_' || c == '.' || c == '~')
                    sb.Append(c);
                else if (c == ' ')
                    sb.Append('+');
                else
                    sb.Append('%').Append(((int)b).ToString("X2"));
            }
            return sb.ToString();
        }

        private static void SplitFragment(ref string s, out string fragment)
        {
            int h = s.IndexOf('#');
            if (h < 0)
            {
                fragment = null;
                return;
            }
            fragment = s.Substring(h + 1);
            s = s.Substring(0, h);
        }

        /// <summary>RFC 3986 5.2.4.</summary>
        public static string RemoveDotSegments(string path)
        {
            if (path.IndexOf("/.", StringComparison.Ordinal) < 0)
                return path;
            string[] parts = path.Split('/');
            var outParts = new System.Collections.Generic.List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i];
                bool last = i == parts.Length - 1;
                if (p == ".")
                {
                    if (last) outParts.Add(string.Empty);
                    continue;
                }
                if (p == "..")
                {
                    if (outParts.Count > 1) outParts.RemoveAt(outParts.Count - 1);
                    if (last) outParts.Add(string.Empty);
                    continue;
                }
                outParts.Add(p);
            }
            string result = string.Join("/", outParts);
            return result.StartsWith("/", StringComparison.Ordinal) ? result : "/" + result;
        }
    }
}
