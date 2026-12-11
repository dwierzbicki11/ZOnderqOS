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

        private static readonly string[] Keys =
        {
            "flex", "flex-flow", "flex-direction", "flex-wrap", "flex-grow", "flex-shrink", "flex-basis", "order",
            "justify-content", "align-items", "align-self", "align-content", "justify-items", "justify-self",
            "place-items", "place-content", "place-self", "gap", "row-gap", "column-gap", "grid-gap",
            "grid-template-columns", "grid-template-rows", "grid-template-areas", "grid-template", "grid-auto-flow",
            "grid-auto-rows", "grid-auto-columns", "grid-column", "grid-row", "grid-area",
            "grid-column-start", "grid-column-end", "grid-row-start", "grid-row-end", "box-sizing"
        };

        /// <summary>True when the declarations hold any flex or grid property.</summary>
        public static bool HasFlexKey(Dictionary<string, string> p)
        {
            foreach (string k in Keys)
                if (p.ContainsKey(k)) return true;
            return false;
        }

        public static CssFlexData Parse(Dictionary<string, string> p, CssComputed s)
        {
            var d = new CssFlexData();
            float fp = s.FontPx;
            string v;

            if (p.TryGetValue("flex-flow", out v))
                foreach (string t in v.Split(' '))
                {
                    SetDir(d, t);
                    SetWrap(d, t);
                }
            if (p.TryGetValue("flex-direction", out v)) SetDir(d, v);
            if (p.TryGetValue("flex-wrap", out v)) SetWrap(d, v);
            if (p.TryGetValue("justify-content", out v)) d.Justify = Content(v, 0);
            if (p.TryGetValue("place-content", out v))
            {
                string[] q = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (q.Length > 0) { d.AlignContent = Content(q[0], 6); d.Justify = Content(q[q.Length > 1 ? 1 : 0], 0); }
            }
            if (p.TryGetValue("align-content", out v)) d.AlignContent = Content(v, 6);
            if (p.TryGetValue("place-items", out v))
            {
                string[] q = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (q.Length > 0) { d.AlignItems = Align(q[0], 0); d.JustifyItems = Align(q[q.Length > 1 ? 1 : 0], 0); }
            }
            if (p.TryGetValue("align-items", out v)) d.AlignItems = Align(v, 0);
            if (p.TryGetValue("justify-items", out v)) d.JustifyItems = Align(v, 0);
            if (p.TryGetValue("place-self", out v))
            {
                string[] q = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (q.Length > 0) { d.AlignSelf = Align(q[0], 255); d.JustifySelf = Align(q[q.Length > 1 ? 1 : 0], 255); }
            }
            if (p.TryGetValue("align-self", out v)) d.AlignSelf = Align(v, 255);
            if (p.TryGetValue("justify-self", out v)) d.JustifySelf = Align(v, 255);

            if (p.TryGetValue("gap", out v) || p.TryGetValue("grid-gap", out v))
            {
                string[] q = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (q.Length > 0)
                {
                    d.RowGap = Gap(q[0], fp);
                    d.ColGap = q.Length > 1 ? Gap(q[1], fp) : d.RowGap;
                }
            }
            if (p.TryGetValue("row-gap", out v) || p.TryGetValue("grid-row-gap", out v)) d.RowGap = Gap(v, fp);
            if (p.TryGetValue("column-gap", out v) || p.TryGetValue("grid-column-gap", out v)) d.ColGap = Gap(v, fp);

            if (p.TryGetValue("flex", out v)) ParseFlexShorthand(d, v);
            if (p.TryGetValue("flex-grow", out v) && CssValues.Number(v, out float g)) d.Grow = Math.Max(0, Math.Min(g, 1000));
            if (p.TryGetValue("flex-shrink", out v) && CssValues.Number(v, out float sh)) d.Shrink = Math.Max(0, Math.Min(sh, 1000));
            if (p.TryGetValue("flex-basis", out v)) d.Basis = v;
            if (p.TryGetValue("order", out v) && CssValues.Number(v, out float o)) d.Order = (int)Math.Max(-1000, Math.Min(o, 1000));

            p.TryGetValue("width", out d.Width);
            p.TryGetValue("min-width", out d.MinWidth);
            p.TryGetValue("max-width", out d.MaxWidth);
            p.TryGetValue("height", out d.Height);
            p.TryGetValue("min-height", out d.MinHeight);
            p.TryGetValue("max-height", out d.MaxHeight);
            d.BorderBox = p.TryGetValue("box-sizing", out v) && v == "border-box";
            d.AbsPos = p.TryGetValue("position", out v) && (v == "absolute" || v == "fixed");

            // Margins and padding: left/right in px, auto flags for centering and pushing items.
            if (p.TryGetValue("margin", out v))
            {
                string[] q = Sides(v);
                d.AutoT = q[0] == "auto"; d.AutoR = q[1] == "auto"; d.AutoB = q[2] == "auto"; d.AutoL = q[3] == "auto";
                d.MarginR = Px(q[1], fp); d.MarginL = Px(q[3], fp);
            }
            if (p.TryGetValue("margin-left", out v)) { d.AutoL = v == "auto"; d.MarginL = Px(v, fp); }
            if (p.TryGetValue("margin-right", out v)) { d.AutoR = v == "auto"; d.MarginR = Px(v, fp); }
            if (p.TryGetValue("margin-top", out v)) d.AutoT = v == "auto";
            if (p.TryGetValue("margin-bottom", out v)) d.AutoB = v == "auto";
            if (p.TryGetValue("padding", out v))
            {
                string[] q = Sides(v);
                d.PadR = Px(q[1], fp); d.PadL = Px(q[3], fp);
            }
            if (p.TryGetValue("padding-left", out v)) d.PadL = Px(v, fp);
            if (p.TryGetValue("padding-right", out v)) d.PadR = Px(v, fp);

            // Grid.
            p.TryGetValue("grid-template-columns", out d.Columns);
            p.TryGetValue("grid-template-rows", out d.Rows);
            p.TryGetValue("grid-template-areas", out d.Areas);
            p.TryGetValue("grid-auto-rows", out d.AutoRows);
            p.TryGetValue("grid-auto-columns", out d.AutoColumns);
            if (p.TryGetValue("grid-template", out v))
            {
                int slash = v.IndexOf('/');
                if (slash > 0 && d.Rows == null && d.Columns == null && v.IndexOf('"') < 0)
                {
                    d.Rows = v.Substring(0, slash).Trim();
                    d.Columns = v.Substring(slash + 1).Trim();
                }
            }
            if (p.TryGetValue("grid-auto-flow", out v))
            {
                d.AutoFlowColumn = v.StartsWith("column", StringComparison.Ordinal);
                d.AutoFlowDense = v.IndexOf("dense", StringComparison.Ordinal) >= 0;
            }
            p.TryGetValue("grid-area", out d.GridArea);
            p.TryGetValue("grid-column", out d.GridColumn);
            p.TryGetValue("grid-row", out d.GridRow);
            if (p.TryGetValue("grid-column-start", out v)) d.GridColumn = v + (p.TryGetValue("grid-column-end", out string e) ? " / " + e : string.Empty);
            else if (p.TryGetValue("grid-column-end", out v)) d.GridColumn = "auto / " + v;
            if (p.TryGetValue("grid-row-start", out v)) d.GridRow = v + (p.TryGetValue("grid-row-end", out string e2) ? " / " + e2 : string.Empty);
            else if (p.TryGetValue("grid-row-end", out v)) d.GridRow = "auto / " + v;
            return d;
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

    /// <summary>Lengths with percentages and calc()/min()/max()/clamp() of lengths.</summary>
    public static class CssLen
    {
        /// <summary>
        /// A length in px. False for auto, content, keywords, unknown units, and for percentages
        /// when <paramref name="basis"/> is negative.
        /// </summary>
        public static bool TryPx(string v, float fontPx, int basis, out int px)
        {
            px = 0;
            if (string.IsNullOrEmpty(v)) return false;
            int depth = 0;
            if (!Eval(v.Trim(), fontPx, basis, ref depth, out float f)) return false;
            if (float.IsNaN(f) || f > 1e6f || f < -1e6f) return false;
            px = (int)Math.Round(f);
            return true;
        }

        /// <summary>The length in px, or <paramref name="fallback"/> when it is not one.</summary>
        public static int Px(string v, float fontPx, int basis, int fallback)
            => TryPx(v, fontPx, basis, out int px) ? px : fallback;

        private static bool Eval(string v, float fp, int basis, ref int depth, out float result)
        {
            result = 0;
            if (++depth > 24) return false;
            if (v.StartsWith("calc(", StringComparison.Ordinal) && v.EndsWith(")", StringComparison.Ordinal))
                return Sum(v.Substring(5, v.Length - 6), fp, basis, ref depth, out result);
            if (v.StartsWith("(", StringComparison.Ordinal) && v.EndsWith(")", StringComparison.Ordinal))
                return Sum(v.Substring(1, v.Length - 2), fp, basis, ref depth, out result);
            bool min = v.StartsWith("min(", StringComparison.Ordinal), max = v.StartsWith("max(", StringComparison.Ordinal);
            bool clamp = v.StartsWith("clamp(", StringComparison.Ordinal);
            if ((min || max || clamp) && v.EndsWith(")", StringComparison.Ordinal))
            {
                int open = v.IndexOf('(');
                List<string> args = SplitTop(v.Substring(open + 1, v.Length - open - 2), ',');
                if (args.Count == 0 || args.Count > 8 || (clamp && args.Count != 3)) return false;
                var vals = new float[args.Count];
                for (int i = 0; i < vals.Length; i++)
                    if (!Sum(args[i], fp, basis, ref depth, out vals[i])) return false;
                if (clamp) { result = Math.Max(vals[0], Math.Min(vals[1], vals[2])); return true; }
                result = vals[0];
                for (int i = 1; i < vals.Length; i++) result = min ? Math.Min(result, vals[i]) : Math.Max(result, vals[i]);
                return true;
            }
            if (v.IndexOf('(') >= 0) return false;
            int px = CssValues.LengthPx(v, fp, 16, basis, int.MinValue);
            if (px == int.MinValue) return false;
            result = px;
            return true;
        }

        // A sum of products: terms joined by " + " and " - ", factors by * and /.
        private static bool Sum(string e, float fp, int basis, ref int depth, out float result)
        {
            result = 0;
            e = e.Trim();
            if (e.Length == 0) return false;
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
                    if (level != 0 || (c != '+' && c != '-') || i == 0 || i + 1 >= e.Length || e[i - 1] != ' ' || e[i + 1] != ' ') continue;
                }
                if (!Product(e.Substring(start, i - start).Trim(), fp, basis, ref depth, out float t)) return false;
                result += sign * t;
                any = true;
                if (!end) { sign = e[i] == '-' ? -1 : 1; start = i + 1; }
            }
            return any;
        }

        private static bool Product(string e, float fp, int basis, ref int depth, out float result)
        {
            result = 0;
            if (e.Length == 0) return false;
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
                string f = e.Substring(start, i - start).Trim();
                if (f.Length == 0) return false;
                float val;
                bool isNumber = false;
                if (CssValues.Number(f, out float num)) { val = num; isNumber = true; }
                else if (!Eval(f, fp, basis, ref depth, out val)) return false;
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
