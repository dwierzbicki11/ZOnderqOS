#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Icons;
using ZonderqOS.SystemCore;
using ZonderqOS.SystemCore.Networking;
using ZonderqOS.Web;
using CosmosGc = Cosmos.Kernel.Core.Memory.GarbageCollector.GarbageCollector;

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
        private const string HomeUrl = "about:home";

        private sealed class FontMeasurer : IWebTextMeasurer
        {
            public int Width(string text, WebFont font) => ModernFontAtlas.MeasureWidth(text, (ModernFontSize)font);
            public int LineHeight(WebFont font) => ModernFontAtlas.LineHeight((ModernFontSize)font);
        }

        private static readonly FontMeasurer Measurer = new FontMeasurer();

        // ---- images: one background thread per page ----
        private HttpCancellation imageCancel;
        private WebPage imagesPage;          // the page the image thread works for
        private volatile bool imagesRunning;
        private volatile bool imagesDirty;   // an image arrived: redraw (and lay out again if sizes changed)
        private bool imagesStopped;          // Esc stopped this page's images
        private int imagesSeenVersion = -1;
        private bool imageFramePending;      // images changed since the last frame
        private long lastImageLayoutTicks;
        private const long ImageRelayoutMs = 1500;

        private readonly Action closeCallback;
        // Back/forward list; loaded pages are kept within a byte budget.
        private readonly WebHistory history = new WebHistory();

        // "Send the form again?" question: the history step it is for (0 = reload).
        private bool resendPending;
        private int resendDelta;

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
        private bool loadingPostHadPassword;
        // One load at a time: a new navigation, Stop or Close cancels the previous one.
        private HttpCancellation loadCancel;
        private int loadingRestoreScroll;

        // One loader thread for the whole app: a navigation is a queue entry, not a new
        // thread, so fast F5 presses do not pile up stacks (G-3).
        private sealed class LoadRequest
        {
            public int Sequence;
            public WebUrl Url;
            public string PostBody;
            public bool PostHadPassword;
            public HttpCancellation Cancel;
            public int LayoutWidth;
            public bool Styled;
        }

        private readonly Queue<LoadRequest> loadQueue = new Queue<LoadRequest>();
        private readonly object loadQueueLock = new object();
        private Thread loadWorker;

        // Layout for the current page, computed on a worker thread (G-1, G-2).
        private volatile bool pendingLayoutReady;
        private WebPage pendingLayoutPage;
        private int pendingLayoutWidth;
        private bool pendingLayoutStyled;
        private bool layoutRunning;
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
            (imageFramePending && (Stopwatch.GetTimestamp() - lastFrameTicks) * 1000 / Stopwatch.Frequency >= LoadingFrameMs) ||
            (loading && (Stopwatch.GetTimestamp() - lastFrameTicks) * 1000 / Stopwatch.Frequency >= LoadingFrameMs);

        public override void Close()
        {
            CancelLoad();
            lock (loadQueueLock)
                loadQueue.Clear(); // waiting navigations must not run after close
            // Free the pages now: a cancelled load thread keeps this object alive
            // until its current network read returns.
            history.Clear();
            page = null;
            layout = null;
            pendingLayoutPage = null;
            pendingLayoutReady = false;
            layoutRunning = false;
            loadedPage = null;
            base.Close();
            closeCallback?.Invoke();
            CollectGarbage("close");
        }

        /// <summary>
        /// The Cosmos GC collects only when an allocation finds no free space, so the
        /// heap would grow by the garbage of every page load (download buffers, decoded
        /// text) until RAM runs out, then stop for one long collection. Collecting after
        /// each load and on close keeps the heap at the size of what is really in use,
        /// with short pauses. Logs the pause and the live heap (to the system log and,
        /// on x64, to the serial port for the QEMU memory test).
        /// </summary>
        private static void SerialLine(string line)
        {
            try
            {
#if !ZONDERQ_ARCH_ARM64
                global::ZonderqOS.Platform.X64.SerialMemoryTelemetry.WriteAscii(line + "\n");
#endif
            }
            catch { }
        }

        private static void CollectGarbage(string reason)
        {
            try
            {
                long t0 = Stopwatch.GetTimestamp();
                GC.Collect();
                long ms = (Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency;
                ulong heapKb = CosmosGc.GetHeapSizeBytes() / 1024;
                ulong freeKb = CosmosGc.GetFragmentedBytes() / 1024;
                ulong liveKb = heapKb > freeKb ? heapKb - freeKb : 0;
                string line = "[WEB_GC] reason=" + reason + " pause_ms=" + ms + " live_kb=" + liveKb +
                    " heap_kb=" + heapKb + " free_kb=" + freeKb + " collections=" + CosmosGc.GetCollectionIndex();
                SystemLogger.Log(SystemLogLevel.Info, "WEB", line);
#if !ZONDERQ_ARCH_ARM64
                global::ZonderqOS.Platform.X64.SerialMemoryTelemetry.WriteAscii(line + "\n");
#endif
            }
            catch
            {
                // Diagnostics and a best-effort collection: never fail the browser.
            }
        }

        private void CancelLoad()
        {
            loadSequence++;
            loading = false;
            loadCancel?.Cancel();
            loadCancel = null;
            StopImages();
        }

        private void StopImages()
        {
            imageCancel?.Cancel();
            imageCancel = null;
            imagesPage = null;
            imagesRunning = false;
        }

        /// <summary>Starts loading the current page's waiting images (one thread, document order).</summary>
        private void StartImages()
        {
            WebPage p = page;
            if (p == null || p.IsError || imagesStopped || loading || (imagesRunning && ReferenceEquals(imagesPage, p)) || !p.Images.HasPending)
                return;
            StopImages();
            var cancel = new HttpCancellation();
            imageCancel = cancel;
            imagesPage = p;
            imagesRunning = true;
            uint background = layout != null && layout.Styled ? layout.PageBackground : 0xFFFFFFFF;
            try
            {
                ZonderqOS.SystemCore.SmpWorkerPool.TryEnqueue(() =>
                {
                    try
                    {
                        WebFetcher.LoadImages(p, background, cancel, () => imagesDirty = true);
                    }
                    catch (Exception ex)
                    {
                        SystemLogger.Log(SystemLogLevel.Warning, "WEB", "images: " + ex.Message);
                    }
                    if (!cancel.IsCancelled)
                    {
                        imagesRunning = false;
                        imagesDirty = true;
                    }
                });
            }
            catch (Exception)
            {
                imagesRunning = false;
            }
        }

        /// <summary>GUI thread: react to images that arrived (redraw, lay out again when sizes became known).</summary>
        private void PollImages()
        {
            WebPage p = page;
            if (p == null)
                return;
            int version = p.Images.Version;
            bool finished = !imagesRunning;
            if (version != imagesSeenVersion)
            {
                long now = Stopwatch.GetTimestamp();
                bool due = finished || (now - lastImageLayoutTicks) * 1000 / Stopwatch.Frequency >= ImageRelayoutMs;
                if (layout != null && layout.WaitsForImages && due)
                {
                    // Sizes of images without width/height are known now: lay out again on a
                    // worker thread (G-2), keeping the place when the result arrives.
                    p.ReleaseLayout();
                    layout = null;
                    layoutRunning = false;
                    EnsureLayoutAsync();
                    lastImageLayoutTicks = now;
                }
                imageFramePending = true;
                if (layout == null || !layout.WaitsForImages || due)
                    imagesSeenVersion = version;
            }
            if (finished && imagesDirty)
            {
                imagesDirty = false;
                string summary = WebFetcher.ImageSummary;
                if (!string.IsNullOrEmpty(summary) && !loading && statusText.StartsWith("Done", StringComparison.Ordinal) && statusText.IndexOf("images", StringComparison.Ordinal) < 0)
                    statusText += ", " + summary;
                if (!string.IsNullOrEmpty(summary))
                    SerialLine("[WEB_IMAGES] " + summary + " | pool " + HttpConnectionPool.Describe());
                CollectGarbage("images");
            }
            else if (!finished)
                imagesDirty = false;
            // A new layout may have asked for more images (another width, F7).
            StartImages();
        }

        // ---- navigation -------------------------------------------------------

        private void Navigate(WebUrl url, bool addToHistory, int restoreScroll, string postBody = null, bool postHadPassword = false)
        {
            if (url == null)
            {
                statusText = "Invalid address";
                return;
            }
            focusedControl = -1;
            resendPending = false;

            // Same document, only the fragment differs: scroll, no reload.
            if (postBody == null && page != null && url.Fragment != null && url.DocumentUrl == page.Url.DocumentUrl && !loading)
            {
                if (addToHistory)
                {
                    history.SaveScroll(scrollY);
                    history.Push(url, page);
                }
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
            loadingPostHadPassword = postHadPassword;
            hoverLink = -1;
            hoverControl = -1;

            CancelLoad();
            if (addToHistory)
                history.SaveScroll(scrollY); // the page being left, while it is still current
            if (url.IsAbout)
            {
                // Built-in pages need no network: load them now.
                FinishLoad(WebPage.About(url));
                return;
            }

            var cancel = new HttpCancellation();
            loadCancel = cancel;
            loading = true;
            statusText = "Connecting to " + url.Host + " ...";
            lock (loadQueueLock)
            {
                loadQueue.Enqueue(new LoadRequest
                {
                    Sequence = loadSequence,
                    Url = url,
                    PostBody = postBody,
                    PostHadPassword = postHadPassword,
                    Cancel = cancel,
                    LayoutWidth = ViewW,
                    Styled = !readerView,
                });
            }
            StartLoadWorker();
        }

        /// <summary>Starts the one loader thread (G-3). It lives until the app closes.</summary>
        private void StartLoadWorker()
        {
            if (loadWorker != null)
                return;
            try
            {
                loadWorker = new Thread(LoadWorkerLoop);
                loadWorker.IsBackground = true;
                loadWorker.Name = "web-load";
                loadWorker.Start();
            }
            catch (Exception ex)
            {
                loadWorker = null;
                loading = false;
                FinishLoad(WebPage.Error(loadingUrl, "Could not start loading", ex.Message));
            }
        }

        private void LoadWorkerLoop()
        {
            while (true)
            {
                LoadRequest req = null;
                lock (loadQueueLock)
                {
                    if (loadQueue.Count > 0)
                        req = loadQueue.Dequeue();
                }
                if (req == null)
                {
                    Thread.Sleep(10);
                    continue;
                }
                if (req.Cancel.IsCancelled || req.Sequence != loadSequence)
                    continue; // superseded before it started
                RunLoad(req);
            }
        }

        private void RunLoad(LoadRequest req)
        {
            WebPage result;
            try
            {
                result = WebFetcher.Load(req.Url, req.PostBody, req.Cancel, req.PostHadPassword);
                if (result == null || req.Cancel.IsCancelled)
                    return; // superseded: drop it without laying it out
                // Lay the page out here too, so a big page does not freeze
                // the desktop while the GUI thread would compute it.
                long ls = Stopwatch.GetTimestamp();
                result.GetLayout(req.LayoutWidth, Measurer, req.Styled);
                result.LayoutMs = (Stopwatch.GetTimestamp() - ls) * 1000 / Stopwatch.Frequency;
            }
            catch (Exception ex)
            {
                result = WebPage.Error(req.Url, "Could not load the page", ex.Message);
            }
            if (req.Cancel.IsCancelled || req.Sequence != loadSequence)
                return;
            loadedSequence = req.Sequence;
            loadedPage = result;
        }

        public override void Update()
        {
            PollImages();
            ApplyPendingLayout();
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
            if (!ReferenceEquals(page, newPage))
            {
                StopImages();
                imagesStopped = false;
                imagesSeenVersion = -1;
            }
            page = newPage;
            layout = null;
            scrollY = 0;
            focusedControl = -1;
            hoverControl = -1;
            // Never overwrite an address the user is typing while the page arrives.
            if (!addressFocused && newPage.Url != null)
                addressText = newPage.Url.ToString();
            cachedTitle = newPage.Title;
            Window.Title = newPage.Title + " - Web Browser";

            if (loadingAddsHistory)
            {
                history.Push(newPage.Url ?? loadingUrl, newPage, loadingPostBody, loadingPostHadPassword);
            }
            else
            {
                history.SetCurrentPage(newPage);
            }
            loadingAddsHistory = false;
            loadingPostBody = null;
            loadingPostHadPassword = false;

            // The loader already laid the page out for the width it saw. Only a window
            // resized during the load needs work, and that runs on a worker thread (G-1).
            EnsureLayoutAsync();
            long layoutMs = newPage.LayoutMs;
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
                SerialLine("[WEB_TIMING] " + (newPage.Url?.ToString() ?? "?") + " " + FormatSize(newPage.Bytes) + " in " + timing + " | pool " + HttpConnectionPool.Describe());
                newPage.LoadMs = 0;
                // A network load leaves megabytes of buffers behind: free them now.
                CollectGarbage("load");
            }
        }

        private void GoHistory(int delta)
        {
            WebHistoryEntry e = history.Peek(delta);
            if (e == null)
                return;
            if (e.Page == null && e.IsPost)
            {
                AskResend(delta);
                return;
            }
            history.SaveScroll(scrollY);
            history.Go(delta);
            ShowEntry(e);
        }

        /// <summary>Shows a history entry: from memory when cached, else loads it again (GET).</summary>
        private void ShowEntry(WebHistoryEntry e)
        {
            if (e.Page != null)
            {
                CancelLoad();
                loadingAddsHistory = false;
                loadingRestoreScroll = e.ScrollY;
                FinishLoad(e.Page);
                scrollY = e.ScrollY;
                ClampScroll();
                return;
            }
            Navigate(e.Url, false, e.ScrollY);
        }

        private void Reload()
        {
            WebHistoryEntry e = history.Current;
            if (e == null)
                return;
            if (e.IsPost)
            {
                AskResend(0);
                return;
            }
            Navigate(e.Url, false, scrollY);
        }

        /// <summary>A page that came from a form: ask before sending the form again.</summary>
        private void AskResend(int delta)
        {
            WebHistoryEntry e = history.Peek(delta);
            if (e == null)
                return;
            if (!e.CanResend)
            {
                // The form held a password: it is never kept, so it cannot be sent again.
                history.SaveScroll(scrollY);
                if (delta != 0)
                    history.Go(delta);
                CancelLoad();
                loadingAddsHistory = false;
                loadingRestoreScroll = 0;
                FinishLoad(WebPage.Error(e.Url, "Form not sent again",
                    "This page was the answer to a form with a password. For your safety the browser does not keep or resend such forms. Open the page that has the form and send it again."));
                return;
            }
            resendPending = true;
            resendDelta = delta;
            focusedControl = -1;
            statusText = "This page came from a form: Enter sends it again, Esc cancels";
        }

        private void AnswerResend(bool send)
        {
            if (!resendPending)
                return;
            resendPending = false;
            if (!send)
            {
                statusText = "Form not sent again";
                return;
            }
            WebHistoryEntry e = history.Peek(resendDelta);
            if (e == null)
                return;
            int restore = resendDelta == 0 ? scrollY : e.ScrollY;
            history.SaveScroll(scrollY);
            if (resendDelta != 0)
                history.Go(resendDelta);
            Navigate(e.Url, false, restore, e.PostBody);
        }

        private void Stop()
        {
            if (!loading)
            {
                if (imagesRunning)
                {
                    StopImages();
                    imagesStopped = true;
                    statusText = "Images stopped";
                }
                return;
            }
            CancelLoad();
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

        // Mouse wheel / touchpad: 3 lines (20 px) per notch.
        public override void HandleScroll(int mouseX, int mouseY, int delta)
        {
            EnsureLayout();
            scrollY += (int)((long)delta * 60 / ZonderqOS.GUI.ScrollInput.UnitsPerNotch);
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
            // A worker is already laying this page out for this width: wait for it
            // instead of computing the same layout twice at the same time.
            if (layoutRunning && ReferenceEquals(pendingLayoutPage, page) &&
                pendingLayoutWidth == ViewW && pendingLayoutStyled == !readerView)
                return;
            layout = page.GetLayout(ViewW, Measurer, !readerView);
        }

        /// <summary>
        /// Lays the page out for the current width without blocking the GUI thread when the
        /// work has to be done: a cached layout is used at once, a new one is computed on a
        /// worker thread and installed by <see cref="Update"/> (G-1, G-2).
        /// </summary>
        private void EnsureLayoutAsync()
        {
            WebPage p = page;
            if (p == null)
                return;
            int width = ViewW;
            bool styled = !readerView;
            if (p.HasLayoutFor(width, styled))
            {
                layout = p.GetLayout(width, Measurer, styled);
                return;
            }
            if (layoutRunning && ReferenceEquals(pendingLayoutPage, p) &&
                pendingLayoutWidth == width && pendingLayoutStyled == styled)
                return; // already being computed
            pendingLayoutPage = p;
            pendingLayoutWidth = width;
            pendingLayoutStyled = styled;
            pendingLayoutReady = false;
            layoutRunning = true;
            if (!SmpWorkerPool.TryEnqueue(() =>
                {
                    try
                    {
                        p.GetLayout(width, Measurer, styled);
                    }
                    catch (Exception ex)
                    {
                        SystemLogger.Log(SystemLogLevel.Warning, "WEB", "layout: " + ex.Message);
                    }
                    pendingLayoutReady = true;
                }))
            {
                // The pool is full: the call above ran nothing, so do the work now.
                try
                {
                    p.GetLayout(width, Measurer, styled);
                }
                catch (Exception ex)
                {
                    SystemLogger.Log(SystemLogLevel.Warning, "WEB", "layout: " + ex.Message);
                }
                pendingLayoutReady = true;
            }
        }

        /// <summary>GUI thread: install a layout that a worker finished.</summary>
        private void ApplyPendingLayout()
        {
            if (!pendingLayoutReady)
                return;
            pendingLayoutReady = false;
            layoutRunning = false;
            WebPage p = pendingLayoutPage;
            if (p == null || !ReferenceEquals(p, page))
                return;
            layout = p.GetLayout(pendingLayoutWidth, Measurer, pendingLayoutStyled);
            if (pendingLayoutWidth != ViewW || pendingLayoutStyled != !readerView)
            {
                // The window changed again while the worker was busy: lay out once more.
                EnsureLayoutAsync();
                return;
            }
            ClampScroll();
            imageFramePending = true;
        }

        // F7: the reader view ignores the page's style sheets (the browser's dark theme).
        private bool readerView;

        private void ToggleReaderView()
        {
            readerView = !readerView;
            int keep = scrollY;
            layout = null;
            EnsureLayout();
            scrollY = keep;
            ClampScroll();
            statusText = readerView ? "Reader view (F7: page style)" : "Page style (F7: reader view)";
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

            if (resendPending)
            {
                if (key.Key == ConsoleKeyEx.Enter || key.Key == ConsoleKeyEx.NumEnter) { AnswerResend(true); return; }
                if (key.Key == ConsoleKeyEx.Escape) { AnswerResend(false); return; }
            }

            if ((ctrl && key.Key == ConsoleKeyEx.L) || key.Key == ConsoleKeyEx.F6)
            {
                FocusAddress();
                return;
            }
            if (key.Key == ConsoleKeyEx.F7)
            {
                ToggleReaderView();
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
            if (!string.IsNullOrEmpty(sub.Error))
            {
                statusText = sub.Error;
                return;
            }
            if (sub.HasPassword && !sub.Url.IsHttps)
            {
                statusText = "Password form submissions require HTTPS.";
                return;
            }
            Navigate(sub.Url, true, 0, sub.PostBody, sub.HasPassword);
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

            // "Send the form again?" bar
            if (resendPending && press && mouseY >= ViewY && mouseY < ViewY + ResendBarH)
            {
                if (mouseX >= ResendSendX && mouseX < ResendSendX + ResendSendW) AnswerResend(true);
                else if (mouseX >= ResendCancelX && mouseX < ResendCancelX + ResendCancelW) AnswerResend(false);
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
            imageFramePending = false;

            EnsureLayout();
            ClampScroll();

            Color surface = SystemTheme.WindowBackground;
            canvas.DrawFilledRectangle(surface, ContentX, ContentY, ContentW, ContentH);

            DrawToolbar(canvas);
            DrawPage(canvas);
            if (resendPending)
                DrawResendBar(canvas);
            DrawScrollbar(canvas);
            DrawStatus(canvas);
        }

        private void DrawToolbar(Canvas canvas)
        {
            UiComponents.DrawToolbarStrip(canvas, ContentX + 2, ContentY + 2, ContentW - 4, ToolbarHeight - 4);
            int y = ContentY + 5;
            bool canBack = history.CanGoBack;
            bool canFwd = history.CanGoForward;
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

        private const int ResendBarH = 40;
        private const int ResendSendW = 110;
        private const int ResendCancelW = 80;
        private int ResendCancelX => ViewX + ViewW - ResendCancelW - 8;
        private int ResendSendX => ResendCancelX - ResendSendW - 8;

        private void DrawResendBar(Canvas canvas)
        {
            Color bg = SystemTheme.PanelSurface;
            canvas.DrawFilledRectangle(bg, ViewX, ViewY, ViewW, ResendBarH);
            canvas.DrawFilledRectangle(SystemTheme.Accent, ViewX, ViewY + ResendBarH - 2, ViewW, 2);
            ModernFontAtlas.DrawTextClipped(canvas, "This page came from a form. Send the form again?",
                ViewX + 12, ViewY + 12, Math.Max(10, ResendSendX - ViewX - 20), ModernFontSize.Body, SystemTheme.PrimaryText, bg);
            UiControls.DrawButton(canvas, ResendSendX, ViewY + 6, ResendSendW, 28, "Send again", null, UiButtonVariant.Primary, false);
            UiControls.DrawButton(canvas, ResendCancelX, ViewY + 6, ResendCancelW, 28, "Cancel", null, UiButtonVariant.Secondary, false);
        }

        private void DrawPage(Canvas canvas)
        {
            bool styled = layout != null && layout.Styled;
            Color bg = styled ? Argb(layout.PageBackground) : SystemTheme.Surface;
            canvas.DrawFilledRectangle(bg, ViewX, ViewY, ViewW, ViewH);
            if (layout == null)
                return;

            int top = scrollY;
            int bottom = scrollY + ViewH;
            int right = ViewX + ViewW;

            // Block backgrounds first (outer boxes were added first), clipped to the view.
            if (styled)
            {
                foreach (WebBox box in layout.Boxes)
                {
                    int y0 = Math.Max(box.Y, top), y1 = Math.Min(box.Y + box.Height, bottom);
                    int x0 = ViewX + box.X, x1 = Math.Min(right, ViewX + box.X + box.Width);
                    if (y1 > y0 && x1 > x0)
                        canvas.DrawFilledRectangle(Argb(box.Color), x0, ViewY + y0 - top, x1 - x0, y1 - y0);
                }
            }

            int first = layout.FirstLineAtOrBelow(top);
            for (int i = first; i < layout.Lines.Count; i++)
            {
                WebLine line = layout.Lines[i];
                if (line.Y >= bottom)
                    break;
                // Only whole lines are drawn, so nothing spills over the toolbar or status bar;
                // images in a partly visible line are drawn clipped.
                if (line.Y < top || line.Y + line.Height > bottom)
                {
                    int psy = ViewY + line.Y - top;
                    foreach (WebRun ir in line.Runs)
                        if (ir.Image != null && ViewX + ir.X < right - 4)
                            DrawImageRun(canvas, ir, ViewX + ir.X, psy + line.Height - 2 - ir.ImageHeight, right, ViewY, ViewY + ViewH);
                    continue;
                }
                int sy = ViewY + line.Y - top;

                if (line.IsRule)
                {
                    canvas.DrawFilledRectangle(styled ? Argb(0xFFA2A9B1) : SystemTheme.Border, ViewX + line.RuleX, sy + 4,
                        Math.Max(1, Math.Min(line.RuleWidth, ViewW - line.RuleX)), 1);
                    continue;
                }

                for (int r = 0; r < line.Runs.Count; r++)
                {
                    WebRun run = line.Runs[r];
                    int sx = ViewX + run.X;
                    if (sx >= right - 4)
                        continue;
                    Color runBg = styled && run.Background != 0 ? Argb(run.Background) : bg;
                    if (run.Image != null)
                    {
                        DrawImageRun(canvas, run, sx, sy + line.Height - 2 - run.ImageHeight, right, ViewY, ViewY + ViewH);
                        continue;
                    }
                    if (run.ControlIndex >= 0)
                    {
                        DrawControl(canvas, ControlByIndex(run.ControlIndex), sx, sy + 2, Math.Min(run.Width, right - sx - 2), line.Height - 5, runBg);
                        continue;
                    }
                    int maxW = right - sx - 2;
                    if (styled && run.OwnBackground)
                        canvas.DrawFilledRectangle(runBg, sx, sy, Math.Max(0, Math.Min(run.Width, maxW)), line.Height);
                    ModernFontSize size = (ModernFontSize)run.Font;
                    int ty = sy + (line.Height - 3 - ModernFontAtlas.LineHeight(size));
                    bool hovered = run.LinkIndex >= 0 && run.LinkIndex == hoverLink;
                    Color fg = styled ? StyledRunColor(run, hovered, styled && run.Background != 0 ? run.Background : layout.PageBackground)
                                      : RunColor(run.Kind, hovered);
                    if (run.Width <= maxW)
                        ModernFontAtlas.DrawText(canvas, run.Text, sx, ty, size, fg, runBg);
                    else
                        ModernFontAtlas.DrawTextClipped(canvas, run.Text, sx, ty, maxW, size, fg, runBg);

                    bool underline = styled
                        ? run.Decoration == CssDecoration.Underline || (run.LinkIndex >= 0 && (hovered || run.Decoration == CssDecoration.Default))
                        : run.LinkIndex >= 0;
                    if (underline)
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

        private static Color Argb(uint argb) => Color.FromArgb((int)(argb | 0xFF000000));

        private int[] imageRow = new int[0];

        /// <summary>An image run, clipped to the page view (rows above/below and columns past the right edge).</summary>
        private void DrawImageRun(Canvas canvas, WebRun run, int x, int y, int right, int clipTop, int clipBottom)
        {
            int w = run.Width, h = run.ImageHeight;
            int[] px = run.Image.PixelsAt(w, h);
            int visibleW = Math.Min(w, right - x - 2);
            if (visibleW <= 0)
                return;
            int top = Math.Max(y, clipTop), bottom = Math.Min(y + h, clipBottom);
            if (bottom <= top)
                return;
            if (px == null)
            {
                // Still loading or failed: a light frame where the image goes.
                Color frame = SystemTheme.Border;
                canvas.DrawFilledRectangle(Argb(0xFFF0F1F3), x, top, visibleW, bottom - top);
                if (y >= clipTop) canvas.DrawFilledRectangle(frame, x, y, visibleW, 1);
                if (y + h <= clipBottom) canvas.DrawFilledRectangle(frame, x, y + h - 1, visibleW, 1);
                canvas.DrawFilledRectangle(frame, x, top, 1, bottom - top);
                if (visibleW == w) canvas.DrawFilledRectangle(frame, x + w - 1, top, 1, bottom - top);
                return;
            }
            if (visibleW == w)
            {
                canvas.DrawArray(px, x, top, w, bottom - top, (top - y) * w);
                return;
            }
            // Wider than the view: copy the visible part of each row.
            if (imageRow.Length < visibleW)
                imageRow = new int[visibleW];
            for (int row = top; row < bottom; row++)
            {
                Array.Copy(px, (row - y) * w, imageRow, 0, visibleW);
                canvas.DrawArray(imageRow, x, row, visibleW, 1);
            }
        }

        /// <summary>
        /// A run's colour on a styled page: the page's colour, else a light-theme default
        /// for its kind; replaced by black or white when it would be hard to read.
        /// </summary>
        private static Color StyledRunColor(WebRun run, bool hovered, uint background)
        {
            uint c = run.Color;
            if (c == 0)
            {
                switch (run.Kind)
                {
                    case WebTextKind.Link: c = 0xFF0645AD; break;
                    case WebTextKind.Muted: case WebTextKind.Quote: c = 0xFF54595D; break;
                    case WebTextKind.Code: c = 0xFF101418; break;
                    case WebTextKind.Heading: case WebTextKind.Strong: c = 0xFF000000; break;
                    default: c = 0xFF202122; break;
                }
            }
            if (hovered)
                c = CssValues.Over(0x60000000, c); // a little darker under the mouse
            if (CssValues.Contrast(c, background) < 2.5)
                c = CssValues.Luminance(background) > 0.35 ? 0xFF000000 : 0xFFFFFFFF;
            return Argb(c);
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
