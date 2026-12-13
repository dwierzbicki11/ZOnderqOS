#nullable disable
using System;
using System.Collections.Generic;
using System.Text;

namespace ZonderqOS.Web
{
    /// <summary>The four faces of the system font (11, 13, 16 semibold, 21 bold px).</summary>
    public enum WebFont
    {
        Small = 0,
        Body = 1,
        Subheading = 2,
        Heading = 3
    }

    /// <summary>How a run is coloured by the renderer.</summary>
    public enum WebTextKind
    {
        Normal,
        Strong,
        Link,
        Heading,
        Code,
        Muted,
        Quote,
        Marker
    }

    public interface IWebTextMeasurer
    {
        int Width(string text, WebFont font);
        int LineHeight(WebFont font);
    }

    /// <summary>A piece of text on one line, in page coordinates.</summary>
    public sealed class WebRun
    {
        public string Text;
        public int X;
        public int Width;
        public WebFont Font;
        public WebTextKind Kind;
        public int LinkIndex = -1;
        public int ControlIndex = -1;   // a form control box (WebForms.Controls); Text is empty
        public WebImage Image;          // an image: Width x ImageHeight, bottom on the line's baseline; Text is empty
        public int ImageHeight;
        public int InlineHeight;        // an atomic inline box (display:inline-block) reserves this height; Text is empty
        public int BoxIndex = -1;       // its WebBox, so text-align can move the box with the line
        // Page styles (only when the layout is Styled): 0 = the renderer's default for Kind.
        public uint Color;
        public uint Background;         // the colour behind the text (0 = the page background)
        public bool OwnBackground;      // an inline element's background: filled behind the run
        public CssDecoration Decoration;
    }

    /// <summary>A block element's background and borders, drawn before the text.</summary>
    public sealed class WebBox
    {
        public int X, Y, Width, Height;
        public uint Color;
        public bool Fill = true;         // false for a border-only box
        public int BorderTop, BorderRight, BorderBottom, BorderLeft;
        public uint BorderColor;
        public CssBorderStyle BorderStyle;

        public bool HasBorder => BorderTop > 0 || BorderRight > 0 || BorderBottom > 0 || BorderLeft > 0;
    }

    public sealed class WebLine
    {
        public int Y;
        public int Height;
        public bool IsRule;       // horizontal rule (hr): drawn across RuleX..RuleX+RuleWidth
        public int RuleX;
        public int RuleWidth;
        internal CssAlign Align;  // text-align of the block the line belongs to
        internal int Left, Right; // that block's content edges
        public readonly List<WebRun> Runs = new List<WebRun>();
    }

    public sealed class WebLink
    {
        public string Href;
        public WebUrl Target;     // null when the scheme is not supported (mailto:, javascript:)
    }

    public sealed class WebLayout
    {
        public readonly List<WebLine> Lines = new List<WebLine>();
        public readonly List<WebLink> Links = new List<WebLink>();
        public readonly Dictionary<string, int> Anchors = new Dictionary<string, int>(StringComparer.Ordinal);
        public int Width;
        public int ContentHeight;
        public bool Truncated;
        /// <summary>An image without a declared size is still loading: lay out again once it arrives.</summary>
        public bool WaitsForImages;
        /// <summary>Laid out with the page's style sheets: draw with page colours on PageBackground.</summary>
        public bool Styled;
        public uint PageBackground = 0xFFFFFFFF;
        public readonly List<WebBox> Boxes = new List<WebBox>();
        /// <summary>Approximate managed memory of the layout (lines, runs, links, anchors).</summary>
        public long EstimatedBytes;

        /// <summary>The tallest line (lines beside a float overlap it, so lookups look this far back).</summary>
        public int MaxLineHeight = 1;

        /// <summary>
        /// Index of the first line that may reach below <paramref name="y"/>. Lines are in
        /// order of their top; beside a float they overlap, so later lines can end higher.
        /// </summary>
        public int FirstLineAtOrBelow(int y)
        {
            int lo = 0, hi = Lines.Count - 1, found = Lines.Count;
            long limit = (long)y - MaxLineHeight;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (Lines[mid].Y > limit) { found = mid; hi = mid - 1; }
                else lo = mid + 1;
            }
            while (found < Lines.Count && Lines[found].Y + Lines[found].Height <= y && Lines[found].Height >= MaxLineHeight)
                found++;
            return found;
        }

        /// <summary>The link under a page-coordinate point, or -1.</summary>
        public int LinkAt(int x, int y)
        {
            WebRun r = RunAt(x, y);
            return r != null ? r.LinkIndex : -1;
        }

        /// <summary>The form control under a page-coordinate point, or -1.</summary>
        public int ControlAt(int x, int y)
        {
            WebRun r = RunAt(x, y);
            return r != null ? r.ControlIndex : -1;
        }

        private WebRun RunAt(int x, int y)
        {
            for (int i = FirstLineAtOrBelow(y); i < Lines.Count && Lines[i].Y <= y; i++)
            {
                WebLine line = Lines[i];
                if (y >= line.Y + line.Height)
                    continue;
                foreach (WebRun r in line.Runs)
                {
                    if (x >= r.X && x < r.X + r.Width)
                        return r;
                }
            }
            return null;
        }

        /// <summary>The y of the line holding a control's box, or -1.</summary>
        public int ControlTop(int control)
        {
            foreach (WebLine l in Lines)
                foreach (WebRun r in l.Runs)
                    if (r.ControlIndex == control)
                        return l.Y;
            return -1;
        }
    }

    /// <summary>
    /// Lays a parsed page out as lines of text runs for a given width: block
    /// elements, headings, paragraphs, lists, block quotes, preformatted text,
    /// tables (one row per line), rules, links and form controls as labels.
    /// CSS is not applied, except that inline display:none and the hidden
    /// attribute hide an element.
    /// </summary>
    public sealed partial class WebLayoutEngine
    {
        public const int Margin = 12;
        public const int ListIndent = 24;
        public const int CellGap = 18;
        public const int MaxLines = 30000;
        public const int BoxPad = 6;      // extra height of a line holding form control boxes

        private int _inlineBlockDepth;

        private readonly IWebTextMeasurer _m;
        private readonly WebForms _forms;
        private readonly WebUrl _base;
        private readonly WebLayout _layout = new WebLayout();
        private readonly int _width;

        // Inline state
        private WebLine _line;
        private int _x;
        private int _y;
        private int _indent;
        private int _pendingMargin;
        private bool _pendingSpace;
        private int _pendingGap;
        private int _pre;
        private WebFont _font = WebFont.Body;
        private WebTextKind _kind = WebTextKind.Normal;
        private int _link = -1;
        private bool _breakPending;   // a generic block ended or began: break before the next content
        // Page styles (null in reader mode): the current element's computed style and what it means here.
        private readonly CssCascade _css;
        private CssComputed _style;
        private uint _color;          // 0 = the renderer's default for the kind
        private uint _textBg;         // opaque colour behind the text, 0 = the page background
        private bool _ownBg;          // _textBg comes from an inline element: fill it behind runs
        private CssDecoration _deco;
        private CssAlign _align;
        private int _right;           // right edge of the current block's content
        private string _nextMarker;   // the bullet or number WalkList chose for the next li
        private int _cell;            // depth of td/th: cells share a line, so blocks in them get no margins or boxes
        private int _rowTop = -1;     // top of the current table row (for row backgrounds)
        private readonly List<WebBox> _rowBoxes = new List<WebBox>();
        private int _form;            // depth of <form>: controls outside a form only work with JavaScript
        private HtmlNode _skip;       // the <main> element, already laid out first
        private readonly int[] _spaceWidth = new int[4];
        // Text of the line's last run while words are still merged into it; written
        // to the run once (FlushRunText), instead of a string concatenation per word.
        private readonly StringBuilder _runText = new StringBuilder(256);
        private WebRun _openRun;

        private readonly WebImageSet _images;

        private WebLayoutEngine(IWebTextMeasurer m, WebUrl baseUrl, int width, WebForms forms, CssCascade css, WebImageSet images)
        {
            _images = images;
            _m = m;
            _forms = forms;
            _base = baseUrl;
            _css = css;
            _width = Math.Max(120, width);
            _right = _width - Margin;
            _layout.Width = _width;
            _indent = Margin;
            _y = Margin;
            for (int f = 0; f < 4; f++)
                _spaceWidth[f] = Math.Max(3, m.Width(" ", (WebFont)f));
        }

        public static WebLayout Build(HtmlDocument doc, WebUrl baseUrl, int width, IWebTextMeasurer measurer, WebForms forms = null,
            CssCascade css = null, WebImageSet images = null)
        {
            var e = new WebLayoutEngine(measurer, baseUrl, width, forms ?? WebForms.Build(doc), css, images);
            HtmlNode body = doc.Root.Find("body") ?? doc.Root;
            if (css != null)
                e.StartStyles(doc, body);
            // Content first: the page's <main> comes before its menus and sidebars,
            // which follow after a rule (a text browser has no columns).
            HtmlNode main = body.Find("main");
            if (main != null && !IsHidden(main) && HasText(main, 200))
            {
                // The ancestor filter needs main's ancestors on its stack (and their styles).
                var chain = new List<HtmlNode>();
                for (HtmlNode a = main.Parent; a != null && !ReferenceEquals(a, body) && a.Tag != null; a = a.Parent)
                    chain.Add(a);
                CssComputed outer = e._style;
                if (css != null)
                {
                    for (int k = chain.Count - 1; k >= 0; k--)
                    {
                        e._style = css.Compute(chain[k], e._style, false);
                        css.Push(chain[k]);
                    }
                }
                e.Element(main);
                if (css != null)
                {
                    for (int k = 0; k < chain.Count; k++) css.Pop();
                    e._style = outer;
                }
                e.Block(8);
                e._layout.Lines.Add(new WebLine { Y = e._y + e._pendingMargin, Height = 9, IsRule = true, RuleX = Margin, RuleWidth = e.Right - Margin });
                e._y += e._pendingMargin + 9;
                e._pendingMargin = 0;
                e.Block(8);
                e._skip = main;
            }
            e.Walk(body);
            e.FinishLine();
            e.ClearFloats();
            e.SortLines();
            e._layout.ContentHeight = e._y + Margin;
            e._layout.EstimatedBytes = e.EstimateLayoutBytes();
            return e._layout;
        }

        // ---- floats ------------------------------------------------------------
        // A float gets its own rectangle at the left or right edge; lines of the normal
        // flow that start beside it are shortened. Floats inside floats, table cells and
        // preformatted text are laid out in the flow.

        private sealed class FloatArea
        {
            public int Top, Bottom, Left, Right;
            public bool IsRight;
        }

        private const int FloatGap = 12;
        private const int MinFlowWidth = 120;
        private readonly List<FloatArea> _floats = new List<FloatArea>();
        private int _floatDepth;
        private bool _floatsUsed;

        private int LineTop => _line != null ? _line.Y : _y + _pendingMargin;

        /// <summary>The right edge for text at the current line: the block's edge, or left of a float beside it.</summary>
        private int Right => _floats.Count == 0 || _floatDepth > 0 ? _right : FloatEdges(LineTop, 1, _indent, _right, out _, true);

        /// <summary>The left edge for text at the current line.</summary>
        private int Left => _floats.Count == 0 || _floatDepth > 0 ? _indent : FloatEdges(LineTop, 1, _indent, _right, out _, false);

        /// <summary>The free span [left, right) between the floats overlapping rows y..y+h of the block [l, r).</summary>
        private int FloatEdges(int y, int h, int l, int r, out int left, bool wantRight)
        {
            left = l;
            int right = r;
            foreach (FloatArea f in _floats)
            {
                if (y >= f.Bottom || y + h <= f.Top)
                    continue;
                if (f.IsRight)
                {
                    if (f.Left < right && f.Right > l) right = Math.Max(l, f.Left - FloatGap);
                }
                else if (f.Right > left && f.Left < r)
                {
                    left = Math.Min(r, f.Right + FloatGap);
                }
            }
            return wantRight ? right : left;
        }

        /// <summary>The lowest bottom of the floats overlapping row y (or y when none does).</summary>
        private int NextFloatBottom(int y)
        {
            int next = int.MaxValue;
            foreach (FloatArea f in _floats)
                if (y >= f.Top && y < f.Bottom && f.Bottom < next)
                    next = f.Bottom;
            return next == int.MaxValue ? y : next;
        }

        /// <summary>clear: the flow continues below every float.</summary>
        private void ClearFloats()
        {
            if (_floats.Count == 0 || _floatDepth > 0)
                return;
            FinishLine();
            int bottom = 0;
            foreach (FloatArea f in _floats) bottom = Math.Max(bottom, f.Bottom);
            if (bottom > _y + _pendingMargin)
            {
                _y = bottom;
                _pendingMargin = 0;
            }
            _floats.Clear();
        }

        /// <summary>The width a float takes: its CSS or attribute width, else its widest sized image.</summary>
        private int FloatWidth(HtmlNode n, CssComputed cs, int avail)
        {
            int w = ResolveLength(cs.Width, cs.WidthSpec, cs.FontPx, avail, -1);
            if (w <= 0)
            {
                w = PixelAttribute(n, "width");
                if (w <= 0)
                {
                    int budget = 400;
                    w = WidestImage(n, ref budget);
                    if (w > 0 && HasText(n, 1))
                    {
                        // Images and text (a figure with a caption, page indicators): shrink to
                        // fit a short text; a long text makes it a block in the flow instead.
                        if (!HasText(n, ShortItemChars))
                            w = Math.Max(w, _m.Width(WebText.CollapseWhitespace(CollectText(n)), _font) + 8);
                        else if (w < 160)
                            w = -1;
                    }
                    if (w > 0) w += 8;
                }
            }
            if (w <= 0)
                return -1;
            int maxW = ResolveLength(cs.MaxWidth, cs.MaxWidthSpec, cs.FontPx, avail, -1);
            if (maxW > 0) w = Math.Min(w, maxW);
            int minW = ResolveLength(cs.MinWidth, cs.MinWidthSpec, cs.FontPx, avail, -1);
            if (minW > 0) w = Math.Max(w, minW);
            return w + Math.Min(cs.Indent, 48);
        }

        private static string CollectText(HtmlNode n)
        {
            var sb = new StringBuilder();
            AppendText(n, sb);
            return sb.ToString();
        }

        private static void AppendText(HtmlNode n, StringBuilder sb)
        {
            foreach (HtmlNode c in n.Children)
            {
                if (sb.Length > 400) return;
                if (c.IsText) sb.Append(c.Text).Append(' ');
                else if (c.Tag != "script" && c.Tag != "style") AppendText(c, sb);
            }
        }

        private static int WidestImage(HtmlNode n, ref int budget)
        {
            int widest = 0;
            foreach (HtmlNode c in n.Children)
            {
                if (c.IsText || --budget < 0)
                    continue;
                if (c.Tag == "img")
                    widest = Math.Max(widest, PixelAttribute(c, "width"));
                else
                    widest = Math.Max(widest, WidestImage(c, ref budget));
            }
            return widest;
        }

        /// <summary>
        /// Lays a floated element out in its own rectangle beside the flow. False when it
        /// does not fit (narrow window, unknown width): it is then laid out in the flow.
        /// </summary>
        private HtmlNode _floatingNow;

        private const int ShortItemChars = 60;

        /// <summary>True when the element holds a list, table, heading, form field, image with a size or paragraph.</summary>
        private static bool HasBlockContent(HtmlNode n)
        {
            int budget = 60;
            return HasBlockContent(n, ref budget);
        }

        private static bool HasBlockContent(HtmlNode n, ref int budget)
        {
            foreach (HtmlNode c in n.Children)
            {
                if (c.IsText || --budget < 0)
                    continue;
                switch (c.Tag)
                {
                    case "ul": case "ol": case "table": case "p": case "h1": case "h2": case "h3": case "h4": case "h5": case "h6":
                    case "form": case "textarea": case "select": case "pre": case "blockquote": case "dl": case "nav":
                        return true;
                }
                if (HasBlockContent(c, ref budget))
                    return true;
            }
            return false;
        }

        private bool LayoutFloatOnce(HtmlNode n, CssComputed cs)
        {
            HtmlNode outer = _floatingNow;
            _floatingNow = n;
            try { return LayoutFloat(n, cs); }
            finally { _floatingNow = outer; }
        }

        private bool LayoutFloat(HtmlNode n, CssComputed cs)
        {
            int avail = _right - _indent;
            int w = FloatWidth(n, cs, avail);
            if (w < 24 || w > avail - MinFlowWidth || w * 10 > avail * 7)
                return false;

            FinishLine();
            int top = _y + _pendingMargin;
            int left = 0;
            for (int guard = 0; guard < 64; guard++)
            {
                int free = FloatEdges(top, 1, _indent, _right, out int l, true);
                if (free - l >= w)
                {
                    left = cs.Float == CssFloat.Right ? free - w : l;
                    break;
                }
                int next = NextFloatBottom(top);
                if (next <= top) { left = cs.Float == CssFloat.Right ? _right - w : _indent; break; }
                top = next;
            }

            // Lay the element out as a block of width w at (left, top), then return to the flow.
            int savedY = _y, savedPending = _pendingMargin, savedIndent = _indent, savedRight = _right;
            bool savedSpace = _pendingSpace;
            int savedGap = _pendingGap;
            _y = top;
            _pendingMargin = 0;
            _indent = left;
            _right = left + w;
            _floatDepth++;
            Element(n);
            FinishLine();
            _floatDepth--;
            int bottom = _y + _pendingMargin;
            _y = savedY;
            _pendingMargin = savedPending;
            _indent = savedIndent;
            _right = savedRight;
            _pendingSpace = savedSpace;
            _pendingGap = savedGap;
            if (bottom > top)
                _floats.Add(new FloatArea { Top = top, Bottom = bottom + 4, Left = left, Right = left + w, IsRight = cs.Float == CssFloat.Right });
            _floatsUsed = true;
            return true;
        }

        /// <summary>Lines are made in document order; beside floats that is not top-to-bottom order.</summary>
        private void SortLines()
        {
            List<WebLine> lines = _layout.Lines;
            int max = 1;
            foreach (WebLine l in lines) max = Math.Max(max, l.Height);
            _layout.MaxLineHeight = max;
            if (!_floatsUsed)
                return;
            // Stable: equal tops keep their order.
            var keyed = new KeyValuePair<long, WebLine>[lines.Count];
            for (int i = 0; i < lines.Count; i++)
                keyed[i] = new KeyValuePair<long, WebLine>(((long)lines[i].Y << 24) | (uint)i, lines[i]);
            Array.Sort(keyed, (a, b) => a.Key.CompareTo(b.Key));
            for (int i = 0; i < keyed.Length; i++) lines[i] = keyed[i].Value;
        }

        /// <summary>The root and body styles: inherited by everything, and the page background.</summary>
        private void StartStyles(HtmlDocument doc, HtmlNode body)
        {
            _layout.Styled = _css.RuleCount > 0 || doc.HasInlineStyle;
            // A page without <html> or <body> still has them, as in browsers: rules for
            // :root, html and body apply to stand-ins that are not part of the tree.
            HtmlNode html = doc.Root.Find("html") ?? HtmlNode.Element("html");
            var initial = new CssComputed();
            CssComputed root = _css.Compute(html, initial, true);
            _css.Push(html);
            HtmlNode bodyStyle = body.Tag != null && !ReferenceEquals(body, doc.Root) ? body : new HtmlNode { Tag = "body", Parent = html };
            _style = _css.Compute(bodyStyle, root, false);
            _css.Push(bodyStyle);
            uint bg = _style.Background != 0 ? _style.Background : root.Background;
            _layout.PageBackground = bg != 0 ? CssValues.Over(bg, 0xFFFFFFFF) : 0xFFFFFFFF;
            _color = _style.Color;
            _align = _style.Align;
            _font = MapFont(_style.FontPx);
            // The body's own column: width/max-width with auto margins (a centred reading column).
            int avail = _right - _indent;
            bool column = _style.WidthSet || _style.MinWidthSet || _style.MaxWidthSet ||
                          _style.MarginLeftAuto || _style.MarginRightAuto;
            if (column && avail > 0)
            {
                ResolveBlockBox(_style, _style.FontPx, avail, out int ml, out _, out int contentW, out _);
                if (contentW > 0 && contentW < avail)
                {
                    int boxX = _indent + ml;
                    _indent = boxX + _style.BorderLeftWidth + _style.PadLeft;
                    _right = _indent + contentW;
                }
                else
                    ApplyBodyInsets(avail);
            }
            else
                ApplyBodyInsets(avail);
        }

        /// <summary>The body's padding and margins when it has no width or auto margins of its own.</summary>
        private void ApplyBodyInsets(int avail)
        {
            int left = _style.Indent;
            if (left > 0 && left < avail / 3)
                _indent += left;
            int right = Math.Max(0, _style.MarginRight) + _style.BorderRightWidth + _style.PadRight;
            if (right > 0 && right < avail / 3 && _right - right - _indent >= 160)
                _right -= right;
        }

        /// <summary>A CSS font size mapped to the nearest of the system font's four faces.</summary>
        internal static WebFont MapFont(float px)
        {
            if (px < 12f) return WebFont.Small;
            if (px < 17.5f) return WebFont.Body;
            if (px < 25f) return WebFont.Subheading;
            return WebFont.Heading;
        }

        private static bool IsBlockTag(string tag)
        {
            switch (tag)
            {
                case "p": case "h1": case "h2": case "h3": case "h4": case "h5": case "h6": case "ul": case "ol":
                case "li": case "dl": case "dt": case "dd": case "pre": case "blockquote": case "table": case "form":
                case "hr": case "menu": case "dir": case "listing": case "xmp":
                    return true;
                default:
                    return IsBlock(tag);
            }
        }

        private static bool IsTablePart(string tag)
            => tag == "table" || tag == "tr" || tag == "td" || tag == "th" || tag == "tbody" || tag == "thead" || tag == "tfoot" || tag == "caption";

        private void Walk(HtmlNode node)
        {
            if (_layout.Truncated)
                return;
            if (node.IsText)
            {
                AddText(node.Text);
                return;
            }
            for (int i = 0; i < node.Children.Count; i++)
                Element(node.Children[i]);
        }

        private void Element(HtmlNode n)
        {
            if (n.IsText)
            {
                AddText(n.Text);
                return;
            }
            CssComputed cs = null;
            if (_css != null)
            {
                if (n.GetAttribute("hidden") != null || (n.GetAttribute("aria-hidden") == "true" && n.Tag != "svg"))
                    return;
                cs = ReferenceEquals(n, _preNode) ? _preCs : _css.Compute(n, _style, false);
                _preNode = null;
                if (cs.Display == CssDisplay.None || cs.Invisible || cs.OffScreen)
                    return;
                if (cs.Clear && _floatDepth == 0 && _cell == 0)
                    ClearFloats();
                if (cs.Float != CssFloat.None && _floatDepth == 0 && _cell == 0 && _pre == 0 &&
                    !ReferenceEquals(n, _floatingNow) && LayoutFloatOnce(n, cs))
                    return;
                // Menus and tabs: short items floated without a width, or in a flex row,
                // sit side by side on one line.
                if (cs.Display != CssDisplay.Inline && !IsTablePart(n.Tag) && n.Tag != "br" && !ReferenceEquals(n, _flexItem) &&
                    ((cs.Float != CssFloat.None && cs.Width <= 0) || (_style != null && _style.Flex && !_style.FlexColumn)) &&
                    !HasText(n, ShortItemChars) && !HasBlockContent(n))
                    cs.Display = CssDisplay.Inline;
            }
            else if (IsHidden(n))
            {
                return;
            }
            if (ReferenceEquals(n, _skip) || (_form == 0 && IsCssToggleMenu(n)))
                return;
            // inline-flex / inline-grid on its own: a container shrunk to its content (see TryFlexGrid).
            if (cs != null && cs.InlineBox && cs.Display == CssDisplay.Inline && CanShrinkContainer(n, cs))
            {
                cs.Display = CssDisplay.Block;
                _shrinkNode = n;
            }

            string id = n.GetAttribute("id");
            if (!string.IsNullOrEmpty(id) && !_layout.Anchors.ContainsKey(id))
                _layout.Anchors[id] = Math.Max(0, CurrentTop() - 4);

            WebFont savedFont = _font;
            WebTextKind savedKind = _kind;
            int savedLink = _link;
            int savedIndent = _indent;
            CssComputed savedStyle = _style;
            uint savedColor = _color, savedTextBg = _textBg;
            bool savedOwnBg = _ownBg;
            CssDecoration savedDeco = _deco;
            CssAlign savedAlign = _align;
            int savedRight = _right;
            int savedPre = _pre;

            bool blockLevel = false, asInline = false, asBlock = false, asInlineBlock = false;
            WebBox box = null;
            int contentTop = -1;
            if (cs != null)
            {
                bool tagBlock = IsBlockTag(n.Tag);
                asInlineBlock = cs.Display == CssDisplay.InlineBlock && n.Tag != "br";
                asInline = !asInlineBlock && cs.Display == CssDisplay.Inline && tagBlock && !IsTablePart(n.Tag);
                asBlock = !asInlineBlock && cs.Display == CssDisplay.Block && !tagBlock && !IsTablePart(n.Tag) && n.Tag != "br";
                blockLevel = !asInlineBlock && ((tagBlock && !asInline) || asBlock);
                if (asInlineBlock) ApplyTextStyle(cs);
                else box = ApplyStyle(n, cs, blockLevel, out contentTop);
            }

            if (cs != null)
                _css.Push(n);
            if (asInlineBlock)
            {
                LayoutInlineBlock(n, cs);
            }
            else if (asInline)
            {
                // A block the page shows inline (menus made of list items): its content only.
                _breakPending = false;
                if (n.Tag == "li" || n.Tag == "ul" || n.Tag == "ol")
                    _nextMarker = null;
                Walk(n);
                _pendingSpace = true;
            }
            else
            {
                if (asBlock) SoftBreak();
                if (cs == null || !TryFlexGrid(n, cs))
                    ElementCore(n);
                if (asBlock) SoftBreak();
            }
            if (cs != null)
                _css.Pop();

            if (cs != null && blockLevel && _cell == 0)
            {
                FinishLine();
                int contentBottom = _y;
                float fp = cs.FontPx;
                int basis = Math.Max(0, _right - _indent);
                int h = ResolveLength(cs.Height, cs.HeightSpec, fp, basis, -1);
                int minH = ResolveLength(cs.MinHeight, cs.MinHeightSpec, fp, basis, -1);
                int maxH = ResolveLength(cs.MaxHeight, cs.MaxHeightSpec, fp, basis, -1);
                int wanted = Math.Max(h, minH);
                if (wanted > 0 && contentTop >= 0 && contentBottom - contentTop < wanted)
                    contentBottom = contentTop + wanted;
                if (maxH > 0 && contentTop >= 0 && contentBottom - contentTop > maxH)
                    contentBottom = contentTop + maxH;
                _y = contentBottom + cs.BorderBottomWidth + cs.PadBottom;
                if (box != null) box.Height = Math.Max(0, _y - box.Y);
            }

            _font = savedFont;
            _kind = savedKind;
            _link = savedLink;
            _indent = savedIndent;
            _style = savedStyle;
            _color = savedColor;
            _textBg = savedTextBg;
            _ownBg = savedOwnBg;
            _deco = savedDeco;
            _align = savedAlign;
            _right = savedRight;
            _pre = savedPre;

            if (cs != null && blockLevel && _cell == 0 && cs.MarginBottom > 0)
                Block(cs.MarginBottom);
        }

        /// <summary>Applies the inherited text properties of an element to the inline state.</summary>
        private void ApplyTextStyle(CssComputed cs)
        {
            _style = cs;
            _color = cs.Color;
            if (cs.Decoration != CssDecoration.Default) _deco = cs.Decoration;
            _font = MapFont(cs.FontPx);
            if (cs.Mono && _kind != WebTextKind.Link) _kind = WebTextKind.Code;
            if (cs.Weight >= 600 && (_kind == WebTextKind.Normal || _kind == WebTextKind.Quote)) _kind = WebTextKind.Strong;
            if (cs.Pre && _pre == 0) _pre++;
        }

        /// <summary>Applies an element's computed style to the layout state; returns its box, if any.</summary>
        private WebBox ApplyStyle(HtmlNode n, CssComputed cs, bool blockLevel, out int contentTop)
        {
            ApplyTextStyle(cs);
            contentTop = -1;
            WebBox box = null;
            if (blockLevel && _cell == 0)
            {
                _align = cs.Align;
                if (cs.MarginTop > 0) Block(cs.MarginTop);
                FinishLine();
                _y += _pendingMargin;
                _pendingMargin = 0;
                int boxTop = _y;
                _y += cs.BorderTopWidth + cs.PadTop;
                contentTop = _y;

                int boxX, boxW, contentW;
                bool flexItem = ReferenceEquals(n, _flexItem);
                if (flexItem)
                {
                    // The container fixed the item's border box: padding and borders go inside it.
                    boxX = _indent;
                    boxW = Math.Max(8, _right - _indent);
                    contentW = Math.Max(0, boxW - cs.BorderLeftWidth - cs.BorderRightWidth - _itemPadL - _itemPadR);
                    _indent = boxX + cs.BorderLeftWidth + _itemPadL;
                    _right = _indent + contentW;
                }
                else
                {
                    int parentW = Math.Max(0, _right - _indent);
                    ResolveBlockBox(cs, cs.FontPx, parentW, out int ml, out _, out contentW, out int pbx);
                    boxX = _indent + ml;
                    boxW = contentW + pbx;
                    _indent = boxX + cs.BorderLeftWidth + cs.PadLeft;
                    _right = _indent + contentW;
                }

                if (cs.Background != 0 || cs.HasBorder)
                {
                    uint under = _textBg != 0 ? _textBg : _layout.PageBackground;
                    box = new WebBox
                    {
                        X = boxX, Y = boxTop, Width = Math.Max(0, boxW), Color = CssValues.Over(cs.Background, under),
                        Fill = cs.Background != 0,
                        BorderTop = cs.BorderTopWidth, BorderRight = cs.BorderRightWidth,
                        BorderBottom = cs.BorderBottomWidth, BorderLeft = cs.BorderLeftWidth,
                        BorderColor = cs.BorderColor, BorderStyle = cs.BorderStyle
                    };
                    _layout.Boxes.Add(box);
                    if (cs.Background != 0)
                    {
                        _textBg = box.Color;
                        _ownBg = false;
                    }
                    if (flexItem) _itemBox = box;
                }
            }
            else if (cs.Background != 0 && n.Tag == "tr" && _cell == 0)
            {
                // The tr case draws the row's background once the row's top is known.
            }
            else if (cs.Background != 0)
            {
                uint under = _textBg != 0 ? _textBg : _layout.PageBackground;
                uint color = CssValues.Over(cs.Background, under);
                if ((n.Tag == "td" || n.Tag == "th") && _cell == 0 && _rowTop >= 0 && OnlyElementChild(n))
                {
                    // The row's only cell (a banner or a colspan header): colour the whole row.
                    var rowBox = new WebBox { X = _indent, Y = _rowTop, Width = _right - _indent, Color = color };
                    _layout.Boxes.Add(rowBox);
                    _rowBoxes.Add(rowBox);
                    _textBg = color;
                    _ownBg = false;
                }
                else
                {
                    _textBg = color;
                    _ownBg = true;
                }
            }
            return box;
        }

        /// <summary>A stored length: plain px, or a percentage/calc() resolved against the containing width.</summary>
        private static int ResolveLength(int px, string spec, float fontPx, int basis, int fallback)
        {
            if (spec == null) return px;
            return CssLen.Px(spec, fontPx, basis, fallback);
        }

        /// <summary>
        /// Resolves a block's horizontal box model: margins, borders, padding and content width
        /// within <paramref name="avail"/> px of containing block. Auto margins centre or push.
        /// </summary>
        private static void ResolveBlockBox(CssComputed cs, float fp, int avail, out int ml, out int mr, out int contentW, out int pbx)
        {
            pbx = cs.BorderAndPadX;
            ml = Math.Max(-160, Math.Min(160, ResolveLength(cs.MarginLeftSet && !cs.MarginLeftAuto ? cs.MarginLeft : 0, cs.MarginLeftSpec, fp, avail, 0)));
            mr = Math.Max(-160, Math.Min(160, ResolveLength(cs.MarginRightSet && !cs.MarginRightAuto ? cs.MarginRight : 0, cs.MarginRightSpec, fp, avail, 0)));
            int w;
            if (cs.WidthSet)
            {
                w = ResolveLength(cs.Width, cs.WidthSpec, fp, avail, -1);
                if (w < 0) w = Math.Max(0, avail - ml - mr - pbx);
                else if (cs.BorderBox) w = Math.Max(0, w - pbx);
            }
            else
            {
                w = Math.Max(0, avail - ml - mr - pbx);
            }
            int minW = ResolveLength(cs.MinWidth, cs.MinWidthSpec, fp, avail, -1);
            if (minW > 0)
            {
                if (cs.BorderBox) minW = Math.Max(0, minW - pbx);
                w = Math.Max(w, minW);
            }
            int maxW = ResolveLength(cs.MaxWidth, cs.MaxWidthSpec, fp, avail, -1);
            if (maxW > 0)
            {
                if (cs.BorderBox) maxW = Math.Max(0, maxW - pbx);
                w = Math.Min(w, maxW);
            }
            if (minW > 0) w = Math.Max(w, minW);
            w = Math.Max(0, Math.Min(w, 20000));

            int outer = w + pbx;
            if (cs.MarginLeftAuto && cs.MarginRightAuto)
            {
                int free = Math.Max(0, avail - outer);
                ml = free / 2;
                mr = free - ml;
            }
            else if (cs.MarginLeftAuto)
            {
                ml = Math.Max(0, avail - outer - mr);
            }
            else if (cs.MarginRightAuto)
            {
                mr = Math.Max(0, avail - outer - ml);
            }
            else if (ml + mr + outer > avail)
            {
                // Shrink instead of spilling past the window; text browsers wrap at the edge.
                w = Math.Max(0, w - (ml + mr + outer - avail));
            }
            contentW = w;
        }

        /// <summary>display:inline-block: an atomic box on the current line with its own block content.</summary>
        private void LayoutInlineBlock(HtmlNode n, CssComputed cs)
        {
            if (++_inlineBlockDepth > 4)
            {
                // Deep inline-block nesting: fall back to an inline element rather than recurse.
                _inlineBlockDepth--;
                ApplyTextStyle(cs);
                Walk(n);
                return;
            }
            try
            {
                ApplyTextStyle(cs);
                float fp = cs.FontPx;
                int avail = Math.Max(16, Right - _indent);
                int pbx = cs.BorderAndPadX;
                int contentW;
                if (cs.WidthSet)
                {
                    contentW = ResolveLength(cs.Width, cs.WidthSpec, fp, avail, -1);
                    if (contentW < 0) contentW = Math.Max(0, avail - pbx);
                    if (cs.BorderBox) contentW = Math.Max(0, contentW - pbx);
                }
                else
                {
                    int savedBudget = _measureBudget;
                    int measured;
                    try { measured = MeasureContent(n, cs, 0); }
                    finally { _measureBudget = savedBudget; }
                    contentW = Math.Max(8, Math.Min(measured, Math.Max(8, avail - pbx)));
                }
                int minW = ResolveLength(cs.MinWidth, cs.MinWidthSpec, fp, avail, -1);
                if (minW > 0) contentW = Math.Max(contentW, cs.BorderBox ? Math.Max(0, minW - pbx) : minW);
                int maxW = ResolveLength(cs.MaxWidth, cs.MaxWidthSpec, fp, avail, -1);
                if (maxW > 0) contentW = Math.Min(contentW, cs.BorderBox ? Math.Max(0, maxW - pbx) : maxW);
                contentW = Math.Max(0, Math.Min(contentW, 20000));
                int outerW = contentW + pbx;
                int marginL = Math.Max(-160, Math.Min(160, ResolveLength(cs.MarginLeftSet && !cs.MarginLeftAuto ? cs.MarginLeft : 0, cs.MarginLeftSpec, fp, avail, 0)));
                int marginR = Math.Max(-160, Math.Min(160, ResolveLength(cs.MarginRightSet && !cs.MarginRightAuto ? cs.MarginRight : 0, cs.MarginRightSpec, fp, avail, 0)));

                int gap = _pendingGap > 0 ? _pendingGap : (_pendingSpace ? _spaceWidth[(int)_font] : 0);
                if (_line != null && _line.Runs.Count > 0 && !OnlyMarkers() && _x + gap + Math.Max(0, marginL) + outerW + Math.Max(0, marginR) > Right)
                    FinishLine();
                EnsureLine();
                if (_line.Runs.Count == 0) gap = 0;
                else if (OnlyMarkers()) { gap = 0; _x = Math.Max(_x, Left); }
                _x += gap;

                int lineTop = _line.Y;
                int boxX = _x + marginL;
                int contentX = boxX + cs.BorderLeftWidth + cs.PadLeft;
                int contentY = lineTop + cs.BorderTopWidth + cs.PadTop;

                WebBox box = null;
                int boxIndex = -1;
                if (cs.Background != 0 || cs.HasBorder)
                {
                    uint under = _textBg != 0 ? _textBg : _layout.PageBackground;
                    box = new WebBox
                    {
                        X = boxX, Y = lineTop, Width = outerW, Color = CssValues.Over(cs.Background, under), Fill = cs.Background != 0,
                        BorderTop = cs.BorderTopWidth, BorderRight = cs.BorderRightWidth, BorderBottom = cs.BorderBottomWidth, BorderLeft = cs.BorderLeftWidth,
                        BorderColor = cs.BorderColor, BorderStyle = cs.BorderStyle
                    };
                    _layout.Boxes.Add(box);
                    boxIndex = _layout.Boxes.Count - 1;
                }

                int savedY = _y, savedIndent = _indent, savedRight = _right, savedX = _x;
                WebLine savedLine = _line;
                bool savedSpace = _pendingSpace;
                int savedGap = _pendingGap;
                int savedMargin = _pendingMargin;
                int contentBottom;
                try
                {
                    _line = null;
                    _y = contentY;
                    _pendingMargin = 0;
                    _pendingSpace = false;
                    _pendingGap = 0;
                    _indent = contentX;
                    _right = contentX + contentW;
                    ElementCore(n);
                    FinishLine();
                    if (_pendingMargin > 0) { _y += _pendingMargin; _pendingMargin = 0; }
                    contentBottom = _y;
                }
                finally
                {
                    _y = savedY;
                    _indent = savedIndent;
                    _right = savedRight;
                    _x = savedX;
                    _line = savedLine;
                    _pendingSpace = savedSpace;
                    _pendingGap = savedGap;
                    _pendingMargin = savedMargin;
                }

                int contentH = Math.Max(0, contentBottom - contentY);
                int outerH = contentH + cs.BorderAndPadY;
                int explicitH = ResolveLength(cs.Height, cs.HeightSpec, fp, avail, -1);
                if (explicitH >= 0) outerH = Math.Max(outerH, explicitH + (cs.BorderBox ? 0 : cs.BorderAndPadY));
                int minH = ResolveLength(cs.MinHeight, cs.MinHeightSpec, fp, avail, -1);
                if (minH > 0) outerH = Math.Max(outerH, minH + (cs.BorderBox ? 0 : cs.BorderAndPadY));
                outerH = Math.Max(1, Math.Min(outerH, 4000));
                if (box != null) box.Height = outerH;

                EnsureLine();
                FlushRunText();
                _line.Runs.Add(new WebRun
                {
                    Text = string.Empty, X = _x, Width = outerW, InlineHeight = outerH,
                    Font = _font, Kind = _kind, Color = _color, Background = 0,
                    BoxIndex = boxIndex
                });
                _x = boxX + outerW + marginR;
                _pendingSpace = false;
                _pendingGap = 0;
                _floatsUsed = true; // the nested lines may be out of top order
            }
            finally
            {
                _inlineBlockDepth--;
            }
        }

        /// <summary>The element by its tag (the HTML defaults): headings, lists, tables, links, forms ...</summary>
        private void ElementCore(HtmlNode n)
        {
            switch (n.Tag)
            {
                case "svg":
                {
                    // An inline drawing is an image (drawn by the SVG rasteriser); without a drawing, nothing.
                    if (_images != null)
                        LayoutImage(n);
                    return;
                }

                case "head": case "title": case "meta": case "link": case "base":
                case "select-hidden": case "datalist": case "map": case "param": case "source": case "track":
                    return;

                case "br":
                    LineBreak();
                    return;

                case "wbr":
                    return;

                case "hr":
                    Block(8);
                    _layout.Lines.Add(new WebLine { Y = _y, Height = 9, IsRule = true, RuleX = _indent, RuleWidth = Right - _indent });
                    _y += 9;
                    Block(8);
                    return;

                case "h1": Heading(n, WebFont.Heading, 16); return;
                case "h2": Heading(n, WebFont.Subheading, 14); return;
                case "h3": Heading(n, WebFont.Subheading, 12); return;
                case "h4": case "h5": case "h6":
                    Block(10);
                    _kind = WebTextKind.Strong;
                    Walk(n);
                    Block(6);
                    break;

                case "p":
                    Block(10);
                    Walk(n);
                    Block(10);
                    break;

                case "pre": case "listing": case "xmp":
                    Block(10);
                    _pre++;
                    _kind = WebTextKind.Code;
                    Walk(n);
                    _pre--;
                    Block(10);
                    break;

                case "blockquote":
                    Block(10);
                    _indent += ListIndent;
                    _kind = WebTextKind.Quote;
                    Walk(n);
                    Block(10);
                    break;

                case "ul": case "ol": case "menu": case "dir":
                    Block(_indent > Margin ? 2 : 8);
                    _indent += ListIndent;
                    WalkList(n, n.Tag == "ol");
                    Block(_indent - ListIndent > Margin ? 2 : 8);
                    break;

                case "li":
                {
                    // In a list WalkList chose the marker; an li outside a list gets a bullet.
                    string marker = _nextMarker ?? "•";
                    _nextMarker = null;
                    Block(2);
                    if (_css != null && _style.ListNone)
                    {
                        Walk(n);
                        FinishLine();
                    }
                    else
                    {
                        ListItem(n, marker);
                    }
                    Block(2);
                    break;
                }

                case "dl":
                    Block(8);
                    Walk(n);
                    Block(8);
                    break;
                case "dt":
                    Block(4);
                    _kind = WebTextKind.Strong;
                    Walk(n);
                    Block(2);
                    break;
                case "dd":
                    Block(2);
                    _indent += ListIndent;
                    Walk(n);
                    Block(4);
                    break;

                case "table":
                    Block(8);
                    Walk(n);
                    Block(8);
                    break;
                case "tr":
                {
                    Block(3);
                    int mark = _rowBoxes.Count;
                    int savedTop = _rowTop;
                    _rowTop = CurrentTop();
                    if (_css != null && _style.Background != 0 && _cell == 0)
                    {
                        uint under = _textBg != 0 ? _textBg : _layout.PageBackground;
                        var rowBox = new WebBox { X = _indent, Y = _rowTop, Width = _right - _indent, Color = CssValues.Over(_style.Background, under) };
                        _layout.Boxes.Add(rowBox);
                        _rowBoxes.Add(rowBox);
                        _textBg = rowBox.Color;
                        _ownBg = false;
                    }
                    Walk(n);
                    FinishLine();
                    for (int k = mark; k < _rowBoxes.Count; k++)
                        _rowBoxes[k].Height = Math.Max(0, _y - _rowBoxes[k].Y);
                    _rowBoxes.RemoveRange(mark, _rowBoxes.Count - mark);
                    _rowTop = savedTop;
                    Block(3);
                    break;
                }
                case "td": case "th":
                    _breakPending = false; // cells of a row sit side by side
                    if (_line != null && _line.Runs.Count > 0)
                        _pendingGap = CellGap;
                    if (n.Tag == "th") _kind = WebTextKind.Strong;
                    _cell++;
                    Walk(n);
                    _cell--;
                    _pendingSpace = false;
                    break;
                case "caption":
                    Block(4);
                    _kind = WebTextKind.Strong;
                    Walk(n);
                    Block(4);
                    break;

                case "a":
                {
                    string href = n.GetAttribute("href");
                    string name = n.GetAttribute("name");
                    if (!string.IsNullOrEmpty(name) && !_layout.Anchors.ContainsKey(name))
                        _layout.Anchors[name] = Math.Max(0, CurrentTop() - 4);
                    if (href != null)
                    {
                        _link = _layout.Links.Count;
                        _layout.Links.Add(new WebLink { Href = href, Target = _base?.Resolve(href) });
                        _kind = WebTextKind.Link;
                    }
                    Walk(n);
                    break;
                }

                case "b": case "strong":
                    if (_kind == WebTextKind.Normal || _kind == WebTextKind.Quote) _kind = WebTextKind.Strong;
                    Walk(n);
                    break;

                case "code": case "kbd": case "samp": case "tt": case "var":
                    if (_kind != WebTextKind.Link) _kind = WebTextKind.Code;
                    Walk(n);
                    break;

                case "small": case "sub": case "sup":
                    if (_css == null && _font == WebFont.Body) _font = WebFont.Small;
                    Walk(n);
                    break;

                case "img":
                {
                    if (_images != null && LayoutImage(n))
                        break;
                    string alt = n.GetAttribute("alt");
                    if (!string.IsNullOrWhiteSpace(alt))
                        Label("[" + WebText.CollapseWhitespace(alt) + "]", WebTextKind.Muted);
                    else if (_link >= 0)
                        Label("[image]", WebTextKind.Muted);
                    break;
                }

                case "form":
                    _form++;
                    Block(0);
                    Walk(n);
                    Block(0);
                    _form--;
                    break;

                // Without JavaScript, controls outside a form do nothing (menu
                // toggles, "hide" buttons): leave them out.
                case "input": case "button": case "select": case "textarea":
                    if (_form > 0) Control(_forms.ForNode(n));
                    break;
                case "option":
                    return;

                case "iframe": Label("[frame]", WebTextKind.Muted); break;
                case "video": Label("[video]", WebTextKind.Muted); break;
                case "audio": Label("[audio]", WebTextKind.Muted); break;
                case "canvas": case "object": case "embed": break;

                default:
                    if (IsBlock(n.Tag))
                    {
                        // The break is taken only when content follows, and a table
                        // cell cancels it: an empty block in a cell (a vote arrow)
                        // does not push the next cell to a new line.
                        SoftBreak();
                        Walk(n);
                        SoftBreak();
                    }
                    else
                    {
                        Walk(n);
                    }
                    break;
            }
        }

        private void Heading(HtmlNode n, WebFont font, int margin)
        {
            WebFont f = _font;
            WebTextKind k = _kind;
            Block(margin);
            if (_css == null) _font = font;   // with page styles the size comes from the cascade
            if (_kind != WebTextKind.Link) _kind = WebTextKind.Heading;
            Walk(n);
            Block(margin / 2);
            _font = f;
            _kind = k;
        }

        private void WalkList(HtmlNode list, bool ordered)
        {
            int number = 1;
            if (ordered && int.TryParse(list.GetAttribute("start"), out int start))
                number = start;
            for (int i = 0; i < list.Children.Count; i++)
            {
                HtmlNode c = list.Children[i];
                if (!c.IsText && c.Tag == "li")
                {
                    _nextMarker = ordered ? number + "." : (_indent > Margin + ListIndent ? "–" : "•");
                    Element(c);
                    _nextMarker = null;
                    number++;
                }
                else
                {
                    Element(c);
                }
            }
        }

        private void ListItem(HtmlNode li, string marker)
        {
            marker = WebText.ToDisplayable(marker);
            WebFont f = _font;
            int mw = _m.Width(marker, f);
            EnsureLine();
            _line.Runs.Add(new WebRun
            {
                Text = marker,
                X = Math.Max(Margin, _indent - mw - 7),
                Width = mw,
                Font = f,
                Kind = WebTextKind.Marker,
                Color = _color,
                Background = _textBg
            });
            Walk(li);
            FinishLine(); // an empty item still ends its bullet's line
        }

        /// <summary>A form control: an inline box whose size does not depend on its value.</summary>
        private void Control(WebControl c)
        {
            if (c == null || c.Type == WebControlType.Hidden)
                return;
            int w;
            switch (c.Type)
            {
                case WebControlType.Checkbox:
                case WebControlType.Radio:
                    w = 16;
                    break;
                case WebControlType.Submit:
                case WebControlType.Inert:
                    w = _m.Width(c.Label ?? "Submit", WebFont.Body) + 24;
                    break;
                case WebControlType.Select:
                {
                    int widest = 20;
                    foreach (string o in c.OptionLabels)
                        widest = Math.Max(widest, _m.Width(o, WebFont.Body));
                    w = widest + 30;
                    break;
                }
                default:
                    w = _m.Width(new string('n', Math.Max(4, c.Size)), WebFont.Body) + 12;
                    if (c.Type == WebControlType.TextArea)
                        w = Math.Max(w, 320);
                    break;
            }
            w = Math.Max(16, Math.Min(w, Right - Left));

            int gap = _pendingGap > 0 ? _pendingGap : (_pendingSpace ? _spaceWidth[(int)WebFont.Body] : 0);
            if (_line != null && _line.Runs.Count > 0 && !OnlyMarkers() && _x + gap + w > Right)
                FinishLine();
            EnsureLine();
            if (_line.Runs.Count == 0)
                gap = 0;
            else if (OnlyMarkers())
            {
                gap = 0;
                _x = Math.Max(_x, Left);
            }
            else
                gap = Math.Max(gap, 4);
            _x += gap;
            _line.Runs.Add(new WebRun { Text = string.Empty, X = _x, Width = w, Font = WebFont.Body, Kind = WebTextKind.Normal, ControlIndex = c.Index, Background = _textBg });
            _x += w;
            _pendingSpace = true;
            _pendingGap = 0;
        }

        /// <summary>
        /// An &lt;img&gt; whose size is known (declared, or from the loaded image) becomes an image
        /// run. False: show the alt text instead (no source, failed, or size unknown yet).
        /// </summary>
        private bool LayoutImage(HtmlNode n)
        {
            int aw = PixelAttribute(n, "width"), ah = PixelAttribute(n, "height");
            if ((aw > 0 && aw <= 2) || (ah > 0 && ah <= 2))
                return true; // a tracking pixel: nothing to show
            WebImage img;
            if (n.Tag == "svg")
            {
                // The style sheet's size, when the element declares none.
                if (aw <= 0 && _style != null && _style.Width > 0) aw = Math.Min(_style.Width, 4000);
                if (ah <= 0 && _style?.Fx != null) ah = Math.Min(CssLen.Px(_style.Fx.Height, _style.FontPx, -1, 0), 4000);
                img = _images.GetInlineSvg(n);
            }
            else
            {
                string src = n.GetAttribute("data-src");
                if (string.IsNullOrWhiteSpace(src))
                    src = n.GetAttribute("src");
                img = _images.Get(_base, src);
            }
            if (img == null)
                return false;
            int nw = 0, nh = 0;
            if (img.State != WebImageState.Failed && img.NaturalWidth > 0 && img.NaturalHeight > 0)
            {
                nw = img.NaturalWidth;
                nh = img.NaturalHeight;
            }
            int w, h;
            if (aw > 0 && ah > 0) { w = aw; h = ah; }
            else if (aw > 0 && nw > 0) { w = aw; h = (int)((long)aw * nh / nw); }
            else if (ah > 0 && nw > 0) { h = ah; w = (int)((long)ah * nw / nh); }
            else if (nw > 0) { w = nw; h = nh; }
            else
            {
                if (img.State == WebImageState.Pending)
                    _layout.WaitsForImages = true;
                return false;
            }
            if (img.State == WebImageState.Failed && (aw <= 0 || ah <= 0))
                return false;
            int max = Math.Max(16, Right - Left);
            if (w > max) { h = (int)((long)h * max / w); w = max; }
            if (h > 2000) { w = (int)((long)w * 2000 / h); h = 2000; }
            w = Math.Max(1, w);
            h = Math.Max(1, h);
            if (img.State == WebImageState.Pending && w > img.TargetWidth)
            {
                img.TargetWidth = w;
                img.TargetHeight = h;
            }

            int gap = _pendingGap > 0 ? _pendingGap : (_pendingSpace ? _spaceWidth[(int)_font] : 0);
            if (_line != null && _line.Runs.Count > 0 && !OnlyMarkers() && _x + gap + w > Right)
                FinishLine();
            EnsureLine();
            if (_line.Runs.Count == 0)
                gap = 0;
            else if (OnlyMarkers())
            {
                gap = 0;
                _x = Math.Max(_x, Left);
            }
            _x += gap;
            FlushRunText();
            _line.Runs.Add(new WebRun
            {
                Text = string.Empty, X = _x, Width = w, ImageHeight = h, Image = img, Font = _font, Kind = _kind,
                LinkIndex = _link, Background = _textBg
            });
            _x += w;
            _pendingSpace = false;
            _pendingGap = 0;
            return true;
        }

        /// <summary>A width or height attribute in pixels (0 when absent or a percentage).</summary>
        private static int PixelAttribute(HtmlNode n, string name)
        {
            string v = n.GetAttribute(name);
            if (string.IsNullOrEmpty(v) || v.IndexOf('%') >= 0)
                return 0;
            int x = 0, i = 0;
            v = v.Trim();
            while (i < v.Length && v[i] >= '0' && v[i] <= '9' && x < 100000) x = x * 10 + (v[i++] - '0');
            return x;
        }

        /// <summary>Inline text in a fixed style, wrapped like a word.</summary>
        private void Label(string text, WebTextKind kind)
        {
            WebTextKind k = _kind;
            _kind = _kind == WebTextKind.Link ? WebTextKind.Link : kind;
            AddWord(WebText.ToDisplayable(text));
            _pendingSpace = true;
            _kind = k;
        }

        private static bool OnlyElementChild(HtmlNode n)
        {
            HtmlNode p = n.Parent;
            if (p == null) return false;
            foreach (HtmlNode c in p.Children)
                if (!c.IsText && !ReferenceEquals(c, n)) return false;
            return true;
        }

        private static bool IsHidden(HtmlNode n)
        {
            if (n.GetAttribute("hidden") != null || (n.GetAttribute("aria-hidden") == "true" && n.Tag != "svg"))
                return true;
            string style = n.GetAttribute("style");
            if (style == null)
                return false;
            string compact = style.Replace(" ", string.Empty).ToLowerInvariant();
            return compact.Contains("display:none") || compact.Contains("visibility:hidden");
        }

        /// <summary>True when the element holds at least <paramref name="min"/> characters of text (stops counting early).</summary>
        private static bool HasText(HtmlNode n, int min)
        {
            int count = 0;
            return CountText(n, min, ref count);
        }

        private static bool CountText(HtmlNode n, int min, ref int count)
        {
            if (n.IsText)
            {
                count += n.Text.Length;
                return count >= min;
            }
            if (n.Children == null || n.Tag == "script" || n.Tag == "style")
                return false;
            for (int i = 0; i < n.Children.Count; i++)
                if (CountText(n.Children[i], min, ref count))
                    return true;
            return false;
        }

        /// <summary>
        /// The "checkbox hack": a container whose first element is a checkbox with a
        /// label, its content shown only when CSS sees the box checked (Wikipedia's
        /// language, tools and appearance dropdowns). Without CSS it would show
        /// expanded, so it is left out.
        /// </summary>
        private static bool IsCssToggleMenu(HtmlNode n)
        {
            if (n.Children == null || n.Tag == "form" || n.Tag == "body")
                return false;
            bool first = true, label = false;
            for (int i = 0; i < n.Children.Count; i++)
            {
                HtmlNode c = n.Children[i];
                if (c.IsText)
                {
                    if (first && !string.IsNullOrWhiteSpace(c.Text)) return false;
                    continue;
                }
                if (first)
                {
                    if (c.Tag != "input" || !string.Equals(c.GetAttribute("type"), "checkbox", StringComparison.OrdinalIgnoreCase))
                        return false;
                    first = false;
                }
                else if (c.Tag == "label")
                {
                    label = true;
                }
            }
            return label;
        }

        private static bool IsBlock(string tag)
        {
            switch (tag)
            {
                case "div": case "section": case "article": case "main": case "header": case "footer":
                case "nav": case "aside": case "figure": case "figcaption": case "center":
                case "details": case "summary": case "fieldset": case "legend": case "address":
                case "body": case "html": case "noscript": case "thead": case "tbody": case "tfoot":
                case "hgroup": case "search": case "dialog":
                    return true;
                default:
                    return false;
            }
        }

        // ---- inline formatting -------------------------------------------------

        private void AddText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;
            if (_pre > 0)
            {
                AddPreformatted(text);
                return;
            }

            int i = 0;
            int n = text.Length;
            while (i < n)
            {
                if (WebText.IsCollapsibleSpace(text[i]))
                {
                    if (_line != null && _line.Runs.Count > 0)
                        _pendingSpace = true;
                    i++;
                    continue;
                }
                int start = i;
                while (i < n && !WebText.IsCollapsibleSpace(text[i]))
                    i++;
                AddWord(WebText.ToDisplayable(text.Substring(start, i - start)));
            }
        }

        private void AddPreformatted(string text)
        {
            text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ");
            string[] lines = text.Split('\n');
            for (int k = 0; k < lines.Length; k++)
            {
                if (k > 0)
                    LineBreak();
                string seg = WebText.ToDisplayable(lines[k]);
                if (seg.Length == 0)
                    continue;
                EnsureLine();
                int w = _m.Width(seg, _font);
                AppendRun(seg, _x, w);
                _x += w;
            }
        }

        private void AddWord(string word)
        {
            if (word.Length == 0 || _layout.Truncated)
                return;
            int w = _m.Width(word, _font);
            int gap = _pendingGap > 0 ? _pendingGap : (_pendingSpace ? _spaceWidth[(int)_font] : 0);

            if (_line != null && _line.Runs.Count > 0 && _x + gap + w > Right)
            {
                FinishLine();
                gap = 0;
            }
            EnsureLine();
            if (_line.Runs.Count == 0)
                gap = 0;
            else if (OnlyMarkers())
            {
                gap = 0;
                _x = Math.Max(_x, Left);
            }

            int avail = Right - Left;
            if (w > avail && _x == Left)
            {
                // A word wider than the column (long URL): break it by characters.
                BreakLongWord(word, avail);
                return;
            }

            _x += gap;
            AppendRun(word, _x, w);
            _x += w;
            _pendingSpace = false;
            _pendingGap = 0;
        }

        private void BreakLongWord(string word, int avail)
        {
            int start = 0;
            while (start < word.Length)
            {
                // The line cap was reached: drop the rest of the word instead of
                // letting one unbroken token (a long URL, minified text) pass MaxLines.
                if (_layout.Truncated)
                    break;
                // Sum the advance of each character (the system font has no kerning):
                // linear, and no growing substring per character.
                int len = 1;
                int used = _m.Width(word[start].ToString(), _font);
                while (start + len < word.Length)
                {
                    int cw = _m.Width(word[start + len].ToString(), _font);
                    if (used + cw > avail)
                        break;
                    used += cw;
                    len++;
                }
                string part = word.Substring(start, len);
                EnsureLine();
                int w = _m.Width(part, _font);
                AppendRun(part, _x, w);
                _x += w;
                start += len;
                if (start < word.Length)
                    FinishLine();
            }
            _pendingSpace = false;
            _pendingGap = 0;
        }

        /// <summary>Adds a run, merging it into the previous run when the style matches.</summary>
        private void AppendRun(string text, int x, int w)
        {
            List<WebRun> runs = _line.Runs;
            if (runs.Count > 0)
            {
                WebRun prev = runs[runs.Count - 1];
                if (prev.Font == _font && prev.Kind == _kind && prev.LinkIndex == _link && prev.Kind != WebTextKind.Marker && prev.ControlIndex < 0 && prev.Image == null &&
                    prev.Color == _color && prev.Background == _textBg && prev.OwnBackground == _ownBg && prev.Decoration == _deco)
                {
                    int between = x - (prev.X + prev.Width);
                    if (between == 0 || (between == _spaceWidth[(int)_font] && _pre == 0))
                    {
                        if (!ReferenceEquals(_openRun, prev))
                        {
                            FlushRunText();
                            _runText.Append(prev.Text);
                            _openRun = prev;
                        }
                        if (between != 0) _runText.Append(' ');
                        _runText.Append(text);
                        prev.Width = x + w - prev.X;
                        return;
                    }
                }
            }
            FlushRunText();
            runs.Add(new WebRun
            {
                Text = text, X = x, Width = w, Font = _font, Kind = _kind, LinkIndex = _link,
                Color = _color, Background = _textBg, OwnBackground = _ownBg, Decoration = _deco
            });
        }

        private void SoftBreak()
        {
            if (_line != null && _line.Runs.Count > 0 && !OnlyMarkers())
                _breakPending = true;
        }

        private void FlushRunText()
        {
            if (_openRun == null)
                return;
            _openRun.Text = _runText.ToString();
            _runText.Clear();
            _openRun = null;
        }

        private void EnsureLine()
        {
            if (_breakPending)
            {
                _breakPending = false;
                if (!OnlyMarkers())
                    FinishLine();
            }
            if (_line != null)
                return;
            if (_pendingMargin > 0)
            {
                _y += _pendingMargin;
                _pendingMargin = 0;
            }
            if (_floats.Count > 0 && _floatDepth == 0)
            {
                // Too little room beside the floats: continue below the lowest one in the way.
                for (int guard = 0; guard < 64; guard++)
                {
                    int r = FloatEdges(_y, 1, _indent, _right, out int l, true);
                    if (r - l >= MinFlowWidth || r - l >= _right - _indent)
                        break;
                    int next = NextFloatBottom(_y);
                    if (next <= _y) break;
                    _y = next;
                }
            }
            _line = new WebLine { Y = _y, Align = _align };
            _line.Left = Left;
            _line.Right = Right;
            _x = _line.Left;
        }

        private void FinishLine()
        {
            if (_line == null)
                return;
            FlushRunText();
            int h = 0;
            bool boxes = false;
            foreach (WebRun r in _line.Runs)
            {
                h = Math.Max(h, r.InlineHeight > 0 ? r.InlineHeight
                    : r.Image != null ? r.ImageHeight - 1 : _m.LineHeight(r.Font));
                boxes |= r.ControlIndex >= 0;
            }
            if (h == 0)
                h = _m.LineHeight(_font);
            _line.Height = h + 3 + (boxes ? BoxPad : 0);
            if (_line.Align == CssAlign.Center || _line.Align == CssAlign.Right)
                AlignLine(_line);
            _layout.Lines.Add(_line);
            _y += _line.Height;
            _line = null;
            _breakPending = false;
            _pendingSpace = false;
            _pendingGap = 0;
            if (_layout.Lines.Count >= MaxLines)
                _layout.Truncated = true;
        }

        /// <summary>text-align: shifts the line's content (not its list marker) within its block.</summary>
        private void AlignLine(WebLine line)
        {
            int end = int.MinValue;
            foreach (WebRun r in line.Runs)
                if (r.Kind != WebTextKind.Marker)
                    end = Math.Max(end, r.X + r.Width);
            int free = line.Right - end;
            if (end == int.MinValue || free <= 0)
                return;
            int shift = line.Align == CssAlign.Center ? free / 2 : free;
            foreach (WebRun r in line.Runs)
                if (r.Kind != WebTextKind.Marker)
                    r.X += shift;
            foreach (WebRun r in line.Runs)
                if (r.BoxIndex >= 0 && r.BoxIndex < _layout.Boxes.Count)
                    _layout.Boxes[r.BoxIndex].X += shift;
        }

        /// <summary>&lt;br&gt;: ends the line; an empty line still takes a line's height.</summary>
        private void LineBreak()
        {
            if (_line == null)
            {
                _y += _pendingMargin;
                _pendingMargin = 0;
                _y += _m.LineHeight(_font) + 3;
                return;
            }
            FinishLine();
        }

        /// <summary>Ends the current line and asks for at least <paramref name="margin"/> pixels before the next block.</summary>
        private void Block(int margin)
        {
            if (OnlyMarkers())
                return;
            FinishLine();
            if (_layout.Lines.Count > 0 || _y > Margin)
                _pendingMargin = Math.Max(_pendingMargin, margin);
        }

        private long EstimateLayoutBytes()
        {
            long total = 64 + _layout.Lines.Capacity * 8L + _layout.Links.Capacity * 8L;
            foreach (WebLine line in _layout.Lines)
            {
                total += 48 + 32 + line.Runs.Capacity * 8L; // line, its run list
                foreach (WebRun r in line.Runs)
                    total += 72 + HtmlNode.StringBytes(r.Text);
            }
            foreach (WebLink l in _layout.Links)
                total += 32 + 120; // link and its resolved WebUrl (Href is shared with the DOM)
            total += _layout.Boxes.Count * 48L;
            total += _layout.Anchors.Count * 48L;
            return total;
        }

        private bool OnlyMarkers()
        {
            if (_line == null || _line.Runs.Count == 0)
                return false;
            for (int i = 0; i < _line.Runs.Count; i++)
                if (_line.Runs[i].Kind != WebTextKind.Marker)
                    return false;
            return true;
        }

        private int CurrentTop() => _line != null ? _line.Y : _y + _pendingMargin;
    }
}
