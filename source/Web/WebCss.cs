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
        public bool FirstOfType, LastOfType, OnlyOfType;
        public CssNth[] Nth;        // :nth-child() and its variants
        public CssSelector[] Is;    // :is(...): any may match; the most specific one counts
        public CssSelector[] Where; // :where(...): like :is(), but contributes no specificity
        public CssSelector[] Not;   // :not(...): none may match
    }

    /// <summary>An :nth-child() argument: position = A*k + B (1-based).</summary>
    public struct CssNth
    {
        public int A, B;
        public byte Kind;           // 0 child, 1 last-child, 2 of-type, 3 last-of-type
    }

    public sealed class CssAttributeTest
    {
        public string Name;
        public char Op;             // '\0' present, '=' equals, '~' word, '^' prefix, '$' suffix, '*' contains, '|' dash
        public string Value;
        public bool CaseInsensitive; // [attr=value i]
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
            "min-width", "min-height", "max-height", "padding-right",
            // borders (drawn as boxes; style is parsed for border:none/solid/dashed/dotted)
            "border", "border-top", "border-right", "border-bottom", "border-left", "border-width", "border-style",
            "border-color", "border-top-width", "border-right-width", "border-bottom-width", "border-left-width",
            "border-top-style", "border-right-style", "border-bottom-style", "border-left-style",
            "border-top-color", "border-right-color", "border-bottom-color", "border-left-color",
            "border-radius"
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

    /// <summary>
    /// Selector parsing (CSS level 3/4 subset): type, class, id, attribute tests, combinators
    /// (descendant, child, adjacent and general sibling), :first/last/only-child,
    /// :nth-child() and the of-type forms, :root, :link, :empty, :not(), :is() and :where().
    /// Pseudo-elements and interactive states (::before, :hover, ...) still never match.
    /// </summary>
    public static class CssSelectorParser
    {
        public static CssSelector Parse(string text) => Parse(text, 0);

        internal static CssSelector Parse(string text, int depth)
        {
            text = text.Trim();
            if (text.Length == 0 || text.Length > 512 || depth > 8)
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
                    if (parts.Count == 0 || pending == '>' || pending == '+' || pending == '~') return null;
                    pending = ch;
                    p++;
                    continue;
                }
                CssCompound compound = ParseCompound(text, ref p, ref a, ref b, ref c, depth);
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
                // A part reached through a sibling combinator is not an ancestor of the subject.
                char comb = combinators[i - 1];
                if (comb == '+' || comb == '~') continue;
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

        /// <summary>Adds a specificity triple, saturating each part at 255.</summary>
        private static void Add(ref int a, ref int b, ref int c, int moreA, int moreB, int moreC)
        {
            a = Math.Min(255, a + moreA);
            b = Math.Min(255, b + moreB);
            c = Math.Min(255, c + moreC);
        }

        /// <summary>The largest specificity among the arguments (CSS :is()/:not() rules).</summary>
        private static void AddMax(ref int a, ref int b, ref int c, List<CssSelector> list)
        {
            int best = 0;
            foreach (CssSelector s in list)
                if (s.Specificity > best) best = s.Specificity;
            Add(ref a, ref b, ref c, (best >> 16) & 0xFF, (best >> 8) & 0xFF, best & 0xFF);
        }

        private static CssCompound ParseCompound(string s, ref int p, ref int a, ref int b, ref int c, int depth)
        {
            var cmp = new CssCompound();
            List<string> classes = null;
            List<CssAttributeTest> attrs = null;
            List<CssNth> nth = null;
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
                        int level = 1, q = p + 1;
                        while (q < s.Length && level > 0) { if (s[q] == '(') level++; else if (s[q] == ')') level--; q++; }
                        if (level != 0) return null;
                        arg = s.Substring(p + 1, Math.Max(0, q - p - 2));
                        p = q;
                    }
                    switch (name)
                    {
                        case "first-child": cmp.FirstChild = true; b++; break;
                        case "last-child": cmp.LastChild = true; b++; break;
                        case "only-child": cmp.FirstChild = cmp.LastChild = true; b++; break;
                        case "first-of-type": cmp.FirstOfType = true; b++; break;
                        case "last-of-type": cmp.LastOfType = true; b++; break;
                        case "only-of-type": cmp.OnlyOfType = true; b++; break;
                        case "root": cmp.Root = true; b++; break;
                        case "link": case "any-link": cmp.Link = true; b++; break;
                        case "empty": cmp.Empty = true; b++; break;
                        case "nth-child": case "nth-last-child": case "nth-of-type": case "nth-last-of-type":
                        {
                            if (!ParseNth(arg ?? string.Empty, out int na, out int nb)) return null;
                            byte kind = name == "nth-last-child" ? (byte)1 : name == "nth-of-type" ? (byte)2 : name == "nth-last-of-type" ? (byte)3 : (byte)0;
                            (nth ??= new List<CssNth>()).Add(new CssNth { A = na, B = nb, Kind = kind });
                            b++;
                            break;
                        }
                        case "not":
                        case "is":
                        case "where":
                        {
                            var list = new List<CssSelector>();
                            foreach (string alt in CssStyleSheet.SplitTopLevel(arg ?? string.Empty, ','))
                            {
                                CssSelector inner = Parse(alt, depth + 1);
                                if (inner == null) return null; // a selector the engine cannot match makes the rule unusable
                                list.Add(inner);
                            }
                            if (list.Count == 0) return null;
                            if (name == "not")
                            {
                                var merged = new List<CssSelector>(cmp.Not ?? Array.Empty<CssSelector>());
                                merged.AddRange(list);
                                cmp.Not = merged.ToArray();
                                AddMax(ref a, ref b, ref c, list);
                            }
                            else if (name == "is")
                            {
                                var merged = new List<CssSelector>(cmp.Is ?? Array.Empty<CssSelector>());
                                merged.AddRange(list);
                                cmp.Is = merged.ToArray();
                                AddMax(ref a, ref b, ref c, list);
                            }
                            else
                            {
                                var merged = new List<CssSelector>(cmp.Where ?? Array.Empty<CssSelector>());
                                merged.AddRange(list);
                                cmp.Where = merged.ToArray();
                            }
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
            cmp.Nth = nth?.ToArray();
            return cmp;
        }

        /// <summary>Parses an :nth-*() argument: odd, even, a number, or An+B.</summary>
        private static bool ParseNth(string v, out int a, out int b)
        {
            a = 0; b = 0;
            var compact = new StringBuilder(v.Length);
            foreach (char ch in v)
                if (!char.IsWhiteSpace(ch)) compact.Append(char.ToLowerInvariant(ch));
            v = compact.ToString();
            if (v.Length == 0) return false;
            if (v == "odd") { a = 2; b = 1; return true; }
            if (v == "even") { a = 2; b = 0; return true; }
            if (CssValues.Number(v, out float only)) { b = (int)only; return true; }
            int n = v.IndexOf('n');
            if (n < 0) return false;
            string left = v.Substring(0, n).Trim();
            string right = v.Substring(n + 1).Trim();
            if (left.Length == 0 || left == "+") a = 1;
            else if (left == "-") a = -1;
            else if (!CssValues.Number(left, out float av)) return false;
            else a = (int)av;
            if (right.Length == 0) { b = 0; return true; }
            if (right[0] != '+' && right[0] != '-') return false;
            if (!CssValues.Number(right, out float bv)) return false;
            b = (int)bv;
            return true;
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
            bool insensitive = false;
            if (value.EndsWith(" i", StringComparison.OrdinalIgnoreCase) || value.EndsWith(" s", StringComparison.OrdinalIgnoreCase))
            {
                insensitive = value.EndsWith(" i", StringComparison.OrdinalIgnoreCase);
                value = value.Substring(0, value.Length - 2).Trim();
            }
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[value.Length - 1] == value[0])
                value = value.Substring(1, value.Length - 2);
            return name.Length == 0 ? null : new CssAttributeTest { Name = name, Op = kind, Value = value, CaseInsensitive = insensitive };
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
            { "hotpink", 0xFF69B4 }, { "deeppink", 0xFF1493 }, { "orangered", 0xFF4500 }, { "indianred", 0xCD5C5C },
            // The rest of the CSS named colours.
            { "aquamarine", 0x7FFFD4 }, { "azure", 0xF0FFFF }, { "blueviolet", 0x8A2BE2 }, { "burlywood", 0xDEB887 },
            { "chartreuse", 0x7FFF00 }, { "darkmagenta", 0x8B008B }, { "darkolivegreen", 0x556B2F },
            { "darkorchid", 0x9932CC }, { "darksalmon", 0xE9967A }, { "darkseagreen", 0x8FBC8F },
            { "darkturquoise", 0x00CED1 }, { "greenyellow", 0xADFF2F }, { "lavenderblush", 0xFFF0F5 },
            { "lawngreen", 0x7CFC00 }, { "lightcoral", 0xF08080 }, { "lightgoldenrodyellow", 0xFAFAD2 },
            { "lightsalmon", 0xFFA07A }, { "lightskyblue", 0x87CEFA }, { "mediumaquamarine", 0x66CDAA },
            { "mediumorchid", 0xBA55D3 }, { "mediumpurple", 0x9370DB }, { "mediumslateblue", 0x7B68EE },
            { "mediumspringgreen", 0x00FA9A }, { "mediumturquoise", 0x48D1CC }, { "mediumvioletred", 0xC71585 },
            { "navajowhite", 0xFFDEAD }, { "palegoldenrod", 0xEEE8AA }, { "paleturquoise", 0xAFEEEE },
            { "palevioletred", 0xDB7093 }, { "peachpuff", 0xFFDAB9 }, { "peru", 0xCD853F }, { "plum", 0xDDA0DD },
            { "rosybrown", 0xBC8F8F }, { "saddlebrown", 0x8B4513 }, { "sandybrown", 0xF4A460 },
            { "springgreen", 0x00FF7F }, { "thistle", 0xD8BFD8 }, { "darkslategrey", 0x2F4F4F },
            { "lightslategrey", 0x778899 }, { "dimgrey", 0x696969 }, { "slategrey", 0x708090 }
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

    public enum CssDisplay : byte { Default, None, Inline, Block, InlineBlock }
    public enum CssAlign : byte { Default, Left, Center, Right }
    public enum CssDecoration : byte { Default, None, Underline }
    public enum CssFloat : byte { None, Left, Right }
    public enum CssBorderStyle : byte { None, Solid, Dashed, Dotted, Double }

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

        // Not inherited: the box model
        public CssDisplay Display;
        public uint Background;         // 0 = transparent
        public int MarginTop = -1, MarginBottom = -1;   // -1 = not set (tag defaults apply)
        public int MarginLeft, MarginRight;             // px; auto is flagged below
        public bool MarginLeftAuto, MarginRightAuto;
        public bool MarginTopSet, MarginBottomSet, MarginLeftSet, MarginRightSet;
        public int PadTop, PadBottom, PadLeft, PadRight;
        public int BorderTop, BorderBottom, BorderLeft, BorderRight;
        public CssBorderStyle BorderStyle;               // uniform style; None unless a border shorthand/style set one
        public uint BorderColor;                         // 0 = currentColor
        public bool BorderColorSet;
        public bool BorderBox;                           // box-sizing: border-box
        // Percentages and calc() need the containing block: kept as lower-case specs and
        // resolved by the layout. null for plain lengths (the common case).
        public string MarginTopSpec, MarginBottomSpec, MarginLeftSpec, MarginRightSpec;
        public string PadTopSpec, PadBottomSpec, PadLeftSpec, PadRightSpec;
        public string WidthSpec, MinWidthSpec, MaxWidthSpec, HeightSpec, MinHeightSpec, MaxHeightSpec;
        public int Width = -1;          // px of the content box, -1 = auto
        public int MinWidth = -1;       // -1 = none
        public int MaxWidth = -1;       // -1 = none
        public int Height = -1;         // px of the content box, -1 = auto
        public int MinHeight = -1;
        public int MaxHeight = -1;
        public bool WidthSet, HeightSet, MinWidthSet, MaxWidthSet, MinHeightSet, MaxHeightSet;
        public int Indent;              // margin-left + border-left + padding-left, px (fast path)
        public bool CenterBox;          // margin-left/right: auto
        public CssDecoration Decoration;
        public bool OffScreen;          // positioned away or clipped: text for screen readers only
        public CssFloat Float;
        public bool Flex;               // display:flex or inline-flex
        public bool FlexColumn;         // flex-direction: column
        public bool Grid;               // display:grid (inline-grid is laid out inline)
        public CssFlexData Fx;          // flex/grid container and item properties (null: all defaults)
        public bool Clear;              // clear: left, right or both: start below floats

        public bool InlineLevel => Display == CssDisplay.Inline || Display == CssDisplay.InlineBlock;
        public bool HasBorder => BorderTop > 0 || BorderRight > 0 || BorderBottom > 0 || BorderLeft > 0;
        public int BorderAndPadX => BorderLeft + BorderRight + PadLeft + PadRight;
        public int BorderAndPadY => BorderTop + BorderBottom + PadTop + PadBottom;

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
        /// <summary>A style attribute was seen: the page must be drawn with page styles even without rules.</summary>
        public bool SawInlineStyle { get; private set; }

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
            if (inlineDecls != null && inlineDecls.Length > 0)
            {
                SawInlineStyle = true;
                foreach (CssDeclaration d in inlineDecls)
                    (d.Important ? _important : _normal).Add(d);
            }

            // Custom properties first: other declarations of this element may use them.
            bool ownVars = false;
            ApplyVars(s, _normal, ref ownVars);
            ApplyVars(s, _important, ref ownVars);
            Dictionary<string, string> props = null;
            _box.Clear();
            _boxKeys.Clear();
            foreach (CssDeclaration d in _normal) Apply(s, parent, d, ref props);
            foreach (CssDeclaration d in _important) Apply(s, parent, d, ref props);
            FinishBox(s, props, parent, n);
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

        private static bool MatchAt(CssSelector sel, HtmlNode n, bool isRoot)
        {
            for (int i = 0; i < sel.Parts.Length; i++)
                if (sel.Parts[i] == null) return false;
            if (!MatchCompound(sel.Parts[0], n, isRoot))
                return false;
            return MatchFrom(sel, 1, n);
        }

        private static bool MatchFrom(CssSelector sel, int part, HtmlNode n)
        {
            if (part >= sel.Parts.Length)
                return true;
            char comb = sel.Combinators[part - 1];
            if (comb == '>')
            {
                HtmlNode p = n.Parent;
                return p != null && p.Tag != null &&
                    MatchCompound(sel.Parts[part], p, p.Parent == null || p.Parent.Tag == null) && MatchFrom(sel, part + 1, p);
            }
            if (comb == '+')
            {
                HtmlNode prev = PreviousElement(n, 1);
                return prev != null && MatchCompound(sel.Parts[part], prev, prev.Parent == null || prev.Parent.Tag == null) && MatchFrom(sel, part + 1, prev);
            }
            if (comb == '~')
            {
                for (HtmlNode prev = PreviousElement(n, 1); prev != null; prev = PreviousElement(prev, 1))
                    if (MatchCompound(sel.Parts[part], prev, prev.Parent == null || prev.Parent.Tag == null) && MatchFrom(sel, part + 1, prev))
                        return true;
                return false;
            }
            for (HtmlNode p = n.Parent; p != null && p.Tag != null; p = p.Parent)
            {
                if (MatchCompound(sel.Parts[part], p, p.Parent == null || p.Parent.Tag == null) && MatchFrom(sel, part + 1, p))
                    return true;
            }
            return false;
        }

        /// <summary>The element <paramref name="steps"/> element siblings before <paramref name="n"/> (1 = adjacent).</summary>
        private static HtmlNode PreviousElement(HtmlNode n, int steps)
        {
            HtmlNode parent = n.Parent;
            if (parent?.Children == null) return null;
            int i = parent.Children.Count - 1;
            bool seen = false;
            for (; i >= 0; i--)
            {
                HtmlNode c = parent.Children[i];
                if (ReferenceEquals(c, n)) { seen = true; i--; break; }
            }
            if (!seen) return null;
            for (; i >= 0; i--)
            {
                HtmlNode c = parent.Children[i];
                if (c.IsText) continue;
                if (--steps <= 0) return c;
            }
            return null;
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
            if (c.FirstOfType && FirstOfType(n, true) != n) return false;
            if (c.LastOfType && FirstOfType(n, false) != n) return false;
            if (c.OnlyOfType && (FirstOfType(n, true) != n || FirstOfType(n, false) != n)) return false;
            if (c.Nth != null)
                foreach (CssNth q in c.Nth)
                    if (!MatchNth(q, n)) return false;
            if (c.Empty && !IsEmpty(n)) return false;
            if (c.Is != null)
            {
                bool any = false;
                foreach (CssSelector x in c.Is)
                    if (MatchAt(x, n, isRoot)) { any = true; break; }
                if (!any) return false;
            }
            if (c.Where != null)
            {
                bool any = false;
                foreach (CssSelector x in c.Where)
                    if (MatchAt(x, n, isRoot)) { any = true; break; }
                if (!any) return false;
            }
            if (c.Not != null)
            {
                foreach (CssSelector x in c.Not)
                    if (MatchAt(x, n, isRoot)) return false;
            }
            return true;
        }

        private static bool IsEmpty(HtmlNode n)
        {
            if (n.Children == null) return true;
            foreach (HtmlNode c in n.Children)
            {
                if (!c.IsText) return false;
                if (!string.IsNullOrWhiteSpace(c.Text)) return false;
            }
            return true;
        }

        private static HtmlNode FirstElement(HtmlNode parent, bool fromStart)
        {
            List<HtmlNode> kids = parent.Children;
            if (kids == null) return null;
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

        /// <summary>The first/last element sibling with the same tag.</summary>
        private static HtmlNode FirstOfType(HtmlNode n, bool fromStart)
        {
            HtmlNode parent = n.Parent;
            if (parent?.Children == null) return n;
            List<HtmlNode> kids = parent.Children;
            if (fromStart)
            {
                for (int i = 0; i < kids.Count; i++)
                    if (!kids[i].IsText && kids[i].Tag == n.Tag) return kids[i];
            }
            else
            {
                for (int i = kids.Count - 1; i >= 0; i--)
                    if (!kids[i].IsText && kids[i].Tag == n.Tag) return kids[i];
            }
            return n;
        }

        private static bool MatchNth(CssNth q, HtmlNode n)
        {
            HtmlNode parent = n.Parent;
            if (parent?.Children == null) return false;
            bool ofType = q.Kind >= 2, fromEnd = q.Kind == 1 || q.Kind == 3;
            int pos = 0, after = 0;
            bool found = false;
            foreach (HtmlNode c in parent.Children)
            {
                if (c.IsText) continue;
                if (ofType && c.Tag != n.Tag) continue;
                if (found) { after++; continue; }
                pos++;
                if (ReferenceEquals(c, n)) found = true;
            }
            if (!found) return false;
            int index = fromEnd ? after + 1 : pos;
            if (q.A == 0) return index == q.B;
            long diff = (long)index - q.B;
            return diff % q.A == 0 && diff / q.A >= 0;
        }

        private static bool MatchAttribute(CssAttributeTest t, string v)
        {
            if (v == null) return false;
            StringComparison cmp = t.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            switch (t.Op)
            {
                case '\0': return true;
                case '=': return string.Equals(v, t.Value, cmp);
                case '~': return t.CaseInsensitive ? HasWordIgnoreCase(v, t.Value) : HasWord(v, t.Value);
                case '^': return t.Value.Length > 0 && v.StartsWith(t.Value, cmp);
                case '$': return t.Value.Length > 0 && v.EndsWith(t.Value, cmp);
                case '*': return t.Value.Length > 0 && v.IndexOf(t.Value, cmp) >= 0;
                case '|': return string.Equals(v, t.Value, cmp) || v.StartsWith(t.Value + "-", cmp);
                default: return false;
            }
        }

        private static bool HasWordIgnoreCase(string list, string word)
        {
            int i = 0;
            while ((i = list.IndexOf(word, i, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                bool startOk = i == 0 || char.IsWhiteSpace(list[i - 1]);
                int e = i + word.Length;
                bool endOk = e == list.Length || char.IsWhiteSpace(list[e]);
                if (startOk && endOk) return true;
                i = e;
            }
            return false;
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
        // Box-model declarations in cascade order: shorthands and longhands must apply in the
        // order the page wrote them (margin-left before margin means the shorthand wins).
        private readonly List<string> _boxKeys = new List<string>();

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
            if (IsBoxModelProperty(prop))
            {
                // Kept in cascade order; keywords are resolved in FinishBox with the other sides.
                (box ??= _box)[prop] = lv;
                _boxKeys.Remove(prop);
                _boxKeys.Add(prop);
                return;
            }
            if (lv == "inherit")
            {
                InheritOne(s, parent, prop);
                return;
            }
            if (lv == "initial" || lv == "revert")
            {
                InitialOne(s, prop);
                return;
            }
            if (lv == "unset")
            {
                if (IsInheritedProperty(prop)) InheritOne(s, parent, prop);
                else InitialOne(s, prop);
                return;
            }
            switch (prop)
            {
                case "display":
                    switch (lv)
                    {
                        case "none": s.Display = CssDisplay.None; break;
                        case "inline": case "contents": case "inline-table":
                            s.Display = CssDisplay.Inline; break;
                        case "inline-block":
                            s.Display = CssDisplay.InlineBlock; break;
                        case "inline-flex":
                            // Laid out as an atomic block-flex container: no inline-block nesting.
                            s.Display = CssDisplay.Block; s.Flex = true; break;
                        case "inline-grid":
                            s.Display = CssDisplay.Block; s.Grid = true; break;
                        case "block": case "list-item": case "flow-root": case "table":
                            s.Display = CssDisplay.Block; break;
                        case "flex":
                            s.Display = CssDisplay.Block; s.Flex = true; break;
                        case "grid":
                            s.Display = CssDisplay.Block; s.Grid = true; break;
                        default: s.Display = CssDisplay.Default; break;
                    }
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
                    // Flex, grid and the remaining properties are read by CssFlexData/FinishBox.
                    (box ??= _box)[prop] = lv;
                    break;
            }
        }

        /// <summary>Properties that inherit by default (CSS 2.1/3 text and font properties).</summary>
        private static bool IsInheritedProperty(string prop)
        {
            switch (prop)
            {
                case "color": case "font-size": case "font-family": case "font-weight": case "font":
                case "text-align": case "white-space": case "list-style": case "list-style-type":
                case "visibility":
                    return true;
                default:
                    return false;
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
                case "font-family": s.Mono = parent.Mono; break;
                case "font": s.FontPx = parent.FontPx; s.FontSet = parent.FontSet; s.Weight = parent.Weight; s.Mono = parent.Mono; break;
                case "text-align": s.Align = parent.Align; break;
                case "text-decoration": case "text-decoration-line": s.Decoration = parent.Decoration; break;
                case "white-space": s.Pre = parent.Pre; break;
                case "list-style": case "list-style-type": s.ListNone = parent.ListNone; break;
                case "visibility": s.Invisible = parent.Invisible; break;
                case "display": s.Display = parent.Display; s.Flex = parent.Flex; s.Grid = parent.Grid; break;
                case "float": s.Float = parent.Float; break;
                case "clear": s.Clear = parent.Clear; break;
                case "width": s.Width = parent.Width; s.WidthSet = parent.WidthSet; s.WidthSpec = parent.WidthSpec; break;
                case "min-width": s.MinWidth = parent.MinWidth; s.MinWidthSet = parent.MinWidthSet; s.MinWidthSpec = parent.MinWidthSpec; break;
                case "max-width": s.MaxWidth = parent.MaxWidth; s.MaxWidthSet = parent.MaxWidthSet; s.MaxWidthSpec = parent.MaxWidthSpec; break;
                case "height": s.Height = parent.Height; s.HeightSet = parent.HeightSet; s.HeightSpec = parent.HeightSpec; break;
                case "min-height": s.MinHeight = parent.MinHeight; s.MinHeightSet = parent.MinHeightSet; s.MinHeightSpec = parent.MinHeightSpec; break;
                case "max-height": s.MaxHeight = parent.MaxHeight; s.MaxHeightSet = parent.MaxHeightSet; s.MaxHeightSpec = parent.MaxHeightSpec; break;
                case "margin": InheritMargin(s, parent, true); break;
                case "margin-top": s.MarginTop = parent.MarginTop; s.MarginTopSet = parent.MarginTopSet; s.MarginTopSpec = parent.MarginTopSpec; break;
                case "margin-bottom": s.MarginBottom = parent.MarginBottom; s.MarginBottomSet = parent.MarginBottomSet; s.MarginBottomSpec = parent.MarginBottomSpec; break;
                case "margin-left": s.MarginLeft = parent.MarginLeft; s.MarginLeftAuto = parent.MarginLeftAuto; s.MarginLeftSet = parent.MarginLeftSet; s.MarginLeftSpec = parent.MarginLeftSpec; break;
                case "margin-right": s.MarginRight = parent.MarginRight; s.MarginRightAuto = parent.MarginRightAuto; s.MarginRightSet = parent.MarginRightSet; s.MarginRightSpec = parent.MarginRightSpec; break;
                case "padding": InheritPadding(s, parent, true); break;
                case "padding-top": s.PadTop = parent.PadTop; s.PadTopSpec = parent.PadTopSpec; break;
                case "padding-bottom": s.PadBottom = parent.PadBottom; s.PadBottomSpec = parent.PadBottomSpec; break;
                case "padding-left": s.PadLeft = parent.PadLeft; s.PadLeftSpec = parent.PadLeftSpec; break;
                case "padding-right": s.PadRight = parent.PadRight; s.PadRightSpec = parent.PadRightSpec; break;
                case "border": InheritBorder(s, parent, true); break;
                case "border-width": s.BorderTop = parent.BorderTop; s.BorderRight = parent.BorderRight; s.BorderBottom = parent.BorderBottom; s.BorderLeft = parent.BorderLeft; break;
                case "border-style": s.BorderStyle = parent.BorderStyle; break;
                case "border-color": s.BorderColor = parent.BorderColor; s.BorderColorSet = parent.BorderColorSet; break;
                case "border-top": s.BorderTop = parent.BorderTop; s.BorderStyle = parent.BorderStyle; s.BorderColor = parent.BorderColor; s.BorderColorSet = parent.BorderColorSet; break;
                case "border-right": s.BorderRight = parent.BorderRight; s.BorderStyle = parent.BorderStyle; s.BorderColor = parent.BorderColor; s.BorderColorSet = parent.BorderColorSet; break;
                case "border-bottom": s.BorderBottom = parent.BorderBottom; s.BorderStyle = parent.BorderStyle; s.BorderColor = parent.BorderColor; s.BorderColorSet = parent.BorderColorSet; break;
                case "border-left": s.BorderLeft = parent.BorderLeft; s.BorderStyle = parent.BorderStyle; s.BorderColor = parent.BorderColor; s.BorderColorSet = parent.BorderColorSet; break;
                case "box-sizing": s.BorderBox = parent.BorderBox; break;
            }
        }

        /// <summary>Resets a property to its initial value (the property was not in InheritFrom).</summary>
        private static void InitialOne(CssComputed s, string prop)
        {
            switch (prop)
            {
                case "color": s.Color = 0; break;
                case "background-color": case "background": s.Background = 0; break;
                case "font-size": s.FontPx = 16; s.FontSet = false; break;
                case "font-weight": s.Weight = 0; break;
                case "font-family": case "font": s.Mono = false; break;
                case "text-align": s.Align = CssAlign.Default; break;
                case "text-decoration": case "text-decoration-line": s.Decoration = CssDecoration.Default; break;
                case "white-space": s.Pre = false; break;
                case "list-style": case "list-style-type": s.ListNone = false; break;
                case "visibility": s.Invisible = false; break;
                case "display": s.Display = CssDisplay.Default; s.Flex = false; s.Grid = false; break;
                case "float": s.Float = CssFloat.None; break;
                case "clear": s.Clear = false; break;
                case "width": s.Width = -1; s.WidthSet = false; s.WidthSpec = null; break;
                case "min-width": s.MinWidth = -1; s.MinWidthSet = false; s.MinWidthSpec = null; break;
                case "max-width": s.MaxWidth = -1; s.MaxWidthSet = false; s.MaxWidthSpec = null; break;
                case "height": s.Height = -1; s.HeightSet = false; s.HeightSpec = null; break;
                case "min-height": s.MinHeight = -1; s.MinHeightSet = false; s.MinHeightSpec = null; break;
                case "max-height": s.MaxHeight = -1; s.MaxHeightSet = false; s.MaxHeightSpec = null; break;
                case "margin": s.MarginTop = s.MarginBottom = -1; s.MarginTopSet = s.MarginBottomSet = false; s.MarginLeft = s.MarginRight = 0; s.MarginLeftAuto = s.MarginRightAuto = false; s.MarginTopSpec = s.MarginBottomSpec = s.MarginLeftSpec = s.MarginRightSpec = null; break;
                case "margin-top": s.MarginTop = -1; s.MarginTopSet = false; s.MarginTopSpec = null; break;
                case "margin-bottom": s.MarginBottom = -1; s.MarginBottomSet = false; s.MarginBottomSpec = null; break;
                case "margin-left": s.MarginLeft = 0; s.MarginLeftAuto = false; s.MarginLeftSet = false; s.MarginLeftSpec = null; break;
                case "margin-right": s.MarginRight = 0; s.MarginRightAuto = false; s.MarginRightSet = false; s.MarginRightSpec = null; break;
                case "padding": s.PadTop = s.PadBottom = s.PadLeft = s.PadRight = 0; s.PadTopSpec = s.PadBottomSpec = s.PadLeftSpec = s.PadRightSpec = null; break;
                case "padding-top": s.PadTop = 0; s.PadTopSpec = null; break;
                case "padding-bottom": s.PadBottom = 0; s.PadBottomSpec = null; break;
                case "padding-left": s.PadLeft = 0; s.PadLeftSpec = null; break;
                case "padding-right": s.PadRight = 0; s.PadRightSpec = null; break;
                case "border": InheritBorder(s, null, false); break;
                case "border-width": s.BorderTop = s.BorderRight = s.BorderBottom = s.BorderLeft = 0; break;
                case "border-style": s.BorderStyle = CssBorderStyle.None; break;
                case "border-color": s.BorderColor = 0; s.BorderColorSet = false; break;
                case "border-top": case "border-right": case "border-bottom": case "border-left": s.BorderStyle = CssBorderStyle.None; break;
                case "box-sizing": s.BorderBox = false; break;
            }
        }

        private static void InheritMargin(CssComputed s, CssComputed parent, bool inherit)
        {
            if (inherit)
            {
                s.MarginTop = parent.MarginTop; s.MarginBottom = parent.MarginBottom;
                s.MarginLeft = parent.MarginLeft; s.MarginRight = parent.MarginRight;
                s.MarginTopSet = parent.MarginTopSet; s.MarginBottomSet = parent.MarginBottomSet;
                s.MarginLeftSet = parent.MarginLeftSet; s.MarginRightSet = parent.MarginRightSet;
                s.MarginLeftAuto = parent.MarginLeftAuto; s.MarginRightAuto = parent.MarginRightAuto;
                s.MarginTopSpec = parent.MarginTopSpec; s.MarginBottomSpec = parent.MarginBottomSpec;
                s.MarginLeftSpec = parent.MarginLeftSpec; s.MarginRightSpec = parent.MarginRightSpec;
            }
            else
            {
                s.MarginTop = s.MarginBottom = -1; s.MarginLeft = s.MarginRight = 0;
                s.MarginLeftAuto = s.MarginRightAuto = false;
                s.MarginTopSpec = s.MarginBottomSpec = s.MarginLeftSpec = s.MarginRightSpec = null;
            }
        }

        private static void InheritPadding(CssComputed s, CssComputed parent, bool inherit)
        {
            if (!inherit) { s.PadTop = s.PadBottom = s.PadLeft = s.PadRight = 0; s.PadTopSpec = s.PadBottomSpec = s.PadLeftSpec = s.PadRightSpec = null; return; }
            s.PadTop = parent.PadTop; s.PadBottom = parent.PadBottom; s.PadLeft = parent.PadLeft; s.PadRight = parent.PadRight;
            s.PadTopSpec = parent.PadTopSpec; s.PadBottomSpec = parent.PadBottomSpec; s.PadLeftSpec = parent.PadLeftSpec; s.PadRightSpec = parent.PadRightSpec;
        }

        private static void InheritBorder(CssComputed s, CssComputed parent, bool inherit)
        {
            if (!inherit) { s.BorderTop = s.BorderRight = s.BorderBottom = s.BorderLeft = 0; s.BorderStyle = CssBorderStyle.None; s.BorderColor = 0; s.BorderColorSet = false; return; }
            s.BorderTop = parent.BorderTop; s.BorderRight = parent.BorderRight; s.BorderBottom = parent.BorderBottom; s.BorderLeft = parent.BorderLeft;
            s.BorderStyle = parent.BorderStyle; s.BorderColor = parent.BorderColor; s.BorderColorSet = parent.BorderColorSet;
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

        /// <summary>Margins, padding, borders, sizes and positioning, in the order the page wrote them.</summary>
        private void FinishBox(CssComputed s, Dictionary<string, string> p, CssComputed parent, HtmlNode n)
        {
            s.Indent = 0;
            if (p == null)
                return;
            if (s.Flex || s.Grid || parent.Flex || parent.Grid || CssFlexData.HasFlexKey(p))
                s.Fx = CssFlexData.Parse(p, s);
            float fp = s.FontPx;
            for (int i = 0; i < _boxKeys.Count; i++)
            {
                string prop = _boxKeys[i];
                string v = p[prop];
                // Keywords keep their place in the cascade: margin-left:inherit after margin:5px wins.
                if (v == "inherit") { InheritOne(s, parent, prop); continue; }
                if (v == "initial" || v == "revert") { InitialOne(s, prop); continue; }
                if (v == "unset") { if (IsInheritedProperty(prop)) InheritOne(s, parent, prop); else InitialOne(s, prop); continue; }
                switch (prop)
                {
                    case "margin":
                    {
                        string[] q = Sides(v);
                        ParseMarginSide(s, q[0], fp, 0);
                        ParseMarginSide(s, q[1], fp, 1);
                        ParseMarginSide(s, q[2], fp, 2);
                        ParseMarginSide(s, q[3], fp, 3);
                        s.MarginTopSet = s.MarginBottomSet = s.MarginLeftSet = s.MarginRightSet = true;
                        break;
                    }
                    case "margin-top": ParseMarginSide(s, v, fp, 0); s.MarginTopSet = true; break;
                    case "margin-right": ParseMarginSide(s, v, fp, 1); s.MarginRightSet = true; break;
                    case "margin-bottom": ParseMarginSide(s, v, fp, 2); s.MarginBottomSet = true; break;
                    case "margin-left": ParseMarginSide(s, v, fp, 3); s.MarginLeftSet = true; break;
                    case "padding":
                    {
                        string[] q = Sides(v);
                        ParsePaddingSide(s, q[0], fp, 0);
                        ParsePaddingSide(s, q[1], fp, 1);
                        ParsePaddingSide(s, q[2], fp, 2);
                        ParsePaddingSide(s, q[3], fp, 3);
                        break;
                    }
                    case "padding-top": ParsePaddingSide(s, v, fp, 0); break;
                    case "padding-right": ParsePaddingSide(s, v, fp, 1); break;
                    case "padding-bottom": ParsePaddingSide(s, v, fp, 2); break;
                    case "padding-left": ParsePaddingSide(s, v, fp, 3); break;
                    case "border": ApplyBorderShorthand(s, v, fp, -1); break;
                    case "border-top": ApplyBorderShorthand(s, v, fp, 0); break;
                    case "border-right": ApplyBorderShorthand(s, v, fp, 1); break;
                    case "border-bottom": ApplyBorderShorthand(s, v, fp, 2); break;
                    case "border-left": ApplyBorderShorthand(s, v, fp, 3); break;
                    case "border-width":
                    {
                        string[] q = Sides(v);
                        s.BorderTop = BorderWidth(q[0], fp);
                        s.BorderRight = BorderWidth(q[1], fp);
                        s.BorderBottom = BorderWidth(q[2], fp);
                        s.BorderLeft = BorderWidth(q[3], fp);
                        break;
                    }
                    case "border-top-width": s.BorderTop = BorderWidth(v, fp); break;
                    case "border-right-width": s.BorderRight = BorderWidth(v, fp); break;
                    case "border-bottom-width": s.BorderBottom = BorderWidth(v, fp); break;
                    case "border-left-width": s.BorderLeft = BorderWidth(v, fp); break;
                    case "border-style": s.BorderStyle = ParseBorderStyle(v); break;
                    case "border-top-style": ApplyBorderStyleSide(s, v, 0); break;
                    case "border-right-style": ApplyBorderStyleSide(s, v, 1); break;
                    case "border-bottom-style": ApplyBorderStyleSide(s, v, 2); break;
                    case "border-left-style": ApplyBorderStyleSide(s, v, 3); break;
                    case "border-color": s.BorderColor = BorderColor(v, out bool bcSet); s.BorderColorSet = bcSet; break;
                    case "border-top-color": s.BorderColor = BorderColor(v, out bool c0); s.BorderColorSet = c0; break;
                    case "border-right-color": s.BorderColor = BorderColor(v, out bool c1); s.BorderColorSet = c1; break;
                    case "border-bottom-color": s.BorderColor = BorderColor(v, out bool c2); s.BorderColorSet = c2; break;
                    case "border-left-color": s.BorderColor = BorderColor(v, out bool c3); s.BorderColorSet = c3; break;
                    case "width": ParseSize(v, fp, ref s.Width, ref s.WidthSpec, ref s.WidthSet); break;
                    case "height": ParseSize(v, fp, ref s.Height, ref s.HeightSpec, ref s.HeightSet); break;
                    case "min-width": ParseSize(v, fp, ref s.MinWidth, ref s.MinWidthSpec, ref s.MinWidthSet); break;
                    case "max-width": ParseSize(v, fp, ref s.MaxWidth, ref s.MaxWidthSpec, ref s.MaxWidthSet); break;
                    case "min-height": ParseSize(v, fp, ref s.MinHeight, ref s.MinHeightSpec, ref s.MinHeightSet); break;
                    case "max-height": ParseSize(v, fp, ref s.MaxHeight, ref s.MaxHeightSpec, ref s.MaxHeightSet); break;
                    case "box-sizing": s.BorderBox = v == "border-box"; break;
                }
            }

            // Sanity caps: a page cannot push the text column off the screen or exhaust memory.
            s.MarginTop = s.MarginTop < 0 ? -1 : Math.Min(s.MarginTop, 160);
            s.MarginBottom = s.MarginBottom < 0 ? -1 : Math.Min(s.MarginBottom, 160);
            s.MarginLeft = Math.Max(-160, Math.Min(s.MarginLeft, 160));
            s.MarginRight = Math.Max(-160, Math.Min(s.MarginRight, 160));
            s.PadTop = Math.Max(0, Math.Min(s.PadTop, 120));
            s.PadBottom = Math.Max(0, Math.Min(s.PadBottom, 120));
            s.PadLeft = Math.Max(0, Math.Min(s.PadLeft, 120));
            s.PadRight = Math.Max(0, Math.Min(s.PadRight, 120));
            s.BorderTop = Math.Max(0, Math.Min(s.BorderTop, 32));
            s.BorderRight = Math.Max(0, Math.Min(s.BorderRight, 32));
            s.BorderBottom = Math.Max(0, Math.Min(s.BorderBottom, 32));
            s.BorderLeft = Math.Max(0, Math.Min(s.BorderLeft, 32));
            if (s.BorderStyle == CssBorderStyle.None)
                s.BorderTop = s.BorderRight = s.BorderBottom = s.BorderLeft = 0;
            if (s.HasBorder && !s.BorderColorSet)
                s.BorderColor = s.Color != 0 ? s.Color : 0xFF000000;

            s.Indent = Math.Max(0, s.MarginLeft) + s.BorderLeft + s.PadLeft;
            s.CenterBox = s.MarginLeftAuto || s.MarginRightAuto;

            // Hidden by position: "visually hidden" helpers and off-screen skip links.
            p.TryGetValue("position", out string pos);
            if (pos == "absolute" || pos == "fixed")
            {
                bool clipped = (p.TryGetValue("clip", out string v) && v != "auto") ||
                               (p.TryGetValue("clip-path", out v) && v != "none");
                bool away = (p.TryGetValue("left", out v) && CssValues.LengthPx(v, fp, 16, 0) <= -500) ||
                            (p.TryGetValue("top", out v) && CssValues.LengthPx(v, fp, 16, 0) <= -500);
                bool tiny = p.TryGetValue("width", out v) && CssValues.LengthPx(v, fp, 16, 99) <= 1 &&
                            p.TryGetValue("height", out string h) && CssValues.LengthPx(h, fp, 16, 99) <= 1;
                s.OffScreen = clipped || away || tiny;
            }
            if (p.TryGetValue("height", out string hv) && CssValues.LengthPx(hv, fp, 16, 99) == 0 &&
                p.TryGetValue("overflow", out string ov) && ov == "hidden")
                s.OffScreen = true;
            _ = n;
        }

        /// <summary>True for the properties FinishBox replays in cascade order.</summary>
        private static bool IsBoxModelProperty(string prop)
        {
            switch (prop)
            {
                case "margin": case "margin-top": case "margin-right": case "margin-bottom": case "margin-left":
                case "padding": case "padding-top": case "padding-right": case "padding-bottom": case "padding-left":
                case "border": case "border-top": case "border-right": case "border-bottom": case "border-left":
                case "border-width": case "border-style": case "border-color":
                case "border-top-width": case "border-right-width": case "border-bottom-width": case "border-left-width":
                case "border-top-style": case "border-right-style": case "border-bottom-style": case "border-left-style":
                case "border-top-color": case "border-right-color": case "border-bottom-color": case "border-left-color":
                case "width": case "height": case "min-width": case "max-width": case "min-height": case "max-height":
                case "box-sizing":
                    return true;
                default:
                    return false;
            }
        }

        private static void ParseMarginSide(CssComputed s, string v, float fp, int side)
        {
            v = v.Trim().ToLowerInvariant();
            if (v == "auto")
            {
                SetMargin(s, side, 0, null, true);
                return;
            }
            if (CssLen.TryPx(v, fp, -1, out int px))
                SetMargin(s, side, px, null, false);
            else
                SetMargin(s, side, 0, v, false);
        }

        private static void SetMargin(CssComputed s, int side, int px, string spec, bool auto)
        {
            px = Math.Max(-160, Math.Min(px, 160));
            switch (side)
            {
                case 0: s.MarginTop = px == 0 && auto ? 0 : px; s.MarginTopSpec = spec; break;
                case 1: s.MarginRight = px; s.MarginRightSpec = spec; s.MarginRightAuto = auto; break;
                case 2: s.MarginBottom = px == 0 && auto ? 0 : px; s.MarginBottomSpec = spec; break;
                default: s.MarginLeft = px; s.MarginLeftSpec = spec; s.MarginLeftAuto = auto; break;
            }
        }

        private static void ParsePaddingSide(CssComputed s, string v, float fp, int side)
        {
            v = v.Trim().ToLowerInvariant();
            int px;
            string spec = null;
            if (!CssLen.TryPx(v, fp, -1, out px))
            {
                px = 0;
                spec = v;
            }
            px = Math.Max(0, Math.Min(px, 120));
            switch (side)
            {
                case 0: s.PadTop = px; s.PadTopSpec = spec; break;
                case 1: s.PadRight = px; s.PadRightSpec = spec; break;
                case 2: s.PadBottom = px; s.PadBottomSpec = spec; break;
                default: s.PadLeft = px; s.PadLeftSpec = spec; break;
            }
        }

        private static void ParseSize(string v, float fp, ref int value, ref string spec, ref bool set)
        {
            set = true;
            v = v.Trim().ToLowerInvariant();
            if (v == "auto" || v == "none" || v == "min-content" || v == "max-content" || v == "fit-content")
            {
                value = -1;
                spec = null;
                return;
            }
            if (CssLen.TryPx(v, fp, -1, out int px))
            {
                value = Math.Max(0, Math.Min(px, 20000));
                spec = null;
            }
            else
            {
                value = -1;
                spec = v;
            }
        }

        /// <summary>A border/border-&lt;side&gt; shorthand: style, width and colour in any order.</summary>
        private static void ApplyBorderShorthand(CssComputed s, string v, float fp, int side)
        {
            BorderParts(v, fp, out int w, out CssBorderStyle st, out uint col, out bool colSet, out bool styleSet);
            // A shorthand for one side never changes the other sides' style: border-top:none
            // clears the top border only, while a plain border:none clears them all.
            if (styleSet && (side < 0 || st != CssBorderStyle.None)) s.BorderStyle = st;
            if (st == CssBorderStyle.None)
            {
                if (side < 0)
                {
                    s.BorderStyle = CssBorderStyle.None;
                    s.BorderTop = s.BorderRight = s.BorderBottom = s.BorderLeft = 0;
                }
                else
                    SetBorderWidth(s, side, 0);
            }
            else
            {
                // No width in the value means the initial medium width.
                int use = w > 0 ? w : 3;
                if (side < 0) s.BorderTop = s.BorderRight = s.BorderBottom = s.BorderLeft = use;
                else SetBorderWidth(s, side, use);
            }
            if (colSet) { s.BorderColor = col; s.BorderColorSet = true; }
        }

        private static void ApplyBorderStyleSide(CssComputed s, string v, int side)
        {
            CssBorderStyle st = ParseBorderStyle(v);
            if (st == CssBorderStyle.None)
            {
                // Mixed styles are not representable: clear this side, keep the others.
                SetBorderWidth(s, side, 0);
                return;
            }
            s.BorderStyle = st;
            if (BorderSideOf(s, side) == 0)
                SetBorderWidth(s, side, 3);
        }

        private static int BorderSideOf(CssComputed s, int side)
        {
            switch (side)
            {
                case 0: return s.BorderTop;
                case 1: return s.BorderRight;
                case 2: return s.BorderBottom;
                case 3: return s.BorderLeft;
                default: return 0;
            }
        }

        private static void SetBorderWidth(CssComputed s, int side, int w)
        {
            w = Math.Max(0, Math.Min(w, 32));
            switch (side)
            {
                case 0: s.BorderTop = w; break;
                case 1: s.BorderRight = w; break;
                case 2: s.BorderBottom = w; break;
                case 3: s.BorderLeft = w; break;
                default:
                    s.BorderTop = s.BorderRight = s.BorderBottom = s.BorderLeft = w;
                    break;
            }
        }

        private static void BorderParts(string v, float fp, out int width, out CssBorderStyle style, out uint color, out bool colorSet, out bool styleSet)
        {
            width = 0;
            style = CssBorderStyle.None;
            color = 0;
            colorSet = false;
            styleSet = false;
            bool widthSet = false;
            foreach (string part in CssStyleSheet.SplitTopLevel(v, ' '))
            {
                string t = part.Trim();
                if (t.Length == 0) continue;
                CssBorderStyle st = ParseBorderStyle(t);
                if (st != CssBorderStyle.None || t == "none" || t == "hidden")
                {
                    style = st;
                    styleSet = true;
                    continue;
                }
                if (t == "thin" || t == "medium" || t == "thick" || char.IsDigit(t[0]) || t[0] == '.' || t[0] == '-')
                {
                    width = BorderWidth(t, fp);
                    widthSet = true;
                    continue;
                }
                if (CssValues.Color(t, out uint c))
                {
                    color = c;
                    colorSet = true;
                }
            }
            if (!widthSet && styleSet && style != CssBorderStyle.None)
                width = 3;   // the initial border-width is medium
            if (style == CssBorderStyle.None)
                width = 0;
        }

        private static CssBorderStyle ParseBorderStyle(string v)
        {
            switch (v.Trim())
            {
                case "none": case "hidden": return CssBorderStyle.None;
                case "solid": return CssBorderStyle.Solid;
                case "dashed": return CssBorderStyle.Dashed;
                case "dotted": return CssBorderStyle.Dotted;
                case "double": case "groove": case "ridge": case "inset": case "outset": return CssBorderStyle.Double;
                default: return CssBorderStyle.None;
            }
        }

        private static int BorderWidth(string v, float fp)
        {
            v = v.Trim().ToLowerInvariant();
            switch (v)
            {
                case "thin": return 1;
                case "medium": return 3;
                case "thick": return 5;
            }
            return Math.Max(0, Math.Min(CssValues.LengthPx(v, fp, 16, 0), 32));
        }

        private static uint BorderColor(string v, out bool set)
        {
            set = true;
            v = v.Trim().ToLowerInvariant();
            if (v == "currentcolor") { set = false; return 0; }
            return CssValues.Color(v, out uint c) ? c : 0;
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
