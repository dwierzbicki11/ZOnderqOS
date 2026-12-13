#nullable disable
using System;
using System.Collections.Generic;
using System.Text;

namespace ZonderqOS.Web
{
    /// <summary>A node of the parsed page: an element (Tag set) or a text node (Text set).</summary>
    public sealed class HtmlNode
    {
        private static readonly List<HtmlNode> EmptyChildren = new List<HtmlNode>(0);

        public string Tag;                       // lower-case element name; null for text
        public string Text;                      // decoded text; null for elements
        public List<HtmlNode> Children;
        public HtmlNode Parent;
        private List<KeyValuePair<string, string>> _attributes;
        /// <summary>The CSS engine's lookup keys (tag, "#id", ".class"), built on first use.</summary>
        internal string[] CssKeys;

        public bool IsText => Tag == null;

        /// <summary>The attributes kept for this element (null when it has none).</summary>
        public IReadOnlyList<KeyValuePair<string, string>> Attributes => _attributes;

        public static HtmlNode Element(string tag) => new HtmlNode { Tag = tag, Children = EmptyChildren };

        public static HtmlNode TextNode(string text) => new HtmlNode { Text = text };

        public void Append(HtmlNode child)
        {
            child.Parent = this;
            if (Children == null || ReferenceEquals(Children, EmptyChildren))
                Children = new List<HtmlNode>(2);
            Children.Add(child);
        }

        public void SetAttribute(string name, string value)
        {
            _attributes ??= new List<KeyValuePair<string, string>>(2);
            for (int i = 0; i < _attributes.Count; i++)
            {
                if (_attributes[i].Key == name)
                    return; // the first occurrence wins, as in browsers
            }
            _attributes.Add(new KeyValuePair<string, string>(name, value));
        }

        /// <summary>
        /// Approximate bytes this subtree holds on a 64-bit managed heap: node objects,
        /// child and attribute lists, and string data (shared strings, like the single
        /// " " of blank text, are counted each time, so this errs on the high side).
        /// </summary>
        public long EstimateBytes()
        {
            long total = 0;
            var stack = new List<HtmlNode> { this };
            while (stack.Count > 0)
            {
                HtmlNode n = stack[stack.Count - 1];
                stack.RemoveAt(stack.Count - 1);
                total += 56; // object header, 5 fields
                if (n.IsText)
                {
                    total += StringBytes(n.Text);
                    continue;
                }
                if (n._attributes != null)
                {
                    total += 32 + n._attributes.Capacity * 16;
                    for (int i = 0; i < n._attributes.Count; i++)
                        total += StringBytes(n._attributes[i].Value);
                }
                if (n.Children != null && !ReferenceEquals(n.Children, EmptyChildren))
                {
                    total += 32 + n.Children.Capacity * 8;
                    for (int i = 0; i < n.Children.Count; i++)
                        stack.Add(n.Children[i]);
                }
            }
            return total;
        }

        internal static long StringBytes(string s) => s == null ? 0 : 24 + 2L * s.Length;

        public string GetAttribute(string name)
        {
            if (_attributes == null)
                return null;
            for (int i = 0; i < _attributes.Count; i++)
            {
                if (_attributes[i].Key == name)
                    return _attributes[i].Value;
            }
            return null;
        }

        /// <summary>The first descendant element with this tag, depth first.</summary>
        public HtmlNode Find(string tag)
        {
            if (Children == null)
                return null;
            for (int i = 0; i < Children.Count; i++)
            {
                HtmlNode c = Children[i];
                if (c.Tag == tag)
                    return c;
                HtmlNode inner = c.Find(tag);
                if (inner != null)
                    return inner;
            }
            return null;
        }

        /// <summary>All text below this node, whitespace collapsed.</summary>
        public string InnerText()
        {
            var sb = new StringBuilder();
            AppendText(this, sb);
            return WebText.CollapseWhitespace(sb.ToString());
        }

        private static void AppendText(HtmlNode n, StringBuilder sb)
        {
            if (n.IsText)
            {
                sb.Append(n.Text);
                return;
            }
            if (n.Children == null)
                return;
            for (int i = 0; i < n.Children.Count; i++)
                AppendText(n.Children[i], sb);
        }
    }

    /// <summary>A style sheet of the page, in document order: inline &lt;style&gt; text or a &lt;link&gt;ed address.</summary>
    public sealed class HtmlStyleSource
    {
        public string Text;     // <style> contents, or null
        public string Href;     // <link rel=stylesheet href>, or null
    }

    public sealed class HtmlDocument
    {
        public HtmlNode Root { get; }
        public string Title { get; }

        /// <summary>The charset named by a meta tag, if any (lower case).</summary>
        public string MetaCharset { get; }

        /// <summary>Approximate managed memory the tree holds (objects, lists, strings).</summary>
        public long EstimatedBytes { get; }

        /// <summary>True when the node limit cut the document: the page shown is incomplete.</summary>
        public bool Truncated { get; }

        /// <summary>The page's style sheets (screen media only), in document order.</summary>
        public List<HtmlStyleSource> StyleSources { get; }

        /// <summary>Some element carries a non-empty style attribute (page styles apply even with no rules).</summary>
        public bool HasInlineStyle { get; }

        public HtmlDocument(HtmlNode root, string metaCharset, List<HtmlStyleSource> styles = null, bool truncated = false)
        {
            Root = root;
            MetaCharset = metaCharset;
            Truncated = truncated;
            StyleSources = styles ?? new List<HtmlStyleSource>();
            HasInlineStyle = ScanInlineStyle(root);
            HtmlNode title = root.Find("title");
            Title = title != null ? title.InnerText() : string.Empty;
            long css = 0;
            foreach (HtmlStyleSource src in StyleSources)
                css += 32 + HtmlNode.StringBytes(src.Text) + HtmlNode.StringBytes(src.Href);
            EstimatedBytes = root.EstimateBytes() + css;
        }

        /// <summary>One walk of the tree at parse time, so the styled path is chosen without rescanning.</summary>
        private static bool ScanInlineStyle(HtmlNode root)
        {
            if (root == null) return false;
            var stack = new Stack<HtmlNode>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                HtmlNode n = stack.Pop();
                if (!string.IsNullOrWhiteSpace(n.GetAttribute("style")))
                    return true;
                if (n.Children != null)
                    foreach (HtmlNode c in n.Children)
                        if (!c.IsText) stack.Push(c);
            }
            return false;
        }
    }

    /// <summary>
    /// A forgiving HTML parser: tags, attributes, comments, doctype, raw text
    /// (script/style/template are dropped, textarea/title kept), character references,
    /// void elements and the common implied end tags (p, li, dt/dd, tr/td/th,
    /// option). It never throws on bad markup.
    /// </summary>
    public static class HtmlParser
    {
        private static readonly HashSet<string> VoidElements = new HashSet<string>
        {
            "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta",
            "param", "source", "track", "wbr"
        };

        /// <summary>Elements that close an open &lt;p&gt;.</summary>
        private static readonly HashSet<string> ClosesParagraph = new HashSet<string>
        {
            "address", "article", "aside", "blockquote", "div", "dl", "fieldset", "footer", "form",
            "h1", "h2", "h3", "h4", "h5", "h6", "header", "hr", "main", "nav", "ol", "p", "pre",
            "section", "table", "ul", "figure", "details", "menu", "figcaption", "hgroup", "search", "dialog"
        };

        public const int MaxDepth = 160;
        public const int MaxNodes = 200_000;

        public static HtmlDocument Parse(string html)
        {
            html ??= string.Empty;
            HtmlNode root = HtmlNode.Element("#document");
            var stack = new List<HtmlNode> { root };
            string metaCharset = null;
            var styles = new List<HtmlStyleSource>();
            int nodes = 0;
            int i = 0;
            int n = html.Length;
            var text = new StringBuilder();

            while (i < n && nodes < MaxNodes)
            {
                char c = html[i];
                if (c != '<')
                {
                    int end = html.IndexOf('<', i);
                    if (end < 0) end = n;
                    text.Append(html, i, end - i);
                    i = end;
                    continue;
                }

                // Comment, doctype, processing instruction, CDATA
                if (i + 3 < n && html[i + 1] == '!' && html[i + 2] == '-' && html[i + 3] == '-')
                {
                    if (i + 4 < n && html[i + 4] == '>')
                    {
                        i += 5;
                        continue;
                    }
                    if (i + 5 < n && html[i + 4] == '-' && html[i + 5] == '>')
                    {
                        i += 6;
                        continue;
                    }
                    int end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    i = end < 0 ? n : end + 3;
                    continue;
                }
                if (i + 8 < n && string.CompareOrdinal(html, i, "<![CDATA[", 0, 9) == 0)
                {
                    int end = html.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                    i = end < 0 ? n : end + 3;
                    continue;
                }
                if (i + 1 < n && (html[i + 1] == '!' || html[i + 1] == '?'))
                {
                    int end = html.IndexOf('>', i + 2);
                    i = end < 0 ? n : end + 1;
                    continue;
                }

                bool closing = i + 1 < n && html[i + 1] == '/';
                int nameStart = i + (closing ? 2 : 1);
                if (nameStart >= n)
                {
                    // A lone '<' or trailing '</' is text.
                    text.Append('<');
                    i++;
                    continue;
                }
                if (!IsAsciiLetter(html[nameStart]))
                {
                    if (closing)
                    {
                        // Bogus comment (e.g. </123>, </>): consume through '>'.
                        int end = html.IndexOf('>', nameStart);
                        i = end < 0 ? n : end + 1;
                    }
                    else
                    {
                        // A lone '<' is text.
                        text.Append('<');
                        i++;
                    }
                    continue;
                }

                FlushText(text, stack, ref nodes);

                int p = nameStart;
                while (p < n && !IsSpace(html[p]) && html[p] != '>' && html[p] != '/')
                    p++;
                string tag = Name(html, nameStart, p - nameStart, CommonTags);

                if (closing)
                {
                    int end = html.IndexOf('>', p);
                    i = end < 0 ? n : end + 1;
                    CloseElement(stack, tag);
                    continue;
                }

                HtmlNode element = HtmlNode.Element(tag);
                // Inside an svg element every attribute is kept (the SVG rasteriser reads them).
                bool inSvg = tag == "svg" || InSvg(stack);
                bool selfClosed = ParseAttributes(html, ref p, element, inSvg);
                i = p;
                nodes++;

                ImplyEndTags(stack, tag);
                HtmlNode parent = stack[stack.Count - 1];

                if (tag == "meta" && metaCharset == null)
                    metaCharset = CharsetFromMeta(element);

                if (tag == "style" && !selfClosed && inSvg)
                {
                    // An svg style sheet belongs to the drawing: kept as text of the element.
                    int bodyEnd = FindEndTag(html, i, "style", out int afterSvgStyle);
                    parent.Append(element);
                    element.Append(HtmlNode.TextNode(html.Substring(i, bodyEnd - i)));
                    i = afterSvgStyle;
                    continue;
                }
                if (tag == "style")
                {
                    // Kept for the CSS engine, not as a node of the tree.
                    if (!selfClosed)
                    {
                        int bodyEnd = FindEndTag(html, i, "style", out int afterStyle);
                        if (ScreenMedia(element.GetAttribute("media")) && styles.Count < MaxStyleSources)
                            styles.Add(new HtmlStyleSource { Text = html.Substring(i, bodyEnd - i) });
                        i = afterStyle;
                    }
                    continue;
                }
                if (tag == "link" && styles.Count < MaxStyleSources)
                {
                    string rel = element.GetAttribute("rel");
                    string href = element.GetAttribute("href");
                    if (rel != null && href != null && HasToken(rel, "stylesheet") && !HasToken(rel, "alternate") &&
                        ScreenMedia(element.GetAttribute("media")))
                        styles.Add(new HtmlStyleSource { Href = href });
                }

                // noscript is rendered: this browser runs no JavaScript.
                if (tag == "script" || tag == "template")
                {
                    // Raw text we do not render: skip to the end tag.
                    if (!selfClosed)
                        i = SkipRawText(html, i, tag);
                    continue;
                }

                parent.Append(element);

                if (tag == "title" || tag == "textarea")
                {
                    if (!selfClosed)
                    {
                        int bodyEnd = FindEndTag(html, i, tag, out int after);
                        element.Append(HtmlNode.TextNode(HtmlEntities.Decode(html.Substring(i, bodyEnd - i))));
                        i = after;
                    }
                    continue;
                }

                if (!selfClosed && !VoidElements.Contains(tag) && stack.Count < MaxDepth)
                    stack.Add(element);
            }

            FlushText(text, stack, ref nodes);
            // The loop stops at MaxNodes, or when the input is truly finished.
            bool truncated = nodes >= MaxNodes && i < n;
            return new HtmlDocument(root, metaCharset, styles, truncated);
        }

        private static void FlushText(StringBuilder text, List<HtmlNode> stack, ref int nodes)
        {
            if (text.Length == 0)
                return;
            // Whitespace between tags is most text nodes of a page: share one string.
            bool blank = true;
            for (int k = 0; k < text.Length && blank; k++)
                blank = IsSpace(text[k]);
            string t = blank ? " " : HtmlEntities.Decode(text.ToString());
            stack[stack.Count - 1].Append(HtmlNode.TextNode(t));
            text.Clear();
            nodes++;
        }

        private static void ImplyEndTags(List<HtmlNode> stack, string tag)
        {
            string top = stack[stack.Count - 1].Tag;
            if (top == "p" && ClosesParagraph.Contains(tag))
            {
                stack.RemoveAt(stack.Count - 1);
                top = stack[stack.Count - 1].Tag;
            }

            switch (tag)
            {
                case "h1":
                case "h2":
                case "h3":
                case "h4":
                case "h5":
                case "h6":
                    if (IsHeading(top)) stack.RemoveAt(stack.Count - 1);
                    break;
                case "li":
                    CloseUpTo(stack, "li", "ul", "ol", "menu");
                    break;
                case "dt":
                case "dd":
                    CloseUpTo(stack, "dt", "dl", null, null);
                    CloseUpTo(stack, "dd", "dl", null, null);
                    break;
                case "caption":
                case "colgroup":
                case "thead":
                case "tbody":
                case "tfoot":
                    CloseTableChildren(stack, includeSections: true);
                    break;
                case "tr":
                    CloseTableChildren(stack, includeSections: false);
                    break;
                case "td":
                case "th":
                    CloseUpTo(stack, "td", "tr", "table", null);
                    CloseUpTo(stack, "th", "tr", "table", null);
                    break;
                case "option":
                    if (top == "option") stack.RemoveAt(stack.Count - 1);
                    break;
                case "optgroup":
                    if (top == "option") stack.RemoveAt(stack.Count - 1);
                    CloseUpTo(stack, "optgroup", "select", null, null);
                    break;
            }
        }

        private static bool IsHeading(string t) =>
            t == "h1" || t == "h2" || t == "h3" || t == "h4" || t == "h5" || t == "h6";

        /// <summary>Closes open table descendants up to the enclosing &lt;table&gt;.</summary>
        private static void CloseTableChildren(List<HtmlNode> stack, bool includeSections)
        {
            int lowest = -1;
            for (int k = stack.Count - 1; k > 0; k--)
            {
                string t = stack[k].Tag;
                if (t == "table")
                    break;
                if (t == "td" || t == "th" || t == "tr" || t == "colgroup" || t == "caption" ||
                    (includeSections && (t == "thead" || t == "tbody" || t == "tfoot")))
                {
                    lowest = k;
                }
            }
            if (lowest > 0)
                stack.RemoveRange(lowest, stack.Count - lowest);
        }

        /// <summary>Closes an open <paramref name="tag"/> unless a boundary element is reached first.</summary>
        private static void CloseUpTo(List<HtmlNode> stack, string tag, string b1, string b2, string b3)
        {
            for (int k = stack.Count - 1; k > 0; k--)
            {
                string t = stack[k].Tag;
                if (t == tag)
                {
                    stack.RemoveRange(k, stack.Count - k);
                    return;
                }
                if (t == b1 || t == b2 || t == b3)
                    return;
            }
        }

        private static void CloseElement(List<HtmlNode> stack, string tag)
        {
            for (int k = stack.Count - 1; k > 0; k--)
            {
                if (stack[k].Tag == tag)
                {
                    stack.RemoveRange(k, stack.Count - k);
                    return;
                }
            }
            // A stray end tag is ignored.
        }

        /// <summary>Parses attributes up to and including '&gt;'. Returns true for "/&gt;".</summary>
        private static bool InSvg(List<HtmlNode> stack)
        {
            for (int k = stack.Count - 1; k >= 0; k--)
                if (stack[k].Tag == "svg") return true;
            return false;
        }

        private static bool ParseAttributes(string html, ref int p, HtmlNode element, bool keepAll)
        {
            int n = html.Length;
            bool selfClosed = false;
            while (p < n)
            {
                while (p < n && IsSpace(html[p])) p++;
                if (p >= n) break;
                char c = html[p];
                if (c == '>') { p++; break; }
                if (c == '/') { selfClosed = true; p++; continue; }

                int nameStart = p;
                while (p < n && !IsSpace(html[p]) && html[p] != '=' && html[p] != '>' && html[p] != '/')
                    p++;
                // Only the attributes the browser reads are kept: pages carry many
                // more (class, title, data-*), and copying them costs time and memory.
                string name = Known(html, nameStart, p - nameStart, KeptAttributes);
                if (name == null && keepAll && p > nameStart && p - nameStart < 40)
                    name = html.Substring(nameStart, p - nameStart).ToLowerInvariant();
                bool hasName = p > nameStart;
                while (p < n && IsSpace(html[p])) p++;

                string value = string.Empty;
                if (p < n && html[p] == '=')
                {
                    p++;
                    while (p < n && IsSpace(html[p])) p++;
                    int vs, ve;
                    if (p < n && (html[p] == '"' || html[p] == '\''))
                    {
                        char q = html[p++];
                        int end = html.IndexOf(q, p);
                        if (end < 0) end = n;
                        vs = p; ve = end;
                        p = Math.Min(n, end + 1);
                    }
                    else
                    {
                        vs = p;
                        while (p < n && !IsSpace(html[p]) && html[p] != '>')
                            p++;
                        ve = p;
                    }
                    if (name != null)
                        value = HtmlEntities.Decode(html.Substring(vs, ve - vs));
                }
                if (hasName)
                    selfClosed = false;
                if (name != null)
                    element.SetAttribute(name, value);
            }
            return selfClosed;
        }

        private static int SkipRawText(string html, int from, string tag)
        {
            FindEndTag(html, from, tag, out int after);
            return after;
        }

        /// <summary>Index where &lt;/tag starts (or the end), and the index just after its '&gt;'.</summary>
        private static int FindEndTag(string html, int from, string tag, out int after)
        {
            int n = html.Length;
            int p = from;
            while (p < n)
            {
                int lt = html.IndexOf("</", p, StringComparison.Ordinal);
                if (lt < 0) break;
                int endName = lt + 2 + tag.Length;
                if (endName <= n &&
                    string.Compare(html, lt + 2, tag, 0, tag.Length, StringComparison.OrdinalIgnoreCase) == 0 &&
                    (endName == n || IsSpace(html[endName]) || html[endName] == '>' || html[endName] == '/'))
                {
                    int gt = endName < n ? html.IndexOf('>', endName) : -1;
                    after = gt < 0 ? n : gt + 1;
                    return lt;
                }
                p = lt + 2;
            }
            after = n;
            return n;
        }

        /// <summary>Only whitespace, '/' or '&gt;' may follow a raw-text end tag name, so
        /// &lt;/stylex&gt; does not close &lt;style&gt;.</summary>
        private static bool IsEndTagDelimiter(char c)
            => c == '>' || c == '/' || c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\f';

        private static string CharsetFromMeta(HtmlNode meta)
        {
            string cs = meta.GetAttribute("charset");
            if (!string.IsNullOrEmpty(cs))
                return cs.Trim().ToLowerInvariant();
            string equiv = meta.GetAttribute("http-equiv");
            if (equiv != null && equiv.Equals("content-type", StringComparison.OrdinalIgnoreCase))
                return WebTextDecoder.CharsetFromContentType(meta.GetAttribute("content"));
            return null;
        }

        /// <summary>Attributes read by the layout, forms and charset detection.</summary>
        private static readonly string[] KeptAttributes =
        {
            "href", "id", "name", "type", "value", "alt", "style", "hidden", "aria-hidden", "action", "method",
            "checked", "selected", "disabled", "placeholder", "size", "start", "charset", "http-equiv", "content",
            "class", "rel", "media", "bgcolor", "color", "align", "text", "src", "data-src", "width", "height",
            "colspan", "rowspan", "scope", "headers", "valign", "border", "cellpadding", "cellspacing", "reversed",
            "title", "tabindex", "role", "for", "lang", "dir", "required", "readonly", "maxlength", "min", "max",
            "step", "pattern", "multiple", "rows", "cols", "viewbox", "xmlns", "d", "fill", "stroke", "stroke-width",
            "cx", "cy", "r", "rx", "ry", "x", "y", "x1", "y1", "x2", "y2", "points", "transform"
        };

        public const int MaxStyleSources = 64;

        /// <summary>True for a media attribute that applies to a screen (absent, all, screen, or a comma-separated list containing a screen query).</summary>
        private static bool ScreenMedia(string media)
        {
            if (string.IsNullOrWhiteSpace(media))
                return true;
            int n = media.Length;
            int i = 0;
            bool anyPart = false;
            while (i < n)
            {
                int comma = media.IndexOf(',', i);
                int end = comma < 0 ? n : comma;
                int s = i;
                while (s < end && IsSpace(media[s])) s++;
                int e = end;
                while (e > s && IsSpace(media[e - 1])) e--;
                if (s < e)
                {
                    anyPart = true;
                    if (IsScreenMediaQuery(media, s, e))
                        return true;
                }
                i = comma < 0 ? n : comma + 1;
            }
            return !anyPart;
        }

        private static bool IsScreenMediaQuery(string media, int s, int e)
        {
            bool negated = false;
            int firstEnd = s;
            while (firstEnd < e && !IsSpace(media[firstEnd]) && media[firstEnd] != '(')
                firstEnd++;
            int firstLen = firstEnd - s;
            if (firstLen == 4 && string.Compare(media, s, "only", 0, 4, StringComparison.OrdinalIgnoreCase) == 0)
            {
                s = firstEnd;
                while (s < e && IsSpace(media[s])) s++;
            }
            else if (firstLen == 3 && string.Compare(media, s, "not", 0, 3, StringComparison.OrdinalIgnoreCase) == 0)
            {
                negated = true;
                s = firstEnd;
                while (s < e && IsSpace(media[s])) s++;
            }
            if (s >= e)
                return false;
            if (media[s] == '(')
                return !negated;
            int typeEnd = s;
            while (typeEnd < e && !IsSpace(media[typeEnd]) && media[typeEnd] != '(')
                typeEnd++;
            int typeLen = typeEnd - s;
            if (negated)
            {
                bool isScreenOrAll =
                    (typeLen == 3 && string.Compare(media, s, "all", 0, 3, StringComparison.OrdinalIgnoreCase) == 0) ||
                    (typeLen == 6 && string.Compare(media, s, "screen", 0, 6, StringComparison.OrdinalIgnoreCase) == 0);
                return !isScreenOrAll;
            }
            bool isNonScreen =
                (typeLen == 5 && string.Compare(media, s, "print", 0, 5, StringComparison.OrdinalIgnoreCase) == 0) ||
                (typeLen == 6 && string.Compare(media, s, "speech", 0, 6, StringComparison.OrdinalIgnoreCase) == 0) ||
                (typeLen == 5 && string.Compare(media, s, "aural", 0, 5, StringComparison.OrdinalIgnoreCase) == 0) ||
                (typeLen == 7 && string.Compare(media, s, "braille", 0, 7, StringComparison.OrdinalIgnoreCase) == 0);
            return !isNonScreen;
        }

        private static bool HasToken(string list, string token)
        {
            int n = list.Length;
            int i = 0;
            while (i < n)
            {
                while (i < n && IsSpace(list[i])) i++;
                int s = i;
                while (i < n && !IsSpace(list[i])) i++;
                if (i - s == token.Length && string.Compare(list, s, token, 0, token.Length, StringComparison.OrdinalIgnoreCase) == 0)
                    return true;
            }
            return false;
        }

        private static readonly string[] CommonTags =
        {
            "a", "div", "span", "li", "p", "td", "tr", "ul", "b", "i", "img", "br", "th", "table", "tbody", "sup",
            "h1", "h2", "h3", "h4", "h5", "h6", "ol", "input", "label", "small", "code", "em", "strong", "cite",
            "abbr", "link", "meta", "script", "style", "nav", "main", "header", "footer", "section", "form",
            "button", "option", "select", "dl", "dt", "dd", "pre", "blockquote", "hr", "figure", "figcaption",
            "caption", "thead", "tfoot", "colgroup", "html", "head", "body", "title", "article", "aside",
            "details", "summary", "dialog", "textarea", "noscript", "fieldset", "legend", "mark", "time",
            "sub", "s", "u", "del", "ins", "svg", "rect", "circle", "ellipse", "line", "polygon", "polyline",
            "path", "g"
        };

        /// <summary>The table's string for html[start..start+len] (ASCII case-insensitive), or null.</summary>
        private static string Known(string html, int start, int len, string[] table)
        {
            for (int k = 0; k < table.Length; k++)
            {
                string t = table[k];
                if (t.Length != len)
                    continue;
                int j = 0;
                while (j < len)
                {
                    char c = html[start + j];
                    if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
                    if (c != t[j]) break;
                    j++;
                }
                if (j == len)
                    return t;
            }
            return null;
        }

        /// <summary>A lower-case element name, shared for common tags instead of a new string each time.</summary>
        private static string Name(string html, int start, int len, string[] common)
            => Known(html, start, len, common) ?? html.Substring(start, len).ToLowerInvariant();

        private static bool IsSpace(char c) => c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f';

        private static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
    }
}
