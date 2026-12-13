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
        // Immutable lower-case value computed at parse time when !HasVar && !custom.
        // Never mutated during Apply() so shared stylesheets are safe across threads.
        internal string Lower;
    }

    [Flags]
    public enum CssPseudoState : byte
    {
        None = 0,
        Hover = 1 << 0,
        Active = 1 << 1,
        Focus = 1 << 2,
        Checked = 1 << 3,
        Disabled = 1 << 4,
        Enabled = 1 << 5
    }

    /// <summary>Optional interaction/element state context passed to <see cref="CssCascade.Compute"/>.</summary>
    public struct CssMatchContext
    {
        public CssPseudoState State;
        public Func<HtmlNode, CssPseudoState> StateProvider;
    }

    public struct CssNthRule
    {
        public int A;
        public int B;
        public byte Kind; // child, last-child, of-type, last-of-type
    }

    /// <summary>One simple-selector sequence, like <c>a.ext[href]:first-child</c>.</summary>
    public sealed class CssCompound
    {
        public string Tag;          // null = any
        public string Id;
        public string[] Classes;
        public CssAttributeTest[] Attributes;
        public bool FirstChild, LastChild, Root, Link, Empty;
        public bool Checked, Disabled, Enabled;
        public CssPseudoState RequiredState;
        public CssNthRule[] NthChild;
        public CssCompound[] Not;   // :not(a, b): none may match
        public CssSelector[] NotSelectors; // complex :not(a > b)
        public CssSelector[][] AnyOf; // :is(...) / :where(...): each group must have >= 1 match
    }

    public sealed class CssAttributeTest
    {
        public string Name;
        public char Op;             // '\0' present, '=' equals, '~' word, '^' prefix, '$' suffix, '*' contains, '|' dash
        public string Value;
        public bool IgnoreCase;
    }

    public sealed class CssSelector
    {
        // Right to left: Parts[0] is the subject; Combinators[i] joins Parts[i] to Parts[i + 1]
        // (' ' descendant, '>' child, '+' adjacent sibling, '~' general sibling).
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
            "display", "visibility", "color", "background-color", "background", "background-image",
            "font-weight", "font-size", "font-family", "font",
            "text-align", "text-decoration", "text-decoration-line",
            "line-height", "letter-spacing", "word-break", "overflow-wrap", "word-wrap", "white-space",
            "list-style", "list-style-type",
            "margin", "margin-top", "margin-right", "margin-bottom", "margin-left",
            "padding", "padding-top", "padding-right", "padding-bottom", "padding-left",
            "border", "border-width", "border-style", "border-color",
            "border-top", "border-right", "border-bottom", "border-left",
            "border-top-width", "border-right-width", "border-bottom-width", "border-left-width",
            "border-top-style", "border-right-style", "border-bottom-style", "border-left-style",
            "border-top-color", "border-right-color", "border-bottom-color", "border-left-color",
            "border-radius", "border-top-left-radius", "border-top-right-radius", "border-bottom-right-radius", "border-bottom-left-radius",
            "box-shadow", "box-sizing",
            "width", "min-width", "max-width", "height", "min-height", "max-height",
            "position", "clip", "clip-path", "left", "top", "right", "bottom", "z-index",
            "opacity", "overflow", "overflow-x", "overflow-y", "float", "clear",
            "flex-direction", "flex-flow",
            // flexbox and grid (see CssFlexData)
            "flex", "flex-wrap", "flex-grow", "flex-shrink", "flex-basis", "order", "justify-content", "align-items", "align-self",
            "align-content", "justify-items", "justify-self", "place-items", "place-content", "place-self", "gap", "row-gap",
            "column-gap", "grid-gap", "grid-row-gap", "grid-column-gap", "grid-template-columns", "grid-template-rows",
            "grid-template-areas", "grid-template", "grid-auto-flow", "grid-auto-rows", "grid-auto-columns", "grid-column",
            "grid-row", "grid-area", "grid-column-start", "grid-column-end", "grid-row-start", "grid-row-end"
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
                int bang = LastTopLevelBang(value);
                if (bang >= 0 && value.Substring(bang + 1).Trim().Equals("important", StringComparison.OrdinalIgnoreCase))
                {
                    important = true;
                    value = value.Substring(0, bang).Trim();
                }
                if (value.Length == 0 && !custom)
                    continue;
                bool hasVar = ContainsVar(value);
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

        private static int LastTopLevelBang(string s)
        {
            int last = -1;
            int depth = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"' || c == '\'') { i = SkipString(s, i); continue; }
                if (c == '\\') { i++; continue; }
                if (c == '(' || c == '[') depth++;
                else if ((c == ')' || c == ']') && depth > 0) depth--;
                else if (c == '!' && depth == 0) last = i;
            }
            return last;
        }

        internal static bool ContainsVar(string s) => FindVarOpen(s, 0) >= 0;

        internal static int FindVarOpen(string s, int from)
        {
            int n = s.Length;
            int depth = 0;
            for (int i = 0; i < n; i++)
            {
                char c = s[i];
                if (c == '"' || c == '\'') { i = SkipString(s, i); continue; }
                if (c == '\\') { i++; continue; }
                if (i >= from && i + 4 <= n &&
                    (c == 'v' || c == 'V') &&
                    (s[i + 1] == 'a' || s[i + 1] == 'A') &&
                    (s[i + 2] == 'r' || s[i + 2] == 'R') &&
                    s[i + 3] == '(' &&
                    (i == 0 || !IsIdentChar(s[i - 1])))
                {
                    return i;
                }
                if (c == '(') depth++;
                else if (c == ')' && depth > 0) depth--;
            }
            return -1;
        }

        private static bool IsIdentChar(char c)
            => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_';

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

    /// <summary>Selector parsing (CSS level 3/4 subset; pseudo-elements never match).</summary>
    public static class CssSelectorParser
    {
        public static CssSelector Parse(string text) => Parse(text, 0);

        private static CssSelector Parse(string text, int depth)
        {
            if (text == null || depth > 16)
                return null;
            text = text.Trim();
            if (text.Length == 0 || text.Length > 2048)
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
                    if (parts.Count == 0 || (pending != '\0' && pending != ' ')) return null;
                    pending = ch;
                    p++;
                    continue;
                }
                if (parts.Count > 0 && pending == '\0')
                    return null;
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
                // Sibling combinators move sideways at the same parent level; only parts reached
                // via descendant (' ') or child ('>') combinators are guaranteed ancestors.
                char comb = combinators[i - 1];
                if (comb != ' ' && comb != '>')
                    continue;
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

        private static CssCompound ParseCompound(string s, ref int p, ref int a, ref int b, ref int c, int depth)
        {
            var cmp = new CssCompound();
            List<string> classes = null;
            List<CssAttributeTest> attrs = null;
            List<CssNthRule> nths = null;
            List<CssSelector[]> anyOf = null;
            bool any = false;
            while (p < s.Length)
            {
                char ch = s[p];
                if (ch == '*') { if (any) break; p++; any = true; continue; }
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
                    int e = FindMatchingBracket(s, p);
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
                    if (name.Length == 0) return null;
                    string arg = null;
                    if (p < s.Length && s[p] == '(')
                    {
                        int close = FindMatchingParen(s, p);
                        if (close < 0) return null;
                        arg = s.Substring(p + 1, close - p - 1);
                        p = close + 1;
                    }
                    switch (name)
                    {
                        case "first-child": if (arg != null) return null; cmp.FirstChild = true; b++; break;
                        case "last-child": if (arg != null) return null; cmp.LastChild = true; b++; break;
                        case "only-child": if (arg != null) return null; cmp.FirstChild = cmp.LastChild = true; b++; break;
                        case "root": if (arg != null) return null; cmp.Root = true; b++; break;
                        case "link": case "any-link": if (arg != null) return null; cmp.Link = true; b++; break;
                        case "empty": if (arg != null) return null; cmp.Empty = true; b++; break;
                        case "hover": if (arg != null) return null; cmp.RequiredState |= CssPseudoState.Hover; b++; break;
                        case "active": if (arg != null) return null; cmp.RequiredState |= CssPseudoState.Active; b++; break;
                        case "focus": if (arg != null) return null; cmp.RequiredState |= CssPseudoState.Focus; b++; break;
                        case "checked": if (arg != null) return null; cmp.Checked = true; b++; break;
                        case "disabled": if (arg != null) return null; cmp.Disabled = true; b++; break;
                        case "enabled": if (arg != null) return null; cmp.Enabled = true; b++; break;
                        case "first-of-type":
                        case "last-of-type":
                        case "only-of-type":
                            if (arg != null) return null;
                            (nths ??= new List<CssNthRule>()).Add(new CssNthRule { B = 1, Kind = (byte)(name == "last-of-type" ? 3 : 2) });
                            if (name == "only-of-type") nths.Add(new CssNthRule { B = 1, Kind = 3 });
                            b++;
                            break;
                        case "nth-child": case "nth-last-child": case "nth-of-type": case "nth-last-of-type":
                        {
                            if (arg == null || !TryParseNth(arg, out int na, out int nb)) return null;
                            byte kind = name == "nth-last-child" ? (byte)1 : name == "nth-of-type" ? (byte)2 : name == "nth-last-of-type" ? (byte)3 : (byte)0;
                            (nths ??= new List<CssNthRule>()).Add(new CssNthRule { A = na, B = nb, Kind = kind });
                            b++;
                            break;
                        }
                        case "is":
                        case "where":
                        {
                            if (arg == null || depth >= 16) return null;
                            var valid = new List<CssSelector>();
                            int maxSpec = 0;
                            foreach (string alt in CssStyleSheet.SplitTopLevel(arg, ','))
                            {
                                CssSelector inner = Parse(alt, depth + 1);
                                if (inner != null)
                                {
                                    valid.Add(inner);
                                    if (inner.Specificity > maxSpec) maxSpec = inner.Specificity;
                                }
                            }
                            (anyOf ??= new List<CssSelector[]>()).Add(valid.ToArray());
                            if (name == "is" && valid.Count > 0)
                            {
                                a += (maxSpec >> 16) & 255;
                                b += (maxSpec >> 8) & 255;
                                c += maxSpec & 255;
                            }
                            break;
                        }
                        case "not":
                        {
                            if (arg == null || depth >= 16) return null;
                            var nots = new List<CssCompound>();
                            List<CssSelector> notSels = null;
                            int maxSpec = 0;
                            foreach (string alt in CssStyleSheet.SplitTopLevel(arg, ','))
                            {
                                string t = alt.Trim();
                                if (t.Length == 0) return null;
                                int q = 0, x = 0, y = 0, z = 0;
                                CssCompound inner = ParseCompound(t, ref q, ref x, ref y, ref z, depth + 1);
                                if (inner != null && q == t.Length)
                                {
                                    nots.Add(inner);
                                    int spec = Math.Min(x, 255) * 65536 + Math.Min(y, 255) * 256 + Math.Min(z, 255);
                                    if (spec > maxSpec) maxSpec = spec;
                                }
                                else
                                {
                                    CssSelector sel = Parse(t, depth + 1);
                                    if (sel == null) return null;
                                    (notSels ??= new List<CssSelector>()).Add(sel);
                                    if (sel.Specificity > maxSpec) maxSpec = sel.Specificity;
                                }
                            }
                            if (nots.Count == 0 && notSels == null) return null;
                            a += (maxSpec >> 16) & 255;
                            b += (maxSpec >> 8) & 255;
                            c += maxSpec & 255;
                            if (nots.Count > 0)
                            {
                                if (cmp.Not != null) nots.AddRange(cmp.Not);
                                cmp.Not = nots.ToArray();
                            }
                            if (notSels != null)
                            {
                                if (cmp.NotSelectors != null) notSels.AddRange(cmp.NotSelectors);
                                cmp.NotSelectors = notSels.ToArray();
                            }
                            break;
                        }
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
            cmp.NthChild = nths?.ToArray();
            cmp.AnyOf = anyOf?.ToArray();
            return cmp;
        }

        private static int FindMatchingBracket(string s, int openIdx)
        {
            for (int i = openIdx + 1; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == '"' || ch == '\'')
                {
                    i = SkipQuoted(s, i);
                    if (i < 0) return -1;
                    continue;
                }
                if (ch == '\\') { i++; continue; }
                if (ch == ']') return i;
            }
            return -1;
        }

        private static int FindMatchingParen(string s, int openIdx)
        {
            int depth = 1;
            for (int i = openIdx + 1; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == '"' || ch == '\'')
                {
                    i = SkipQuoted(s, i);
                    if (i < 0) return -1;
                    continue;
                }
                if (ch == '\\') { i++; continue; }
                if (ch == '(') depth++;
                else if (ch == ')' && --depth == 0) return i;
            }
            return -1;
        }

        private static int SkipQuoted(string s, int openQuoteIdx)
        {
            char q = s[openQuoteIdx];
            for (int i = openQuoteIdx + 1; i < s.Length; i++)
            {
                if (s[i] == '\\') { i++; continue; }
                if (s[i] == q) return i;
            }
            return -1;
        }

        private static bool TryParseNth(string raw, out int a, out int b)
        {
            a = 0; b = 0;
            if (string.IsNullOrEmpty(raw)) return false;
            string s = raw.Trim().ToLowerInvariant();
            if (s.Length == 0) return false;
            if (s == "odd") { a = 2; b = 1; return true; }
            if (s == "even") { a = 2; b = 0; return true; }
            int nPos = s.IndexOf('n');
            if (nPos < 0)
                return TryParseStrictInt(s, 0, s.Length, out b);
            if (nPos == 0) a = 1;
            else if (nPos == 1 && s[0] == '+') a = 1;
            else if (nPos == 1 && s[0] == '-') a = -1;
            else if (!TryParseStrictInt(s, 0, nPos, out a)) return false;
            int p = nPos + 1;
            while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
            if (p == s.Length) { b = 0; return true; }
            char sign = s[p];
            if (sign != '+' && sign != '-') return false;
            p++;
            while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
            if (!TryParseUnsignedInt(s, p, s.Length, out int mag)) return false;
            b = sign == '-' ? -mag : mag;
            return true;
        }

        private static bool TryParseStrictInt(string s, int start, int end, out int val)
        {
            val = 0;
            if (start >= end) return false;
            bool neg = false;
            int i = start;
            if (s[i] == '+' || s[i] == '-') { neg = s[i] == '-'; i++; }
            if (!TryParseUnsignedInt(s, i, end, out int mag)) return false;
            val = neg ? -mag : mag;
            return true;
        }

        private static bool TryParseUnsignedInt(string s, int start, int end, out int val)
        {
            val = 0;
            if (start >= end) return false;
            long acc = 0;
            for (int i = start; i < end; i++)
            {
                char c = s[i];
                if (c < '0' || c > '9') return false;
                acc = acc * 10 + (c - '0');
                if (acc > 1000000) return false;
            }
            val = (int)acc;
            return true;
        }

        private static readonly char[] AttrOps = { '=', '~', '^', '$', '*', '|' };

        private static CssAttributeTest ParseAttribute(string inner)
        {
            inner = inner.Trim();
            if (inner.Length == 0) return null;
            int op = inner.IndexOfAny(AttrOps);
            if (op < 0)
            {
                for (int i = 0; i < inner.Length; i++)
                {
                    char c = inner[i];
                    if (char.IsWhiteSpace(c) || c == '"' || c == '\'' || c == '[' || c == ']')
                        return null;
                }
                return new CssAttributeTest { Name = UnescapeString(inner).ToLowerInvariant() };
            }
            char kind = inner[op];
            int eq = kind == '=' ? op : op + 1;
            if (eq >= inner.Length || inner[eq] != '=')
                return null;
            string name = inner.Substring(0, op).Trim();
            if (name.Length == 0) return null;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (char.IsWhiteSpace(c) || c == '"' || c == '\'' || c == '[' || c == ']')
                    return null;
            }
            name = UnescapeString(name).ToLowerInvariant();
            string rhs = inner.Substring(eq + 1).Trim();
            if (rhs.Length == 0)
                return null;
            bool ignoreCase = false;
            string value;
            if (rhs[0] == '"' || rhs[0] == '\'')
            {
                int close = SkipQuoted(rhs, 0);
                if (close < 0) return null;
                value = UnescapeString(rhs.Substring(1, close - 1));
                string tail = rhs.Substring(close + 1).Trim();
                if (tail.Length > 0)
                {
                    if (tail.Equals("i", StringComparison.OrdinalIgnoreCase)) ignoreCase = true;
                    else if (tail.Equals("s", StringComparison.OrdinalIgnoreCase)) ignoreCase = false;
                    else return null;
                }
            }
            else
            {
                int ws = -1;
                for (int i = 0; i < rhs.Length; i++)
                {
                    if (rhs[i] == '\\') { i++; continue; }
                    if (char.IsWhiteSpace(rhs[i])) { ws = i; break; }
                }
                string rawVal;
                if (ws >= 0)
                {
                    rawVal = rhs.Substring(0, ws);
                    string tail = rhs.Substring(ws + 1).Trim();
                    if (tail.Equals("i", StringComparison.OrdinalIgnoreCase)) ignoreCase = true;
                    else if (tail.Equals("s", StringComparison.OrdinalIgnoreCase)) ignoreCase = false;
                    else return null;
                }
                else
                {
                    rawVal = rhs;
                }
                for (int i = 0; i < rawVal.Length; i++)
                {
                    if (rawVal[i] == '\\') { i++; continue; }
                    if (rawVal[i] == '"' || rawVal[i] == '\'' || rawVal[i] == '[' || rawVal[i] == ']')
                        return null;
                }
                value = UnescapeString(rawVal);
            }
            return new CssAttributeTest { Name = name, Op = kind, Value = value, IgnoreCase = ignoreCase };
        }

        private static string UnescapeString(string s)
        {
            if (s.IndexOf('\\') < 0) return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length) { sb.Append(s[i + 1]); i++; }
                else sb.Append(s[i]);
            }
            return sb.ToString();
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
            if (v.StartsWith("rgb(", StringComparison.Ordinal) || v.StartsWith("rgba(", StringComparison.Ordinal) ||
                v.StartsWith("hsl(", StringComparison.Ordinal) || v.StartsWith("hsla(", StringComparison.Ordinal))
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
                    if (!ParseHue(parts[0], out float hue) ||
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

        private static bool ParseHue(string s, out float deg)
        {
            if (s.EndsWith("deg", StringComparison.Ordinal))
                return Number(s.Substring(0, s.Length - 3), out deg);
            if (s.EndsWith("turn", StringComparison.Ordinal))
            {
                if (!Number(s.Substring(0, s.Length - 4), out float t)) { deg = 0; return false; }
                deg = t * 360f;
                return true;
            }
            if (s.EndsWith("rad", StringComparison.Ordinal))
            {
                if (!Number(s.Substring(0, s.Length - 3), out float r)) { deg = 0; return false; }
                deg = r * (180f / (float)Math.PI);
                return true;
            }
            if (s.EndsWith("grad", StringComparison.Ordinal))
            {
                if (!Number(s.Substring(0, s.Length - 4), out float g)) { deg = 0; return false; }
                deg = g * 0.9f;
                return true;
            }
            return Number(s, out deg);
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
            if (TryLengthPxFloat(v, fontPx, rootPx, percentBasis, out float px))
                return (int)Math.Round(px);
            return fallback;
        }

        internal static bool TryLengthPxFloat(string v, float fontPx, float rootPx, int percentBasis, out float px)
        {
            px = 0f;
            if (string.IsNullOrEmpty(v)) return false;
            v = v.Trim().ToLowerInvariant();
            if (v == "0") { px = 0f; return true; }
            int u = v.Length;
            while (u > 0 && (char.IsLetter(v[u - 1]) || v[u - 1] == '%')) u--;
            if (!Number(v.Substring(0, u), out float n)) return false;
            switch (v.Substring(u))
            {
                case "px": px = n; return true;
                case "em": px = n * fontPx; return true;
                case "rem": px = n * rootPx; return true;
                case "pt": px = n * 4f / 3f; return true;
                case "ex": case "ch": px = n * fontPx / 2f; return true;
                case "%":
                    if (percentBasis < 0) return false;
                    px = n * percentBasis / 100f;
                    return true;
                case "":
                    if (n == 0f) { px = 0f; return true; }
                    return false;
                default: return false;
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
    [Flags]
    public enum CssDecoration : byte { Default = 0, None = 1, Underline = 2, LineThrough = 4, Overline = 8 }
    public enum CssFloat : byte { None, Left, Right }
    public enum CssVisibility : byte { Visible, Hidden, Collapse }
    public enum CssOverflow : byte { Visible, Hidden, Scroll, Auto, Clip }
    public enum CssPosition : byte { Static, Relative, Absolute, Fixed, Sticky }
    public enum CssBorderStyle : byte { None, Hidden, Solid, Dotted, Dashed, Double, Groove, Ridge, Inset, Outset }
    public enum CssWhiteSpaceMode : byte { Normal, Nowrap, Pre, PreWrap, PreLine, BreakSpaces }
    public enum CssWordBreakMode : byte { Normal, BreakAll, KeepAll, BreakWord }
    public enum CssOverflowWrapMode : byte { Normal, BreakWord, Anywhere }

    public struct CssBorderSide
    {
        public int Width;
        public uint Color;
        public CssBorderStyle Style;
    }

    /// <summary>The computed values the layout uses for one element.</summary>
    public sealed class CssComputed
    {
        // Inherited
        public uint Color;              // 0 = not set by the page
        public float FontPx = 16;
        public bool FontSet;            // a page rule set the size (else the tag decides)
        public float RootFontPx = 16;
        public int Weight;              // 0 = not set, else 100..900
        public bool Mono;
        public string FontFamily;
        public CssAlign Align;
        public bool Pre;
        public CssWhiteSpaceMode WhiteSpace;
        public bool ListNone;
        public CssVisibility Visibility;
        public bool Invisible;
        public float LineHeight;        // computed px (0 = normal)
        internal float LineHeightFactor;
        public float LetterSpacing;     // computed px (0 = normal)
        public CssWordBreakMode WordBreak;
        public CssOverflowWrapMode OverflowWrap;
        public Dictionary<string, string> Vars;

        // Not inherited
        public CssDisplay Display;
        public uint Background;         // 0 = transparent
        public string BackgroundImage;
        public int MarginTop = -1, MarginBottom = -1, MarginLeft = -1, MarginRight = -1;   // -1 = not set
        public int Indent;              // margin-left + padding-left, px
        public int PadTop, PadRight, PadBottom, PadLeft;
        public int Width = -1, MinWidth = -1, MaxWidth = -1;          // -1 = auto/none
        public int Height = -1, MinHeight = -1, MaxHeight = -1;       // -1 = auto/none
        public bool CenterBox;          // margin-left/right: auto
        public bool MarginLeftAuto, MarginRightAuto, MarginLeftSet, MarginRightSet;
        public bool WidthSet, MinWidthSet, MaxWidthSet, HeightSet, MinHeightSet, MaxHeightSet;
        public string MarginLeftSpec, MarginRightSpec, MarginTopSpec, MarginBottomSpec;
        public string PadLeftSpec, PadRightSpec, PadTopSpec, PadBottomSpec;
        public string WidthSpec, MinWidthSpec, MaxWidthSpec, HeightSpec, MinHeightSpec, MaxHeightSpec;
        public bool BorderBox;          // box-sizing: border-box
        public CssBorderSide BorderTop, BorderRight, BorderBottom, BorderLeft;
        public int BorderTopWidth => BorderTop.Width;
        public int BorderRightWidth => BorderRight.Width;
        public int BorderBottomWidth => BorderBottom.Width;
        public int BorderLeftWidth => BorderLeft.Width;
        public uint BorderTopColor => BorderTop.Color;
        public uint BorderRightColor => BorderRight.Color;
        public uint BorderBottomColor => BorderBottom.Color;
        public uint BorderLeftColor => BorderLeft.Color;
        public bool HasBorder => BorderTopWidth > 0 || BorderRightWidth > 0 || BorderBottomWidth > 0 || BorderLeftWidth > 0;
        public int BorderAndPadX => BorderLeftWidth + BorderRightWidth + PadLeft + PadRight;
        public int BorderAndPadY => BorderTopWidth + BorderBottomWidth + PadTop + PadBottom;
        // Uniform fallback for the renderer; the four computed sides remain independent.
        public CssBorderSide VisibleBorder => BorderTopWidth > 0 ? BorderTop : BorderRightWidth > 0 ? BorderRight : BorderBottomWidth > 0 ? BorderBottom : BorderLeft;
        public uint BorderColor => VisibleBorder.Color;
        public CssBorderStyle BorderStyle => VisibleBorder.Style;
        public int BorderRadiusTL, BorderRadiusTR, BorderRadiusBR, BorderRadiusBL;
        public CssPosition Position;
        public int Left = int.MinValue, Top = int.MinValue, Right = int.MinValue, Bottom = int.MinValue;
        public int ZIndex;
        public bool HasZIndex;
        public float Opacity = 1f;
        public CssOverflow Overflow, OverflowX, OverflowY;
        public CssDecoration Decoration;
        public CssDecoration TextDecoration => Decoration;
        public string BoxShadow;
        public bool OffScreen;          // positioned away or clipped: text for screen readers only
        public CssFloat Float;
        public bool Flex;               // display:flex or inline-flex
        public bool FlexColumn;         // flex-direction: column
        public bool Grid;               // display:grid or inline-grid
        public bool InlineBox;          // display:inline-flex or inline-grid
        public CssFlexData Fx;          // flex/grid container and item properties (null: all defaults)
        public bool Clear;              // clear: left, right or both: start below floats

        public CssComputed InheritFrom()
        {
            return new CssComputed
            {
                Color = Color,
                FontPx = FontPx,
                FontSet = FontSet,
                RootFontPx = RootFontPx,
                Weight = Weight,
                Mono = Mono,
                FontFamily = FontFamily,
                Align = Align,
                Pre = Pre,
                WhiteSpace = WhiteSpace,
                ListNone = ListNone,
                Visibility = Visibility,
                Invisible = Visibility != CssVisibility.Visible,
                LineHeight = LineHeight,
                LineHeightFactor = LineHeightFactor,
                LetterSpacing = LetterSpacing,
                WordBreak = WordBreak,
                OverflowWrap = OverflowWrap,
                Vars = Vars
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
        private readonly int[] _ruleStamp;
        private int _stamp;
        private float _rootFontPx = 16f;
        private readonly Dictionary<CssDeclaration, VarCacheEntry> _varCache = new Dictionary<CssDeclaration, VarCacheEntry>();
        private readonly Dictionary<string, string> _rawVars = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly List<string> _varKeys = new List<string>();
        private readonly HashSet<string> _visitingVars = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _resolvedVars = new HashSet<string>(StringComparer.Ordinal);
        private bool _filter;

        private struct VarCacheEntry
        {
            public Dictionary<string, string> Vars;
            public string Resolved;
            public string Lower;
            public bool Valid;
        }

        /// <summary>Optional callback to query interaction state for an element (including ancestors/siblings).</summary>
        public Func<HtmlNode, CssPseudoState> StateProvider;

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

        /// <summary>The element's filter keys: its tag, "#id" and ".class" for each class (deduplicated, cached).</summary>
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
                    bool sp = i == cls.Length || cls[i] == ' ' || cls[i] == '\t' || cls[i] == '\n' || cls[i] == '\r' || cls[i] == '\f';
                    if (!sp) { if (start < 0) start = i; continue; }
                    if (start >= 0)
                    {
                        string key = "." + cls.Substring(start, i - start);
                        if (!list.Contains(key)) list.Add(key);
                        start = -1;
                    }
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
            _ruleStamp = RuleCount > 0 ? new int[RuleCount] : Array.Empty<int>();
        }

        private static void Add(Dictionary<string, List<CssRule>> map, string key, CssRule rule)
        {
            if (!map.TryGetValue(key, out List<CssRule> list))
                map[key] = list = new List<CssRule>();
            list.Add(rule);
        }

        /// <summary>Computes an element's style from its parent's.</summary>
        public CssComputed Compute(HtmlNode n, CssComputed parent, bool isRoot)
            => Compute(n, parent, isRoot, CssPseudoState.None);

        /// <summary>Computes an element's style from its parent's with an explicit element interaction state.</summary>
        public CssComputed Compute(HtmlNode n, CssComputed parent, bool isRoot, CssPseudoState state)
            => Compute(n, parent, isRoot, new CssMatchContext { State = state, StateProvider = StateProvider });

        /// <summary>Computes an element's style from its parent's with a match context.</summary>
        public CssComputed Compute(HtmlNode n, CssComputed parent, bool isRoot, CssMatchContext context)
        {
            bool rootNode = isRoot || n.Tag == "html";
            CssPseudoState selfState = context.State;
            Func<HtmlNode, CssPseudoState> stateProvider = context.StateProvider ?? StateProvider;
            if (selfState == CssPseudoState.None && stateProvider != null)
                selfState = stateProvider(n);

            CssComputed s = parent.InheritFrom();
            float rootPx = rootNode ? 16f : (parent.RootFontPx > 0f && parent.RootFontPx != 16f ? parent.RootFontPx : _rootFontPx);
            s.RootFontPx = rootPx;
            UserAgentDefaults(n, s, parent);
            if (s.LineHeightFactor > 0f && s.FontPx != parent.FontPx)
                s.LineHeight = s.FontPx * s.LineHeightFactor;

            if (++_stamp == int.MaxValue)
            {
                Array.Clear(_ruleStamp, 0, _ruleStamp.Length);
                _stamp = 1;
            }
            _candidates.Clear();
            string id = n.GetAttribute("id");
            if (!string.IsNullOrEmpty(id) && _byId.TryGetValue(id, out List<CssRule> l)) AddUnique(l);
            foreach (string key in KeysOf(n))
            {
                if (key[0] == '.' && _byClass.TryGetValue(key, out l))
                    AddUnique(l);
            }
            if (_byTag.TryGetValue(n.Tag, out l)) AddUnique(l);
            AddUnique(_universal);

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
                    if (Matches(r.Selector, n, isRoot, selfState, stateProvider))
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
            ApplyVars(s, parent);
            Dictionary<string, string> props = null;
            _box.Clear();
            foreach (CssDeclaration d in _normal) Apply(s, parent, d, ref props, rootPx);
            foreach (CssDeclaration d in _important) Apply(s, parent, d, ref props, rootPx);
            if (rootNode)
            {
                s.RootFontPx = s.FontPx;
                _rootFontPx = s.FontPx;
            }
            FinishBox(s, props, parent);
            return s;
        }

        private void AddUnique(List<CssRule> rules)
        {
            for (int i = 0; i < rules.Count; i++)
            {
                CssRule r = rules[i];
                if (_ruleStamp[r.Order] != _stamp)
                {
                    _ruleStamp[r.Order] = _stamp;
                    _candidates.Add(r);
                }
            }
        }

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

        private static bool IsElement(HtmlNode p) => p != null && p.Tag != null && p.Tag != "#document";

        private static bool IsRootNode(HtmlNode n)
            => n != null && (n.Tag == "html" || n.Parent == null || n.Parent.Tag == null || n.Parent.Tag == "#document");

        private static CssPseudoState StateOf(HtmlNode node, Func<HtmlNode, CssPseudoState> provider)
            => provider != null ? provider(node) : CssPseudoState.None;

        private static bool Matches(CssSelector sel, HtmlNode n, bool isRoot, CssPseudoState state, Func<HtmlNode, CssPseudoState> stateProvider)
        {
            if (!MatchCompound(sel.Parts[0], n, isRoot, state, stateProvider))
                return false;
            return MatchFrom(sel, 1, n, stateProvider);
        }

        private static bool MatchFrom(CssSelector sel, int part, HtmlNode n, Func<HtmlNode, CssPseudoState> stateProvider)
        {
            if (part >= sel.Parts.Length)
                return true;
            char comb = sel.Combinators[part - 1];
            if (comb == '>')
            {
                HtmlNode p = n.Parent;
                return IsElement(p) &&
                       MatchCompound(sel.Parts[part], p, IsRootNode(p), StateOf(p, stateProvider), stateProvider) &&
                       MatchFrom(sel, part + 1, p, stateProvider);
            }
            if (comb == ' ')
            {
                for (HtmlNode p = n.Parent; IsElement(p); p = p.Parent)
                {
                    if (MatchCompound(sel.Parts[part], p, IsRootNode(p), StateOf(p, stateProvider), stateProvider) &&
                        MatchFrom(sel, part + 1, p, stateProvider))
                        return true;
                }
                return false;
            }
            if (comb == '+' || comb == '~')
            {
                HtmlNode p = n.Parent;
                if (p == null || p.Children == null)
                    return false;
                List<HtmlNode> kids = p.Children;
                int idx = -1;
                for (int i = 0; i < kids.Count; i++)
                {
                    if (ReferenceEquals(kids[i], n)) { idx = i; break; }
                }
                if (idx <= 0)
                    return false;
                for (int i = idx - 1; i >= 0; i--)
                {
                    HtmlNode sib = kids[i];
                    if (sib.IsText || sib.Tag == "#document")
                        continue;
                    if (MatchCompound(sel.Parts[part], sib, IsRootNode(sib), StateOf(sib, stateProvider), stateProvider) &&
                        MatchFrom(sel, part + 1, sib, stateProvider))
                        return true;
                    if (comb == '+')
                        return false;
                }
                return false;
            }
            return false;
        }

        private static bool MatchCompound(CssCompound c, HtmlNode n, bool isRoot, CssPseudoState state, Func<HtmlNode, CssPseudoState> stateProvider)
        {
            if (n.Tag == null || n.Tag == "#document") return false;
            if (c.Tag != null && c.Tag != n.Tag) return false;
            if (c.Id != null && n.GetAttribute("id") != c.Id) return false;
            if ((c.RequiredState & state) != c.RequiredState) return false;
            if (c.Checked && !IsChecked(n, state)) return false;
            if (c.Disabled && !IsDisabled(n, state)) return false;
            if (c.Enabled && !IsEnabled(n, state)) return false;
            if (c.Classes != null)
            {
                string cls = n.GetAttribute("class");
                if (cls == null) return false;
                foreach (string want in c.Classes)
                    if (!HasWord(cls, want, StringComparison.Ordinal)) return false;
            }
            if (c.Attributes != null)
            {
                foreach (CssAttributeTest t in c.Attributes)
                    if (!MatchAttribute(t, n.GetAttribute(t.Name))) return false;
            }
            if (c.Root && !(n.Tag == "html" || isRoot)) return false;
            if (c.Link && !(n.Tag == "a" && n.GetAttribute("href") != null)) return false;
            if (c.FirstChild || c.LastChild || c.NthChild != null)
            {
                HtmlNode p = n.Parent;
                if (p == null || p.Children == null) return false;
                if (c.FirstChild && FirstElement(p, true) != n) return false;
                if (c.LastChild && FirstElement(p, false) != n) return false;
                if (c.NthChild != null)
                {
                    foreach (CssNthRule rule in c.NthChild)
                    {
                        int pos = StructuralIndex(p, n, rule.Kind);
                        if (pos <= 0 || !MatchesNth(rule.A, rule.B, pos)) return false;
                    }
                }
            }
            if (c.Empty && n.Children != null && n.Children.Count > 0) return false;
            if (c.Not != null)
            {
                foreach (CssCompound x in c.Not)
                    if (MatchCompound(x, n, isRoot, state, stateProvider)) return false;
            }
            if (c.NotSelectors != null)
            {
                foreach (CssSelector xs in c.NotSelectors)
                    if (Matches(xs, n, isRoot, state, stateProvider)) return false;
            }
            if (c.AnyOf != null)
            {
                foreach (CssSelector[] group in c.AnyOf)
                {
                    bool anyMatched = false;
                    for (int i = 0; i < group.Length; i++)
                    {
                        if (Matches(group[i], n, isRoot, state, stateProvider)) { anyMatched = true; break; }
                    }
                    if (!anyMatched) return false;
                }
            }
            return true;
        }

        private static bool IsChecked(HtmlNode n, CssPseudoState state)
        {
            if ((state & CssPseudoState.Checked) != 0) return true;
            if (n.Tag == "input")
            {
                string type = (n.GetAttribute("type") ?? "text").Trim();
                return (type.Equals("checkbox", StringComparison.OrdinalIgnoreCase) ||
                        type.Equals("radio", StringComparison.OrdinalIgnoreCase)) &&
                       n.GetAttribute("checked") != null;
            }
            return n.Tag == "option" && n.GetAttribute("selected") != null;
        }

        private static bool IsDisableable(string tag)
            => tag == "button" || tag == "input" || tag == "select" || tag == "textarea" ||
               tag == "optgroup" || tag == "option" || tag == "fieldset";

        private static bool HasHtmlDisabled(HtmlNode n)
        {
            if (n.GetAttribute("disabled") != null) return true;
            if (n.Tag == "button" || n.Tag == "input" || n.Tag == "select" || n.Tag == "textarea")
            {
                HtmlNode prevChild = n;
                for (HtmlNode anc = n.Parent; IsElement(anc); prevChild = anc, anc = anc.Parent)
                {
                    if (anc.Tag == "fieldset" && anc.GetAttribute("disabled") != null)
                    {
                        // Descendants of the fieldset's first legend child are not disabled by the fieldset.
                        HtmlNode firstLegend = null;
                        if (anc.Children != null)
                        {
                            for (int i = 0; i < anc.Children.Count; i++)
                            {
                                if (!anc.Children[i].IsText && anc.Children[i].Tag == "legend") { firstLegend = anc.Children[i]; break; }
                            }
                        }
                        if (firstLegend != null && ReferenceEquals(prevChild, firstLegend))
                            return false;
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool IsDisabled(HtmlNode n, CssPseudoState state)
            => (state & CssPseudoState.Disabled) != 0 ||
               ((state & CssPseudoState.Enabled) == 0 && IsDisableable(n.Tag) && HasHtmlDisabled(n));

        private static bool IsEnabled(HtmlNode n, CssPseudoState state)
            => !IsDisabled(n, state) && ((state & CssPseudoState.Enabled) != 0 || IsDisableable(n.Tag));

        private static int StructuralIndex(HtmlNode parent, HtmlNode child, byte kind)
        {
            List<HtmlNode> kids = parent.Children;
            int pos = 0;
            bool reverse = (kind & 1) != 0, sameTag = (kind & 2) != 0;
            for (int i = 0; i < kids.Count; i++)
            {
                HtmlNode k = kids[reverse ? kids.Count - 1 - i : i];
                if (!IsElement(k) || (sameTag && k.Tag != child.Tag)) continue;
                if (ReferenceEquals(k, child)) return pos + 1;
                pos++;
            }
            return 0;
        }

        private static int ElementIndex1Based(HtmlNode parent, HtmlNode child)
        {
            List<HtmlNode> kids = parent.Children;
            int idx = 0;
            for (int i = 0; i < kids.Count; i++)
            {
                if (kids[i].IsText) continue;
                idx++;
                if (ReferenceEquals(kids[i], child)) return idx;
            }
            return 0;
        }

        private static bool MatchesNth(int a, int b, int pos)
        {
            if (a == 0) return pos == b;
            if (a > 0) return pos >= b && (pos - b) % a == 0;
            return pos <= b && (b - pos) % (-a) == 0;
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
            StringComparison cmp = t.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            switch (t.Op)
            {
                case '\0': return true;
                case '=': return string.Equals(v, t.Value, cmp);
                case '~': return t.Value.Length > 0 && HasWord(v, t.Value, cmp);
                case '^': return t.Value.Length > 0 && v.StartsWith(t.Value, cmp);
                case '$': return t.Value.Length > 0 && v.EndsWith(t.Value, cmp);
                case '*': return t.Value.Length > 0 && v.IndexOf(t.Value, cmp) >= 0;
                case '|': return string.Equals(v, t.Value, cmp) || (v.Length > t.Value.Length && v[t.Value.Length] == '-' && v.StartsWith(t.Value, cmp));
                default: return false;
            }
        }

        internal static bool HasWord(string list, string word, StringComparison cmp = StringComparison.Ordinal)
        {
            if (string.IsNullOrEmpty(word)) return false;
            int i = 0;
            while ((i = list.IndexOf(word, i, cmp)) >= 0)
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

        private void ApplyVars(CssComputed s, CssComputed parent)
        {
            bool hasCustom = false;
            for (int i = 0; i < _normal.Count && !hasCustom; i++)
                if (_normal[i].Property.StartsWith("--", StringComparison.Ordinal)) hasCustom = true;
            for (int i = 0; i < _important.Count && !hasCustom; i++)
                if (_important[i].Property.StartsWith("--", StringComparison.Ordinal)) hasCustom = true;
            if (!hasCustom)
                return;

            // Copy on write: elements without custom properties share their parent's map.
            s.Vars = s.Vars == null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(s.Vars, StringComparer.Ordinal);

            _rawVars.Clear();
            _varKeys.Clear();
            _visitingVars.Clear();
            _resolvedVars.Clear();

            CollectRawVars(_normal, parent.Vars);
            CollectRawVars(_important, parent.Vars);

            for (int i = 0; i < _varKeys.Count; i++)
                ResolveCustomProp(_varKeys[i], s.Vars, _rawVars, _visitingVars, _resolvedVars, out _);
        }

        private void CollectRawVars(List<CssDeclaration> decls, Dictionary<string, string> parentVars)
        {
            for (int i = 0; i < decls.Count; i++)
            {
                CssDeclaration d = decls[i];
                if (!d.Property.StartsWith("--", StringComparison.Ordinal))
                    continue;
                if (!_rawVars.ContainsKey(d.Property))
                    _varKeys.Add(d.Property);
                string trimmed = d.Value.Trim();
                if (trimmed.Equals("initial", StringComparison.OrdinalIgnoreCase))
                    _rawVars[d.Property] = null;
                else if (trimmed.Equals("inherit", StringComparison.OrdinalIgnoreCase) ||
                         trimmed.Equals("unset", StringComparison.OrdinalIgnoreCase))
                    _rawVars[d.Property] = parentVars != null && parentVars.TryGetValue(d.Property, out string pv) ? pv : null;
                else
                    _rawVars[d.Property] = d.Value;
            }
        }

        private static bool ResolveCustomProp(
            string name,
            Dictionary<string, string> sVars,
            Dictionary<string, string> rawVars,
            HashSet<string> visiting,
            HashSet<string> resolved,
            out string cycleHit)
        {
            cycleHit = null;
            if (resolved.Contains(name))
                return sVars.ContainsKey(name);
            if (!rawVars.TryGetValue(name, out string raw))
                return sVars.ContainsKey(name);
            if (visiting.Contains(name))
            {
                cycleHit = name;
                return false;
            }
            if (raw == null)
            {
                sVars.Remove(name);
                resolved.Add(name);
                return false;
            }
            if (!CssStyleSheet.ContainsVar(raw))
            {
                sVars[name] = raw;
                resolved.Add(name);
                return true;
            }
            visiting.Add(name);
            bool ok = TryResolveWithCustomResolver(raw, sVars, rawVars, visiting, resolved, 0, out string val, out cycleHit);
            visiting.Remove(name);
            if (ok)
            {
                sVars[name] = val;
                resolved.Add(name);
                return true;
            }
            sVars.Remove(name);
            resolved.Add(name);
            if (cycleHit == name)
                cycleHit = null;
            return false;
        }

        private static bool TryResolveWithCustomResolver(
            string value,
            Dictionary<string, string> sVars,
            Dictionary<string, string> rawVars,
            HashSet<string> visiting,
            HashSet<string> resolvedSet,
            int depth,
            out string result,
            out string cycleHit)
        {
            cycleHit = null;
            if (depth > 12) { result = null; return false; }
            int p = CssStyleSheet.FindVarOpen(value, 0);
            if (p < 0) { result = value; return true; }
            var sb = new StringBuilder(value.Length + 16);
            int from = 0;
            while (p >= 0)
            {
                sb.Append(value, from, p - from);
                int q = FindVarClose(value, p + 4);
                if (q < 0) { result = null; return false; }
                string inner = value.Substring(p + 4, q - (p + 4));
                int comma = FindTopLevelComma(inner);
                string name = (comma < 0 ? inner : inner.Substring(0, comma)).Trim();
                if (!name.StartsWith("--", StringComparison.Ordinal) || name.Length <= 2) { result = null; return false; }

                bool ok = ResolveCustomProp(name, sVars, rawVars, visiting, resolvedSet, out string hit);
                if (ok && sVars.TryGetValue(name, out string sub))
                {
                    sb.Append(sub);
                }
                else
                {
                    if (hit != null && visiting.Contains(hit))
                    {
                        cycleHit = hit;
                        result = null;
                        return false;
                    }
                    if (comma < 0) { result = null; return false; }
                    string fbRaw = inner.Substring(comma + 1).Trim();
                    if (!TryResolveWithCustomResolver(fbRaw, sVars, rawVars, visiting, resolvedSet, depth + 1, out string fb, out hit))
                    {
                        cycleHit = hit;
                        result = null;
                        return false;
                    }
                    sb.Append(fb);
                }
                from = q + 1;
                p = CssStyleSheet.FindVarOpen(value, from);
            }
            sb.Append(value, from, value.Length - from);
            result = sb.ToString();
            return true;
        }

        /// <summary>Replaces var(--name, fallback) references; returns false on IACVT.</summary>
        internal static bool TryResolve(string value, Dictionary<string, string> vars, int depth, out string result)
        {
            if (depth > 12) { result = null; return false; }
            int p = CssStyleSheet.FindVarOpen(value, 0);
            if (p < 0) { result = value; return true; }
            var sb = new StringBuilder(value.Length + 16);
            int from = 0;
            while (p >= 0)
            {
                sb.Append(value, from, p - from);
                int q = FindVarClose(value, p + 4);
                if (q < 0) { result = null; return false; }
                string inner = value.Substring(p + 4, q - (p + 4));
                int comma = FindTopLevelComma(inner);
                string name = (comma < 0 ? inner : inner.Substring(0, comma)).Trim();
                if (!name.StartsWith("--", StringComparison.Ordinal) || name.Length <= 2) { result = null; return false; }
                if (vars != null && vars.TryGetValue(name, out string v) && v != null)
                {
                    if (!TryResolve(v, vars, depth + 1, out string sub)) { result = null; return false; }
                    sb.Append(sub);
                }
                else if (comma >= 0)
                {
                    string fbRaw = inner.Substring(comma + 1).Trim();
                    if (!TryResolve(fbRaw, vars, depth + 1, out string fb)) { result = null; return false; }
                    sb.Append(fb);
                }
                else
                {
                    result = null;
                    return false;
                }
                from = q + 1;
                p = CssStyleSheet.FindVarOpen(value, from);
            }
            sb.Append(value, from, value.Length - from);
            result = sb.ToString();
            return true;
        }

        /// <summary>Replaces var(--name, fallback) references.</summary>
        internal static string Resolve(string value, Dictionary<string, string> vars, int depth)
            => TryResolve(value, vars, depth, out string resolved) ? resolved : string.Empty;

        private static int FindVarClose(string s, int from)
        {
            int level = 1;
            for (int i = from; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"' || c == '\'')
                {
                    char q = c;
                    i++;
                    while (i < s.Length)
                    {
                        if (s[i] == '\\') { i += 2; continue; }
                        if (s[i] == q) break;
                        i++;
                    }
                    continue;
                }
                if (c == '\\') { i++; continue; }
                if (c == '(') level++;
                else if (c == ')' && --level == 0) return i;
            }
            return -1;
        }

        private static int FindTopLevelComma(string s)
        {
            int level = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"' || c == '\'')
                {
                    char q = c;
                    i++;
                    while (i < s.Length)
                    {
                        if (s[i] == '\\') { i += 2; continue; }
                        if (s[i] == q) break;
                        i++;
                    }
                    continue;
                }
                if (c == '\\') { i++; continue; }
                if (c == '(' || c == '[') level++;
                else if ((c == ')' || c == ']') && level > 0) level--;
                else if (c == ',' && level == 0) return i;
            }
            return -1;
        }

        private readonly Dictionary<string, string> _box = new Dictionary<string, string>(StringComparer.Ordinal);

        private void Apply(CssComputed s, CssComputed parent, CssDeclaration d, ref Dictionary<string, string> box, float rootPx)
        {
            string prop = d.Property;
            if (prop.StartsWith("--", StringComparison.Ordinal))
                return;
            string resolved;
            string lv;
            if (!d.HasVar)
            {
                resolved = d.Value;
                lv = d.Lower;
            }
            else
            {
                if (_varCache.TryGetValue(d, out VarCacheEntry cached) && ReferenceEquals(cached.Vars, s.Vars))
                {
                    if (!cached.Valid)
                    {
                        ApplyUnset(s, parent, prop, ref box);
                        return;
                    }
                    resolved = cached.Resolved;
                    lv = cached.Lower;
                }
                else
                {
                    bool ok = TryResolve(d.Value, s.Vars, 0, out resolved);
                    if (!ok)
                    {
                        if (_varCache.Count < 4096)
                            _varCache[d] = new VarCacheEntry { Vars = s.Vars, Valid = false };
                        ApplyUnset(s, parent, prop, ref box);
                        return;
                    }
                    resolved = resolved.Trim();
                    lv = resolved.ToLowerInvariant();
                    if (_varCache.Count < 4096)
                        _varCache[d] = new VarCacheEntry { Vars = s.Vars, Resolved = resolved, Lower = lv, Valid = true };
                }
            }

            if (lv == "initial") { ApplyInitial(s, prop, ref box); return; }
            if (lv == "inherit") { ApplyInherit(s, parent, prop, ref box); return; }
            if (lv == "unset") { ApplyUnset(s, parent, prop, ref box); return; }

            switch (prop)
            {
                case "display":
                    switch (lv)
                    {
                        case "none": s.Display = CssDisplay.None; s.Flex = false; s.Grid = false; break;
                        case "inline-block":
                            s.Display = CssDisplay.InlineBlock;
                            s.Flex = false; s.Grid = false;
                            break;
                        case "inline": case "inline-flex": case "inline-grid": case "contents": case "inline-table":
                            s.Display = CssDisplay.Inline;
                            s.Flex = lv == "inline-flex";
                            s.Grid = false;
                            break;
                        case "block": case "flex": case "grid": case "list-item": case "flow-root": case "table":
                            s.Display = CssDisplay.Block;
                            s.Flex = lv == "flex";
                            s.Grid = lv == "grid";
                            break;
                        case "table-row": case "table-cell": case "table-row-group": case "table-header-group":
                        case "table-footer-group": case "table-column": case "table-column-group": case "table-caption":
                        case "run-in":
                            s.Display = CssDisplay.Default;
                            s.Flex = false;
                            s.Grid = false;
                            break;
                    }
                    s.Flex = lv == "flex" || lv == "inline-flex";
                    s.Grid = lv == "grid" || lv == "inline-grid";
                    s.InlineBox = lv == "inline-flex" || lv == "inline-grid";
                    break;
                case "visibility":
                    if (lv == "visible") s.Visibility = CssVisibility.Visible;
                    else if (lv == "hidden") s.Visibility = CssVisibility.Hidden;
                    else if (lv == "collapse") s.Visibility = CssVisibility.Collapse;
                    else break;
                    UpdateInvisible(s);
                    break;
                case "float":
                    if (lv == "right" || lv == "inline-end") s.Float = CssFloat.Right;
                    else if (lv == "left" || lv == "inline-start") s.Float = CssFloat.Left;
                    else if (lv == "none") s.Float = CssFloat.None;
                    break;
                case "flex-direction":
                case "flex-flow":
                    s.FlexColumn = lv.StartsWith("column", StringComparison.Ordinal);
                    (box ??= _box)[prop] = lv;
                    break;
                case "clear":
                    if (lv == "both" || lv == "left" || lv == "right" || lv == "inline-start" || lv == "inline-end") s.Clear = true;
                    else if (lv == "none") s.Clear = false;
                    break;
                case "opacity":
                {
                    float op;
                    if (lv.EndsWith("%", StringComparison.Ordinal))
                    {
                        if (!CssValues.Number(lv.Substring(0, lv.Length - 1), out float pct)) break;
                        op = pct / 100f;
                    }
                    else if (!CssValues.Number(lv, out op)) break;
                    s.Opacity = Math.Max(0f, Math.Min(1f, op));
                    UpdateInvisible(s);
                    break;
                }
                case "overflow":
                    if (TryParseOverflow(lv, out CssOverflow ov))
                    {
                        s.Overflow = ov;
                        s.OverflowX = ov;
                        s.OverflowY = ov;
                    }
                    break;
                case "overflow-x":
                    if (TryParseOverflow(lv, out CssOverflow ovx))
                    {
                        s.OverflowX = ovx;
                        s.Overflow = ovx;
                    }
                    break;
                case "overflow-y":
                    if (TryParseOverflow(lv, out CssOverflow ovy))
                    {
                        s.OverflowY = ovy;
                        s.Overflow = ovy;
                    }
                    break;
                case "z-index":
                    if (lv == "auto") { s.ZIndex = 0; s.HasZIndex = false; }
                    else if (CssValues.Number(lv, out float z) && Math.Abs(z - Math.Round(z)) < 0.001f)
                    {
                        s.ZIndex = (int)Math.Round(z);
                        s.HasZIndex = true;
                    }
                    break;
                case "color":
                    if (lv == "currentcolor") break;
                    if (CssValues.Color(lv, out uint c) && (c >> 24) >= 128) s.Color = c | 0xFF000000;
                    break;
                case "background-color":
                    if (lv == "currentcolor") s.Background = (s.Color >> 24) >= 24 ? s.Color : CssValues.Transparent;
                    else s.Background = BackgroundColor(lv, false, s.Background, out _);
                    break;
                case "background-image":
                    if (lv == "none") s.BackgroundImage = null;
                    else if (lv.IndexOf("url(", StringComparison.Ordinal) >= 0 || lv.IndexOf("gradient(", StringComparison.Ordinal) >= 0)
                        s.BackgroundImage = resolved;
                    break;
                case "background":
                {
                    if (lv == "none" || lv == "transparent")
                    {
                        s.Background = CssValues.Transparent;
                        s.BackgroundImage = null;
                        break;
                    }
                    uint bg = BackgroundColor(lv, true, s.Background, out bool foundColor);
                    string img = ExtractBackgroundImage(resolved);
                    if (foundColor)
                    {
                        s.Background = bg;
                        s.BackgroundImage = img;
                    }
                    else if (img != null)
                    {
                        s.BackgroundImage = img;
                    }
                    break;
                }
                case "box-shadow":
                    s.BoxShadow = lv == "none" ? null : (resolved.Length > 0 ? resolved : s.BoxShadow);
                    break;
                case "font-weight":
                    if (lv == "bold") s.Weight = 700;
                    else if (lv == "normal") s.Weight = 400;
                    else if (lv == "bolder") { int pw = parent.Weight > 0 ? parent.Weight : 400; s.Weight = pw < 350 ? 400 : pw < 550 ? 700 : 900; }
                    else if (lv == "lighter") { int pw = parent.Weight > 0 ? parent.Weight : 400; s.Weight = pw < 550 ? 100 : pw < 750 ? 400 : 700; }
                    else if (CssValues.Number(lv, out float w) && w >= 1f && w <= 1000f) s.Weight = (int)Math.Round(w);
                    break;
                case "font-size":
                    SetFontSize(s, parent, lv, rootPx);
                    break;
                case "font-family":
                    s.FontFamily = resolved;
                    s.Mono = IsMonoFontFamily(resolved);
                    break;
                case "font":
                    ApplyFontShorthand(s, parent, resolved, rootPx, box);
                    break;
                case "line-height":
                    if (ApplyLineHeight(s, lv, rootPx))
                        (box ??= _box)[prop] = lv;
                    break;
                case "letter-spacing":
                    if (ApplyLetterSpacing(s, lv, rootPx))
                        (box ??= _box)[prop] = lv;
                    break;
                case "word-break":
                    switch (lv)
                    {
                        case "normal": s.WordBreak = CssWordBreakMode.Normal; break;
                        case "break-all": s.WordBreak = CssWordBreakMode.BreakAll; break;
                        case "keep-all": s.WordBreak = CssWordBreakMode.KeepAll; break;
                        case "break-word": s.WordBreak = CssWordBreakMode.BreakWord; break;
                    }
                    break;
                case "overflow-wrap":
                case "word-wrap":
                    switch (lv)
                    {
                        case "normal": s.OverflowWrap = CssOverflowWrapMode.Normal; break;
                        case "break-word": s.OverflowWrap = CssOverflowWrapMode.BreakWord; break;
                        case "anywhere": s.OverflowWrap = CssOverflowWrapMode.Anywhere; break;
                    }
                    break;
                case "text-align":
                    s.Align = lv == "center" || lv == "-webkit-center" ? CssAlign.Center
                        : lv == "right" || lv == "end" ? CssAlign.Right
                        : lv == "left" || lv == "start" || lv == "justify" ? CssAlign.Left : s.Align;
                    break;
                case "text-decoration":
                case "text-decoration-line":
                {
                    CssDecoration dec = ParseDecoration(lv);
                    if (dec != CssDecoration.Default) s.Decoration = dec;
                    break;
                }
                case "white-space":
                    switch (lv)
                    {
                        case "normal": s.WhiteSpace = CssWhiteSpaceMode.Normal; s.Pre = false; break;
                        case "nowrap": s.WhiteSpace = CssWhiteSpaceMode.Nowrap; s.Pre = false; break;
                        case "pre": s.WhiteSpace = CssWhiteSpaceMode.Pre; s.Pre = true; break;
                        case "pre-wrap": s.WhiteSpace = CssWhiteSpaceMode.PreWrap; s.Pre = true; break;
                        case "pre-line": s.WhiteSpace = CssWhiteSpaceMode.PreLine; s.Pre = false; break;
                        case "break-spaces": s.WhiteSpace = CssWhiteSpaceMode.BreakSpaces; s.Pre = true; break;
                    }
                    break;
                case "list-style":
                case "list-style-type":
                    s.ListNone = lv == "none" || lv.StartsWith("none ", StringComparison.Ordinal) || lv.EndsWith(" none", StringComparison.Ordinal);
                    break;
                case "margin":
                {
                    string[] q = Sides(lv);
                    var b = box ??= _box;
                    b["margin-top"] = q[0];
                    b["margin-right"] = q[1];
                    b["margin-bottom"] = q[2];
                    b["margin-left"] = q[3];
                    b.Remove("margin");
                    break;
                }
                case "padding":
                {
                    string[] q = Sides(lv);
                    var b = box ??= _box;
                    b["padding-top"] = q[0];
                    b["padding-right"] = q[1];
                    b["padding-bottom"] = q[2];
                    b["padding-left"] = q[3];
                    b.Remove("padding");
                    break;
                }
                case "border":
                    ApplyBorderShorthand(lv, 0xF, ref box);
                    break;
                case "border-top": ApplyBorderShorthand(lv, 1, ref box); break;
                case "border-right": ApplyBorderShorthand(lv, 2, ref box); break;
                case "border-bottom": ApplyBorderShorthand(lv, 4, ref box); break;
                case "border-left": ApplyBorderShorthand(lv, 8, ref box); break;
                case "border-width":
                {
                    string[] q = Sides(lv);
                    var b = box ??= _box;
                    if (IsValidBorderWidth(q[0])) b["border-top-width"] = q[0];
                    if (IsValidBorderWidth(q[1])) b["border-right-width"] = q[1];
                    if (IsValidBorderWidth(q[2])) b["border-bottom-width"] = q[2];
                    if (IsValidBorderWidth(q[3])) b["border-left-width"] = q[3];
                    break;
                }
                case "border-style":
                {
                    string[] q = Sides(lv);
                    var b = box ??= _box;
                    if (TryParseBorderStyle(q[0], out _)) b["border-top-style"] = q[0];
                    if (TryParseBorderStyle(q[1], out _)) b["border-right-style"] = q[1];
                    if (TryParseBorderStyle(q[2], out _)) b["border-bottom-style"] = q[2];
                    if (TryParseBorderStyle(q[3], out _)) b["border-left-style"] = q[3];
                    break;
                }
                case "border-color":
                {
                    string[] q = Sides(lv);
                    var b = box ??= _box;
                    if (q[0] == "currentcolor" || CssValues.Color(q[0], out _)) b["border-top-color"] = q[0];
                    if (q[1] == "currentcolor" || CssValues.Color(q[1], out _)) b["border-right-color"] = q[1];
                    if (q[2] == "currentcolor" || CssValues.Color(q[2], out _)) b["border-bottom-color"] = q[2];
                    if (q[3] == "currentcolor" || CssValues.Color(q[3], out _)) b["border-left-color"] = q[3];
                    break;
                }
                case "border-top-width": case "border-right-width": case "border-bottom-width": case "border-left-width":
                    if (IsValidBorderWidth(lv)) (box ??= _box)[prop] = lv;
                    break;
                case "border-top-style": case "border-right-style": case "border-bottom-style": case "border-left-style":
                    if (TryParseBorderStyle(lv, out _)) (box ??= _box)[prop] = lv;
                    break;
                case "border-top-color": case "border-right-color": case "border-bottom-color": case "border-left-color":
                    if (lv == "currentcolor" || CssValues.Color(lv, out _)) (box ??= _box)[prop] = lv;
                    break;
                case "border-radius":
                {
                    int slash = lv.IndexOf('/');
                    string horiz = slash >= 0 ? lv.Substring(0, slash).Trim() : lv;
                    string[] q = Sides(horiz);
                    var b = box ??= _box;
                    b["border-top-left-radius"] = q[0];
                    b["border-top-right-radius"] = q[1];
                    b["border-bottom-right-radius"] = q[2];
                    b["border-bottom-left-radius"] = q[3];
                    break;
                }
                default:
                    (box ??= _box)[prop] = lv;
                    break;
            }
        }

        private static void UpdateInvisible(CssComputed s)
            => s.Invisible = (s.Visibility != CssVisibility.Visible) || (s.Opacity <= 0.01f);

        private static bool IsInheritedProperty(string prop)
        {
            switch (prop)
            {
                case "color":
                case "font-size":
                case "font-weight":
                case "font-family":
                case "font":
                case "text-align":
                case "visibility":
                case "white-space":
                case "list-style":
                case "list-style-type":
                case "line-height":
                case "letter-spacing":
                case "word-break":
                case "overflow-wrap":
                case "word-wrap":
                    return true;
                default:
                    return false;
            }
        }

        private void ApplyUnset(CssComputed s, CssComputed parent, string prop, ref Dictionary<string, string> box)
        {
            if (IsInheritedProperty(prop)) ApplyInherit(s, parent, prop, ref box);
            else ApplyInitial(s, prop, ref box);
        }

        private void ApplyInitial(CssComputed s, string prop, ref Dictionary<string, string> box)
        {
            switch (prop)
            {
                case "display": s.Display = CssDisplay.Default; s.Flex = false; s.Grid = false; break;
                case "visibility": s.Visibility = CssVisibility.Visible; UpdateInvisible(s); break;
                case "opacity": s.Opacity = 1f; UpdateInvisible(s); break;
                case "color": s.Color = 0; break;
                case "background-color": s.Background = CssValues.Transparent; break;
                case "background-image": s.BackgroundImage = null; break;
                case "background": s.Background = CssValues.Transparent; s.BackgroundImage = null; break;
                case "font-weight": s.Weight = 400; break;
                case "font-size":
                    s.FontPx = 16f;
                    s.FontSet = false;
                    if (s.LineHeightFactor > 0f) s.LineHeight = s.FontPx * s.LineHeightFactor;
                    break;
                case "font-family": s.Mono = false; s.FontFamily = null; break;
                case "font":
                    s.FontPx = 16f; s.FontSet = false; s.Weight = 400; s.Mono = false; s.FontFamily = null;
                    s.LineHeight = 0f; s.LineHeightFactor = 0f;
                    box?.Remove("line-height");
                    break;
                case "text-align": s.Align = CssAlign.Default; break;
                case "text-decoration": case "text-decoration-line": s.Decoration = CssDecoration.None; break;
                case "white-space": s.WhiteSpace = CssWhiteSpaceMode.Normal; s.Pre = false; break;
                case "list-style": case "list-style-type": s.ListNone = false; break;
                case "line-height": s.LineHeight = 0f; s.LineHeightFactor = 0f; box?.Remove("line-height"); break;
                case "letter-spacing": s.LetterSpacing = 0f; box?.Remove("letter-spacing"); break;
                case "word-break": s.WordBreak = CssWordBreakMode.Normal; break;
                case "overflow-wrap": case "word-wrap": s.OverflowWrap = CssOverflowWrapMode.Normal; break;
                case "float": s.Float = CssFloat.None; break;
                case "clear": s.Clear = false; break;
                case "z-index": s.ZIndex = 0; s.HasZIndex = false; break;
                case "box-shadow": s.BoxShadow = null; break;
                case "overflow": s.Overflow = CssOverflow.Visible; s.OverflowX = CssOverflow.Visible; s.OverflowY = CssOverflow.Visible; break;
                case "overflow-x": s.OverflowX = CssOverflow.Visible; s.Overflow = s.OverflowY; break;
                case "overflow-y": s.OverflowY = CssOverflow.Visible; s.Overflow = s.OverflowX; break;
                case "box-sizing": (box ??= _box)["box-sizing"] = "content-box"; break;
                case "margin":
                {
                    var b = box ??= _box;
                    b["margin-top"] = "0"; b["margin-right"] = "0"; b["margin-bottom"] = "0"; b["margin-left"] = "0";
                    b.Remove("margin");
                    break;
                }
                case "margin-top": case "margin-right": case "margin-bottom": case "margin-left":
                    (box ??= _box)[prop] = "0"; break;
                case "padding":
                {
                    var b = box ??= _box;
                    b["padding-top"] = "0"; b["padding-right"] = "0"; b["padding-bottom"] = "0"; b["padding-left"] = "0";
                    b.Remove("padding");
                    break;
                }
                case "padding-top": case "padding-right": case "padding-bottom": case "padding-left":
                    (box ??= _box)[prop] = "0"; break;
                case "border": SetBorderFields(0xF, "medium", "none", "currentcolor", ref box); break;
                case "border-top": SetBorderFields(1, "medium", "none", "currentcolor", ref box); break;
                case "border-right": SetBorderFields(2, "medium", "none", "currentcolor", ref box); break;
                case "border-bottom": SetBorderFields(4, "medium", "none", "currentcolor", ref box); break;
                case "border-left": SetBorderFields(8, "medium", "none", "currentcolor", ref box); break;
                case "border-width": SetBorderFields(0xF, "medium", null, null, ref box); break;
                case "border-style": SetBorderFields(0xF, null, "none", null, ref box); break;
                case "border-color": SetBorderFields(0xF, null, null, "currentcolor", ref box); break;
                case "border-top-width": case "border-right-width": case "border-bottom-width": case "border-left-width":
                    (box ??= _box)[prop] = "medium"; break;
                case "border-top-style": case "border-right-style": case "border-bottom-style": case "border-left-style":
                    (box ??= _box)[prop] = "none"; break;
                case "border-top-color": case "border-right-color": case "border-bottom-color": case "border-left-color":
                    (box ??= _box)[prop] = "currentcolor"; break;
                case "border-radius":
                {
                    var b = box ??= _box;
                    b["border-top-left-radius"] = "0"; b["border-top-right-radius"] = "0";
                    b["border-bottom-right-radius"] = "0"; b["border-bottom-left-radius"] = "0";
                    break;
                }
                case "border-top-left-radius": case "border-top-right-radius": case "border-bottom-right-radius": case "border-bottom-left-radius":
                    (box ??= _box)[prop] = "0"; break;
                case "width": case "height": case "left": case "top": case "right": case "bottom": case "clip":
                case "flex-basis": case "align-self": case "justify-self":
                case "grid-column": case "grid-row": case "grid-area":
                case "grid-column-start": case "grid-column-end": case "grid-row-start": case "grid-row-end":
                case "grid-auto-rows": case "grid-auto-columns":
                    (box ??= _box)[prop] = "auto"; break;
                case "min-width": case "min-height":
                case "flex-grow": case "order": case "gap": case "row-gap": case "column-gap":
                case "grid-gap": case "grid-row-gap": case "grid-column-gap":
                    (box ??= _box)[prop] = "0"; break;
                case "max-width": case "max-height": case "clip-path":
                case "grid-template-columns": case "grid-template-rows": case "grid-template-areas": case "grid-template":
                    (box ??= _box)[prop] = "none"; break;
                case "position": (box ??= _box)["position"] = "static"; break;
                case "flex-direction": s.FlexColumn = false; (box ??= _box)["flex-direction"] = "row"; break;
                case "flex-wrap": (box ??= _box)["flex-wrap"] = "nowrap"; break;
                case "flex-flow": s.FlexColumn = false; (box ??= _box)["flex-direction"] = "row"; box["flex-wrap"] = "nowrap"; break;
                case "flex": (box ??= _box)["flex"] = "initial"; break;
                case "flex-shrink": (box ??= _box)["flex-shrink"] = "1"; break;
                case "justify-content": case "align-items": case "align-content": case "justify-items":
                case "place-items": case "place-content": case "place-self":
                    (box ??= _box)[prop] = "normal"; break;
                case "grid-auto-flow": (box ??= _box)["grid-auto-flow"] = "row"; break;
            }
        }

        private void ApplyInherit(CssComputed s, CssComputed parent, string prop, ref Dictionary<string, string> box)
        {
            switch (prop)
            {
                case "color": s.Color = parent.Color; break;
                case "background-color": s.Background = parent.Background; break;
                case "background-image": s.BackgroundImage = parent.BackgroundImage; break;
                case "background": s.Background = parent.Background; s.BackgroundImage = parent.BackgroundImage; break;
                case "font-size":
                    s.FontPx = parent.FontPx;
                    s.FontSet = parent.FontSet;
                    if (s.LineHeightFactor > 0f) s.LineHeight = s.FontPx * s.LineHeightFactor;
                    break;
                case "font-weight": s.Weight = parent.Weight; break;
                case "font-family": s.Mono = parent.Mono; s.FontFamily = parent.FontFamily; break;
                case "font":
                    s.FontPx = parent.FontPx; s.FontSet = parent.FontSet; s.Weight = parent.Weight;
                    s.Mono = parent.Mono; s.FontFamily = parent.FontFamily;
                    s.LineHeight = parent.LineHeight; s.LineHeightFactor = parent.LineHeightFactor;
                    box?.Remove("line-height");
                    break;
                case "text-align": s.Align = parent.Align; break;
                case "text-decoration": case "text-decoration-line": s.Decoration = parent.Decoration; break;
                case "display": s.Display = parent.Display; s.Flex = parent.Flex; s.Grid = parent.Grid; break;
                case "visibility": s.Visibility = parent.Visibility; UpdateInvisible(s); break;
                case "opacity": s.Opacity = parent.Opacity; UpdateInvisible(s); break;
                case "white-space": s.WhiteSpace = parent.WhiteSpace; s.Pre = parent.Pre; break;
                case "list-style": case "list-style-type": s.ListNone = parent.ListNone; break;
                case "line-height":
                    s.LineHeight = parent.LineHeight;
                    s.LineHeightFactor = parent.LineHeightFactor;
                    box?.Remove("line-height");
                    break;
                case "letter-spacing":
                    s.LetterSpacing = parent.LetterSpacing;
                    box?.Remove("letter-spacing");
                    break;
                case "word-break": s.WordBreak = parent.WordBreak; break;
                case "overflow-wrap": case "word-wrap": s.OverflowWrap = parent.OverflowWrap; break;
                case "float": s.Float = parent.Float; break;
                case "clear": s.Clear = parent.Clear; break;
                case "z-index": s.ZIndex = parent.ZIndex; s.HasZIndex = parent.HasZIndex; break;
                case "box-shadow": s.BoxShadow = parent.BoxShadow; break;
                case "overflow": s.Overflow = parent.Overflow; s.OverflowX = parent.OverflowX; s.OverflowY = parent.OverflowY; break;
                case "overflow-x": s.OverflowX = parent.OverflowX; s.Overflow = parent.OverflowX; break;
                case "overflow-y": s.OverflowY = parent.OverflowY; s.Overflow = parent.OverflowY; break;
                case "box-sizing": (box ??= _box)["box-sizing"] = parent.BorderBox ? "border-box" : "content-box"; break;
                case "margin":
                {
                    var b = box ??= _box;
                    b["margin-top"] = parent.MarginTop >= 0 ? parent.MarginTop + "px" : "0";
                    b["margin-right"] = parent.MarginRight >= 0 ? parent.MarginRight + "px" : "0";
                    b["margin-bottom"] = parent.MarginBottom >= 0 ? parent.MarginBottom + "px" : "0";
                    b["margin-left"] = parent.MarginLeft >= 0 ? parent.MarginLeft + "px" : "0";
                    b.Remove("margin");
                    break;
                }
                case "margin-top": (box ??= _box)["margin-top"] = parent.MarginTop >= 0 ? parent.MarginTop + "px" : "0"; break;
                case "margin-right": (box ??= _box)["margin-right"] = parent.MarginRight >= 0 ? parent.MarginRight + "px" : "0"; break;
                case "margin-bottom": (box ??= _box)["margin-bottom"] = parent.MarginBottom >= 0 ? parent.MarginBottom + "px" : "0"; break;
                case "margin-left": (box ??= _box)["margin-left"] = parent.MarginLeft >= 0 ? parent.MarginLeft + "px" : "0"; break;
                case "padding":
                {
                    var b = box ??= _box;
                    b["padding-top"] = parent.PadTop + "px";
                    b["padding-right"] = parent.PadRight + "px";
                    b["padding-bottom"] = parent.PadBottom + "px";
                    b["padding-left"] = parent.PadLeft + "px";
                    b.Remove("padding");
                    break;
                }
                case "padding-top": (box ??= _box)["padding-top"] = parent.PadTop + "px"; break;
                case "padding-right": (box ??= _box)["padding-right"] = parent.PadRight + "px"; break;
                case "padding-bottom": (box ??= _box)["padding-bottom"] = parent.PadBottom + "px"; break;
                case "padding-left": (box ??= _box)["padding-left"] = parent.PadLeft + "px"; break;
                case "width": (box ??= _box)["width"] = parent.Width >= 0 ? parent.Width + "px" : "auto"; break;
                case "min-width": (box ??= _box)["min-width"] = parent.MinWidth >= 0 ? parent.MinWidth + "px" : "0"; break;
                case "max-width": (box ??= _box)["max-width"] = parent.MaxWidth >= 0 ? parent.MaxWidth + "px" : "none"; break;
                case "height": (box ??= _box)["height"] = parent.Height >= 0 ? parent.Height + "px" : "auto"; break;
                case "min-height": (box ??= _box)["min-height"] = parent.MinHeight >= 0 ? parent.MinHeight + "px" : "0"; break;
                case "max-height": (box ??= _box)["max-height"] = parent.MaxHeight >= 0 ? parent.MaxHeight + "px" : "none"; break;
                case "position": (box ??= _box)["position"] = PositionName(parent.Position); break;
                case "left": (box ??= _box)["left"] = parent.Left != int.MinValue ? parent.Left + "px" : "auto"; break;
                case "top": (box ??= _box)["top"] = parent.Top != int.MinValue ? parent.Top + "px" : "auto"; break;
                case "right": (box ??= _box)["right"] = parent.Right != int.MinValue ? parent.Right + "px" : "auto"; break;
                case "bottom": (box ??= _box)["bottom"] = parent.Bottom != int.MinValue ? parent.Bottom + "px" : "auto"; break;
                case "border":
                    InheritBorderSide("top", parent.BorderTop, true, true, true, ref box);
                    InheritBorderSide("right", parent.BorderRight, true, true, true, ref box);
                    InheritBorderSide("bottom", parent.BorderBottom, true, true, true, ref box);
                    InheritBorderSide("left", parent.BorderLeft, true, true, true, ref box);
                    break;
                case "border-top": InheritBorderSide("top", parent.BorderTop, true, true, true, ref box); break;
                case "border-right": InheritBorderSide("right", parent.BorderRight, true, true, true, ref box); break;
                case "border-bottom": InheritBorderSide("bottom", parent.BorderBottom, true, true, true, ref box); break;
                case "border-left": InheritBorderSide("left", parent.BorderLeft, true, true, true, ref box); break;
                case "border-width":
                    InheritBorderSide("top", parent.BorderTop, true, false, false, ref box);
                    InheritBorderSide("right", parent.BorderRight, true, false, false, ref box);
                    InheritBorderSide("bottom", parent.BorderBottom, true, false, false, ref box);
                    InheritBorderSide("left", parent.BorderLeft, true, false, false, ref box);
                    break;
                case "border-style":
                    InheritBorderSide("top", parent.BorderTop, false, true, false, ref box);
                    InheritBorderSide("right", parent.BorderRight, false, true, false, ref box);
                    InheritBorderSide("bottom", parent.BorderBottom, false, true, false, ref box);
                    InheritBorderSide("left", parent.BorderLeft, false, true, false, ref box);
                    break;
                case "border-color":
                    InheritBorderSide("top", parent.BorderTop, false, false, true, ref box);
                    InheritBorderSide("right", parent.BorderRight, false, false, true, ref box);
                    InheritBorderSide("bottom", parent.BorderBottom, false, false, true, ref box);
                    InheritBorderSide("left", parent.BorderLeft, false, false, true, ref box);
                    break;
                case "border-top-width": InheritBorderSide("top", parent.BorderTop, true, false, false, ref box); break;
                case "border-right-width": InheritBorderSide("right", parent.BorderRight, true, false, false, ref box); break;
                case "border-bottom-width": InheritBorderSide("bottom", parent.BorderBottom, true, false, false, ref box); break;
                case "border-left-width": InheritBorderSide("left", parent.BorderLeft, true, false, false, ref box); break;
                case "border-top-style": InheritBorderSide("top", parent.BorderTop, false, true, false, ref box); break;
                case "border-right-style": InheritBorderSide("right", parent.BorderRight, false, true, false, ref box); break;
                case "border-bottom-style": InheritBorderSide("bottom", parent.BorderBottom, false, true, false, ref box); break;
                case "border-left-style": InheritBorderSide("left", parent.BorderLeft, false, true, false, ref box); break;
                case "border-top-color": InheritBorderSide("top", parent.BorderTop, false, false, true, ref box); break;
                case "border-right-color": InheritBorderSide("right", parent.BorderRight, false, false, true, ref box); break;
                case "border-bottom-color": InheritBorderSide("bottom", parent.BorderBottom, false, false, true, ref box); break;
                case "border-left-color": InheritBorderSide("left", parent.BorderLeft, false, false, true, ref box); break;
                case "border-radius":
                {
                    var b = box ??= _box;
                    b["border-top-left-radius"] = parent.BorderRadiusTL + "px";
                    b["border-top-right-radius"] = parent.BorderRadiusTR + "px";
                    b["border-bottom-right-radius"] = parent.BorderRadiusBR + "px";
                    b["border-bottom-left-radius"] = parent.BorderRadiusBL + "px";
                    break;
                }
                case "border-top-left-radius": (box ??= _box)[prop] = parent.BorderRadiusTL + "px"; break;
                case "border-top-right-radius": (box ??= _box)[prop] = parent.BorderRadiusTR + "px"; break;
                case "border-bottom-right-radius": (box ??= _box)[prop] = parent.BorderRadiusBR + "px"; break;
                case "border-bottom-left-radius": (box ??= _box)[prop] = parent.BorderRadiusBL + "px"; break;
                case "flex-direction":
                    s.FlexColumn = parent.FlexColumn;
                    (box ??= _box)["flex-direction"] = parent.Fx != null ? DirName(parent.Fx.Dir) : (parent.FlexColumn ? "column" : "row");
                    break;
                case "flex-flow":
                    s.FlexColumn = parent.FlexColumn;
                    (box ??= _box)["flex-direction"] = parent.Fx != null ? DirName(parent.Fx.Dir) : (parent.FlexColumn ? "column" : "row");
                    box["flex-wrap"] = parent.Fx != null ? WrapName(parent.Fx.Wrap) : "nowrap";
                    break;
                case "flex-wrap":
                    (box ??= _box)[prop] = parent.Fx != null ? WrapName(parent.Fx.Wrap) : "nowrap";
                    break;
                case "flex-grow":
                    (box ??= _box)[prop] = (parent.Fx?.Grow ?? 0f).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case "flex-shrink":
                    (box ??= _box)[prop] = (parent.Fx?.Shrink ?? 1f).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case "flex-basis":
                    (box ??= _box)[prop] = parent.Fx?.Basis ?? "auto";
                    break;
                case "order":
                    (box ??= _box)[prop] = (parent.Fx?.Order ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case "row-gap": case "grid-row-gap":
                    (box ??= _box)[prop] = (parent.Fx?.RowGap ?? 0) + "px";
                    break;
                case "column-gap": case "grid-column-gap":
                    (box ??= _box)[prop] = (parent.Fx?.ColGap ?? 0) + "px";
                    break;
                case "gap": case "grid-gap":
                    (box ??= _box)[prop] = (parent.Fx?.RowGap ?? 0) + "px " + (parent.Fx?.ColGap ?? 0) + "px";
                    break;
            }
        }

        private void InheritBorderSide(string side, CssBorderSide src, bool w, bool st, bool c, ref Dictionary<string, string> box)
        {
            var b = box ??= _box;
            if (w) b["border-" + side + "-width"] = src.Style == CssBorderStyle.None || src.Style == CssBorderStyle.Hidden ? "0px" : src.Width + "px";
            if (st) b["border-" + side + "-style"] = BorderStyleName(src.Style);
            if (c) b["border-" + side + "-color"] = src.Color != 0 ? ColorToHexRgba(src.Color) : "currentcolor";
        }

        private static string ColorToHexRgba(uint argb)
        {
            uint a = (argb >> 24) & 0xFF;
            uint r = (argb >> 16) & 0xFF;
            uint g = (argb >> 8) & 0xFF;
            uint b = argb & 0xFF;
            return "#" + r.ToString("x2") + g.ToString("x2") + b.ToString("x2") + a.ToString("x2");
        }

        private static string PositionName(CssPosition pos)
        {
            switch (pos)
            {
                case CssPosition.Relative: return "relative";
                case CssPosition.Absolute: return "absolute";
                case CssPosition.Fixed: return "fixed";
                case CssPosition.Sticky: return "sticky";
                default: return "static";
            }
        }

        private static string DirName(byte dir) => dir == 1 ? "row-reverse" : dir == 2 ? "column" : dir == 3 ? "column-reverse" : "row";
        private static string WrapName(byte wrap) => wrap == 1 ? "wrap" : wrap == 2 ? "wrap-reverse" : "nowrap";

        private static string BorderStyleName(CssBorderStyle st)
        {
            switch (st)
            {
                case CssBorderStyle.Hidden: return "hidden";
                case CssBorderStyle.Solid: return "solid";
                case CssBorderStyle.Dotted: return "dotted";
                case CssBorderStyle.Dashed: return "dashed";
                case CssBorderStyle.Double: return "double";
                case CssBorderStyle.Groove: return "groove";
                case CssBorderStyle.Ridge: return "ridge";
                case CssBorderStyle.Inset: return "inset";
                case CssBorderStyle.Outset: return "outset";
                default: return "none";
            }
        }

        private static bool TryParseBorderStyle(string s, out CssBorderStyle st)
        {
            switch (s)
            {
                case "none": st = CssBorderStyle.None; return true;
                case "hidden": st = CssBorderStyle.Hidden; return true;
                case "solid": st = CssBorderStyle.Solid; return true;
                case "dotted": st = CssBorderStyle.Dotted; return true;
                case "dashed": st = CssBorderStyle.Dashed; return true;
                case "double": st = CssBorderStyle.Double; return true;
                case "groove": st = CssBorderStyle.Groove; return true;
                case "ridge": st = CssBorderStyle.Ridge; return true;
                case "inset": st = CssBorderStyle.Inset; return true;
                case "outset": st = CssBorderStyle.Outset; return true;
                default: st = CssBorderStyle.None; return false;
            }
        }

        private static bool IsValidBorderWidth(string s)
        {
            if (s == "thin" || s == "medium" || s == "thick") return true;
            return CssValues.TryLengthPxFloat(s, 16f, 16f, -1, out float px) && px >= 0f;
        }

        private void ApplyBorderShorthand(string lv, int sideMask, ref Dictionary<string, string> box)
        {
            if (lv == "none" || lv == "0")
            {
                SetBorderFields(sideMask, "0", "none", "currentcolor", ref box);
                return;
            }
            List<string> tokens = SplitTopLevelSpaces(lv);
            if (tokens.Count == 0 || tokens.Count > 3) return;
            string width = null, style = null, color = null;
            for (int i = 0; i < tokens.Count; i++)
            {
                string t = tokens[i];
                if (style == null && TryParseBorderStyle(t, out _)) { style = t; continue; }
                if (width == null && IsValidBorderWidth(t)) { width = t; continue; }
                if (color == null && (t == "currentcolor" || CssValues.Color(t, out _))) { color = t; continue; }
                return; // unsupported or duplicate token: leave prior border intact
            }
            SetBorderFields(sideMask, width ?? "medium", style ?? "none", color ?? "currentcolor", ref box);
        }

        private void SetBorderFields(int sideMask, string width, string style, string color, ref Dictionary<string, string> box)
        {
            var b = box ??= _box;
            if ((sideMask & 1) != 0) SetBorderSide(b, "top", width, style, color);
            if ((sideMask & 2) != 0) SetBorderSide(b, "right", width, style, color);
            if ((sideMask & 4) != 0) SetBorderSide(b, "bottom", width, style, color);
            if ((sideMask & 8) != 0) SetBorderSide(b, "left", width, style, color);
        }

        private static void SetBorderSide(Dictionary<string, string> b, string side, string width, string style, string color)
        {
            if (width != null) b["border-" + side + "-width"] = width;
            if (style != null) b["border-" + side + "-style"] = style;
            if (color != null) b["border-" + side + "-color"] = color;
        }

        private static bool TryParseOverflow(string lv, out CssOverflow ov)
        {
            switch (lv)
            {
                case "visible": ov = CssOverflow.Visible; return true;
                case "hidden": ov = CssOverflow.Hidden; return true;
                case "scroll": ov = CssOverflow.Scroll; return true;
                case "auto": ov = CssOverflow.Auto; return true;
                case "clip": ov = CssOverflow.Clip; return true;
                default: ov = CssOverflow.Visible; return false;
            }
        }

        private static CssDecoration ParseDecoration(string lv)
        {
            CssDecoration flags = CssDecoration.Default;
            foreach (string part in SplitTopLevelSpaces(lv))
            {
                if (part == "none") return CssDecoration.None;
                if (part == "underline") flags |= CssDecoration.Underline;
                else if (part == "line-through") flags |= CssDecoration.LineThrough;
                else if (part == "overline") flags |= CssDecoration.Overline;
            }
            return flags;
        }

        private static uint BackgroundColor(string v, bool shorthand, uint current, out bool foundColor)
        {
            foundColor = false;
            if (!shorthand)
            {
                if (CssValues.Color(v, out uint c))
                {
                    foundColor = true;
                    return (c >> 24) >= 24 ? c : CssValues.Transparent;
                }
                return current;
            }
            if (v == "none" || v == "transparent") { foundColor = true; return CssValues.Transparent; }
            // The colour of a "background" shorthand is one of its top-level space/comma-separated parts.
            foreach (string layer in CssStyleSheet.SplitTopLevel(v, ','))
            {
                foreach (string part in SplitTopLevelSpaces(layer))
                {
                    string t = part.Trim();
                    if (t.Length == 0 || t == "/" || t.StartsWith("url(", StringComparison.Ordinal) || t.Contains("gradient("))
                        continue;
                    if (CssValues.Color(t, out uint c))
                    {
                        foundColor = true;
                        return (c >> 24) >= 24 ? c : CssValues.Transparent;
                    }
                }
            }
            return current;
        }

        private static string ExtractBackgroundImage(string resolved)
        {
            if (string.IsNullOrEmpty(resolved)) return null;
            StringBuilder sb = null;
            foreach (string layer in CssStyleSheet.SplitTopLevel(resolved, ','))
            {
                foreach (string part in SplitTopLevelSpaces(layer))
                {
                    string t = part.Trim();
                    if (t.StartsWith("url(", StringComparison.OrdinalIgnoreCase) ||
                        t.IndexOf("gradient(", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (sb == null) sb = new StringBuilder(t);
                        else { sb.Append(", ").Append(t); }
                    }
                }
            }
            return sb?.ToString();
        }

        private static bool SetFontSize(CssComputed s, CssComputed parent, string v, float rootPx)
        {
            if (!TryParseFontSize(v, parent, rootPx, out float px))
                return false;
            s.FontPx = px;
            s.FontSet = true;
            if (s.LineHeightFactor > 0f)
                s.LineHeight = s.FontPx * s.LineHeightFactor;
            return true;
        }

        private static bool TryParseFontSize(string v, CssComputed parent, float rootPx, out float px)
        {
            px = 0f;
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
                        if (!CssValues.Number(v.Substring(0, v.Length - 1), out float pct) || pct <= 0f) return false;
                        px = parent.FontPx * pct / 100f;
                    }
                    else
                    {
                        if (!CssValues.TryLengthPxFloat(v, parent.FontPx, rootPx, -1, out float fpx) || fpx <= 0f) return false;
                        px = fpx;
                    }
                    break;
            }
            px = Math.Max(6, Math.Min(96, px));
            return true;
        }

        private static bool ApplyLineHeight(CssComputed s, string v, float rootPx)
        {
            if (v == "normal")
            {
                s.LineHeight = 0f;
                s.LineHeightFactor = 0f;
                return true;
            }
            if (CssValues.Number(v, out float mult) && mult >= 0f)
            {
                s.LineHeightFactor = mult;
                s.LineHeight = s.FontPx * mult;
                return true;
            }
            if (v.EndsWith("%", StringComparison.Ordinal))
            {
                if (!CssValues.Number(v.Substring(0, v.Length - 1), out float pct) || pct < 0f) return false;
                s.LineHeightFactor = 0f;
                s.LineHeight = s.FontPx * pct / 100f;
                return true;
            }
            if (CssValues.TryLengthPxFloat(v, s.FontPx, rootPx, -1, out float px) && px >= 0f)
            {
                s.LineHeightFactor = 0f;
                s.LineHeight = px;
                return true;
            }
            return false;
        }

        private static bool ApplyLetterSpacing(CssComputed s, string v, float rootPx)
        {
            if (v == "normal")
            {
                s.LetterSpacing = 0f;
                return true;
            }
            if (CssValues.TryLengthPxFloat(v, s.FontPx, rootPx, -1, out float px))
            {
                s.LetterSpacing = px;
                return true;
            }
            return false;
        }

        private static bool IsMonoFontFamily(string family)
        {
            if (string.IsNullOrEmpty(family)) return false;
            foreach (string raw in CssStyleSheet.SplitTopLevel(family, ','))
            {
                string f = raw.Trim();
                if (f.Length >= 2 && ((f[0] == '"' && f[f.Length - 1] == '"') || (f[0] == '\'' && f[f.Length - 1] == '\'')))
                    f = f.Substring(1, f.Length - 2);
                f = f.Trim().ToLowerInvariant();
                if (f.Length == 0) continue;
                if (f == "monospace" || f.Contains("monospace") || f.Contains("courier") ||
                    f.Contains("consolas") || f.Contains("menlo") || f.Contains("monaco") ||
                    f.Contains("fira code") || f.Contains("jetbrains mono") || f.Contains("source code") ||
                    f.Contains("sf mono") || f.Contains("cascadia") || f.Contains("inconsolata") ||
                    f.EndsWith(" mono", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static void ApplyFontShorthand(CssComputed s, CssComputed parent, string resolved, float rootPx, Dictionary<string, string> box)
        {
            List<string> tokens = SplitTopLevelSpaces(resolved);
            if (tokens.Count == 0) return;
            if (tokens.Count == 1)
            {
                string single = tokens[0].ToLowerInvariant();
                if (single == "caption" || single == "icon" || single == "menu" ||
                    single == "message-box" || single == "small-caption" || single == "status-bar")
                    return;
            }

            int weight = 400;
            bool hasWeight = false;
            bool sizeFound = false;
            float sizeVal = 16f;
            string lhTok = null;
            int familyStart = tokens.Count;

            for (int i = 0; i < tokens.Count; i++)
            {
                string rawTok = tokens[i];
                if (rawTok[0] == '"' || rawTok[0] == '\'') return; // quoted token cannot precede font-size
                string t = rawTok.ToLowerInvariant();
                if (t == "normal" || t == "italic" || t == "oblique" || t == "small-caps" ||
                    t == "condensed" || t == "expanded" || t == "semi-condensed" || t == "semi-expanded" ||
                    t == "extra-condensed" || t == "extra-expanded" || t == "ultra-condensed" || t == "ultra-expanded")
                    continue;
                if (t == "bold" || t == "bolder") { weight = 700; hasWeight = true; continue; }
                if (t == "lighter") { weight = 300; hasWeight = true; continue; }
                if (CssValues.Number(t, out float wn) && wn >= 1f && wn <= 1000f)
                {
                    weight = (int)Math.Round(wn);
                    hasWeight = true;
                    continue;
                }

                int slash = t.IndexOf('/');
                string sizeTok = slash >= 0 ? t.Substring(0, slash) : t;
                if (!TryParseFontSize(sizeTok, parent, rootPx, out sizeVal))
                    return;
                sizeFound = true;
                if (slash >= 0)
                {
                    string afterSlash = t.Substring(slash + 1);
                    if (afterSlash.Length > 0) lhTok = afterSlash;
                    else if (i + 1 < tokens.Count) lhTok = tokens[++i].ToLowerInvariant();
                }
                else if (i + 1 < tokens.Count)
                {
                    string next = tokens[i + 1].ToLowerInvariant();
                    if (next == "/")
                    {
                        if (i + 2 < tokens.Count) { lhTok = tokens[i + 2].ToLowerInvariant(); i += 2; }
                    }
                    else if (next.StartsWith("/", StringComparison.Ordinal) && next.Length > 1)
                    {
                        lhTok = next.Substring(1);
                        i++;
                    }
                }
                familyStart = i + 1;
                break;
            }

            if (!sizeFound)
                return;

            s.Weight = hasWeight ? weight : 400;
            s.FontPx = sizeVal;
            s.FontSet = true;
            s.LineHeightFactor = 0f;
            s.LineHeight = 0f;
            box?.Remove("line-height");
            if (lhTok != null)
                ApplyLineHeight(s, lhTok, rootPx);

            if (familyStart < tokens.Count)
            {
                var sb = new StringBuilder();
                for (int i = familyStart; i < tokens.Count; i++)
                {
                    if (i > familyStart) sb.Append(' ');
                    sb.Append(tokens[i]);
                }
                string fam = sb.ToString().Trim();
                s.FontFamily = fam.Length > 0 ? fam : null;
                s.Mono = IsMonoFontFamily(s.FontFamily);
            }
            else
            {
                s.FontFamily = null;
                s.Mono = false;
            }
        }

        /// <summary>Margins, padding, width, borders, radius and positioning, from this element's own declarations.</summary>
        private static void FinishBox(CssComputed s, Dictionary<string, string> p, CssComputed parent)
        {
            if (p == null)
                return;
            if (s.Flex || s.Grid || parent.Flex || parent.Grid || CssFlexData.HasFlexKey(p))
                s.Fx = CssFlexData.Parse(p, s);
            float fp = s.FontPx;
            float rp = s.RootFontPx > 0f ? s.RootFontPx : 16f;

            if (p.TryGetValue("line-height", out string lh))
                ApplyLineHeight(s, lh, rp);
            if (p.TryGetValue("letter-spacing", out string ls))
                ApplyLetterSpacing(s, ls, rp);

            int top = -1, bottom = -1, left = -1, right = -1;
            int padLeft = 0, padRight = 0, padTop = 0, padBottom = 0;
            bool autoLeft = false, autoRight = false;
            if (p.TryGetValue("margin-top", out string v)) top = CssValues.LengthPx(v, fp, rp, top);
            if (p.TryGetValue("margin-bottom", out v)) bottom = CssValues.LengthPx(v, fp, rp, bottom);
            if (p.TryGetValue("margin-left", out v)) { autoLeft = v == "auto"; left = autoLeft ? -1 : CssValues.LengthPx(v, fp, rp, -1); }
            if (p.TryGetValue("margin-right", out v)) { autoRight = v == "auto"; right = autoRight ? -1 : CssValues.LengthPx(v, fp, rp, -1); }
            if (p.TryGetValue("padding-left", out v)) padLeft = Math.Max(0, CssValues.LengthPx(v, fp, rp, 0));
            if (p.TryGetValue("padding-right", out v)) padRight = Math.Max(0, CssValues.LengthPx(v, fp, rp, 0));
            if (p.TryGetValue("padding-top", out v)) padTop = Math.Max(0, CssValues.LengthPx(v, fp, rp, 0));
            if (p.TryGetValue("padding-bottom", out v)) padBottom = Math.Max(0, CssValues.LengthPx(v, fp, rp, 0));

            s.MarginTop = top < 0 ? -1 : Math.Min(top, 48);
            s.MarginBottom = bottom < 0 ? -1 : Math.Min(bottom, 48);
            s.MarginLeft = left < 0 ? -1 : left;
            s.MarginRight = right < 0 ? -1 : right;
            int indentMargin = left > 0 ? left : 0;
            s.Indent = Math.Max(0, Math.Min(indentMargin, 80)) + Math.Max(0, Math.Min(padLeft, 48));
            s.PadTop = Math.Max(0, Math.Min(padTop, 32));
            s.PadBottom = Math.Max(0, Math.Min(padBottom, 32));
            s.PadLeft = padLeft;
            s.PadRight = padRight;
            s.CenterBox = autoLeft && autoRight;
            s.MarginLeftAuto = autoLeft; s.MarginRightAuto = autoRight;
            s.MarginLeftSet = p.ContainsKey("margin-left"); s.MarginRightSet = p.ContainsKey("margin-right");
            if (s.MarginLeftSet && !autoLeft && left < 0 && p.TryGetValue("margin-left", out string ml) && CssValues.TryLengthPxFloat(ml, fp, rp, -1, out _)) s.MarginLeft = Math.Max(-160, left);
            if (s.MarginRightSet && !autoRight && right < 0 && p.TryGetValue("margin-right", out string mr) && CssValues.TryLengthPxFloat(mr, fp, rp, -1, out _)) s.MarginRight = Math.Max(-160, right);
            s.MarginLeftSpec = DeferredLength(p, "margin-left"); s.MarginRightSpec = DeferredLength(p, "margin-right");
            s.MarginTopSpec = DeferredLength(p, "margin-top"); s.MarginBottomSpec = DeferredLength(p, "margin-bottom");
            s.PadLeftSpec = DeferredLength(p, "padding-left"); s.PadRightSpec = DeferredLength(p, "padding-right");
            s.PadTopSpec = DeferredLength(p, "padding-top"); s.PadBottomSpec = DeferredLength(p, "padding-bottom");
            s.WidthSet = p.ContainsKey("width"); s.MinWidthSet = p.ContainsKey("min-width"); s.MaxWidthSet = p.ContainsKey("max-width");
            s.HeightSet = p.ContainsKey("height"); s.MinHeightSet = p.ContainsKey("min-height"); s.MaxHeightSet = p.ContainsKey("max-height");
            s.WidthSpec = DeferredLength(p, "width"); s.MinWidthSpec = DeferredLength(p, "min-width"); s.MaxWidthSpec = DeferredLength(p, "max-width");
            s.HeightSpec = DeferredLength(p, "height"); s.MinHeightSpec = DeferredLength(p, "min-height"); s.MaxHeightSpec = DeferredLength(p, "max-height");
            if (p.TryGetValue("box-sizing", out v))
                s.BorderBox = v == "border-box";

            int width = -1, minWidth = -1, maxWidth = -1;
            if (p.TryGetValue("width", out v)) width = CssValues.LengthPx(v, fp, rp, -1);
            if (p.TryGetValue("max-width", out v))
            {
                int mw = CssValues.LengthPx(v, fp, rp, -1);
                if (mw >= 0) maxWidth = mw;
                if (mw > 0 && (width < 0 || mw < width)) width = mw;
            }
            if (p.TryGetValue("min-width", out v))
            {
                int mnw = CssValues.LengthPx(v, fp, rp, -1);
                if (mnw >= 0) minWidth = mnw;
                if (width >= 0 && mnw > width) width = mnw;
            }
            s.Width = width;
            s.MinWidth = minWidth;
            s.MaxWidth = maxWidth;

            int height = -1, minHeight = -1, maxHeight = -1;
            if (p.TryGetValue("height", out v)) height = CssValues.LengthPx(v, fp, rp, -1);
            if (p.TryGetValue("max-height", out v))
            {
                int mh = CssValues.LengthPx(v, fp, rp, -1);
                if (mh >= 0) maxHeight = mh;
                if (mh >= 0 && height > mh) height = mh;
            }
            if (p.TryGetValue("min-height", out v))
            {
                int mnh = CssValues.LengthPx(v, fp, rp, -1);
                if (mnh >= 0) minHeight = mnh;
                if (height >= 0 && mnh > height) height = mnh;
            }
            s.Height = height;
            s.MinHeight = minHeight;
            s.MaxHeight = maxHeight;

            s.BorderTop = ResolveBorderSide(p, "top", fp, rp, s.Color);
            s.BorderRight = ResolveBorderSide(p, "right", fp, rp, s.Color);
            s.BorderBottom = ResolveBorderSide(p, "bottom", fp, rp, s.Color);
            s.BorderLeft = ResolveBorderSide(p, "left", fp, rp, s.Color);

            int radBasis = s.Width > 0 ? s.Width : -1;
            s.BorderRadiusTL = ResolveRadius(p, "border-top-left-radius", fp, rp, radBasis);
            s.BorderRadiusTR = ResolveRadius(p, "border-top-right-radius", fp, rp, radBasis);
            s.BorderRadiusBR = ResolveRadius(p, "border-bottom-right-radius", fp, rp, radBasis);
            s.BorderRadiusBL = ResolveRadius(p, "border-bottom-left-radius", fp, rp, radBasis);

            if (p.TryGetValue("position", out string pos))
            {
                switch (pos)
                {
                    case "relative": s.Position = CssPosition.Relative; break;
                    case "absolute": s.Position = CssPosition.Absolute; break;
                    case "fixed": s.Position = CssPosition.Fixed; break;
                    case "sticky": s.Position = CssPosition.Sticky; break;
                    default: s.Position = CssPosition.Static; break;
                }
            }
            if (p.TryGetValue("left", out v)) s.Left = v == "auto" ? int.MinValue : CssValues.LengthPx(v, fp, rp, int.MinValue);
            if (p.TryGetValue("top", out v)) s.Top = v == "auto" ? int.MinValue : CssValues.LengthPx(v, fp, rp, int.MinValue);
            if (p.TryGetValue("right", out v)) s.Right = v == "auto" ? int.MinValue : CssValues.LengthPx(v, fp, rp, int.MinValue);
            if (p.TryGetValue("bottom", out v)) s.Bottom = v == "auto" ? int.MinValue : CssValues.LengthPx(v, fp, rp, int.MinValue);

            // Hidden by position: "visually hidden" helpers and off-screen skip links.
            if (s.Position == CssPosition.Absolute || s.Position == CssPosition.Fixed)
            {
                bool clipped = (p.TryGetValue("clip", out v) && v != "auto") ||
                               (p.TryGetValue("clip-path", out v) && v != "none");
                bool away = (s.Left != int.MinValue && s.Left <= -500) ||
                            (s.Top != int.MinValue && s.Top <= -500);
                bool tiny = p.TryGetValue("width", out v) && CssValues.LengthPx(v, fp, rp, 99) <= 1 &&
                            p.TryGetValue("height", out string h) && CssValues.LengthPx(h, fp, rp, 99) <= 1;
                s.OffScreen = clipped || away || tiny;
            }
            if (p.TryGetValue("height", out v) && CssValues.LengthPx(v, fp, rp, 99) == 0 &&
                (s.Overflow == CssOverflow.Hidden || (s.OverflowX == CssOverflow.Hidden && s.OverflowY == CssOverflow.Hidden)))
                s.OffScreen = true;
        }

        private static string DeferredLength(Dictionary<string, string> p, string key)
        {
            if (!p.TryGetValue(key, out string value)) return null;
            return value.IndexOf('%') >= 0 || value.StartsWith("calc(", StringComparison.Ordinal) ? value : null;
        }

        private static CssBorderSide ResolveBorderSide(Dictionary<string, string> p, string side, float fp, float rp, uint currentColor)
        {
            CssBorderStyle style = CssBorderStyle.None;
            if (p.TryGetValue("border-" + side + "-style", out string stStr))
                TryParseBorderStyle(stStr, out style);
            if (style == CssBorderStyle.None || style == CssBorderStyle.Hidden)
                return new CssBorderSide { Width = 0, Color = 0, Style = style };

            int width = 3; // medium
            if (p.TryGetValue("border-" + side + "-width", out string wStr))
            {
                if (wStr == "thin") width = 1;
                else if (wStr == "medium") width = 3;
                else if (wStr == "thick") width = 5;
                else
                {
                    int w = CssValues.LengthPx(wStr, fp, rp, -1);
                    if (w >= 0) width = w;
                }
            }

            uint color = currentColor != 0 ? currentColor : 0xFF000000;
            if (p.TryGetValue("border-" + side + "-color", out string cStr) && cStr != "currentcolor")
            {
                if (CssValues.Color(cStr, out uint parsed))
                    color = parsed;
            }
            return new CssBorderSide { Width = Math.Max(0, Math.Min(32, width)), Color = color, Style = style };
        }

        private static int ResolveRadius(Dictionary<string, string> p, string key, float fp, float rp, int basis)
        {
            if (!p.TryGetValue(key, out string v) || string.IsNullOrEmpty(v))
                return 0;
            List<string> parts = SplitTopLevelSpaces(v);
            if (parts.Count == 0) return 0;
            int px = CssValues.LengthPx(parts[0], fp, rp, basis, 0);
            return px > 0 ? px : 0;
        }

        private static List<string> SplitTopLevelSpaces(string s)
        {
            var list = new List<string>(4);
            int level = 0, start = -1;
            for (int i = 0; i <= s.Length; i++)
            {
                char c = i < s.Length ? s[i] : ' ';
                if (i < s.Length)
                {
                    if (c == '"' || c == '\'')
                    {
                        if (start < 0) start = i;
                        char q = c;
                        i++;
                        while (i < s.Length)
                        {
                            if (s[i] == '\\') { i += 2; continue; }
                            if (s[i] == q) break;
                            i++;
                        }
                        continue;
                    }
                    if (c == '(' || c == '[') level++;
                    else if ((c == ')' || c == ']') && level > 0) level--;
                }
                if (char.IsWhiteSpace(c) && level == 0)
                {
                    if (start >= 0) { list.Add(s.Substring(start, i - start)); start = -1; }
                }
                else if (start < 0)
                {
                    start = i;
                }
            }
            return list;
        }

        /// <summary>Expands a 1-4 value box shorthand to top, right, bottom, left.</summary>
        private static string[] Sides(string v)
        {
            List<string> t = SplitTopLevelSpaces(v);
            switch (t.Count)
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
