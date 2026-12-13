#nullable disable
using System;
using System.Collections.Generic;

namespace ZonderqOS.Web
{
    public sealed partial class WebLayoutEngine
    {
        private const int MaxGridRows = 400;

        private enum TrackMode : byte
        {
            Fixed = 0,
            Auto = 1,
            MinContent = 2,
            MaxContent = 3,
            FitContent = 4
        }

        private struct GridTrack
        {
            public byte Kind;          // 0 fixed (Size px), 1 flexible (Size fr, Min px), 2 sized by content (Min..Max px)
            public TrackMode MinMode;  // how Min is resolved (Fixed, Auto, MinContent, MaxContent)
            public TrackMode MaxMode;  // how Max is resolved for Kind == 2
            public float Size;
            public int Min, Max;
        }

        private static GridTrack ContentTrack() => new GridTrack
        {
            Kind = 2,
            MinMode = TrackMode.Auto,
            MaxMode = TrackMode.Auto,
            Min = 0,
            Max = int.MaxValue
        };

        private static void ParseTrackMin(string s, float fp, int basis, out TrackMode mode, out int minPx)
        {
            if (s.Equals("min-content", StringComparison.OrdinalIgnoreCase)) { mode = TrackMode.MinContent; minPx = 0; return; }
            if (s.Equals("max-content", StringComparison.OrdinalIgnoreCase)) { mode = TrackMode.MaxContent; minPx = 0; return; }
            if (s.Equals("auto", StringComparison.OrdinalIgnoreCase)) { mode = TrackMode.Auto; minPx = 0; return; }
            if (CssLen.TryPx(s, fp, basis, out int mpx)) { mode = TrackMode.Fixed; minPx = Math.Max(0, mpx); return; }
            mode = TrackMode.Auto;
            minPx = 0;
        }

        private static bool ParseTrack(string t, float fp, int basis, out GridTrack tr)
        {
            tr = ContentTrack();
            if (t.StartsWith("minmax(", StringComparison.OrdinalIgnoreCase) && t.EndsWith(")", StringComparison.Ordinal))
            {
                List<string> a = CssLen.SplitTop(t.Substring(7, t.Length - 8), ',');
                if (a.Count != 2) return false;
                ParseTrackMin(a[0], fp, basis, out TrackMode minMode, out int min);
                string b = a[1];
                if (b.EndsWith("fr", StringComparison.OrdinalIgnoreCase) && CssValues.Number(b.Substring(0, b.Length - 2), out float fr) && fr >= 0)
                {
                    tr.Kind = 1;
                    tr.Size = fr;
                    tr.Min = min;
                    tr.MinMode = minMode;
                }
                else
                {
                    tr.Kind = 2;
                    tr.Min = min;
                    tr.MinMode = minMode;
                    if (b.Equals("min-content", StringComparison.OrdinalIgnoreCase))
                    {
                        tr.Max = int.MaxValue;
                        tr.MaxMode = TrackMode.MinContent;
                    }
                    else if (b.Equals("max-content", StringComparison.OrdinalIgnoreCase))
                    {
                        tr.Max = int.MaxValue;
                        tr.MaxMode = TrackMode.MaxContent;
                    }
                    else if (b.Equals("auto", StringComparison.OrdinalIgnoreCase))
                    {
                        tr.Max = int.MaxValue;
                        tr.MaxMode = TrackMode.Auto;
                    }
                    else if (CssLen.TryPx(b, fp, basis, out int xpx))
                    {
                        tr.Max = Math.Max(min, xpx);
                        tr.MaxMode = TrackMode.Fixed;
                    }
                    else
                    {
                        tr.Max = int.MaxValue;
                        tr.MaxMode = TrackMode.Auto;
                    }
                }
                return true;
            }
            if (t.EndsWith("fr", StringComparison.OrdinalIgnoreCase) && CssValues.Number(t.Substring(0, t.Length - 2), out float f) && f >= 0)
            {
                tr.Kind = 1;
                tr.Size = f;
                tr.Min = 0;
                tr.MinMode = TrackMode.Auto;
                return true;
            }
            if (CssLen.TryPx(t, fp, basis, out int px))
            {
                tr.Kind = 0;
                tr.Size = Math.Max(0, px);
                tr.MinMode = TrackMode.Fixed;
                tr.MaxMode = TrackMode.Fixed;
                return true;
            }
            if (t.Equals("min-content", StringComparison.OrdinalIgnoreCase))
            {
                tr.Kind = 2;
                tr.MinMode = TrackMode.MinContent;
                tr.MaxMode = TrackMode.MinContent;
                return true;
            }
            if (t.Equals("max-content", StringComparison.OrdinalIgnoreCase))
            {
                tr.Kind = 2;
                tr.MinMode = TrackMode.MaxContent;
                tr.MaxMode = TrackMode.MaxContent;
                return true;
            }
            if (t.StartsWith("fit-content(", StringComparison.OrdinalIgnoreCase) && t.EndsWith(")", StringComparison.Ordinal))
            {
                tr.Kind = 2;
                tr.MinMode = TrackMode.MinContent;
                tr.MaxMode = TrackMode.FitContent;
                tr.Max = CssLen.TryPx(t.Substring(12, t.Length - 13), fp, basis, out int fpx) ? Math.Max(0, fpx) : int.MaxValue;
                return true;
            }
            return t.Equals("auto", StringComparison.OrdinalIgnoreCase);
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
                if (r < 0 || c < 0 || r + rs > MaxGridRows || c + cs > Cols) return false;
                ulong m = Mask(c, cs);
                for (int k = r; k < r + rs; k++)
                    if (k < Rows.Count && (Rows[k] & m) != 0) return false;
                return true;
            }
            public bool FitsGrow(int r, int c, int rs, int cs)
            {
                if (r < 0 || c < 0 || r + rs > MaxGridRows || c + cs > MaxGridTracks) return false;
                ulong m = Mask(c, cs);
                for (int k = r; k < r + rs; k++)
                    if (k < Rows.Count && (Rows[k] & m) != 0) return false;
                return true;
            }
            public void Mark(int r, int c, int rs, int cs)
            {
                if (c < 0 || c >= MaxGridTracks) return;
                ulong m = Mask(c, Math.Min(cs, MaxGridTracks - c));
                for (int k = r; k < r + rs && k < MaxGridRows; k++)
                {
                    while (Rows.Count <= k) Rows.Add(0);
                    Rows[k] |= m;
                }
            }
        }

        private static void EnsureCols(int needed, List<GridTrack> cols, int declaredCols, List<GridTrack> autoCols, Occupancy occ)
        {
            needed = Math.Min(needed, MaxGridTracks);
            while (cols.Count < needed)
            {
                GridTrack at = (autoCols != null && autoCols.Count > 0)
                    ? autoCols[(cols.Count - declaredCols) % autoCols.Count]
                    : ContentTrack();
                cols.Add(at);
            }
            occ.Cols = cols.Count;
        }

        private static void FindNextValidRowMajor(Occupancy occ, int startR, int startC, int rs, int span,
            List<GridTrack> cols, int declaredCols, List<GridTrack> autoCols, out int bestR, out int bestC)
        {
            for (int rr = startR; rr + rs <= MaxGridRows; rr++)
            {
                int cc = rr == startR ? startC : 0;
                for (; cc + span <= cols.Count; cc++)
                    if (occ.Fits(rr, cc, rs, span)) { bestR = rr; bestC = cc; return; }
            }
            for (int rr = 0; rr < startR && rr + rs <= MaxGridRows; rr++)
            {
                for (int cc = 0; cc + span <= cols.Count; cc++)
                    if (occ.Fits(rr, cc, rs, span)) { bestR = rr; bestC = cc; return; }
            }
            for (int rr = 0; rr + rs <= MaxGridRows; rr++)
            {
                for (int cc = Math.Max(0, cols.Count - span + 1); cc + span <= MaxGridTracks; cc++)
                {
                    if (occ.FitsGrow(rr, cc, rs, span))
                    {
                        EnsureCols(cc + span, cols, declaredCols, autoCols, occ);
                        bestR = rr; bestC = cc; return;
                    }
                }
            }
            bestR = Math.Max(0, MaxGridRows - rs);
            bestC = 0;
        }

        private static void FindNextValidColMajor(Occupancy occ, int startC, int startR, int rs, int span, int flowRows,
            List<GridTrack> cols, int declaredCols, List<GridTrack> autoCols, out int bestR, out int bestC)
        {
            for (int cc = startC; cc + span <= MaxGridTracks; cc++)
            {
                int rr = cc == startC ? startR : 0;
                for (; rr + rs <= flowRows; rr++)
                {
                    if (occ.FitsGrow(rr, cc, rs, span))
                    {
                        EnsureCols(cc + span, cols, declaredCols, autoCols, occ);
                        bestR = rr; bestC = cc; return;
                    }
                }
            }
            for (int cc = 0; cc < startC && cc + span <= MaxGridTracks; cc++)
            {
                for (int rr = 0; rr + rs <= flowRows; rr++)
                {
                    if (occ.FitsGrow(rr, cc, rs, span))
                    {
                        EnsureCols(cc + span, cols, declaredCols, autoCols, occ);
                        bestR = rr; bestC = cc; return;
                    }
                }
            }
            for (int rr = flowRows; rr + rs <= MaxGridRows; rr++)
            {
                for (int cc = 0; cc + span <= MaxGridTracks; cc++)
                {
                    if (occ.FitsGrow(rr, cc, rs, span))
                    {
                        EnsureCols(cc + span, cols, declaredCols, autoCols, occ);
                        bestR = rr; bestC = cc; return;
                    }
                }
            }
            for (int rr = 0; rr < flowRows && rr + rs <= MaxGridRows; rr++)
            {
                for (int cc = 0; cc + span <= MaxGridTracks; cc++)
                {
                    if (occ.FitsGrow(rr, cc, rs, span))
                    {
                        EnsureCols(cc + span, cols, declaredCols, autoCols, occ);
                        bestR = rr; bestC = cc; return;
                    }
                }
            }
            bestR = Math.Max(0, MaxGridRows - rs);
            bestC = 0;
        }

        private static void ResolveFrTracks(List<GridTrack> tracks, int[] trackMin, double[] sizes, int count, double leftover, Span<bool> frozen)
        {
            double initFrTotal = 0;
            for (int i = 0; i < count; i++)
                if (tracks[i].Kind == 1) initFrTotal += tracks[i].Size;
            if (initFrTotal <= 0) return;

            double frAvail = leftover;
            for (int pass = 0; pass <= count; pass++)
            {
                double frTotal = 0;
                for (int i = 0; i < count; i++)
                    if (tracks[i].Kind == 1 && !frozen[i]) frTotal += tracks[i].Size;
                if (frTotal <= 0) break;
                double per = initFrTotal < 1.0 ? Math.Min(frAvail / frTotal, leftover) : frAvail / frTotal;
                bool changed = false;
                for (int i = 0; i < count; i++)
                {
                    if (tracks[i].Kind != 1 || frozen[i]) continue;
                    double w = per * tracks[i].Size;
                    if (w < trackMin[i])
                    {
                        frozen[i] = true;
                        sizes[i] = trackMin[i];
                        frAvail -= trackMin[i];
                        changed = true;
                    }
                    else
                    {
                        sizes[i] = w;
                    }
                }
                if (!changed) break;
            }
        }

        /// <summary>The outer min-content width of an item: its longest unbreakable piece + padding, no margins.</summary>
        private int ItemMinContentWidth(FlexItem it)
        {
            if (it.IsText)
                return MinTextWidth(it.Node.Text, MapFont(_style != null ? _style.FontPx : 16));
            int saved = _measureBudget, local = Math.Min(saved, MeasureItemBudget);
            _measureBudget = local;
            _css.Push(it.Node);
            int w;
            try { w = MeasureMinChild(it.Node, it.Cs, it.Fx, 0); }
            finally { _css.Pop(); }
            _measureBudget = saved - (local - Math.Max(0, _measureBudget));
            return w;
        }

        private int MinTextWidth(string text, WebFont font)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int best = 0;
            int i = 0, n = text.Length;
            while (i < n)
            {
                while (i < n && WebText.IsCollapsibleSpace(text[i])) i++;
                if (i >= n) break;
                int start = i;
                while (i < n && !WebText.IsCollapsibleSpace(text[i])) i++;
                string word = start == 0 && i == n ? text : text.Substring(start, i - start);
                int w = _m.Width(WebText.ToDisplayable(word), font);
                if (w > best) best = w;
            }
            return best;
        }

        private static void AccumulateSideWidth(ref int cur, ref int best, ref int count, int cw, bool grid, bool wrapFlex, int gridCols, int gap)
        {
            if (grid)
            {
                cur += (count % gridCols > 0 ? gap : 0) + cw;
                count++;
                if (count % gridCols == 0) { if (cur > best) best = cur; cur = 0; }
            }
            else if (wrapFlex)
            {
                if (cw > best) best = cw;
            }
            else
            {
                cur += (count > 0 ? gap : 0) + cw;
                count++;
            }
        }

        private int MeasureMinContent(HtmlNode n, CssComputed cs, int depth)
        {
            if (depth > 10 || _measureBudget <= 0 || n.Children == null || n.Children.Count == 0)
                return 0;
            CssFlexData fx = cs.Fx ?? CssFlexData.Default;
            bool rowFlex = cs.Flex && fx.Dir < 2, grid = cs.Grid, tr = n.Tag == "tr";
            bool nowrap = cs.WhiteSpace == CssWhiteSpaceMode.Nowrap;
            bool pre = cs.WhiteSpace == CssWhiteSpaceMode.Pre || (n.Tag == "pre" && cs.WhiteSpace == CssWhiteSpaceMode.Normal && cs.Pre);
            bool side = rowFlex || tr || grid;
            bool wrapFlex = rowFlex && fx.Wrap != 0;
            int gap = rowFlex || grid ? fx.ColGap : tr ? CellGap : 0;
            int gridCols = grid ? Math.Max(1, CountTracks(fx.Columns)) : 0;
            WebFont font = MapFont(cs.FontPx);
            int space = _spaceWidth[(int)font];
            int best = 0, cur = 0, count = 0;
            bool pendSpace = false;
            _css.Push(n);
            for (int i = 0; i < n.Children.Count; i++)
            {
                if (--_measureBudget <= 0) break;
                HtmlNode c = n.Children[i];
                if (c.IsText)
                {
                    string t = c.Text;
                    if (string.IsNullOrEmpty(t)) continue;
                    if (pre)
                    {
                        int start = 0;
                        for (int k = 0; k <= t.Length; k++)
                        {
                            if (k < t.Length && t[k] != '\n' && t[k] != '\r') continue;
                            if (k > start)
                            {
                                string seg = start == 0 && k == t.Length ? t : t.Substring(start, k - start);
                                int sw = _m.Width(WebText.ToDisplayable(seg), font);
                                if (side) AccumulateSideWidth(ref cur, ref best, ref count, sw, grid, wrapFlex, gridCols, gap);
                                else cur += sw;
                            }
                            if (k < t.Length)
                            {
                                if (!side) { if (cur > best) best = cur; cur = 0; }
                                if (t[k] == '\r' && k + 1 < t.Length && t[k + 1] == '\n') k++;
                            }
                            start = k + 1;
                        }
                        pendSpace = false;
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(t))
                    {
                        if (!nowrap && !side) { if (cur > best) best = cur; cur = 0; pendSpace = false; }
                        else pendSpace = cur > 0;
                        continue;
                    }
                    if (nowrap || side)
                    {
                        if (side && !nowrap)
                        {
                            int twMin = MinTextWidth(t, font);
                            AccumulateSideWidth(ref cur, ref best, ref count, twMin, grid, wrapFlex, gridCols, gap);
                            continue;
                        }
                        bool lead = WebText.IsCollapsibleSpace(t[0]), trail = WebText.IsCollapsibleSpace(t[t.Length - 1]);
                        int tw = _m.Width(WebText.ToDisplayable(WebText.CollapseWhitespace(t).Trim()), font);
                        if (side) { AccumulateSideWidth(ref cur, ref best, ref count, tw, grid, wrapFlex, gridCols, gap); continue; }
                        if (cur > 0 && (pendSpace || lead)) cur += space;
                        cur += tw;
                        pendSpace = trail;
                        continue;
                    }
                    int ti = 0, tn = t.Length;
                    if (pendSpace || WebText.IsCollapsibleSpace(t[0]))
                    {
                        if (cur > best) best = cur;
                        cur = 0;
                        pendSpace = false;
                    }
                    while (ti < tn)
                    {
                        while (ti < tn && WebText.IsCollapsibleSpace(t[ti])) ti++;
                        if (ti >= tn) break;
                        int wstart = ti;
                        while (ti < tn && !WebText.IsCollapsibleSpace(t[ti])) ti++;
                        string word = wstart == 0 && ti == tn ? t : t.Substring(wstart, ti - wstart);
                        int ww = _m.Width(WebText.ToDisplayable(word), font);
                        cur += ww;
                        if (ti < tn)
                        {
                            if (cur > best) best = cur;
                            cur = 0;
                        }
                    }
                    pendSpace = WebText.IsCollapsibleSpace(t[tn - 1]);
                    continue;
                }
                if (c.Tag == "br") { if (cur > best) best = cur; cur = 0; pendSpace = false; continue; }
                if (SkipTag(c.Tag) || c.GetAttribute("hidden") != null || c.GetAttribute("aria-hidden") == "true") continue;
                CssComputed ccs = _css.Compute(c, cs, false);
                if (ccs.Display == CssDisplay.None || ccs.Invisible || ccs.OffScreen) continue;
                CssFlexData cfx = ccs.Fx ?? CssFlexData.Default;
                if (cfx.AbsPos) continue;
                int cw = MeasureMinChild(c, ccs, cfx, depth) + cfx.MarginL + cfx.MarginR;
                if (side)
                {
                    AccumulateSideWidth(ref cur, ref best, ref count, cw, grid, wrapFlex, gridCols, gap);
                    continue;
                }
                bool block = ccs.Display == CssDisplay.Block || (ccs.Display == CssDisplay.Default && IsBlockTag(c.Tag) && ccs.Float == CssFloat.None);
                if (c.Tag == "td" || c.Tag == "th") block = false;
                if (block)
                {
                    if (cur > best) best = cur;
                    cur = 0;
                    if (cw > best) best = cw;
                    pendSpace = false;
                }
                else
                {
                    if (nowrap)
                    {
                        if (cur > 0 && pendSpace) cur += space;
                        cur += cw + (c.Tag == "td" || c.Tag == "th" ? CellGap : 0);
                    }
                    else
                    {
                        if (pendSpace) { if (cur > best) best = cur; cur = 0; }
                        cur += cw + (c.Tag == "td" || c.Tag == "th" ? CellGap : 0);
                    }
                    pendSpace = false;
                }
            }
            _css.Pop();
            return Math.Max(best, cur);
        }

        private int MeasureMinChild(HtmlNode c, CssComputed ccs, CssFlexData cfx, int depth)
        {
            int pad = cfx.PadL + cfx.PadR;
            switch (c.Tag)
            {
                case "img":
                    return ImageWidthEstimate(c, cfx, ccs) + pad;
                case "input": case "button": case "select": case "textarea":
                    return ControlWidthEstimate(c);
            }
            int explicitW = CssLen.Px(cfx.Width, ccs.FontPx, -1, -1);
            int w;
            if (explicitW >= 0)
            {
                w = cfx.BorderBox ? explicitW : explicitW + pad;
            }
            else
            {
                w = MeasureMinContent(c, ccs, depth + 1) + pad;
            }
            int maxW = CssLen.Px(cfx.MaxWidth, ccs.FontPx, -1, -1);
            if (maxW >= 0)
                w = Math.Min(w, cfx.BorderBox ? maxW : maxW + pad);
            int minW = CssLen.Px(cfx.MinWidth, ccs.FontPx, -1, -1);
            if (minW >= 0)
                w = Math.Max(w, cfx.BorderBox ? minW : minW + pad);
            return w;
        }

        private void LayoutGrid(CssComputed cs, CssFlexData fx, List<FlexItem> items, int l, int r, int top)
        {
            int W = r - l;
            float fp = cs.FontPx;
            int cg = fx.ColGap, rg = fx.RowGap;
            int containerH = ContainerHeight(cs, fx);
            int rowBasis = containerH > 0 ? containerH : -1;

            var cols = new List<GridTrack>();
            var rowSpecs = new List<GridTrack>();
            ParseTracks(fx.Columns, fp, W, W, cg, cols, items.Count);
            ParseTracks(fx.Rows, fp, rowBasis, rowBasis, rg, rowSpecs, 0);
            GridAreas areas = ParseAreas(fx.Areas);

            int declaredCols = cols.Count;
            int explicitCols = Math.Max(1, Math.Max(declaredCols, areas?.Cols ?? 0));
            int explicitRows = Math.Max(rowSpecs.Count, areas?.Rows ?? 0);

            List<GridTrack> autoCols = null;
            if (!string.IsNullOrEmpty(fx.AutoColumns))
            {
                autoCols = new List<GridTrack>();
                ParseTracks(fx.AutoColumns, fp, W, -1, cg, autoCols, 0);
            }

            // ---- placement ----
            var occ = new Occupancy();
            int maxCol = explicitCols;
            int flowRows = Math.Max(1, explicitRows);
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
                if (rs0 >= 0 && rs0 + rsp > MaxGridRows) rsp = Math.Max(1, MaxGridRows - rs0);
                it.ColSpan = csp; it.RowSpan = rsp;
                it.Col = cs0; it.Row = rs0;
                if (cs0 >= 0) maxCol = Math.Max(maxCol, cs0 + csp);
                else maxCol = Math.Max(maxCol, Math.Min(csp, MaxGridTracks));
                if (rs0 >= 0) flowRows = Math.Max(flowRows, Math.Min(MaxGridRows, rs0 + rsp));
                else flowRows = Math.Max(flowRows, rsp);
            }
            EnsureCols(maxCol, cols, declaredCols, autoCols, occ);

            // Step 1: items with both lines definite.
            for (int i = 0; i < items.Count; i++)
            {
                FlexItem it = items[i];
                it.ColSpan = Math.Min(it.ColSpan, MaxGridTracks);
                if (it.Col >= 0 && it.Row >= 0)
                {
                    it.ColSpan = Math.Min(it.ColSpan, cols.Count);
                    it.Col = Math.Min(it.Col, cols.Count - it.ColSpan);
                    occ.Mark(it.Row, it.Col, it.RowSpan, it.ColSpan);
                }
            }

            // Step 2: items locked to the primary axis (row-pinned in row flow; col-pinned in column flow).
            if (!fx.AutoFlowColumn)
            {
                int[] rowPinCur = null;
                foreach (FlexItem it in items)
                {
                    if (it.Row < 0 || it.Col >= 0) continue;
                    int span = Math.Min(it.ColSpan, MaxGridTracks);
                    int rs = it.RowSpan;
                    int cc = 0;
                    if (!fx.AutoFlowDense && rowPinCur != null) cc = rowPinCur[it.Row];
                    while (cc + span <= MaxGridTracks && !occ.FitsGrow(it.Row, cc, rs, span)) cc++;
                    if (cc + span <= MaxGridTracks)
                    {
                        EnsureCols(cc + span, cols, declaredCols, autoCols, occ);
                        it.Col = cc;
                        if (!fx.AutoFlowDense)
                        {
                            rowPinCur ??= new int[MaxGridRows];
                            rowPinCur[it.Row] = cc + span;
                        }
                    }
                    else
                    {
                        FindNextValidRowMajor(occ, it.Row + 1, 0, rs, span, cols, declaredCols, autoCols, out int rr, out cc);
                        it.Row = rr;
                        it.Col = cc;
                    }
                    it.ColSpan = span;
                    occ.Mark(it.Row, it.Col, rs, span);
                }
            }
            else
            {
                int[] colPinCur = null;
                foreach (FlexItem it in items)
                {
                    if (it.Col < 0 || it.Row >= 0) continue;
                    int span = Math.Min(it.ColSpan, cols.Count);
                    int rs = it.RowSpan;
                    it.Col = Math.Min(it.Col, cols.Count - span);
                    int rr = 0;
                    if (!fx.AutoFlowDense && colPinCur != null) rr = colPinCur[it.Col];
                    while (rr + rs <= MaxGridRows && !occ.Fits(rr, it.Col, rs, span)) rr++;
                    if (rr + rs <= MaxGridRows)
                    {
                        it.Row = rr;
                        if (!fx.AutoFlowDense)
                        {
                            colPinCur ??= new int[MaxGridTracks];
                            colPinCur[it.Col] = rr + rs;
                        }
                    }
                    else
                    {
                        FindNextValidColMajor(occ, it.Col + 1, 0, rs, span, flowRows, cols, declaredCols, autoCols, out rr, out int cc);
                        it.Row = rr;
                        it.Col = cc;
                    }
                    it.ColSpan = span;
                    occ.Mark(it.Row, it.Col, rs, span);
                    flowRows = Math.Max(flowRows, Math.Min(MaxGridRows, it.Row + rs));
                }
            }

            // Step 4: remaining items in auto-flow order.
            int curR = 0, curC = 0;
            if (!fx.AutoFlowColumn)
            {
                foreach (FlexItem it in items)
                {
                    if (it.Row >= 0) continue;
                    int span = Math.Min(it.ColSpan, cols.Count);
                    int rs = it.RowSpan;
                    if (it.Col >= 0)
                    {
                        it.Col = Math.Min(it.Col, cols.Count - span);
                        int rr = fx.AutoFlowDense ? 0 : curR;
                        if (!fx.AutoFlowDense && it.Col < curC) rr++;
                        while (rr + rs <= MaxGridRows && !occ.Fits(rr, it.Col, rs, span)) rr++;
                        if (rr + rs <= MaxGridRows)
                        {
                            it.Row = rr;
                            if (!fx.AutoFlowDense) { curR = rr; curC = it.Col + span; }
                        }
                        else
                        {
                            FindNextValidRowMajor(occ, 0, 0, rs, span, cols, declaredCols, autoCols, out rr, out int cc);
                            it.Row = rr;
                            it.Col = cc;
                            if (!fx.AutoFlowDense) { curR = rr; curC = cc + span; }
                        }
                    }
                    else
                    {
                        int rr = fx.AutoFlowDense ? 0 : curR, cc = fx.AutoFlowDense ? 0 : curC;
                        bool found = false;
                        for (; rr + rs <= MaxGridRows && !found; rr++, cc = 0)
                        {
                            for (; cc + span <= cols.Count; cc++)
                                if (occ.Fits(rr, cc, rs, span)) { found = true; break; }
                            if (found) break;
                        }
                        if (!found)
                            FindNextValidRowMajor(occ, 0, 0, rs, span, cols, declaredCols, autoCols, out rr, out cc);
                        it.Row = rr;
                        it.Col = cc;
                        if (!fx.AutoFlowDense) { curR = rr; curC = cc + span; }
                    }
                    it.ColSpan = span;
                    occ.Mark(it.Row, it.Col, rs, span);
                }
            }
            else
            {
                foreach (FlexItem it in items)
                {
                    if (it.Col >= 0) continue;
                    int span = Math.Min(it.ColSpan, MaxGridTracks);
                    int rs = it.RowSpan;
                    if (it.Row >= 0)
                    {
                        int cc = fx.AutoFlowDense ? 0 : curC;
                        if (!fx.AutoFlowDense && it.Row < curR) cc++;
                        while (cc + span <= MaxGridTracks && !occ.FitsGrow(it.Row, cc, rs, span)) cc++;
                        if (cc + span <= MaxGridTracks)
                        {
                            EnsureCols(cc + span, cols, declaredCols, autoCols, occ);
                            it.Col = cc;
                            if (!fx.AutoFlowDense) { curC = cc; curR = it.Row + rs; }
                        }
                        else
                        {
                            FindNextValidColMajor(occ, 0, it.Row + 1, rs, span, flowRows, cols, declaredCols, autoCols, out int rr, out cc);
                            it.Row = rr;
                            it.Col = cc;
                            if (!fx.AutoFlowDense) { curC = cc; curR = rr + rs; }
                        }
                    }
                    else
                    {
                        int cc = fx.AutoFlowDense ? 0 : curC, rr = fx.AutoFlowDense ? 0 : curR;
                        bool found = false;
                        for (; cc + span <= MaxGridTracks && !found; cc++, rr = 0)
                        {
                            for (; rr + rs <= flowRows; rr++)
                                if (occ.FitsGrow(rr, cc, rs, span)) { found = true; break; }
                            if (found) break;
                        }
                        if (found)
                        {
                            EnsureCols(cc + span, cols, declaredCols, autoCols, occ);
                        }
                        else
                        {
                            FindNextValidColMajor(occ, 0, 0, rs, span, flowRows, cols, declaredCols, autoCols, out rr, out cc);
                        }
                        it.Row = rr;
                        it.Col = cc;
                        if (!fx.AutoFlowDense) { curC = cc; curR = rr + rs; }
                    }
                    it.ColSpan = span;
                    occ.Mark(it.Row, it.Col, rs, span);
                }
            }

            int nRows = Math.Max(explicitRows, 1);
            foreach (FlexItem it in items) nRows = Math.Max(nRows, Math.Min(MaxGridRows, it.Row + it.RowSpan));

            // ---- column sizes ----
            int n = cols.Count;
            var colW = new double[n];
            int avail = W - cg * (n - 1);
            bool anyFr = false;
            var minContent = new int[n];
            var maxContent = new int[n];
            ulong needMinMask = 0, needMaxMask = 0;
            for (int i = 0; i < n; i++)
            {
                GridTrack t = cols[i];
                if (t.Kind == 1)
                {
                    anyFr = true;
                    if (t.MinMode == TrackMode.Auto || t.MinMode == TrackMode.MinContent) needMinMask |= 1UL << i;
                    else if (t.MinMode == TrackMode.MaxContent) needMaxMask |= 1UL << i;
                }
                else if (t.Kind == 2)
                {
                    if (t.MinMode == TrackMode.Auto || t.MinMode == TrackMode.MinContent || t.MaxMode == TrackMode.MinContent || t.MaxMode == TrackMode.FitContent)
                        needMinMask |= 1UL << i;
                    if (t.MaxMode != TrackMode.MinContent || t.MinMode == TrackMode.MaxContent)
                        needMaxMask |= 1UL << i;
                }
            }

            if (needMinMask != 0)
            {
                // Measure single-column items first, then distribute multi-column spans across intrinsic tracks.
                for (int pass = 0; pass < 2; pass++)
                {
                    foreach (FlexItem it in items)
                    {
                        if ((pass == 0) != (it.ColSpan == 1)) continue;
                        int lastCol = Math.Min(n, it.Col + it.ColSpan);
                        ulong itemMask = 0;
                        for (int c = it.Col; c < lastCol; c++) itemMask |= 1UL << c;
                        if ((itemMask & needMinMask) == 0) continue;

                        bool hasMinContentTrack = false;
                        for (int c = it.Col; c < lastCol; c++)
                        {
                            if (cols[c].MinMode == TrackMode.MinContent || cols[c].MaxMode == TrackMode.MinContent || cols[c].MaxMode == TrackMode.FitContent)
                            { hasMinContentTrack = true; break; }
                        }

                        int explicitMin = -1;
                        if (!hasMinContentTrack && !it.IsText && it.Fx.MinWidth != null && !it.Fx.MinWidth.Equals("auto", StringComparison.OrdinalIgnoreCase))
                            explicitMin = ParseWidth(it.Fx.MinWidth, it, avail);

                        int need = (explicitMin >= 0 ? explicitMin : ItemMinContentWidth(it)) + it.MarginL + it.MarginR;
                        if (it.ColSpan == 1)
                        {
                            minContent[it.Col] = Math.Max(minContent[it.Col], need);
                            continue;
                        }
                        int have = cg * (it.ColSpan - 1), flexCols = 0;
                        for (int c = it.Col; c < lastCol; c++)
                        {
                            if ((needMinMask & (1UL << c)) != 0) { have += Math.Max(cols[c].Min, minContent[c]); flexCols++; }
                            else have += cols[c].Kind == 0 ? (int)cols[c].Size : cols[c].Min;
                        }
                        if (flexCols > 0 && need > have)
                        {
                            int add = (need - have + flexCols - 1) / flexCols;
                            for (int c = it.Col; c < lastCol; c++)
                                if ((needMinMask & (1UL << c)) != 0) minContent[c] += add;
                        }
                    }
                }
            }

            if (needMaxMask != 0)
            {
                for (int pass = 0; pass < 2; pass++)
                {
                    foreach (FlexItem it in items)
                    {
                        if ((pass == 0) != (it.ColSpan == 1)) continue;
                        int lastCol = Math.Min(n, it.Col + it.ColSpan);
                        ulong itemMask = 0;
                        for (int c = it.Col; c < lastCol; c++) itemMask |= 1UL << c;
                        if ((itemMask & needMaxMask) == 0) continue;

                        bool uncap = false;
                        for (int c = it.Col; c < lastCol; c++)
                        {
                            if ((needMaxMask & (1UL << c)) != 0 && (cols[c].MaxMode == TrackMode.MaxContent || cols[c].MinMode == TrackMode.MaxContent))
                            { uncap = true; break; }
                        }
                        int rawW = ItemContentWidth(it) + it.MarginL + it.MarginR;
                        int need = uncap ? rawW : Math.Min(avail, rawW);
                        if (it.ColSpan == 1)
                        {
                            maxContent[it.Col] = Math.Max(maxContent[it.Col], need);
                            continue;
                        }
                        int have = cg * (it.ColSpan - 1), flexCols = 0;
                        for (int c = it.Col; c < lastCol; c++)
                        {
                            if ((needMaxMask & (1UL << c)) != 0) { have += maxContent[c]; flexCols++; }
                            else if ((needMinMask & (1UL << c)) != 0) have += Math.Max(cols[c].Min, minContent[c]);
                            else have += cols[c].Kind == 0 ? (int)cols[c].Size : cols[c].Min;
                        }
                        if (flexCols > 0 && need > have)
                        {
                            int add = (need - have + flexCols - 1) / flexCols;
                            for (int c = it.Col; c < lastCol; c++)
                                if ((needMaxMask & (1UL << c)) != 0) maxContent[c] += add;
                        }
                    }
                }
            }

            var colMin = new int[n];
            double fixedSum = 0;
            double frMinSum = 0;
            int autoCount = 0;
            for (int i = 0; i < n; i++)
            {
                GridTrack t = cols[i];
                if (t.Kind == 0)
                {
                    colMin[i] = (int)t.Size;
                    colW[i] = t.Size;
                    fixedSum += colW[i];
                }
                else if (t.Kind == 1)
                {
                    int effMin = t.Min;
                    if (t.MinMode == TrackMode.Auto || t.MinMode == TrackMode.MinContent)
                        effMin = Math.Max(effMin, minContent[i]);
                    else if (t.MinMode == TrackMode.MaxContent)
                        effMin = Math.Max(effMin, maxContent[i]);
                    colMin[i] = effMin;
                    colW[i] = effMin;
                    frMinSum += effMin;
                }
                else
                {
                    int effMin = t.Min;
                    if (t.MinMode == TrackMode.Auto || t.MinMode == TrackMode.MinContent)
                        effMin = Math.Max(effMin, minContent[i]);
                    else if (t.MinMode == TrackMode.MaxContent)
                        effMin = Math.Max(effMin, maxContent[i]);
                    int target = t.MaxMode == TrackMode.MinContent
                        ? Math.Max(effMin, minContent[i])
                        : Math.Max(effMin, Math.Min(t.Max, maxContent[i]));
                    colMin[i] = effMin;
                    colW[i] = target;
                    fixedSum += colW[i];
                    if (t.MaxMode != TrackMode.MinContent && t.MaxMode != TrackMode.MaxContent)
                        autoCount++;
                }
            }

            if (fixedSum + frMinSum > avail && autoCount > 0)
            {
                // Shrink auto/fit-content tracks down toward their minimum when content overflows available width.
                double over = fixedSum + frMinSum - avail;
                double shrinkAvail = 0;
                Span<double> floors = stackalloc double[n];
                for (int i = 0; i < n; i++)
                {
                    GridTrack t = cols[i];
                    if (t.Kind != 2 || t.MaxMode == TrackMode.MinContent || t.MaxMode == TrackMode.MaxContent)
                    {
                        floors[i] = colW[i];
                        continue;
                    }
                    double floor = (t.MinMode == TrackMode.Fixed || t.MinMode == TrackMode.MinContent)
                        ? colMin[i]
                        : Math.Min(colW[i], Math.Max(24.0, colMin[i]));
                    floors[i] = floor;
                    if (colW[i] > floor) shrinkAvail += colW[i] - floor;
                }
                if (shrinkAvail > 0)
                {
                    double ratio = Math.Min(1.0, over / shrinkAvail);
                    for (int i = 0; i < n; i++)
                        if (colW[i] > floors[i]) colW[i] -= (colW[i] - floors[i]) * ratio;
                    fixedSum = 0;
                    for (int i = 0; i < n; i++) if (cols[i].Kind != 1) fixedSum += colW[i];
                }
            }

            if (anyFr)
            {
                double leftover = Math.Max(0, avail - fixedSum);
                Span<bool> frozen = stackalloc bool[n];
                ResolveFrTracks(cols, colMin, colW, n, leftover, frozen);
            }
            else if (autoCount > 0 && fixedSum < avail)
            {
                // No fr tracks: auto/minmax tracks share the free space up to their Max.
                double free = avail - fixedSum;
                for (int pass = 0; pass < 4 && free > 0.5; pass++)
                {
                    int open = 0;
                    for (int i = 0; i < n; i++)
                    {
                        GridTrack t = cols[i];
                        if (t.Kind == 2 && (t.MaxMode == TrackMode.Auto || t.MaxMode == TrackMode.Fixed) && colW[i] < t.Max)
                            open++;
                    }
                    if (open == 0) break;
                    double each = free / open;
                    free = 0;
                    for (int i = 0; i < n; i++)
                    {
                        GridTrack t = cols[i];
                        if (t.Kind != 2 || (t.MaxMode != TrackMode.Auto && t.MaxMode != TrackMode.Fixed) || colW[i] >= t.Max) continue;
                        double room = t.Max == int.MaxValue ? each : Math.Min(each, t.Max - colW[i]);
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
            if ((int)(W - total) > 0)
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
            var rowTrack = new List<GridTrack>(nRows);
            List<GridTrack> autoRows = null;
            if (!string.IsNullOrEmpty(fx.AutoRows))
            {
                autoRows = new List<GridTrack>();
                ParseTracks(fx.AutoRows, fp, rowBasis, -1, rg, autoRows, 0);
            }
            bool anyRowFr = false;
            for (int i = 0; i < nRows; i++)
            {
                GridTrack rt = i < rowSpecs.Count ? rowSpecs[i]
                    : (autoRows != null && autoRows.Count > 0 ? autoRows[(i - rowSpecs.Count) % autoRows.Count] : ContentTrack());
                if (rt.Kind == 1) anyRowFr = true;
                rowTrack.Add(rt);
            }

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

            bool distributeRowFr = anyRowFr && containerH > 0;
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
                    int itemHBasis = rowTrack[row].Kind == 0 && it.RowSpan == 1 ? (int)rowTrack[row].Size : -1;
                    ApplyItemHeight(it, out _, itemHBasis);
                    if (it.RowSpan == 1) h = Math.Max(h, it.Outer);
                }
                GridTrack tk = rowTrack[row];
                if (tk.Kind == 0) h = (int)tk.Size;
                else if (tk.Kind == 1 && containerH > 0 && tk.MinMode == TrackMode.Fixed) h = tk.Min;
                else if (tk.Kind == 2 && tk.MinMode == TrackMode.MinContent) h = Math.Max(tk.Min, h);
                else h = Math.Max(tk.Min, Math.Min(tk.Max, h));

                // Items spanning down to this row need the space too.
                bool canGrowSpan = tk.Kind == 2 || (tk.Kind == 1 && (containerH <= 0 || tk.MinMode != TrackMode.Fixed));
                for (int i = endHead[row]; i >= 0; i = nextEnd[i])
                {
                    FlexItem it = items[i];
                    if (it.RowSpan > 1)
                    {
                        int need = it.Top + it.Outer - y;
                        if (canGrowSpan && need > h) h = need;
                    }
                }
                rowH[row] = h;
                if (!distributeRowFr)
                {
                    // Align the items that end in this row inside their cell.
                    for (int i = endHead[row]; i >= 0; i = nextEnd[i])
                    {
                        FlexItem it = items[i];
                        int cell = y + h - it.Top;
                        AlignInLine(it, fx.AlignItems, cell, it.Top, cell);
                    }
                }
                y += h + rg;
            }

            if (distributeRowFr && !_layout.Truncated)
            {
                int availH = containerH - rg * (nRows - 1);
                var rowMin = new int[nRows];
                var rowHd = new double[nRows];
                double nonFrSum = 0;
                for (int i = 0; i < nRows; i++)
                {
                    rowMin[i] = rowH[i];
                    rowHd[i] = rowH[i];
                    if (rowTrack[i].Kind != 1) nonFrSum += rowHd[i];
                }
                double leftoverH = Math.Max(0, availH - nonFrSum);
                Span<bool> frozenR = nRows <= 64 ? stackalloc bool[nRows] : new bool[nRows];
                ResolveFrTracks(rowTrack, rowMin, rowHd, nRows, leftoverH, frozenR);

                var finalTop = new int[nRows];
                var finalH = new int[nRows];
                double yacc = top;
                for (int i = 0; i < nRows; i++)
                {
                    finalTop[i] = (int)Math.Round(yacc);
                    finalH[i] = (int)Math.Round(yacc + rowHd[i]) - finalTop[i];
                    yacc += rowHd[i] + rg;
                }
                for (int i = 0; i < items.Count; i++)
                {
                    FlexItem it = items[i];
                    int dy = finalTop[it.Row] - rowTop[it.Row];
                    ShiftItem(it, dy);
                    int endRow = Math.Min(nRows - 1, it.Row + it.RowSpan - 1);
                    int cell = finalTop[endRow] + finalH[endRow] - finalTop[it.Row];
                    if (!it.IsText && (it.Fx.Height != null || it.Fx.MinHeight != null || it.Fx.MaxHeight != null))
                        ApplyItemHeight(it, out _, cell);
                    AlignInLine(it, fx.AlignItems, cell, finalTop[it.Row], cell);
                }
                y = finalTop[nRows - 1] + finalH[nRows - 1] + rg;
            }

            y -= rg;
            _y = Math.Max(_y, y);
        }
    }
}
