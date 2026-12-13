#nullable disable
using System;
using System.Collections.Generic;
using System.Text;

namespace ZonderqOS.Web
{
    // A small CSS engine for a text browser: it parses style sheets, matches
    // selectors and computes the handful of properties the layout uses (colours,
    // weight, size, display, alignment, margins, widths). Anything it does not
    // understand is skipped, never guessed: an unknown selector matches nothing,
    // an unknown property is dropped at parse time.

    public sealed class CssDeclaration
    {
        public string Property;     // lower case; custom properties keep their "--name"
        public string Value;
        public bool Important;
        public bool HasVar;         // contains var(): resolved per element
        // The lower-case value, after var() resolution against CachedVars (resolution
        // depends only on the custom-property map, which elements share until one changes it).
        internal string Lower;
        internal Dictionary<string, string> CachedVars;
    }

    /// <summary>One simple-selector sequence, like <c>a.ext[href]:first-child</c>.</summary>
    public sealed class CssCompound
    {
        public string Tag;          // null = any
        public string Id;
        public string[] Classes;
        public CssAttributeTest[] Attributes;
        public bool FirstChild, LastChild, Root, Link, Empty;
        public CssCompound[] Not;   // :not(a, b): none may match
    }

    public sealed class CssAttributeTest
    {
        public string Name;
        public char Op;             // '\0' present, '=' equals, '~' word, '^' prefix, '$' suffix, '*' contains, '|' dash
        public string Value;
    }

    public sealed class CssSelector
    {
        // Right to left: Parts[0] is the subject; Combinators[i] joins Parts[i] to Parts[i + 1]
        // (' ' descendant, '>' child).
        public CssCompound[] Parts;
        public char[] Combinators;
        public int Specificity;
        /// <summary>One key ("#id", ".class" or tag) each ancestor part needs: a quick reject before walking up the tree.</summary>
        public string[] AncestorKeys;
    }

    /// <summary>A media condition: true when any alternative matches the viewport width.</summary>
    public sealed class CssMedia
    {
        public struct Alternative
        {
            public bool Never;
            public int MinWidth;     // 0 = none
            public int MaxWidth;     // 0 = none
        }

        public Alternative[] Alternatives;

        public bool Matches(int width)
        {
            foreach (Alternative a in Alternatives)
            {
                if (a.Never) continue;
                if (a.MinWidth > 0 && width < a.MinWidth) continue;
                if (a.MaxWidth > 0 && width > a.MaxWidth) continue;
                return true;
            }
            return false;
        }
    }

    public sealed class CssRule
    {
        public CssSelector Selector;
        public CssDeclaration[] Declarations;
        public CssMedia Media;      // null = always
        public int Order;           // position across all sheets of the page
    }

    public sealed class CssStyleSheet
    {
        public readonly List<CssRule> Rules = new List<CssRule>();
        /// <summary>Approximate managed memory (for the browser's style sheet cache).</summary>
        public long EstimatedBytes;
        /// <summary>Held by the loader's cache and shared between pages (not counted per page).</summary>
        public bool Shared;

        /// <summary>Properties the layout uses; everything else is dropped while parsing.</summary>
        private static readonly HashSet<string> Supported = new HashSet<string>(StringComparer.Ordinal)
        {
            "display", "visibility", "color", "background-color", "background", "font-weight", "font-size",
            "font-family", "font", "text-align", "text-decoration", "text-decoration-line", "margin", "margin-top",
            "margin-bottom", "margin-left", "margin-right", "padding", "padding-left", "padding-top", "padding-bottom",
            "white-space", "list-style", "list-style-type", "width", "max-width", "position", "clip", "clip-path",
            "left", "top", "opacity", "height", "overflow", "float", "clear", "flex-direction", "flex-flow",
            // flexbox and grid (see CssFlexData)
            "flex", "flex-wrap", "flex-grow", "flex-shrink", "flex-basis", "order", "justify-content", "align-items", "align-self",
            "align-content", "justify-items", "justify-self", "place-items", "place-content", "place-self", "gap", "row-gap",
            "column-gap", "grid-gap", "grid-row-gap", "grid-column-gap", "grid-template-columns", "grid-template-rows",
            "grid-template-areas", "grid-template", "grid-auto-flow", "grid-auto-rows", "grid-auto-columns", "grid-column",
            "grid-row", "grid-area", "grid-column-start", "grid-column-end", "grid-row-start", "grid-row-end", "box-sizing",
            "min-width", "min-height", "max-height", "padding-right"
        };

        public const int MaxRules = 20000;

        public static CssStyleSheet Parse(string css)
        {
            var sheet = new CssStyleSheet();
            if (string.IsNullOrEmpty(css))
                return sheet;
            string text = StripComments(css);
            int pos = 0;
            sheet.ParseBlock(text, ref pos, null, 0);
            sheet.EstimatedBytes = 64 + text.Length; // rules keep substrings of about this size
            return sheet;
        }

        private void ParseBlock(string s, ref int pos, CssMedia media, int depth)
        {
            int n = s.Length;
            while (pos < n && Rules.Count < MaxRules)
            {
                SkipSpace(s, ref pos);
                if (pos >= n) return;
                if (s[pos] == '}') { pos++; return; }

                if (s[pos] == '@')
                {
                    int nameStart = pos + 1;
                    int p = nameStart;
                    while (p < n && (char.IsLetterOrDigit(s[p]) || s[p] == '-')) p++;
                    string at = s.Substring(nameStart, p - nameStart).ToLowerInvariant();
                    int brace = IndexOfTopLevel(s, p, '{', ';');
                    if (brace < 0) { pos = n; return; }
                    if (s[brace] == ';') { pos = brace + 1; continue; }  // @import, @charset, @namespace
                    string prelude = s.Substring(p, brace - p).Trim();
                    pos = brace + 1;
                    if (depth < 8 && (at == "media" || at == "supports" || at == "layer" || at == "container" || at == "document"))
                    {
                        CssMedia inner = media;
                        if (at == "media")
                            inner = ParseMedia(prelude);
                        else if (at == "supports" && prelude.IndexOf("selector(", StringComparison.OrdinalIgnoreCase) >= 0)
                            inner = new CssMedia { Alternatives = new[] { new CssMedia.Alternative { Never = true } } };
                        if (inner != null && media != null && inner != media)
                            inner = Intersect(media, inner);
                        ParseBlock(s, ref pos, inner, depth + 1);
                    }
                    else
                    {
                        pos = MatchingBrace(s, pos);   // @font-face, @keyframes, @page ...
                    }
                    continue;
                }

                int open = IndexOfTopLevel(s, pos, '{', '}');
                if (open < 0) { pos = n; return; }
                if (s[open] == '}') { pos = open + 1; return; } // stray text before a closing brace
                string selectorText = s.Substring(pos, open - pos);
                int close = MatchingBrace(s, open + 1);
                string body = s.Substring(open + 1, Math.Max(0, close - 1 - (open + 1)));
                pos = close;

                CssDeclaration[] decls = ParseDeclarations(body);
                if (decls.Length == 0)
                    continue;
                foreach (string part in SplitTopLevel(selectorText, ','))
                {
                    CssSelector sel = CssSelectorParser.Parse(part);
                    if (sel != null)
                        Rules.Add(new CssRule { Selector = sel, Declarations = decls, Media = media });
                }
            }
        }

        /// <summary>Parses a declaration list (a rule body or a style attribute), keeping supported properties.</summary>
        public static CssDeclaration[] ParseDeclarations(string body)
        {
            var list = new List<CssDeclaration>();
            foreach (string item in SplitTopLevel(body, ';'))
            {
                int colon = item.IndexOf(':');
                if (colon <= 0)
                    continue;
                string prop = item.Substring(0, colon).Trim();
                bool custom = prop.StartsWith("--", StringComparison.Ordinal);
                if (!custom)
                {
                    prop = prop.ToLowerInvariant();
                    if (!Supported.Contains(prop))
                        continue;
                }
                string value = item.Substring(colon + 1).Trim();
                bool important = false;
                int bang = value.LastIndexOf('!');
                if (bang >= 0 && value.Substring(bang + 1).Trim().Equals("important", StringComparison.OrdinalIgnoreCase))
                {
                    important = true;
                    value = value.Substring(0, bang).Trim();
                }
                if (value.Length == 0 && !custom)
                    continue;
                bool hasVar = value.IndexOf("var(", StringComparison.Ordinal) >= 0;
                list.Add(new CssDeclaration
                {
                    Property = prop,
                    Value = value,
                    Important = important,
                    HasVar = hasVar,
                    Lower = hasVar || custom ? null : value.ToLowerInvariant()
                });
            }
            return list.ToArray();
        }

        // ---- media queries ----------------------------------------------------

        internal static CssMedia ParseMedia(string prelude)
        {
            var alts = new List<CssMedia.Alternative>();
            foreach (string raw in SplitTopLevel(prelude.ToLowerInvariant(), ','))
            {
                string q = raw.Trim();
                var a = new CssMedia.Alternative();
                bool not = false;
                if (q.StartsWith("not ", StringComparison.Ordinal)) { not = true; q = q.Substring(4).Trim(); }
                if (q.StartsWith("only ", StringComparison.Ordinal)) q = q.Substring(5).Trim();
                bool typeOk = true;
                if (q.Length > 0 && q[0] != '(')
                {
                    int sp = q.IndexOf(' ');
                    string type = sp < 0 ? q : q.Substring(0, sp);
                    typeOk = type == "screen" || type == "all";
                }
                if (!typeOk) a.Never = true;
                int p = 0;
                while (!a.Never && (p = q.IndexOf('(', p)) >= 0)
                {
                    int e = q.IndexOf(')', p);
                    if (e < 0) break;
                    string feature = q.Substring(p + 1, e - p - 1).Trim();
                    p = e + 1;
                    int colon = feature.IndexOf(':');
                    string name = colon < 0 ? feature : feature.Substring(0, colon).Trim();
                    string val = colon < 0 ? string.Empty : feature.Substring(colon + 1).Trim();
                    switch (name)
                    {
                        case "min-width": a.MinWidth = Math.Max(1, CssValues.LengthPx(val, 16, 16, 0)); break;
                        case "max-width": a.MaxWidth = Math.Max(1, CssValues.LengthPx(val, 16, 16, 0)); break;
                        case "prefers-color-scheme": if (val == "dark") a.Never = true; break;
                        case "forced-colors": case "inverted-colors": if (val != "none") a.Never = true; break;
                        case "max-resolution": case "-webkit-max-device-pixel-ratio": break;
                        case "min-resolution": case "-webkit-min-device-pixel-ratio":
                            if (CssValues.Number(val, out float r) && r > 1.01f) a.Never = true; // no high-dpi assets
                            break;
                        case "hover": case "pointer": case "any-hover": case "any-pointer":
                            if (val == "none") a.Never = true; break;
                    }
                }
                if (q.Contains(" or ")) { a.MinWidth = 0; a.MaxWidth = 0; } // level-4 "or": be permissive
                if (not)
                {
                    // Only "not screen and (...)" style negations of a simple width range.
                    if (a.Never) a = new CssMedia.Alternative();
                    else if (a.MinWidth > 0 && a.MaxWidth == 0) a = new CssMedia.Alternative { MaxWidth = a.MinWidth - 1 };
                    else if (a.MaxWidth > 0 && a.MinWidth == 0) a = new CssMedia.Alternative { MinWidth = a.MaxWidth + 1 };
                    else a = new CssMedia.Alternative { Never = true };
                }
                alts.Add(a);
            }
            if (alts.Count == 0)
                alts.Add(new CssMedia.Alternative());
            return new CssMedia { Alternatives = alts.ToArray() };
        }

        private static CssMedia Intersect(CssMedia outer, CssMedia inner)
        {
            var list = new List<CssMedia.Alternative>();
            foreach (var o in outer.Alternatives)
                foreach (var i in inner.Alternatives)
                    list.Add(new CssMedia.Alternative
                    {
                        Never = o.Never || i.Never,
                        MinWidth = Math.Max(o.MinWidth, i.MinWidth),
                        MaxWidth = o.MaxWidth == 0 ? i.MaxWidth : i.MaxWidth == 0 ? o.MaxWidth : Math.Min(o.MaxWidth, i.MaxWidth)
                    });
            return new CssMedia { Alternatives = list.ToArray() };
        }

        // ---- text helpers -----------------------------------------------------

        internal static string StripComments(string s)
        {
            int c = s.IndexOf("/*", StringComparison.Ordinal);
            if (c < 0)
                return s;
            var sb = new StringBuilder(s.Length);
            int p = 0;
            while (c >= 0)
            {
                sb.Append(s, p, c - p);
                int e = s.IndexOf("*/", c + 2, StringComparison.Ordinal);
                if (e < 0) { p = s.Length; break; }
                p = e + 2;
                c = s.IndexOf("/*", p, StringComparison.Ordinal);
            }
            if (p < s.Length)
                sb.Append(s, p, s.Length - p);
            return sb.ToString();
        }

        private static void SkipSpace(string s, ref int p)
        {
            while (p < s.Length && (char.IsWhiteSpace(s[p]) || s[p] == ';')) p++;
            // "<!--" and "-->" are allowed around style sheets in HTML.
            if (p + 4 <= s.Length && string.CompareOrdinal(s, p, "<!--", 0, 4) == 0) { p += 4; SkipSpace(s, ref p); }
            else if (p + 3 <= s.Length && string.CompareOrdinal(s, p, "-->", 0, 3) == 0) { p += 3; SkipSpace(s, ref p); }
        }

        /// <summary>Index of the first <paramref name="a"/> or <paramref name="b"/> outside strings and brackets.</summary>
        private static int IndexOfTopLevel(string s, int from, char a, char b)
        {
            int depth = 0;
            for (int i = from; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"' || c == '\'') { i = SkipString(s, i); continue; }
                if (c == '\\') { i++; continue; }
                if (c == '(' || c == '[') depth++;
                else if ((c == ')' || c == ']') && depth > 0) depth--;
                else if (depth == 0 && (c == a || c == b)) return i;
            }
            return -1;
        }

        /// <summary>Index just after the '}' that closes a block whose content starts at <paramref name="from"/>.</summary>
        private static int MatchingBrace(string s, int from)
        {
            int depth = 1;
            for (int i = from; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"' || c == '\'') { i = SkipString(s, i); continue; }
                if (c == '\\') { i++; continue; }
                if (c == '{') depth++;
                else if (c == '}' && --depth == 0) return i + 1;
            }
            return s.Length;
        }

        private static int SkipString(string s, int i)
        {
            char q = s[i];
            for (int j = i + 1; j < s.Length; j++)
            {
                if (s[j] == '\\') { j++; continue; }
                if (s[j] == q || s[j] == '\n') return j;
            }
            return s.Length - 1;
        }

        /// <summary>Splits on <paramref name="sep"/> outside strings, parentheses and brackets.</summary>
        internal static List<string> SplitTopLevel(string s, char sep)
        {
            var parts = new List<string>();
            int depth = 0, start = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"' || c == '\'') { i = SkipString(s, i); continue; }
                if (c == '\\') { i++; continue; }
                if (c == '(' || c == '[') depth++;
                else if ((c == ')' || c == ']') && depth > 0) depth--;
                else if (c == sep && depth == 0)
                {
                    parts.Add(s.Substring(start, i - start));
                    start = i + 1;
                }
            }
            if (start < s.Length)
                parts.Add(s.Substring(start));
            return parts;
        }
    }

    /// <summary>Selector parsing (CSS level 3 subset; sibling combinators and pseudo-elements never match).</summary>
    public static class CssSelectorParser
    {
        public static CssSelector Parse(string text)
        {
            text = text.Trim();
            if (text.Length == 0 || text.Length > 512)
                return null;
            var parts = new List<CssCompound>();
            var combinators = new List<char>();
            int p = 0;
            int a = 0, b = 0, c = 0;
            char pending = '\0';
            while (p < text.Length)
            {
                char ch = text[p];
                if (char.IsWhiteSpace(ch))
                {
                    if (parts.Count > 0 && pending == '\0') pending = ' ';
                    p++;
                    continue;
                }
                if (ch == '>' || ch == '+' || ch == '~')
                {
                    if (ch != '>') return null;      // siblings: not supported
                    if (parts.Count == 0) return null;
                    pending = '>';
                    p++;
                    continue;
                }
                CssCompound compound = ParseCompound(text, ref p, ref a, ref b, ref c);
                if (compound == null)
                    return null;
                if (parts.Count > 0)
                    combinators.Add(pending == '\0' ? ' ' : pending);
                parts.Add(compound);
                pending = '\0';
            }
            if (parts.Count == 0 || pending != '\0')
                return null;
            parts.Reverse();
            combinators.Reverse();
            var keys = new List<string>();
            for (int i = 1; i < parts.Count; i++)
            {
                // Every id, class and tag an ancestor part names must be somewhere above the subject.
                CssCompound part = parts[i];
                if (part.Id != null && !keys.Contains("#" + part.Id)) keys.Add("#" + part.Id);
                if (part.Classes != null)
                    foreach (string cl in part.Classes)
                        if (!keys.Contains("." + cl)) keys.Add("." + cl);
                if (part.Tag != null && !keys.Contains(part.Tag)) keys.Add(part.Tag);
            }
            return new CssSelector
            {
                Parts = parts.ToArray(),
                Combinators = combinators.ToArray(),
                Specificity = Math.Min(a, 255) * 65536 + Math.Min(b, 255) * 256 + Math.Min(c, 255),
                AncestorKeys = keys.Count > 0 ? keys.ToArray() : null
            };
        }

        private static CssCompound ParseCompound(string s, ref int p, ref int a, ref int b, ref int c)
        {
            var cmp = new CssCompound();
            List<string> classes = null;
            List<CssAttributeTest> attrs = null;
            bool any = false;
            while (p < s.Length)
            {
                char ch = s[p];
                if (ch == '*') { p++; any = true; continue; }
                if (IsNameChar(ch) && !any && cmp.Tag == null && cmp.Id == null && classes == null && attrs == null)
                {
                    cmp.Tag = ReadName(s, ref p).ToLowerInvariant();
                    c++;
                    any = true;
                    continue;
                }
                if (ch == '#')
                {
                    p++;
                    string id = ReadName(s, ref p);
                    if (id.Length == 0) return null;
                    if (cmp.Id != null && cmp.Id != id) return null;
                    cmp.Id = id;
                    a++;
                    any = true;
                    continue;
                }
                if (ch == '.')
                {
                    p++;
                    string cls = ReadName(s, ref p);
                    if (cls.Length == 0) return null;
                    (classes ??= new List<string>()).Add(cls);
                    b++;
                    any = true;
                    continue;
                }
                if (ch == '[')
                {
                    int e = s.IndexOf(']', p);
                    if (e < 0) return null;
                    CssAttributeTest t = ParseAttribute(s.Substring(p + 1, e - p - 1));
                    if (t == null) return null;
                    (attrs ??= new List<CssAttributeTest>()).Add(t);
                    p = e + 1;
                    b++;
                    any = true;
                    continue;
                }
                if (ch == ':')
                {
                    if (p + 1 < s.Length && s[p + 1] == ':') return null; // ::before, ::after ...
                    p++;
                    string name = ReadName(s, ref p).ToLowerInvariant();
                    string arg = null;
                    if (p < s.Length && s[p] == '(')
                    {
                        int depth = 1, q = p + 1;
                        while (q < s.Length && depth > 0) { if (s[q] == '(') depth++; else if (s[q] == ')') depth--; q++; }
                        arg = s.Substring(p + 1, Math.Max(0, q - p - 2));
                        p = q;
                    }
                    switch (name)
                    {
                        case "first-child": cmp.FirstChild = true; b++; break;
                        case "last-child": cmp.LastChild = true; b++; break;
                        case "only-child": cmp.FirstChild = cmp.LastChild = true; b++; break;
                        case "root": cmp.Root = true; b++; break;
                        case "link": case "any-link": cmp.Link = true; b++; break;
                        case "empty": cmp.Empty = true; b++; break;
                        case "not":
                        {
                            var nots = new List<CssCompound>();
                            foreach (string alt in CssStyleSheet.SplitTopLevel(arg ?? string.Empty, ','))
                            {
                                int q = 0, x = 0, y = 0, z = 0;
                                string t = alt.Trim();
                                CssCompound inner = ParseCompound(t, ref q, ref x, ref y, ref z);
                                if (inner == null || q != t.Length) return null; // complex :not() is not supported
                                nots.Add(inner);
                                a += x; b += y; c += z;
                            }
                            if (cmp.Not != null) nots.AddRange(cmp.Not);
                            cmp.Not = nots.ToArray();
                            break;
                        }
                        // States a page without JavaScript or input never has.
                        default:
                            return null;
                    }
                    any = true;
                    continue;
                }
                break;
            }
            if (!any)
                return null;
            cmp.Classes = classes?.ToArray();
            cmp.Attributes = attrs?.ToArray();
            return cmp;
        }

        private static CssAttributeTest ParseAttribute(string inner)
        {
            inner = inner.Trim();
            int op = inner.IndexOfAny(new[] { '=', '~', '^', '$', '*', '|' });
            if (op < 0)
                return new CssAttributeTest { Name = inner.ToLowerInvariant() };
            char kind = inner[op];
            int eq = kind == '=' ? op : op + 1;
            if (eq >= inner.Length || inner[eq] != '=')
                return null;
            string name = inner.Substring(0, op).Trim().ToLowerInvariant();
            string value = inner.Substring(eq + 1).Trim();
            if (value.EndsWith(" i", StringComparison.OrdinalIgnoreCase) || value.EndsWith(" s", StringComparison.OrdinalIgnoreCase))
                value = value.Substring(0, value.Length - 2).Trim();
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[value.Length - 1] == value[0])
                value = value.Substring(1, value.Length - 2);
            return name.Length == 0 ? null : new CssAttributeTest { Name = name, Op = kind, Value = value };
        }

        private static bool IsNameChar(char ch) => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch > 127 || ch == '\\';

        private static string ReadName(string s, ref int p)
        {
            int start = p;
            bool escaped = false;
            while (p < s.Length && IsNameChar(s[p]))
            {
                if (s[p] == '\\') { escaped = true; p += 2; continue; }
                p++;
            }
            p = Math.Min(p, s.Length);
            string name = s.Substring(start, p - start);
            if (!escaped)
                return name;
            var sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                if (name[i] == '\\' && i + 1 < name.Length) { sb.Append(name[i + 1]); i++; }
                else sb.Append(name[i]);
            }
            return sb.ToString();
        }
    }

    /// <summary>Colour and length values.</summary>
    public static class CssValues
    {
        public const uint Transparent = 0;

        /// <summary>Parses a colour to 0xAARRGGBB; false for keywords handled by the caller (inherit, currentcolor) or unknown values.</summary>
        public static bool Color(string v, out uint argb)
        {
            argb = 0;
            if (string.IsNullOrEmpty(v))
                return false;
            v = v.Trim().ToLowerInvariant();
            // light-dark(a, b): pages are drawn in their light scheme.
            if (v.StartsWith("light-dark(", StringComparison.Ordinal) && v.EndsWith(")"))
            {
                List<string> both = CssStyleSheet.SplitTopLevel(v.Substring(11, v.Length - 12), ',');
                return both.Count == 2 && Color(both[0], out argb);
            }
            if (v[0] == '#')
            {
                string h = v.Substring(1);
                uint x;
                switch (h.Length)
                {
                    case 3: case 4:
                        if (!Hex(h, out x)) return false;
                        uint r3 = (x >> (h.Length == 4 ? 12 : 8)) & 0xF, g3 = (x >> (h.Length == 4 ? 8 : 4)) & 0xF, b3 = (x >> (h.Length == 4 ? 4 : 0)) & 0xF;
                        uint a3 = h.Length == 4 ? (x & 0xF) * 17 : 255;
                        argb = (a3 << 24) | (r3 * 17 << 16) | (g3 * 17 << 8) | b3 * 17;
                        return true;
                    case 6:
                        if (!Hex(h, out x)) return false;
                        argb = 0xFF000000 | x;
                        return true;
                    case 8:
                        if (!Hex(h, out x)) return false;
                        argb = (x & 0xFF) << 24 | x >> 8;
                        return true;
                    default:
                        return false;
                }
            }
            if (v.StartsWith("rgb", StringComparison.Ordinal) || v.StartsWith("hsl", StringComparison.Ordinal))
            {
                int open = v.IndexOf('('), close = v.LastIndexOf(')');
                if (open < 0 || close < open) return false;
                string[] parts = v.Substring(open + 1, close - open - 1).Replace(",", " ").Replace("/", " ")
                    .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) return false;
                float alpha = 1;
                if (parts.Length >= 4 && !Fraction(parts[3], 1, out alpha)) return false;
                uint r, g, b;
                if (v[0] == 'r')
                {
                    if (!Fraction(parts[0], 255, out float fr) || !Fraction(parts[1], 255, out float fg) || !Fraction(parts[2], 255, out float fb))
                        return false;
                    r = Clamp255(fr); g = Clamp255(fg); b = Clamp255(fb);
                }
                else
                {
                    if (!Number(parts[0].Replace("deg", string.Empty), out float hue) ||
                        !Fraction(parts[1], 1, out float sat) || !Fraction(parts[2], 1, out float lig))
                        return false;
                    Hsl(hue, sat, lig, out r, out g, out b);
                }
                argb = (Clamp255(alpha * 255) << 24) | (r << 16) | (g << 8) | b;
                return true;
            }
            if (v == "transparent") { argb = 0; return true; }
            return Named(v, out argb);
        }

        private static bool Fraction(string s, float scale, out float value)
        {
            if (s.EndsWith("%", StringComparison.Ordinal))
            {
                bool ok = Number(s.Substring(0, s.Length - 1), out float pct);
                value = pct / 100f * scale;
                return ok;
            }
            return Number(s, out value);
        }

        private static uint Clamp255(float f) => (uint)Math.Max(0, Math.Min(255, (int)(f + 0.5f)));

        private static void Hsl(float h, float s, float l, out uint r, out uint g, out uint b)
        {
            h = ((h % 360) + 360) % 360 / 360f;
            s = Math.Max(0, Math.Min(1, s)); l = Math.Max(0, Math.Min(1, l));
            float q = l < 0.5f ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
            r = Clamp255(Hue(p, q, h + 1f / 3) * 255); g = Clamp255(Hue(p, q, h) * 255); b = Clamp255(Hue(p, q, h - 1f / 3) * 255);
        }

        private static float Hue(float p, float q, float t)
        {
            if (t < 0) t += 1; if (t > 1) t -= 1;
            if (t < 1f / 6) return p + (q - p) * 6 * t;
            if (t < 0.5f) return q;
            if (t < 2f / 3) return p + (q - p) * (2f / 3 - t) * 6;
            return p;
        }

        private static bool Hex(string h, out uint x)
        {
            x = 0;
            foreach (char ch in h)
            {
                int d = ch >= '0' && ch <= '9' ? ch - '0' : ch >= 'a' && ch <= 'f' ? ch - 'a' + 10 : -1;
                if (d < 0) return false;
                x = x << 4 | (uint)d;
            }
            return true;
        }

        private static readonly Dictionary<string, uint> Names = new Dictionary<string, uint>(StringComparer.Ordinal)
        {
            { "black", 0x000000 }, { "white", 0xFFFFFF }, { "red", 0xFF0000 }, { "green", 0x008000 }, { "blue", 0x0000FF },
            { "gray", 0x808080 }, { "grey", 0x808080 }, { "silver", 0xC0C0C0 }, { "maroon", 0x800000 }, { "navy", 0x000080 },
            { "purple", 0x800080 }, { "teal", 0x008080 }, { "olive", 0x808000 }, { "orange", 0xFFA500 }, { "yellow", 0xFFFF00 },
            { "lime", 0x00FF00 }, { "aqua", 0x00FFFF }, { "cyan", 0x00FFFF }, { "fuchsia", 0xFF00FF }, { "magenta", 0xFF00FF },
            { "darkgray", 0xA9A9A9 }, { "darkgrey", 0xA9A9A9 }, { "lightgray", 0xD3D3D3 }, { "lightgrey", 0xD3D3D3 },
            { "dimgray", 0x696969 }, { "whitesmoke", 0xF5F5F5 }, { "gainsboro", 0xDCDCDC }, { "darkred", 0x8B0000 },
            { "darkblue", 0x00008B }, { "darkgreen", 0x006400 }, { "lightblue", 0xADD8E6 }, { "lightyellow", 0xFFFFE0 },
            { "beige", 0xF5F5DC }, { "ivory", 0xFFFFF0 }, { "linen", 0xFAF0E6 }, { "brown", 0xA52A2A }, { "pink", 0xFFC0CB },
            { "gold", 0xFFD700 }, { "crimson", 0xDC143C }, { "tomato", 0xFF6347 }, { "coral", 0xFF7F50 }, { "salmon", 0xFA8072 },
            { "steelblue", 0x4682B4 }, { "royalblue", 0x4169E1 }, { "dodgerblue", 0x1E90FF }, { "skyblue", 0x87CEEB },
            { "slategray", 0x708090 }, { "darkslategray", 0x2F4F4F }, { "aliceblue", 0xF0F8FF }, { "honeydew", 0xF0FFF0 },
            { "mintcream", 0xF5FFFA }, { "ghostwhite", 0xF8F8FF }, { "snow", 0xFFFAFA }, { "seashell", 0xFFF5EE },
            { "lavender", 0xE6E6FA }, { "indigo", 0x4B0082 }, { "violet", 0xEE82EE }, { "orchid", 0xDA70D6 },
            { "darkorange", 0xFF8C00 }, { "firebrick", 0xB22222 }, { "forestgreen", 0x228B22 }, { "seagreen", 0x2E8B57 },
            { "khaki", 0xF0E68C }, { "wheat", 0xF5DEB3 }, { "tan", 0xD2B48C }, { "chocolate", 0xD2691E }, { "sienna", 0xA0522D },
            { "midnightblue", 0x191970 }, { "cornflowerblue", 0x6495ED }, { "lightgreen", 0x90EE90 }, { "palegreen", 0x98FB98 },
            { "lightcyan", 0xE0FFFF }, { "lightpink", 0xFFB6C1 }, { "mistyrose", 0xFFE4E1 }, { "papayawhip", 0xFFEFD5 },
            { "lemonchiffon", 0xFFFACD }, { "cornsilk", 0xFFF8DC }, { "floralwhite", 0xFFFAF0 }, { "oldlace", 0xFDF5E6 },
            { "antiquewhite", 0xFAEBD7 }, { "blanchedalmond", 0xFFEBCD }, { "bisque", 0xFFE4C4 }, { "moccasin", 0xFFE4B5 },
            { "rebeccapurple", 0x663399 }, { "darkviolet", 0x9400D3 }, { "lightslategray", 0x778899 }, { "lightsteelblue", 0xB0C4DE },
            { "powderblue", 0xB0E0E6 }, { "darkcyan", 0x008B8B }, { "cadetblue", 0x5F9EA0 }, { "darkgoldenrod", 0xB8860B },
            { "goldenrod", 0xDAA520 }, { "darkkhaki", 0xBDB76B }, { "olivedrab", 0x6B8E23 }, { "yellowgreen", 0x9ACD32 },
            { "limegreen", 0x32CD32 }, { "mediumseagreen", 0x3CB371 }, { "lightseagreen", 0x20B2AA }, { "turquoise", 0x40E0D0 },
            { "deepskyblue", 0x00BFFF }, { "mediumblue", 0x0000CD }, { "darkslateblue", 0x483D8B }, { "slateblue", 0x6A5ACD },
            { "hotpink", 0xFF69B4 }, { "deeppink", 0xFF1493 }, { "orangered", 0xFF4500 }, { "indianred", 0xCD5C5C }
        };

        private static bool Named(string v, out uint argb)
        {
            if (Names.TryGetValue(v, out uint rgb)) { argb = 0xFF000000 | rgb; return true; }
            argb = 0;
            return false;
        }

        public static bool Number(string s, out float value)
        {
            value = 0;
            s = s.Trim();
            if (s.Length == 0) return false;
            int i = 0;
            bool neg = false;
            if (s[0] == '-' || s[0] == '+') { neg = s[0] == '-'; i = 1; }
            double whole = 0, frac = 0, scale = 1;
            bool digits = false, dot = false;
            for (; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= '0' && c <= '9')
                {
                    digits = true;
                    if (dot) { scale /= 10; frac += (c - '0') * scale; }
                    else whole = whole * 10 + (c - '0');
                }
                else if (c == '.' && !dot) dot = true;
                else return false;
            }
            if (!digits) return false;
            value = (float)((whole + frac) * (neg ? -1 : 1));
            return true;
        }

        /// <summary>
        /// A length in px, or <paramref name="fallback"/>: px, em (of <paramref name="fontPx"/>), rem (of
        /// <paramref name="rootPx"/>), pt, %, and unit-less zero. Percentages need a basis and return the fallback.
        /// </summary>
        public static int LengthPx(string v, float fontPx, float rootPx, int fallback)
        {
            return LengthPx(v, fontPx, rootPx, -1, fallback);
        }

        public static int LengthPx(string v, float fontPx, float rootPx, int percentBasis, int fallback)
        {
            if (string.IsNullOrEmpty(v)) return fallback;
            v = v.Trim().ToLowerInvariant();
            if (v == "0") return 0;
            int u = v.Length;
            while (u > 0 && (char.IsLetter(v[u - 1]) || v[u - 1] == '%')) u--;
            if (!Number(v.Substring(0, u), out float n)) return fallback;
            switch (v.Substring(u))
            {
                case "px": return (int)Math.Round(n);
                case "em": return (int)Math.Round(n * fontPx);
                case "rem": return (int)Math.Round(n * rootPx);
                case "pt": return (int)Math.Round(n * 4 / 3);
                case "ex": case "ch": return (int)Math.Round(n * fontPx / 2);
                case "%": return percentBasis >= 0 ? (int)Math.Round(n * percentBasis / 100) : fallback;
                case "": return n == 0 ? 0 : fallback;
                default: return fallback;
            }
        }

        /// <summary>WCAG relative luminance of an RGB colour, 0..1.</summary>
        public static double Luminance(uint argb)
        {
            double r = Channel((argb >> 16) & 0xFF), g = Channel((argb >> 8) & 0xFF), b = Channel(argb & 0xFF);
            return 0.2126 * r + 0.7152 * g + 0.0722 * b;
        }

        private static double Channel(uint c)
        {
            double s = c / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        public static double Contrast(uint a, uint b)
        {
            double la = Luminance(a) + 0.05, lb = Luminance(b) + 0.05;
            return la > lb ? la / lb : lb / la;
        }

        /// <summary>Paints a colour with alpha over an opaque background.</summary>
        public static uint Over(uint color, uint background)
        {
            uint a = color >> 24;
            if (a >= 255) return color;
            if (a == 0) return background;
            uint Mix(int shift) => ((((color >> shift) & 0xFF) * a + ((background >> shift) & 0xFF) * (255 - a)) / 255) & 0xFF;
            return 0xFF000000 | Mix(16) << 16 | Mix(8) << 8 | Mix(0);
        }
    }

    public enum CssDisplay : byte { Default, None, Inline, Block }
    public enum CssAlign : byte { Default, Left, Center, Right }
    public enum CssDecoration : byte { Default, None, Underline }
    public enum CssFloat : byte { None, Left, Right }

    /// <summary>The computed values the layout uses for one element.</summary>
    public sealed class CssComputed
    {
        // Inherited
        public uint Color;              // 0 = not set by the page
        public float FontPx = 16;
        public bool FontSet;            // a page rule set the size (else the tag decides)
        public int Weight;              // 0 = not set, else 100..900
        public bool Mono;
        public CssAlign Align;
        public bool Pre;
        public bool ListNone;
        public bool Invisible;
        public Dictionary<string, string> Vars;

        // Not inherited
        public CssDisplay Display;
        public uint Background;         // 0 = transparent
        public int MarginTop = -1, MarginBottom = -1;   // -1 = not set
        public int Indent;              // margin-left + padding-left, px
        public int PadTop, PadBottom, PadRight;
        public int Width = -1;          // px of the content box, -1 = auto
        public bool CenterBox;          // margin-left/right: auto
        public CssDecoration Decoration;
        public bool OffScreen;          // positioned away or clipped: text for screen readers only
        public CssFloat Float;
        public bool Flex;               // display:flex or inline-flex
        public bool FlexColumn;         // flex-direction: column
        public bool Grid;               // display:grid (inline-grid is laid out inline)
        public CssFlexData Fx;          // flex/grid container and item properties (null: all defaults)
        public bool Clear;              // clear: left, right or both: start below floats

        public CssComputed InheritFrom()
        {
            return new CssComputed
            {
                Color = Color, FontPx = FontPx, FontSet = FontSet, Weight = Weight, Mono = Mono, Align = Align,
                Pre = Pre, ListNone = ListNone, Invisible = Invisible, Vars = Vars
            };
        }
    }

    /// <summary>
    /// The style sheets of one page, indexed by the key of each selector's subject
    /// (id, else first class, else tag) so an element is tested only against rules
    /// that can match it.
    /// </summary>
    public sealed class CssCascade
    {
        private readonly Dictionary<string, List<CssRule>> _byId = new Dictionary<string, List<CssRule>>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<CssRule>> _byClass = new Dictionary<string, List<CssRule>>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<CssRule>> _byTag = new Dictionary<string, List<CssRule>>(StringComparer.Ordinal);
        private readonly List<CssRule> _universal = new List<CssRule>();
        private readonly List<CssRule> _candidates = new List<CssRule>(64);
        private readonly List<CssDeclaration> _normal = new List<CssDeclaration>(64);
        private readonly List<CssDeclaration> _important = new List<CssDeclaration>(8);
        private readonly int _width;
        // Ancestor filter: how many of the current element's ancestors carry each key
        // ("#id", ".class", tag). Active once the walker calls Push for the root.
        private readonly Dictionary<string, int> _ancestors = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly List<string[]> _pushed = new List<string[]>();
        private bool _filter;

        public int RuleCount { get; private set; }

        /// <summary>
        /// The walker enters an element (after computing its style, before its children).
        /// With Push and Pop around every element from the root down, selectors whose
        /// ancestor parts cannot match are rejected without walking up the tree.
        /// </summary>
        public void Push(HtmlNode n)
        {
            string[] keys = KeysOf(n);
            foreach (string k in keys)
                _ancestors[k] = _ancestors.TryGetValue(k, out int c) ? c + 1 : 1;
            _pushed.Add(keys);
            _filter = true;
        }

        public void Pop()
        {
            if (_pushed.Count == 0)
                return;
            string[] keys = _pushed[_pushed.Count - 1];
            _pushed.RemoveAt(_pushed.Count - 1);
            foreach (string k in keys)
            {
                int c = _ancestors[k] - 1;
                if (c == 0) _ancestors.Remove(k); else _ancestors[k] = c;
            }
            if (_pushed.Count == 0)
                _filter = false;
        }

        /// <summary>The element's filter keys: its tag, "#id" and ".class" for each class (cached for the last element).</summary>
        private string[] KeysOf(HtmlNode n)
        {
            if (n.CssKeys != null)
                return n.CssKeys;
            var list = new List<string>(4) { n.Tag };
            string id = n.GetAttribute("id");
            if (!string.IsNullOrEmpty(id)) list.Add("#" + id);
            string cls = n.GetAttribute("class");
            if (cls != null)
            {
                int start = -1;
                for (int i = 0; i <= cls.Length; i++)
                {
                    bool sp = i == cls.Length || cls[i] == ' ' || cls[i] == '\t' || cls[i] == '\n' || cls[i] == '\r';
                    if (!sp) { if (start < 0) start = i; continue; }
                    if (start >= 0) { list.Add("." + cls.Substring(start, i - start)); start = -1; }
                }
            }
            n.CssKeys = list.ToArray();
            return n.CssKeys;
        }

        public CssCascade(IList<CssStyleSheet> sheets, int viewportWidth)
        {
            _width = viewportWidth;
            int order = 0;
            foreach (CssStyleSheet sheet in sheets)
            {
                foreach (CssRule r in sheet.Rules)
                {
                    if (r.Media != null && !r.Media.Matches(viewportWidth))
                        continue;
                    // Rules are shared by cached sheets: index a copy with this page's order.
                    var rule = new CssRule { Selector = r.Selector, Declarations = r.Declarations, Order = order++ };
                    CssCompound subject = rule.Selector.Parts[0];
                    if (subject.Id != null) Add(_byId, subject.Id, rule);
                    else if (subject.Classes != null) Add(_byClass, "." + subject.Classes[0], rule);  // keyed like KeysOf
                    else if (subject.Tag != null) Add(_byTag, subject.Tag, rule);
                    else _universal.Add(rule);
                    RuleCount++;
                }
            }
        }

        private static void Add(Dictionary<string, List<CssRule>> map, string key, CssRule rule)
        {
            if (!map.TryGetValue(key, out List<CssRule> list))
                map[key] = list = new List<CssRule>();
            list.Add(rule);
        }

        /// <summary>Computes an element's style from its parent's.</summary>
        public CssComputed Compute(HtmlNode n, CssComputed parent, bool isRoot)
        {
            CssComputed s = parent.InheritFrom();
            UserAgentDefaults(n, s, parent);
            _candidates.Clear();
            string id = n.GetAttribute("id");
            if (id != null && _byId.TryGetValue(id, out List<CssRule> l)) _candidates.AddRange(l);
            foreach (string key in KeysOf(n))
            {
                if (key[0] == '.' && _byClass.TryGetValue(key, out l))
                    AddUnique(l);
            }
            if (_byTag.TryGetValue(n.Tag, out l)) _candidates.AddRange(l);
            _candidates.AddRange(_universal);

            _normal.Clear();
            _important.Clear();
            if (_candidates.Count > 0)
            {
                // Match first, then sort only the few rules that matched.
                int matched = 0;
                for (int i = 0; i < _candidates.Count; i++)
                {
                    CssRule r = _candidates[i];
                    if (_filter && r.Selector.AncestorKeys != null && !AncestorsMayMatch(r.Selector.AncestorKeys))
                        continue;
                    if (Matches(r.Selector, n, isRoot))
                        _candidates[matched++] = r;
                }
                _candidates.RemoveRange(matched, _candidates.Count - matched);
                SortCandidates();
                foreach (CssRule r in _candidates)
                    foreach (CssDeclaration d in r.Declarations)
                        (d.Important ? _important : _normal).Add(d);
            }
            string inline = n.GetAttribute("style");
            CssDeclaration[] inlineDecls = string.IsNullOrEmpty(inline) ? null : CssStyleSheet.ParseDeclarations(inline);
            if (inlineDecls != null)
                foreach (CssDeclaration d in inlineDecls)
                    (d.Important ? _important : _normal).Add(d);

            // Custom properties first: other declarations of this element may use them.
            bool ownVars = false;
            ApplyVars(s, _normal, ref ownVars);
            ApplyVars(s, _important, ref ownVars);
            Dictionary<string, string> props = null;
            _box.Clear();
            foreach (CssDeclaration d in _normal) Apply(s, parent, d, ref props);
            foreach (CssDeclaration d in _important) Apply(s, parent, d, ref props);
            FinishBox(s, props, parent);
            return s;
        }

        // A rule is indexed under its subject's first class only, so it is added once.
        private void AddUnique(List<CssRule> rules) => _candidates.AddRange(rules);

        private void SortCandidates()
        {
            // Insertion sort by (specificity, order): candidate lists are short and mostly sorted.
            for (int i = 1; i < _candidates.Count; i++)
            {
                CssRule r = _candidates[i];
                int j = i - 1;
                while (j >= 0 && Before(r, _candidates[j]))
                {
                    _candidates[j + 1] = _candidates[j];
                    j--;
                }
                _candidates[j + 1] = r;
            }
        }

        private bool AncestorsMayMatch(string[] keys)
        {
            foreach (string k in keys)
                if (!_ancestors.ContainsKey(k))
                    return false;
            return true;
        }

        private static bool Before(CssRule a, CssRule b)
            => a.Selector.Specificity != b.Selector.Specificity ? a.Selector.Specificity < b.Selector.Specificity : a.Order < b.Order;

        /// <summary>The browser's own style sheet, for what the page does not set.</summary>
        private static void UserAgentDefaults(HtmlNode n, CssComputed s, CssComputed parent)
        {
            // Presentational attributes count as the page's lowest-priority styles.
            string attr = n.GetAttribute("bgcolor");
            if (attr != null && LegacyColor(attr, out uint c)) s.Background = c;
            attr = n.Tag == "font" ? n.GetAttribute("color") : n.Tag == "body" ? n.GetAttribute("text") : null;
            if (attr != null && LegacyColor(attr, out c)) s.Color = c;
            attr = n.GetAttribute("align");
            if (attr != null && (n.Tag == "img" || n.Tag == "table"))
            {
                string a = attr.Trim().ToLowerInvariant();
                if (a == "right") s.Float = CssFloat.Right;
                else if (a == "left") s.Float = CssFloat.Left;
            }
            else if (attr != null && n.Tag != "input")
            {
                switch (attr.Trim().ToLowerInvariant())
                {
                    case "center": case "middle": s.Align = CssAlign.Center; break;
                    case "right": s.Align = CssAlign.Right; break;
                    case "left": s.Align = CssAlign.Left; break;
                }
            }

            switch (n.Tag)
            {
                case "h1": s.FontPx = parent.FontPx * 2f; s.Weight = 700; break;
                case "h2": s.FontPx = parent.FontPx * 1.5f; s.Weight = 700; break;
                case "h3": s.FontPx = parent.FontPx * 1.17f; s.Weight = 700; break;
                case "h4": s.Weight = 700; break;
                case "h5": s.FontPx = parent.FontPx * 0.83f; s.Weight = 700; break;
                case "h6": s.FontPx = parent.FontPx * 0.67f; s.Weight = 700; break;
                case "small": case "sub": case "sup": s.FontPx = parent.FontPx * 0.83f; break;
                case "big": s.FontPx = parent.FontPx * 1.2f; break;
                case "b": case "strong": s.Weight = 700; break;
                case "th": s.Weight = 700; s.Align = CssAlign.Center; break;
                case "center": s.Align = CssAlign.Center; break;
                // Tables start left-aligned (as in browsers' quirks mode, which pages using <center> rely on).
                case "table": s.Align = CssAlign.Left; break;
                case "code": case "pre": case "kbd": case "samp": case "tt": case "listing": case "xmp": s.Mono = true; break;
                case "a":
                    // Links do not inherit the text colour: the renderer's link colour, unless a rule sets one.
                    if (n.GetAttribute("href") != null) s.Color = 0;
                    break;
            }
        }

        /// <summary>An HTML colour attribute: a CSS colour, or hex digits without '#' ("ff6600").</summary>
        private static bool LegacyColor(string v, out uint argb)
        {
            v = v.Trim();
            if (CssValues.Color(v, out argb))
                return true;
            return v.Length == 6 && CssValues.Color("#" + v, out argb);
        }

        // ---- selector matching ------------------------------------------------

        private static bool Matches(CssSelector sel, HtmlNode n, bool isRoot)
        {
            if (!MatchCompound(sel.Parts[0], n, isRoot))
                return false;
            return MatchFrom(sel, 1, n);
        }

        private static bool MatchFrom(CssSelector sel, int part, HtmlNode n)
        {
            if (part >= sel.Parts.Length)
                return true;
            char comb = sel.Combinators[part - 1];
            HtmlNode p = n.Parent;
            if (comb == '>')
                return p != null && p.Tag != null && MatchCompound(sel.Parts[part], p, p.Parent == null || p.Parent.Tag == null) && MatchFrom(sel, part + 1, p);
            for (; p != null && p.Tag != null; p = p.Parent)
            {
                if (MatchCompound(sel.Parts[part], p, p.Parent == null || p.Parent.Tag == null) && MatchFrom(sel, part + 1, p))
                    return true;
            }
            return false;
        }

        private static bool MatchCompound(CssCompound c, HtmlNode n, bool isRoot)
        {
            if (n.Tag == null) return false;
            if (c.Tag != null && c.Tag != n.Tag) return false;
            if (c.Id != null && n.GetAttribute("id") != c.Id) return false;
            if (c.Classes != null)
            {
                string cls = n.GetAttribute("class");
                if (cls == null) return false;
                foreach (string want in c.Classes)
                    if (!HasWord(cls, want)) return false;
            }
            if (c.Attributes != null)
            {
                foreach (CssAttributeTest t in c.Attributes)
                    if (!MatchAttribute(t, n.GetAttribute(t.Name))) return false;
            }
            if (c.Root && !(n.Tag == "html" || isRoot)) return false;
            if (c.Link && !(n.Tag == "a" && n.GetAttribute("href") != null)) return false;
            if (c.FirstChild || c.LastChild)
            {
                HtmlNode p = n.Parent;
                if (p == null) return false;
                if (c.FirstChild && FirstElement(p, true) != n) return false;
                if (c.LastChild && FirstElement(p, false) != n) return false;
            }
            if (c.Empty && n.Children != null && n.Children.Count > 0) return false;
            if (c.Not != null)
            {
                foreach (CssCompound x in c.Not)
                    if (MatchCompound(x, n, isRoot)) return false;
            }
            return true;
        }

        private static HtmlNode FirstElement(HtmlNode parent, bool fromStart)
        {
            List<HtmlNode> kids = parent.Children;
            if (fromStart)
            {
                for (int i = 0; i < kids.Count; i++) if (!kids[i].IsText) return kids[i];
            }
            else
            {
                for (int i = kids.Count - 1; i >= 0; i--) if (!kids[i].IsText) return kids[i];
            }
            return null;
        }

        private static bool MatchAttribute(CssAttributeTest t, string v)
        {
            if (v == null) return false;
            switch (t.Op)
            {
                case '\0': return true;
                case '=': return v == t.Value;
                case '~': return HasWord(v, t.Value);
                case '^': return t.Value.Length > 0 && v.StartsWith(t.Value, StringComparison.Ordinal);
                case '$': return t.Value.Length > 0 && v.EndsWith(t.Value, StringComparison.Ordinal);
                case '*': return t.Value.Length > 0 && v.IndexOf(t.Value, StringComparison.Ordinal) >= 0;
                case '|': return v == t.Value || v.StartsWith(t.Value + "-", StringComparison.Ordinal);
                default: return false;
            }
        }

        internal static bool HasWord(string list, string word)
        {
            int i = 0;
            while ((i = list.IndexOf(word, i, StringComparison.Ordinal)) >= 0)
            {
                bool startOk = i == 0 || char.IsWhiteSpace(list[i - 1]);
                int e = i + word.Length;
                bool endOk = e == list.Length || char.IsWhiteSpace(list[e]);
                if (startOk && endOk) return true;
                i = e;
            }
            return false;
        }

        // ---- values -----------------------------------------------------------

        private static void ApplyVars(CssComputed s, List<CssDeclaration> decls, ref bool owned)
        {
            foreach (CssDeclaration d in decls)
            {
                if (!d.Property.StartsWith("--", StringComparison.Ordinal))
                    continue;
                if (!owned)
                {
                    // Copy on write: elements without custom properties share their parent's map.
                    s.Vars = s.Vars == null
                        ? new Dictionary<string, string>(StringComparer.Ordinal)
                        : new Dictionary<string, string>(s.Vars, StringComparer.Ordinal);
                    owned = true;
                }
                s.Vars[d.Property] = d.HasVar ? Resolve(d.Value, s.Vars, 0) : d.Value;
            }
        }

        /// <summary>Replaces var(--name, fallback) references.</summary>
        internal static string Resolve(string value, Dictionary<string, string> vars, int depth)
        {
            int p = value.IndexOf("var(", StringComparison.Ordinal);
            if (p < 0 || depth > 8)
                return value;
            var sb = new StringBuilder(value.Length + 16);
            int from = 0;
            while (p >= 0)
            {
                sb.Append(value, from, p - from);
                int q = p + 4, level = 1;
                while (q < value.Length && level > 0) { if (value[q] == '(') level++; else if (value[q] == ')') level--; q++; }
                string inner = value.Substring(p + 4, Math.Max(0, q - p - 5));
                int comma = inner.IndexOf(',');
                string name = (comma < 0 ? inner : inner.Substring(0, comma)).Trim();
                string replacement = null;
                if (vars != null && vars.TryGetValue(name, out string v))
                    replacement = v;
                else if (comma >= 0)
                    replacement = inner.Substring(comma + 1).Trim();
                if (replacement != null)
                    sb.Append(Resolve(replacement, vars, depth + 1));
                from = q;
                p = value.IndexOf("var(", from, StringComparison.Ordinal);
            }
            sb.Append(value, from, value.Length - from);
            return sb.ToString();
        }

        private readonly Dictionary<string, string> _box = new Dictionary<string, string>(StringComparer.Ordinal);

        private void Apply(CssComputed s, CssComputed parent, CssDeclaration d, ref Dictionary<string, string> box)
        {
            string prop = d.Property;
            if (prop.StartsWith("--", StringComparison.Ordinal))
                return;
            string lv = d.Lower;
            if (d.HasVar)
            {
                if (lv == null || !ReferenceEquals(d.CachedVars, s.Vars))
                {
                    lv = Resolve(d.Value, s.Vars, 0).ToLowerInvariant();
                    d.Lower = lv;
                    d.CachedVars = s.Vars;
                }
            }
            if (lv == "inherit")
            {
                InheritOne(s, parent, prop);
                return;
            }
            switch (prop)
            {
                case "display":
                    switch (lv)
                    {
                        case "none": s.Display = CssDisplay.None; break;
                        case "inline": case "inline-block": case "inline-flex": case "inline-grid": case "contents": case "inline-table":
                            s.Display = CssDisplay.Inline; break;
                        case "block": case "flex": case "grid": case "list-item": case "flow-root": case "table":
                            s.Display = CssDisplay.Block; break;
                        default: s.Display = CssDisplay.Default; break;
                    }
                    s.Flex = lv == "flex" || lv == "inline-flex";
                    s.Grid = lv == "grid";
                    break;
                case "visibility": s.Invisible = lv == "hidden" || lv == "collapse"; break;
                case "float":
                    s.Float = lv == "right" || lv == "inline-end" ? CssFloat.Right : lv == "left" || lv == "inline-start" ? CssFloat.Left : CssFloat.None;
                    break;
                case "flex-direction":
                case "flex-flow":
                    s.FlexColumn = lv.StartsWith("column", StringComparison.Ordinal);
                    (box ??= _box)[prop] = lv;
                    break;
                case "clear": s.Clear = lv == "both" || lv == "left" || lv == "right" || lv == "inline-start" || lv == "inline-end"; break;
                case "opacity": if (CssValues.Number(lv, out float op) && op <= 0.01f) s.Invisible = true; break;
                case "color":
                    if (lv == "currentcolor") break;
                    if (CssValues.Color(lv, out uint c) && (c >> 24) >= 128) s.Color = c | 0xFF000000;
                    break;
                case "background-color":
                case "background":
                    s.Background = BackgroundColor(lv, prop == "background", s.Background);
                    break;
                case "font-weight":
                    if (lv == "bold" || lv == "bolder") s.Weight = 700;
                    else if (lv == "normal" || lv == "lighter") s.Weight = 400;
                    else if (CssValues.Number(lv, out float w)) s.Weight = (int)w;
                    break;
                case "font-size":
                    SetFontSize(s, parent, lv);
                    break;
                case "font-family":
                    s.Mono = lv.Contains("monospace") || lv.Contains("courier") || lv.Contains("consolas") || lv.Contains("menlo");
                    break;
                case "font":
                    ApplyFontShorthand(s, parent, lv);
                    break;
                case "text-align":
                    s.Align = lv == "center" || lv == "-webkit-center" ? CssAlign.Center
                        : lv == "right" || lv == "end" ? CssAlign.Right
                        : lv == "left" || lv == "start" || lv == "justify" ? CssAlign.Left : s.Align;
                    break;
                case "text-decoration":
                case "text-decoration-line":
                    s.Decoration = lv.Contains("underline") ? CssDecoration.Underline : lv.StartsWith("none", StringComparison.Ordinal) ? CssDecoration.None : s.Decoration;
                    break;
                case "white-space":
                    s.Pre = lv == "pre" || lv == "pre-wrap" || lv == "break-spaces";
                    break;
                case "list-style":
                case "list-style-type":
                    s.ListNone = lv == "none" || lv.StartsWith("none ", StringComparison.Ordinal) || lv.EndsWith(" none", StringComparison.Ordinal);
                    break;
                default:
                    // Box and position properties are combined in FinishBox (margin + padding, position + offsets).
                    // Item-only properties matter just inside a flex or grid container (or in one).
                    if (!(parent.Flex || parent.Grid || s.Flex || s.Grid) &&
                        (prop == "min-width" || prop == "min-height" || prop == "max-height" || prop == "padding-right" || prop == "box-sizing"))
                        break;
                    (box ??= _box)[prop] = lv;
                    break;
            }
        }

        private static void InheritOne(CssComputed s, CssComputed parent, string prop)
        {
            switch (prop)
            {
                case "color": s.Color = parent.Color; break;
                case "background-color": case "background": s.Background = parent.Background; break;
                case "font-size": s.FontPx = parent.FontPx; s.FontSet = parent.FontSet; break;
                case "font-weight": s.Weight = parent.Weight; break;
            }
        }

        private static uint BackgroundColor(string v, bool shorthand, uint current)
        {
            if (!shorthand)
                return CssValues.Color(v, out uint c) && (c >> 24) >= 24 ? c : CssValues.Transparent;
            if (v == "none" || v == "transparent") return CssValues.Transparent;
            // The colour of a "background" shorthand is one of its space-separated parts.
            foreach (string part in CssStyleSheet.SplitTopLevel(v, ' '))
            {
                string t = part.Trim();
                if (t.Length == 0 || t.StartsWith("url(", StringComparison.Ordinal) || t.Contains("gradient(")) continue;
                if (CssValues.Color(t, out uint c))
                    return (c >> 24) >= 24 ? c : CssValues.Transparent;
            }
            return CssValues.Transparent;
        }

        private static void SetFontSize(CssComputed s, CssComputed parent, string v)
        {
            float px;
            switch (v)
            {
                case "xx-small": px = 9; break;
                case "x-small": px = 10; break;
                case "small": px = 13; break;
                case "medium": px = 16; break;
                case "large": px = 18; break;
                case "x-large": px = 24; break;
                case "xx-large": px = 32; break;
                case "smaller": px = parent.FontPx / 1.2f; break;
                case "larger": px = parent.FontPx * 1.2f; break;
                default:
                    if (v.EndsWith("%", StringComparison.Ordinal))
                    {
                        if (!CssValues.Number(v.Substring(0, v.Length - 1), out float pct)) return;
                        px = parent.FontPx * pct / 100f;
                    }
                    else
                    {
                        int l = CssValues.LengthPx(v, parent.FontPx, 16, -1);
                        if (l <= 0) return;
                        px = l;
                        if (v.EndsWith("em", StringComparison.Ordinal) && !v.EndsWith("rem", StringComparison.Ordinal) &&
                            CssValues.Number(v.Substring(0, v.Length - 2), out float em))
                            px = parent.FontPx * em;
                        else if (v.EndsWith("rem", StringComparison.Ordinal) && CssValues.Number(v.Substring(0, v.Length - 3), out float rem))
                            px = 16 * rem;
                    }
                    break;
            }
            s.FontPx = Math.Max(6, Math.Min(96, px));
            s.FontSet = true;
        }

        private static void ApplyFontShorthand(CssComputed s, CssComputed parent, string v)
        {
            foreach (string part in v.Split(' '))
            {
                string t = part.Trim().TrimEnd(',');
                if (t.Length == 0) continue;
                if (t == "bold" || t == "bolder" || t == "600" || t == "700" || t == "800" || t == "900") s.Weight = 700;
                else if (t == "normal" || t == "400") { }
                else if (char.IsDigit(t[0]) || t[0] == '.')
                {
                    int slash = t.IndexOf('/');
                    SetFontSize(s, parent, slash < 0 ? t : t.Substring(0, slash));
                }
                else if (t.Contains("monospace")) s.Mono = true;
            }
        }

        /// <summary>Margins, padding, width and positioning, from this element's own declarations.</summary>
        private static void FinishBox(CssComputed s, Dictionary<string, string> p, CssComputed parent)
        {
            if (p == null)
                return;
            if (s.Flex || s.Grid || parent.Flex || parent.Grid || CssFlexData.HasFlexKey(p))
                s.Fx = CssFlexData.Parse(p, s);
            float fp = s.FontPx;
            int top = -1, bottom = -1, left = 0, padLeft = 0, padRight = 0, padTop = 0, padBottom = 0;
            bool autoLeft = false, autoRight = false;
            if (p.TryGetValue("margin", out string m))
            {
                string[] q = Sides(m);
                top = CssValues.LengthPx(q[0], fp, 16, -1);
                bottom = CssValues.LengthPx(q[2], fp, 16, -1);
                left = CssValues.LengthPx(q[3], fp, 16, 0);
                autoLeft = q[3] == "auto";
                autoRight = q[1] == "auto";
            }
            if (p.TryGetValue("margin-top", out string v)) top = CssValues.LengthPx(v, fp, 16, top);
            if (p.TryGetValue("margin-bottom", out v)) bottom = CssValues.LengthPx(v, fp, 16, bottom);
            if (p.TryGetValue("margin-left", out v)) { left = CssValues.LengthPx(v, fp, 16, 0); autoLeft = v == "auto"; }
            if (p.TryGetValue("margin-right", out v)) autoRight = v == "auto";
            if (p.TryGetValue("padding", out string pad))
            {
                string[] q = Sides(pad);
                padTop = CssValues.LengthPx(q[0], fp, 16, 0);
                padBottom = CssValues.LengthPx(q[2], fp, 16, 0);
                padLeft = CssValues.LengthPx(q[3], fp, 16, 0);
                padRight = CssValues.LengthPx(q[1], fp, 16, 0);
            }
            if (p.TryGetValue("padding-left", out v)) padLeft = CssValues.LengthPx(v, fp, 16, 0);
            if (p.TryGetValue("padding-top", out v)) padTop = CssValues.LengthPx(v, fp, 16, 0);
            if (p.TryGetValue("padding-bottom", out v)) padBottom = CssValues.LengthPx(v, fp, 16, 0);
            if (p.TryGetValue("padding-right", out v)) padRight = CssValues.LengthPx(v, fp, 16, 0);

            s.MarginTop = top < 0 ? -1 : Math.Min(top, 48);
            s.MarginBottom = bottom < 0 ? -1 : Math.Min(bottom, 48);
            s.Indent = Math.Max(0, Math.Min(left, 80)) + Math.Max(0, Math.Min(padLeft, 48));
            s.PadTop = Math.Max(0, Math.Min(padTop, 32));
            s.PadBottom = Math.Max(0, Math.Min(padBottom, 32));
            s.PadRight = Math.Max(0, Math.Min(padRight, 48));
            s.CenterBox = autoLeft && autoRight;

            int width = -1;
            if (p.TryGetValue("width", out v)) width = CssValues.LengthPx(v, fp, 16, -1);
            if (p.TryGetValue("max-width", out v))
            {
                int mw = CssValues.LengthPx(v, fp, 16, -1);
                if (mw > 0 && (width < 0 || mw < width)) width = mw;
            }
            s.Width = width;

            // Hidden by position: "visually hidden" helpers and off-screen skip links.
            p.TryGetValue("position", out string pos);
            if (pos == "absolute" || pos == "fixed")
            {
                bool clipped = (p.TryGetValue("clip", out v) && v != "auto") ||
                               (p.TryGetValue("clip-path", out v) && v != "none");
                bool away = (p.TryGetValue("left", out v) && CssValues.LengthPx(v, fp, 16, 0) <= -500) ||
                            (p.TryGetValue("top", out v) && CssValues.LengthPx(v, fp, 16, 0) <= -500);
                bool tiny = p.TryGetValue("width", out v) && CssValues.LengthPx(v, fp, 16, 99) <= 1 &&
                            p.TryGetValue("height", out string h) && CssValues.LengthPx(h, fp, 16, 99) <= 1;
                s.OffScreen = clipped || away || tiny;
            }
            if (p.TryGetValue("height", out v) && CssValues.LengthPx(v, fp, 16, 99) == 0 &&
                p.TryGetValue("overflow", out string ov) && ov == "hidden")
                s.OffScreen = true;
        }

        /// <summary>Expands a 1-4 value box shorthand to top, right, bottom, left.</summary>
        private static string[] Sides(string v)
        {
            string[] t = v.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            switch (t.Length)
            {
                case 0: return new[] { "0", "0", "0", "0" };
                case 1: return new[] { t[0], t[0], t[0], t[0] };
                case 2: return new[] { t[0], t[1], t[0], t[1] };
                case 3: return new[] { t[0], t[1], t[2], t[1] };
                default: return new[] { t[0], t[1], t[2], t[3] };
            }
        }
    }
}
