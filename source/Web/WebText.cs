#nullable disable
using System;
using System.Collections.Generic;
using System.Text;

namespace ZonderqOS.Web
{
    /// <summary>Character references: the common named ones and every numeric form.</summary>
    public static class HtmlEntities
    {
        private static readonly Dictionary<string, string> Named = new Dictionary<string, string>
        {
            { "amp", "&" }, { "lt", "<" }, { "gt", ">" }, { "quot", "\"" }, { "apos", "'" },
            { "nbsp", " " }, { "copy", "©" }, { "reg", "®" }, { "trade", "™" },
            { "hellip", "…" }, { "mdash", "—" }, { "ndash", "–" }, { "bull", "•" },
            { "middot", "·" }, { "laquo", "«" }, { "raquo", "»" },
            { "lsquo", "‘" }, { "rsquo", "’" }, { "ldquo", "“" }, { "rdquo", "”" },
            { "bdquo", "„" }, { "sbquo", "‚" }, { "deg", "°" }, { "times", "×" },
            { "divide", "÷" }, { "euro", "€" }, { "pound", "£" }, { "yen", "¥" },
            { "cent", "¢" }, { "sect", "§" }, { "para", "¶" }, { "plusmn", "±" },
            { "rarr", "→" }, { "larr", "←" }, { "uarr", "↑" }, { "darr", "↓" },
            { "shy", "" }, { "zwj", "" }, { "zwnj", "" }, { "thinsp", " " }, { "ensp", " " },
            { "emsp", " " }, { "iexcl", "¡" }, { "iquest", "¿" }, { "frac12", "½" },
            { "frac14", "¼" }, { "frac34", "¾" }, { "sup2", "²" }, { "sup3", "³" },
            { "micro", "µ" }, { "eacute", "é" }, { "egrave", "è" }, { "aacute", "á" },
            { "agrave", "à" }, { "ouml", "ö" }, { "uuml", "ü" }, { "auml", "ä" },
            { "Ouml", "Ö" }, { "Uuml", "Ü" }, { "Auml", "Ä" }, { "szlig", "ß" },
            { "oacute", "ó" }, { "Oacute", "Ó" }, { "ccedil", "ç" }, { "ntilde", "ñ" },
            { "aogon", "ą" }, { "cacute", "ć" }, { "eogon", "ę" }, { "lstrok", "ł" },
            { "nacute", "ń" }, { "sacute", "ś" }, { "zacute", "ź" }, { "zdot", "ż" },
            { "Aogon", "Ą" }, { "Cacute", "Ć" }, { "Eogon", "Ę" }, { "Lstrok", "Ł" },
            { "Nacute", "Ń" }, { "Sacute", "Ś" }, { "Zacute", "Ź" }, { "Zdot", "Ż" },
            { "le", "≤" }, { "ge", "≥" }, { "ne", "≠" }, { "infin", "∞" },
            { "alpha", "α" }, { "beta", "β" }, { "gamma", "γ" }, { "delta", "δ" },
            { "pi", "π" }, { "sum", "∑" }, { "prod", "∏" }, { "radic", "√" },
            { "AMP", "&" }, { "LT", "<" }, { "GT", ">" }, { "NBSP", "\u00A0" }, { "QUOT", "\"" },
        };

        public static string Decode(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('&') < 0)
                return s ?? string.Empty;

            var sb = new StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (c != '&')
                {
                    sb.Append(c);
                    i++;
                    continue;
                }

                int semi = -1;
                int limit = Math.Min(s.Length, i + 34);
                for (int k = i + 1; k < limit; k++)
                {
                    char ch = s[k];
                    if (ch == ';') { semi = k; break; }
                    if (!(char.IsLetterOrDigit(ch) || ch == '#')) break;
                }

                if (semi > i + 1)
                {
                    string body = s.Substring(i + 1, semi - i - 1);
                    if (TryDecodeOne(body, out string decoded))
                    {
                        sb.Append(decoded);
                        i = semi + 1;
                        continue;
                    }
                }
                else
                {
                    // Legacy forms without ';' for the most common names (&amp &lt &gt &nbsp &copy).
                    if (TryLegacy(s, i, sb, out int consumed))
                    {
                        i += consumed;
                        continue;
                    }
                }

                sb.Append('&');
                i++;
            }
            return sb.ToString();
        }

        private static bool TryDecodeOne(string body, out string decoded)
        {
            decoded = null;
            if (body[0] == '#')
            {
                int cp = 0;
                if (body.Length > 1 && (body[1] == 'x' || body[1] == 'X'))
                {
                    if (body.Length <= 2)
                        return false;
                    for (int k = 2; k < body.Length; k++)
                    {
                        char ch = body[k];
                        int d;
                        if (ch >= '0' && ch <= '9') d = ch - '0';
                        else if (ch >= 'a' && ch <= 'f') d = ch - 'a' + 10;
                        else if (ch >= 'A' && ch <= 'F') d = ch - 'A' + 10;
                        else return false;
                        if (cp <= 0x10FFFF)
                            cp = (cp << 4) | d;
                    }
                }
                else
                {
                    if (body.Length <= 1)
                        return false;
                    for (int k = 1; k < body.Length; k++)
                    {
                        char ch = body[k];
                        if (ch < '0' || ch > '9')
                            return false;
                        if (cp <= 0x10FFFF)
                            cp = cp * 10 + (ch - '0');
                    }
                }
                if (cp <= 0 || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF))
                    cp = 0xFFFD;
                // Windows-1252 code points that pages send as numeric references.
                if (cp >= 0x80 && cp <= 0x9F)
                    cp = WebTextDecoder.Windows1252High(cp);
                decoded = char.ConvertFromUtf32(cp);
                return true;
            }
            return Named.TryGetValue(body, out decoded);
        }

        private static readonly string[] LegacyNames = { "amp", "lt", "gt", "nbsp", "copy", "quot" };

        private static bool TryLegacy(string s, int at, StringBuilder sb, out int consumed)
        {
            consumed = 0;
            foreach (string name in LegacyNames)
            {
                int end = at + 1 + name.Length;
                if (end <= s.Length &&
                    string.CompareOrdinal(s, at + 1, name, 0, name.Length) == 0)
                {
                    if (end < s.Length)
                    {
                        char next = s[end];
                        if (char.IsLetterOrDigit(next) || next == '=')
                            continue;
                    }
                    sb.Append(Named[name]);
                    consumed = 1 + name.Length;
                    return true;
                }
            }
            return false;
        }
    }

    public static class WebText
    {
        public static string CollapseWhitespace(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            var sb = new StringBuilder(s.Length);
            bool space = false;
            foreach (char c in s)
            {
                if (IsCollapsibleSpace(c))
                {
                    space = true;
                    continue;
                }
                if (space && sb.Length > 0)
                    sb.Append(' ');
                space = false;
                sb.Append(c);
            }
            return sb.ToString();
        }

        public static bool IsCollapsibleSpace(char c) => c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f';

        /// <summary>
        /// Maps text onto the glyphs the system font has (ASCII, Polish letters,
        /// ° • – — × → ▲ ▼): typographic quotes, accented Latin letters and common
        /// symbols get readable stand-ins; anything else becomes '?'.
        /// Non-breaking spaces become plain spaces.
        /// </summary>
        public static string ToDisplayable(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            bool clean = true;
            foreach (char c in s)
            {
                if (!IsKeptInDisplayable(c)) { clean = false; break; }
            }
            if (clean)
                return s;

            var sb = new StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (IsKeptInDisplayable(c)) { sb.Append(c); continue; }
                if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    i++; // emoji and other astral characters
                    sb.Append('?');
                    continue;
                }
                sb.Append(Substitute(c));
            }
            return sb.ToString();
        }

        private static bool IsKeptInDisplayable(char c) =>
            c == '\n' || c == '\r' || c == '\t' || IsDisplayable(c);

        private const string ExtraGlyphs = "ąćęłńóśźżĄĆĘŁŃÓŚŹŻ°•–—×→▲▼";

        public static bool IsDisplayable(char c) =>
            (c >= ' ' && c <= '~') || ExtraGlyphs.IndexOf(c) >= 0;

        private static string Substitute(char c)
        {
            switch (c)
            {
                case ' ': case ' ': case ' ': case ' ': case ' ': return " ";
                case '­': case '​': case '‌': case '‍': case '﻿': return string.Empty;
                case '‘': case '’': case '‚': case '′': return "'";
                case '“': case '”': case '„': case '«': case '»': case '″': return "\"";
                case '…': return "...";
                case '‐': case '‑': case '‒': case '−': return "-";
                case '―': return "—";
                case '·': case '‧': case '●': case '▪': case '◦': return "•";
                case '©': return "(c)";
                case '®': return "(R)";
                case '™': return "TM";
                case '€': return "EUR";
                case '£': return "GBP";
                case '¥': return "JPY";
                case '¢': return "c";
                case '§': return "S";
                case '¶': return "P";
                case '±': return "+/-";
                case '÷': return "/";
                case '½': return "1/2";
                case '¼': return "1/4";
                case '¾': return "3/4";
                case '²': return "2";
                case '³': return "3";
                case 'µ': return "u";
                case '←': return "<-";
                case '↑': return "^";
                case '↓': return "v";
                case '⇒': return "=>";
                case 'ß': return "ss";
                case 'Æ': return "AE";
                case 'æ': return "ae";
                case 'Œ': return "OE";
                case 'œ': return "oe";
                case 'Ø': return "O";
                case 'ø': return "o";
                case '¡': return "!";
                case '¿': return "?";
                case '✓': case '✔': return "v";
                case '✕': case '✖': case '✗': return "x";
            }

            // Latin-1 / Latin Extended-A letters: drop the diacritic.
            string baseLetter = StripDiacritic(c);
            return baseLetter ?? "?";
        }

        private const string Accented = "ÀÁÂÃÄÅàáâãäåÈÉÊËèéêëÌÍÎÏìíîïÒÔÕÖòôõöÙÚÛÜùúûüÝýÿÇçÑñĀāĂăĎďĐđĒēĖėĚěĞğĢģĪīĮįİıĶķĹĺĻļĽľŅņŇňŌōŐőŔŕŘřŞşŠšŢţŤťŪūŮůŰűŲųŸŽž";
        private const string Plain    = "AAAAAAaaaaaaEEEEeeeeIIIIiiiiOOOOooooUUUUuuuuYyyCcNnAaAaDdDdEeEeEeGgGgIiIiIiKkLlLlLlNnNnOoOoRrRrSsSsTtTtUuUuUuUuYZz";

        private static string StripDiacritic(char c)
        {
            int k = Accented.IndexOf(c);
            return k >= 0 ? Plain[k].ToString() : null;
        }
    }

    /// <summary>Bytes to text: UTF-8 (with or without BOM), ISO-8859-2, Windows-1250/1252, Latin-1.</summary>
    public static class WebTextDecoder
    {
        /// <summary>The charset parameter of a Content-Type value, lower case, or null.</summary>
        public static string CharsetFromContentType(string contentType)
        {
            if (string.IsNullOrEmpty(contentType))
                return null;
            int k = contentType.IndexOf("charset", StringComparison.OrdinalIgnoreCase);
            if (k < 0)
                return null;
            k = contentType.IndexOf('=', k);
            if (k < 0)
                return null;
            string v = contentType.Substring(k + 1).Trim().Trim('"', '\'');
            int end = v.IndexOfAny(new[] { ';', ' ', '"', '\'' });
            if (end >= 0) v = v.Substring(0, end);
            return v.Length == 0 ? null : v.ToLowerInvariant();
        }

        /// <summary>
        /// Decodes with the header charset, else the charset a meta tag names in
        /// the first 2 KiB, else UTF-8 when the bytes are valid UTF-8, else Windows-1250
        /// (the common legacy encoding of Polish pages).
        /// </summary>
        public static string Decode(byte[] data, string headerCharset, out string usedCharset)
        {
            data ??= Array.Empty<byte>();
            int start = 0;
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            {
                usedCharset = "utf-8";
                return Encoding.UTF8.GetString(data, 3, data.Length - 3);
            }
            // UTF-16 BOMs (a page saved as "Unicode" on Windows). There is no
            // Encoding.Unicode dependency: decode the pairs directly.
            if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            {
                usedCharset = "utf-16le";
                return DecodeUtf16(data, 2, bigEndian: false);
            }
            if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
            {
                usedCharset = "utf-16be";
                return DecodeUtf16(data, 2, bigEndian: true);
            }

            string cs = Normalize(headerCharset) ?? Normalize(SniffMetaCharset(data));
            if (cs == null)
                cs = IsValidUtf8(data) ? "utf-8" : "windows-1250";
            usedCharset = cs;

            switch (cs)
            {
                case "utf-8":
                    return Encoding.UTF8.GetString(data, start, data.Length - start);
                case "iso-8859-2":
                    return DecodeSingleByte(data, Iso88592High);
                case "windows-1250":
                    return DecodeSingleByte(data, Windows1250High);
                case "windows-1252":
                    return DecodeSingleByte(data, null);
                default: // iso-8859-1 and anything unknown
                    return DecodeLatin1(data);
            }
        }

        private static string Normalize(string cs)
        {
            if (string.IsNullOrEmpty(cs))
                return null;
            cs = cs.Trim().ToLowerInvariant();
            switch (cs)
            {
                case "utf8": case "utf-8": case "unicode-1-1-utf-8": return "utf-8";
                case "iso-8859-2": case "iso8859-2": case "latin2": case "l2": case "iso_8859-2": return "iso-8859-2";
                case "windows-1250": case "cp1250": case "x-cp1250": return "windows-1250";
                case "windows-1252": case "cp1252": case "us-ascii": case "ascii": return "windows-1252";
                case "iso-8859-1": case "latin1": case "l1": case "iso8859-1": return "windows-1252"; // as browsers do
                default: return cs;
            }
        }

        private static string SniffMetaCharset(byte[] data)
        {
            int len = Math.Min(data.Length, 2048);
            string head = Encoding.ASCII.GetString(data, 0, len);
            int k = head.IndexOf("charset", StringComparison.OrdinalIgnoreCase);
            if (k < 0)
                return null;
            int eq = head.IndexOf('=', k);
            if (eq < 0 || eq - k > 10)
                return null;
            int p = eq + 1;
            while (p < head.Length && (head[p] == '"' || head[p] == '\'' || head[p] == ' ')) p++;
            int s = p;
            while (p < head.Length && (char.IsLetterOrDigit(head[p]) || head[p] == '-' || head[p] == '_')) p++;
            return p > s ? head.Substring(s, p - s) : null;
        }

        public static bool IsValidUtf8(byte[] d)
        {
            if (d == null)
                return false;
            int i = 0;
            while (i < d.Length)
            {
                byte b = d[i];
                if (b < 0x80) { i++; continue; }
                int extra;
                if (b >= 0xC2 && b <= 0xDF) extra = 1;
                else if (b >= 0xE0 && b <= 0xEF) extra = 2;
                else if (b >= 0xF0 && b <= 0xF4) extra = 3;
                else return false;

                if (i + extra >= d.Length)
                    return false; // truncated sequence

                byte b1 = d[i + 1];
                if ((b1 & 0xC0) != 0x80)
                    return false;
                if (extra == 2)
                {
                    if (b == 0xE0 && b1 < 0xA0) return false; // overlong
                    if (b == 0xED && b1 > 0x9F) return false; // UTF-16 surrogate (U+D800..U+DFFF)
                    if ((d[i + 2] & 0xC0) != 0x80) return false;
                }
                else if (extra == 3)
                {
                    if (b == 0xF0 && b1 < 0x90) return false; // overlong
                    if (b == 0xF4 && b1 > 0x8F) return false; // > U+10FFFF
                    if ((d[i + 2] & 0xC0) != 0x80 || (d[i + 3] & 0xC0) != 0x80) return false;
                }
                i += extra + 1;
            }
            return true;
        }

        /// <summary>UTF-16 with the BOM already skipped; an odd trailing byte is dropped.</summary>
        private static string DecodeUtf16(byte[] d, int start, bool bigEndian)
        {
            int count = (d.Length - start) / 2;
            var chars = new char[count];
            for (int i = 0; i < count; i++)
            {
                int a = d[start + i * 2], b = d[start + i * 2 + 1];
                chars[i] = (char)(bigEndian ? (a << 8) | b : (b << 8) | a);
            }
            return new string(chars);
        }

        private static string DecodeLatin1(byte[] d)
        {
            var chars = new char[d.Length];
            for (int i = 0; i < d.Length; i++) chars[i] = (char)d[i];
            return new string(chars);
        }

        private static string DecodeSingleByte(byte[] d, string high)
        {
            var chars = new char[d.Length];
            for (int i = 0; i < d.Length; i++)
            {
                byte b = d[i];
                if (b < 0x80) chars[i] = (char)b;
                else if (high != null) chars[i] = high[b - 0x80];
                else chars[i] = b <= 0x9F ? (char)Windows1252High(b) : (char)b;
            }
            return new string(chars);
        }

        /// <summary>Windows-1252 for 0x80..0x9F (everything else is Latin-1).</summary>
        public static int Windows1252High(int b)
        {
            const string t = "€�‚ƒ„…†‡ˆ‰Š‹Œ�Ž�" +
                             "�‘’“”•–—˜™š›œ�žŸ";
            return b >= 0x80 && b <= 0x9F ? t[b - 0x80] : b;
        }

        // 0x80..0xFF
        private const string Windows1250High =
            "€�‚�„…†‡�‰Š‹ŚŤŽŹ" +
            "�‘’“”•–—�™š›śťžź" +
            " ˇ˘Ł¤Ą¦§¨©Ş«¬­®Ż" +
            "°±˛ł´µ¶·¸ąş»Ľ˝ľż" +
            "ŔÁÂĂÄĹĆÇČÉĘËĚÍÎĎ" +
            "ĐŃŇÓÔŐÖ×ŘŮÚŰÜÝŢß" +
            "ŕáâăäĺćçčéęëěíîď" +
            "đńňóôőö÷řůúűüýţ˙";

        private const string Iso88592High =
            "\u0080\u0081\u0082\u0083\u0084\u0085\u0086\u0087\u0088\u0089\u008A\u008B\u008C\u008D\u008E\u008F" +
            "\u0090\u0091\u0092\u0093\u0094\u0095\u0096\u0097\u0098\u0099\u009A\u009B\u009C\u009D\u009E\u009F" +
            " Ą˘Ł¤ĽŚ§¨ŠŞŤŹ­ŽŻ" +
            "°ą˛ł´ľśˇ¸šşťź˝žż" +
            "ŔÁÂĂÄĹĆÇČÉĘËĚÍÎĎ" +
            "ĐŃŇÓÔŐÖ×ŘŮÚŰÜÝŢß" +
            "ŕáâăäĺćçčéęëěíîď" +
            "đńňóôőö÷řůúűüýţ˙";
    }
}
