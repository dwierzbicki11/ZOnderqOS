#nullable disable
using System;
using System.Collections.Generic;

namespace ZonderqOS.Web
{
    /// <summary>One found text: where it is on the page and the pixels it covers (so drawing needs no measuring).</summary>
    public struct WebFindMatch
    {
        public int Line, Run;
        public int X, Width;
        public string Text;    // the text as it appears on the page (kept so the highlight can redraw it)
    }

    /// <summary>
    /// Find in page: case-insensitive search of the laid-out text. A match lies inside one text run
    /// (a phrase that crosses a style change, such as a link in the middle, is not found).
    /// At most <see cref="MaxMatches"/> are kept.
    /// </summary>
    public sealed class WebFind
    {
        public const int MaxMatches = 5000;
        public const int MaxQueryLength = 100;

        public readonly List<WebFindMatch> Matches = new List<WebFindMatch>();
        public bool Truncated;
        public string Query = string.Empty;
        public int Current = -1;
        /// <summary>The layout the matches belong to (a new layout needs a new search).</summary>
        public WebLayout Layout;

        public int Count => Matches.Count;

        public void Clear()
        {
            Matches.Clear();
            Truncated = false;
            Current = -1;
            Layout = null;
        }

        /// <summary>Searches again; the current match becomes the first one at or below <paramref name="fromY"/>.</summary>
        public void Search(WebLayout layout, string query, IWebTextMeasurer measurer, int fromY)
        {
            Matches.Clear();
            Truncated = false;
            Current = -1;
            Layout = layout;
            Query = query ?? string.Empty;
            if (layout == null || Query.Length == 0)
                return;
            string q = Query.Length > MaxQueryLength ? Query.Substring(0, MaxQueryLength) : Query;

            for (int li = 0; li < layout.Lines.Count && !Truncated; li++)
            {
                WebLine line = layout.Lines[li];
                if (line.IsRule)
                    continue;
                for (int ri = 0; ri < line.Runs.Count && !Truncated; ri++)
                {
                    WebRun run = line.Runs[ri];
                    string text = run.Text;
                    if (string.IsNullOrEmpty(text) || run.Image != null || run.ControlIndex >= 0)
                        continue;
                    int at = 0;
                    while (at <= text.Length - q.Length)
                    {
                        int i = text.IndexOf(q, at, StringComparison.OrdinalIgnoreCase);
                        if (i < 0)
                            break;
                        if (Matches.Count >= MaxMatches)
                        {
                            Truncated = true;
                            break;
                        }
                        string found = text.Substring(i, q.Length);
                        Matches.Add(new WebFindMatch
                        {
                            Line = li,
                            Run = ri,
                            X = run.X + (i == 0 ? 0 : measurer.Width(text.Substring(0, i), run.Font)),
                            Width = measurer.Width(found, run.Font),
                            Text = found
                        });
                        at = i + q.Length;
                    }
                }
            }

            if (Matches.Count > 0)
            {
                Current = 0;
                for (int i = 0; i < Matches.Count; i++)
                {
                    if (layout.Lines[Matches[i].Line].Y >= fromY)
                    {
                        Current = i;
                        break;
                    }
                }
            }
        }

        /// <summary>Moves to the next (+1) or previous (-1) match, wrapping around; returns the layout Y of the line to show, or -1.</summary>
        public int Step(int dir)
        {
            if (Matches.Count == 0)
                return -1;
            Current = ((Current + dir) % Matches.Count + Matches.Count) % Matches.Count;
            return CurrentLineY;
        }

        public int CurrentLineY => Current >= 0 && Current < Matches.Count && Layout != null ? Layout.Lines[Matches[Current].Line].Y : -1;

        /// <summary>Index of the first match on or after line <paramref name="line"/> (binary search), or Count.</summary>
        public int FirstAtOrAfterLine(int line)
        {
            int lo = 0, hi = Matches.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (Matches[mid].Line < line) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        /// <summary>"3 / 12", "No match", "12+ matches" (truncated).</summary>
        public string Summary()
        {
            if (Query.Length == 0)
                return string.Empty;
            if (Matches.Count == 0)
                return "No match";
            return (Current + 1) + " / " + Matches.Count + (Truncated ? "+" : string.Empty);
        }
    }
}
