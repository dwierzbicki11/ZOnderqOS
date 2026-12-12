// ZonderqOS Web - SVG: a small tolerant parser (files, data: URIs and inline <svg> elements) and an
// anti-aliased scanline rasteriser. No text, filters, masks, animation, scripts or external references
// (nothing is ever fetched); gradients are drawn as one solid colour (the mean of their stops).
// Every input is bounded (bytes, elements, depth, path points, edges, output pixels) and malformed
// input never throws out of Svg.Decode / Svg.Rasterize and never loops.
using System;
using System.Collections.Generic;
using System.Text;

namespace ZonderqOS.Web
{
    /// <summary>One element of an SVG document: lower-case names, attributes and CSS already merged.</summary>
    public sealed class SvgNode
    {
        public string Tag;
        public List<SvgNode> Children;
        public string Text;                      // raw text of a style element
        private string[] _names = new string[4];
        private string[] _values = new string[4];
        private int _count;

        public string Get(string name)
        {
            for (int i = 0; i < _count; i++)
                if ((object)_names[i] == (object)name || _names[i] == name) return _values[i];
            return null;
        }

        public void Set(string name, string value)
        {
            for (int i = 0; i < _count; i++)
                if (_names[i] == name) { _values[i] = value; return; }
            if (_count == _names.Length)
            {
                Array.Resize(ref _names, _count * 2);
                Array.Resize(ref _values, _count * 2);
            }
            _names[_count] = name;
            _values[_count++] = value;
        }

        public int AttributeCount => _count;
    }

    /// <summary>A parsed SVG: the tree, the id table and the natural size.</summary>
    public sealed class SvgDocument
    {
        public SvgNode Root;
        public Dictionary<string, SvgNode> Ids = new Dictionary<string, SvgNode>(StringComparer.Ordinal);
        public int Elements;
        public long SourceBytes;
        public int NaturalWidth, NaturalHeight;   // in CSS px
    }

    public static class Svg
    {
        public const int MaxInputBytes = 2 * 1024 * 1024;
        public const int MaxElements = 20000;
        public const int MaxDepth = 40;
        public const int MaxPathPoints = 250000;       // flattened points of one shape
        public const int MaxEdges = 600000;            // edges of one fill
        public const int MaxDrawn = 30000;             // shapes drawn (use expansions included)
        public const int MaxOutputSide = 4096;
        public const int DefaultWidth = 300, DefaultHeight = 150;

        // ---------------------------------------------------------------- parsing

        /// <summary>Parses SVG markup; null when it holds no usable svg element.</summary>
        public static SvgDocument Decode(byte[] data)
        {
            if (data == null || data.Length == 0 || data.Length > MaxInputBytes) return null;
            try
            {
                int start = 0;
                if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) start = 3;
                string text = Encoding.UTF8.GetString(data, start, data.Length - start);
                return ParseXml(text, data.Length);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Builds a document from an inline &lt;svg&gt; element of an HTML page.</summary>
        public static SvgDocument FromHtml(HtmlNode svg)
        {
            if (svg == null || svg.Tag != "svg") return null;
            try
            {
                var doc = new SvgDocument();
                var stack = new List<KeyValuePair<HtmlNode, SvgNode>>();
                SvgNode root = Convert(svg, doc);
                if (root == null) return null;
                doc.Root = root;
                stack.Add(new KeyValuePair<HtmlNode, SvgNode>(svg, root));
                while (stack.Count > 0)
                {
                    KeyValuePair<HtmlNode, SvgNode> top = stack[stack.Count - 1];
                    stack.RemoveAt(stack.Count - 1);
                    if (top.Key.Children == null) continue;
                    if (stack.Count > MaxDepth * 4) break;
                    foreach (HtmlNode c in top.Key.Children)
                    {
                        if (c.IsText)
                        {
                            if (top.Value.Tag == "style") top.Value.Text = (top.Value.Text ?? string.Empty) + c.Text;
                            continue;
                        }
                        if (doc.Elements >= MaxElements) break;
                        SvgNode sc = Convert(c, doc);
                        if (sc == null) continue;
                        top.Value.Children.Add(sc);
                        stack.Add(new KeyValuePair<HtmlNode, SvgNode>(c, sc));
                    }
                }
                return Finish(doc, 0);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static SvgNode Convert(HtmlNode h, SvgDocument doc)
        {
            doc.Elements++;
            var n = new SvgNode { Tag = h.Tag, Children = new List<SvgNode>() };
            if (h.Attributes != null)
                foreach (KeyValuePair<string, string> a in h.Attributes)
                    AddAttribute(n, a.Key, a.Value);
            return n;
        }

        private static void AddAttribute(SvgNode n, string name, string value)
        {
            name = name.ToLowerInvariant();
            if (name == "xlink:href") name = "href";
            else if (name.IndexOf(':') >= 0) return;
            if (n.Get(name) == null) n.Set(name, value);
        }

        private static SvgDocument ParseXml(string s, int sourceBytes)
        {
            var doc = new SvgDocument { SourceBytes = sourceBytes };
            var stack = new List<SvgNode>();
            var entities = new Dictionary<string, string>(StringComparer.Ordinal);
            int i = 0, len = s.Length;
            while (i < len)
            {
                if (s[i] != '<')
                {
                    int next = s.IndexOf('<', i);
                    if (next < 0) next = len;
                    if (stack.Count > 0 && stack[stack.Count - 1].Tag == "style")
                        Append(stack[stack.Count - 1], DecodeEntities(s.Substring(i, next - i), entities));
                    i = next;
                    continue;
                }
                if (string.CompareOrdinal(s, i, "<!--", 0, 4) == 0)
                {
                    int e = s.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    i = e < 0 ? len : e + 3;
                    continue;
                }
                if (string.CompareOrdinal(s, i, "<![CDATA[", 0, 9) == 0)
                {
                    int e = s.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                    if (e < 0) e = len;
                    if (stack.Count > 0 && stack[stack.Count - 1].Tag == "style")
                        Append(stack[stack.Count - 1], s.Substring(i + 9, e - i - 9));
                    i = Math.Min(len, e + 3);
                    continue;
                }
                if (i + 1 < len && s[i + 1] == '?')
                {
                    int e = s.IndexOf("?>", i + 2, StringComparison.Ordinal);
                    i = e < 0 ? len : e + 2;
                    continue;
                }
                if (i + 1 < len && s[i + 1] == '!')
                {
                    // DOCTYPE (an internal subset in [ ] is skipped; entities are never expanded).
                    int p = i + 2, depth = 0;
                    while (p < len)
                    {
                        char ch = s[p];
                        if (ch == '[') depth++;
                        else if (ch == ']') depth--;
                        else if (ch == '>' && depth <= 0) break;
                        p++;
                    }
                    ReadEntities(s, i, Math.Min(len, p), entities);
                    i = Math.Min(len, p + 1);
                    continue;
                }
                if (i + 1 < len && s[i + 1] == '/')
                {
                    int e = s.IndexOf('>', i + 2);
                    string name = LocalName(s.Substring(i + 2, (e < 0 ? len : e) - i - 2).Trim());
                    i = e < 0 ? len : e + 1;
                    for (int k = stack.Count - 1; k >= 0; k--)
                    {
                        if (stack[k].Tag == name)
                        {
                            stack.RemoveRange(k, stack.Count - k);
                            break;
                        }
                    }
                    if (stack.Count == 0 && doc.Root != null) break;
                    continue;
                }
                // A start tag.
                int q = i + 1;
                while (q < len && !IsSpace(s[q]) && s[q] != '>' && s[q] != '/') q++;
                string tag = LocalName(s.Substring(i + 1, q - i - 1));
                var node = new SvgNode { Tag = tag, Children = new List<SvgNode>() };
                bool selfClosed = false;
                while (q < len)
                {
                    while (q < len && IsSpace(s[q])) q++;
                    if (q >= len) break;
                    char c = s[q];
                    if (c == '>') { q++; break; }
                    if (c == '/') { selfClosed = true; q++; continue; }
                    selfClosed = false;
                    int ns = q;
                    while (q < len && !IsSpace(s[q]) && s[q] != '=' && s[q] != '>' && s[q] != '/') q++;
                    string an = s.Substring(ns, q - ns);
                    while (q < len && IsSpace(s[q])) q++;
                    string av = string.Empty;
                    if (q < len && s[q] == '=')
                    {
                        q++;
                        while (q < len && IsSpace(s[q])) q++;
                        if (q < len && (s[q] == '"' || s[q] == '\''))
                        {
                            char quote = s[q++];
                            int e = s.IndexOf(quote, q);
                            if (e < 0) e = len;
                            av = DecodeEntities(s.Substring(q, e - q), entities);
                            q = Math.Min(len, e + 1);
                        }
                        else
                        {
                            int vs = q;
                            while (q < len && !IsSpace(s[q]) && s[q] != '>') q++;
                            av = DecodeEntities(s.Substring(vs, q - vs), entities);
                        }
                    }
                    if (an.Length > 0) AddAttribute(node, an, av);
                    else if (q == ns) q++;   // never stand still
                }
                i = q;
                if (doc.Root == null && tag != "svg")
                    return null;   // not an SVG
                if (++doc.Elements > MaxElements) break;
                if (stack.Count == 0)
                {
                    if (doc.Root != null) break;
                    doc.Root = node;
                }
                else
                {
                    if (stack.Count >= MaxDepth) break;
                    stack[stack.Count - 1].Children.Add(node);
                }
                if (!selfClosed) stack.Add(node);
            }
            return doc.Root == null ? null : Finish(doc, sourceBytes);
        }

        private static void Append(SvgNode n, string text)
        {
            if ((n.Text?.Length ?? 0) + text.Length < 200000)
                n.Text = (n.Text ?? string.Empty) + text;
        }

        private static string LocalName(string name)
        {
            int c = name.IndexOf(':');
            if (c >= 0) name = name.Substring(c + 1);
            return name.ToLowerInvariant();
        }

        private static bool IsSpace(char c) => c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f';

        /// <summary>Plain internal entities of a DOCTYPE (&lt;!ENTITY name "text"&gt;): bounded, never nested.</summary>
        private static void ReadEntities(string s, int from, int to, Dictionary<string, string> into)
        {
            int p = from;
            while (into.Count < 600)
            {
                p = s.IndexOf("<!ENTITY", p, StringComparison.Ordinal);
                if (p < 0 || p >= to) break;
                p += 8;
                while (p < to && IsSpace(s[p])) p++;
                int ns = p;
                while (p < to && !IsSpace(s[p])) p++;
                string name = s.Substring(ns, p - ns);
                while (p < to && IsSpace(s[p])) p++;
                if (p >= to || (s[p] != '"' && s[p] != '\'')) continue;
                char q = s[p++];
                int e = s.IndexOf(q, p);
                if (e < 0 || e > to) break;
                string v = s.Substring(p, e - p);
                p = e + 1;
                if (name.Length > 0 && v.Length <= 4000 && v.IndexOf('&') < 0 && !into.ContainsKey(name))
                    into[name] = v;
            }
        }

        private static string DecodeEntities(string s, Dictionary<string, string> entities = null)
        {
            if (s.IndexOf('&') < 0) return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c != '&') { sb.Append(c); continue; }
                int e = s.IndexOf(';', i + 1);
                if (e < 0 || e - i > 10) { sb.Append(c); continue; }
                string ent = s.Substring(i + 1, e - i - 1);
                string rep = null;
                if (entities != null && entities.TryGetValue(ent, out string custom))
                {
                    sb.Append(custom);
                    i = e;
                    if (sb.Length > 4000000) break;
                    continue;
                }
                switch (ent)
                {
                    case "amp": rep = "&"; break;
                    case "lt": rep = "<"; break;
                    case "gt": rep = ">"; break;
                    case "quot": rep = "\""; break;
                    case "apos": rep = "'"; break;
                    default:
                        if (ent.Length > 1 && ent[0] == '#')
                        {
                            int cp;
                            bool ok = ent[1] == 'x' || ent[1] == 'X'
                                ? int.TryParse(ent.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out cp)
                                : int.TryParse(ent.Substring(1), out cp);
                            if (ok && cp > 0 && cp < 0xD800) rep = ((char)cp).ToString();
                        }
                        break;
                }
                if (rep == null) { sb.Append(c); continue; }
                sb.Append(rep);
                i = e;
            }
            return sb.ToString();
        }

        /// <summary>Applies the style sheets and style attributes, builds the id table and the natural size.</summary>
        private static SvgDocument Finish(SvgDocument doc, int sourceBytes)
        {
            if (doc.Root == null || doc.Root.Tag != "svg") return null;
            var rules = new List<SvgRule>();
            var all = new List<SvgNode>();
            var work = new List<SvgNode> { doc.Root };
            while (work.Count > 0)
            {
                SvgNode n = work[work.Count - 1];
                work.RemoveAt(work.Count - 1);
                all.Add(n);
                if (n.Tag == "style" && n.Text != null && rules.Count < 2000) ParseSheet(n.Text, rules);
                for (int i = n.Children.Count - 1; i >= 0; i--) work.Add(n.Children[i]);
            }
            // Presentation attributes < style sheet (by specificity) < style attribute.
            for (int pass = 0; pass < 3 && rules.Count > 0; pass++)
            {
                foreach (SvgNode n in all)
                {
                    string cls = pass == 1 ? n.Get("class") : null;
                    string id = n.Get("id");
                    foreach (SvgRule r in rules)
                    {
                        if (r.Kind != pass) continue;
                        bool hit = pass == 0 ? r.Name == "*" || r.Name == n.Tag
                                 : pass == 1 ? cls != null && HasClass(cls, r.Name)
                                 : id != null && id == r.Name;
                        if (hit) ApplyDeclarations(n, r.Declarations);
                    }
                }
            }
            foreach (SvgNode n in all)
            {
                string st = n.Get("style");
                if (st != null) ApplyDeclarations(n, st);
                string id = n.Get("id");
                if (!string.IsNullOrEmpty(id) && !doc.Ids.ContainsKey(id)) doc.Ids[id] = n;
            }
            if (sourceBytes > 0) doc.SourceBytes = sourceBytes;
            SizeOf(doc, out doc.NaturalWidth, out doc.NaturalHeight);
            return doc;
        }

        private sealed class SvgRule { public int Kind; public string Name; public string Declarations; }

        private static bool HasClass(string list, string name)
        {
            int i = 0;
            while (i < list.Length)
            {
                while (i < list.Length && IsSpace(list[i])) i++;
                int s = i;
                while (i < list.Length && !IsSpace(list[i])) i++;
                if (i - s == name.Length && string.CompareOrdinal(list, s, name, 0, name.Length) == 0) return true;
            }
            return false;
        }

        /// <summary>Simple selectors only (tag, .class, #id, *, comma lists); anything with a combinator is ignored.</summary>
        private static void ParseSheet(string css, List<SvgRule> rules)
        {
            int i = 0;
            while (i < css.Length && rules.Count < 2000)
            {
                int open = css.IndexOf('{', i);
                if (open < 0) break;
                int close = css.IndexOf('}', open);
                if (close < 0) close = css.Length;
                string sel = css.Substring(i, open - i);
                string body = css.Substring(open + 1, Math.Max(0, close - open - 1));
                i = close + 1;
                int cm = sel.LastIndexOf("*/", StringComparison.Ordinal);
                if (cm >= 0) sel = sel.Substring(cm + 2);
                if (sel.IndexOf('@') >= 0) continue;
                foreach (string part in sel.Split(','))
                {
                    string t = part.Trim();
                    if (t.Length == 0 || t.IndexOfAny(new[] { ' ', '>', '+', '~', '[', ':' }) >= 0) continue;
                    if (t[0] == '.' && t.IndexOf('.', 1) < 0 && t.IndexOf('#') < 0) rules.Add(new SvgRule { Kind = 1, Name = t.Substring(1), Declarations = body });
                    else if (t[0] == '#' && t.IndexOf('.') < 0) rules.Add(new SvgRule { Kind = 2, Name = t.Substring(1), Declarations = body });
                    else if (t.IndexOf('.') < 0 && t.IndexOf('#') < 0) rules.Add(new SvgRule { Kind = 0, Name = t.ToLowerInvariant(), Declarations = body });
                }
            }
        }

        private static void ApplyDeclarations(SvgNode n, string decl)
        {
            foreach (string d in decl.Split(';'))
            {
                int c = d.IndexOf(':');
                if (c <= 0) continue;
                string name = d.Substring(0, c).Trim().ToLowerInvariant();
                string value = d.Substring(c + 1).Trim();
                int imp = value.IndexOf("!important", StringComparison.Ordinal);
                if (imp >= 0) value = value.Substring(0, imp).Trim();
                if (name.Length > 0 && value.Length > 0 && name != "style") n.Set(name, value);
            }
        }

        // ---------------------------------------------------------------- numbers

        private static bool Num(string s, ref int p, out double v)
        {
            v = 0;
            int n = s.Length;
            while (p < n && (IsSpace(s[p]) || s[p] == ',')) p++;
            int start = p;
            if (p < n && (s[p] == '+' || s[p] == '-')) p++;
            double mant = 0;
            int digits = 0, scale = 0;
            while (p < n && s[p] >= '0' && s[p] <= '9')
            {
                if (digits < 17) { mant = mant * 10 + (s[p] - '0'); digits++; } else scale++;
                p++;
            }
            if (p < n && s[p] == '.')
            {
                p++;
                while (p < n && s[p] >= '0' && s[p] <= '9')
                {
                    if (digits < 17) { mant = mant * 10 + (s[p] - '0'); digits++; scale--; }
                    p++;
                }
            }
            bool any = p > start && (digits > 0 || scale != 0);
            if (!any) { p = start; return false; }
            if (p < n && (s[p] == 'e' || s[p] == 'E'))
            {
                int q = p + 1;
                bool neg = false;
                if (q < n && (s[q] == '+' || s[q] == '-')) { neg = s[q] == '-'; q++; }
                if (q < n && s[q] >= '0' && s[q] <= '9')
                {
                    int e = 0;
                    while (q < n && s[q] >= '0' && s[q] <= '9') { if (e < 1000) e = e * 10 + (s[q] - '0'); q++; }
                    scale += neg ? -e : e;
                    p = q;
                }
            }
            if (scale != 0) mant *= Math.Pow(10, Math.Max(-300, Math.Min(300, scale)));
            if (s[start] == '-') mant = -mant;
            if (double.IsNaN(mant) || double.IsInfinity(mant)) { v = 0; return true; }
            v = mant;
            return true;
        }

        /// <summary>A length in user units; percent relative to <paramref name="reference"/>. False when absent or invalid.</summary>
        private static bool Length(string s, double reference, out double v)
        {
            v = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            int p = 0;
            if (!Num(s, ref p, out v)) return false;
            string unit = s.Substring(p).Trim().ToLowerInvariant();
            switch (unit)
            {
                case "": case "px": return true;
                case "%": v = v * reference / 100; return true;
                case "pt": v *= 4.0 / 3; return true;
                case "pc": v *= 16; return true;
                case "mm": v *= 96 / 25.4; return true;
                case "cm": v *= 96 / 2.54; return true;
                case "in": v *= 96; return true;
                case "em": case "rem": v *= 16; return true;
                case "ex": v *= 8; return true;
            }
            return false;
        }

        private static double Opacity(string s, double def)
        {
            if (string.IsNullOrWhiteSpace(s)) return def;
            int p = 0;
            if (!Num(s, ref p, out double v)) return def;
            if (s.IndexOf('%', p) >= 0) v /= 100;
            return Math.Max(0, Math.Min(1, v));
        }

        // ---------------------------------------------------------------- sizes

        private static bool ViewBox(SvgNode n, out double x, out double y, out double w, out double h)
        {
            x = y = w = h = 0;
            string vb = n.Get("viewbox");
            if (vb == null) return false;
            int p = 0;
            if (!Num(vb, ref p, out x) || !Num(vb, ref p, out y) || !Num(vb, ref p, out w) || !Num(vb, ref p, out h)) return false;
            return w > 0 && h > 0;
        }

        private static void SizeOf(SvgDocument doc, out int width, out int height)
        {
            SvgNode r = doc.Root;
            bool hasW = r.Get("width") != null && r.Get("width").IndexOf('%') < 0 && Length(r.Get("width"), 0, out double w) && w > 0;
            bool hasH = r.Get("height") != null && r.Get("height").IndexOf('%') < 0 && Length(r.Get("height"), 0, out double h) && h > 0;
            w = 0; h = 0;
            if (hasW) Length(r.Get("width"), 0, out w);
            if (hasH) Length(r.Get("height"), 0, out h);
            bool vb = ViewBox(r, out _, out _, out double vw, out double vh);
            if (hasW && hasH) { }
            else if (hasW && vb) h = w * vh / vw;
            else if (hasH && vb) w = h * vw / vh;
            else if (vb) { w = vw; h = vh; }
            else if (hasW) h = w / 2;
            else if (hasH) w = h * 2;
            else { w = DefaultWidth; h = DefaultHeight; }
            width = (int)Math.Max(1, Math.Min(MaxOutputSide, Math.Round(w)));
            height = (int)Math.Max(1, Math.Min(MaxOutputSide, Math.Round(h)));
        }

        // ---------------------------------------------------------------- rasterising

        /// <summary>
        /// Draws the document at width x height (0xAARRGGBB, not premultiplied, transparent where
        /// nothing is drawn). Null when the size is invalid or beyond <paramref name="maxPixels"/>.
        /// </summary>
        public static WebBitmap Rasterize(SvgDocument doc, int width, int height, long maxPixels)
        {
            if (doc == null || doc.Root == null || width <= 0 || height <= 0 ||
                width > MaxOutputSide || height > MaxOutputSide || (long)width * height > maxPixels)
                return null;
            try
            {
                var r = new Renderer(doc, width, height);
                r.Run();
                return r.ToBitmap();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private struct Mat
        {
            public double A, B, C, D, E, F;
            public static readonly Mat Identity = new Mat { A = 1, D = 1 };
            /// <summary>this applied after <paramref name="inner"/>.</summary>
            public Mat Mul(Mat m) => new Mat
            {
                A = A * m.A + C * m.B, B = B * m.A + D * m.B,
                C = A * m.C + C * m.D, D = B * m.C + D * m.D,
                E = A * m.E + C * m.F + E, F = B * m.E + D * m.F + F
            };
            public double X(double x, double y) => A * x + C * y + E;
            public double Y(double x, double y) => B * x + D * y + F;
            public double Scale => Math.Sqrt(Math.Abs(A * D - B * C));
        }

        private struct Paint
        {
            public byte Mode;     // 0 none, 1 colour, 2 currentColor
            public uint Argb;
        }

        private struct State
        {
            public Paint Fill, Stroke;
            public double FillOpacity, StrokeOpacity, Opacity, StrokeWidth, MiterLimit;
            public bool EvenOdd, Hidden;
            public byte Cap, Join;   // cap: 0 butt 1 round 2 square; join: 0 miter 1 round 2 bevel
            public uint Color;
            public Mat M;
            public double ViewW, ViewH;
        }

        private sealed class Renderer
        {
            private readonly SvgDocument _doc;
            private readonly int _w, _h;
            private readonly int[] _px;           // premultiplied ARGB
            private int _drawn;
            private readonly float[] _cov, _delta;
            private readonly List<int> _scratchStarts = new List<int>();
            private Edge[] _edges = new Edge[256];
            private int _edgeCount;
            private float[] _xs = new float[64];
            private sbyte[] _ds = new sbyte[64];

            public Renderer(SvgDocument doc, int w, int h)
            {
                _doc = doc; _w = w; _h = h;
                _px = new int[w * h];
                _cov = new float[w + 2];
                _delta = new float[w + 2];
            }

            public WebBitmap ToBitmap()
            {
                var o = new int[_px.Length];
                for (int i = 0; i < o.Length; i++)
                {
                    uint p = (uint)_px[i];
                    uint a = p >> 24;
                    if (a == 0) continue;
                    if (a == 255) { o[i] = (int)p; continue; }
                    uint r = Math.Min(255u, ((p >> 16) & 0xFF) * 255 / a);
                    uint g = Math.Min(255u, ((p >> 8) & 0xFF) * 255 / a);
                    uint b = Math.Min(255u, (p & 0xFF) * 255 / a);
                    o[i] = (int)((a << 24) | (r << 16) | (g << 8) | b);
                }
                return new WebBitmap { Width = _w, Height = _h, Pixels = o };
            }

            public void Run()
            {
                SvgNode root = _doc.Root;
                double nw = _doc.NaturalWidth, nh = _doc.NaturalHeight;
                double vx = 0, vy = 0, vw = nw, vh = nh;
                bool hasVb = ViewBox(root, out double bx, out double by, out double bw, out double bh);
                if (hasVb) { vx = bx; vy = by; vw = bw; vh = bh; }
                var st = new State
                {
                    Fill = new Paint { Mode = 1, Argb = 0xFF000000 }, Stroke = new Paint(), FillOpacity = 1, StrokeOpacity = 1,
                    Opacity = 1, StrokeWidth = 1, MiterLimit = 4, Color = 0xFF000000, ViewW = vw, ViewH = vh
                };
                st.M = Fit(root.Get("preserveaspectratio"), vx, vy, vw, vh, 0, 0, _w, _h);
                Draw(root, st, 0, true);
            }

            private static Mat Fit(string par, double vx, double vy, double vw, double vh, double x, double y, double w, double h)
            {
                double sx = w / vw, sy = h / vh;
                double ax = 0.5, ay = 0.5;
                bool none = false, slice = false;
                if (!string.IsNullOrWhiteSpace(par))
                {
                    string[] t = par.Trim().Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                    int k = t.Length > 0 && t[0] == "defer" ? 1 : 0;
                    if (k < t.Length)
                    {
                        string a = t[k];
                        if (a == "none") none = true;
                        else if (a.Length == 8)
                        {
                            ax = a.StartsWith("xMin", StringComparison.Ordinal) ? 0 : a.StartsWith("xMax", StringComparison.Ordinal) ? 1 : 0.5;
                            ay = a.EndsWith("YMin", StringComparison.Ordinal) ? 0 : a.EndsWith("YMax", StringComparison.Ordinal) ? 1 : 0.5;
                        }
                    }
                    slice = t.Length > k + 1 && t[k + 1] == "slice";
                }
                if (!none)
                {
                    double s = slice ? Math.Max(sx, sy) : Math.Min(sx, sy);
                    sx = sy = s;
                }
                double tx = x + (w - vw * sx) * ax - vx * sx;
                double ty = y + (h - vh * sy) * ay - vy * sy;
                return new Mat { A = sx, D = sy, E = tx, F = ty };
            }

            // ---- tree walk

            private void Draw(SvgNode n, State st, int depth, bool isRoot = false)
            {
                if (depth > MaxDepth || _drawn >= MaxDrawn) return;
                string display = n.Get("display");
                if (display != null && display.Trim() == "none") return;
                switch (n.Tag)
                {
                    case "defs": case "symbol": case "clippath": case "mask": case "marker": case "pattern": case "lineargradient":
                    case "radialgradient": case "style": case "title": case "desc": case "metadata": case "script": case "text":
                    case "filter": case "image": case "foreignobject": case "stop":
                        return;
                }
                st = Style(n, st, isRoot);
                string tf = n.Get("transform");
                if (tf != null) st.M = st.M.Mul(Transform(tf));
                switch (n.Tag)
                {
                    case "svg":
                    case "g": case "a": case "switch":
                    {
                        if (n.Tag == "svg" && !isRoot)
                        {
                            Length(n.Get("x"), st.ViewW, out double x);
                            Length(n.Get("y"), st.ViewH, out double y);
                            double w = st.ViewW, h = st.ViewH;
                            if (n.Get("width") != null) Length(n.Get("width"), st.ViewW, out w);
                            if (n.Get("height") != null) Length(n.Get("height"), st.ViewH, out h);
                            if (w <= 0 || h <= 0) return;
                            if (ViewBox(n, out double vx, out double vy, out double vw, out double vh))
                            {
                                st.M = st.M.Mul(Fit(n.Get("preserveaspectratio"), vx, vy, vw, vh, x, y, w, h));
                                st.ViewW = vw; st.ViewH = vh;
                            }
                            else
                            {
                                st.M = st.M.Mul(new Mat { A = 1, D = 1, E = x, F = y });
                                st.ViewW = w; st.ViewH = h;
                            }
                        }
                        foreach (SvgNode c in n.Children)
                        {
                            Draw(c, st, depth + 1);
                            if (n.Tag == "switch") break;
                        }
                        return;
                    }
                    case "use":
                    {
                        string href = n.Get("href");
                        if (href == null || href.Length < 2 || href[0] != '#' || depth > 12) return;
                        if (!_doc.Ids.TryGetValue(href.Substring(1), out SvgNode target) || target == n || IsAncestor(target, n)) return;
                        Length(n.Get("x"), st.ViewW, out double ux);
                        Length(n.Get("y"), st.ViewH, out double uy);
                        st.M = st.M.Mul(new Mat { A = 1, D = 1, E = ux, F = uy });
                        if (target.Tag == "symbol")
                        {
                            State ss = Style(target, st, false);
                            if (ViewBox(target, out double vx, out double vy, out double vw, out double vh))
                            {
                                double w = vw, h = vh;
                                if (n.Get("width") != null) Length(n.Get("width"), st.ViewW, out w);
                                if (n.Get("height") != null) Length(n.Get("height"), st.ViewH, out h);
                                ss.M = ss.M.Mul(Fit(target.Get("preserveaspectratio"), vx, vy, vw, vh, 0, 0, w, h));
                            }
                            foreach (SvgNode c in target.Children) Draw(c, ss, depth + 1);
                        }
                        else
                        {
                            Draw(target, st, depth + 1);
                        }
                        return;
                    }
                }
                if (st.Hidden) return;
                Shape(n, st);
            }

            private static bool IsAncestor(SvgNode candidate, SvgNode node)
            {
                // A use inside the element it references would never end.
                var work = new List<SvgNode> { candidate };
                int guard = 0;
                while (work.Count > 0 && guard++ < 5000)
                {
                    SvgNode x = work[work.Count - 1];
                    work.RemoveAt(work.Count - 1);
                    if (ReferenceEquals(x, node)) return true;
                    work.AddRange(x.Children);
                }
                return false;
            }

            private State Style(SvgNode n, State st, bool isRoot)
            {
                string v;
                if ((v = n.Get("color")) != null && CssValues.Color(v, out uint col)) st.Color = col;
                if ((v = n.Get("fill")) != null) ParsePaint(v, ref st.Fill);
                if ((v = n.Get("stroke")) != null) ParsePaint(v, ref st.Stroke);
                if ((v = n.Get("stroke-width")) != null && Length(v, Math.Sqrt((st.ViewW * st.ViewW + st.ViewH * st.ViewH) / 2), out double sw) && sw >= 0) st.StrokeWidth = sw;
                if ((v = n.Get("fill-opacity")) != null) st.FillOpacity = Opacity(v, st.FillOpacity);
                if ((v = n.Get("stroke-opacity")) != null) st.StrokeOpacity = Opacity(v, st.StrokeOpacity);
                if ((v = n.Get("opacity")) != null) st.Opacity *= Opacity(v, 1);
                if ((v = n.Get("fill-rule")) != null) st.EvenOdd = v.Trim() == "evenodd";
                if ((v = n.Get("stroke-linecap")) != null) { v = v.Trim(); st.Cap = (byte)(v == "round" ? 1 : v == "square" ? 2 : 0); }
                if ((v = n.Get("stroke-linejoin")) != null) { v = v.Trim(); st.Join = (byte)(v == "round" ? 1 : v == "bevel" ? 2 : 0); }
                if ((v = n.Get("stroke-miterlimit")) != null) { int p = 0; if (Num(v, ref p, out double ml) && ml >= 1) st.MiterLimit = ml; }
                if ((v = n.Get("visibility")) != null) { v = v.Trim(); if (v == "hidden" || v == "collapse") st.Hidden = true; else if (v == "visible") st.Hidden = false; }
                return st;
            }

            private void ParsePaint(string v, ref Paint p)
            {
                v = v.Trim();
                if (v.Length == 0) return;
                string lv = v.ToLowerInvariant();
                if (lv == "none") { p.Mode = 0; return; }
                if (lv == "currentcolor") { p.Mode = 2; return; }
                if (lv == "transparent") { p.Mode = 0; return; }
                if (lv.StartsWith("url(", StringComparison.Ordinal))
                {
                    int close = lv.IndexOf(')');
                    string id = close > 4 ? v.Substring(4, close - 4).Trim().Trim('"', '\'') : string.Empty;
                    if (id.StartsWith("#", StringComparison.Ordinal) && _doc.Ids.TryGetValue(id.Substring(1), out SvgNode g) &&
                        GradientColor(g, 0, out uint gc))
                    {
                        p.Mode = 1; p.Argb = gc;
                        return;
                    }
                    // A pattern or a missing reference: the fallback colour after the url(), else nothing.
                    string rest = close > 0 && close + 1 < v.Length ? v.Substring(close + 1).Trim() : string.Empty;
                    if (rest.Length > 0 && rest.ToLowerInvariant() != "none" && CssValues.Color(rest, out uint fb)) { p.Mode = 1; p.Argb = fb; }
                    else p.Mode = 0;
                    return;
                }
                if (CssValues.Color(lv, out uint c))
                {
                    p.Mode = 1;
                    p.Argb = c;
                }
            }

            private bool GradientColor(SvgNode g, int depth, out uint argb)
            {
                argb = 0;
                if (g.Tag != "lineargradient" && g.Tag != "radialgradient") return false;
                long a = 0, r = 0, gg = 0, b = 0;
                int count = 0;
                foreach (SvgNode s in g.Children)
                {
                    if (s.Tag != "stop") continue;
                    uint c = 0xFF000000;
                    string sc = s.Get("stop-color");
                    if (sc != null)
                    {
                        if (sc.Trim().ToLowerInvariant() == "currentcolor") c = 0xFF000000;
                        else if (CssValues.Color(sc, out uint pc)) c = pc;
                    }
                    double op = Opacity(s.Get("stop-opacity"), 1) * (c >> 24) / 255.0;
                    a += (long)(op * 255); r += (c >> 16) & 0xFF; gg += (c >> 8) & 0xFF; b += c & 0xFF;
                    count++;
                }
                if (count == 0)
                {
                    string href = g.Get("href");
                    if (depth < 4 && href != null && href.StartsWith("#", StringComparison.Ordinal) &&
                        _doc.Ids.TryGetValue(href.Substring(1), out SvgNode next) && !ReferenceEquals(next, g))
                        return GradientColor(next, depth + 1, out argb);
                    return false;
                }
                argb = (uint)((a / count) << 24 | (r / count) << 16 | (gg / count) << 8 | (b / count));
                return true;
            }

            private static Mat Transform(string s)
            {
                Mat m = Mat.Identity;
                int p = 0, n = s.Length, guard = 0;
                while (p < n && guard++ < 64)
                {
                    while (p < n && (IsSpace(s[p]) || s[p] == ',')) p++;
                    int ns = p;
                    while (p < n && char.IsLetter(s[p])) p++;
                    if (p == ns) break;
                    string name = s.Substring(ns, p - ns);
                    while (p < n && IsSpace(s[p])) p++;
                    if (p >= n || s[p] != '(') break;
                    p++;
                    var a = new double[6];
                    int cnt = 0;
                    while (cnt < 6 && Num(s, ref p, out double v)) a[cnt++] = v;
                    while (p < n && s[p] != ')') p++;
                    p++;
                    Mat t = Mat.Identity;
                    switch (name)
                    {
                        case "matrix": if (cnt == 6) t = new Mat { A = a[0], B = a[1], C = a[2], D = a[3], E = a[4], F = a[5] }; break;
                        case "translate": if (cnt >= 1) t = new Mat { A = 1, D = 1, E = a[0], F = cnt > 1 ? a[1] : 0 }; break;
                        case "scale": if (cnt >= 1) t = new Mat { A = a[0], D = cnt > 1 ? a[1] : a[0] }; break;
                        case "rotate":
                            if (cnt >= 1)
                            {
                                double r = a[0] * Math.PI / 180, cs = Math.Cos(r), sn = Math.Sin(r);
                                t = new Mat { A = cs, B = sn, C = -sn, D = cs };
                                if (cnt >= 3)
                                    t = new Mat { A = 1, D = 1, E = a[1], F = a[2] }.Mul(t).Mul(new Mat { A = 1, D = 1, E = -a[1], F = -a[2] });
                            }
                            break;
                        case "skewX": if (cnt >= 1) t = new Mat { A = 1, C = Math.Tan(a[0] * Math.PI / 180), D = 1 }; break;
                        case "skewY": if (cnt >= 1) t = new Mat { A = 1, B = Math.Tan(a[0] * Math.PI / 180), D = 1 }; break;
                    }
                    m = m.Mul(t);
                }
                return m;
            }

            // ---- shapes

            private void Shape(SvgNode n, State st)
            {
                var path = new PathBuilder(st.M);
                switch (n.Tag)
                {
                    case "path": ParsePath(n.Get("d"), path); break;
                    case "rect":
                    {
                        Length(n.Get("x"), st.ViewW, out double x);
                        Length(n.Get("y"), st.ViewH, out double y);
                        if (!Length(n.Get("width"), st.ViewW, out double w) || !Length(n.Get("height"), st.ViewH, out double h) || w <= 0 || h <= 0) return;
                        bool hr = Length(n.Get("rx"), st.ViewW, out double rx) && rx >= 0;
                        bool hy = Length(n.Get("ry"), st.ViewH, out double ry) && ry >= 0;
                        if (!hr && hy) rx = ry; else if (hr && !hy) ry = rx; else if (!hr) rx = ry = 0;
                        rx = Math.Min(rx, w / 2); ry = Math.Min(ry, h / 2);
                        if (rx <= 0 || ry <= 0) { path.Move(x, y); path.Line(x + w, y); path.Line(x + w, y + h); path.Line(x, y + h); path.Close(); }
                        else
                        {
                            const double k = 0.5522847498;
                            path.Move(x + rx, y);
                            path.Line(x + w - rx, y);
                            path.Cubic(x + w - rx + rx * k, y, x + w, y + ry - ry * k, x + w, y + ry);
                            path.Line(x + w, y + h - ry);
                            path.Cubic(x + w, y + h - ry + ry * k, x + w - rx + rx * k, y + h, x + w - rx, y + h);
                            path.Line(x + rx, y + h);
                            path.Cubic(x + rx - rx * k, y + h, x, y + h - ry + ry * k, x, y + h - ry);
                            path.Line(x, y + ry);
                            path.Cubic(x, y + ry - ry * k, x + rx - rx * k, y, x + rx, y);
                            path.Close();
                        }
                        break;
                    }
                    case "circle": case "ellipse":
                    {
                        Length(n.Get("cx"), st.ViewW, out double cx);
                        Length(n.Get("cy"), st.ViewH, out double cy);
                        double rx, ry;
                        if (n.Tag == "circle")
                        {
                            if (!Length(n.Get("r"), Math.Sqrt((st.ViewW * st.ViewW + st.ViewH * st.ViewH) / 2), out rx)) return;
                            ry = rx;
                        }
                        else
                        {
                            bool a = Length(n.Get("rx"), st.ViewW, out rx), b = Length(n.Get("ry"), st.ViewH, out ry);
                            if (!a && b) rx = ry; else if (a && !b) ry = rx; else if (!a) return;
                        }
                        if (rx <= 0 || ry <= 0) return;
                        const double kk = 0.5522847498;
                        path.Move(cx + rx, cy);
                        path.Cubic(cx + rx, cy + ry * kk, cx + rx * kk, cy + ry, cx, cy + ry);
                        path.Cubic(cx - rx * kk, cy + ry, cx - rx, cy + ry * kk, cx - rx, cy);
                        path.Cubic(cx - rx, cy - ry * kk, cx - rx * kk, cy - ry, cx, cy - ry);
                        path.Cubic(cx + rx * kk, cy - ry, cx + rx, cy - ry * kk, cx + rx, cy);
                        path.Close();
                        break;
                    }
                    case "line":
                    {
                        Length(n.Get("x1"), st.ViewW, out double x1); Length(n.Get("y1"), st.ViewH, out double y1);
                        Length(n.Get("x2"), st.ViewW, out double x2); Length(n.Get("y2"), st.ViewH, out double y2);
                        path.Move(x1, y1); path.Line(x2, y2);
                        break;
                    }
                    case "polyline": case "polygon":
                    {
                        string pts = n.Get("points");
                        if (pts == null) return;
                        int p = 0, count = 0;
                        while (Num(pts, ref p, out double px) && Num(pts, ref p, out double py))
                        {
                            if (count++ == 0) path.Move(px, py); else path.Line(px, py);
                            if (count > MaxPathPoints) break;
                        }
                        if (n.Tag == "polygon" && count > 0) path.Close();
                        break;
                    }
                    default:
                        return;
                }
                _drawn++;
                path.Finish();
                if (path.Subpaths.Count == 0) return;
                // Fill (open subpaths are closed implicitly for filling).
                if (st.Fill.Mode != 0 && n.Tag != "line")
                {
                    uint c = st.Fill.Mode == 2 ? st.Color : st.Fill.Argb;
                    double alpha = st.FillOpacity * st.Opacity * (c >> 24) / 255.0;
                    if (alpha > 0.001)
                    {
                        _edgeCount = 0;
                        foreach (Sub s in path.Subpaths)
                            AddPolygon(path.Pts, s.Start, s.Count, st.M, false);
                        Fill(st.EvenOdd, c, alpha);
                    }
                }
                if (st.Stroke.Mode != 0 && st.StrokeWidth > 0)
                {
                    uint c = st.Stroke.Mode == 2 ? st.Color : st.Stroke.Argb;
                    double alpha = st.StrokeOpacity * st.Opacity * (c >> 24) / 255.0;
                    if (alpha > 0.001)
                    {
                        _edgeCount = 0;
                        Stroker.Build(path, st, this);
                        Fill(false, c, alpha);
                    }
                }
            }

            /// <summary>Adds a polygon (user-space points), transformed, as edges; orientation is made positive in user space when asked.</summary>
            internal void AddPolygon(double[] pts, int start, int count, Mat m, bool normalise)
            {
                if (count < 3) return;
                if (normalise)
                {
                    double area = 0;
                    for (int i = 0; i < count; i++)
                    {
                        int j = (i + 1) % count;
                        area += pts[(start + i) * 2] * pts[(start + j) * 2 + 1] - pts[(start + j) * 2] * pts[(start + i) * 2 + 1];
                    }
                    if (area < 0)
                    {
                        for (int i = count - 1; i >= 0; i--)
                        {
                            int j = (i + count - 1) % count;
                            AddEdge(m.X(pts[(start + i) * 2], pts[(start + i) * 2 + 1]), m.Y(pts[(start + i) * 2], pts[(start + i) * 2 + 1]),
                                    m.X(pts[(start + j) * 2], pts[(start + j) * 2 + 1]), m.Y(pts[(start + j) * 2], pts[(start + j) * 2 + 1]));
                        }
                        return;
                    }
                }
                for (int i = 0; i < count; i++)
                {
                    int j = (i + 1) % count;
                    AddEdge(m.X(pts[(start + i) * 2], pts[(start + i) * 2 + 1]), m.Y(pts[(start + i) * 2], pts[(start + i) * 2 + 1]),
                            m.X(pts[(start + j) * 2], pts[(start + j) * 2 + 1]), m.Y(pts[(start + j) * 2], pts[(start + j) * 2 + 1]));
                }
            }

            internal void AddEdge(double x0, double y0, double x1, double y1)
            {
                if (_edgeCount >= MaxEdges) return;
                if (double.IsNaN(x0 + y0 + x1 + y1) || double.IsInfinity(x0 + y0 + x1 + y1)) return;
                if (y0 == y1) return;
                x0 = Clamp(x0); y0 = Clamp(y0); x1 = Clamp(x1); y1 = Clamp(y1);
                int dir = 1;
                if (y0 > y1) { double t = x0; x0 = x1; x1 = t; t = y0; y0 = y1; y1 = t; dir = -1; }
                if (y1 <= 0 || y0 >= _h || y0 == y1) return;
                if (_edgeCount == _edges.Length) Array.Resize(ref _edges, _edges.Length * 2);
                _edges[_edgeCount++] = new Edge { X0 = (float)x0, Y0 = (float)y0, Y1 = (float)y1, Slope = (float)((x1 - x0) / (y1 - y0)), Dir = dir };
            }

            private static double Clamp(double v) => v < -1e6 ? -1e6 : v > 1e6 ? 1e6 : v;

            private struct Edge
            {
                public float X0, Y0, Y1, Slope;
                public int Dir;
            }

            private sealed class EdgeOrder : IComparer<Edge>
            {
                public static readonly EdgeOrder Instance = new EdgeOrder();
                public int Compare(Edge a, Edge b) => a.Y0.CompareTo(b.Y0);
            }

            // ---- scanline fill: exact horizontal coverage, 16 sub-scanlines per pixel row

            private void Fill(bool evenOdd, uint color, double alpha)
            {
                int ec = _edgeCount;
                if (ec == 0) return;
                Array.Sort(_edges, 0, ec, EdgeOrder.Instance);
                int sub = _h > 1024 ? 4 : _h > 512 ? 8 : 16;
                float wgt = 1f / sub;
                int next = 0;
                var active = new List<int>();
                int firstRow = Math.Max(0, (int)Math.Floor(_edges[0].Y0));
                // Pixel premultiplied source colour (without coverage).
                int cr = (int)((color >> 16) & 0xFF), cg = (int)((color >> 8) & 0xFF), cb = (int)(color & 0xFF);
                for (int y = firstRow; y < _h; y++)
                {
                    while (next < ec && _edges[next].Y0 < y + 1) active.Add(next++);
                    if (active.Count == 0)
                    {
                        if (next >= ec) break;
                        y = Math.Max(y, (int)Math.Floor(_edges[next].Y0)) - 1;
                        continue;
                    }
                    int minX = _w, maxX = -1;
                    for (int s = 0; s < sub; s++)
                    {
                        float sy = y + (s + 0.5f) * wgt;
                        int m = 0;
                        for (int k = 0; k < active.Count; k++)
                        {
                            Edge e = _edges[active[k]];
                            if (sy < e.Y0 || sy >= e.Y1) continue;
                            if (m == _xs.Length) { Array.Resize(ref _xs, m * 2); Array.Resize(ref _ds, m * 2); }
                            float x = e.X0 + (sy - e.Y0) * e.Slope;
                            int j = m++;
                            while (j > 0 && _xs[j - 1] > x) { _xs[j] = _xs[j - 1]; _ds[j] = _ds[j - 1]; j--; }
                            _xs[j] = x;
                            _ds[j] = (sbyte)e.Dir;
                        }
                        int w = 0;
                        for (int k = 0; k < m; k++)
                        {
                            if (k > 0 && (evenOdd ? (w & 1) != 0 : w != 0))
                                AddSpan(_xs[k - 1], _xs[k], wgt, ref minX, ref maxX);
                            w += _ds[k];
                        }
                    }
                    if (maxX >= 0)
                    {
                        float run = 0;
                        int row = y * _w;
                        for (int x = minX; x <= maxX; x++)
                        {
                            run += _delta[x];
                            float c = _cov[x] + run;
                            _cov[x] = 0; _delta[x] = 0;
                            if (c <= 0.002f) continue;
                            if (c > 1) c = 1;
                            int a = (int)(c * alpha * 255 + 0.5);
                            if (a <= 0) continue;
                            uint d = (uint)_px[row + x];
                            int inv = 255 - a;
                            uint da = (uint)(a + (int)(d >> 24) * inv / 255);
                            uint dr = (uint)(cr * a / 255 + (int)((d >> 16) & 0xFF) * inv / 255);
                            uint dg = (uint)(cg * a / 255 + (int)((d >> 8) & 0xFF) * inv / 255);
                            uint db = (uint)(cb * a / 255 + (int)(d & 0xFF) * inv / 255);
                            _px[row + x] = (int)((Math.Min(da, 255u) << 24) | (Math.Min(dr, 255u) << 16) | (Math.Min(dg, 255u) << 8) | Math.Min(db, 255u));
                        }
                        _delta[maxX + 1] = 0; _cov[maxX + 1] = 0;
                    }
                    for (int k = active.Count - 1; k >= 0; k--)
                        if (_edges[active[k]].Y1 <= y + 1) active.RemoveAt(k);
                }
            }

            private void AddSpan(float xa, float xb, float wgt, ref int minX, ref int maxX)
            {
                if (xa < 0) xa = 0;
                if (xb > _w) xb = _w;
                if (xb <= xa) return;
                int ia = (int)xa, ib = (int)xb;
                if (ia >= _w) return;
                if (ia < minX) minX = ia;
                if (ib > _w - 1) { ib = _w - 1; xb = _w; }
                if (ib > maxX) maxX = ib;
                if (ia == ib) { _cov[ia] += (xb - xa) * wgt; return; }
                _cov[ia] += (ia + 1 - xa) * wgt;
                _cov[ib] += (xb - ib) * wgt;
                if (ib > ia + 1) { _delta[ia + 1] += wgt; _delta[ib] -= wgt; }
            }

            // ---- path data

            private struct Sub { public int Start, Count; public bool Closed; }

            private sealed class PathBuilder
            {
                public double[] Pts = new double[64];
                public int N;                          // points
                public readonly List<Sub> Subpaths = new List<Sub>();
                private readonly double _scale;
                private double _cx, _cy;
                private bool _open;
                private int _start;
                public double StartX, StartY;

                public PathBuilder(Mat m) { _scale = Math.Max(m.Scale, 1e-6); }

                public bool Full => N >= MaxPathPoints;
                public double X => _cx;
                public double Y => _cy;

                private void Add(double x, double y)
                {
                    if (N >= MaxPathPoints) return;
                    if (N * 2 + 2 > Pts.Length) Array.Resize(ref Pts, Pts.Length * 2);
                    Pts[N * 2] = x; Pts[N * 2 + 1] = y; N++;
                    _cx = x; _cy = y;
                }

                private void End(bool closed)
                {
                    if (_open && N - _start > 0)
                        Subpaths.Add(new Sub { Start = _start, Count = N - _start, Closed = closed });
                    _open = false;
                }

                public void Move(double x, double y)
                {
                    End(false);
                    _start = N; _open = true;
                    Add(x, y);
                    StartX = x; StartY = y;
                }

                public void Line(double x, double y)
                {
                    if (!_open) Move(_cx, _cy);
                    Add(x, y);
                }

                public void Close()
                {
                    if (!_open) return;
                    End(true);
                    _cx = StartX; _cy = StartY;
                }

                public void Cubic(double x1, double y1, double x2, double y2, double x3, double y3)
                {
                    if (!_open) Move(_cx, _cy);
                    double x0 = _cx, y0 = _cy;
                    double len = (Dist(x0, y0, x1, y1) + Dist(x1, y1, x2, y2) + Dist(x2, y2, x3, y3)) * _scale;
                    int n = (int)Math.Max(4, Math.Min(96, Math.Ceiling(Math.Sqrt(len) * 1.6)));
                    for (int i = 1; i <= n; i++)
                    {
                        double t = (double)i / n, u = 1 - t;
                        double a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
                        Add(a * x0 + b * x1 + c * x2 + d * x3, a * y0 + b * y1 + c * y2 + d * y3);
                    }
                }

                public void Quad(double x1, double y1, double x2, double y2)
                {
                    double x0 = _cx, y0 = _cy;
                    Cubic(x0 + 2.0 / 3 * (x1 - x0), y0 + 2.0 / 3 * (y1 - y0), x2 + 2.0 / 3 * (x1 - x2), y2 + 2.0 / 3 * (y1 - y2), x2, y2);
                }

                public void Arc(double rx, double ry, double rot, bool large, bool sweep, double x, double y)
                {
                    double x0 = _cx, y0 = _cy;
                    if (x0 == x && y0 == y) return;
                    rx = Math.Abs(rx); ry = Math.Abs(ry);
                    if (rx < 1e-9 || ry < 1e-9) { Line(x, y); return; }
                    double phi = rot * Math.PI / 180, cp = Math.Cos(phi), sp = Math.Sin(phi);
                    double dx = (x0 - x) / 2, dy = (y0 - y) / 2;
                    double x1 = cp * dx + sp * dy, y1 = -sp * dx + cp * dy;
                    double lam = x1 * x1 / (rx * rx) + y1 * y1 / (ry * ry);
                    if (lam > 1) { double s = Math.Sqrt(lam); rx *= s; ry *= s; }
                    double num = rx * rx * ry * ry - rx * rx * y1 * y1 - ry * ry * x1 * x1;
                    double den = rx * rx * y1 * y1 + ry * ry * x1 * x1;
                    double co = den == 0 ? 0 : Math.Sqrt(Math.Max(0, num / den));
                    if (large == sweep) co = -co;
                    double cxp = co * rx * y1 / ry, cyp = -co * ry * x1 / rx;
                    double cx = cp * cxp - sp * cyp + (x0 + x) / 2, cy = sp * cxp + cp * cyp + (y0 + y) / 2;
                    double th1 = Math.Atan2((y1 - cyp) / ry, (x1 - cxp) / rx);
                    double th2 = Math.Atan2((-y1 - cyp) / ry, (-x1 - cxp) / rx);
                    double dth = th2 - th1;
                    if (sweep && dth < 0) dth += 2 * Math.PI;
                    else if (!sweep && dth > 0) dth -= 2 * Math.PI;
                    if (!_open) Move(_cx, _cy);
                    double r = Math.Max(rx, ry) * _scale;
                    int n = (int)Math.Max(4, Math.Min(256, Math.Ceiling(Math.Abs(dth) / (2 * Math.PI) * (12 + Math.Sqrt(r) * 6))));
                    for (int i = 1; i <= n; i++)
                    {
                        double th = th1 + dth * i / n;
                        double ex = rx * Math.Cos(th), ey = ry * Math.Sin(th);
                        if (i == n) Add(x, y);
                        else Add(cp * ex - sp * ey + cx, sp * ex + cp * ey + cy);
                    }
                }

                public void Finish() => End(false);

                private static double Dist(double ax, double ay, double bx, double by)
                {
                    double dx = ax - bx, dy = ay - by;
                    return Math.Sqrt(dx * dx + dy * dy);
                }
            }

            private static void ParsePath(string d, PathBuilder pb)
            {
                try
                {
                    ParsePathCore(d, pb);
                }
                finally
                {
                    pb.Finish();
                }
            }

            private static void ParsePathCore(string d, PathBuilder pb)
            {
                if (string.IsNullOrEmpty(d)) return;
                int p = 0, n = d.Length;
                char cmd = '\0', prev = '\0';
                double lx = 0, ly = 0;      // last control point, for S and T
                double cx = 0, cy = 0;
                int guard = 0;
                while (p < n && !pb.Full && guard++ < 400000)
                {
                    while (p < n && (IsSpace(d[p]) || d[p] == ',')) p++;
                    if (p >= n) break;
                    char c = d[p];
                    if (char.IsLetter(c))
                    {
                        if ("MmLlHhVvCcSsQqTtAaZz".IndexOf(c) < 0) return;
                        cmd = c; p++;
                        if (cmd == 'z' || cmd == 'Z')
                        {
                            pb.Close();
                            cx = pb.StartX; cy = pb.StartY;
                            prev = 'z';
                            continue;
                        }
                    }
                    else if (cmd == '\0' || cmd == 'z' || cmd == 'Z')
                    {
                        return;   // a number with no command
                    }
                    bool rel = char.IsLower(cmd);
                    char up = char.ToUpperInvariant(cmd);
                    double a, b, e, f, g, h;
                    switch (up)
                    {
                        case 'M':
                            if (!Num(d, ref p, out a) || !Num(d, ref p, out b)) return;
                            if (rel) { a += cx; b += cy; }
                            pb.Move(a, b); cx = a; cy = b;
                            cmd = rel ? 'l' : 'L';
                            break;
                        case 'L':
                            if (!Num(d, ref p, out a) || !Num(d, ref p, out b)) return;
                            if (rel) { a += cx; b += cy; }
                            pb.Line(a, b); cx = a; cy = b;
                            break;
                        case 'H':
                            if (!Num(d, ref p, out a)) return;
                            if (rel) a += cx;
                            pb.Line(a, cy); cx = a;
                            break;
                        case 'V':
                            if (!Num(d, ref p, out a)) return;
                            if (rel) a += cy;
                            pb.Line(cx, a); cy = a;
                            break;
                        case 'C':
                            if (!Num(d, ref p, out a) || !Num(d, ref p, out b) || !Num(d, ref p, out e) || !Num(d, ref p, out f) ||
                                !Num(d, ref p, out g) || !Num(d, ref p, out h)) return;
                            if (rel) { a += cx; b += cy; e += cx; f += cy; g += cx; h += cy; }
                            pb.Cubic(a, b, e, f, g, h); lx = e; ly = f; cx = g; cy = h;
                            break;
                        case 'S':
                            if (!Num(d, ref p, out e) || !Num(d, ref p, out f) || !Num(d, ref p, out g) || !Num(d, ref p, out h)) return;
                            if (rel) { e += cx; f += cy; g += cx; h += cy; }
                            if (prev == 'C' || prev == 'S') { a = 2 * cx - lx; b = 2 * cy - ly; } else { a = cx; b = cy; }
                            pb.Cubic(a, b, e, f, g, h); lx = e; ly = f; cx = g; cy = h;
                            break;
                        case 'Q':
                            if (!Num(d, ref p, out a) || !Num(d, ref p, out b) || !Num(d, ref p, out e) || !Num(d, ref p, out f)) return;
                            if (rel) { a += cx; b += cy; e += cx; f += cy; }
                            pb.Quad(a, b, e, f); lx = a; ly = b; cx = e; cy = f;
                            break;
                        case 'T':
                            if (!Num(d, ref p, out e) || !Num(d, ref p, out f)) return;
                            if (rel) { e += cx; f += cy; }
                            if (prev == 'Q' || prev == 'T') { a = 2 * cx - lx; b = 2 * cy - ly; } else { a = cx; b = cy; }
                            pb.Quad(a, b, e, f); lx = a; ly = b; cx = e; cy = f;
                            break;
                        case 'A':
                        {
                            if (!Num(d, ref p, out a) || !Num(d, ref p, out b) || !Num(d, ref p, out e)) return;
                            if (!Flag(d, ref p, out bool large) || !Flag(d, ref p, out bool sweep)) return;
                            if (!Num(d, ref p, out f) || !Num(d, ref p, out g)) return;
                            if (rel) { f += cx; g += cy; }
                            pb.Arc(a, b, e, large, sweep, f, g); cx = f; cy = g;
                            break;
                        }
                        default:
                            return;
                    }
                    prev = up == 'M' ? 'M' : up;
                }
            }

            private static bool Flag(string s, ref int p, out bool v)
            {
                v = false;
                while (p < s.Length && (IsSpace(s[p]) || s[p] == ',')) p++;
                if (p >= s.Length || (s[p] != '0' && s[p] != '1')) return false;
                v = s[p] == '1';
                p++;
                return true;
            }

            // ---- strokes: every segment, join and cap becomes a positively oriented polygon; nonzero fill unites them

            private static class Stroker
            {
                public static void Build(PathBuilder path, State st, Renderer r)
                {
                    double hw = st.StrokeWidth / 2;
                    double devR = hw * Math.Max(st.M.Scale, 1e-6);
                    int circleN = (int)Math.Max(8, Math.Min(48, Math.Ceiling(devR * 2) + 8));
                    var tmp = new double[Math.Max(16, circleN * 2 + 8)];
                    foreach (Sub s in path.Subpaths)
                    {
                        // Drop repeated points.
                        var xs = new List<double>(s.Count * 2);
                        double lx = double.NaN, ly = double.NaN;
                        for (int i = 0; i < s.Count; i++)
                        {
                            double x = path.Pts[(s.Start + i) * 2], y = path.Pts[(s.Start + i) * 2 + 1];
                            if (Math.Abs(x - lx) < 1e-9 && Math.Abs(y - ly) < 1e-9) continue;
                            xs.Add(x); xs.Add(y); lx = x; ly = y;
                        }
                        int cnt = xs.Count / 2;
                        bool closed = s.Closed;
                        if (closed && cnt > 1 && Math.Abs(xs[0] - xs[cnt * 2 - 2]) < 1e-9 && Math.Abs(xs[1] - xs[cnt * 2 - 1]) < 1e-9) { cnt--; }
                        if (cnt == 1)
                        {
                            if (st.Cap == 1) Circle(r, st.M, xs[0], xs[1], hw, circleN, tmp);
                            else if (st.Cap == 2) Quad(r, st.M, xs[0] - hw, xs[1] - hw, xs[0] + hw, xs[1] - hw, xs[0] + hw, xs[1] + hw, xs[0] - hw, xs[1] + hw);
                            continue;
                        }
                        if (cnt < 2) continue;
                        if (cnt == 2) closed = false;
                        int segs = closed ? cnt : cnt - 1;
                        double pdx = 0, pdy = 0;       // previous direction
                        bool havePrev = false;
                        double fdx = 0, fdy = 0;
                        for (int i = 0; i < segs; i++)
                        {
                            int j = (i + 1) % cnt;
                            double x0 = xs[i * 2], y0 = xs[i * 2 + 1], x1 = xs[j * 2], y1 = xs[j * 2 + 1];
                            double dx = x1 - x0, dy = y1 - y0, len = Math.Sqrt(dx * dx + dy * dy);
                            if (len < 1e-12) continue;
                            dx /= len; dy /= len;
                            double nx = -dy * hw, ny = dx * hw;
                            double ax = x0, ay = y0, bx = x1, by = y1;
                            if (!closed && st.Cap == 2)
                            {
                                if (i == 0) { ax -= dx * hw; ay -= dy * hw; }
                                if (i == segs - 1) { bx += dx * hw; by += dy * hw; }
                            }
                            Quad(r, st.M, ax + nx, ay + ny, bx + nx, by + ny, bx - nx, by - ny, ax - nx, ay - ny);
                            if (havePrev) Join(r, st, x0, y0, pdx, pdy, dx, dy, hw, circleN, tmp);
                            else { fdx = dx; fdy = dy; }
                            havePrev = true;
                            pdx = dx; pdy = dy;
                        }
                        if (closed && havePrev) Join(r, st, xs[0], xs[1], pdx, pdy, fdx, fdy, hw, circleN, tmp);
                        if (!closed && st.Cap == 1)
                        {
                            Circle(r, st.M, xs[0], xs[1], hw, circleN, tmp);
                            Circle(r, st.M, xs[cnt * 2 - 2], xs[cnt * 2 - 1], hw, circleN, tmp);
                        }
                    }
                }

                private static void Join(Renderer r, State st, double x, double y, double d0x, double d0y, double d1x, double d1y, double hw, int circleN, double[] tmp)
                {
                    double cross = d0x * d1y - d0y * d1x, dot = d0x * d1x + d0y * d1y;
                    if (Math.Abs(cross) < 1e-6 && dot > 0) return;
                    double s = cross > 0 ? -1 : 1;
                    double ax = x + s * (-d0y) * hw, ay = y + s * d0x * hw;
                    double bx = x + s * (-d1y) * hw, by = y + s * d1x * hw;
                    if (st.Join == 1 && dot < 0.97) { Circle(r, st.M, x, y, hw, circleN, tmp); return; }
                    if (st.Join == 0)
                    {
                        double ratio = 1 / Math.Sqrt(Math.Max(1e-9, (1 + dot) / 2));
                        if (ratio <= st.MiterLimit && 1 + dot > 1e-6)
                        {
                            double k = s * hw / (1 + dot);
                            double tx = x + k * (-d0y - d1y), ty = y + k * (d0x + d1x);
                            Quad(r, st.M, x, y, ax, ay, tx, ty, bx, by);
                            return;
                        }
                    }
                    Quad(r, st.M, x, y, ax, ay, bx, by, bx, by);
                }

                private static void Circle(Renderer r, Mat m, double cx, double cy, double rad, int n, double[] tmp)
                {
                    for (int i = 0; i < n; i++)
                    {
                        double a = 2 * Math.PI * i / n;
                        tmp[i * 2] = cx + rad * Math.Cos(a);
                        tmp[i * 2 + 1] = cy + rad * Math.Sin(a);
                    }
                    r.AddPolygon(tmp, 0, n, m, true);
                }

                private static void Quad(Renderer r, Mat m, double x0, double y0, double x1, double y1, double x2, double y2, double x3, double y3)
                {
                    var q = new[] { x0, y0, x1, y1, x2, y2, x3, y3 };
                    r.AddPolygon(q, 0, 4, m, true);
                }
            }
        }
    }
}
