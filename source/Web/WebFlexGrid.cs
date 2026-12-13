#nullable disable
using System;
using System.Collections.Generic;

namespace ZonderqOS.Web
{
    /// <summary>
    /// The flexbox and grid properties of one element, kept as parsed numbers and as raw
    /// strings where the value needs the container's size (percentages, calc(), track lists).
    /// Only elements that set such a property, or sit in a flex/grid container, get one.
    /// </summary>
    public sealed class CssFlexData
    {
        public static readonly CssFlexData Default = new CssFlexData();

        // Container
        public byte Dir;                // 0 row, 1 row-reverse, 2 column, 3 column-reverse
        public byte Wrap;               // 0 nowrap, 1 wrap, 2 wrap-reverse
        public byte Justify;            // 0 start, 1 end, 2 center, 3 between, 4 around, 5 evenly
        public byte AlignItems;         // 0 stretch, 1 start, 2 end, 3 center (baseline counts as start)
        public byte AlignContent = 6;   // as Justify; 6 = stretch
        public byte JustifyItems;       // grid: 0 stretch, 1 start, 2 end, 3 center
        public int RowGap, ColGap;
        public string Columns, Rows, Areas, AutoRows, AutoColumns;
        public bool AutoFlowColumn, AutoFlowDense;

        // Item
        public float Grow, Shrink = 1;
        public string Basis;            // null/"auto", "content" or a length
        public int Order;
        public byte AlignSelf = 255, JustifySelf = 255;   // 255 = the container's value
        public string Width, MinWidth, MaxWidth, Height, MinHeight, MaxHeight;
        public int MarginL, MarginR, PadL, PadR;
        public bool AutoL, AutoR, AutoT, AutoB;
        public bool BorderBox, AbsPos;
        public string GridColumn, GridRow, GridArea;

        public const int MaxGap = 200;

        private static readonly HashSet<string> Keys = new HashSet<string>(StringComparer.Ordinal)
        {
            "flex", "flex-flow", "flex-direction", "flex-wrap", "flex-grow", "flex-shrink", "flex-basis", "order",
            "justify-content", "align-items", "align-self", "align-content", "justify-items", "justify-self",
            "place-items", "place-content", "place-self", "gap", "row-gap", "column-gap", "grid-gap",
            "grid-template-columns", "grid-template-rows", "grid-template-areas", "grid-template", "grid-auto-flow",
            "grid-auto-rows", "grid-auto-columns", "grid-column", "grid-row", "grid-area",
            "grid-column-start", "grid-column-end", "grid-row-start", "grid-row-end"
        };

        /// <summary>True when the declarations hold any flex or grid property (walks the few declared ones).</summary>
        public static bool HasFlexKey(Dictionary<string, string> p)
        {
            foreach (KeyValuePair<string, string> kv in p)
                if (Keys.Contains(kv.Key)) return true;
            return false;
        }

        public static CssFlexData Parse(Dictionary<string, string> p, CssComputed s)
        {
            var d = new CssFlexData();
            // Shorthands first, so the longhands of the same element win; one walk over the few
            // declared properties instead of a lookup per possible property.
            foreach (KeyValuePair<string, string> kv in p)
                if (IsShorthand(kv.Key)) d.Set(kv.Key, kv.Value, s.FontPx);
            foreach (KeyValuePair<string, string> kv in p)
                if (!IsShorthand(kv.Key)) d.Set(kv.Key, kv.Value, s.FontPx);
            // grid-column/-row from start/end longhands.
            string v;
            if (p.TryGetValue("grid-column-start", out v)) d.GridColumn = v + (p.TryGetValue("grid-column-end", out string e) ? " / " + e : string.Empty);
            else if (p.TryGetValue("grid-column-end", out v)) d.GridColumn = "auto / " + v;
            if (p.TryGetValue("grid-row-start", out v)) d.GridRow = v + (p.TryGetValue("grid-row-end", out string e2) ? " / " + e2 : string.Empty);
            else if (p.TryGetValue("grid-row-end", out v)) d.GridRow = "auto / " + v;
            return d;
        }

        private static bool IsShorthand(string k)
        {
            switch (k)
            {
                case "flex-flow": case "flex": case "place-content": case "place-items": case "place-self": case "gap": case "grid-gap":
                case "margin": case "padding": case "grid-template":
                    return true;
            }
            return false;
        }

        private void Set(string k, string v, float fp)
        {
            string[] q;
            switch (k)
            {
                case "flex-flow":
                    foreach (string t in v.Split(' ')) { SetDir(this, t); SetWrap(this, t); }
                    break;
                case "flex-direction": SetDir(this, v); break;
                case "flex-wrap": SetWrap(this, v); break;
                case "justify-content": Justify = Content(v, 0); break;
                case "place-content":
                    q = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (q.Length > 0) { AlignContent = Content(q[0], 6); Justify = Content(q[q.Length > 1 ? 1 : 0], 0); }
                    break;
                case "align-content": AlignContent = Content(v, 6); break;
                case "place-items":
                    q = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (q.Length > 0) { AlignItems = Align(q[0], 0); JustifyItems = Align(q[q.Length > 1 ? 1 : 0], 0); }
                    break;
                case "align-items": AlignItems = Align(v, 0); break;
                case "justify-items": JustifyItems = Align(v, 0); break;
                case "place-self":
                    q = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (q.Length > 0) { AlignSelf = Align(q[0], 255); JustifySelf = Align(q[q.Length > 1 ? 1 : 0], 255); }
                    break;
                case "align-self": AlignSelf = Align(v, 255); break;
                case "justify-self": JustifySelf = Align(v, 255); break;
                case "gap": case "grid-gap":
                    q = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (q.Length > 0)
                    {
                        RowGap = Gap(q[0], fp);
                        ColGap = q.Length > 1 ? Gap(q[1], fp) : RowGap;
                    }
                    break;
                case "row-gap": case "grid-row-gap": RowGap = Gap(v, fp); break;
                case "column-gap": case "grid-column-gap": ColGap = Gap(v, fp); break;
                case "flex": ParseFlexShorthand(this, v); break;
                case "flex-grow": if (CssValues.Number(v, out float g)) Grow = Math.Max(0, Math.Min(g, 1000)); break;
                case "flex-shrink": if (CssValues.Number(v, out float sh)) Shrink = Math.Max(0, Math.Min(sh, 1000)); break;
                case "flex-basis": Basis = v; break;
                case "order": if (CssValues.Number(v, out float o)) Order = (int)Math.Max(-1000, Math.Min(o, 1000)); break;
                case "width": Width = v; break;
                case "min-width": MinWidth = v; break;
                case "max-width": MaxWidth = v; break;
                case "height": Height = v; break;
                case "min-height": MinHeight = v; break;
                case "max-height": MaxHeight = v; break;
                case "box-sizing": BorderBox = v == "border-box"; break;
                case "position": AbsPos = v == "absolute" || v == "fixed"; break;
                case "margin":
                    q = Sides(v);
                    AutoT = q[0] == "auto"; AutoR = q[1] == "auto"; AutoB = q[2] == "auto"; AutoL = q[3] == "auto";
                    MarginR = Px(q[1], fp); MarginL = Px(q[3], fp);
                    break;
                case "margin-left": AutoL = v == "auto"; MarginL = Px(v, fp); break;
                case "margin-right": AutoR = v == "auto"; MarginR = Px(v, fp); break;
                case "margin-top": AutoT = v == "auto"; break;
                case "margin-bottom": AutoB = v == "auto"; break;
                case "padding":
                    q = Sides(v);
                    PadR = Px(q[1], fp); PadL = Px(q[3], fp);
                    break;
                case "padding-left": PadL = Px(v, fp); break;
                case "padding-right": PadR = Px(v, fp); break;
                case "grid-template-columns": Columns = v; break;
                case "grid-template-rows": Rows = v; break;
                case "grid-template-areas": Areas = v; break;
                case "grid-auto-rows": AutoRows = v; break;
                case "grid-auto-columns": AutoColumns = v; break;
                case "grid-template":
                {
                    int slash = v.IndexOf('/');
                    if (slash > 0 && v.IndexOf('"') < 0)
                    {
                        Rows = v.Substring(0, slash).Trim();
                        Columns = v.Substring(slash + 1).Trim();
                    }
                    break;
                }
                case "grid-auto-flow":
                    AutoFlowColumn = v.StartsWith("column", StringComparison.Ordinal);
                    AutoFlowDense = v.IndexOf("dense", StringComparison.Ordinal) >= 0;
                    break;
                case "grid-area": GridArea = v; break;
                case "grid-column": GridColumn = v; break;
                case "grid-row": GridRow = v; break;
            }
        }

        private static void SetDir(CssFlexData d, string t)
        {
            switch (t)
            {
                case "row": d.Dir = 0; break;
                case "row-reverse": d.Dir = 1; break;
                case "column": d.Dir = 2; break;
                case "column-reverse": d.Dir = 3; break;
            }
        }

        private static void SetWrap(CssFlexData d, string t)
        {
            switch (t)
            {
                case "nowrap": d.Wrap = 0; break;
                case "wrap": d.Wrap = 1; break;
                case "wrap-reverse": d.Wrap = 2; break;
            }
        }

        private static byte Content(string v, byte fallback)
        {
            switch (v.Trim())
            {
                case "flex-start": case "start": case "left": case "normal": case "baseline": return 0;
                case "flex-end": case "end": case "right": return 1;
                case "center": return 2;
                case "space-between": return 3;
                case "space-around": return 4;
                case "space-evenly": return 5;
                case "stretch": return 6;
                default:
                    return fallback;
            }
        }

        private static byte Align(string v, byte fallback)
        {
            switch (v.Trim())
            {
                case "stretch": case "normal": return 0;
                case "flex-start": case "start": case "self-start": case "baseline": case "first baseline": case "left": return 1;
                case "flex-end": case "end": case "self-end": case "last baseline": case "right": return 2;
                case "center": return 3;
                case "auto": return 255;
                default:
                    return fallback;
            }
        }

        private static int Gap(string v, float fp)
        {
            int px = CssValues.LengthPx(v, fp, 16, 0);
            return Math.Max(0, Math.Min(px, MaxGap));
        }

        private static int Px(string v, float fp)
        {
            if (v == "auto") return 0;
            return Math.Max(0, Math.Min(CssValues.LengthPx(v, fp, 16, 0), 200));
        }

        private static void ParseFlexShorthand(CssFlexData d, string v)
        {
            switch (v)
            {
                case "none": d.Grow = 0; d.Shrink = 0; d.Basis = "auto"; return;
                case "auto": d.Grow = 1; d.Shrink = 1; d.Basis = "auto"; return;
                case "initial": d.Grow = 0; d.Shrink = 1; d.Basis = "auto"; return;
            }
            string[] t = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            d.Grow = 1; d.Shrink = 1; d.Basis = "0";
            int numbers = 0;
            foreach (string part in t)
            {
                if (CssValues.Number(part, out float n) && (part != "0" || numbers < 2) && numbers < 2 && !part.EndsWith("%", StringComparison.Ordinal))
                {
                    if (numbers == 0) d.Grow = Math.Max(0, Math.Min(n, 1000)); else d.Shrink = Math.Max(0, Math.Min(n, 1000));
                    numbers++;
                }
                else
                {
                    d.Basis = part;
                }
            }
        }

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

    /// <summary>Lengths with percentages, viewport units, and calc()/min()/max()/clamp() of lengths.</summary>
    public static class CssLen
    {
        /// <summary>
        /// A length in px. False for auto, content, keywords, unknown units, and for percentages
        /// when <paramref name="basis"/> is negative. Uses default 1280x720 viewport and 16px root font.
        /// </summary>
        public static bool TryPx(string v, float fontPx, int basis, out int px)
            => TryPx(v, fontPx, 16f, basis, 1280, 720, out px);

        /// <summary>A length in px with explicit viewport dimensions.</summary>
        public static bool TryPx(string v, float fontPx, int basis, int viewportW, int viewportH, out int px)
            => TryPx(v, fontPx, 16f, basis, viewportW, viewportH, out px);

        /// <summary>A length in px with explicit root font size and viewport dimensions.</summary>
        public static bool TryPx(string v, float fontPx, float rootFontPx, int basis, int viewportW, int viewportH, out int px)
        {
            if (string.IsNullOrEmpty(v)) { px = 0; return false; }
            return TryPx(v.AsSpan(), fontPx, rootFontPx, basis, viewportW, viewportH, out px);
        }

        /// <summary>Zero-allocation span overload for length evaluation.</summary>
        public static bool TryPx(ReadOnlySpan<char> v, float fontPx, float rootFontPx, int basis, int viewportW, int viewportH, out int px)
        {
            px = 0;
            v = v.Trim();
            if (v.IsEmpty) return false;
            float f;
            if (v.IndexOf('(') < 0)
            {
                if (!TrySimpleLength(v, fontPx, rootFontPx, basis, viewportW, viewportH, out f)) return false;
            }
            else
            {
                if (!Eval(v, fontPx, rootFontPx, basis, viewportW, viewportH, 0, out f)) return false;
            }
            if (float.IsNaN(f) || float.IsInfinity(f) || f > 1e6f || f < -1e6f) return false;
            px = (int)Math.Round(f);
            return true;
        }

        /// <summary>The length in px, or <paramref name="fallback"/> when it is not one.</summary>
        public static int Px(string v, float fontPx, int basis, int fallback)
            => TryPx(v, fontPx, 16f, basis, 1280, 720, out int px) ? px : fallback;

        /// <summary>The length in px with explicit viewport dimensions, or <paramref name="fallback"/> when it is not one.</summary>
        public static int Px(string v, float fontPx, int basis, int fallback, int viewportW, int viewportH)
            => TryPx(v, fontPx, 16f, basis, viewportW, viewportH, out int px) ? px : fallback;

        /// <summary>The length in px with explicit root font size and viewport dimensions, or <paramref name="fallback"/> when it is not one.</summary>
        public static int Px(string v, float fontPx, float rootFontPx, int basis, int fallback, int viewportW, int viewportH)
            => TryPx(v, fontPx, rootFontPx, basis, viewportW, viewportH, out int px) ? px : fallback;

        private static bool TrySimpleLength(ReadOnlySpan<char> v, float fp, float rootFp, int basis, int vw, int vh, out float px)
        {
            px = 0;
            if (v.IsEmpty) return false;
            if (v.Length == 1 && v[0] == '0') return true;
            int u = v.Length;
            while (u > 0 && (char.IsLetter(v[u - 1]) || v[u - 1] == '%')) u--;
            if (!TryNumber(v.Slice(0, u), out float n)) return false;
            ReadOnlySpan<char> unit = v.Slice(u);
            if (unit.IsEmpty)
            {
                if (n == 0f) { px = 0f; return true; }
                return false;
            }
            if (unit.Equals("px".AsSpan(), StringComparison.OrdinalIgnoreCase)) { px = n; return true; }
            if (unit.Equals("em".AsSpan(), StringComparison.OrdinalIgnoreCase)) { px = n * fp; return true; }
            if (unit.Equals("rem".AsSpan(), StringComparison.OrdinalIgnoreCase)) { px = n * rootFp; return true; }
            if (unit.Equals("pt".AsSpan(), StringComparison.OrdinalIgnoreCase)) { px = n * (4f / 3f); return true; }
            if (unit.Equals("ex".AsSpan(), StringComparison.OrdinalIgnoreCase) || unit.Equals("ch".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                px = n * (fp * 0.5f);
                return true;
            }
            if (unit.Length == 1 && unit[0] == '%')
            {
                if (basis < 0) return false;
                px = n * basis / 100f;
                return true;
            }
            if (unit.Equals("vw".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                if (vw < 0) return false;
                px = n * vw / 100f;
                return true;
            }
            if (unit.Equals("vh".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                if (vh < 0) return false;
                px = n * vh / 100f;
                return true;
            }
            if (unit.Equals("vmin".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                if (vw < 0 || vh < 0) return false;
                px = n * Math.Min(vw, vh) / 100f;
                return true;
            }
            if (unit.Equals("vmax".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                if (vw < 0 || vh < 0) return false;
                px = n * Math.Max(vw, vh) / 100f;
                return true;
            }
            return false;
        }

        private static bool TryNumber(ReadOnlySpan<char> s, out float value)
        {
            value = 0;
            if (s.IsEmpty) return false;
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

        private static bool MatchesClosingParen(ReadOnlySpan<char> v, int open)
        {
            if (open < 0 || v[v.Length - 1] != ')') return false;
            int level = 0;
            for (int i = open; i < v.Length; i++)
            {
                char c = v[i];
                if (c == '(') level++;
                else if (c == ')')
                {
                    level--;
                    if (level == 0) return i == v.Length - 1;
                    if (level < 0) return false;
                }
            }
            return false;
        }

        private static bool Eval(ReadOnlySpan<char> v, float fp, float rootFp, int basis, int vw, int vh, int depth, out float result)
        {
            result = 0;
            v = v.Trim();
            if (v.IsEmpty || depth >= 24) return false;
            int open = v.IndexOf('(');
            if (open < 0) return TrySimpleLength(v, fp, rootFp, basis, vw, vh, out result);
            if (!MatchesClosingParen(v, open)) return false;

            ReadOnlySpan<char> fn = v.Slice(0, open);
            ReadOnlySpan<char> inner = v.Slice(open + 1, v.Length - open - 2);
            if (fn.IsEmpty || fn.Equals("calc".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return Sum(inner, fp, rootFp, basis, vw, vh, depth + 1, out result);

            bool min = fn.Equals("min".AsSpan(), StringComparison.OrdinalIgnoreCase);
            bool max = !min && fn.Equals("max".AsSpan(), StringComparison.OrdinalIgnoreCase);
            bool clamp = !min && !max && fn.Equals("clamp".AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (!min && !max && !clamp) return false;

            Span<float> vals = stackalloc float[8];
            int count = 0;
            int level = 0, start = 0;
            for (int i = 0; i <= inner.Length; i++)
            {
                if (i < inner.Length)
                {
                    char c = inner[i];
                    if (c == '(' || c == '[') level++;
                    else if (c == ')' || c == ']') level--;
                    if (!(c == ',' && level == 0)) continue;
                }
                if (count >= 8) return false;
                if (!Sum(inner.Slice(start, i - start), fp, rootFp, basis, vw, vh, depth + 1, out vals[count])) return false;
                count++;
                start = i + 1;
            }
            if (count == 0 || (clamp && count != 3)) return false;
            if (clamp) { result = Math.Max(vals[0], Math.Min(vals[1], vals[2])); return true; }
            result = vals[0];
            for (int i = 1; i < count; i++) result = min ? Math.Min(result, vals[i]) : Math.Max(result, vals[i]);
            return true;
        }

        // A sum of products: terms joined by " + " and " - ", factors by * and /.
        private static bool Sum(ReadOnlySpan<char> e, float fp, float rootFp, int basis, int vw, int vh, int depth, out float result)
        {
            result = 0;
            e = e.Trim();
            if (e.IsEmpty) return false;
            int level = 0, start = 0;
            float sign = 1;
            bool any = false;
            for (int i = 0; i <= e.Length; i++)
            {
                bool end = i == e.Length;
                if (!end)
                {
                    char c = e[i];
                    if (c == '(') level++;
                    else if (c == ')') level--;
                    if (level != 0 || (c != '+' && c != '-') || i == 0 || i + 1 >= e.Length || !char.IsWhiteSpace(e[i - 1]) || !char.IsWhiteSpace(e[i + 1])) continue;
                }
                if (!Product(e.Slice(start, i - start).Trim(), fp, rootFp, basis, vw, vh, depth, out float t)) return false;
                result += sign * t;
                any = true;
                if (!end) { sign = e[i] == '-' ? -1 : 1; start = i + 1; }
            }
            return any;
        }

        private static bool Product(ReadOnlySpan<char> e, float fp, float rootFp, int basis, int vw, int vh, int depth, out float result)
        {
            result = 0;
            if (e.IsEmpty) return false;
            int level = 0, start = 0;
            char op = '*';
            bool first = true;
            float acc = 1;
            bool accIsNumber = true;
            for (int i = 0; i <= e.Length; i++)
            {
                bool end = i == e.Length;
                if (!end)
                {
                    char c = e[i];
                    if (c == '(') level++;
                    else if (c == ')') level--;
                    if (level != 0 || (c != '*' && c != '/') || i == 0) continue;
                }
                ReadOnlySpan<char> f = e.Slice(start, i - start).Trim();
                if (f.IsEmpty) return false;
                float val;
                bool isNumber = false;
                if (TryNumber(f, out float num)) { val = num; isNumber = true; }
                else if (!Eval(f, fp, rootFp, basis, vw, vh, depth, out val)) return false;
                if (first) { acc = val; accIsNumber = isNumber; first = false; }
                else if (op == '*')
                {
                    if (!isNumber && !accIsNumber) return false;
                    acc *= val; accIsNumber &= isNumber;
                }
                else
                {
                    if (!isNumber || val == 0) return false;
                    acc /= val;
                }
                if (!end) { op = e[i]; start = i + 1; }
            }
            if (accIsNumber && acc != 0) return false;   // a bare number is not a length
            result = acc;
            return true;
        }

        /// <summary>Splits at <paramref name="sep"/> outside parentheses.</summary>
        public static List<string> SplitTop(string s, char sep)
        {
            var list = new List<string>();
            int level = 0, start = 0;
            for (int i = 0; i <= s.Length; i++)
            {
                if (i < s.Length)
                {
                    char c = s[i];
                    if (c == '(' || c == '[') level++;
                    else if (c == ')' || c == ']') level--;
                    if (!(c == sep && level == 0)) continue;
                }
                string part = s.Substring(start, i - start).Trim();
                if (part.Length > 0 || sep == ',') list.Add(part);
                start = i + 1;
            }
            return list;
        }

        /// <summary>Splits at runs of spaces outside parentheses and brackets.</summary>
        public static List<string> SplitSpaces(string s)
        {
            var list = new List<string>();
            int level = 0, start = -1;
            for (int i = 0; i <= s.Length; i++)
            {
                char c = i < s.Length ? s[i] : ' ';
                if (c == '(' || c == '[') level++;
                else if (c == ')' || c == ']') level--;
                if (c == ' ' && level <= 0)
                {
                    if (start >= 0) list.Add(s.Substring(start, i - start));
                    start = -1;
                }
                else if (start < 0)
                {
                    start = i;
                }
            }
            return list;
        }
    }
}
