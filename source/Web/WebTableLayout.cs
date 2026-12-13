#nullable disable
using System;
using System.Collections.Generic;
using System.Text;

namespace ZonderqOS.Web
{
    /// <summary>Horizontal text alignment within a table cell or caption.</summary>
    public enum WebTableAlign : byte
    {
        Left = 0,
        Center = 1,
        Right = 2
    }

    /// <summary>Vertical alignment within a table cell.</summary>
    public enum WebTableVAlign : byte
    {
        Top = 0,
        Middle = 1,
        Bottom = 2
    }

    /// <summary>Table row group section kind in visual rendering order.</summary>
    public enum WebTableSectionKind : byte
    {
        Thead = 0,
        Tbody = 1,
        Tfoot = 2
    }

    /// <summary>Integer rectangle in layout coordinates.</summary>
    public struct WebTableRect
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;

        public WebTableRect(int x, int y, int width, int height)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }

        public int Right => X + Width;
        public int Bottom => Y + Height;
        public bool IsEmpty => Width <= 0 || Height <= 0;
    }

    /// <summary>Resolved layout specification for a single HTML table cell (&lt;td&gt; or &lt;th&gt;).</summary>
    public sealed class WebTableCellSpec
    {
        public HtmlNode Node;
        public int Row;
        public int Col;
        public int RowSpan = 1;
        public int ColSpan = 1;
        public bool IsHeader;
        public WebTableAlign Align = WebTableAlign.Left;
        public WebTableVAlign VAlign = WebTableVAlign.Middle;
        public int MinWidth;
        public int PreferredWidth;
        public uint BgColor;
        public uint BorderColor;
        public uint TextColor;
        public WebFont Font = WebFont.Body;

        // Extended table layout metadata.
        public WebTableSectionKind Section = WebTableSectionKind.Tbody;
        public int ExplicitWidth = -1;
        public float PercentWidth;
        public int ExplicitHeight = -1;
        public int BorderWidth = -1;   // -1 = inherit table border width
        public int PadX = -1;          // -1 = inherit table/call cellPadX
        public int PadY = -1;          // -1 = inherit table/call cellPadY
        public bool NoWrap;
        public bool Pre;
        public string Text;            // optional fallback text when Node is null
        public int MeasuredContentHeight;
        public int RequiredHeight;
    }

    /// <summary>Resolved metadata for a single table row (&lt;tr&gt;).</summary>
    public sealed class WebTableRowSpec
    {
        public HtmlNode Node;
        public int Row;
        public WebTableSectionKind Section = WebTableSectionKind.Tbody;
        public uint BgColor;
        public uint BorderColor;
        public uint TextColor;
        public int ExplicitHeight = -1;
        public bool HasAlign;
        public WebTableAlign Align;
        public bool HasVAlign;
        public WebTableVAlign VAlign;
    }

    /// <summary>Optional column metadata collected from &lt;colgroup&gt;/&lt;col&gt; elements.</summary>
    public sealed class WebTableColSpec
    {
        public HtmlNode Node;
        public int Col;
        public int ExplicitWidth = -1;
        public float PercentWidth;
        public uint BgColor;
        public bool HasAlign;
        public WebTableAlign Align;
    }

    /// <summary>
    /// 2D table structure collected in visual order (caption, thead -> tbody -> tfoot) with
    /// non-overlapping colspan/rowspan occupancy resolution.
    /// </summary>
    public sealed class WebTableModel
    {
        public HtmlNode TableNode;
        public HtmlNode CaptionNode;
        public string CaptionText;
        public bool CaptionBottom;
        public WebTableAlign CaptionAlign = WebTableAlign.Center;
        public WebFont CaptionFont = WebFont.Body;
        public uint CaptionColor;

        public readonly List<WebTableCellSpec> Cells = new List<WebTableCellSpec>();
        public readonly List<WebTableRowSpec> Rows = new List<WebTableRowSpec>();
        public readonly List<WebTableColSpec> Columns = new List<WebTableColSpec>();

        public int RowCount;
        public int ColCount;
        public int TableWidth = -1;
        public float TableWidthPercent;
        public int BorderWidth;
        public uint BorderColor;
        public uint BgColor;
        public uint TextColor;
        public int BorderSpacing;
        public bool BorderCollapse;
        public int CellPaddingX = WebTableLayoutHelper.DefaultCellPadX;
        public int CellPaddingY = WebTableLayoutHelper.DefaultCellPadY;
        public WebTableAlign TableAlign = WebTableAlign.Left;

        // 2D occupancy grid: each entry stores the index in Cells, or -1 if unoccupied.
        private readonly List<int[]> _grid = new List<int[]>();

        /// <summary>Builds a 2D table model from an HTML &lt;table&gt; node.</summary>
        public static WebTableModel FromNode(HtmlNode tableNode, IWebTextMeasurer measurer = null)
            => WebTableLayoutHelper.BuildModel(tableNode, measurer);

        /// <summary>Returns the cell occupying grid slot (row, col), or null if empty.</summary>
        public WebTableCellSpec GetCellAt(int row, int col)
        {
            int idx = GetCellIndexAt(row, col);
            return idx >= 0 && idx < Cells.Count ? Cells[idx] : null;
        }

        /// <summary>Returns the index in <see cref="Cells"/> occupying (row, col), or -1 if unoccupied.</summary>
        public int GetCellIndexAt(int row, int col)
        {
            if (row < 0 || col < 0 || row >= _grid.Count)
                return -1;
            int[] r = _grid[row];
            return col < r.Length ? r[col] : -1;
        }

        /// <summary>True when grid slot (row, col) is occupied by any cell.</summary>
        public bool IsOccupied(int row, int col) => GetCellIndexAt(row, col) >= 0;

        /// <summary>Checks whether the rectangle [row..row+rowSpan) x [col..col+colSpan) is free.</summary>
        internal bool Fits(int row, int col, int rowSpan, int colSpan)
        {
            if (row < 0 || col < 0 || rowSpan <= 0 || colSpan <= 0)
                return false;
            int rEnd = row + rowSpan;
            int cEnd = col + colSpan;
            for (int r = row; r < rEnd; r++)
            {
                if (r >= _grid.Count)
                    continue;
                int[] arr = _grid[r];
                int limit = Math.Min(cEnd, arr.Length);
                for (int c = col; c < limit; c++)
                {
                    if (arr[c] >= 0)
                        return false;
                }
            }
            return true;
        }

        /// <summary>Marks cellIndex across [row..row+rowSpan) x [col..col+colSpan) in the occupancy grid.</summary>
        internal void MarkOccupancy(int row, int col, int rowSpan, int colSpan, int cellIndex)
        {
            int rEnd = row + rowSpan;
            int cEnd = col + colSpan;
            EnsureGridSize(rEnd, cEnd);
            for (int r = row; r < rEnd; r++)
            {
                int[] arr = _grid[r];
                for (int c = col; c < cEnd; c++)
                    arr[c] = cellIndex;
            }
            if (rEnd > RowCount) RowCount = rEnd;
            if (cEnd > ColCount) ColCount = cEnd;
        }

        /// <summary>Adds a cell to the model and places it into the occupancy grid without overlap.</summary>
        public void AddCell(WebTableCellSpec cell)
        {
            if (cell == null) return;
            cell.Row = Math.Max(0, cell.Row);
            cell.Col = Math.Max(0, cell.Col);
            cell.RowSpan = Math.Max(1, Math.Min(WebTableLayoutHelper.MaxSpan, cell.RowSpan));
            cell.ColSpan = Math.Max(1, Math.Min(WebTableLayoutHelper.MaxSpan, cell.ColSpan));

            int c = cell.Col;
            while (!Fits(cell.Row, c, cell.RowSpan, cell.ColSpan) && c < WebTableLayoutHelper.MaxTableCols)
                c++;
            cell.Col = c;
            int idx = Cells.Count;
            Cells.Add(cell);
            MarkOccupancy(cell.Row, cell.Col, cell.RowSpan, cell.ColSpan, idx);
        }

        /// <summary>
        /// Synchronizes <see cref="RowCount"/>, <see cref="ColCount"/>, and the internal 2D occupancy grid
        /// from <see cref="Cells"/> (useful when cells are populated manually).
        /// </summary>
        public void ResolveGrid()
        {
            _grid.Clear();
            int maxR = Rows.Count;
            int maxC = 0;
            for (int i = 0; i < Cells.Count; i++)
            {
                WebTableCellSpec cell = Cells[i];
                if (cell == null) continue;
                cell.Row = Math.Max(0, cell.Row);
                cell.Col = Math.Max(0, cell.Col);
                cell.RowSpan = Math.Max(1, Math.Min(WebTableLayoutHelper.MaxSpan, cell.RowSpan));
                cell.ColSpan = Math.Max(1, Math.Min(WebTableLayoutHelper.MaxSpan, cell.ColSpan));
                int c = cell.Col;
                while (!Fits(cell.Row, c, cell.RowSpan, cell.ColSpan) && c < WebTableLayoutHelper.MaxTableCols)
                    c++;
                cell.Col = c;
                MarkOccupancy(cell.Row, cell.Col, cell.RowSpan, cell.ColSpan, i);
                if (cell.Row + cell.RowSpan > maxR) maxR = cell.Row + cell.RowSpan;
                if (cell.Col + cell.ColSpan > maxC) maxC = cell.Col + cell.ColSpan;
            }
            RowCount = Math.Max(RowCount, maxR);
            ColCount = Math.Max(ColCount, maxC);
            if (RowCount > 0 && ColCount > 0)
                EnsureGridSize(RowCount, ColCount);
        }

        internal void EnsureGridSize(int rows, int cols)
        {
            while (_grid.Count < rows)
                _grid.Add(cols > 0 ? CreateEmptyRow(cols) : Array.Empty<int>());
            for (int r = 0; r < _grid.Count; r++)
            {
                if (_grid[r].Length < cols)
                {
                    int oldLen = _grid[r].Length;
                    int[] grown = new int[cols];
                    Array.Copy(_grid[r], grown, oldLen);
                    for (int c = oldLen; c < cols; c++) grown[c] = -1;
                    _grid[r] = grown;
                }
            }
        }

        private static int[] CreateEmptyRow(int cols)
        {
            int[] arr = new int[cols];
            for (int i = 0; i < cols; i++) arr[i] = -1;
            return arr;
        }
    }

    /// <summary>
    /// True 2D HTML table layout engine: builds section-ordered table models with colspan/rowspan
    /// occupancy grids, distributes column widths and row heights, resolves exact cell and border
    /// geometry (separated and collapsed), and emits WebBox/WebLine primitives.
    /// </summary>
    public static class WebTableLayoutHelper
    {
        public const int DefaultCellPadX = 6;
        public const int DefaultCellPadY = 4;
        public const uint DefaultBorderArgb = 0xFF888888;
        public const int MaxTableCols = 512;
        public const int MaxTableRows = 4096;
        public const int MaxSpan = 256;
        private const int MaxNestedTableDepth = 6;

        private sealed class FallbackMeasurer : IWebTextMeasurer
        {
            public static readonly FallbackMeasurer Instance = new FallbackMeasurer();
            private static readonly int[] CharW = { 6, 7, 9, 12 };
            private static readonly int[] LineH = { 13, 16, 20, 26 };
            public int Width(string text, WebFont font) => string.IsNullOrEmpty(text) ? 0 : text.Length * CharW[(int)font];
            public int LineHeight(WebFont font) => LineH[(int)font];
        }

        private struct RawRow
        {
            public HtmlNode RowNode;
            public HtmlNode SectionNode;
            public WebTableSectionKind Section;
            public int GroupId;
            public List<HtmlNode> DirectCells;
        }

        private struct StyleProps
        {
            public bool HasBg;
            public uint BgColor;
            public bool HasColor;
            public uint TextColor;
            public bool HasBorderWidth;
            public int BorderWidth;
            public bool HasBorderColor;
            public uint BorderColor;
            public bool HasBorderCollapse;
            public bool BorderCollapse;
            public bool HasBorderSpacing;
            public int BorderSpacing;
            public bool HasPadX;
            public int PadX;
            public bool HasPadY;
            public int PadY;
            public bool HasWidth;
            public int WidthPx;
            public float WidthPercent;
            public bool HasHeight;
            public int HeightPx;
            public bool HasAlign;
            public WebTableAlign Align;
            public bool HasVAlign;
            public WebTableVAlign VAlign;
            public bool HasFont;
            public WebFont Font;
            public bool HasBold;
            public bool Bold;
            public bool HasNoWrap;
            public bool NoWrap;
            public bool HasPre;
            public bool Pre;
            public bool HasCaptionBottom;
            public bool CaptionBottom;
            public bool Hidden;
        }

        private struct BorderEdge
        {
            public int Width;
            public uint Color;
            public bool IsCellEdge;
        }

        private struct CellInlineState
        {
            public WebFont Font;
            public WebTextKind Kind;
            public uint Color;
            public uint Background;
            public bool OwnBg;
            public int LinkIndex;
            public bool Pre;
            public bool NoWrap;
        }

        // ---- 1. Table model construction --------------------------------------

        /// <summary>
        /// Collects caption, thead, tbody (including direct tr), and tfoot rows in proper visual
        /// order and resolves colspan/rowspan onto a 2D non-overlapping occupancy grid.
        /// </summary>
        public static WebTableModel BuildModel(HtmlNode tableNode, IWebTextMeasurer measurer = null)
        {
            var model = new WebTableModel { TableNode = tableNode };
            if (tableNode == null)
                return model;

            IWebTextMeasurer m = measurer ?? FallbackMeasurer.Instance;
            StyleProps tableStyle = ParseNodeStyle(tableNode, 16, 16f);

            model.BgColor = tableStyle.HasBg ? tableStyle.BgColor : 0;
            model.TextColor = tableStyle.HasColor ? tableStyle.TextColor : 0;
            model.BorderCollapse = tableStyle.HasBorderCollapse && tableStyle.BorderCollapse;
            model.BorderSpacing = model.BorderCollapse ? 0 : (tableStyle.HasBorderSpacing ? Math.Max(0, tableStyle.BorderSpacing) : 0);
            model.BorderWidth = tableStyle.HasBorderWidth ? Math.Max(0, tableStyle.BorderWidth) : 0;
            model.BorderColor = tableStyle.HasBorderColor ? tableStyle.BorderColor : (model.BorderWidth > 0 ? DefaultBorderArgb : 0);
            if (tableStyle.HasPadX) model.CellPaddingX = Math.Max(0, tableStyle.PadX);
            if (tableStyle.HasPadY) model.CellPaddingY = Math.Max(0, tableStyle.PadY);
            if (tableStyle.HasWidth)
            {
                if (tableStyle.WidthPercent > 0f) model.TableWidthPercent = tableStyle.WidthPercent;
                else if (tableStyle.WidthPx > 0) model.TableWidth = tableStyle.WidthPx;
            }
            if (tableStyle.HasAlign) model.TableAlign = tableStyle.Align;

            // Default border spacing when table has border="N" without explicit cellspacing=0.
            if (!model.BorderCollapse && !tableStyle.HasBorderSpacing && model.BorderWidth > 0 && tableNode.GetAttribute("cellspacing") == null)
                model.BorderSpacing = 2;

            var theadRows = new List<RawRow>(4);
            var tbodyRows = new List<RawRow>(16);
            var tfootRows = new List<RawRow>(4);
            int nextGroupId = 1;
            int directBodyGroupId = 0;
            List<HtmlNode> strayDirectCells = null;

            CollectTableChildren(tableNode, model, theadRows, tbodyRows, tfootRows, ref nextGroupId, ref directBodyGroupId, ref strayDirectCells);
            FlushStrayDirectCells(ref strayDirectCells, tbodyRows, ref nextGroupId, ref directBodyGroupId);

            // Compute visual row order: thead -> tbody -> tfoot.
            int totalRows = theadRows.Count + tbodyRows.Count + tfootRows.Count;
            if (totalRows > MaxTableRows)
                totalRows = MaxTableRows;

            var ordered = new List<RawRow>(totalRows);
            AppendRawRows(ordered, theadRows, MaxTableRows);
            AppendRawRows(ordered, tbodyRows, MaxTableRows);
            AppendRawRows(ordered, tfootRows, MaxTableRows);

            if (ordered.Count == 0)
                return model;

            model.RowCount = ordered.Count;
            model.EnsureGridSize(ordered.Count, 1);

            // Precompute exclusive group end row for each groupId so rowspan cannot cross section boundaries.
            var groupEnd = new Dictionary<int, int>();
            for (int r = 0; r < ordered.Count; r++)
                groupEnd[ordered[r].GroupId] = r + 1;

            var scratchSb = new StringBuilder(128);
            var cellFontBase = tableStyle.HasFont ? tableStyle.Font : WebFont.Body;

            for (int r = 0; r < ordered.Count; r++)
            {
                RawRow rr = ordered[r];
                StyleProps secStyle = rr.SectionNode != null ? ParseNodeStyle(rr.SectionNode, 16, 16f) : default(StyleProps);
                StyleProps trStyle = rr.RowNode != null ? ParseNodeStyle(rr.RowNode, 16, 16f) : default(StyleProps);

                uint rowBg = trStyle.HasBg ? trStyle.BgColor : (secStyle.HasBg ? secStyle.BgColor : 0);
                uint rowBorderColor = trStyle.HasBorderColor ? trStyle.BorderColor : (secStyle.HasBorderColor ? secStyle.BorderColor : 0);
                uint rowTextColor = trStyle.HasColor ? trStyle.TextColor : (secStyle.HasColor ? secStyle.TextColor : model.TextColor);

                var rowSpec = new WebTableRowSpec
                {
                    Node = rr.RowNode,
                    Row = r,
                    Section = rr.Section,
                    BgColor = rowBg,
                    BorderColor = rowBorderColor,
                    TextColor = rowTextColor,
                    ExplicitHeight = trStyle.HasHeight ? trStyle.HeightPx : -1,
                    HasAlign = trStyle.HasAlign || secStyle.HasAlign,
                    Align = trStyle.HasAlign ? trStyle.Align : secStyle.Align,
                    HasVAlign = trStyle.HasVAlign || secStyle.HasVAlign,
                    VAlign = trStyle.HasVAlign ? trStyle.VAlign : secStyle.VAlign
                };
                model.Rows.Add(rowSpec);

                int gEnd = groupEnd[rr.GroupId];
                int curCol = 0;

                if (rr.DirectCells != null)
                {
                    for (int i = 0; i < rr.DirectCells.Count; i++)
                        AddHtmlCell(model, rr.DirectCells[i], r, gEnd, ref curCol, rr.Section, rowSpec, tableStyle, m, scratchSb, cellFontBase);
                }
                else if (rr.RowNode != null && rr.RowNode.Children != null)
                {
                    List<HtmlNode> children = rr.RowNode.Children;
                    for (int i = 0; i < children.Count; i++)
                    {
                        HtmlNode c = children[i];
                        if (c.IsText || (c.Tag != "td" && c.Tag != "th"))
                            continue;
                        if (IsHiddenNode(c))
                            continue;
                        AddHtmlCell(model, c, r, gEnd, ref curCol, rr.Section, rowSpec, tableStyle, m, scratchSb, cellFontBase);
                    }
                }
            }

            if (model.ColCount > 0)
                model.EnsureGridSize(model.RowCount, model.ColCount);

            // Apply <col> defaults to cells that didn't specify their own alignment/width/background.
            ApplyColumnSpecs(model);
            return model;
        }

        private static void CollectTableChildren(
            HtmlNode container,
            WebTableModel model,
            List<RawRow> theadRows,
            List<RawRow> tbodyRows,
            List<RawRow> tfootRows,
            ref int nextGroupId,
            ref int directBodyGroupId,
            ref List<HtmlNode> strayDirectCells)
        {
            if (container.Children == null) return;
            for (int i = 0; i < container.Children.Count; i++)
            {
                HtmlNode child = container.Children[i];
                if (child.IsText || IsHiddenNode(child))
                    continue;
                string tag = child.Tag;
                if (tag == "caption")
                {
                    if (model.CaptionNode == null)
                    {
                        model.CaptionNode = child;
                        model.CaptionText = child.InnerText();
                        StyleProps capStyle = ParseNodeStyle(child, 16, 16f);
                        model.CaptionBottom = capStyle.HasCaptionBottom && capStyle.CaptionBottom;
                        model.CaptionAlign = capStyle.HasAlign ? capStyle.Align : WebTableAlign.Center;
                        model.CaptionFont = capStyle.HasFont ? capStyle.Font : WebFont.Body;
                        model.CaptionColor = capStyle.HasColor ? capStyle.TextColor : model.TextColor;
                    }
                }
                else if (tag == "colgroup" || tag == "col")
                {
                    CollectColumns(child, model);
                }
                else if (tag == "thead")
                {
                    FlushStrayDirectCells(ref strayDirectCells, tbodyRows, ref nextGroupId, ref directBodyGroupId);
                    CollectSectionRows(child, WebTableSectionKind.Thead, theadRows, ref nextGroupId);
                }
                else if (tag == "tbody")
                {
                    FlushStrayDirectCells(ref strayDirectCells, tbodyRows, ref nextGroupId, ref directBodyGroupId);
                    directBodyGroupId = 0;
                    CollectSectionRows(child, WebTableSectionKind.Tbody, tbodyRows, ref nextGroupId);
                }
                else if (tag == "tfoot")
                {
                    FlushStrayDirectCells(ref strayDirectCells, tbodyRows, ref nextGroupId, ref directBodyGroupId);
                    CollectSectionRows(child, WebTableSectionKind.Tfoot, tfootRows, ref nextGroupId);
                }
                else if (tag == "tr")
                {
                    FlushStrayDirectCells(ref strayDirectCells, tbodyRows, ref nextGroupId, ref directBodyGroupId);
                    if (directBodyGroupId == 0)
                        directBodyGroupId = nextGroupId++;
                    tbodyRows.Add(new RawRow { RowNode = child, SectionNode = null, Section = WebTableSectionKind.Tbody, GroupId = directBodyGroupId });
                }
                else if (tag == "td" || tag == "th")
                {
                    strayDirectCells ??= new List<HtmlNode>(4);
                    strayDirectCells.Add(child);
                }
                else if (tag == "form")
                {
                    // Forgiving HTML sometimes wraps rows in <form>. Never descend into nested <table>.
                    CollectTableChildren(child, model, theadRows, tbodyRows, tfootRows, ref nextGroupId, ref directBodyGroupId, ref strayDirectCells);
                }
            }
        }

        private static void FlushStrayDirectCells(ref List<HtmlNode> stray, List<RawRow> tbodyRows, ref int nextGroupId, ref int directBodyGroupId)
        {
            if (stray == null || stray.Count == 0)
                return;
            if (directBodyGroupId == 0)
                directBodyGroupId = nextGroupId++;
            tbodyRows.Add(new RawRow { RowNode = null, SectionNode = null, Section = WebTableSectionKind.Tbody, GroupId = directBodyGroupId, DirectCells = stray });
            stray = null;
        }

        private static void CollectSectionRows(HtmlNode sectionNode, WebTableSectionKind kind, List<RawRow> target, ref int nextGroupId)
        {
            if (sectionNode.Children == null) return;
            int groupId = nextGroupId++;
            List<HtmlNode> stray = null;
            for (int i = 0; i < sectionNode.Children.Count; i++)
            {
                HtmlNode c = sectionNode.Children[i];
                if (c.IsText || IsHiddenNode(c)) continue;
                if (c.Tag == "tr")
                {
                    if (stray != null && stray.Count > 0)
                    {
                        target.Add(new RawRow { RowNode = null, SectionNode = sectionNode, Section = kind, GroupId = groupId, DirectCells = stray });
                        stray = null;
                    }
                    target.Add(new RawRow { RowNode = c, SectionNode = sectionNode, Section = kind, GroupId = groupId });
                }
                else if (c.Tag == "td" || c.Tag == "th")
                {
                    stray ??= new List<HtmlNode>(4);
                    stray.Add(c);
                }
                else if (c.Tag == "form" && c.Children != null)
                {
                    for (int j = 0; j < c.Children.Count; j++)
                    {
                        HtmlNode fc = c.Children[j];
                        if (!fc.IsText && fc.Tag == "tr" && !IsHiddenNode(fc))
                            target.Add(new RawRow { RowNode = fc, SectionNode = sectionNode, Section = kind, GroupId = groupId });
                    }
                }
            }
            if (stray != null && stray.Count > 0)
                target.Add(new RawRow { RowNode = null, SectionNode = sectionNode, Section = kind, GroupId = groupId, DirectCells = stray });
        }

        private static void CollectColumns(HtmlNode node, WebTableModel model)
        {
            if (node.Tag == "col")
            {
                int span = ParsePositiveIntAttr(node, "span", 1, MaxSpan);
                StyleProps cs = ParseNodeStyle(node, 16, 16f);
                for (int k = 0; k < span && model.Columns.Count < MaxTableCols; k++)
                {
                    model.Columns.Add(new WebTableColSpec
                    {
                        Node = node,
                        Col = model.Columns.Count,
                        ExplicitWidth = cs.HasWidth && cs.WidthPercent <= 0f ? cs.WidthPx : -1,
                        PercentWidth = cs.HasWidth ? cs.WidthPercent : 0f,
                        BgColor = cs.HasBg ? cs.BgColor : 0,
                        HasAlign = cs.HasAlign,
                        Align = cs.Align
                    });
                }
                return;
            }
            // <colgroup>
            if (node.Children != null)
            {
                bool hasColChild = false;
                for (int i = 0; i < node.Children.Count; i++)
                {
                    HtmlNode c = node.Children[i];
                    if (!c.IsText && c.Tag == "col")
                    {
                        hasColChild = true;
                        CollectColumns(c, model);
                    }
                }
                if (hasColChild) return;
            }
            int cgSpan = ParsePositiveIntAttr(node, "span", 1, MaxSpan);
            StyleProps cgStyle = ParseNodeStyle(node, 16, 16f);
            for (int k = 0; k < cgSpan && model.Columns.Count < MaxTableCols; k++)
            {
                model.Columns.Add(new WebTableColSpec
                {
                    Node = node,
                    Col = model.Columns.Count,
                    ExplicitWidth = cgStyle.HasWidth && cgStyle.WidthPercent <= 0f ? cgStyle.WidthPx : -1,
                    PercentWidth = cgStyle.HasWidth ? cgStyle.WidthPercent : 0f,
                    BgColor = cgStyle.HasBg ? cgStyle.BgColor : 0,
                    HasAlign = cgStyle.HasAlign,
                    Align = cgStyle.Align
                });
            }
        }

        private static void AppendRawRows(List<RawRow> dest, List<RawRow> src, int maxRows)
        {
            for (int i = 0; i < src.Count && dest.Count < maxRows; i++)
                dest.Add(src[i]);
        }

        private static void AddHtmlCell(
            WebTableModel model,
            HtmlNode cellNode,
            int row,
            int groupEndRow,
            ref int curCol,
            WebTableSectionKind section,
            WebTableRowSpec rowSpec,
            StyleProps tableStyle,
            IWebTextMeasurer measurer,
            StringBuilder scratchSb,
            WebFont baseFont)
        {
            if (curCol >= MaxTableCols)
                return;

            int colSpan = ParsePositiveIntAttr(cellNode, "colspan", 1, MaxSpan);
            int rawRowSpan = ParseRowSpanAttr(cellNode);
            int maxRowsLeft = Math.Max(1, groupEndRow - row);
            int rowSpan = rawRowSpan == 0 ? maxRowsLeft : Math.Min(maxRowsLeft, rawRowSpan);

            // Advance curCol to the first column where the entire [row..row+rowSpan) x [curCol..curCol+colSpan) fits without overlap.
            while (curCol < MaxTableCols && !model.Fits(row, curCol, rowSpan, colSpan))
                curCol++;
            if (curCol >= MaxTableCols)
                return;
            if (curCol + colSpan > MaxTableCols)
                colSpan = Math.Max(1, MaxTableCols - curCol);

            bool isHeader = cellNode.Tag == "th";
            StyleProps cs = ParseNodeStyle(cellNode, 16, 16f);

            WebTableAlign align = isHeader ? WebTableAlign.Center : WebTableAlign.Left;
            if (cs.HasAlign) align = cs.Align;
            else if (rowSpec.HasAlign) align = rowSpec.Align;
            else if (tableStyle.HasAlign) align = tableStyle.Align;

            WebTableVAlign valign = WebTableVAlign.Middle;
            if (cs.HasVAlign) valign = cs.VAlign;
            else if (rowSpec.HasVAlign) valign = rowSpec.VAlign;

            WebFont font = cs.HasFont ? cs.Font : baseFont;
            uint bgColor = cs.HasBg ? cs.BgColor : 0;
            uint borderColor = cs.HasBorderColor ? cs.BorderColor : (rowSpec.BorderColor != 0 ? rowSpec.BorderColor : model.BorderColor);
            uint textColor = cs.HasColor ? cs.TextColor : rowSpec.TextColor;

            int padX = cs.HasPadX ? Math.Max(0, cs.PadX) : model.CellPaddingX;
            int padY = cs.HasPadY ? Math.Max(0, cs.PadY) : model.CellPaddingY;
            int borderW = cs.HasBorderWidth ? Math.Max(0, cs.BorderWidth) : -1;

            var cell = new WebTableCellSpec
            {
                Node = cellNode,
                Row = row,
                Col = curCol,
                RowSpan = rowSpan,
                ColSpan = colSpan,
                IsHeader = isHeader,
                Align = align,
                VAlign = valign,
                BgColor = bgColor,
                BorderColor = borderColor,
                TextColor = textColor,
                Font = font,
                Section = section,
                ExplicitWidth = cs.HasWidth && cs.WidthPercent <= 0f ? cs.WidthPx : -1,
                PercentWidth = cs.HasWidth ? cs.WidthPercent : 0f,
                ExplicitHeight = cs.HasHeight ? cs.HeightPx : -1,
                BorderWidth = borderW,
                PadX = cs.HasPadX ? padX : -1,
                PadY = cs.HasPadY ? padY : -1,
                NoWrap = cs.HasNoWrap && cs.NoWrap,
                Pre = cs.HasPre && cs.Pre
            };

            MeasureCellIntrinsicWidthsCore(cell, measurer, padX, scratchSb, out int minW, out int prefW);
            cell.MinWidth = minW;
            cell.PreferredWidth = prefW;

            int cellIdx = model.Cells.Count;
            model.Cells.Add(cell);
            model.MarkOccupancy(row, curCol, rowSpan, colSpan, cellIdx);
            curCol += colSpan;
        }

        private static void ApplyColumnSpecs(WebTableModel model)
        {
            if (model.Columns.Count == 0)
                return;
            for (int i = 0; i < model.Cells.Count; i++)
            {
                WebTableCellSpec cell = model.Cells[i];
                if (cell.Col < 0 || cell.Col >= model.Columns.Count)
                    continue;
                WebTableColSpec col = model.Columns[cell.Col];
                if (cell.ColSpan == 1)
                {
                    if (cell.ExplicitWidth < 0 && col.ExplicitWidth > 0)
                    {
                        cell.ExplicitWidth = col.ExplicitWidth;
                        cell.PreferredWidth = Math.Max(cell.MinWidth, col.ExplicitWidth);
                    }
                    if (cell.PercentWidth <= 0f && col.PercentWidth > 0f)
                        cell.PercentWidth = col.PercentWidth;
                }
                if (cell.BgColor == 0 && col.BgColor != 0)
                    cell.BgColor = col.BgColor;
                if (col.HasAlign && cell.Node != null && cell.Node.GetAttribute("align") == null)
                {
                    // Apply <col align> only when neither cell nor row set align explicitly.
                    WebTableRowSpec rs = cell.Row < model.Rows.Count ? model.Rows[cell.Row] : null;
                    if (!cell.IsHeader && (rs == null || !rs.HasAlign))
                        cell.Align = col.Align;
                }
            }
        }

        // ---- 2. Column width computation ---------------------------------------

        /// <summary>
        /// Distributes column widths fairly between min-width and preferred-width, respecting
        /// explicit table width, percentage columns, and colspan cells spanning across columns.
        /// </summary>
        public static int[] ComputeColumnWidths(WebTableModel model, int availableWidth, int borderSpacing, bool borderCollapse)
        {
            if (model == null)
                return Array.Empty<int>();
            if (model.ColCount == 0 && model.Cells.Count > 0)
                model.ResolveGrid();
            int n = model.ColCount;
            if (n <= 0)
                return Array.Empty<int>();

            int effSpacing = borderCollapse ? 0 : Math.Max(0, borderSpacing);
            int[] colMin = new int[n];
            int[] colPref = new int[n];
            int[] colExplicit = new int[n];
            float[] colPct = new float[n];
            for (int c = 0; c < n; c++) colExplicit[c] = -1;

            // Incorporate <col> specifications if present.
            for (int c = 0; c < model.Columns.Count && c < n; c++)
            {
                WebTableColSpec cs = model.Columns[c];
                if (cs.ExplicitWidth > 0)
                {
                    colExplicit[c] = Math.Max(colExplicit[c], cs.ExplicitWidth);
                    colPref[c] = Math.Max(colPref[c], cs.ExplicitWidth);
                }
                if (cs.PercentWidth > 0f)
                    colPct[c] = Math.Max(colPct[c], cs.PercentWidth);
            }

            // Pass 1: single-column cells (ColSpan == 1).
            int maxSpan = 1;
            for (int i = 0; i < model.Cells.Count; i++)
            {
                WebTableCellSpec cell = model.Cells[i];
                if (cell == null) continue;
                int c = cell.Col;
                if (c < 0 || c >= n) continue;
                int span = Math.Max(1, Math.Min(n - c, cell.ColSpan));
                if (span > 1)
                {
                    if (span > maxSpan) maxSpan = span;
                    continue;
                }
                int minW = Math.Max(0, cell.MinWidth);
                int prefW = Math.Max(minW, cell.PreferredWidth);
                if (cell.ExplicitWidth > 0)
                {
                    prefW = Math.Max(minW, cell.ExplicitWidth);
                    colExplicit[c] = Math.Max(colExplicit[c], cell.ExplicitWidth);
                }
                if (cell.PercentWidth > 0f)
                    colPct[c] = Math.Max(colPct[c], cell.PercentWidth);

                if (minW > colMin[c]) colMin[c] = minW;
                if (prefW > colPref[c]) colPref[c] = prefW;
            }

            // Pass 2: multi-column cells sorted by ascending span length so tighter spans settle first.
            if (maxSpan > 1)
            {
                for (int targetSpan = 2; targetSpan <= maxSpan; targetSpan++)
                {
                    for (int i = 0; i < model.Cells.Count; i++)
                    {
                        WebTableCellSpec cell = model.Cells[i];
                        if (cell == null) continue;
                        int c0 = cell.Col;
                        if (c0 < 0 || c0 >= n) continue;
                        int span = Math.Max(1, Math.Min(n - c0, cell.ColSpan));
                        if (span != targetSpan) continue;

                        int cEnd = c0 + span;
                        int spanGap = (span - 1) * effSpacing;
                        int needMin = Math.Max(0, cell.MinWidth);
                        int needPref = Math.Max(needMin, cell.PreferredWidth);
                        if (cell.ExplicitWidth > 0)
                            needPref = Math.Max(needMin, cell.ExplicitWidth);

                        // 2a. Satisfy spanned MinWidth across [c0..cEnd).
                        long curMinSum = spanGap;
                        for (int c = c0; c < cEnd; c++) curMinSum += colMin[c];
                        if (needMin > curMinSum)
                        {
                            int deficit = (int)Math.Min(int.MaxValue, needMin - curMinSum);
                            DistributeMinSpanDeficit(colMin, colPref, c0, cEnd, deficit);
                        }

                        // Ensure colPref >= colMin everywhere before preferred check.
                        for (int c = c0; c < cEnd; c++)
                            if (colPref[c] < colMin[c]) colPref[c] = colMin[c];

                        // 2b. Satisfy spanned PreferredWidth across [c0..cEnd).
                        long curPrefSum = spanGap;
                        for (int c = c0; c < cEnd; c++) curPrefSum += colPref[c];
                        if (needPref > curPrefSum)
                        {
                            int deficit = (int)Math.Min(int.MaxValue, needPref - curPrefSum);
                            DistributePrefSpanDeficit(colPref, colExplicit, c0, cEnd, deficit);
                        }
                    }
                }
            }

            for (int c = 0; c < n; c++)
                if (colPref[c] < colMin[c]) colPref[c] = colMin[c];

            long sumMin = 0;
            long sumPref = 0;
            float sumPct = 0f;
            for (int c = 0; c < n; c++)
            {
                sumMin += colMin[c];
                sumPref += colPref[c];
                if (colPct[c] > 0f) sumPct += colPct[c];
            }

            long outerSpacing = (long)(n + 1) * effSpacing;
            long availForCols = Math.Max(0L, availableWidth - outerSpacing);

            // Determine target width across all columns (respecting TableWidth, TableWidthPercent, or auto shrink-to-fit).
            long targetColsWidth;
            if (model.TableWidthPercent > 0f)
            {
                float pct = Math.Min(100f, model.TableWidthPercent);
                long wPx = (long)Math.Round(availableWidth * (pct / 100.0));
                targetColsWidth = Math.Max(0L, wPx - outerSpacing);
            }
            else if (model.TableWidth > 0)
            {
                long cappedTable = availableWidth > 0 ? Math.Min(availableWidth, model.TableWidth) : model.TableWidth;
                targetColsWidth = Math.Max(0L, cappedTable - outerSpacing);
            }
            else if (sumPct > 0f)
            {
                targetColsWidth = availForCols;
            }
            else
            {
                targetColsWidth = Math.Min(availForCols, sumPref);
            }

            if (targetColsWidth < sumMin)
                targetColsWidth = sumMin;

            int[] widths = new int[n];

            // Handle percentage-width columns if any.
            if (sumPct > 0f && targetColsWidth > sumMin)
            {
                float pctScale = sumPct > 100f ? 100f / sumPct : 1f;
                bool[] isPct = new bool[n];
                long pctMinSum = 0;
                long nonPctMinSum = 0;
                long nonPctPrefSum = 0;
                int nonPctCount = 0;

                for (int c = 0; c < n; c++)
                {
                    if (colPct[c] > 0f)
                    {
                        isPct[c] = true;
                        int want = (int)Math.Round(targetColsWidth * (colPct[c] * pctScale / 100.0));
                        widths[c] = Math.Max(colMin[c], want);
                        pctMinSum += widths[c];
                    }
                    else
                    {
                        nonPctCount++;
                        nonPctMinSum += colMin[c];
                        nonPctPrefSum += colPref[c];
                    }
                }

                // Cap pct columns above colMin if pct requests + non-pct minimums exceed targetColsWidth.
                long maxForPct = targetColsWidth - nonPctMinSum;
                if (pctMinSum > maxForPct)
                {
                    long pctFloor = 0;
                    for (int c = 0; c < n; c++) if (isPct[c]) pctFloor += colMin[c];
                    long pctAvail = Math.Max(pctFloor, maxForPct);
                    long pctSlack = pctMinSum - pctFloor;
                    long pctFree = pctAvail - pctFloor;
                    if (pctSlack > 0 && pctFree >= 0)
                    {
                        int[] pctWeights = new int[n];
                        for (int c = 0; c < n; c++)
                            pctWeights[c] = isPct[c] ? Math.Max(0, widths[c] - colMin[c]) : 0;
                        for (int c = 0; c < n; c++)
                            if (isPct[c]) widths[c] = colMin[c];
                        DistributeIntegerProportional(widths, pctWeights, n, (int)pctFree);
                    }
                }

                long usedByPct = 0;
                for (int c = 0; c < n; c++) if (isPct[c]) usedByPct += widths[c];

                if (nonPctCount > 0)
                {
                    long rem = Math.Max(nonPctMinSum, targetColsWidth - usedByPct);
                    DistributeBetweenMinAndPref(widths, colMin, colPref, colExplicit, isPct, n, rem, nonPctMinSum, nonPctPrefSum);
                }
                else
                {
                    long extra = targetColsWidth - usedByPct;
                    if (extra > 0)
                    {
                        int[] weights = new int[n];
                        for (int c = 0; c < n; c++) weights[c] = Math.Max(1, (int)Math.Round(colPct[c] * 100f));
                        DistributeIntegerProportional(widths, weights, n, (int)extra);
                    }
                }
                return widths;
            }

            DistributeBetweenMinAndPref(widths, colMin, colPref, colExplicit, null, n, targetColsWidth, sumMin, sumPref);
            return widths;
        }

        private static void DistributeMinSpanDeficit(int[] colMin, int[] colPref, int c0, int cEnd, int deficit)
        {
            if (deficit <= 0) return;
            int span = cEnd - c0;
            int[] weights = new int[span];
            long totalSlack = 0;
            for (int c = c0; c < cEnd; c++)
            {
                int slack = Math.Max(0, colPref[c] - colMin[c]);
                weights[c - c0] = slack;
                totalSlack += slack;
            }

            if (totalSlack > 0)
            {
                int giveToSlack = (int)Math.Min(deficit, totalSlack);
                DistributeSubsetProportional(colMin, c0, weights, span, giveToSlack);
                deficit -= giveToSlack;
            }

            if (deficit > 0)
            {
                // Remaining deficit distributed equally across spanned columns.
                for (int i = 0; i < span; i++) weights[i] = 1;
                DistributeSubsetProportional(colMin, c0, weights, span, deficit);
            }
        }

        private static void DistributePrefSpanDeficit(int[] colPref, int[] colExplicit, int c0, int cEnd, int deficit)
        {
            if (deficit <= 0) return;
            int span = cEnd - c0;
            int[] weights = new int[span];
            long flexSum = 0;
            long allSum = 0;
            for (int c = c0; c < cEnd; c++)
            {
                int w = colPref[c];
                allSum += w;
                if (colExplicit[c] <= 0) flexSum += Math.Max(1, w);
            }

            if (flexSum > 0)
            {
                for (int c = c0; c < cEnd; c++)
                    weights[c - c0] = colExplicit[c] <= 0 ? Math.Max(1, colPref[c]) : 0;
            }
            else if (allSum > 0)
            {
                for (int c = c0; c < cEnd; c++)
                    weights[c - c0] = Math.Max(1, colPref[c]);
            }
            else
            {
                for (int i = 0; i < span; i++) weights[i] = 1;
            }

            DistributeSubsetProportional(colPref, c0, weights, span, deficit);
        }

        private static void DistributeBetweenMinAndPref(
            int[] widths,
            int[] colMin,
            int[] colPref,
            int[] colExplicit,
            bool[] frozenPct,
            int n,
            long targetWidth,
            long sumMin,
            long sumPref)
        {
            if (targetWidth <= sumMin)
            {
                for (int c = 0; c < n; c++)
                    if (frozenPct == null || !frozenPct[c]) widths[c] = colMin[c];
                return;
            }

            if (targetWidth == sumPref)
            {
                for (int c = 0; c < n; c++)
                    if (frozenPct == null || !frozenPct[c]) widths[c] = colPref[c];
                return;
            }

            int[] weights = new int[n];
            if (targetWidth < sumPref)
            {
                for (int c = 0; c < n; c++)
                {
                    if (frozenPct != null && frozenPct[c]) continue;
                    widths[c] = colMin[c];
                    weights[c] = Math.Max(0, colPref[c] - colMin[c]);
                }
                DistributeIntegerProportional(widths, weights, n, (int)(targetWidth - sumMin));
                return;
            }

            // targetWidth > sumPref: start from preferred widths and distribute extra space.
            bool anyAuto = false;
            for (int c = 0; c < n; c++)
            {
                if (frozenPct != null && frozenPct[c]) continue;
                widths[c] = colPref[c];
                if (colExplicit[c] <= 0) anyAuto = true;
            }

            long sumWeights = 0;
            for (int c = 0; c < n; c++)
            {
                if (frozenPct != null && frozenPct[c]) continue;
                if (anyAuto && colExplicit[c] > 0) continue;
                weights[c] = colPref[c];
                sumWeights += colPref[c];
            }

            if (sumWeights == 0)
            {
                for (int c = 0; c < n; c++)
                {
                    if (frozenPct != null && frozenPct[c]) continue;
                    if (anyAuto && colExplicit[c] > 0) continue;
                    weights[c] = 1;
                    sumWeights++;
                }
            }

            if (sumWeights == 0)
            {
                for (int c = 0; c < n; c++)
                {
                    if (frozenPct != null && frozenPct[c]) continue;
                    weights[c] = Math.Max(1, colPref[c]);
                }
            }

            DistributeIntegerProportional(widths, weights, n, (int)(targetWidth - sumPref));
        }

        private static void DistributeSubsetProportional(int[] target, int offset, int[] weights, int count, int amount)
        {
            if (amount <= 0 || count <= 0) return;
            long weightSum = 0;
            for (int i = 0; i < count; i++)
                if (weights[i] > 0) weightSum += weights[i];

            if (weightSum <= 0)
            {
                int each = amount / count;
                int rem = amount % count;
                for (int i = 0; i < count; i++)
                    target[offset + i] += each + (i < rem ? 1 : 0);
                return;
            }

            long[] rems = new long[count];
            int given = 0;
            for (int i = 0; i < count; i++)
            {
                if (weights[i] <= 0) continue;
                long num = (long)amount * weights[i];
                int add = (int)(num / weightSum);
                target[offset + i] += add;
                given += add;
                rems[i] = num % weightSum;
            }

            int left = amount - given;
            while (left > 0)
            {
                int best = -1;
                long bestRem = -1;
                for (int i = 0; i < count; i++)
                {
                    if (weights[i] > 0 && rems[i] > bestRem)
                    {
                        bestRem = rems[i];
                        best = i;
                    }
                }
                if (best < 0) break;
                target[offset + best]++;
                rems[best] = -1;
                left--;
            }
        }

        private static void DistributeIntegerProportional(int[] target, int[] weights, int count, int amount)
            => DistributeSubsetProportional(target, 0, weights, count, amount);

        /// <summary>Computes starting X coordinate for each column given tableX, column widths, spacing, and border mode.</summary>
        public static int[] ComputeColumnX(int tableX, int[] colWidths, int borderSpacing, bool borderCollapse, int tableBorderWidth = 0)
        {
            if (colWidths == null || colWidths.Length == 0)
                return Array.Empty<int>();
            int n = colWidths.Length;
            int[] colX = new int[n];
            int gap = borderCollapse ? 0 : Math.Max(0, borderSpacing);
            int outerBorder = borderCollapse ? 0 : Math.Max(0, tableBorderWidth);
            int x = tableX + outerBorder + gap;
            for (int c = 0; c < n; c++)
            {
                colX[c] = x;
                x += Math.Max(0, colWidths[c]) + gap;
            }
            return colX;
        }

        // ---- 3. Row height computation -----------------------------------------

        /// <summary>
        /// Computes row heights using a custom cell height callback, cleanly distributing excess
        /// height from rowspan &gt; 1 cells across their spanned rows.
        /// </summary>
        public static int[] ComputeRowHeights(
            WebTableModel model,
            int[] colWidths,
            int cellPadX,
            int cellPadY,
            int borderSpacing,
            Func<WebTableCellSpec, int, int> measureCellHeight)
        {
            if (model == null)
                return Array.Empty<int>();
            if (model.RowCount == 0 && model.Cells.Count > 0)
                model.ResolveGrid();
            int rCount = model.RowCount;
            if (rCount <= 0)
                return Array.Empty<int>();

            int cCount = model.ColCount;
            int gap = model.BorderCollapse ? 0 : Math.Max(0, borderSpacing);
            int[] rowHeights = new int[rCount];
            bool[] rowExplicit = new bool[rCount];

            for (int r = 0; r < model.Rows.Count && r < rCount; r++)
            {
                if (model.Rows[r] != null && model.Rows[r].ExplicitHeight > 0)
                {
                    rowHeights[r] = model.Rows[r].ExplicitHeight;
                    rowExplicit[r] = true;
                }
            }

            // Pass 1: measure every cell and satisfy RowSpan == 1 rows.
            int maxSpan = 1;
            for (int i = 0; i < model.Cells.Count; i++)
            {
                WebTableCellSpec cell = model.Cells[i];
                if (cell == null || cell.Row < 0 || cell.Row >= rCount)
                    continue;

                int cellBoxW = ComputeSpanWidth(cell.Col, cell.ColSpan, colWidths, cCount, gap);
                int padX = cell.PadX >= 0 ? cell.PadX : Math.Max(0, cellPadX);
                int padY = cell.PadY >= 0 ? cell.PadY : Math.Max(0, cellPadY);
                int innerW = Math.Max(1, cellBoxW - 2 * padX);

                int contentH = measureCellHeight != null
                    ? Math.Max(0, measureCellHeight(cell, innerW))
                    : MeasureCellContentHeight(cell, innerW, FallbackMeasurer.Instance);

                int reqH = contentH + 2 * padY;
                if (cell.ExplicitHeight > 0 && cell.ExplicitHeight > reqH)
                    reqH = cell.ExplicitHeight;

                cell.MeasuredContentHeight = contentH;
                cell.RequiredHeight = reqH;

                int span = Math.Max(1, Math.Min(rCount - cell.Row, cell.RowSpan));
                if (span == 1)
                {
                    if (reqH > rowHeights[cell.Row])
                        rowHeights[cell.Row] = reqH;
                }
                else if (span > maxSpan)
                {
                    maxSpan = span;
                }
            }

            // Pass 2: distribute RowSpan > 1 excess heights sorted by ascending span length.
            if (maxSpan > 1)
            {
                for (int targetSpan = 2; targetSpan <= maxSpan; targetSpan++)
                {
                    for (int i = 0; i < model.Cells.Count; i++)
                    {
                        WebTableCellSpec cell = model.Cells[i];
                        if (cell == null || cell.Row < 0 || cell.Row >= rCount)
                            continue;
                        int span = Math.Max(1, Math.Min(rCount - cell.Row, cell.RowSpan));
                        if (span != targetSpan)
                            continue;

                        int r0 = cell.Row;
                        int rEnd = r0 + span;
                        long currentH = (long)(span - 1) * gap;
                        for (int r = r0; r < rEnd; r++)
                            currentH += rowHeights[r];

                        if (cell.RequiredHeight > currentH)
                        {
                            int deficit = (int)Math.Min(int.MaxValue, cell.RequiredHeight - currentH);
                            DistributeRowSpanDeficit(rowHeights, rowExplicit, r0, rEnd, deficit);
                        }
                    }
                }
            }

            return rowHeights;
        }

        /// <summary>Computes row heights using <see cref="IWebTextMeasurer"/> for cell content wrapping.</summary>
        public static int[] ComputeRowHeights(
            WebTableModel model,
            int[] colWidths,
            int cellPadX,
            int cellPadY,
            int borderSpacing,
            IWebTextMeasurer measurer)
        {
            IWebTextMeasurer m = measurer ?? FallbackMeasurer.Instance;
            return ComputeRowHeights(model, colWidths, cellPadX, cellPadY, borderSpacing,
                (cell, innerW) => MeasureCellContentHeight(cell, innerW, m));
        }

        private static void DistributeRowSpanDeficit(int[] rowHeights, bool[] rowExplicit, int r0, int rEnd, int deficit)
        {
            if (deficit <= 0) return;
            int span = rEnd - r0;
            int autoCount = 0;
            for (int r = r0; r < rEnd; r++)
                if (!rowExplicit[r]) autoCount++;

            bool useAutoOnly = autoCount > 0;
            int eligible = useAutoOnly ? autoCount : span;
            int each = deficit / eligible;
            int rem = deficit % eligible;

            // Distribute remainder to trailing eligible rows (matching CSS/browser rowspan distribution).
            int idx = 0;
            int remStart = eligible - rem;
            for (int r = r0; r < rEnd; r++)
            {
                if (useAutoOnly && rowExplicit[r])
                    continue;
                int add = each + (idx >= remStart ? 1 : 0);
                rowHeights[r] += add;
                idx++;
            }
        }

        /// <summary>Computes starting Y coordinate for each row given gridTopY, row heights, spacing, and border mode.</summary>
        public static int[] ComputeRowY(int gridTopY, int[] rowHeights, int borderSpacing, bool borderCollapse, int tableBorderWidth = 0)
        {
            if (rowHeights == null || rowHeights.Length == 0)
                return Array.Empty<int>();
            int rCount = rowHeights.Length;
            int[] rowY = new int[rCount];
            int gap = borderCollapse ? 0 : Math.Max(0, borderSpacing);
            int outerBorder = borderCollapse ? 0 : Math.Max(0, tableBorderWidth);
            int y = gridTopY + outerBorder + gap;
            for (int r = 0; r < rCount; r++)
            {
                rowY[r] = y;
                y += Math.Max(0, rowHeights[r]) + gap;
            }
            return rowY;
        }

        private static int ComputeSpanWidth(int colStart, int colSpan, int[] colWidths, int colCount, int effectiveGap)
        {
            if (colWidths == null || colCount <= 0 || colStart < 0 || colStart >= colCount)
                return 0;
            int cEnd = Math.Min(colCount, colStart + Math.Max(1, colSpan));
            int total = 0;
            for (int c = colStart; c < cEnd; c++)
                total += c < colWidths.Length ? Math.Max(0, colWidths[c]) : 0;
            if (cEnd - colStart > 1)
                total += (cEnd - colStart - 1) * Math.Max(0, effectiveGap);
            return total;
        }

        // ---- 4. Exact geometry resolution --------------------------------------

        /// <summary>Resolves the exact (X, Y, Width, Height) rectangle of a cell across spanned columns and rows.</summary>
        public static WebTableRect GetCellRect(
            WebTableCellSpec cell,
            int[] colX,
            int[] colWidths,
            int[] rowY,
            int[] rowHeights,
            int borderSpacing = 0,
            bool borderCollapse = false)
        {
            if (cell == null || colX == null || colWidths == null || rowY == null || rowHeights == null)
                return default(WebTableRect);
            int n = Math.Min(colX.Length, colWidths.Length);
            int rCount = Math.Min(rowY.Length, rowHeights.Length);
            if (n <= 0 || rCount <= 0 || cell.Col < 0 || cell.Col >= n || cell.Row < 0 || cell.Row >= rCount)
                return default(WebTableRect);

            int cStart = cell.Col;
            int cEnd = Math.Min(n - 1, cStart + Math.Max(1, cell.ColSpan) - 1);
            int rStart = cell.Row;
            int rEnd = Math.Min(rCount - 1, rStart + Math.Max(1, cell.RowSpan) - 1);

            int x = colX[cStart];
            int y = rowY[rStart];

            int wFromPositions = (colX[cEnd] + Math.Max(0, colWidths[cEnd])) - x;
            int hFromPositions = (rowY[rEnd] + Math.Max(0, rowHeights[rEnd])) - y;

            int gap = borderCollapse ? 0 : Math.Max(0, borderSpacing);
            if (wFromPositions <= 0 && cEnd >= cStart)
            {
                wFromPositions = ComputeSpanWidth(cStart, cEnd - cStart + 1, colWidths, n, gap);
            }
            if (hFromPositions <= 0 && rEnd >= rStart)
            {
                int sumH = 0;
                for (int r = rStart; r <= rEnd; r++) sumH += Math.Max(0, rowHeights[r]);
                hFromPositions = sumH + (rEnd - rStart) * gap;
            }

            return new WebTableRect(x, y, Math.Max(0, wFromPositions), Math.Max(0, hFromPositions));
        }

        /// <summary>Computes the outer bounding rectangle of the table grid (excluding caption).</summary>
        public static WebTableRect GetTableGridRect(
            WebTableModel model,
            int tableX,
            int gridTopY,
            int[] colWidths,
            int[] rowHeights,
            int borderSpacing,
            bool borderCollapse)
        {
            if (model == null || colWidths == null || rowHeights == null || colWidths.Length == 0 || rowHeights.Length == 0)
                return new WebTableRect(tableX, gridTopY, 0, 0);

            int n = colWidths.Length;
            int rCount = rowHeights.Length;
            int gap = borderCollapse ? 0 : Math.Max(0, borderSpacing);
            int outerBorder = borderCollapse ? 0 : Math.Max(0, model.BorderWidth);

            int totalW = 2 * outerBorder + (n + 1) * gap;
            for (int c = 0; c < n; c++) totalW += Math.Max(0, colWidths[c]);

            int totalH = 2 * outerBorder + (rCount + 1) * gap;
            for (int r = 0; r < rCount; r++) totalH += Math.Max(0, rowHeights[r]);

            return new WebTableRect(tableX, gridTopY, totalW, totalH);
        }

        // ---- 5. Box, border, and line emission ---------------------------------

        /// <summary>
        /// Full end-to-end table layout: computes column widths, positions, row heights, caption,
        /// backgrounds, collapsed/separated borders, and cell text lines into <paramref name="layout"/>.
        /// Returns total vertical height consumed by the table (including caption).
        /// </summary>
        public static int EmitTableBoxesAndLines(
            WebTableModel model,
            int tableX,
            int tableY,
            int availableWidth,
            IWebTextMeasurer measurer,
            WebLayout layout)
        {
            if (model == null || layout == null)
                return 0;
            IWebTextMeasurer m = measurer ?? FallbackMeasurer.Instance;
            if (model.ColCount == 0 && model.Cells.Count > 0)
                model.ResolveGrid();

            int[] colWidths = ComputeColumnWidths(model, availableWidth, model.BorderSpacing, model.BorderCollapse);
            int tableGridW = 0;
            if (colWidths.Length > 0)
            {
                int gap = model.BorderCollapse ? 0 : Math.Max(0, model.BorderSpacing);
                int outerB = model.BorderCollapse ? 0 : Math.Max(0, model.BorderWidth);
                tableGridW = 2 * outerB + (colWidths.Length + 1) * gap;
                for (int c = 0; c < colWidths.Length; c++) tableGridW += colWidths[c];
            }
            int captionW = tableGridW > 0 ? tableGridW : Math.Max(1, availableWidth);

            int curY = tableY;
            var captionLines = new List<WebLine>(4);
            int captionH = 0;
            if (HasCaption(model))
            {
                captionH = BuildCaptionLines(model, tableX, captionW, m, captionLines);
                if (!model.CaptionBottom && captionH > 0)
                {
                    for (int i = 0; i < captionLines.Count; i++)
                        captionLines[i].Y += curY;
                    curY += captionH + 4;
                }
            }

            int gridTopY = curY;
            int totalGridH = 0;
            if (model.RowCount > 0 && colWidths.Length > 0)
            {
                int[] colX = ComputeColumnX(tableX, colWidths, model.BorderSpacing, model.BorderCollapse, model.BorderWidth);
                int[] rowHeights = ComputeRowHeights(model, colWidths, model.CellPaddingX, model.CellPaddingY, model.BorderSpacing, m);
                int[] rowY = ComputeRowY(gridTopY, rowHeights, model.BorderSpacing, model.BorderCollapse, model.BorderWidth);

                totalGridH = EmitTableBoxesAndLines(
                    model, tableX, gridTopY, colX, colWidths, rowY, rowHeights,
                    model.CellPaddingX, model.CellPaddingY, model.BorderSpacing, model.BorderCollapse,
                    m, layout);
                curY = gridTopY + totalGridH;
            }

            if (HasCaption(model) && model.CaptionBottom && captionH > 0)
            {
                if (totalGridH > 0) curY += 4;
                for (int i = 0; i < captionLines.Count; i++)
                    captionLines[i].Y += curY;
                curY += captionH;
            }

            if (captionLines.Count > 0)
            {
                AddAndSortLines(layout.Lines, captionLines);
                UpdateLayoutMaxLineHeight(layout, captionLines);
            }

            return Math.Max(0, curY - tableY);
        }

        /// <summary>
        /// Emits table backgrounds, borders, and aligned cell lines into <paramref name="layout"/>
        /// using precomputed column and row coordinates. Returns height consumed.
        /// </summary>
        public static int EmitTableBoxesAndLines(
            WebTableModel model,
            int tableX,
            int tableY,
            int[] colX,
            int[] colWidths,
            int[] rowY,
            int[] rowHeights,
            int cellPadX,
            int cellPadY,
            int borderSpacing,
            bool borderCollapse,
            IWebTextMeasurer measurer,
            WebLayout layout)
        {
            if (model == null || layout == null)
                return 0;

            int boxBefore = layout.Boxes.Count;
            int lineBefore = layout.Lines.Count;
            int h = EmitTableBoxesAndLines(
                model, tableX, tableY, colX, colWidths, rowY, rowHeights,
                cellPadX, cellPadY, borderSpacing, borderCollapse,
                measurer, layout.Boxes, layout.Lines, layout.Links, layout.PageBackground);

            if (layout.Boxes.Count > boxBefore)
                layout.Styled = true;
            for (int i = lineBefore; i < layout.Lines.Count; i++)
            {
                if (layout.Lines[i].Height > layout.MaxLineHeight)
                    layout.MaxLineHeight = layout.Lines[i].Height;
                for (int r = 0; r < layout.Lines[i].Runs.Count; r++)
                {
                    if (layout.Lines[i].Runs[r].Color != 0 || layout.Lines[i].Runs[r].Background != 0)
                        layout.Styled = true;
                }
            }
            return h;
        }

        /// <summary>
        /// Emits exact table, row, and cell background <see cref="WebBox"/>es, collapsed or separated
        /// border <see cref="WebBox"/>es, and horizontally/vertically aligned <see cref="WebLine"/>s and
        /// <see cref="WebRun"/>s into <paramref name="boxes"/> and <paramref name="lines"/>.
        /// Returns total vertical height from <paramref name="tableY"/> to bottom of the table.
        /// </summary>
        public static int EmitTableBoxesAndLines(
            WebTableModel model,
            int tableX,
            int tableY,
            int[] colX,
            int[] colWidths,
            int[] rowY,
            int[] rowHeights,
            int cellPadX,
            int cellPadY,
            int borderSpacing,
            bool borderCollapse,
            IWebTextMeasurer measurer,
            List<WebBox> boxes,
            List<WebLine> lines,
            List<WebLink> links = null,
            uint parentBackground = 0xFFFFFFFF)
        {
            if (model == null || colX == null || colWidths == null || rowY == null || rowHeights == null)
                return 0;
            if (model.RowCount == 0 && model.Cells.Count > 0)
                model.ResolveGrid();

            int n = Math.Min(colX.Length, colWidths.Length);
            int rCount = Math.Min(rowY.Length, rowHeights.Length);
            if (n <= 0 || rCount <= 0)
                return 0;

            IWebTextMeasurer m = measurer ?? FallbackMeasurer.Instance;
            int gap = borderCollapse ? 0 : Math.Max(0, borderSpacing);
            int outerBorder = borderCollapse ? 0 : Math.Max(0, model.BorderWidth);
            int gridLeft = colX[0] - gap - outerBorder;
            int gridTop = rowY[0] - gap - outerBorder;
            int gridRight = colX[n - 1] + Math.Max(0, colWidths[n - 1]) + gap + outerBorder;
            int gridBottom = rowY[rCount - 1] + Math.Max(0, rowHeights[rCount - 1]) + gap + outerBorder;
            int gridW = Math.Max(0, gridRight - gridLeft);
            int gridH = Math.Max(0, gridBottom - gridTop);

            uint tableBg = model.BgColor != 0 ? BlendOver(model.BgColor, parentBackground) : 0;
            uint underTable = tableBg != 0 ? tableBg : parentBackground;

            // 1. Table background box.
            if (boxes != null && tableBg != 0 && gridW > 0 && gridH > 0)
                boxes.Add(new WebBox { X = gridLeft, Y = gridTop, Width = gridW, Height = gridH, Color = tableBg });

            // 2. Row background boxes.
            int rowSpanLeft = colX[0];
            int rowSpanW = Math.Max(0, (colX[n - 1] + Math.Max(0, colWidths[n - 1])) - rowSpanLeft);
            uint[] resolvedRowBg = new uint[rCount];
            for (int r = 0; r < rCount; r++)
            {
                uint rBg = r < model.Rows.Count && model.Rows[r] != null ? model.Rows[r].BgColor : 0;
                uint blended = rBg != 0 ? BlendOver(rBg, underTable) : 0;
                resolvedRowBg[r] = blended != 0 ? blended : tableBg;
                if (boxes != null && blended != 0 && rowSpanW > 0 && rowHeights[r] > 0)
                    boxes.Add(new WebBox { X = rowSpanLeft, Y = rowY[r], Width = rowSpanW, Height = rowHeights[r], Color = blended });
            }

            // 3. Cell backgrounds and cell content lines.
            var emittedLines = lines != null ? new List<WebLine>(model.Cells.Count * 2) : null;
            var scratchSb = new StringBuilder(128);

            for (int i = 0; i < model.Cells.Count; i++)
            {
                WebTableCellSpec cell = model.Cells[i];
                if (cell == null || cell.Row < 0 || cell.Row >= rCount || cell.Col < 0 || cell.Col >= n)
                    continue;

                WebTableRect rect = GetCellRect(cell, colX, colWidths, rowY, rowHeights, gap, borderCollapse);
                if (rect.Width <= 0 || rect.Height <= 0)
                    continue;

                uint rowUnder = resolvedRowBg[cell.Row] != 0 ? resolvedRowBg[cell.Row] : parentBackground;
                uint cellBg = cell.BgColor != 0 ? BlendOver(cell.BgColor, rowUnder) : 0;
                if (boxes != null && cellBg != 0)
                    boxes.Add(new WebBox { X = rect.X, Y = rect.Y, Width = rect.Width, Height = rect.Height, Color = cellBg });

                if (emittedLines != null)
                {
                    uint effectiveBg = cellBg != 0 ? cellBg : (resolvedRowBg[cell.Row] != 0 ? resolvedRowBg[cell.Row] : 0);
                    EmitCellLines(cell, rect, cellPadX, cellPadY, effectiveBg, m, scratchSb, emittedLines, links);
                }
            }

            // 4. Borders drawn after backgrounds so adjacent cell backgrounds never cover borders.
            if (boxes != null)
                EmitTableBorders(model, tableX, gridTop, colX, colWidths, rowY, rowHeights, gap, borderCollapse, boxes);

            // 5. Merge emitted lines into target list sorted stably by Y ascending.
            if (lines != null && emittedLines != null && emittedLines.Count > 0)
                AddAndSortLines(lines, emittedLines);

            return Math.Max(0, gridBottom - tableY);
        }

        /// <summary>
        /// Emits separated or collapsed table and cell border rectangles as <see cref="WebBox"/> items.
        /// In collapsed mode, adjacent cells share a single merged border segment and colspan/rowspan
        /// interiors are never bisected.
        /// </summary>
        public static void EmitTableBorders(
            WebTableModel model,
            int tableX,
            int gridTopY,
            int[] colX,
            int[] colWidths,
            int[] rowY,
            int[] rowHeights,
            int borderSpacing,
            bool borderCollapse,
            List<WebBox> boxes)
        {
            if (model == null || boxes == null || colX == null || colWidths == null || rowY == null || rowHeights == null)
                return;
            int n = Math.Min(colX.Length, colWidths.Length);
            int rCount = Math.Min(rowY.Length, rowHeights.Length);
            if (n <= 0 || rCount <= 0)
                return;

            if (!borderCollapse)
            {
                int gap = Math.Max(0, borderSpacing);
                int tableBw = Math.Max(0, model.BorderWidth);
                if (tableBw > 0)
                {
                    int left = colX[0] - gap - tableBw;
                    int top = rowY[0] - gap - tableBw;
                    int right = colX[n - 1] + Math.Max(0, colWidths[n - 1]) + gap + tableBw;
                    int bottom = rowY[rCount - 1] + Math.Max(0, rowHeights[rCount - 1]) + gap + tableBw;
                    uint tColor = model.BorderColor != 0 ? model.BorderColor : DefaultBorderArgb;
                    EmitFrameBoxes(left, top, right - left, bottom - top, tableBw, tColor, boxes);
                }

                for (int i = 0; i < model.Cells.Count; i++)
                {
                    WebTableCellSpec cell = model.Cells[i];
                    if (cell == null) continue;
                    int bw = EffectiveCellBorderWidth(model, cell);
                    if (bw <= 0) continue;
                    WebTableRect rect = GetCellRect(cell, colX, colWidths, rowY, rowHeights, gap, false);
                    if (rect.Width <= 0 || rect.Height <= 0) continue;
                    uint bc = EffectiveCellBorderColor(model, cell);
                    EmitFrameBoxes(rect.X, rect.Y, rect.Width, rect.Height, bw, bc, boxes);
                }
                return;
            }

            // Collapsed border model: resolve horizontal & vertical grid boundary segments without duplicates.
            int gridLeft = colX[0];
            int gridRight = colX[n - 1] + Math.Max(0, colWidths[n - 1]);
            int gridTop = rowY[0];
            int gridBottom = rowY[rCount - 1] + Math.Max(0, rowHeights[rCount - 1]);

            // Horizontal edges: r = 0..rCount across cols c = 0..n-1.
            for (int r = 0; r <= rCount; r++)
            {
                int segStartX = 0;
                int segW = 0;
                BorderEdge active = default(BorderEdge);

                int yEdge = r < rCount ? rowY[r] : gridBottom;
                for (int c = 0; c < n; c++)
                {
                    WebTableCellSpec topCell = r > 0 ? model.GetCellAt(r - 1, c) : null;
                    WebTableCellSpec botCell = r < rCount ? model.GetCellAt(r, c) : null;

                    BorderEdge e = default(BorderEdge);
                    if (topCell != null && ReferenceEquals(topCell, botCell))
                    {
                        // Interior of a rowspan cell: no border drawn across it.
                        e = default(BorderEdge);
                    }
                    else
                    {
                        e = ResolveCollapsedEdge(model, topCell, botCell, r == 0 || r == rCount);
                    }

                    int cw = Math.Max(0, colWidths[c]);
                    if (e.Width > 0 && cw > 0)
                    {
                        if (segW > 0 && e.Width == active.Width && e.Color == active.Color && colX[c] == segStartX + segW)
                        {
                            segW += cw;
                        }
                        else
                        {
                            FlushHorizontalBorderSegment(boxes, segStartX, segW, yEdge, gridTop, gridBottom, active);
                            segStartX = colX[c];
                            segW = cw;
                            active = e;
                        }
                    }
                    else
                    {
                        FlushHorizontalBorderSegment(boxes, segStartX, segW, yEdge, gridTop, gridBottom, active);
                        segW = 0;
                    }
                }
                FlushHorizontalBorderSegment(boxes, segStartX, segW, yEdge, gridTop, gridBottom, active);
            }

            // Vertical edges: c = 0..n across rows r = 0..rCount-1.
            for (int c = 0; c <= n; c++)
            {
                int segStartY = 0;
                int segH = 0;
                BorderEdge active = default(BorderEdge);

                int xEdge = c < n ? colX[c] : gridRight;
                for (int r = 0; r < rCount; r++)
                {
                    WebTableCellSpec leftCell = c > 0 ? model.GetCellAt(r, c - 1) : null;
                    WebTableCellSpec rightCell = c < n ? model.GetCellAt(r, c) : null;

                    BorderEdge e = default(BorderEdge);
                    if (leftCell != null && ReferenceEquals(leftCell, rightCell))
                    {
                        // Interior of a colspan cell: no vertical border drawn across it.
                        e = default(BorderEdge);
                    }
                    else
                    {
                        e = ResolveCollapsedEdge(model, leftCell, rightCell, c == 0 || c == n);
                    }

                    int rh = Math.Max(0, rowHeights[r]);
                    if (e.Width > 0 && rh > 0)
                    {
                        if (segH > 0 && e.Width == active.Width && e.Color == active.Color && rowY[r] == segStartY + segH)
                        {
                            segH += rh;
                        }
                        else
                        {
                            FlushVerticalBorderSegment(boxes, xEdge, segStartY, segH, gridLeft, gridRight, active);
                            segStartY = rowY[r];
                            segH = rh;
                            active = e;
                        }
                    }
                    else
                    {
                        FlushVerticalBorderSegment(boxes, xEdge, segStartY, segH, gridLeft, gridRight, active);
                        segH = 0;
                    }
                }
                FlushVerticalBorderSegment(boxes, xEdge, segStartY, segH, gridLeft, gridRight, active);
            }
        }

        private static void FlushHorizontalBorderSegment(List<WebBox> boxes, int x, int w, int yEdge, int gridTop, int gridBottom, BorderEdge e)
        {
            if (w <= 0 || e.Width <= 0) return;
            int bw = Math.Min(e.Width, Math.Max(1, gridBottom - gridTop));
            int y;
            if (yEdge <= gridTop) y = gridTop;
            else if (yEdge >= gridBottom) y = Math.Max(gridTop, gridBottom - bw);
            else y = yEdge - bw / 2;
            boxes.Add(new WebBox { X = x, Y = y, Width = w, Height = bw, Color = e.Color });
        }

        private static void FlushVerticalBorderSegment(List<WebBox> boxes, int xEdge, int y, int h, int gridLeft, int gridRight, BorderEdge e)
        {
            if (h <= 0 || e.Width <= 0) return;
            int bw = Math.Min(e.Width, Math.Max(1, gridRight - gridLeft));
            int x;
            if (xEdge <= gridLeft) x = gridLeft;
            else if (xEdge >= gridRight) x = Math.Max(gridLeft, gridRight - bw);
            else x = xEdge - bw / 2;
            boxes.Add(new WebBox { X = x, Y = y, Width = bw, Height = h, Color = e.Color });
        }

        private static BorderEdge ResolveCollapsedEdge(WebTableModel model, WebTableCellSpec a, WebTableCellSpec b, bool isOuterPerimeter)
        {
            BorderEdge ea = GetCellBorderEdge(model, a);
            BorderEdge eb = GetCellBorderEdge(model, b);
            BorderEdge winner = PickStrongerBorder(ea, eb);

            if (isOuterPerimeter && model.BorderWidth > 0)
            {
                var tableEdge = new BorderEdge
                {
                    Width = model.BorderWidth,
                    Color = model.BorderColor != 0 ? model.BorderColor : DefaultBorderArgb,
                    IsCellEdge = false
                };
                winner = PickStrongerBorder(winner, tableEdge);
            }
            return winner;
        }

        private static BorderEdge GetCellBorderEdge(WebTableModel model, WebTableCellSpec cell)
        {
            if (cell == null) return default(BorderEdge);
            int bw = EffectiveCellBorderWidth(model, cell);
            if (bw <= 0) return default(BorderEdge);
            return new BorderEdge
            {
                Width = bw,
                Color = EffectiveCellBorderColor(model, cell),
                IsCellEdge = true
            };
        }

        private static BorderEdge PickStrongerBorder(BorderEdge a, BorderEdge b)
        {
            if (a.Width <= 0) return b;
            if (b.Width <= 0) return a;
            if (b.Width > a.Width) return b;
            if (a.Width > b.Width) return a;
            if (b.IsCellEdge && !a.IsCellEdge) return b;
            return a;
        }

        private static int EffectiveCellBorderWidth(WebTableModel model, WebTableCellSpec cell)
        {
            if (cell.BorderWidth == 0) return 0;
            if (cell.BorderWidth > 0) return cell.BorderWidth;
            if (model.BorderWidth > 0) return model.BorderWidth;
            if (cell.BorderColor != 0) return 1;
            return 0;
        }

        private static uint EffectiveCellBorderColor(WebTableModel model, WebTableCellSpec cell)
        {
            if (cell.BorderColor != 0) return cell.BorderColor;
            if (cell.Row >= 0 && cell.Row < model.Rows.Count && model.Rows[cell.Row] != null && model.Rows[cell.Row].BorderColor != 0)
                return model.Rows[cell.Row].BorderColor;
            if (model.BorderColor != 0) return model.BorderColor;
            return DefaultBorderArgb;
        }

        private static void EmitFrameBoxes(int x, int y, int w, int h, int bw, uint color, List<WebBox> boxes)
        {
            if (w <= 0 || h <= 0 || bw <= 0) return;
            int effX = Math.Min(bw, Math.Max(1, w / 2));
            int effY = Math.Min(bw, Math.Max(1, h / 2));
            // Top & bottom edges span full width; left & right span inner height (zero corner overlap).
            boxes.Add(new WebBox { X = x, Y = y, Width = w, Height = effY, Color = color });
            if (h > effY)
                boxes.Add(new WebBox { X = x, Y = y + h - effY, Width = w, Height = effY, Color = color });
            int innerH = h - 2 * effY;
            if (innerH > 0)
            {
                boxes.Add(new WebBox { X = x, Y = y + effY, Width = effX, Height = innerH, Color = color });
                if (w > effX)
                    boxes.Add(new WebBox { X = x + w - effX, Y = y + effY, Width = effX, Height = innerH, Color = color });
            }
        }

        // ---- 5b. Cell content measurement & line emission ----------------------

        /// <summary>Measures a cell's intrinsic min-content (widest unbreakable unit) and preferred (max-content) widths.</summary>
        public static void MeasureCellIntrinsicWidths(
            WebTableCellSpec cell,
            IWebTextMeasurer measurer,
            int cellPadX,
            out int minWidth,
            out int preferredWidth)
        {
            MeasureCellIntrinsicWidthsCore(cell, measurer ?? FallbackMeasurer.Instance, Math.Max(0, cellPadX), new StringBuilder(128), out minWidth, out preferredWidth);
        }

        private static void MeasureCellIntrinsicWidthsCore(
            WebTableCellSpec cell,
            IWebTextMeasurer m,
            int padX,
            StringBuilder sb,
            out int minWidth,
            out int preferredWidth)
        {
            minWidth = 0;
            preferredWidth = 0;
            if (cell == null) return;

            int minContent = 0;
            int maxLine = 0;
            int curLine = 0;
            bool pendingSpace = false;

            if (cell.Node != null)
            {
                MeasureNodeIntrinsicWidths(cell.Node, cell.Font, cell.NoWrap, cell.Pre, m, sb, 0,
                    ref minContent, ref maxLine, ref curLine, ref pendingSpace);
            }
            else if (!string.IsNullOrEmpty(cell.Text))
            {
                MeasureTextIntrinsicWidths(cell.Text, cell.Font, cell.NoWrap, cell.Pre, m, sb,
                    ref minContent, ref maxLine, ref curLine, ref pendingSpace);
            }

            if (curLine > maxLine) maxLine = curLine;
            if (cell.NoWrap && maxLine > minContent) minContent = maxLine;

            int padSum = 2 * padX;
            minWidth = minContent + padSum;
            preferredWidth = Math.Max(minWidth, maxLine + padSum);
            if (cell.ExplicitWidth > 0)
                preferredWidth = Math.Max(minWidth, cell.ExplicitWidth);
        }

        private static void MeasureNodeIntrinsicWidths(
            HtmlNode node,
            WebFont font,
            bool noWrap,
            bool pre,
            IWebTextMeasurer m,
            StringBuilder sb,
            int depth,
            ref int minContent,
            ref int maxLine,
            ref int curLine,
            ref bool pendingSpace)
        {
            if (node.IsText)
            {
                MeasureTextIntrinsicWidths(node.Text, font, noWrap, pre, m, sb, ref minContent, ref maxLine, ref curLine, ref pendingSpace);
                return;
            }
            if (IsHiddenNode(node)) return;

            string tag = node.Tag;
            if (tag == "script" || tag == "style" || tag == "head" || tag == "title" || tag == "meta" || tag == "option")
                return;
            if (tag == "br")
            {
                if (curLine > maxLine) maxLine = curLine;
                curLine = 0;
                pendingSpace = false;
                return;
            }
            if (tag == "hr")
            {
                if (curLine > maxLine) maxLine = curLine;
                curLine = 0;
                pendingSpace = false;
                minContent = Math.Max(minContent, 16);
                maxLine = Math.Max(maxLine, 16);
                return;
            }
            if (tag == "img")
            {
                int iw = ParsePixelAttr(node, "width");
                if (iw <= 0)
                {
                    string alt = node.GetAttribute("alt");
                    if (!string.IsNullOrWhiteSpace(alt))
                        iw = MeasureWordSafe(alt, font, m, sb);
                }
                if (iw > 0)
                {
                    if (pendingSpace && curLine > 0) curLine += SpaceWidth(m, font);
                    curLine += iw;
                    if (iw > minContent) minContent = iw;
                    if (curLine > maxLine) maxLine = curLine;
                    pendingSpace = false;
                }
                return;
            }
            if (tag == "input" || tag == "button" || tag == "select")
            {
                int cw = EstimateControlWidth(node, font, m, sb);
                if (pendingSpace && curLine > 0) curLine += SpaceWidth(m, font);
                curLine += cw;
                if (cw > minContent) minContent = cw;
                if (curLine > maxLine) maxLine = curLine;
                pendingSpace = false;
                return;
            }
            if (tag == "table" && depth > 0)
            {
                if (curLine > maxLine) maxLine = curLine;
                curLine = 0;
                pendingSpace = false;
                if (depth < MaxNestedTableDepth)
                {
                    WebTableModel nested = BuildModel(node, m);
                    int nMin = 0, nPref = 0;
                    int[] nw = ComputeColumnWidths(nested, 10000, nested.BorderSpacing, nested.BorderCollapse);
                    for (int i = 0; i < nw.Length; i++) nPref += nw[i];
                    for (int i = 0; i < nested.Cells.Count; i++) nMin = Math.Max(nMin, nested.Cells[i].MinWidth);
                    minContent = Math.Max(minContent, nMin);
                    maxLine = Math.Max(maxLine, nPref);
                }
                return;
            }

            bool isBlock = depth > 0 && IsCellInnerBlock(tag);
            if (isBlock)
            {
                if (curLine > maxLine) maxLine = curLine;
                curLine = 0;
                pendingSpace = false;
            }

            WebFont nextFont = font;
            if (tag == "h1") nextFont = WebFont.Heading;
            else if (tag == "h2" || tag == "h3") nextFont = WebFont.Subheading;
            else if (tag == "small" || tag == "sub" || tag == "sup") nextFont = WebFont.Small;

            bool nextPre = pre || tag == "pre" || tag == "listing" || tag == "xmp";
            bool nextNoWrap = noWrap;
            string st = node.GetAttribute("style");
            if (st != null)
            {
                StyleProps sp = ParseInlineStyle(st, 16, 16f);
                if (sp.HasFont) nextFont = sp.Font;
                if (sp.HasNoWrap) nextNoWrap = sp.NoWrap;
                if (sp.HasPre) nextPre = sp.Pre;
            }

            if (node.Children != null)
            {
                for (int i = 0; i < node.Children.Count; i++)
                    MeasureNodeIntrinsicWidths(node.Children[i], nextFont, nextNoWrap, nextPre, m, sb, depth + 1,
                        ref minContent, ref maxLine, ref curLine, ref pendingSpace);
            }

            if (isBlock)
            {
                if (curLine > maxLine) maxLine = curLine;
                curLine = 0;
                pendingSpace = false;
            }
        }

        private static void MeasureTextIntrinsicWidths(
            string text,
            WebFont font,
            bool noWrap,
            bool pre,
            IWebTextMeasurer m,
            StringBuilder sb,
            ref int minContent,
            ref int maxLine,
            ref int curLine,
            ref bool pendingSpace)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (pre)
            {
                int start = 0;
                for (int i = 0; i <= text.Length; i++)
                {
                    if (i == text.Length || text[i] == '\n' || text[i] == '\r')
                    {
                        if (i > start)
                        {
                            int segW = MeasureSlice(text, start, i - start, font, m, sb);
                            curLine += segW;
                            if (segW > minContent) minContent = segW;
                            if (curLine > maxLine) maxLine = curLine;
                        }
                        if (i < text.Length)
                        {
                            if (curLine > maxLine) maxLine = curLine;
                            curLine = 0;
                            pendingSpace = false;
                            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                        }
                        start = i + 1;
                    }
                }
                return;
            }

            int idx = 0;
            int len = text.Length;
            int spW = SpaceWidth(m, font);
            while (idx < len)
            {
                if (WebText.IsCollapsibleSpace(text[idx]))
                {
                    if (curLine > 0) pendingSpace = true;
                    idx++;
                    continue;
                }
                int ws = idx;
                while (idx < len && !WebText.IsCollapsibleSpace(text[idx])) idx++;
                int w = MeasureSlice(text, ws, idx - ws, font, m, sb);
                if (pendingSpace && curLine > 0) curLine += spW;
                curLine += w;
                if (w > minContent) minContent = w;
                if (curLine > maxLine) maxLine = curLine;
                pendingSpace = false;
            }
            if (noWrap && curLine > minContent)
                minContent = curLine;
        }

        /// <summary>Measures the wrapped content height of a cell inside <paramref name="contentWidth"/>.</summary>
        public static int MeasureCellContentHeight(WebTableCellSpec cell, int contentWidth, IWebTextMeasurer measurer)
        {
            if (cell == null) return 0;
            IWebTextMeasurer m = measurer ?? FallbackMeasurer.Instance;
            var sb = new StringBuilder(128);
            var sink = new List<WebLine>(4);
            return LayoutCellLinesCore(cell, 0, Math.Max(1, contentWidth), 0, m, sb, sink, null, emit: false);
        }

        private static void EmitCellLines(
            WebTableCellSpec cell,
            WebTableRect rect,
            int cellPadX,
            int cellPadY,
            uint cellBg,
            IWebTextMeasurer m,
            StringBuilder sb,
            List<WebLine> destLines,
            List<WebLink> links)
        {
            int padX = cell.PadX >= 0 ? cell.PadX : Math.Max(0, cellPadX);
            int padY = cell.PadY >= 0 ? cell.PadY : Math.Max(0, cellPadY);
            int contentX = rect.X + padX;
            int contentW = Math.Max(1, rect.Width - 2 * padX);

            int startIdx = destLines.Count;
            int totalH = LayoutCellLinesCore(cell, contentX, contentW, cellBg, m, sb, destLines, links, emit: true);
            if (totalH <= 0 || destLines.Count <= startIdx)
                return;

            int availH = Math.Max(0, rect.Height - 2 * padY);
            int freeY = Math.Max(0, availH - totalH);
            int yOffset = rect.Y + padY;
            if (cell.VAlign == WebTableVAlign.Middle) yOffset += freeY / 2;
            else if (cell.VAlign == WebTableVAlign.Bottom) yOffset += freeY;

            for (int i = startIdx; i < destLines.Count; i++)
            {
                WebLine line = destLines[i];
                line.Y += yOffset;

                if (cell.Align != WebTableAlign.Left && line.Runs.Count > 0)
                {
                    int endX = contentX;
                    for (int r = 0; r < line.Runs.Count; r++)
                    {
                        WebRun run = line.Runs[r];
                        if (run.X + run.Width > endX) endX = run.X + run.Width;
                    }
                    int freeX = Math.Max(0, (contentX + contentW) - endX);
                    int shift = cell.Align == WebTableAlign.Center ? freeX / 2 : freeX;
                    if (shift > 0)
                    {
                        for (int r = 0; r < line.Runs.Count; r++)
                            line.Runs[r].X += shift;
                    }
                }
            }
        }

        private sealed class CellWrapContext
        {
            public int Left;
            public int Right;
            public int CurX;
            public int CurY;
            public int LineMaxH;
            public bool PendingSpace;
            public bool HasRuns;
            public WebLine CurrentLine;
            public WebRun OpenRun;
            public StringBuilder RunSb;
            public StringBuilder ScratchSb;
            public IWebTextMeasurer Measurer;
            public List<WebLine> Lines;
            public List<WebLink> Links;
            public bool Emit;
            public readonly int[] SpaceWidths = new int[4];

            public void StartLine(WebFont font)
            {
                if (CurrentLine != null || !Emit) return;
                CurrentLine = new WebLine { Y = CurY, Left = Left, Right = Right };
                CurX = Left;
                LineMaxH = 0;
                HasRuns = false;
            }

            public void FlushRunText()
            {
                if (OpenRun == null) return;
                OpenRun.Text = RunSb.ToString();
                RunSb.Clear();
                OpenRun = null;
            }

            public void FinishLine(WebFont fallbackFont)
            {
                if (!HasRuns)
                {
                    CurrentLine = null;
                    PendingSpace = false;
                    return;
                }
                FlushRunText();
                int h = LineMaxH > 0 ? LineMaxH : Measurer.LineHeight(fallbackFont);
                int totalLineH = h + 3;
                if (Emit && CurrentLine != null)
                {
                    CurrentLine.Height = totalLineH;
                    Lines.Add(CurrentLine);
                    CurrentLine = null;
                }
                CurY += totalLineH;
                CurX = Left;
                LineMaxH = 0;
                HasRuns = false;
                PendingSpace = false;
            }

            public void LineBreak(WebFont font)
            {
                if (!HasRuns)
                {
                    CurY += Measurer.LineHeight(font) + 3;
                    PendingSpace = false;
                    return;
                }
                FinishLine(font);
            }

            public void AddWord(string word, CellInlineState st)
            {
                if (string.IsNullOrEmpty(word)) return;
                int w = Measurer.Width(word, st.Font);
                int lh = Measurer.LineHeight(st.Font);
                int spW = SpaceWidths[(int)st.Font];
                int gap = HasRuns && PendingSpace ? spW : 0;

                if (HasRuns && !st.NoWrap && CurX + gap + w > Right)
                {
                    FinishLine(st.Font);
                    gap = 0;
                }

                if (!HasRuns)
                {
                    StartLine(st.Font);
                    CurX = Left;
                    gap = 0;
                }

                int avail = Math.Max(1, Right - Left);
                if (w > avail && CurX == Left && !st.NoWrap)
                {
                    BreakLongWord(word, avail, st, lh);
                    return;
                }

                CurX += gap;
                AppendRun(word, CurX, w, lh, st);
                CurX += w;
                PendingSpace = false;
            }

            private void BreakLongWord(string word, int avail, CellInlineState st, int lh)
            {
                int start = 0;
                while (start < word.Length)
                {
                    int len = 1;
                    int used = MeasureCharWidth(word[start], st.Font);
                    while (start + len < word.Length)
                    {
                        int cw = MeasureCharWidth(word[start + len], st.Font);
                        if (used + cw > avail) break;
                        used += cw;
                        len++;
                    }
                    if (!HasRuns) StartLine(st.Font);
                    string part = Emit ? word.Substring(start, len) : null;
                    int pw = Emit ? Measurer.Width(part, st.Font) : used;
                    AppendRun(part, CurX, pw, lh, st);
                    CurX += pw;
                    start += len;
                    if (start < word.Length)
                        FinishLine(st.Font);
                }
                PendingSpace = false;
            }

            private int MeasureCharWidth(char c, WebFont font)
            {
                ScratchSb.Clear();
                ScratchSb.Append(c);
                return Measurer.Width(ScratchSb.ToString(), font);
            }

            public void AppendRun(string text, int x, int w, int lh, CellInlineState st)
            {
                HasRuns = true;
                if (lh > LineMaxH) LineMaxH = lh;
                if (!Emit || CurrentLine == null) return;

                List<WebRun> runs = CurrentLine.Runs;
                if (runs.Count > 0)
                {
                    WebRun prev = runs[runs.Count - 1];
                    if (prev.Font == st.Font && prev.Kind == st.Kind && prev.LinkIndex == st.LinkIndex &&
                        prev.ControlIndex < 0 && prev.Image == null &&
                        prev.Color == st.Color && prev.Background == st.Background && prev.OwnBackground == st.OwnBg)
                    {
                        int between = x - (prev.X + prev.Width);
                        if (between == 0 || (between == SpaceWidths[(int)st.Font] && !st.Pre))
                        {
                            if (!ReferenceEquals(OpenRun, prev))
                            {
                                FlushRunText();
                                RunSb.Append(prev.Text);
                                OpenRun = prev;
                            }
                            if (between != 0) RunSb.Append(' ');
                            RunSb.Append(text);
                            prev.Width = x + w - prev.X;
                            return;
                        }
                    }
                }
                FlushRunText();
                runs.Add(new WebRun
                {
                    Text = text,
                    X = x,
                    Width = w,
                    Font = st.Font,
                    Kind = st.Kind,
                    LinkIndex = st.LinkIndex,
                    Color = st.Color,
                    Background = st.Background,
                    OwnBackground = st.OwnBg
                });
            }
        }

        private static int LayoutCellLinesCore(
            WebTableCellSpec cell,
            int contentLeft,
            int contentWidth,
            uint cellBg,
            IWebTextMeasurer m,
            StringBuilder scratchSb,
            List<WebLine> destLines,
            List<WebLink> links,
            bool emit)
        {
            var ctx = new CellWrapContext
            {
                Left = contentLeft,
                Right = contentLeft + Math.Max(1, contentWidth),
                CurX = contentLeft,
                CurY = 0,
                Measurer = m,
                Lines = destLines,
                Links = links,
                Emit = emit,
                ScratchSb = scratchSb,
                RunSb = emit ? new StringBuilder(128) : null
            };
            for (int f = 0; f < 4; f++)
                ctx.SpaceWidths[f] = SpaceWidth(m, (WebFont)f);

            var st = new CellInlineState
            {
                Font = cell.Font,
                Kind = cell.IsHeader ? WebTextKind.Strong : WebTextKind.Normal,
                Color = cell.TextColor,
                Background = cellBg,
                OwnBg = false,
                LinkIndex = -1,
                Pre = cell.Pre,
                NoWrap = cell.NoWrap
            };

            if (cell.Node != null)
            {
                WalkCellNode(cell.Node, st, ctx, 0);
            }
            else if (!string.IsNullOrEmpty(cell.Text))
            {
                AddCellText(cell.Text, st, ctx);
            }

            ctx.FinishLine(st.Font);
            return ctx.CurY;
        }

        private static void WalkCellNode(HtmlNode node, CellInlineState st, CellWrapContext ctx, int depth)
        {
            if (node.IsText)
            {
                AddCellText(node.Text, st, ctx);
                return;
            }
            if (IsHiddenNode(node)) return;

            string tag = node.Tag;
            if (tag == "script" || tag == "style" || tag == "head" || tag == "title" || tag == "meta" || tag == "option")
                return;
            if (tag == "br")
            {
                ctx.LineBreak(st.Font);
                return;
            }
            if (tag == "hr")
            {
                ctx.FinishLine(st.Font);
                if (ctx.Emit)
                {
                    ctx.Lines.Add(new WebLine
                    {
                        Y = ctx.CurY,
                        Height = 9,
                        IsRule = true,
                        RuleX = ctx.Left,
                        RuleWidth = Math.Max(1, ctx.Right - ctx.Left)
                    });
                }
                ctx.CurY += 9;
                return;
            }
            if (tag == "img")
            {
                string alt = node.GetAttribute("alt");
                int iw = ParsePixelAttr(node, "width");
                int ih = ParsePixelAttr(node, "height");
                if (iw > 0 && ih > 0)
                {
                    // Reserve image box width/height if explicitly sized without loading bitmaps here.
                    int avail = Math.Max(1, ctx.Right - ctx.Left);
                    if (iw > avail) { ih = (int)((long)ih * avail / iw); iw = avail; }
                    if (ctx.HasRuns && !st.NoWrap && ctx.CurX + (ctx.PendingSpace ? ctx.SpaceWidths[(int)st.Font] : 0) + iw > ctx.Right)
                        ctx.FinishLine(st.Font);
                    if (!ctx.HasRuns) ctx.StartLine(st.Font);
                    if (ctx.HasRuns && ctx.PendingSpace) ctx.CurX += ctx.SpaceWidths[(int)st.Font];
                    string label = !string.IsNullOrWhiteSpace(alt) ? "[" + WebText.CollapseWhitespace(alt) + "]" : string.Empty;
                    ctx.AppendRun(label, ctx.CurX, iw, Math.Max(1, ih - 1), st);
                    ctx.CurX += iw;
                    ctx.PendingSpace = false;
                }
                else if (!string.IsNullOrWhiteSpace(alt))
                {
                    CellInlineState altSt = st;
                    if (altSt.Kind != WebTextKind.Link) altSt.Kind = WebTextKind.Muted;
                    ctx.AddWord("[" + WebText.CollapseWhitespace(alt) + "]", altSt);
                    ctx.PendingSpace = true;
                }
                return;
            }
            if (tag == "table" && depth > 0)
            {
                ctx.FinishLine(st.Font);
                if (depth < MaxNestedTableDepth)
                {
                    WebTableModel nested = BuildModel(node, ctx.Measurer);
                    int availW = Math.Max(1, ctx.Right - ctx.Left);
                    if (ctx.Emit)
                    {
                        var subLines = new List<WebLine>(8);
                        int[] ncw = ComputeColumnWidths(nested, availW, nested.BorderSpacing, nested.BorderCollapse);
                        int[] ncx = ComputeColumnX(ctx.Left, ncw, nested.BorderSpacing, nested.BorderCollapse, nested.BorderWidth);
                        int[] nrh = ComputeRowHeights(nested, ncw, nested.CellPaddingX, nested.CellPaddingY, nested.BorderSpacing, ctx.Measurer);
                        int[] nry = ComputeRowY(ctx.CurY, nrh, nested.BorderSpacing, nested.BorderCollapse, nested.BorderWidth);
                        int nh = EmitTableBoxesAndLines(nested, ctx.Left, ctx.CurY, ncx, ncw, nry, nrh,
                            nested.CellPaddingX, nested.CellPaddingY, nested.BorderSpacing, nested.BorderCollapse,
                            ctx.Measurer, null, subLines, ctx.Links, 0xFFFFFFFF);
                        for (int k = 0; k < subLines.Count; k++) ctx.Lines.Add(subLines[k]);
                        ctx.CurY += nh;
                    }
                    else
                    {
                        int[] ncw = ComputeColumnWidths(nested, availW, nested.BorderSpacing, nested.BorderCollapse);
                        int[] nrh = ComputeRowHeights(nested, ncw, nested.CellPaddingX, nested.CellPaddingY, nested.BorderSpacing, ctx.Measurer);
                        int nh = nested.BorderCollapse ? 0 : (nrh.Length + 1) * Math.Max(0, nested.BorderSpacing) + 2 * Math.Max(0, nested.BorderWidth);
                        for (int k = 0; k < nrh.Length; k++) nh += nrh[k];
                        ctx.CurY += nh;
                    }
                }
                return;
            }
            if (tag == "input" || tag == "button" || tag == "select")
            {
                string lbl = node.GetAttribute("value");
                if (string.IsNullOrEmpty(lbl)) lbl = node.InnerText();
                if (string.IsNullOrEmpty(lbl)) lbl = "[" + tag + "]";
                ctx.AddWord("[" + WebText.CollapseWhitespace(lbl) + "]", st);
                ctx.PendingSpace = true;
                return;
            }

            bool isBlock = depth > 0 && IsCellInnerBlock(tag);
            if (isBlock)
                ctx.FinishLine(st.Font);

            CellInlineState childSt = st;
            if (tag == "h1") childSt.Font = WebFont.Heading;
            else if (tag == "h2" || tag == "h3") childSt.Font = WebFont.Subheading;
            else if (tag == "small" || tag == "sub" || tag == "sup") childSt.Font = WebFont.Small;

            if (tag == "b" || tag == "strong" || tag == "th")
            {
                if (childSt.Kind == WebTextKind.Normal || childSt.Kind == WebTextKind.Quote)
                    childSt.Kind = WebTextKind.Strong;
            }
            else if (tag == "code" || tag == "kbd" || tag == "samp" || tag == "tt" || tag == "var")
            {
                if (childSt.Kind != WebTextKind.Link) childSt.Kind = WebTextKind.Code;
            }
            else if (tag == "a")
            {
                string href = node.GetAttribute("href");
                if (href != null)
                {
                    childSt.Kind = WebTextKind.Link;
                    if (ctx.Emit && ctx.Links != null)
                    {
                        childSt.LinkIndex = ctx.Links.Count;
                        ctx.Links.Add(new WebLink { Href = href });
                    }
                }
            }
            else if (tag == "pre" || tag == "listing" || tag == "xmp")
            {
                childSt.Pre = true;
                if (childSt.Kind != WebTextKind.Link) childSt.Kind = WebTextKind.Code;
            }

            if (depth > 0)
            {
                string style = node.GetAttribute("style");
                if (style != null)
                {
                    StyleProps sp = ParseInlineStyle(style, 16, 16f);
                    if (sp.HasFont) childSt.Font = sp.Font;
                    if (sp.HasColor) childSt.Color = sp.TextColor;
                    if (sp.HasBg && sp.BgColor != 0)
                    {
                        childSt.Background = childSt.Background != 0 ? BlendOver(sp.BgColor, childSt.Background) : sp.BgColor;
                        childSt.OwnBg = true;
                    }
                    if (sp.HasBold && sp.Bold && childSt.Kind == WebTextKind.Normal) childSt.Kind = WebTextKind.Strong;
                    if (sp.HasNoWrap) childSt.NoWrap = sp.NoWrap;
                    if (sp.HasPre) childSt.Pre = sp.Pre;
                }
                string colAttr = node.GetAttribute("color");
                if (colAttr != null && TryParseColor(colAttr, out uint cArgb))
                    childSt.Color = cArgb;
            }

            if (node.Children != null)
            {
                for (int i = 0; i < node.Children.Count; i++)
                    WalkCellNode(node.Children[i], childSt, ctx, depth + 1);
            }

            if (isBlock)
                ctx.FinishLine(childSt.Font);
        }

        private static void AddCellText(string text, CellInlineState st, CellWrapContext ctx)
        {
            if (string.IsNullOrEmpty(text)) return;

            if (st.Pre)
            {
                int start = 0;
                for (int i = 0; i <= text.Length; i++)
                {
                    if (i == text.Length || text[i] == '\n' || text[i] == '\r')
                    {
                        if (i > start)
                        {
                            string seg = ToDisplayableFast(text, start, i - start, ctx.ScratchSb);
                            if (seg.Length > 0)
                            {
                                if (!ctx.HasRuns) ctx.StartLine(st.Font);
                                int w = ctx.Measurer.Width(seg, st.Font);
                                ctx.AppendRun(seg, ctx.CurX, w, ctx.Measurer.LineHeight(st.Font), st);
                                ctx.CurX += w;
                            }
                        }
                        if (i < text.Length)
                        {
                            ctx.LineBreak(st.Font);
                            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                        }
                        start = i + 1;
                    }
                }
                return;
            }

            int idx = 0;
            int n = text.Length;
            while (idx < n)
            {
                if (WebText.IsCollapsibleSpace(text[idx]))
                {
                    if (ctx.HasRuns) ctx.PendingSpace = true;
                    idx++;
                    continue;
                }
                int ws = idx;
                while (idx < n && !WebText.IsCollapsibleSpace(text[idx])) idx++;
                string word = ToDisplayableFast(text, ws, idx - ws, ctx.ScratchSb);
                if (word.Length > 0)
                    ctx.AddWord(word, st);
            }
        }

        private static bool HasCaption(WebTableModel model)
            => model.CaptionNode != null || !string.IsNullOrWhiteSpace(model.CaptionText);

        private static int BuildCaptionLines(WebTableModel model, int tableX, int captionW, IWebTextMeasurer m, List<WebLine> outLines)
        {
            var capCell = new WebTableCellSpec
            {
                Node = model.CaptionNode,
                Text = model.CaptionNode == null ? model.CaptionText : null,
                Align = model.CaptionAlign,
                VAlign = WebTableVAlign.Top,
                Font = model.CaptionFont,
                TextColor = model.CaptionColor,
                IsHeader = false
            };

            var sb = new StringBuilder(64);
            int before = outLines.Count;
            int h = LayoutCellLinesCore(capCell, tableX, Math.Max(1, captionW), 0, m, sb, outLines, null, emit: true);

            if (model.CaptionAlign != WebTableAlign.Left)
            {
                for (int i = before; i < outLines.Count; i++)
                {
                    WebLine line = outLines[i];
                    if (line.Runs.Count == 0) continue;
                    int endX = tableX;
                    for (int r = 0; r < line.Runs.Count; r++)
                        endX = Math.Max(endX, line.Runs[r].X + line.Runs[r].Width);
                    int free = Math.Max(0, (tableX + captionW) - endX);
                    int shift = model.CaptionAlign == WebTableAlign.Center ? free / 2 : free;
                    if (shift > 0)
                        for (int r = 0; r < line.Runs.Count; r++) line.Runs[r].X += shift;
                }
            }
            return h;
        }

        private static void AddAndSortLines(List<WebLine> dest, List<WebLine> incoming)
        {
            if (incoming == null || incoming.Count == 0) return;
            // Stable insertion by Y ascending so FirstLineAtOrBelow binary search stays valid.
            incoming.Sort((a, b) => a.Y.CompareTo(b.Y));
            if (dest.Count == 0 || dest[dest.Count - 1].Y <= incoming[0].Y)
            {
                dest.AddRange(incoming);
                return;
            }
            dest.AddRange(incoming);
            var keyed = new KeyValuePair<long, WebLine>[dest.Count];
            for (int i = 0; i < dest.Count; i++)
                keyed[i] = new KeyValuePair<long, WebLine>(((long)dest[i].Y << 24) | (uint)i, dest[i]);
            Array.Sort(keyed, (a, b) => a.Key.CompareTo(b.Key));
            for (int i = 0; i < keyed.Length; i++)
                dest[i] = keyed[i].Value;
        }

        private static void UpdateLayoutMaxLineHeight(WebLayout layout, List<WebLine> added)
        {
            for (int i = 0; i < added.Count; i++)
                if (added[i].Height > layout.MaxLineHeight) layout.MaxLineHeight = added[i].Height;
        }

        // ---- 6. Self-contained attribute, style, and color parsing helpers -----

        private static bool IsHiddenNode(HtmlNode n)
        {
            if (n.GetAttribute("hidden") != null || n.GetAttribute("aria-hidden") == "true")
                return true;
            string st = n.GetAttribute("style");
            if (st == null) return false;
            StyleProps sp = ParseInlineStyle(st, 16, 16f);
            return sp.Hidden;
        }

        private static bool IsCellInnerBlock(string tag)
        {
            switch (tag)
            {
                case "p": case "div": case "section": case "article": case "header": case "footer":
                case "h1": case "h2": case "h3": case "h4": case "h5": case "h6":
                case "ul": case "ol": case "li": case "dl": case "dt": case "dd":
                case "blockquote": case "pre": case "listing": case "xmp": case "address":
                    return true;
                default:
                    return false;
            }
        }

        private static int ParsePositiveIntAttr(HtmlNode node, string name, int fallback, int maxVal)
        {
            string v = node.GetAttribute(name);
            if (string.IsNullOrEmpty(v)) return fallback;
            int val = 0;
            bool any = false;
            for (int i = 0; i < v.Length; i++)
            {
                char c = v[i];
                if (!any && char.IsWhiteSpace(c)) continue;
                if (c >= '0' && c <= '9')
                {
                    any = true;
                    if (val < maxVal) val = val * 10 + (c - '0');
                }
                else break;
            }
            if (!any || val <= 0) return fallback;
            return val > maxVal ? maxVal : val;
        }

        private static int ParseRowSpanAttr(HtmlNode node)
        {
            string v = node.GetAttribute("rowspan");
            if (string.IsNullOrEmpty(v)) return 1;
            int val = 0;
            bool any = false;
            for (int i = 0; i < v.Length; i++)
            {
                char c = v[i];
                if (!any && char.IsWhiteSpace(c)) continue;
                if (c >= '0' && c <= '9')
                {
                    any = true;
                    if (val < MaxSpan) val = val * 10 + (c - '0');
                }
                else break;
            }
            if (!any) return 1;
            if (val == 0) return 0; // HTML5 rowspan="0" spans remainder of row group
            return val > MaxSpan ? MaxSpan : val;
        }

        private static int ParsePixelAttr(HtmlNode node, string name)
        {
            string v = node.GetAttribute(name);
            if (string.IsNullOrEmpty(v) || v.IndexOf('%') >= 0) return 0;
            return TryParseLength(v.AsSpan(), 16f, 16f, out int px, out _) ? Math.Max(0, px) : 0;
        }

        private static StyleProps ParseNodeStyle(HtmlNode node, int defaultPad, float fontPx)
        {
            var sp = default(StyleProps);
            if (node == null) return sp;

            // 1. HTML presentational attributes (lower priority than inline style).
            string bg = node.GetAttribute("bgcolor");
            if (bg != null && TryParseColor(bg, out uint bgC)) { sp.HasBg = true; sp.BgColor = bgC; }

            string col = node.GetAttribute("color");
            if (col != null && TryParseColor(col, out uint tc)) { sp.HasColor = true; sp.TextColor = tc; }

            string textAttr = node.GetAttribute("text");
            if (textAttr != null && TryParseColor(textAttr, out uint txc)) { sp.HasColor = true; sp.TextColor = txc; }

            string align = node.GetAttribute("align");
            if (align != null)
            {
                if (align.Equals("bottom", StringComparison.OrdinalIgnoreCase))
                {
                    sp.HasCaptionBottom = true;
                    sp.CaptionBottom = true;
                }
                else if (TryParseAlign(align.AsSpan(), out WebTableAlign al))
                {
                    sp.HasAlign = true;
                    sp.Align = al;
                }
            }

            string valign = node.GetAttribute("valign");
            if (valign != null && TryParseVAlign(valign.AsSpan(), out WebTableVAlign va))
            {
                sp.HasVAlign = true;
                sp.VAlign = va;
            }

            string widthAttr = node.GetAttribute("width");
            if (widthAttr != null && TryParseLength(widthAttr.AsSpan(), fontPx, 16f, out int wPx, out float wPct))
            {
                sp.HasWidth = true;
                sp.WidthPx = Math.Max(0, wPx);
                sp.WidthPercent = wPct;
            }

            string heightAttr = node.GetAttribute("height");
            if (heightAttr != null && TryParseLength(heightAttr.AsSpan(), fontPx, 16f, out int hPx, out float hPct) && hPct <= 0f)
            {
                sp.HasHeight = true;
                sp.HeightPx = Math.Max(0, hPx);
            }

            string borderAttr = node.GetAttribute("border");
            if (borderAttr != null)
            {
                string t = borderAttr.Trim();
                int bw = t.Length == 0 ? 1 : (TryParseInt(t.AsSpan(), out int bVal) ? Math.Max(0, bVal) : 0);
                sp.HasBorderWidth = true;
                sp.BorderWidth = Math.Min(16, bw);
            }

            string cpAttr = node.GetAttribute("cellpadding");
            if (cpAttr != null && TryParseLength(cpAttr.AsSpan(), fontPx, 16f, out int cpPx, out float cpPct) && cpPct <= 0f)
            {
                sp.HasPadX = true; sp.PadX = Math.Max(0, cpPx);
                sp.HasPadY = true; sp.PadY = Math.Max(0, cpPx);
            }

            string csAttr = node.GetAttribute("cellspacing");
            if (csAttr != null && TryParseLength(csAttr.AsSpan(), fontPx, 16f, out int csPx, out float csPct) && csPct <= 0f)
            {
                sp.HasBorderSpacing = true;
                sp.BorderSpacing = Math.Max(0, csPx);
            }

            // 2. Inline CSS style attribute overrides HTML presentational attributes.
            string style = node.GetAttribute("style");
            if (!string.IsNullOrEmpty(style))
            {
                StyleProps inline = ParseInlineStyle(style, defaultPad, fontPx);
                MergeStyle(ref sp, ref inline);
            }

            return sp;
        }

        private static void MergeStyle(ref StyleProps dst, ref StyleProps src)
        {
            if (src.HasBg) { dst.HasBg = true; dst.BgColor = src.BgColor; }
            if (src.HasColor) { dst.HasColor = true; dst.TextColor = src.TextColor; }
            if (src.HasBorderWidth) { dst.HasBorderWidth = true; dst.BorderWidth = src.BorderWidth; }
            if (src.HasBorderColor) { dst.HasBorderColor = true; dst.BorderColor = src.BorderColor; }
            if (src.HasBorderCollapse) { dst.HasBorderCollapse = true; dst.BorderCollapse = src.BorderCollapse; }
            if (src.HasBorderSpacing) { dst.HasBorderSpacing = true; dst.BorderSpacing = src.BorderSpacing; }
            if (src.HasPadX) { dst.HasPadX = true; dst.PadX = src.PadX; }
            if (src.HasPadY) { dst.HasPadY = true; dst.PadY = src.PadY; }
            if (src.HasWidth) { dst.HasWidth = true; dst.WidthPx = src.WidthPx; dst.WidthPercent = src.WidthPercent; }
            if (src.HasHeight) { dst.HasHeight = true; dst.HeightPx = src.HeightPx; }
            if (src.HasAlign) { dst.HasAlign = true; dst.Align = src.Align; }
            if (src.HasVAlign) { dst.HasVAlign = true; dst.VAlign = src.VAlign; }
            if (src.HasFont) { dst.HasFont = true; dst.Font = src.Font; }
            if (src.HasBold) { dst.HasBold = true; dst.Bold = src.Bold; }
            if (src.HasNoWrap) { dst.HasNoWrap = true; dst.NoWrap = src.NoWrap; }
            if (src.HasPre) { dst.HasPre = true; dst.Pre = src.Pre; }
            if (src.HasCaptionBottom) { dst.HasCaptionBottom = true; dst.CaptionBottom = src.CaptionBottom; }
            if (src.Hidden) dst.Hidden = true;
        }

        private static StyleProps ParseInlineStyle(string style, int defaultPad, float fontPx)
        {
            var sp = default(StyleProps);
            if (string.IsNullOrEmpty(style)) return sp;

            ReadOnlySpan<char> s = style.AsSpan();
            int len = s.Length;
            int i = 0;
            while (i < len)
            {
                int semi = IndexOfTopLevel(s, i, ';');
                int end = semi < 0 ? len : semi;
                ReadOnlySpan<char> decl = s.Slice(i, end - i).Trim();
                i = semi < 0 ? len : semi + 1;

                if (decl.IsEmpty) continue;
                int colon = decl.IndexOf(':');
                if (colon <= 0) continue;

                ReadOnlySpan<char> prop = decl.Slice(0, colon).Trim();
                ReadOnlySpan<char> val = decl.Slice(colon + 1).Trim();
                if (val.IsEmpty) continue;

                if (prop.Equals("display".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (val.Equals("none".AsSpan(), StringComparison.OrdinalIgnoreCase)) sp.Hidden = true;
                }
                else if (prop.Equals("visibility".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (val.Equals("hidden".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        val.Equals("collapse".AsSpan(), StringComparison.OrdinalIgnoreCase)) sp.Hidden = true;
                }
                else if (prop.Equals("background-color".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                         prop.Equals("background".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (TryExtractColorToken(val, out uint c)) { sp.HasBg = true; sp.BgColor = c; }
                }
                else if (prop.Equals("color".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseColorSpan(val, out uint c)) { sp.HasColor = true; sp.TextColor = c; }
                }
                else if (prop.Equals("border-collapse".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    sp.HasBorderCollapse = true;
                    sp.BorderCollapse = val.Equals("collapse".AsSpan(), StringComparison.OrdinalIgnoreCase);
                }
                else if (prop.Equals("border-spacing".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    int firstEnd = 0;
                    while (firstEnd < val.Length && !char.IsWhiteSpace(val[firstEnd])) firstEnd++;
                    if (TryParseLength(val.Slice(0, firstEnd), fontPx, 16f, out int px, out float pct) && pct <= 0f)
                    {
                        sp.HasBorderSpacing = true;
                        sp.BorderSpacing = Math.Max(0, px);
                    }
                }
                else if (prop.Equals("border".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                         prop.Equals("border-top".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                         prop.Equals("border-bottom".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                         prop.Equals("border-left".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                         prop.Equals("border-right".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    ParseBorderShorthand(val, fontPx, ref sp);
                }
                else if (prop.Equals("border-width".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseLength(val, fontPx, 16f, out int bw, out float pct) && pct <= 0f)
                    {
                        sp.HasBorderWidth = true;
                        sp.BorderWidth = Math.Max(0, Math.Min(16, bw));
                    }
                }
                else if (prop.Equals("border-color".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (TryExtractColorToken(val, out uint bc))
                    {
                        sp.HasBorderColor = true;
                        sp.BorderColor = bc;
                    }
                }
                else if (prop.Equals("border-style".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (val.Equals("none".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        val.Equals("hidden".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        sp.HasBorderWidth = true;
                        sp.BorderWidth = 0;
                    }
                }
                else if (prop.Equals("padding".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    ParsePaddingShorthand(val, fontPx, ref sp);
                }
                else if (prop.Equals("padding-left".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                         prop.Equals("padding-right".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseLength(val, fontPx, 16f, out int px, out float pct) && pct <= 0f)
                    {
                        sp.HasPadX = true;
                        sp.PadX = Math.Max(0, px);
                    }
                }
                else if (prop.Equals("padding-top".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                         prop.Equals("padding-bottom".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseLength(val, fontPx, 16f, out int py, out float pct) && pct <= 0f)
                    {
                        sp.HasPadY = true;
                        sp.PadY = Math.Max(0, py);
                    }
                }
                else if (prop.Equals("width".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseLength(val, fontPx, 16f, out int wPx, out float wPct))
                    {
                        sp.HasWidth = true;
                        sp.WidthPx = Math.Max(0, wPx);
                        sp.WidthPercent = wPct;
                    }
                }
                else if (prop.Equals("height".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseLength(val, fontPx, 16f, out int hPx, out float hPct) && hPct <= 0f)
                    {
                        sp.HasHeight = true;
                        sp.HeightPx = Math.Max(0, hPx);
                    }
                }
                else if (prop.Equals("text-align".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseAlign(val, out WebTableAlign al)) { sp.HasAlign = true; sp.Align = al; }
                }
                else if (prop.Equals("vertical-align".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseVAlign(val, out WebTableVAlign va)) { sp.HasVAlign = true; sp.VAlign = va; }
                }
                else if (prop.Equals("font-size".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseLength(val, fontPx, 16f, out int fPx, out float pct) && pct <= 0f)
                    {
                        sp.HasFont = true;
                        sp.Font = MapFont(fPx);
                    }
                }
                else if (prop.Equals("font-weight".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (val.Equals("bold".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        val.Equals("bolder".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                        (TryParseInt(val, out int fw) && fw >= 600))
                    {
                        sp.HasBold = true;
                        sp.Bold = true;
                    }
                    else if (val.Equals("normal".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        sp.HasBold = true;
                        sp.Bold = false;
                    }
                }
                else if (prop.Equals("white-space".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (val.Equals("nowrap".AsSpan(), StringComparison.OrdinalIgnoreCase)) { sp.HasNoWrap = true; sp.NoWrap = true; }
                    else if (val.Equals("pre".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                             val.Equals("pre-wrap".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        sp.HasPre = true; sp.Pre = true;
                    }
                    else if (val.Equals("normal".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        sp.HasNoWrap = true; sp.NoWrap = false;
                        sp.HasPre = true; sp.Pre = false;
                    }
                }
                else if (prop.Equals("caption-side".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    sp.HasCaptionBottom = true;
                    sp.CaptionBottom = val.Equals("bottom".AsSpan(), StringComparison.OrdinalIgnoreCase);
                }
            }

            _ = defaultPad;
            return sp;
        }

        private static void ParseBorderShorthand(ReadOnlySpan<char> val, float fontPx, ref StyleProps sp)
        {
            if (val.Equals("none".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                val.Equals("0".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                sp.HasBorderWidth = true;
                sp.BorderWidth = 0;
                return;
            }
            int pos = 0;
            bool sawWidth = false;
            bool sawNone = false;
            while (pos < val.Length)
            {
                ReadOnlySpan<char> tok = NextCssToken(val, ref pos);
                if (tok.IsEmpty) break;
                if (tok.Equals("none".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                    tok.Equals("hidden".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    sawNone = true;
                }
                else if (tok.Equals("thin".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    sp.HasBorderWidth = true; sp.BorderWidth = 1; sawWidth = true;
                }
                else if (tok.Equals("medium".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    sp.HasBorderWidth = true; sp.BorderWidth = 2; sawWidth = true;
                }
                else if (tok.Equals("thick".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    sp.HasBorderWidth = true; sp.BorderWidth = 3; sawWidth = true;
                }
                else if (TryParseLength(tok, fontPx, 16f, out int bw, out float pct) && pct <= 0f)
                {
                    sp.HasBorderWidth = true;
                    sp.BorderWidth = Math.Max(0, Math.Min(16, bw));
                    sawWidth = true;
                }
                else if (TryParseColorSpan(tok, out uint bc))
                {
                    sp.HasBorderColor = true;
                    sp.BorderColor = bc;
                }
            }
            if (sawNone)
            {
                sp.HasBorderWidth = true;
                sp.BorderWidth = 0;
            }
            else if (!sawWidth && (sp.HasBorderColor || val.IndexOf("solid".AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0))
            {
                if (!sp.HasBorderWidth)
                {
                    sp.HasBorderWidth = true;
                    sp.BorderWidth = 1;
                }
            }
        }

        private static void ParsePaddingShorthand(ReadOnlySpan<char> val, float fontPx, ref StyleProps sp)
        {
            int pos = 0;
            int count = 0;
            int v0 = 0, v1 = 0;
            while (pos < val.Length && count < 4)
            {
                ReadOnlySpan<char> tok = NextCssToken(val, ref pos);
                if (tok.IsEmpty) break;
                if (!TryParseLength(tok, fontPx, 16f, out int px, out float pct) || pct > 0f) return;
                if (count == 0) v0 = Math.Max(0, px);
                else if (count == 1) v1 = Math.Max(0, px);
                count++;
            }
            if (count == 1)
            {
                sp.HasPadX = true; sp.PadX = v0;
                sp.HasPadY = true; sp.PadY = v0;
            }
            else if (count >= 2)
            {
                sp.HasPadY = true; sp.PadY = v0;
                sp.HasPadX = true; sp.PadX = v1;
            }
        }

        private static ReadOnlySpan<char> NextCssToken(ReadOnlySpan<char> s, ref int pos)
        {
            while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
            if (pos >= s.Length) return ReadOnlySpan<char>.Empty;
            int start = pos;
            int parens = 0;
            while (pos < s.Length)
            {
                char c = s[pos];
                if (c == '(') parens++;
                else if (c == ')' && parens > 0) parens--;
                else if (parens == 0 && char.IsWhiteSpace(c)) break;
                pos++;
            }
            return s.Slice(start, pos - start);
        }

        private static int IndexOfTopLevel(ReadOnlySpan<char> s, int start, char target)
        {
            int parens = 0;
            for (int i = start; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '(') parens++;
                else if (c == ')' && parens > 0) parens--;
                else if (parens == 0 && c == target) return i;
            }
            return -1;
        }

        private static bool TryExtractColorToken(ReadOnlySpan<char> val, out uint argb)
        {
            if (TryParseColorSpan(val, out argb)) return true;
            int pos = 0;
            while (pos < val.Length)
            {
                ReadOnlySpan<char> tok = NextCssToken(val, ref pos);
                if (tok.IsEmpty) break;
                if (TryParseColorSpan(tok, out argb)) return true;
            }
            argb = 0;
            return false;
        }

        private static bool TryParseAlign(ReadOnlySpan<char> v, out WebTableAlign align)
        {
            ReadOnlySpan<char> t = v.Trim();
            if (t.Equals("center".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                t.Equals("middle".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                align = WebTableAlign.Center;
                return true;
            }
            if (t.Equals("right".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                t.Equals("end".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                align = WebTableAlign.Right;
                return true;
            }
            if (t.Equals("left".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                t.Equals("start".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                align = WebTableAlign.Left;
                return true;
            }
            align = WebTableAlign.Left;
            return false;
        }

        private static bool TryParseVAlign(ReadOnlySpan<char> v, out WebTableVAlign valign)
        {
            ReadOnlySpan<char> t = v.Trim();
            if (t.Equals("top".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                t.Equals("text-top".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                valign = WebTableVAlign.Top;
                return true;
            }
            if (t.Equals("bottom".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                t.Equals("text-bottom".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                valign = WebTableVAlign.Bottom;
                return true;
            }
            if (t.Equals("middle".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                t.Equals("center".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                t.Equals("baseline".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                valign = WebTableVAlign.Middle;
                return true;
            }
            valign = WebTableVAlign.Middle;
            return false;
        }

        private static WebFont MapFont(float px)
        {
            if (px < 12f) return WebFont.Small;
            if (px < 17.5f) return WebFont.Body;
            if (px < 25f) return WebFont.Subheading;
            return WebFont.Heading;
        }

        private static bool TryParseLength(ReadOnlySpan<char> raw, float fontPx, float rootPx, out int px, out float percent)
        {
            px = 0;
            percent = 0f;
            ReadOnlySpan<char> s = raw.Trim();
            if (s.IsEmpty) return false;
            if (s.Equals("auto".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                s.Equals("none".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return false;

            int u = s.Length;
            while (u > 0 && (char.IsLetter(s[u - 1]) || s[u - 1] == '%')) u--;
            if (u == 0 || !TryParseDoubleSpan(s.Slice(0, u), out double num))
                return false;

            ReadOnlySpan<char> unit = s.Slice(u);
            if (unit.IsEmpty || unit.Equals("px".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                px = (int)Math.Round(num);
                return true;
            }
            if (unit.Equals("%".AsSpan(), StringComparison.Ordinal))
            {
                percent = (float)Math.Max(0.0, num);
                return true;
            }
            if (unit.Equals("em".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                px = (int)Math.Round(num * fontPx);
                return true;
            }
            if (unit.Equals("rem".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                px = (int)Math.Round(num * rootPx);
                return true;
            }
            if (unit.Equals("pt".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                px = (int)Math.Round(num * 4.0 / 3.0);
                return true;
            }
            return false;
        }

        private static bool TryParseInt(ReadOnlySpan<char> s, out int val)
        {
            val = 0;
            ReadOnlySpan<char> t = s.Trim();
            if (t.IsEmpty) return false;
            int i = 0;
            bool neg = false;
            if (t[0] == '-') { neg = true; i = 1; }
            else if (t[0] == '+') i = 1;
            if (i >= t.Length) return false;
            long acc = 0;
            for (; i < t.Length; i++)
            {
                char c = t[i];
                if (c < '0' || c > '9') return false;
                acc = acc * 10 + (c - '0');
                if (acc > int.MaxValue) acc = int.MaxValue;
            }
            val = neg ? -(int)acc : (int)acc;
            return true;
        }

        private static bool TryParseDoubleSpan(ReadOnlySpan<char> s, out double val)
        {
            val = 0;
            ReadOnlySpan<char> t = s.Trim();
            if (t.IsEmpty) return false;
            int i = 0;
            bool neg = false;
            if (t[0] == '-') { neg = true; i = 1; }
            else if (t[0] == '+') i = 1;
            if (i >= t.Length) return false;

            double acc = 0;
            bool anyDigit = false;
            while (i < t.Length && t[i] >= '0' && t[i] <= '9')
            {
                anyDigit = true;
                acc = acc * 10.0 + (t[i] - '0');
                i++;
            }
            if (i < t.Length && t[i] == '.')
            {
                i++;
                double scale = 0.1;
                while (i < t.Length && t[i] >= '0' && t[i] <= '9')
                {
                    anyDigit = true;
                    acc += (t[i] - '0') * scale;
                    scale *= 0.1;
                    i++;
                }
            }
            if (!anyDigit || i != t.Length) return false;
            val = neg ? -acc : acc;
            return true;
        }

        private static bool TryParseColor(string value, out uint argb)
            => string.IsNullOrEmpty(value) ? (argb = 0) != 0 : TryParseColorSpan(value.AsSpan(), out argb);

        private static bool TryParseColorSpan(ReadOnlySpan<char> raw, out uint argb)
        {
            argb = 0;
            ReadOnlySpan<char> v = raw.Trim();
            if (v.IsEmpty) return false;

            if (v[0] == '#')
            {
                ReadOnlySpan<char> h = v.Slice(1);
                if (h.Length == 3 || h.Length == 4)
                {
                    if (!TryHex(h, out uint x)) return false;
                    uint r3 = (x >> (h.Length == 4 ? 12 : 8)) & 0xF;
                    uint g3 = (x >> (h.Length == 4 ? 8 : 4)) & 0xF;
                    uint b3 = (x >> (h.Length == 4 ? 4 : 0)) & 0xF;
                    uint a3 = h.Length == 4 ? (x & 0xF) * 17 : 255;
                    argb = (a3 << 24) | (r3 * 17 << 16) | (g3 * 17 << 8) | (b3 * 17);
                    return true;
                }
                if (h.Length == 6)
                {
                    if (!TryHex(h, out uint x)) return false;
                    argb = 0xFF000000 | x;
                    return true;
                }
                if (h.Length == 8)
                {
                    if (!TryHex(h, out uint x)) return false;
                    argb = ((x & 0xFF) << 24) | (x >> 8);
                    return true;
                }
                return false;
            }

            if (v.StartsWith("rgb(".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                v.StartsWith("rgba(".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                int open = v.IndexOf('(');
                int close = v.LastIndexOf(')');
                if (open < 0 || close <= open) return false;
                ReadOnlySpan<char> inner = v.Slice(open + 1, close - open - 1);
                return TryParseRgbInner(inner, out argb);
            }

            if (v.Equals("transparent".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                argb = 0;
                return true;
            }

            return TryNamedColor(v, out argb);
        }

        private static bool TryParseRgbInner(ReadOnlySpan<char> inner, out uint argb)
        {
            argb = 0;
            uint[] comps = new uint[4];
            comps[3] = 255;
            int count = 0;
            int i = 0;
            while (i < inner.Length && count < 4)
            {
                while (i < inner.Length && (char.IsWhiteSpace(inner[i]) || inner[i] == ',' || inner[i] == '/')) i++;
                if (i >= inner.Length) break;
                int start = i;
                while (i < inner.Length && !char.IsWhiteSpace(inner[i]) && inner[i] != ',' && inner[i] != '/') i++;
                ReadOnlySpan<char> tok = inner.Slice(start, i - start);
                bool pct = tok.EndsWith("%".AsSpan(), StringComparison.Ordinal);
                if (pct) tok = tok.Slice(0, tok.Length - 1);
                if (!TryParseDoubleSpan(tok, out double val)) return false;
                if (count < 3)
                {
                    double scaled = pct ? val * 2.55 : val;
                    comps[count] = (uint)Math.Max(0, Math.Min(255, (int)Math.Round(scaled)));
                }
                else
                {
                    double scaled = pct ? val * 2.55 : val * 255.0;
                    comps[3] = (uint)Math.Max(0, Math.Min(255, (int)Math.Round(scaled)));
                }
                count++;
            }
            if (count < 3) return false;
            argb = (comps[3] << 24) | (comps[0] << 16) | (comps[1] << 8) | comps[2];
            return true;
        }

        private static bool TryHex(ReadOnlySpan<char> hex, out uint result)
        {
            result = 0;
            if (hex.IsEmpty) return false;
            for (int i = 0; i < hex.Length; i++)
            {
                char c = hex[i];
                uint d;
                if (c >= '0' && c <= '9') d = (uint)(c - '0');
                else if (c >= 'a' && c <= 'f') d = (uint)(c - 'a' + 10);
                else if (c >= 'A' && c <= 'F') d = (uint)(c - 'A' + 10);
                else return false;
                result = (result << 4) | d;
            }
            return true;
        }

        private static readonly Dictionary<string, uint> BasicNamedColors = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
        {
            { "black", 0xFF000000 }, { "white", 0xFFFFFFFF }, { "red", 0xFFFF0000 }, { "green", 0xFF008000 },
            { "blue", 0xFF0000FF }, { "yellow", 0xFFFFFF00 }, { "cyan", 0xFF00FFFF }, { "aqua", 0xFF00FFFF },
            { "magenta", 0xFFFF00FF }, { "fuchsia", 0xFFFF00FF }, { "gray", 0xFF808080 }, { "grey", 0xFF808080 },
            { "lightgray", 0xFFD3D3D3 }, { "lightgrey", 0xFFD3D3D3 }, { "darkgray", 0xFFA9A9A9 }, { "darkgrey", 0xFFA9A9A9 },
            { "silver", 0xFFC0C0C0 }, { "maroon", 0xFF800000 }, { "olive", 0xFF808000 }, { "lime", 0xFF00FF00 },
            { "teal", 0xFF008080 }, { "navy", 0xFF000080 }, { "purple", 0xFF800080 }, { "orange", 0xFFFFA500 },
            { "pink", 0xFFFFC0CB }, { "brown", 0xFFA52A2A }, { "gold", 0xFFFFD700 }, { "beige", 0xFFF5F5DC },
            { "ivory", 0xFFFFFFF0 }, { "wheat", 0xFFF5DEB3 }, { "lightblue", 0xFFADD8E6 }, { "lightgreen", 0xFF90EE90 },
            { "lightyellow", 0xFFFFFFE0 }, { "whitesmoke", 0xFFF5F5F5 }, { "gainsboro", 0xFFDCDCDC }, { "aliceblue", 0xFFF0F8FF }
        };

        private static bool TryNamedColor(ReadOnlySpan<char> name, out uint argb)
        {
            // Fast path without allocating string for non-alpha names.
            if (name.Length > 32) { argb = 0; return false; }
            return BasicNamedColors.TryGetValue(name.ToString(), out argb);
        }

        private static uint BlendOver(uint color, uint background)
        {
            uint a = color >> 24;
            if (a >= 255) return color;
            if (a == 0) return background;
            uint inv = 255 - a;
            uint r = ((((color >> 16) & 0xFF) * a + ((background >> 16) & 0xFF) * inv) / 255) & 0xFF;
            uint g = ((((color >> 8) & 0xFF) * a + ((background >> 8) & 0xFF) * inv) / 255) & 0xFF;
            uint b = (((color & 0xFF) * a + (background & 0xFF) * inv) / 255) & 0xFF;
            return 0xFF000000 | (r << 16) | (g << 8) | b;
        }

        private static int SpaceWidth(IWebTextMeasurer m, WebFont font) => Math.Max(3, m.Width(" ", font));

        private static int MeasureWordSafe(string text, WebFont font, IWebTextMeasurer m, StringBuilder sb)
            => string.IsNullOrEmpty(text) ? 0 : m.Width(ToDisplayableFast(text, 0, text.Length, sb), font);

        private static int MeasureSlice(string text, int start, int len, WebFont font, IWebTextMeasurer m, StringBuilder sb)
        {
            if (len <= 0) return 0;
            if (start == 0 && len == text.Length && AllDisplayable(text, 0, len))
                return m.Width(text, font);
            return m.Width(ToDisplayableFast(text, start, len, sb), font);
        }

        private static bool AllDisplayable(string s, int start, int len)
        {
            int end = start + len;
            for (int i = start; i < end; i++)
            {
                if (!WebText.IsDisplayable(s[i]))
                    return false;
            }
            return true;
        }

        private static string ToDisplayableFast(string s, int start, int len, StringBuilder sb)
        {
            if (len <= 0) return string.Empty;
            string slice = start == 0 && len == s.Length ? s : s.Substring(start, len);
            if (AllDisplayable(slice, 0, slice.Length))
                return slice;
            _ = sb;
            return WebText.ToDisplayable(slice);
        }

        private static int EstimateControlWidth(HtmlNode node, WebFont font, IWebTextMeasurer m, StringBuilder sb)
        {
            string lbl = node.GetAttribute("value");
            if (string.IsNullOrEmpty(lbl)) lbl = node.InnerText();
            if (string.IsNullOrEmpty(lbl)) return 64;
            return MeasureWordSafe("[" + lbl + "]", font, m, sb);
        }
    }
}
