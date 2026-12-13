#nullable disable
using System;
using System.Collections.Generic;

namespace ZonderqOS.Web
{
    /// <summary>
    /// Flexbox and basic grid. A container is laid out in two steps: sizes along the main axis
    /// (or the grid columns) are resolved first, then each item is laid out once as a block at its
    /// final position and shifted vertically for its alignment. Lines are emitted in document
    /// order and sorted by top at the end (as for floats).
    /// </summary>
    public sealed partial class WebLayoutEngine
    {
        private const int MaxFlexDepth = 6;        // nested flex/grid containers laid out as such
        private const int MaxFlexItems = 300;      // more children than this: plain block flow
        private const int MinContainerWidth = 40;
        private const int MeasureUnknown = 1200;   // max-content of a subtree too big to measure
        private const int MaxGridTracks = 64;
        private const int MeasureItemBudget = 200;

        private int _flexDepth;
        private HtmlNode _flexItem;                // the item being laid out: the container fixed its width
        private int _itemPadL, _itemPadR;
        private WebBox _itemBox;                   // the background box the item itself created
        private HtmlNode _shrinkNode;              // an inline-flex/inline-grid container laid out at its content width
        private HtmlNode _preNode;                 // an element whose style was computed already
        private CssComputed _preCs;
        private int _measureBudget = 120000;       // node visits left for measuring (per page layout)

        private sealed class FlexItem
        {
            public HtmlNode Node;
            public CssComputed Cs;
            public CssFlexData Fx;
            public bool IsText;
            public int Index, Order;
            public int MarginL, MarginR, MarginT, MarginB, PadL, PadR;
            public bool AutoL, AutoR;
            public int Basis, Hyp, Min, Max, Main;
            public float Grow, Shrink;
            public bool Frozen;
            // Placement (px) and the lines/boxes the item produced, to shift them afterwards.
            public int X, Top, W, Outer;
            public int LineS, LineE, BoxS, BoxE;
            public WebBox OwnBox;
            // Grid cell
            public int Col, Row, ColSpan = 1, RowSpan = 1;
            public int Extra;
        }

        private static bool InlineSibling(HtmlNode c)
        {
            if (c.IsText) return !string.IsNullOrWhiteSpace(c.Text);
            switch (c.Tag)
            {
                case "a": case "span": case "img": case "b": case "i": case "em": case "strong": case "button": case "input":
                case "svg": case "label": case "small": case "code": case "select": case "sup": case "sub": case "u": case "br":
                    return true;
            }
            return false;
        }

        /// <summary>
        /// An inline-flex/inline-grid element that stands alone on its line is laid out as a container
        /// as wide as its content; next to other inline content it keeps flowing inline (as before).
        /// </summary>
        private bool CanShrinkContainer(HtmlNode n, CssComputed cs)
        {
            if ((!cs.Flex && !cs.Grid) || _cell > 0 || _pre > 0 || _css == null || _flexDepth >= MaxFlexDepth || IsTablePart(n.Tag) ||
                n.Children == null || n.Children.Count > MaxFlexItems || n.Parent == null || n.Parent.Children == null)
                return false;
            if (_line != null && _line.Runs.Count > 0 && !OnlyMarkers())
                return false;
            foreach (HtmlNode c in n.Parent.Children)
                if (!ReferenceEquals(c, n) && InlineSibling(c))
                    return false;
            return true;
        }

        /// <summary>True when the element is laid out as a flex or grid container (and does it).</summary>
        private bool TryFlexGrid(HtmlNode n, CssComputed cs)
        {
            // Inline containers surrounded by text stay in inline flow.
            // Standalone containers are promoted to block by CanShrinkContainer.
            if (cs.InlineBox && cs.Display == CssDisplay.Inline)
                return false;

            bool canFlex = cs.Flex && (cs.Display == CssDisplay.Block || cs.Display == CssDisplay.Inline);
            bool canGrid = cs.Grid && cs.Display == CssDisplay.Block;
            if ((!canFlex && !canGrid) || _cell > 0 || _pre > 0 || _css == null ||
                _flexDepth >= MaxFlexDepth || _layout.Truncated || IsTablePart(n.Tag) || n.Children == null ||
                n.Children.Count > MaxFlexItems || ReferenceEquals(n, _skip))
                return false;
            CssFlexData fx = cs.Fx ?? CssFlexData.Default;
            FinishLine();
            int top = _y + _pendingMargin;
            int l = Left + (cs.Display == CssDisplay.Inline ? fx.PadL : 0);
            int r = Right - (cs.Display == CssDisplay.Inline ? fx.PadR : 0);
            if (cs.Display == CssDisplay.Inline && fx.Width != null)
            {
                int cw = CssLen.Px(fx.Width, cs.FontPx, Math.Max(0, r - l), -1);
                if (cw >= MinContainerWidth)
                {
                    int innerW = fx.BorderBox ? Math.Max(0, cw - fx.PadL - fx.PadR) : cw;
                    r = Math.Min(r, l + innerW);
                }
            }
            if (IsListTag(n.Tag) && !cs.ListNone) l += ListIndent;
            if (r - l < MinContainerWidth)
                return false;
            if (ReferenceEquals(n, _shrinkNode) && cs.Width <= 0)
            {
                _shrinkNode = null;
                int content = MeasureContent(n, cs, 0) + 2;
                r = Math.Max(l + MinContainerWidth, Math.Min(r, l + content + fx.PadR));
            }

            var items = new List<FlexItem>(n.Children.Count);
            List<HtmlNode> abs = null;
            CollectItems(n, cs, items, ref abs);

            _floatsUsed = true;
            _y = top;
            _pendingMargin = 0;
            _flexDepth++;
            int savedIndent = _indent, savedRight = _right;
            try
            {
                if (items.Count > 0)
                {
                    if (cs.Grid) LayoutGrid(cs, fx, items, l, r, top);
                    else LayoutFlex(cs, fx, items, l, r, top);
                }
                int minH = ContainerHeight(cs, fx);
                if (minH > 0 && _y < top + minH) _y = top + minH;
            }
            finally
            {
                _flexDepth--;
                _indent = savedIndent;
                _right = savedRight;
            }
            _pendingMargin = 0;
            _line = null;
            // Absolutely positioned children are shown after the container, in the flow.
            if (abs != null)
                foreach (HtmlNode a in abs)
                    Element(a);
            return true;
        }

        private static bool IsListTag(string tag) => tag == "ul" || tag == "ol" || tag == "menu" || tag == "dir";

        private int ContainerHeight(CssComputed cs, CssFlexData fx)
        {
            int h = CssLen.Px(fx.Height, cs.FontPx, -1, -1);
            int minH = Math.Max(0, CssLen.Px(fx.MinHeight, cs.FontPx, -1, 0));
            int maxH = CssLen.Px(fx.MaxHeight, cs.FontPx, -1, -1);
            if (h >= 0)
            {
                if (maxH >= 0 && h > maxH) h = maxH;
                if (h < minH) h = minH;
            }
            else
            {
                h = minH;
            }
            return Math.Max(0, Math.Min(h, 4000));
        }

        private static int ContainerMaxHeight(CssComputed cs, CssFlexData fx)
        {
            int maxH = CssLen.Px(fx.MaxHeight, cs.FontPx, -1, -1);
            if (maxH < 0) return -1;
            int minH = Math.Max(0, CssLen.Px(fx.MinHeight, cs.FontPx, -1, 0));
            if (maxH < minH) maxH = minH;
            return Math.Max(0, Math.Min(maxH, 4000));
        }

        private static bool SkipTag(string tag)
        {
            switch (tag)
            {
                case "script": case "style": case "template": case "link": case "meta": case "head": case "title": case "base":
                case "br": case "wbr": case "datalist": case "option": case "optgroup": case "param": case "source": case "track":
                case "map": case "svg-hidden":
                    return true;
            }
            return false;
        }

        private void CollectItems(HtmlNode n, CssComputed cs, List<FlexItem> items, ref List<HtmlNode> abs)
        {
            for (int i = 0; i < n.Children.Count; i++)
            {
                HtmlNode c = n.Children[i];
                if (c.IsText)
                {
                    if (string.IsNullOrWhiteSpace(c.Text)) continue;
                    items.Add(new FlexItem { Node = c, IsText = true, Fx = CssFlexData.Default, Index = items.Count, Grow = 0, Shrink = 1 });
                    continue;
                }
                if (SkipTag(c.Tag) || c.GetAttribute("hidden") != null || c.GetAttribute("aria-hidden") == "true")
                    continue;
                if (c.Tag == "input" && string.Equals(c.GetAttribute("type"), "hidden", StringComparison.OrdinalIgnoreCase))
                    continue;
                CssComputed ccs = _css.Compute(c, cs, false);
                if (ccs.Display == CssDisplay.None || ccs.Invisible || ccs.OffScreen)
                    continue;
                if (ReferenceEquals(c, _skip) || (_form == 0 && IsCssToggleMenu(c)))
                    continue;
                CssFlexData fx = ccs.Fx ?? CssFlexData.Default;
                if (fx.AbsPos)
                {
                    (abs ??= new List<HtmlNode>()).Add(c);
                    continue;
                }
                // Items are blocks; a float or clear on an item has no effect.
                if (!IsTablePart(c.Tag)) ccs.Display = CssDisplay.Block;
                ccs.Float = CssFloat.None;
                ccs.Clear = false;
                var it = new FlexItem
                {
                    Node = c, Cs = ccs, Fx = fx, Index = items.Count, Order = fx.Order, Grow = fx.Grow, Shrink = fx.Shrink,
                    PadL = fx.PadL, PadR = fx.PadR, MarginL = fx.MarginL, MarginR = fx.MarginR, AutoL = fx.AutoL, AutoR = fx.AutoR,
                    MarginT = Math.Max(0, ccs.MarginTop), MarginB = Math.Max(0, ccs.MarginBottom)
                };
                if (it.AutoL) it.MarginL = 0;
                if (it.AutoR) it.MarginR = 0;
                if (fx.AutoT) it.MarginT = 0;
                if (fx.AutoB) it.MarginB = 0;
                items.Add(it);
            }
            // Stable sort by order (insertion sort: the lists are short and nearly sorted).
            for (int i = 1; i < items.Count; i++)
            {
                FlexItem x = items[i];
                int j = i - 1;
                while (j >= 0 && items[j].Order > x.Order) { items[j + 1] = items[j]; j--; }
                items[j + 1] = x;
            }
        }

        // ---- laying out one item -------------------------------------------------

        /// <summary>
        /// Lays an item out as a block of border-box width <paramref name="w"/> whose left edge is
        /// <paramref name="x"/> and whose margin box starts at <paramref name="top"/>.
        /// </summary>
        private void PlaceItem(FlexItem it, int x, int top, int w)
        {
            FinishLine();
            int sY = _y, sPend = _pendingMargin, sIndent = _indent, sRight = _right;
            bool sSpace = _pendingSpace;
            int sGap = _pendingGap;
            HtmlNode sItem = _flexItem;
            int sPL = _itemPadL, sPR = _itemPadR;
            WebBox sBox = _itemBox;
            int ls = _layout.Lines.Count, bs = _layout.Boxes.Count;

            _y = top;
            _pendingMargin = 0;
            _indent = x;
            _right = x + Math.Max(8, w);
            _floatDepth++;
            _flexItem = it.Node;
            _itemPadL = it.PadL;
            _itemPadR = it.PadR;
            _itemBox = null;
            if (!it.IsText)
            {
                _preNode = it.Node;
                _preCs = it.Cs;
            }
            Element(it.Node);
            FinishLine();
            _preNode = null;
            _preCs = null;
            it.OwnBox = _itemBox;
            int bottom = _y + _pendingMargin;

            _floatDepth--;
            _flexItem = sItem;
            _itemPadL = sPL;
            _itemPadR = sPR;
            _itemBox = sBox;
            _y = sY;
            _pendingMargin = sPend;
            _indent = sIndent;
            _right = sRight;
            _pendingSpace = sSpace;
            _pendingGap = sGap;
            _breakPending = false;

            it.X = x;
            it.W = w;
            it.Top = top;
            it.Outer = Math.Max(0, bottom - top);
            it.LineS = ls;
            it.LineE = _layout.Lines.Count;
            it.BoxS = bs;
            it.BoxE = _layout.Boxes.Count;
        }

        private void ShiftItem(FlexItem it, int dy)
        {
            if (dy == 0) return;
            List<WebLine> lines = _layout.Lines;
            for (int i = it.LineS; i < it.LineE && i < lines.Count; i++) lines[i].Y += dy;
            List<WebBox> boxes = _layout.Boxes;
            for (int i = it.BoxS; i < it.BoxE && i < boxes.Count; i++) boxes[i].Y += dy;
            it.Top += dy;
        }

        private void ShiftItemX(FlexItem it, int dx)
        {
            if (dx == 0) return;
            List<WebLine> lines = _layout.Lines;
            for (int i = it.LineS; i < it.LineE && i < lines.Count; i++)
            {
                WebLine line = lines[i];
                line.RuleX += dx;
                line.Left += dx;
                line.Right += dx;
                List<WebRun> runs = line.Runs;
                for (int r = 0; r < runs.Count; r++) runs[r].X += dx;
            }
            List<WebBox> boxes = _layout.Boxes;
            for (int i = it.BoxS; i < it.BoxE && i < boxes.Count; i++) boxes[i].X += dx;
            it.X += dx;
        }

        /// <summary>Gives the item an outer height (stretch, an explicit height) and grows its own background to match.</summary>
        private void SetOuter(FlexItem it, int outer)
        {
            it.Outer = outer;
            if (it.OwnBox != null)
            {
                int bottom = it.Top + outer - it.MarginB;
                if (bottom - it.OwnBox.Y > it.OwnBox.Height) it.OwnBox.Height = bottom - it.OwnBox.Y;
            }
        }

        /// <summary>The cross size an item wants: its height/min-height/max-height on top of the natural outer height.</summary>
        private void ApplyItemHeight(FlexItem it, out bool explicitH, int heightBasis = -1)
        {
            explicitH = false;
            if (it.IsText) return;
            float fp = it.Cs.FontPx;
            int mv = it.MarginT + it.MarginB;
            int padV = it.Fx.BorderBox ? 0 : Math.Max(0, it.Cs.PadTop) + Math.Max(0, it.Cs.PadBottom) + it.Cs.BorderTopWidth + it.Cs.BorderBottomWidth;
            int h = CssLen.Px(it.Fx.Height, fp, heightBasis, -1);
            int minH = CssLen.Px(it.Fx.MinHeight, fp, heightBasis, -1);
            int maxH = CssLen.Px(it.Fx.MaxHeight, fp, heightBasis, -1);

            int target = h >= 0 ? Math.Min(h, 4000) + padV : Math.Max(0, it.Outer - mv);
            if (h >= 0) explicitH = true;
            bool changed = explicitH;
            if (maxH >= 0)
            {
                int mx = Math.Min(maxH, 4000) + padV;
                if (target > mx) { target = mx; changed = true; }
            }
            if (minH >= 0)
            {
                int mn = Math.Min(minH, 4000) + padV;
                if (target < mn) { target = mn; changed = true; }
            }
            if (changed)
                SetOuter(it, Math.Max(0, target + mv));
        }

        /// <summary>The start offset and the gap between items for a justify/align-content value.</summary>
        private static void Distribute(int kind, int free, int count, out int start, out int between)
        {
            start = 0;
            between = 0;
            if (free <= 0 || count <= 0) return;
            switch (kind)
            {
                case 1: start = free; break;
                case 2: start = free / 2; break;
                case 3: if (count > 1) between = free / (count - 1); break;
                case 4: between = free / count; start = between / 2; break;
                case 5: between = free / (count + 1); start = between; break;
            }
        }

        // ---- sizes -----------------------------------------------------------------

        /// <summary>The outer max-content width of an item: its content, padding, and no margins.</summary>
        private int ItemContentWidth(FlexItem it)
        {
            if (it.IsText)
                return _m.Width(WebText.CollapseWhitespace(it.Node.Text).Trim(), MapFont(_style != null ? _style.FontPx : 16));
            // Each item may look at a few hundred nodes only; a bigger subtree counts as wide
            // (it then shrinks to the free space). This keeps pages with huge items fast.
            int saved = _measureBudget, local = Math.Min(saved, MeasureItemBudget);
            _measureBudget = local;
            _css.Push(it.Node);
            int w;
            try { w = MeasureContent(it.Node, it.Cs, 0); }
            finally { _css.Pop(); }
            _measureBudget = saved - (local - Math.Max(0, _measureBudget));
            return w + it.PadL + it.PadR + it.Cs.BorderLeftWidth + it.Cs.BorderRightWidth;
        }

        private int ParseWidth(string v, FlexItem it, int basis)
        {
            if (v == null || v == "auto" || v == "none" || v == "content" || v == "min-content" || v == "max-content" || v == "fit-content") return -1;
            if (!CssLen.TryPx(v, it.IsText ? 16 : it.Cs.FontPx, basis, out int px)) return -1;
            px = Math.Max(0, Math.Min(px, 20000));
            return it.Fx.BorderBox ? px : px + it.PadL + it.PadR + (it.IsText ? 0 : it.Cs.BorderLeftWidth + it.Cs.BorderRightWidth);
        }

        private int ParseHeight(string v, FlexItem it, int basis)
        {
            if (v == null || v == "auto" || v == "none" || v == "content" || v == "min-content" || v == "max-content" || v == "fit-content") return -1;
            if (!CssLen.TryPx(v, it.IsText ? 16 : it.Cs.FontPx, basis, out int px) || px < 0) return -1;
            px = Math.Min(px, 4000);
            if (it.IsText || it.Fx.BorderBox) return px;
            return px + Math.Max(0, it.Cs.PadTop) + Math.Max(0, it.Cs.PadBottom) + it.Cs.BorderTopWidth + it.Cs.BorderBottomWidth;
        }

        // ---- max-content measuring ----------------------------------------------------

        private int MeasureContent(HtmlNode n, CssComputed cs, int depth)
        {
            if (depth > 10 || _measureBudget <= 0 || n.Children == null)
                return MeasureUnknown;
            CssFlexData fx = cs.Fx ?? CssFlexData.Default;
            bool rowFlex = cs.Flex && fx.Dir < 2, grid = cs.Grid, tr = n.Tag == "tr";
            bool side = rowFlex || tr || grid;
            int gap = rowFlex || grid ? fx.ColGap : tr ? CellGap : 0;
            int gridCols = grid ? Math.Max(1, CountTracks(fx.Columns)) : 0;
            WebFont font = MapFont(cs.FontPx);
            int space = _spaceWidth[(int)font];
            int best = 0, cur = 0, count = 0;
            bool pendSpace = false;
            _css.Push(n);
            for (int i = 0; i < n.Children.Count; i++)
            {
                if (--_measureBudget <= 0) { best = Math.Max(best, MeasureUnknown); break; }
                HtmlNode c = n.Children[i];
                if (c.IsText)
                {
                    string t = c.Text;
                    if (string.IsNullOrWhiteSpace(t)) { pendSpace = cur > 0; continue; }
                    bool lead = WebText.IsCollapsibleSpace(t[0]), trail = WebText.IsCollapsibleSpace(t[t.Length - 1]);
                    int tw = _m.Width(WebText.CollapseWhitespace(t).Trim(), font);
                    if (side) { cur += (count > 0 && !grid ? gap : 0) + tw; count++; continue; }
                    if (cur > 0 && (pendSpace || lead)) cur += space;
                    cur += tw;
                    pendSpace = trail;
                    continue;
                }
                if (c.Tag == "br") { best = Math.Max(best, cur); cur = 0; pendSpace = false; continue; }
                if (SkipTag(c.Tag) || c.GetAttribute("hidden") != null || c.GetAttribute("aria-hidden") == "true") continue;
                CssComputed ccs = _css.Compute(c, cs, false);
                if (ccs.Display == CssDisplay.None || ccs.Invisible || ccs.OffScreen) continue;
                CssFlexData cfx = ccs.Fx ?? CssFlexData.Default;
                if (cfx.AbsPos) continue;
                int cw = MeasureChild(c, ccs, cfx, depth);
                cw += cfx.MarginL + cfx.MarginR;
                if (side)
                {
                    if (grid)
                    {
                        cur += (count % gridCols > 0 ? gap : 0) + cw;
                        count++;
                        if (count % gridCols == 0) { best = Math.Max(best, cur); cur = 0; }
                    }
                    else
                    {
                        cur += (count > 0 ? gap : 0) + cw;
                        count++;
                    }
                    continue;
                }
                bool block = ccs.Display == CssDisplay.Block || (ccs.Display == CssDisplay.Default && IsBlockTag(c.Tag) && ccs.Float == CssFloat.None);
                if (c.Tag == "td" || c.Tag == "th") block = false;
                if (block)
                {
                    best = Math.Max(best, cur);
                    cur = 0;
                    best = Math.Max(best, cw);
                    pendSpace = false;
                }
                else
                {
                    if (cur > 0 && pendSpace) cur += space;
                    cur += cw + (c.Tag == "td" || c.Tag == "th" ? CellGap : 0);
                    pendSpace = true;
                }
            }
            _css.Pop();
            return Math.Max(best, cur);
        }

        /// <summary>The outer max-content width of one child element (padding included).</summary>
        private int MeasureChild(HtmlNode c, CssComputed ccs, CssFlexData cfx, int depth)
        {
            int pad = cfx.PadL + cfx.PadR;
            int w;
            switch (c.Tag)
            {
                case "img": case "svg":
                    return ImageWidthEstimate(c, cfx, ccs) + pad;
                case "input": case "button": case "select": case "textarea":
                    return ControlWidthEstimate(c);
            }
            int explicitW = CssLen.Px(cfx.Width, ccs.FontPx, -1, -1);
            if (explicitW >= 0)
                return cfx.BorderBox ? explicitW : explicitW + pad;
            w = MeasureContent(c, ccs, depth + 1) + pad;
            int maxW = CssLen.Px(cfx.MaxWidth, ccs.FontPx, -1, -1);
            if (maxW >= 0)
                w = Math.Min(w, cfx.BorderBox ? maxW : maxW + pad);
            int minW = CssLen.Px(cfx.MinWidth, ccs.FontPx, -1, -1);
            if (minW >= 0)
                w = Math.Max(w, cfx.BorderBox ? minW : minW + pad);
            return w;
        }

        private int ImageWidthEstimate(HtmlNode c, CssFlexData cfx, CssComputed ccs)
        {
            int aw = PixelAttribute(c, "width");
            if (aw <= 0) aw = CssLen.Px(cfx.Width, ccs.FontPx, -1, -1);
            if (aw <= 0 && _images != null)
            {
                string src = c.GetAttribute("data-src");
                if (string.IsNullOrWhiteSpace(src)) src = c.GetAttribute("src");
                WebImage img = c.Tag == "svg" ? _images.GetInlineSvg(c) : _images.Get(_base, src);
                if (img != null && img.State != WebImageState.Failed && img.NaturalWidth > 0 && img.NaturalHeight > 0)
                {
                    int ah = PixelAttribute(c, "height");
                    aw = ah > 0 && img.NaturalHeight > 0 ? (int)((long)ah * img.NaturalWidth / img.NaturalHeight) : img.NaturalWidth;
                }
            }
            if (aw > 0 && aw <= 2) return 0;
            if (aw > 0) return Math.Min(aw, 4000);
            string alt = c.GetAttribute("alt");
            return string.IsNullOrWhiteSpace(alt) ? 16 : Math.Min(_m.Width("[" + WebText.CollapseWhitespace(alt) + "]", WebFont.Body), 300);
        }

        private int ControlWidthEstimate(HtmlNode c)
        {
            WebControl ctl = _forms?.ForNode(c);
            if (ctl == null || ctl.Type == WebControlType.Hidden) return 0;
            switch (ctl.Type)
            {
                case WebControlType.Checkbox: case WebControlType.Radio: return 16;
                case WebControlType.Submit: case WebControlType.Inert: return _m.Width(ctl.Label ?? "Submit", WebFont.Body) + 24;
                case WebControlType.Select:
                {
                    int widest = 20;
                    foreach (string o in ctl.OptionLabels) widest = Math.Max(widest, _m.Width(o, WebFont.Body));
                    return widest + 30;
                }
                default:
                {
                    int w = _m.Width(new string('n', Math.Max(4, ctl.Size)), WebFont.Body) + 12;
                    return ctl.Type == WebControlType.TextArea ? Math.Max(w, 320) : w;
                }
            }
        }

        // ---- flexbox -----------------------------------------------------------------

        private struct FlexLine
        {
            public int First, Count;     // a range of the item list
            public int Cross, Top;
        }

        private static void JustifyLine(CssFlexData fx, bool reverse, int free, int count, int autos, out int start, out int between, out int autoShare)
        {
            start = 0;
            between = 0;
            autoShare = 0;
            if (autos > 0 && free > 0)
            {
                autoShare = free / autos;
                return;
            }
            int jk = fx.Justify;
            if (reverse && (jk == 0 || jk == 1)) jk = 1 - jk;
            Distribute(jk, free, count, out start, out between);
        }

        private void LayoutFlex(CssComputed cs, CssFlexData fx, List<FlexItem> items, int l, int r, int top)
        {
            bool column = fx.Dir >= 2;
            bool reverse = fx.Dir == 1 || fx.Dir == 3;
            if (column) LayoutFlexColumn(cs, fx, items, l, r, top, reverse);
            else LayoutFlexRow(cs, fx, items, l, r, top, reverse);
        }

        private void LayoutFlexRow(CssComputed cs, CssFlexData fx, List<FlexItem> items, int l, int r, int top, bool reverse)
        {
            int W = r - l;
            int gap = fx.ColGap;
            foreach (FlexItem it in items)
            {
                int wspec = ParseWidth(it.Fx.Width, it, W);
                string b = it.Fx.Basis;
                int basis;
                if (b == null || b == "auto") basis = wspec;
                else if (b == "content") basis = -1;
                else basis = ParseWidth(b, it, W);
                if (basis < 0) basis = ItemContentWidth(it);
                it.Min = Math.Max(0, ParseWidth(it.Fx.MinWidth, it, W));
                // min-width:auto is the longest word in a browser; here a small floor keeps items readable.
                if (it.Fx.MinWidth == null) it.Min = Math.Min(Math.Max(basis, 0), 48 + it.PadL + it.PadR);
                int mx = ParseWidth(it.Fx.MaxWidth, it, W);
                it.Max = mx < 0 ? int.MaxValue : mx;
                it.Basis = basis;
                it.Hyp = Math.Max(it.Min, Math.Min(it.Max, basis));
            }

            // Lines.
            var lines = new List<FlexLine>();
            var line = new FlexLine { First = 0 };
            int sum = 0;
            for (int i = 0; i < items.Count; i++)
            {
                FlexItem it = items[i];
                int outer = it.Hyp + it.MarginL + it.MarginR;
                if (fx.Wrap != 0 && line.Count > 0 && sum + gap + outer > W)
                {
                    lines.Add(line);
                    line = new FlexLine { First = i };
                    sum = 0;
                }
                sum += (line.Count > 0 ? gap : 0) + outer;
                line.Count++;
            }
            lines.Add(line);
            bool crossReverse = fx.Wrap == 2;
            if (crossReverse) lines.Reverse();

            int containerH = ContainerHeight(cs, fx);
            bool hasExplicitH = CssLen.TryPx(fx.Height, cs.FontPx, -1, out int rawH) && rawH >= 0;
            int heightBasis = containerH > 0 ? containerH : (hasExplicitH ? 0 : -1);
            int y = top;
            for (int li = 0; li < lines.Count; li++)
            {
                if (_layout.Truncated)
                {
                    lines.RemoveRange(li, lines.Count - li);
                    break;
                }
                FlexLine fl = lines[li];
                ResolveLine(items, fl, W, gap, fx, out int free);

                // Auto margins take the free space first, then justify-content.
                int autos = 0;
                for (int i = 0; i < fl.Count; i++)
                {
                    FlexItem it = items[fl.First + i];
                    if (it.AutoL) autos++;
                    if (it.AutoR) autos++;
                }
                JustifyLine(fx, reverse, free, fl.Count, autos, out int start, out int between, out int autoShare);

                // Place in visual order, left to right.
                int x = l + start;
                for (int k = 0; k < fl.Count; k++)
                {
                    FlexItem it = items[fl.First + (reverse ? fl.Count - 1 - k : k)];
                    if (it.AutoL) x += autoShare;
                    x += it.MarginL;
                    PlaceItem(it, x, y, it.Main);
                    x += it.Main + it.MarginR;
                    if (it.AutoR) x += autoShare;
                    x += gap + between;
                    if (_layout.Truncated) break;
                }

                // Cross size of the line.
                int cross = 0;
                for (int i = 0; i < fl.Count; i++)
                {
                    FlexItem it = items[fl.First + i];
                    ApplyItemHeight(it, out _, heightBasis);
                    cross = Math.Max(cross, it.Outer);
                }
                if (lines.Count == 1 && containerH > 0) cross = Math.Max(cross, containerH);
                fl.Cross = cross;
                fl.Top = y;
                lines[li] = fl;
                y += cross + fx.RowGap;
            }
            if (lines.Count > 0) y -= fx.RowGap;

            // align-content: spread several lines over a taller container before per-line alignment.
            int total = y - top;
            if (lines.Count > 1 && containerH > total)
            {
                int kind = fx.AlignContent;
                if (crossReverse && (kind == 0 || kind == 1)) kind = 1 - kind;
                int free = containerH - total;
                if (kind == 6)
                {
                    int per = free / lines.Count;
                    int rem = free % lines.Count;
                    int shift = 0;
                    for (int li = 0; li < lines.Count; li++)
                    {
                        FlexLine fl = lines[li];
                        int add = per + (li < rem ? 1 : 0);
                        if (shift != 0)
                            for (int i = 0; i < fl.Count; i++) ShiftItem(items[fl.First + i], shift);
                        fl.Top += shift;
                        fl.Cross += add;
                        lines[li] = fl;
                        shift += add;
                    }
                    y = top + containerH;
                }
                else
                {
                    Distribute(kind, free, lines.Count, out int start, out int between);
                    int shift = start;
                    for (int li = 0; li < lines.Count; li++)
                    {
                        FlexLine fl = lines[li];
                        if (shift != 0)
                            for (int i = 0; i < fl.Count; i++) ShiftItem(items[fl.First + i], shift);
                        fl.Top += shift;
                        lines[li] = fl;
                        shift += between;
                    }
                    y = top + containerH;
                }
            }

            for (int li = 0; li < lines.Count; li++)
            {
                FlexLine fl = lines[li];
                for (int i = 0; i < fl.Count; i++)
                    AlignInLine(items[fl.First + i], fx.AlignItems, fl.Cross, fl.Top, heightBasis, crossReverse);
            }
            _y = Math.Max(_y, y);
        }

        private void AlignInLine(FlexItem it, int containerAlign, int cross, int lineTop, int heightBasis = -1, bool crossReverse = false)
        {
            int align = it.Fx.AlignSelf == 255 ? containerAlign : it.Fx.AlignSelf;
            if (crossReverse && (align == 1 || align == 2)) align = 3 - align;
            if (it.Fx.AutoT && it.Fx.AutoB) align = 3;
            else if (it.Fx.AutoT) align = 2;
            else if (it.Fx.AutoB) align = 1;
            int free = cross - it.Outer;
            bool hasHeight = !it.IsText && CssLen.TryPx(it.Fx.Height, it.Cs.FontPx, heightBasis, out int hpx) && hpx >= 0;
            switch (align)
            {
                case 0:
                    if (free > 0 && !hasHeight)
                    {
                        int target = cross;
                        if (!it.IsText && CssLen.TryPx(it.Fx.MaxHeight, it.Cs.FontPx, heightBasis, out int maxH) && maxH >= 0)
                        {
                            int padV = it.Fx.BorderBox ? 0 : Math.Max(0, it.Cs.PadTop) + Math.Max(0, it.Cs.PadBottom) + it.Cs.BorderTopWidth + it.Cs.BorderBottomWidth;
                            int mv = it.MarginT + it.MarginB;
                            int cap = Math.Max(0, Math.Min(maxH, 4000) + padV + mv);
                            if (CssLen.TryPx(it.Fx.MinHeight, it.Cs.FontPx, heightBasis, out int minH) && minH >= 0)
                            {
                                int floor = Math.Max(0, Math.Min(minH, 4000) + padV + mv);
                                if (cap < floor) cap = floor;
                            }
                            target = Math.Min(target, cap);
                        }
                        if (target > it.Outer) SetOuter(it, target);
                    }
                    break;
                case 2: ShiftItem(it, Math.Max(0, free)); break;
                case 3: ShiftItem(it, Math.Max(0, free / 2)); break;
            }
        }

        /// <summary>Resolves the flexible lengths of one line; <paramref name="free"/> is the space left after it.</summary>
        private void ResolveLine(List<FlexItem> items, FlexLine fl, int W, int gap, CssFlexData fx, out int free, bool column = false)
        {
            int count = fl.Count;
            int fixedSpace = gap * Math.Max(0, count - 1);
            long hypSum = 0;
            for (int i = 0; i < count; i++)
            {
                FlexItem it = items[fl.First + i];
                hypSum += it.Hyp;
                fixedSpace += column ? it.MarginT + it.MarginB : it.MarginL + it.MarginR;
            }
            bool grow = hypSum + fixedSpace < W;
            for (int i = 0; i < count; i++)
            {
                FlexItem it = items[fl.First + i];
                it.Main = it.Hyp;
                it.Frozen = grow ? it.Grow <= 0 || it.Basis > it.Hyp : it.Shrink <= 0 || it.Basis < it.Hyp;
            }
            double initFree = W - fixedSpace;
            for (int i = 0; i < count; i++) initFree -= items[fl.First + i].Basis;
            for (int pass = 0; pass <= count; pass++)
            {
                double used = fixedSpace, factor = 0;
                for (int i = 0; i < count; i++)
                {
                    FlexItem it = items[fl.First + i];
                    used += it.Frozen ? it.Main : it.Basis;
                    if (!it.Frozen) factor += grow ? it.Grow : it.Shrink * Math.Max(1, it.Basis);
                }
                if (factor <= 0) break;
                double remaining = W - used;
                if (grow && factor < 1) remaining = Math.Min(remaining, initFree * factor);
                double violation = 0;
                for (int i = 0; i < count; i++)
                {
                    FlexItem it = items[fl.First + i];
                    if (it.Frozen) continue;
                    double share = (grow ? it.Grow : it.Shrink * Math.Max(1, it.Basis)) / factor;
                    double target = it.Basis + remaining * share;
                    double clamped = Math.Max(it.Min, Math.Min(it.Max, target));
                    clamped = Math.Max(0, clamped);
                    violation += clamped - target;
                    it.Main = (int)Math.Round(clamped);
                    it.Extra = clamped > target ? 1 : clamped < target ? -1 : 0;
                }
                bool any = false;
                for (int i = 0; i < count; i++)
                {
                    FlexItem it = items[fl.First + i];
                    if (it.Frozen) continue;
                    if (violation == 0 || (violation > 0 && it.Extra > 0) || (violation < 0 && it.Extra < 0))
                    {
                        it.Frozen = true;
                        any = true;
                    }
                }
                if (!any || violation == 0) break;
            }
            long total = fixedSpace;
            for (int i = 0; i < count; i++) total += items[fl.First + i].Main;
            free = (int)Math.Max(0, W - total);
        }

        private int ClampItemWidth(FlexItem it, int w, int containerW, int avail)
        {
            int mx = ParseWidth(it.Fx.MaxWidth, it, containerW);
            if (mx >= 0) w = Math.Min(w, mx);
            int mn = ParseWidth(it.Fx.MinWidth, it, containerW);
            if (mn >= 0) w = Math.Max(w, mn);
            return Math.Min(w, avail);
        }

        private void LayoutFlexColumn(CssComputed cs, CssFlexData fx, List<FlexItem> items, int l, int r, int top, bool reverse)
        {
            int W = r - l;
            int mainGap = fx.RowGap;
            int crossGap = fx.ColGap;
            int containerH = ContainerHeight(cs, fx);
            int maxH = ContainerMaxHeight(cs, fx);
            bool hasExplicitH = CssLen.TryPx(fx.Height, cs.FontPx, -1, out int rawH) && rawH >= 0;
            int heightBasis = containerH > 0 ? containerH : (hasExplicitH ? 0 : -1);
            int wrapLimit = hasExplicitH ? containerH : maxH;
            bool multiWrap = fx.Wrap != 0;
            bool crossReverse = fx.Wrap == 2;

            // Lay out each item once at its initial width to collect natural main size and lines/boxes.
            int placed = 0;
            for (int i = 0; i < items.Count; i++)
            {
                if (_layout.Truncated) break;
                FlexItem it = items[i];
                int avail = Math.Max(16, W - it.MarginL - it.MarginR);
                int wspec = ParseWidth(it.Fx.Width, it, W);
                int align = it.Fx.AlignSelf == 255 ? fx.AlignItems : it.Fx.AlignSelf;
                if (crossReverse && (align == 1 || align == 2)) align = 3 - align;
                int w;
                if (wspec >= 0) w = wspec;
                else if (!multiWrap && align == 0 && !it.AutoL && !it.AutoR) w = avail;
                else w = ItemContentWidth(it);
                w = ClampItemWidth(it, w, W, avail);

                int x = l + it.MarginL;
                if (!multiWrap)
                {
                    int freeX = avail - w;
                    if (it.AutoL && it.AutoR) x += freeX / 2;
                    else if (it.AutoL) x += freeX;
                    else if (!it.AutoR)
                    {
                        if (align == 3) x += freeX / 2;
                        else if (align == 2) x += freeX;
                    }
                }

                PlaceItem(it, x, top, w);
                placed++;

                int naturalBorderH = Math.Max(0, it.Outer - it.MarginT - it.MarginB);
                int hspec = ParseHeight(it.Fx.Height, it, heightBasis);
                string b = it.Fx.Basis;
                int basis;
                if (b == null || b == "auto") basis = hspec;
                else if (b == "content") basis = -1;
                else basis = ParseHeight(b, it, heightBasis);
                if (basis < 0) basis = naturalBorderH;

                int mnH = ParseHeight(it.Fx.MinHeight, it, heightBasis);
                if (mnH >= 0) it.Min = mnH;
                else if (!it.IsText && (it.Cs.Overflow != CssOverflow.Visible || it.Cs.OverflowY != CssOverflow.Visible)) it.Min = 0;
                else it.Min = Math.Min(Math.Max(basis, 0), naturalBorderH);

                int mxH = ParseHeight(it.Fx.MaxHeight, it, heightBasis);
                it.Max = mxH < 0 ? int.MaxValue : mxH;
                it.Basis = basis;
                it.Hyp = Math.Max(it.Min, Math.Min(it.Max, basis));
            }
            if (placed == 0) return;

            // Break into columns.
            var lines = new List<FlexLine>();
            var line = new FlexLine { First = 0 };
            int sum = 0;
            for (int i = 0; i < placed; i++)
            {
                FlexItem it = items[i];
                int outer = it.Hyp + it.MarginT + it.MarginB;
                if (multiWrap && wrapLimit >= 0 && line.Count > 0 && sum + mainGap + outer > wrapLimit)
                {
                    lines.Add(line);
                    line = new FlexLine { First = i };
                    sum = 0;
                }
                sum += (line.Count > 0 ? mainGap : 0) + outer;
                line.Count++;
            }
            lines.Add(line);
            if (crossReverse) lines.Reverse();

            // Resolve main sizes and position items vertically per column.
            int maxBottom = top;
            for (int li = 0; li < lines.Count; li++)
            {
                FlexLine fl = lines[li];
                int hypMain = mainGap * Math.Max(0, fl.Count - 1);
                for (int i = 0; i < fl.Count; i++)
                {
                    FlexItem it = items[fl.First + i];
                    hypMain += it.Hyp + it.MarginT + it.MarginB;
                }
                int colTargetH;
                if (hasExplicitH) colTargetH = containerH;
                else
                {
                    colTargetH = hypMain;
                    if (maxH >= 0 && colTargetH > maxH) colTargetH = maxH;
                    if (containerH > 0 && colTargetH < containerH) colTargetH = containerH;
                }
                int free;
                if (colTargetH == hypMain && !hasExplicitH)
                {
                    for (int i = 0; i < fl.Count; i++)
                        items[fl.First + i].Main = items[fl.First + i].Hyp;
                    free = 0;
                }
                else
                {
                    ResolveLine(items, fl, colTargetH, mainGap, fx, out free, column: true);
                }

                int autos = 0;
                for (int i = 0; i < fl.Count; i++)
                {
                    FlexItem it = items[fl.First + i];
                    if (it.Fx.AutoT) autos++;
                    if (it.Fx.AutoB) autos++;
                }
                JustifyLine(fx, reverse, free, fl.Count, autos, out int start, out int between, out int autoShare);

                int y = top + start;
                int colCross = 0;
                for (int k = 0; k < fl.Count; k++)
                {
                    FlexItem it = items[fl.First + (reverse ? fl.Count - 1 - k : k)];
                    if (it.Fx.AutoT) y += autoShare;
                    int resolvedOuter = it.Main + it.MarginT + it.MarginB;
                    if (resolvedOuter != it.Outer) SetOuter(it, resolvedOuter);
                    ShiftItem(it, y - it.Top);
                    y += it.Outer;
                    if (it.Fx.AutoB) y += autoShare;
                    if (k + 1 < fl.Count) y += mainGap + between;
                    colCross = Math.Max(colCross, it.W + it.MarginL + it.MarginR);
                }
                if (colTargetH > 0) y = Math.Max(y, top + colTargetH);
                maxBottom = Math.Max(maxBottom, y);
                fl.Cross = colCross;
                lines[li] = fl;
            }

            // Multi-line cross distribution (align-content) and cross-axis item alignment.
            if (multiWrap)
            {
                if (lines.Count == 1)
                {
                    FlexLine fl = lines[0];
                    fl.Cross = Math.Max(fl.Cross, W);
                    lines[0] = fl;
                }
                int totalCross = crossGap * Math.Max(0, lines.Count - 1);
                for (int li = 0; li < lines.Count; li++) totalCross += lines[li].Cross;
                int freeCross = W - totalCross;
                int startX = 0, betweenX = 0;
                if (lines.Count > 1 && freeCross > 0)
                {
                    int ack = fx.AlignContent;
                    if (crossReverse && (ack == 0 || ack == 1)) ack = 1 - ack;
                    if (ack == 6)
                    {
                        int per = freeCross / lines.Count;
                        int rem = freeCross % lines.Count;
                        for (int li = 0; li < lines.Count; li++)
                        {
                            FlexLine fl = lines[li];
                            fl.Cross += per + (li < rem ? 1 : 0);
                            lines[li] = fl;
                        }
                    }
                    else
                    {
                        Distribute(ack, freeCross, lines.Count, out startX, out betweenX);
                    }
                }

                int colX = l + startX;
                for (int li = 0; li < lines.Count; li++)
                {
                    FlexLine fl = lines[li];
                    for (int i = 0; i < fl.Count; i++)
                    {
                        FlexItem it = items[fl.First + i];
                        int colAvail = Math.Max(0, fl.Cross - it.MarginL - it.MarginR);
                        int wspec = ParseWidth(it.Fx.Width, it, W);
                        int align = it.Fx.AlignSelf == 255 ? fx.AlignItems : it.Fx.AlignSelf;
                        if (crossReverse && (align == 1 || align == 2)) align = 3 - align;
                        int targetW = it.W;
                        if (wspec < 0 && align == 0 && !it.AutoL && !it.AutoR && colAvail > targetW)
                            targetW = ClampItemWidth(it, colAvail, W, colAvail);
                        int freeItemX = Math.Max(0, colAvail - targetW);
                        int targetX = colX + it.MarginL;
                        if (it.AutoL && it.AutoR) targetX += freeItemX / 2;
                        else if (it.AutoL) targetX += freeItemX;
                        else if (!it.AutoR)
                        {
                            if (align == 3) targetX += freeItemX / 2;
                            else if (align == 2) targetX += freeItemX;
                        }
                        if (targetW > it.W)
                        {
                            if (it.OwnBox != null && targetW > it.OwnBox.Width) it.OwnBox.Width = targetW;
                            it.W = targetW;
                        }
                        ShiftItemX(it, targetX - it.X);
                    }
                    colX += fl.Cross + crossGap + betweenX;
                }
            }
            _y = Math.Max(_y, maxBottom);
        }
    }
}
