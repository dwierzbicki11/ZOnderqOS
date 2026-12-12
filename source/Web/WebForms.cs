#nullable disable
using System;
using System.Collections.Generic;
using System.Text;

namespace ZonderqOS.Web
{
    public enum WebControlType
    {
        Text,       // text, search, email, url, tel, number and other one-line fields
        Password,
        TextArea,
        Checkbox,
        Radio,
        Select,
        Submit,     // input type=submit/image, button (type submit or none)
        Hidden,
        Inert       // reset, plain buttons, file pickers: shown, do nothing
    }

    /// <summary>One form control and its current state (what the user typed or picked).</summary>
    public sealed class WebControl
    {
        public int Index;               // position in WebForms.Controls
        public HtmlNode Node;
        public WebForm Form;
        public WebControlType Type;
        public string Name;             // null or "" when the control is not submitted
        public string Value = string.Empty;
        public bool Checked;
        public bool Disabled;
        public int Size;                // text fields: width in characters
        public string Placeholder;
        public string Label;            // buttons: the caption
        public readonly List<string> OptionValues = new List<string>();
        public readonly List<string> OptionLabels = new List<string>();
        public int Selected;

        public bool IsTextEntry => Type == WebControlType.Text || Type == WebControlType.Password || Type == WebControlType.TextArea;

        /// <summary>The text shown for a select: the picked option's label.</summary>
        public string SelectedLabel => Selected >= 0 && Selected < OptionLabels.Count ? OptionLabels[Selected] : string.Empty;
    }

    public sealed class WebForm
    {
        public HtmlNode Node;
        public string Action;           // the raw action attribute ("" = the page itself)
        public bool IsPost;
        public readonly List<WebControl> Controls = new List<WebControl>();
    }

    /// <summary>A request a form submission produces: a GET address, or a POST with a body.</summary>
    public sealed class WebSubmission
    {
        public WebUrl Url;
        public string PostBody;         // null for GET
        public string Error;
        /// <summary>A non-empty password field was sent: the request must not be kept or replayed.</summary>
        public bool HasPassword;
    }

    /// <summary>
    /// The forms of a page, built once from the document. Layouts point at the
    /// controls by index, so values survive a relayout (a window resize).
    /// </summary>
    public sealed class WebForms
    {
        public readonly List<WebForm> Forms = new List<WebForm>();
        public readonly List<WebControl> Controls = new List<WebControl>();
        private readonly Dictionary<HtmlNode, WebControl> _byNode = new Dictionary<HtmlNode, WebControl>();

        public WebControl ForNode(HtmlNode n) => n != null && _byNode.TryGetValue(n, out WebControl c) ? c : null;

        public static WebForms Build(HtmlDocument doc)
        {
            var f = new WebForms();
            if (doc?.Root != null)
                f.Collect(doc.Root, null);
            return f;
        }

        private void Collect(HtmlNode n, WebForm form)
        {
            if (n.IsText || n.Children == null)
                return;
            for (int i = 0; i < n.Children.Count; i++)
            {
                HtmlNode c = n.Children[i];
                if (c.IsText)
                    continue;
                switch (c.Tag)
                {
                    case "form":
                    {
                        // Nested forms are invalid HTML: the outer one wins, as in browsers.
                        WebForm inner = form;
                        if (inner == null)
                        {
                            inner = new WebForm
                            {
                                Node = c,
                                Action = (c.GetAttribute("action") ?? string.Empty).Trim(),
                                IsPost = string.Equals((c.GetAttribute("method") ?? "get").Trim(), "post", StringComparison.OrdinalIgnoreCase)
                            };
                            Forms.Add(inner);
                        }
                        Collect(c, inner);
                        break;
                    }
                    case "input": case "button": case "select": case "textarea":
                        if (form != null)
                            Add(MakeControl(c), form);
                        if (c.Tag == "button")
                            continue; // its content is its caption, not more controls
                        break;
                    default:
                        Collect(c, form);
                        break;
                }
            }
        }

        private void Add(WebControl c, WebForm form)
        {
            c.Form = form;
            c.Index = Controls.Count;
            Controls.Add(c);
            form.Controls.Add(c);
            _byNode[c.Node] = c;
        }

        private static WebControl MakeControl(HtmlNode n)
        {
            var c = new WebControl
            {
                Node = n,
                Name = n.GetAttribute("name"),
                Disabled = n.GetAttribute("disabled") != null,
                Placeholder = n.GetAttribute("placeholder")
            };
            string value = n.GetAttribute("value");

            if (n.Tag == "textarea")
            {
                c.Type = WebControlType.TextArea;
                c.Value = WebText.ToDisplayable(n.InnerText());
                c.Size = 40;
                return c;
            }
            if (n.Tag == "select")
            {
                c.Type = WebControlType.Select;
                c.Selected = 0;
                AddOptions(n, c);
                return c;
            }
            if (n.Tag == "button")
            {
                string bt = (n.GetAttribute("type") ?? "submit").Trim().ToLowerInvariant();
                c.Type = bt == "submit" ? WebControlType.Submit : WebControlType.Inert;
                c.Value = value ?? string.Empty;
                c.Label = WebText.ToDisplayable(n.InnerText());
                if (c.Label.Length == 0) c.Label = "Submit";
                return c;
            }

            string type = (n.GetAttribute("type") ?? "text").Trim().ToLowerInvariant();
            switch (type)
            {
                case "hidden":
                    c.Type = WebControlType.Hidden;
                    c.Value = value ?? string.Empty;
                    break;
                case "password":
                    c.Type = WebControlType.Password;
                    c.Value = value ?? string.Empty;
                    break;
                case "checkbox":
                case "radio":
                    c.Type = type == "checkbox" ? WebControlType.Checkbox : WebControlType.Radio;
                    c.Value = value ?? "on";
                    c.Checked = n.GetAttribute("checked") != null;
                    break;
                case "submit":
                case "image":
                    c.Type = WebControlType.Submit;
                    c.Value = value ?? string.Empty;
                    c.Label = !string.IsNullOrEmpty(value) ? value : type == "image" ? (n.GetAttribute("alt") ?? "Submit") : "Submit";
                    break;
                case "reset":
                case "button":
                case "file":
                    c.Type = WebControlType.Inert;
                    c.Label = !string.IsNullOrEmpty(value) ? value : type == "reset" ? "Reset" : type == "file" ? "File" : "Button";
                    break;
                default:
                    c.Type = WebControlType.Text;
                    c.Value = WebText.ToDisplayable(value ?? string.Empty);
                    break;
            }
            c.Label = c.Label == null ? null : WebText.ToDisplayable(c.Label);
            if (int.TryParse(n.GetAttribute("size"), out int size) && size > 0)
                c.Size = Math.Min(size, 80);
            else
                c.Size = 24;
            return c;
        }

        private static void AddOptions(HtmlNode n, WebControl c)
        {
            if (n.Children == null)
                return;
            foreach (HtmlNode o in n.Children)
            {
                if (o.IsText) continue;
                if (o.Tag == "option")
                {
                    string label = WebText.ToDisplayable(o.InnerText());
                    c.OptionLabels.Add(label);
                    c.OptionValues.Add(o.GetAttribute("value") ?? label);
                    if (o.GetAttribute("selected") != null)
                        c.Selected = c.OptionLabels.Count - 1;
                }
                else
                {
                    AddOptions(o, c); // optgroup
                }
            }
        }

        // ---- interaction ---------------------------------------------------------

        /// <summary>Clicks a checkbox or radio button (a radio unchecks the others of its group).</summary>
        public void Toggle(WebControl c)
        {
            if (c == null || c.Disabled)
                return;
            if (c.Type == WebControlType.Checkbox)
            {
                c.Checked = !c.Checked;
            }
            else if (c.Type == WebControlType.Radio)
            {
                foreach (WebControl o in c.Form.Controls)
                    if (o.Type == WebControlType.Radio && o.Name == c.Name)
                        o.Checked = false;
                c.Checked = true;
            }
            else if (c.Type == WebControlType.Select && c.OptionLabels.Count > 0)
            {
                c.Selected = (c.Selected + 1) % c.OptionLabels.Count;
            }
        }

        /// <summary>
        /// The request that submitting <paramref name="form"/> makes; <paramref name="submitter"/>
        /// is the button pressed (null for Enter in a field). Fields are sent as UTF-8,
        /// application/x-www-form-urlencoded. Returns null when the action is not http(s).
        /// </summary>
        public static WebSubmission Submit(WebForm form, WebControl submitter, WebUrl pageUrl)
        {
            if (form == null)
                return null;
            var data = new StringBuilder();
            bool hasPassword = false;
            foreach (WebControl c in form.Controls)
            {
                if (c.Disabled || string.IsNullOrEmpty(c.Name))
                    continue;
                string value;
                switch (c.Type)
                {
                    case WebControlType.Text: case WebControlType.Password: case WebControlType.TextArea:
                    case WebControlType.Hidden:
                        value = c.Value ?? string.Empty;
                        if (c.Type == WebControlType.Password && value.Length > 0)
                            hasPassword = true;
                        break;
                    case WebControlType.Checkbox: case WebControlType.Radio:
                        if (!c.Checked) continue;
                        value = c.Value;
                        break;
                    case WebControlType.Select:
                        if (c.OptionValues.Count == 0) continue;
                        value = c.OptionValues[Math.Max(0, Math.Min(c.Selected, c.OptionValues.Count - 1))];
                        break;
                    case WebControlType.Submit:
                        if (!ReferenceEquals(c, submitter)) continue;
                        value = c.Value ?? string.Empty;
                        break;
                    default:
                        continue;
                }
                if (data.Length > 0) data.Append('&');
                data.Append(WebUrl.EscapeQuery(c.Name)).Append('=').Append(WebUrl.EscapeQuery(value));
            }

            WebUrl action = string.IsNullOrEmpty(form.Action) ? pageUrl : pageUrl?.Resolve(form.Action);
            if (action == null && !WebUrl.TryParse(form.Action, out action))
                return null;
            if (action.IsAbout)
                return null;

            if (hasPassword && !form.IsPost)
                return new WebSubmission { Error = "Password form fields cannot be submitted using GET." };

            if (form.IsPost)
                return new WebSubmission { Url = action.WithoutFragment(), PostBody = data.ToString(), HasPassword = hasPassword };

            // GET: the form data replaces the action's query.
            string doc = action.WithoutFragment().ToString();
            int q = doc.IndexOf('?');
            if (q >= 0) doc = doc.Substring(0, q);
            return WebUrl.TryParse(doc + "?" + data, out WebUrl target) ? new WebSubmission { Url = target, HasPassword = hasPassword } : null;
        }
    }
}
