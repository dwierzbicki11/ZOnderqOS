#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Icons;
using ZonderqOS.SystemCore;
using ZonderqOS.Web;

namespace ZonderqOS.GUI.Apps
{
    /// <summary>
    /// ZonderqOS Web: a text browser over the system HTTP/HTTPS client.
    /// Pages load on a background thread; the layout is computed once per page
    /// and width, and only the visible lines are drawn.
    /// </summary>
    public sealed class WebBrowserApp : Application
    {
        private const int ToolbarHeight = 38;
        private const int StatusHeight = 22;
        private const int ScrollbarWidth = 12;
        private const int ButtonW = 34;
        private const int MaxCachedPages = 6;
        private const string HomeUrl = "about:home";

        private sealed class HistoryEntry
        {
            public WebUrl Url;
            public WebPage Page;     // null when dropped from the cache
            public int ScrollY;
            public string PostBody;  // a form POST: sent again on reload
        }

        private sealed class FontMeasurer : IWebTextMeasurer
        {
            public int Width(string text, WebFont font) => ModernFontAtlas.MeasureWidth(text, (ModernFontSize)font);
            public int LineHeight(WebFont font) => ModernFontAtlas.LineHeight((ModernFontSize)font);
        }

        private static readonly FontMeasurer Measurer = new FontMeasurer();

        private readonly Action closeCallback;
        private readonly List<HistoryEntry> history = new List<HistoryEntry>();
        private int historyIndex = -1;

        private WebPage page;
        private WebLayout layout;
        private int scrollY;

        // Address bar
        private string addressText = string.Empty;
        private bool addressFocused;
        private bool addressSelectAll;
        private int caret;

        // Form field with the keyboard focus (index into page.Forms.Controls), -1 for none
        private int focusedControl = -1;
        private int fieldCaret;
        private int hoverControl = -1;

        // Loading (background thread -> UI thread hand-off)
        private int loadSequence;
        private volatile bool loading;
        private volatile WebPage loadedPage;
        private int loadedSequence;
        private WebUrl loadingUrl;
        private bool loadingAddsHistory;
        private string loadingPostBody;
        private int loadingRestoreScroll;
        private string statusText = "Ready";
        private int spinner;

        // Mouse
        private int hoverLink = -1;
        private int hoverButton = -1;
        private bool draggingThumb;
        private int dragOffset;
        private string cachedHoverUrl = string.Empty;
        private int cachedHoverLink = -2;
        private string cachedTitle = string.Empty;

        public WebBrowserApp(int x, int y, Action onClose, string startUrl = null) : base("Web Browser")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 880, 600, "Web Browser");
            Window.CloseAction = Close;
            Navigate(WebUrl.FromUserInput(startUrl ?? HomeUrl), true, 0);
        }

        // While a page loads, redraw only a few times a second: on one CPU core a
        // full-screen frame every 15 ms would starve the thread that downloads and
        // parses the page.
        private const long LoadingFrameMs = 250;
        private long lastFrameTicks;

        public override bool NeedsContinuousRedraw =>
            loadedPage != null || draggingThumb ||
            (loading && (Stopwatch.GetTimestamp() - lastFrameTicks) * 1000 / Stopwatch.Frequency >= LoadingFrameMs);

        public override void Close()
        {
            loadSequence++; // ignore a load still in flight
            base.Close();
            closeCallback?.Invoke();
        }

        // ---- navigation -------------------------------------------------------

        private void Navigate(WebUrl url, bool addToHistory, int restoreScroll, string postBody = null)
        {
            if (url == null)
            {
                statusText = "Invalid address";
                return;
            }
            focusedControl = -1;

            // Same document, only the fragment differs: scroll, no reload.
            if (postBody == null && page != null && url.Fragment != null && url.DocumentUrl == page.Url.DocumentUrl && !loading)
            {
                if (addToHistory)
                    PushHistory(url, page);
                ScrollToFragment(url.Fragment);
                addressText = url.ToString();
                return;
            }

            addressText = url.ToString();
            addressFocused = false;
            loadingUrl = url;
            loadingAddsHistory = addToHistory;
            loadingRestoreScroll = restoreScroll;
            loadingPostBody = postBody;
            hoverLink = -1;
            hoverControl = -1;

            if (url.IsAbout)
            {
                // Built-in pages need no network: load them now.
                loadSequence++;
                FinishLoad(WebPage.About(url));
                return;
            }

            int seq = ++loadSequence;
            int layoutWidth = ViewW;
            loading = true;
            statusText = "Connecting to " + url.Host + " ...";
            try
            {
                var thread = new Thread(() =>
                {
                    WebPage result;
                    try
                    {
                        result = WebFetcher.Load(url, postBody);
                        // Lay the page out here too, so a big page does not freeze
                        // the desktop while the GUI thread would compute it.
                        long ls = Stopwatch.GetTimestamp();
                        result.GetLayout(layoutWidth, Measurer);
                        result.LayoutMs = (Stopwatch.GetTimestamp() - ls) * 1000 / Stopwatch.Frequency;
                    }
                    catch (Exception ex)
                    {
                        result = WebPage.Error(url, "Could not load the page", ex.Message);
                    }
                    loadedSequence = seq;
                    loadedPage = result;
                });
                thread.IsBackground = true;
                thread.Name = "web-load";
                thread.Start();
            }
            catch (Exception ex)
            {
                loading = false;
                FinishLoad(WebPage.Error(url, "Could not start loading", ex.Message));
            }
        }

        public override void Update()
        {
            WebPage arrived = loadedPage;
            if (arrived == null)
                return;
            loadedPage = null;
            if (loadedSequence != loadSequence)
                return; // a newer navigation or Stop superseded this load
            loading = false;
            FinishLoad(arrived);
        }

        private void FinishLoad(WebPage newPage)
        {
            page = newPage;
            layout = null;
            scrollY = 0;
            focusedControl = -1;
            hoverControl = -1;
            addressText = newPage.Url != null ? newPage.Url.ToString() : addressText;
            cachedTitle = newPage.Title;
            Window.Title = newPage.Title + " - Web Browser";

            if (loadingAddsHistory)
            {
                PushHistory(newPage.Url ?? loadingUrl, newPage);
                history[historyIndex].PostBody = loadingPostBody;
            }
            else if (historyIndex >= 0 && historyIndex < history.Count)
                history[historyIndex].Page = newPage;

            long layoutStart = Stopwatch.GetTimestamp();
            EnsureLayout();
            long layoutMs = (Stopwatch.GetTimestamp() - layoutStart) * 1000 / Stopwatch.Frequency + newPage.LayoutMs;
            if (loadingRestoreScroll > 0)
                scrollY = loadingRestoreScroll;
            else if (newPage.Url?.Fragment != null)
                ScrollToFragment(newPage.Url.Fragment);
            ClampScroll();

            statusText = newPage.IsError
                ? "Error"
                : "Done  " + FormatSize(newPage.Bytes) + (string.IsNullOrEmpty(newPage.Charset) ? string.Empty : "  " + newPage.Charset);
            if (!string.IsNullOrEmpty(newPage.LoadTiming) && newPage.LoadMs > 0)
            {
                // Measured once per load (not for pages shown again from history).
                string timing = WebFetcher.Sec(newPage.LoadMs + layoutMs) + ": " + newPage.LoadTiming + ", layout " + WebFetcher.Sec(layoutMs);
                statusText += "  in " + timing;
                SystemLogger.Log(SystemLogLevel.Info, "WEB", (newPage.Url?.ToString() ?? "?") + " " + FormatSize(newPage.Bytes) + " in " + timing);
                newPage.LoadMs = 0;
            }
        }

        private void PushHistory(WebUrl url, WebPage p)
        {
            if (historyIndex >= 0 && historyIndex < history.Count)
                history[historyIndex].ScrollY = scrollY;
            if (historyIndex < history.Count - 1)
                history.RemoveRange(historyIndex + 1, history.Count - historyIndex - 1);
            history.Add(new HistoryEntry { Url = url, Page = p });
            historyIndex = history.Count - 1;

            // Keep only the most recent pages in memory.
            int kept = 0;
            for (int i = history.Count - 1; i >= 0; i--)
            {
                if (history[i].Page == null) continue;
                if (++kept > MaxCachedPages) history[i].Page = null;
            }
        }

        private void GoHistory(int delta)
        {
            int target = historyIndex + delta;
            if (target < 0 || target >= history.Count)
                return;
            if (historyIndex >= 0 && historyIndex < history.Count)
                history[historyIndex].ScrollY = scrollY;
            historyIndex = target;
            HistoryEntry e = history[target];
            if (e.Page != null)
            {
                loadSequence++;
                loading = false;
                loadingAddsHistory = false;
                loadingRestoreScroll = e.ScrollY;
                FinishLoad(e.Page);
                scrollY = e.ScrollY;
                ClampScroll();
                return;
            }
            Navigate(e.Url, false, e.ScrollY, e.PostBody);
        }

        private void Reload()
        {
            if (historyIndex >= 0 && historyIndex < history.Count)
            {
                HistoryEntry e = history[historyIndex];
                e.Page = null;
                Navigate(e.Url, false, scrollY, e.PostBody);
            }
        }

        private void Stop()
        {
            if (!loading)
                return;
            loadSequence++;
            loading = false;
            statusText = "Stopped";
            addressText = page?.Url?.ToString() ?? addressText;
        }

        private void FollowLink(int index)
        {
            if (layout == null || index < 0 || index >= layout.Links.Count)
                return;
            WebLink link = layout.Links[index];
            if (link.Target == null)
            {
                statusText = "This link type is not supported: " + Shorten(link.Href, 60);
                return;
            }
            Navigate(link.Target, true, 0);
        }

        private void ScrollToFragment(string fragment)
        {
            EnsureLayout();
            if (layout != null && fragment != null && layout.Anchors.TryGetValue(fragment, out int y))
                scrollY = y;
            else if (string.IsNullOrEmpty(fragment) || fragment == "top")
                scrollY = 0;
            ClampScroll();
        }

        // ---- geometry ----------------------------------------------------------

        private int ContentX => Window.X + 8;
        private int ContentY => Window.Y + 38;
        private int ContentW => Math.Max(1, Window.Width - 16);
        private int ContentH => Math.Max(1, Window.Height - 46);

        private int ViewX => ContentX;
        private int ViewY => ContentY + ToolbarHeight;
        private int ViewW => Math.Max(60, ContentW - ScrollbarWidth);
        private int ViewH => Math.Max(20, ContentH - ToolbarHeight - StatusHeight);

        private int AddressX => ContentX + 4 + (ButtonW + 4) * 4;
        private int AddressW => Math.Max(80, ContentW - (AddressX - ContentX) - 54);
        private int GoX => AddressX + AddressW + 6;

        private void EnsureLayout()
        {
            if (page == null)
                return;
            layout = page.GetLayout(ViewW, Measurer);
        }

        private int MaxScroll => layout == null ? 0 : Math.Max(0, layout.ContentHeight - ViewH);

        private void ClampScroll()
        {
            if (scrollY > MaxScroll) scrollY = MaxScroll;
            if (scrollY < 0) scrollY = 0;
        }

        // ---- input -------------------------------------------------------------

        public override void HandleKeyboard(KeyEvent key)
        {
            bool ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
            bool alt = (key.Modifiers & ConsoleModifiers.Alt) != 0;
            bool shift = (key.Modifiers & ConsoleModifiers.Shift) != 0;

            if ((ctrl && key.Key == ConsoleKeyEx.L) || key.Key == ConsoleKeyEx.F6)
            {
                FocusAddress();
                return;
            }
            if (key.Key == ConsoleKeyEx.F5 || (ctrl && key.Key == ConsoleKeyEx.R))
            {
                Reload();
                return;
            }
            if (alt && key.Key == ConsoleKeyEx.LeftArrow) { GoHistory(-1); return; }
            if (alt && key.Key == ConsoleKeyEx.RightArrow) { GoHistory(1); return; }

            if (addressFocused)
            {
                HandleAddressKey(key);
                return;
            }
            if (FocusedField != null)
            {
                HandleFieldKey(key, FocusedField);
                return;
            }
            if (key.Key == ConsoleKeyEx.Tab)
            {
                FocusNextField(shift ? -1 : 1);
                return;
            }

            EnsureLayout();
            int pageStep = Math.Max(40, ViewH - 40);
            switch (key.Key)
            {
                case ConsoleKeyEx.Escape: Stop(); return;
                case ConsoleKeyEx.Backspace: GoHistory(shift ? 1 : -1); return;
                case ConsoleKeyEx.UpArrow: scrollY -= 40; break;
                case ConsoleKeyEx.DownArrow: scrollY += 40; break;
                case ConsoleKeyEx.PageUp: scrollY -= pageStep; break;
                case ConsoleKeyEx.PageDown: scrollY += pageStep; break;
                case ConsoleKeyEx.Spacebar: scrollY += shift ? -pageStep : pageStep; break;
                case ConsoleKeyEx.Home: scrollY = 0; break;
                case ConsoleKeyEx.End: scrollY = MaxScroll; break;
                default: return;
            }
            ClampScroll();
        }

        private void FocusAddress()
        {
            focusedControl = -1;
            addressFocused = true;
            addressSelectAll = true;
            caret = addressText.Length;
        }

        private void HandleAddressKey(KeyEvent key)
        {
            switch (key.Key)
            {
                case ConsoleKeyEx.Enter:
                case ConsoleKeyEx.NumEnter:
                    addressFocused = false;
                    Navigate(WebUrl.FromUserInput(addressText), true, 0);
                    return;
                case ConsoleKeyEx.Escape:
                    addressFocused = false;
                    addressText = page?.Url?.ToString() ?? string.Empty;
                    return;
                case ConsoleKeyEx.Backspace:
                    if (addressSelectAll) { addressText = string.Empty; caret = 0; addressSelectAll = false; return; }
                    if (caret > 0)
                    {
                        addressText = addressText.Remove(caret - 1, 1);
                        caret--;
                    }
                    return;
                case ConsoleKeyEx.Delete:
                    if (addressSelectAll) { addressText = string.Empty; caret = 0; addressSelectAll = false; return; }
                    if (caret < addressText.Length)
                        addressText = addressText.Remove(caret, 1);
                    return;
                case ConsoleKeyEx.LeftArrow:
                    addressSelectAll = false;
                    if (caret > 0) caret--;
                    return;
                case ConsoleKeyEx.RightArrow:
                    addressSelectAll = false;
                    if (caret < addressText.Length) caret++;
                    return;
                case ConsoleKeyEx.Home:
                    addressSelectAll = false;
                    caret = 0;
                    return;
                case ConsoleKeyEx.End:
                    addressSelectAll = false;
                    caret = addressText.Length;
                    return;
            }

            char c = key.KeyChar;
            if (c == '\0' || char.IsControl(c) || addressText.Length >= 2000)
                return;
            if (addressSelectAll)
            {
                addressText = string.Empty;
                caret = 0;
                addressSelectAll = false;
            }
            addressText = addressText.Insert(caret, c.ToString());
            caret++;
        }

        // ---- forms ---------------------------------------------------------------

        private WebControl ControlByIndex(int index)
        {
            if (page == null || index < 0)
                return null;
            var controls = page.Forms.Controls;
            return index < controls.Count ? controls[index] : null;
        }

        private WebControl FocusedField => ControlByIndex(focusedControl);

        private void FocusField(WebControl c)
        {
            if (c == null || !c.IsTextEntry || c.Disabled)
                return;
            addressFocused = false;
            focusedControl = c.Index;
            fieldCaret = c.Value.Length;
            ScrollControlIntoView(c.Index);
        }

        /// <summary>Tab / Shift+Tab: the next text field of the page, in document order.</summary>
        private void FocusNextField(int dir)
        {
            if (page == null)
                return;
            var controls = page.Forms.Controls;
            int n = controls.Count;
            int start = focusedControl >= 0 ? focusedControl : (dir > 0 ? -1 : n);
            for (int step = 1; step <= n; step++)
            {
                int i = ((start + dir * step) % n + n) % n;
                WebControl c = controls[i];
                if (c.IsTextEntry && !c.Disabled && layout != null && layout.ControlTop(i) >= 0)
                {
                    FocusField(c);
                    return;
                }
            }
        }

        private void ScrollControlIntoView(int index)
        {
            EnsureLayout();
            int top = layout == null ? -1 : layout.ControlTop(index);
            if (top < 0)
                return;
            if (top < scrollY)
                scrollY = Math.Max(0, top - 20);
            else if (top + 32 > scrollY + ViewH)
                scrollY = top + 32 - ViewH + 20;
            ClampScroll();
        }

        /// <summary>A click on a control: focus a field, toggle a box, cycle a select, press a button.</summary>
        private void ActivateControl(WebControl c)
        {
            if (c == null || c.Disabled)
                return;
            switch (c.Type)
            {
                case WebControlType.Text:
                case WebControlType.Password:
                case WebControlType.TextArea:
                    FocusField(c);
                    break;
                case WebControlType.Checkbox:
                case WebControlType.Radio:
                case WebControlType.Select:
                    focusedControl = -1;
                    page.Forms.Toggle(c);
                    break;
                case WebControlType.Submit:
                    SubmitForm(c.Form, c);
                    break;
                default:
                    statusText = "This button needs JavaScript";
                    break;
            }
        }

        private void SubmitForm(WebForm form, WebControl submitter)
        {
            WebSubmission sub = WebForms.Submit(form, submitter, page?.Url);
            if (sub == null)
            {
                statusText = "This form cannot be sent";
                return;
            }
            Navigate(sub.Url, true, 0, sub.PostBody);
        }

        private void HandleFieldKey(KeyEvent key, WebControl c)
        {
            string v = c.Value ?? string.Empty;
            if (fieldCaret > v.Length) fieldCaret = v.Length;
            switch (key.Key)
            {
                case ConsoleKeyEx.Enter:
                case ConsoleKeyEx.NumEnter:
                    if (c.Type == WebControlType.TextArea && (key.Modifiers & ConsoleModifiers.Control) == 0)
                    {
                        c.Value = v.Insert(fieldCaret, " ");  // one-line box: a new line becomes a space
                        fieldCaret++;
                        return;
                    }
                    focusedControl = -1;
                    SubmitForm(c.Form, null);
                    return;
                case ConsoleKeyEx.Escape:
                    focusedControl = -1;
                    return;
                case ConsoleKeyEx.Tab:
                    FocusNextField((key.Modifiers & ConsoleModifiers.Shift) != 0 ? -1 : 1);
                    return;
                case ConsoleKeyEx.Backspace:
                    if (fieldCaret > 0) { c.Value = v.Remove(fieldCaret - 1, 1); fieldCaret--; }
                    return;
                case ConsoleKeyEx.Delete:
                    if (fieldCaret < v.Length) c.Value = v.Remove(fieldCaret, 1);
                    return;
                case ConsoleKeyEx.LeftArrow:
                    if (fieldCaret > 0) fieldCaret--;
                    return;
                case ConsoleKeyEx.RightArrow:
                    if (fieldCaret < v.Length) fieldCaret++;
                    return;
                case ConsoleKeyEx.Home:
                    fieldCaret = 0;
                    return;
                case ConsoleKeyEx.End:
                    fieldCaret = v.Length;
                    return;
            }
            char ch = key.KeyChar;
            if (ch == '\0' || char.IsControl(ch) || v.Length >= 2000)
                return;
            c.Value = v.Insert(fieldCaret, ch.ToString());
            fieldCaret++;
        }

        public override void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            base.HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked, rightClicked, rightWasClicked);
            if (!Window.Visible || Window.IsMinimized)
                return;

            bool press = leftClicked && !leftWasClicked;
            EnsureLayout();

            // Scrollbar drag
            int trackX = ViewX + ViewW;
            if (draggingThumb)
            {
                if (!leftClicked)
                {
                    draggingThumb = false;
                }
                else
                {
                    GetThumb(out int thumbY, out int thumbH);
                    int track = ViewH - thumbH;
                    if (track > 0)
                        scrollY = (int)((long)(mouseY - dragOffset - ViewY) * MaxScroll / track);
                    ClampScroll();
                }
                return;
            }

            // Toolbar
            hoverButton = -1;
            int barY = ContentY + 5;
            if (mouseY >= barY && mouseY < barY + 28)
            {
                for (int b = 0; b < 4; b++)
                {
                    int bx = ContentX + 4 + b * (ButtonW + 4);
                    if (mouseX >= bx && mouseX < bx + ButtonW) hoverButton = b;
                }
                if (mouseX >= GoX && mouseX < GoX + 44) hoverButton = 4;
            }

            if (press)
            {
                if (hoverButton >= 0)
                {
                    switch (hoverButton)
                    {
                        case 0: GoHistory(-1); break;
                        case 1: GoHistory(1); break;
                        case 2: if (loading) Stop(); else Reload(); break;
                        case 3: Navigate(WebUrl.FromUserInput(HomeUrl), true, 0); break;
                        case 4:
                            addressFocused = false;
                            Navigate(WebUrl.FromUserInput(addressText), true, 0);
                            break;
                    }
                    return;
                }

                bool inAddress = mouseX >= AddressX && mouseX < AddressX + AddressW && mouseY >= barY && mouseY < barY + 28;
                if (inAddress)
                {
                    if (!addressFocused) FocusAddress();
                    else addressSelectAll = false;
                    return;
                }
                if (addressFocused)
                {
                    addressFocused = false;
                    addressText = page?.Url?.ToString() ?? addressText;
                }
            }

            // Scrollbar
            if (mouseX >= trackX && mouseX < trackX + ScrollbarWidth && mouseY >= ViewY && mouseY < ViewY + ViewH)
            {
                if (press && MaxScroll > 0)
                {
                    GetThumb(out int thumbY, out int thumbH);
                    if (mouseY >= thumbY && mouseY < thumbY + thumbH)
                    {
                        draggingThumb = true;
                        dragOffset = mouseY - thumbY;
                    }
                    else
                    {
                        scrollY += mouseY < thumbY ? -(ViewH - 40) : ViewH - 40;
                        ClampScroll();
                    }
                }
                return;
            }

            // Page content
            hoverLink = -1;
            hoverControl = -1;
            if (layout != null && mouseX >= ViewX && mouseX < ViewX + ViewW && mouseY >= ViewY && mouseY < ViewY + ViewH)
            {
                int px = mouseX - ViewX, py = mouseY - ViewY + scrollY;
                hoverControl = layout.ControlAt(px, py);
                hoverLink = hoverControl >= 0 ? -1 : layout.LinkAt(px, py);
                if (press)
                {
                    if (hoverControl >= 0)
                    {
                        ActivateControl(ControlByIndex(hoverControl));
                    }
                    else
                    {
                        focusedControl = -1;
                        if (hoverLink >= 0)
                            FollowLink(hoverLink);
                    }
                }
            }
        }

        private void GetThumb(out int thumbY, out int thumbH)
        {
            int total = layout == null ? 1 : Math.Max(1, layout.ContentHeight);
            thumbH = Math.Max(24, (int)((long)ViewH * ViewH / Math.Max(ViewH, total)));
            if (thumbH > ViewH) thumbH = ViewH;
            int track = ViewH - thumbH;
            thumbY = ViewY + (MaxScroll == 0 ? 0 : (int)((long)scrollY * track / MaxScroll));
        }

        // ---- drawing -----------------------------------------------------------

        public override void Render(Canvas canvas)
        {
            if (!Window.Visible || Window.IsMinimized)
                return;
            base.Render(canvas);
            lastFrameTicks = Stopwatch.GetTimestamp();

            EnsureLayout();
            ClampScroll();

            Color surface = SystemTheme.WindowBackground;
            canvas.DrawFilledRectangle(surface, ContentX, ContentY, ContentW, ContentH);

            DrawToolbar(canvas);
            DrawPage(canvas);
            DrawScrollbar(canvas);
            DrawStatus(canvas);
        }

        private void DrawToolbar(Canvas canvas)
        {
            UiComponents.DrawToolbarStrip(canvas, ContentX + 2, ContentY + 2, ContentW - 4, ToolbarHeight - 4);
            int y = ContentY + 5;
            bool canBack = historyIndex > 0;
            bool canFwd = historyIndex >= 0 && historyIndex < history.Count - 1;
            DrawToolButton(canvas, 0, "<", canBack, y);
            DrawToolButton(canvas, 1, ">", canFwd, y);
            DrawToolButton(canvas, 2, loading ? "X" : "R", true, y);
            DrawToolButton(canvas, 3, "H", true, y);

            // Address field
            Color fieldBg = SystemTheme.InputBackground;
            Color border = addressFocused ? SystemTheme.Accent : SystemTheme.Border;
            canvas.DrawFilledRectangle(fieldBg, AddressX, y, AddressW, 28);
            canvas.DrawRectangle(border, AddressX, y, AddressW, 28);
            if (page?.Url != null && page.Url.IsHttps && !addressFocused)
                ModernFontAtlas.DrawText(canvas, "TLS", AddressX + 6, y + 8, ModernFontSize.Small, SystemTheme.Success, fieldBg);
            int textX = AddressX + (page?.Url != null && page.Url.IsHttps && !addressFocused ? 32 : 8);
            int textW = AddressW - (textX - AddressX) - 6;
            if (addressFocused)
            {
                // Keep the caret visible: show the tail when the text is too long.
                string before = addressText.Substring(0, Math.Min(caret, addressText.Length));
                int beforeW = ModernFontAtlas.MeasureWidth(before, ModernFontSize.Body);
                int shift = Math.Max(0, beforeW - (textW - 8));
                string shown = addressText;
                if (shift > 0)
                {
                    int cut = 0;
                    while (cut < shown.Length && ModernFontAtlas.MeasureWidth(shown.Substring(0, cut), ModernFontSize.Body) < shift)
                        cut++;
                    shown = shown.Substring(cut);
                    beforeW -= ModernFontAtlas.MeasureWidth(addressText.Substring(0, cut), ModernFontSize.Body);
                }
                if (addressSelectAll && addressText.Length > 0)
                {
                    int selW = Math.Min(textW, ModernFontAtlas.MeasureWidth(shown, ModernFontSize.Body));
                    canvas.DrawFilledRectangle(SystemTheme.AccentSoft, textX - 1, y + 5, selW + 2, 18);
                    ModernFontAtlas.DrawTextClipped(canvas, shown, textX, y + 7, textW, ModernFontSize.Body, SystemTheme.PrimaryText, SystemTheme.AccentSoft);
                }
                else
                {
                    ModernFontAtlas.DrawTextClipped(canvas, shown, textX, y + 7, textW, ModernFontSize.Body, SystemTheme.PrimaryText, fieldBg);
                    canvas.DrawFilledRectangle(SystemTheme.Accent, textX + beforeW, y + 6, 2, 17);
                }
            }
            else
            {
                ModernFontAtlas.DrawTextClipped(canvas, addressText, textX, y + 7, textW, ModernFontSize.Body,
                    SystemTheme.SecondaryText, fieldBg);
            }

            UiControls.DrawButton(canvas, GoX, y, 44, 28, "Go", null, UiButtonVariant.Primary, hoverButton == 4);
        }

        private void DrawToolButton(Canvas canvas, int index, string label, bool enabled, int y)
        {
            int x = ContentX + 4 + index * (ButtonW + 4);
            UiControls.DrawButton(canvas, x, y, ButtonW, 28, label, null,
                enabled ? UiButtonVariant.Secondary : UiButtonVariant.Ghost, enabled && hoverButton == index);
        }

        private void DrawPage(Canvas canvas)
        {
            Color bg = SystemTheme.Surface;
            canvas.DrawFilledRectangle(bg, ViewX, ViewY, ViewW, ViewH);
            if (layout == null)
                return;

            int top = scrollY;
            int bottom = scrollY + ViewH;
            int first = layout.FirstLineAtOrBelow(top);
            int right = ViewX + ViewW;

            for (int i = first; i < layout.Lines.Count; i++)
            {
                WebLine line = layout.Lines[i];
                if (line.Y >= bottom)
                    break;
                // Only whole lines are drawn, so nothing spills over the toolbar or status bar.
                if (line.Y < top || line.Y + line.Height > bottom)
                    continue;
                int sy = ViewY + line.Y - top;

                if (line.IsRule)
                {
                    canvas.DrawFilledRectangle(SystemTheme.Border, ViewX + line.RuleX, sy + 4,
                        Math.Max(1, Math.Min(line.RuleWidth, ViewW - line.RuleX)), 1);
                    continue;
                }

                for (int r = 0; r < line.Runs.Count; r++)
                {
                    WebRun run = line.Runs[r];
                    int sx = ViewX + run.X;
                    if (sx >= right - 4)
                        continue;
                    if (run.ControlIndex >= 0)
                    {
                        DrawControl(canvas, ControlByIndex(run.ControlIndex), sx, sy + 2, Math.Min(run.Width, right - sx - 2), line.Height - 5, bg);
                        continue;
                    }
                    ModernFontSize size = (ModernFontSize)run.Font;
                    int ty = sy + (line.Height - 3 - ModernFontAtlas.LineHeight(size));
                    bool hovered = run.LinkIndex >= 0 && run.LinkIndex == hoverLink;
                    Color fg = RunColor(run.Kind, hovered);
                    int maxW = right - sx - 2;
                    if (run.Width <= maxW)
                        ModernFontAtlas.DrawText(canvas, run.Text, sx, ty, size, fg, bg);
                    else
                        ModernFontAtlas.DrawTextClipped(canvas, run.Text, sx, ty, maxW, size, fg, bg);

                    if (run.LinkIndex >= 0)
                    {
                        int uw = Math.Min(run.Width, maxW);
                        if (uw > 0)
                            canvas.DrawFilledRectangle(fg, sx, ty + ModernFontAtlas.LineHeight(size) - 1, uw, 1);
                    }
                }
            }

            if (loading && (page == null || page.Url == null || layout.Lines.Count == 0))
                ModernFontAtlas.DrawText(canvas, "Loading ...", ViewX + 16, ViewY + 16, ModernFontSize.Body, SystemTheme.MutedText, bg);
        }

        private void DrawControl(Canvas canvas, WebControl c, int x, int y, int w, int h, Color pageBg)
        {
            if (c == null || w <= 0)
                return;
            bool hovered = c.Index == hoverControl;
            bool focused = c.Index == focusedControl;
            switch (c.Type)
            {
                case WebControlType.Submit:
                case WebControlType.Inert:
                    UiControls.DrawButton(canvas, x, y, w, h, c.Label ?? "Submit", null,
                        c.Type == WebControlType.Submit && !c.Disabled ? UiButtonVariant.Secondary : UiButtonVariant.Ghost, hovered);
                    return;

                case WebControlType.Checkbox:
                case WebControlType.Radio:
                {
                    int s = Math.Min(14, h);
                    int by = y + (h - s) / 2;
                    canvas.DrawFilledRectangle(SystemTheme.InputBackground, x + 1, by, s, s);
                    canvas.DrawRectangle(hovered ? SystemTheme.Accent : SystemTheme.Border, x + 1, by, s, s);
                    if (c.Checked)
                        canvas.DrawFilledRectangle(SystemTheme.Accent, x + 4, by + 3, s - 6, s - 6);
                    return;
                }
            }

            // Text fields and selects: a bordered box with the value inside.
            Color fieldBg = SystemTheme.InputBackground;
            canvas.DrawFilledRectangle(fieldBg, x, y, w, h);
            canvas.DrawRectangle(focused ? SystemTheme.Accent : hovered ? SystemTheme.TextPrimary : SystemTheme.Border, x, y, w, h);
            int ty = y + (h - ModernFontAtlas.LineHeight(ModernFontSize.Body)) / 2;
            int tw = w - 12;

            if (c.Type == WebControlType.Select)
            {
                ModernFontAtlas.DrawTextClipped(canvas, c.SelectedLabel, x + 6, ty, w - 26, ModernFontSize.Body, SystemTheme.PrimaryText, fieldBg);
                ModernFontAtlas.DrawText(canvas, "v", x + w - 14, ty, ModernFontSize.Body, SystemTheme.Accent, fieldBg);
                return;
            }

            string value = c.Value ?? string.Empty;
            string shown = c.Type == WebControlType.Password ? new string('*', value.Length) : value;
            if (shown.Length == 0 && !focused)
            {
                if (!string.IsNullOrEmpty(c.Placeholder))
                    ModernFontAtlas.DrawTextClipped(canvas, c.Placeholder, x + 6, ty, tw, ModernFontSize.Body, SystemTheme.MutedText, fieldBg);
                return;
            }
            if (!focused)
            {
                ModernFontAtlas.DrawTextClipped(canvas, shown, x + 6, ty, tw, ModernFontSize.Body, SystemTheme.PrimaryText, fieldBg);
                return;
            }

            // Focused: keep the caret visible by cutting the start of a long value.
            int caretPos = Math.Min(fieldCaret, shown.Length);
            int cut = 0;
            while (cut < caretPos && ModernFontAtlas.MeasureWidth(shown.Substring(cut, caretPos - cut), ModernFontSize.Body) > tw - 4)
                cut++;
            string visible = shown.Substring(cut);
            ModernFontAtlas.DrawTextClipped(canvas, visible, x + 6, ty, tw, ModernFontSize.Body, SystemTheme.PrimaryText, fieldBg);
            int cx = x + 6 + ModernFontAtlas.MeasureWidth(shown.Substring(cut, caretPos - cut), ModernFontSize.Body);
            canvas.DrawFilledRectangle(SystemTheme.Accent, Math.Min(cx, x + w - 3), y + 3, 2, h - 6);
        }

        private static Color RunColor(WebTextKind kind, bool hovered)
        {
            switch (kind)
            {
                case WebTextKind.Link: return hovered ? SystemTheme.AccentHover : SystemTheme.Accent;
                case WebTextKind.Heading: return SystemTheme.TextPrimary;
                case WebTextKind.Strong: return SystemTheme.TextPrimary;
                case WebTextKind.Code: return SystemTheme.Success;
                case WebTextKind.Muted: return SystemTheme.MutedText;
                case WebTextKind.Quote: return SystemTheme.SecondaryText;
                case WebTextKind.Marker: return SystemTheme.Accent;
                default: return SystemTheme.SecondaryText;
            }
        }

        private void DrawScrollbar(Canvas canvas)
        {
            int x = ViewX + ViewW;
            canvas.DrawFilledRectangle(SystemTheme.PanelSurface, x, ViewY, ScrollbarWidth, ViewH);
            if (MaxScroll <= 0)
                return;
            GetThumb(out int thumbY, out int thumbH);
            canvas.DrawFilledRectangle(draggingThumb ? SystemTheme.Accent : SystemTheme.Border, x + 3, thumbY + 2, ScrollbarWidth - 6, Math.Max(4, thumbH - 4));
        }

        private void DrawStatus(Canvas canvas)
        {
            int y = ViewY + ViewH;
            Color bg = SystemTheme.PanelSurface;
            canvas.DrawFilledRectangle(bg, ContentX, y, ContentW, StatusHeight);

            string text;
            Color fg = SystemTheme.MutedText;
            if (hoverLink >= 0 && layout != null && hoverLink < layout.Links.Count)
            {
                if (cachedHoverLink != hoverLink)
                {
                    WebLink l = layout.Links[hoverLink];
                    cachedHoverUrl = l.Target != null ? l.Target.ToString() : l.Href + "  (not supported)";
                    cachedHoverLink = hoverLink;
                }
                text = cachedHoverUrl;
                fg = SystemTheme.Accent;
            }
            else if (hoverControl >= 0 && ControlByIndex(hoverControl) is WebControl hc)
            {
                text = hc.Type == WebControlType.Submit
                    ? "Send form" + (hc.Form.IsPost ? " (POST)" : string.Empty) + ": " + (string.IsNullOrEmpty(hc.Form.Action) ? "this page" : hc.Form.Action)
                    : hc.IsTextEntry ? "Click to type, Enter sends the form, Tab moves to the next field" : "Click to change";
                fg = SystemTheme.Accent;
            }
            else if (loading)
            {
                spinner = (spinner + 1) & 63;
                text = statusText;
                fg = SystemTheme.Accent;
                int dots = spinner >> 4;
                canvas.DrawFilledRectangle(SystemTheme.Accent, ContentX + ContentW - 40 + dots * 8, y + 9, 5, 5);
            }
            else
            {
                text = statusText;
                cachedHoverLink = -2;
            }
            ModernFontAtlas.DrawTextClipped(canvas, text, ContentX + 8, y + 5, ContentW - 60, ModernFontSize.Small, fg, bg);
        }

        // ---- helpers -----------------------------------------------------------

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024) + " KB";
            return (bytes / (1024 * 1024)) + "." + (bytes % (1024 * 1024) * 10 / (1024 * 1024)) + " MB";
        }

        private static string Shorten(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Length <= max ? s : s.Substring(0, max - 3) + "...";
        }
    }
}
