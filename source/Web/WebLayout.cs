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
    }

    public sealed class WebLine
    {
        public int Y;
        public int Height;
        public bool IsRule;       // horizontal rule (hr): drawn across RuleX..RuleX+RuleWidth
        public int RuleX;
        public int RuleWidth;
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

        /// <summary>Index of the first line whose bottom is below <paramref name="y"/>.</summary>
        public int FirstLineAtOrBelow(int y)
        {
            int lo = 0, hi = Lines.Count - 1, found = Lines.Count;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                WebLine l = Lines[mid];
                if (l.Y + l.Height > y) { found = mid; hi = mid - 1; }
                else lo = mid + 1;
            }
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
            int i = FirstLineAtOrBelow(y);
            if (i >= Lines.Count)
                return null;
            WebLine line = Lines[i];
            if (y < line.Y)
                return null;
            foreach (WebRun r in line.Runs)
            {
                if (x >= r.X && x < r.X + r.Width)
                    return r;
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
    public sealed class WebLayoutEngine
    {
        public const int Margin = 12;
        public const int ListIndent = 24;
        public const int CellGap = 18;
        public const int MaxLines = 30000;
        public const int BoxPad = 6;      // extra height of a line holding form control boxes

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
        private int _form;            // depth of <form>: controls outside a form only work with JavaScript
        private HtmlNode _skip;       // the <main> element, already laid out first
        private readonly int[] _spaceWidth = new int[4];
        // Text of the line's last run while words are still merged into it; written
        // to the run once (FlushRunText), instead of a string concatenation per word.
        private readonly StringBuilder _runText = new StringBuilder(256);
        private WebRun _openRun;

        private WebLayoutEngine(IWebTextMeasurer m, WebUrl baseUrl, int width, WebForms forms)
        {
            _m = m;
            _forms = forms;
            _base = baseUrl;
            _width = Math.Max(120, width);
            _layout.Width = _width;
            _indent = Margin;
            _y = Margin;
            for (int f = 0; f < 4; f++)
                _spaceWidth[f] = Math.Max(3, m.Width(" ", (WebFont)f));
        }

        public static WebLayout Build(HtmlDocument doc, WebUrl baseUrl, int width, IWebTextMeasurer measurer, WebForms forms = null)
        {
            var e = new WebLayoutEngine(measurer, baseUrl, width, forms ?? WebForms.Build(doc));
            HtmlNode body = doc.Root.Find("body") ?? doc.Root;
            // Content first: the page's <main> comes before its menus and sidebars,
            // which follow after a rule (a text browser has no columns).
            HtmlNode main = body.Find("main");
            if (main != null && !IsHidden(main) && HasText(main, 200))
            {
                e.Element(main);
                e.Block(8);
                e._layout.Lines.Add(new WebLine { Y = e._y + e._pendingMargin, Height = 9, IsRule = true, RuleX = Margin, RuleWidth = e.Right - Margin });
                e._y += e._pendingMargin + 9;
                e._pendingMargin = 0;
                e.Block(8);
                e._skip = main;
            }
            e.Walk(body);
            e.FinishLine();
            e._layout.ContentHeight = e._y + Margin;
            return e._layout;
        }

        private int Right => _width - Margin;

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
            if (IsHidden(n) || ReferenceEquals(n, _skip) || (_form == 0 && IsCssToggleMenu(n)))
                return;

            string id = n.GetAttribute("id");
            if (!string.IsNullOrEmpty(id) && !_layout.Anchors.ContainsKey(id))
                _layout.Anchors[id] = Math.Max(0, CurrentTop() - 4);

            WebFont savedFont = _font;
            WebTextKind savedKind = _kind;
            int savedLink = _link;
            int savedIndent = _indent;

            switch (n.Tag)
            {
                case "head": case "title": case "meta": case "link": case "base": case "svg":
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
                    // An li outside a list: a bullet item at the current indent.
                    Block(2);
                    ListItem(n, "•");
                    Block(2);
                    break;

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
                    Block(3);
                    Walk(n);
                    Block(3);
                    break;
                case "td": case "th":
                    _breakPending = false; // cells of a row sit side by side
                    if (_line != null && _line.Runs.Count > 0)
                        _pendingGap = CellGap;
                    if (n.Tag == "th") _kind = WebTextKind.Strong;
                    Walk(n);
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
                    if (_font == WebFont.Body) _font = WebFont.Small;
                    Walk(n);
                    break;

                case "img":
                {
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

            _font = savedFont;
            _kind = savedKind;
            _link = savedLink;
            _indent = savedIndent;
        }

        private void Heading(HtmlNode n, WebFont font, int margin)
        {
            WebFont f = _font;
            WebTextKind k = _kind;
            Block(margin);
            _font = font;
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
                if (!c.IsText && c.Tag == "li" && !IsHidden(c))
                {
                    Block(2);
                    ListItem(c, ordered ? number + "." : (_indent > Margin + ListIndent ? "–" : "•"));
                    Block(2);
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
                Kind = WebTextKind.Marker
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
            w = Math.Max(16, Math.Min(w, Right - _indent));

            int gap = _pendingGap > 0 ? _pendingGap : (_pendingSpace ? _spaceWidth[(int)WebFont.Body] : 0);
            if (_line != null && _line.Runs.Count > 0 && !OnlyMarkers() && _x + gap + w > Right)
                FinishLine();
            EnsureLine();
            if (_line.Runs.Count == 0)
                gap = 0;
            else if (OnlyMarkers())
            {
                gap = 0;
                _x = Math.Max(_x, _indent);
            }
            else
                gap = Math.Max(gap, 4);
            _x += gap;
            _line.Runs.Add(new WebRun { Text = string.Empty, X = _x, Width = w, Font = WebFont.Body, Kind = WebTextKind.Normal, ControlIndex = c.Index });
            _x += w;
            _pendingSpace = true;
            _pendingGap = 0;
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

        private static bool IsHidden(HtmlNode n)
        {
            if (n.GetAttribute("hidden") != null || n.GetAttribute("aria-hidden") == "true")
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
                _x = Math.Max(_x, _indent);
            }

            int avail = Right - _indent;
            if (w > avail && _x == _indent)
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
                int len = 1;
                while (start + len < word.Length && _m.Width(word.Substring(start, len + 1), _font) <= avail)
                    len++;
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
                if (prev.Font == _font && prev.Kind == _kind && prev.LinkIndex == _link && prev.Kind != WebTextKind.Marker && prev.ControlIndex < 0)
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
            runs.Add(new WebRun { Text = text, X = x, Width = w, Font = _font, Kind = _kind, LinkIndex = _link });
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
            _line = new WebLine { Y = _y };
            _x = _indent;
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
                h = Math.Max(h, _m.LineHeight(r.Font));
                boxes |= r.ControlIndex >= 0;
            }
            if (h == 0)
                h = _m.LineHeight(_font);
            _line.Height = h + 3 + (boxes ? BoxPad : 0);
            _layout.Lines.Add(_line);
            _y += _line.Height;
            _line = null;
            _breakPending = false;
            _pendingSpace = false;
            _pendingGap = 0;
            if (_layout.Lines.Count >= MaxLines)
                _layout.Truncated = true;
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
