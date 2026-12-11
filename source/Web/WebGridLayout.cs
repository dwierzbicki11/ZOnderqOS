#nullable disable
using System;
using System.Collections.Generic;

namespace ZonderqOS.Web
{
    public sealed partial class WebLayoutEngine
    {
        private const int MaxGridRows = 400;

        private struct GridTrack
        {
            public byte Kind;     // 0 fixed (Size px), 1 flexible (Size fr, Min px), 2 sized by content (Min..Max px)
            public float Size;
            public int Min, Max;
        }

        private static GridTrack ContentTrack() => new GridTrack { Kind = 2, Min = 0, Max = int.MaxValue };

        private static bool ParseTrack(string t, float fp, int basis, out GridTrack tr)
        {
            tr = ContentTrack();
            if (t.StartsWith("minmax(", StringComparison.Ordinal) && t.EndsWith(")", StringComparison.Ordinal))
            {
                List<string> a = CssLen.SplitTop(t.Substring(7, t.Length - 8), ',');
                if (a.Count != 2) return false;
                int min = CssLen.TryPx(a[0], fp, basis, out int mpx) ? Math.Max(0, mpx) : 0;
                if (a[1].EndsWith("fr", StringComparison.Ordinal) && CssValues.Number(a[1].Substring(0, a[1].Length - 2), out float fr) && fr >= 0)
                {
                    tr.Kind = 1; tr.Size = fr; tr.Min = min;
                }
                else
                {
                    tr.Min = min;
                    tr.Max = CssLen.TryPx(a[1], fp, basis, out int xpx) ? Math.Max(min, xpx) : int.MaxValue;
                }
                return true;
            }
            if (t.EndsWith("fr", StringComparison.Ordinal) && CssValues.Number(t.Substring(0, t.Length - 2), out float f) && f >= 0)
            {
                tr.Kind = 1; tr.Size = f;
                return true;
            }
            if (CssLen.TryPx(t, fp, basis, out int px))
            {
                tr.Kind = 0; tr.Size = Math.Max(0, px);
                return true;
            }
            return t == "auto" || t == "min-content" || t == "max-content" || t.StartsWith("fit-content(", StringComparison.Ordinal);
        }

        /// <summary>
        /// Parses a track list into <paramref name="list"/> (at most 64 tracks). For auto-fill/auto-fit
        /// <paramref name="fillWidth"/> says how many fit (negative: assume 3).
        /// </summary>
        private static void ParseTracks(string spec, float fp, int basis, int fillWidth, int gap, List<GridTrack> list, int itemCount)
        {
            if (string.IsNullOrEmpty(spec) || spec == "none") return;
            foreach (string t in CssLen.SplitSpaces(spec))
            {
                if (list.Count >= MaxGridTracks) return;
                if (t[0] == '[') continue;
                if (t.StartsWith("repeat(", StringComparison.Ordinal) && t.EndsWith(")", StringComparison.Ordinal))
                {
                    List<string> a = CssLen.SplitTop(t.Substring(7, t.Length - 8), ',');
                    if (a.Count != 2) continue;
                    var unit = new List<GridTrack>();
                    foreach (string u in CssLen.SplitSpaces(a[1]))
                    {
                        if (u[0] == '[') continue;
                        if (!ParseTrack(u, fp, basis, out GridTrack ut)) continue;
                        unit.Add(ut);
                    }
                    if (unit.Count == 0) continue;
                    int times;
                    bool fit = a[0] == "auto-fit";
                    if (a[0] == "auto-fill" || fit)
                    {
                        if (fillWidth < 0) times = 3;
                        else
                        {
                            long size = 0;
                            foreach (GridTrack ut in unit) size += ut.Kind == 0 ? (long)ut.Size : ut.Min;
                            size += (long)gap * (unit.Count - 1);
                            times = (int)Math.Max(1, (fillWidth + gap) / Math.Max(1, size + gap));
                            if (fit && itemCount > 0) times = Math.Min(times, Math.Max(1, (itemCount + unit.Count - 1) / unit.Count));
                        }
                    }
                    else if (!CssValues.Number(a[0], out float tf)) continue;
                    else times = (int)Math.Max(0, Math.Min(tf, MaxGridTracks));
                    for (int k = 0; k < times && list.Count < MaxGridTracks; k++)
                        foreach (GridTrack ut in unit)
                            if (list.Count < MaxGridTracks) list.Add(ut);
                    continue;
                }
                if (ParseTrack(t, fp, basis, out GridTrack tr)) list.Add(tr);
                else list.Add(ContentTrack());
            }
        }

        private static int CountTracks(string spec)
        {
            if (string.IsNullOrEmpty(spec)) return 1;
            var l = new List<GridTrack>();
            ParseTracks(spec, 16, -1, -1, 0, l, 0);
            return l.Count;
        }

        private static bool LineNumber(string s, int explicitLines, out int line)
        {
            line = 0;
            if (!CssValues.Number(s, out float f)) return false;
            int n = (int)f;
            if (n == 0) return false;
            line = n > 0 ? n : explicitLines + 2 + n;
            return line >= 1;
        }

        /// <summary>grid-column / grid-row: start (0-based, -1 = auto) and span.</summary>
        private static void ParseLines(string spec, int explicitCount, out int start, out int span)
        {
            start = -1;
            span = 1;
            if (string.IsNullOrEmpty(spec)) return;
            List<string> parts = CssLen.SplitTop(spec, '/');
            if (parts.Count == 0) return;
            string a = parts[0], b = parts.Count > 1 ? parts[1] : null;
            int aLine = 0, bLine = 0, aSpan = 0, bSpan = 0;
            if (a.StartsWith("span ", StringComparison.Ordinal) && CssValues.Number(a.Substring(5).Trim(), out float sa)) aSpan = (int)sa;
            else LineNumber(a, explicitCount, out aLine);
            if (b != null)
            {
                if (b.StartsWith("span ", StringComparison.Ordinal) && CssValues.Number(b.Substring(5).Trim(), out float sb)) bSpan = (int)sb;
                else LineNumber(b, explicitCount, out bLine);
            }
            if (aLine > 0)
            {
                start = aLine - 1;
                if (bSpan > 0) span = bSpan;
                else if (bLine > 0) { span = bLine - aLine; if (span < 1) { start = Math.Max(0, bLine - 1); span = Math.Max(1, aLine - bLine); } }
            }
            else if (aSpan > 0)
            {
                span = aSpan;
                if (bLine > 0) { start = Math.Max(0, bLine - 1 - span); }
            }
            else if (bLine > 0)
            {
                start = Math.Max(0, bLine - 2);
            }
            span = Math.Max(1, Math.Min(span, MaxGridTracks));
        }

        // Named areas: grid-template-areas rows of cell names.
        private sealed class GridAreas
        {
            public readonly List<string> Names = new List<string>();
            public readonly List<int[]> Rects = new List<int[]>();   // r0, c0, r1, c1 (inclusive)
            public int Rows, Cols;
            public int[] Find(string name)
            {
                for (int i = 0; i < Names.Count; i++) if (Names[i] == name) return Rects[i];
                return null;
            }
        }

        private static GridAreas ParseAreas(string spec)
        {
            if (string.IsNullOrEmpty(spec) || spec == "none") return null;
            var g = new GridAreas();
            int i = 0, row = 0;
            while (i < spec.Length && row < MaxGridTracks)
            {
                char q = spec[i];
                if (q != '"' && q != '\'') { i++; continue; }
                int end = spec.IndexOf(q, i + 1);
                if (end < 0) break;
                List<string> cells = CssLen.SplitSpaces(spec.Substring(i + 1, end - i - 1).Trim());
                g.Cols = Math.Max(g.Cols, Math.Min(cells.Count, MaxGridTracks));
                for (int c = 0; c < cells.Count && c < MaxGridTracks; c++)
                {
                    string name = cells[c];
                    if (name[0] == '.') continue;
                    int[] rc = g.Find(name);
                    if (rc == null)
                    {
                        if (g.Names.Count >= 64) continue;
                        g.Names.Add(name);
                        g.Rects.Add(new[] { row, c, row, c });
                    }
                    else
                    {
                        rc[0] = Math.Min(rc[0], row); rc[1] = Math.Min(rc[1], c);
                        rc[2] = Math.Max(rc[2], row); rc[3] = Math.Max(rc[3], c);
                    }
                }
                row++;
                i = end + 1;
            }
            g.Rows = row;
            return g.Names.Count > 0 ? g : null;
        }

        private sealed class Occupancy
        {
            public readonly List<ulong> Rows = new List<ulong>();
            public int Cols;
            private static ulong Mask(int c, int span) => (span >= 64 ? ulong.MaxValue : ((1UL << span) - 1)) << c;
            public bool Fits(int r, int c, int rs, int cs)
            {
                if (c + cs > Cols) return false;
                ulong m = Mask(c, cs);
                for (int k = r; k < r + rs; k++)
                    if (k < Rows.Count && (Rows[k] & m) != 0) return false;
                return true;
            }
            public void Mark(int r, int c, int rs, int cs)
            {
                ulong m = Mask(c, Math.Min(cs, Math.Max(0, 64 - c)));
                for (int k = r; k < r + rs && k < MaxGridRows; k++)
                {
                    while (Rows.Count <= k) Rows.Add(0);
                    Rows[k] |= m;
                }
            }
        }

        private void LayoutGrid(CssComputed cs, CssFlexData fx, List<FlexItem> items, int l, int r, int top)
        {
            int W = r - l;
            float fp = cs.FontPx;
            int cg = fx.ColGap, rg = fx.RowGap;

            var cols = new List<GridTrack>();
            var rowSpecs = new List<GridTrack>();
            ParseTracks(fx.Columns, fp, W, W, cg, cols, items.Count);
            ParseTracks(fx.Rows, fp, -1, -1, rg, rowSpecs, 0);
            GridAreas areas = ParseAreas(fx.Areas);
            if (cols.Count == 0) cols.Add(ContentTrack());
            int explicitCols = cols.Count, explicitRows = Math.Max(rowSpecs.Count, areas?.Rows ?? 0);

            // ---- placement ----
            var occ = new Occupancy { Cols = Math.Max(cols.Count, areas?.Cols ?? 0) };
            int maxCol = occ.Cols;
            var cstart = new int[items.Count];
            var rstart = new int[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                FlexItem it = items[i];
                int cs0 = -1, csp = 1, rs0 = -1, rsp = 1;
                string area = it.Fx.GridArea;
                if (area != null)
                {
                    List<string> ap = CssLen.SplitTop(area, '/');
                    int[] rc = ap.Count == 1 && areas != null ? areas.Find(ap[0]) : null;
                    if (rc != null) { rs0 = rc[0]; cs0 = rc[1]; rsp = rc[2] - rc[0] + 1; csp = rc[3] - rc[1] + 1; }
                    else if (ap.Count >= 2)
                    {
                        // row-start / column-start / row-end / column-end
                        string rspec = ap[0] + (ap.Count > 2 ? " / " + ap[2] : string.Empty);
                        string cspec = ap[1] + (ap.Count > 3 ? " / " + ap[3] : string.Empty);
                        ParseLines(rspec, explicitRows, out rs0, out rsp);
                        ParseLines(cspec, explicitCols, out cs0, out csp);
                    }
                }
                else
                {
                    ParseLines(it.Fx.GridColumn, explicitCols, out cs0, out csp);
                    ParseLines(it.Fx.GridRow, explicitRows, out rs0, out rsp);
                }
                csp = Math.Min(csp, MaxGridTracks);
                if (cs0 >= MaxGridTracks) cs0 = -1;
                if (cs0 >= 0) { cs0 = Math.Min(cs0, MaxGridTracks - 1); csp = Math.Min(csp, MaxGridTracks - cs0); }
                if (rs0 >= MaxGridRows) rs0 = -1;
                rsp = Math.Min(rsp, 64);
                it.ColSpan = csp; it.RowSpan = rsp;
                it.Col = cs0; it.Row = rs0;
                if (cs0 >= 0) maxCol = Math.Max(maxCol, cs0 + csp);
                else maxCol = Math.Max(maxCol, Math.Min(csp, MaxGridTracks));
            }
            maxCol = Math.Min(maxCol, MaxGridTracks);
            while (cols.Count < maxCol)
            {
                GridTrack at = ContentTrack();
                if (!string.IsNullOrEmpty(fx.AutoColumns))
                {
                    var tmp = new List<GridTrack>();
                    ParseTracks(fx.AutoColumns, fp, W, -1, cg, tmp, 0);
                    if (tmp.Count > 0) at = tmp[(cols.Count - explicitCols) % tmp.Count];
                }
                cols.Add(at);
            }
            occ.Cols = cols.Count;
            // Items with both lines first, then the others in order.
            for (int i = 0; i < items.Count; i++)
            {
                FlexItem it = items[i];
                it.ColSpan = Math.Min(it.ColSpan, cols.Count);
                if (it.Col >= 0 && it.Row >= 0)
                {
                    it.Col = Math.Min(it.Col, cols.Count - it.ColSpan);
                    occ.Mark(it.Row, it.Col, it.RowSpan, it.ColSpan);
                }
            }
            int curR = 0, curC = 0;
            foreach (FlexItem it in items)
            {
                if (it.Col >= 0 && it.Row >= 0) continue;
                int span = it.ColSpan, rs = it.RowSpan;
                if (it.Col >= 0)
                {
                    it.Col = Math.Min(it.Col, cols.Count - span);
                    int rr = fx.AutoFlowDense ? 0 : curR;
                    if (!fx.AutoFlowDense && it.Col < curC) rr++;
                    while (rr < MaxGridRows - 1 && !occ.Fits(rr, it.Col, rs, span)) rr++;
                    it.Row = rr;
                    if (!fx.AutoFlowDense) { curR = rr; curC = it.Col + span; }
                }
                else if (it.Row >= 0)
                {
                    int cc = 0;
                    while (cc + span <= cols.Count && !occ.Fits(it.Row, cc, rs, span)) cc++;
                    it.Col = cc + span <= cols.Count ? cc : 0;
                }
                else
                {
                    int rr = fx.AutoFlowDense ? 0 : curR, cc = fx.AutoFlowDense ? 0 : curC;
                    bool found = false;
                    for (; rr < MaxGridRows - 1 && !found; rr++, cc = 0)
                    {
                        for (; cc + span <= cols.Count; cc++)
                            if (occ.Fits(rr, cc, rs, span)) { found = true; break; }
                        if (found) break;
                    }
                    if (!found) { rr = MaxGridRows - 1; cc = 0; }
                    it.Row = rr; it.Col = cc;
                    if (!fx.AutoFlowDense) { curR = rr; curC = cc + span; }
                }
                occ.Mark(it.Row, it.Col, rs, span);
            }
            int nRows = Math.Max(explicitRows, 1);
            foreach (FlexItem it in items) nRows = Math.Max(nRows, Math.Min(MaxGridRows, it.Row + it.RowSpan));

            // ---- column sizes ----
            int n = cols.Count;
            var colW = new double[n];
            int avail = W - cg * (n - 1);
            bool anyFr = false;
            var content = new int[n];
            bool needContent = false;
            for (int i = 0; i < n; i++)
            {
                if (cols[i].Kind == 2 || (cols[i].Kind == 1 && false)) needContent = true;
                if (cols[i].Kind == 1) anyFr = true;
            }
            if (needContent)
            {
                // Max-content of items in auto columns; spanning items add to the spanned auto columns.
                foreach (FlexItem it in items)
                {
                    bool touches = false;
                    for (int c = it.Col; c < it.Col + it.ColSpan && c < n; c++) if (cols[c].Kind == 2) touches = true;
                    if (!touches) continue;
                    int need = Math.Min(avail, ItemContentWidth(it) + it.MarginL + it.MarginR);
                    if (it.ColSpan == 1) { content[it.Col] = Math.Max(content[it.Col], need); continue; }
                    int have = cg * (it.ColSpan - 1), autos = 0;
                    for (int c = it.Col; c < it.Col + it.ColSpan && c < n; c++)
                    {
                        if (cols[c].Kind == 2) { have += content[c]; autos++; }
                        else have += cols[c].Kind == 0 ? (int)cols[c].Size : cols[c].Min;
                    }
                    if (autos > 0 && need > have)
                    {
                        int add = (need - have + autos - 1) / autos;
                        for (int c = it.Col; c < it.Col + it.ColSpan && c < n; c++)
                            if (cols[c].Kind == 2) content[c] += add;
                    }
                }
            }
            double fixedSum = 0;
            int autoCount = 0;
            for (int i = 0; i < n; i++)
            {
                GridTrack t = cols[i];
                if (t.Kind == 0) colW[i] = t.Size;
                else if (t.Kind == 2)
                {
                    colW[i] = Math.Max(t.Min, Math.Min(t.Max, content[i]));
                    autoCount++;
                }
                else colW[i] = t.Min;
                if (t.Kind != 1) fixedSum += colW[i];
            }
            if (!anyFr && fixedSum > avail && autoCount > 0)
            {
                // Too wide: shrink the content-sized columns, but not below a word or two.
                double autoSum = 0;
                for (int i = 0; i < n; i++) if (cols[i].Kind == 2) autoSum += colW[i];
                double target = Math.Max(24.0 * autoCount, autoSum - (fixedSum - avail));
                for (int i = 0; i < n; i++)
                    if (cols[i].Kind == 2 && autoSum > 0) colW[i] = Math.Max(Math.Min(colW[i], 24), colW[i] * target / autoSum);
                fixedSum = 0;
                for (int i = 0; i < n; i++) fixedSum += colW[i];
            }
            if (anyFr)
            {
                double leftover = Math.Max(0, avail - fixedSum);
                var frozen = new bool[n];
                double frAvail = leftover;
                for (int pass = 0; pass <= n; pass++)
                {
                    double frTotal = 0;
                    for (int i = 0; i < n; i++) if (cols[i].Kind == 1 && !frozen[i]) frTotal += cols[i].Size;
                    if (frTotal <= 0) break;
                    double per = frAvail / Math.Max(frTotal, 1.0);
                    bool changed = false;
                    for (int i = 0; i < n; i++)
                    {
                        if (cols[i].Kind != 1 || frozen[i]) continue;
                        double w = per * cols[i].Size;
                        if (w < cols[i].Min) { frozen[i] = true; colW[i] = cols[i].Min; frAvail -= cols[i].Min; changed = true; }
                        else colW[i] = w;
                    }
                    if (!changed) break;
                }
            }
            else if (autoCount > 0 && fixedSum < avail)
            {
                // No fr tracks: content-sized columns share the free space (justify-content: normal stretches them).
                double free = avail - fixedSum;
                for (int pass = 0; pass < 4 && free > 0.5; pass++)
                {
                    int open = 0;
                    for (int i = 0; i < n; i++) if (cols[i].Kind == 2 && colW[i] < cols[i].Max) open++;
                    if (open == 0) break;
                    double each = free / open;
                    free = 0;
                    for (int i = 0; i < n; i++)
                    {
                        if (cols[i].Kind != 2 || colW[i] >= cols[i].Max) continue;
                        double room = cols[i].Max == int.MaxValue ? each : Math.Min(each, cols[i].Max - colW[i]);
                        colW[i] += room;
                        free += each - room;
                    }
                }
            }
            var colX = new int[n];
            var colWi = new int[n];
            double total = cg * (n - 1);
            for (int i = 0; i < n; i++) total += colW[i];
            int startX = 0, between = 0;
            if (!anyFr && autoCount == 0 && total < W)
            {
                int jk = fx.Justify;
                Distribute(jk, (int)(W - total), n, out startX, out between);
            }
            double xacc = l + startX;
            for (int i = 0; i < n; i++)
            {
                colX[i] = (int)Math.Round(xacc);
                colWi[i] = (int)Math.Round(xacc + colW[i]) - colX[i];
                xacc += colW[i] + cg + between;
            }

            // ---- rows ----
            var rowTrack = new GridTrack[nRows];
            var autoRows = new List<GridTrack>();
            if (!string.IsNullOrEmpty(fx.AutoRows)) ParseTracks(fx.AutoRows, fp, -1, -1, rg, autoRows, 0);
            for (int i = 0; i < nRows; i++)
                rowTrack[i] = i < rowSpecs.Count ? rowSpecs[i] : autoRows.Count > 0 ? autoRows[(i - rowSpecs.Count) % autoRows.Count] : ContentTrack();

            // Items by start row and by end row (linked lists, stable).
            var startHead = new int[nRows]; var endHead = new int[nRows];
            var nextStart = new int[items.Count]; var nextEnd = new int[items.Count];
            for (int i = 0; i < nRows; i++) { startHead[i] = -1; endHead[i] = -1; }
            for (int i = items.Count - 1; i >= 0; i--)
            {
                FlexItem it = items[i];
                if (it.Row >= nRows) it.Row = nRows - 1;
                int endRow = Math.Min(nRows - 1, it.Row + it.RowSpan - 1);
                nextStart[i] = startHead[it.Row]; startHead[it.Row] = i;
                nextEnd[i] = endHead[endRow]; endHead[endRow] = i;
            }
            int y = top;
            var rowTop = new int[nRows];
            var rowH = new int[nRows];
            for (int row = 0; row < nRows; row++)
            {
                if (_layout.Truncated) break;
                rowTop[row] = y;
                int h = 0;
                for (int i = startHead[row]; i >= 0; i = nextStart[i])
                {
                    FlexItem it = items[i];
                    int cx = colX[it.Col];
                    int cw = 0;
                    int last = Math.Min(n - 1, it.Col + it.ColSpan - 1);
                    for (int c = it.Col; c <= last; c++) cw += colWi[c] + (c > it.Col ? cg + between : 0);
                    int j = it.Fx.JustifySelf == 255 ? fx.JustifyItems : it.Fx.JustifySelf;
                    int availW = Math.Max(16, cw - it.MarginL - it.MarginR);
                    int wspec = ParseWidth(it.Fx.Width, it, cw);
                    int w;
                    if (wspec >= 0) w = wspec;
                    else if (j == 0 && !it.AutoL && !it.AutoR) w = availW;
                    else w = ItemContentWidth(it);
                    int mx = ParseWidth(it.Fx.MaxWidth, it, cw);
                    if (mx >= 0) w = Math.Min(w, mx);
                    int mn = ParseWidth(it.Fx.MinWidth, it, cw);
                    if (mn >= 0) w = Math.Max(w, mn);
                    w = Math.Max(8, Math.Min(w, availW));
                    int freeX = availW - w;
                    int x = cx + it.MarginL;
                    if (it.AutoL && it.AutoR) x += freeX / 2;
                    else if (it.AutoL) x += freeX;
                    else if (j == 3) x += freeX / 2;
                    else if (j == 2) x += freeX;
                    PlaceItem(it, x, y, w);
                    ApplyItemHeight(it, out _);
                    if (it.RowSpan == 1) h = Math.Max(h, it.Outer);
                }
                GridTrack tk = rowTrack[row];
                if (tk.Kind == 0) h = (int)tk.Size;
                else h = Math.Max(tk.Min, Math.Min(tk.Max, h));
                // Items spanning down to this row need the space too.
                for (int i = endHead[row]; i >= 0; i = nextEnd[i])
                {
                    FlexItem it = items[i];
                    if (it.RowSpan > 1)
                    {
                        int need = it.Top + it.Outer - y;
                        if (tk.Kind != 0 && need > h) h = need;
                    }
                }
                rowH[row] = h;
                // Align the items that end in this row inside their cell.
                for (int i = endHead[row]; i >= 0; i = nextEnd[i])
                {
                    FlexItem it = items[i];
                    int cell = y + h - it.Top;
                    int align = it.Fx.AlignSelf == 255 ? fx.AlignItems : it.Fx.AlignSelf;
                    AlignInLine(it, fx.AlignItems, cell, it.Top);
                    _ = align;
                }
                y += h + rg;
            }
            y -= rg;
            _y = Math.Max(_y, y);
        }
    }
}
