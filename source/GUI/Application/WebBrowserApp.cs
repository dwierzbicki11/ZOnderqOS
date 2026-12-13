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

        // ---- images: bounded independent jobs, results published by the GUI ----
        private WebImageLoadSession imageSession;
        private WebPage imagesPage;
        private volatile bool imagesRunning;
        private volatile bool imagesDirty;   // an image arrived: redraw (and lay out again if sizes changed)
        private int imagesSeenVersion = -1;
        private bool imageFramePending;      // images changed since the last frame
        private long lastImageLayoutTicks;
        private const long ImageRelayoutMs = 1500;

        private readonly Action closeCallback;

        // The open tabs. Each tab owns its history (loaded pages kept within a byte budget), page,
        // scroll position, address and load state; the members below forward to the active tab.
        private readonly WebTabSet tabs = new WebTabSet();
        private WebTab tab => tabs.Active;
        private WebHistory history => tab.History;
        private WebPage page { get => tab.Page; set => tab.Page = value; }
        private int scrollY { get => tab.ScrollY; set => tab.ScrollY = value; }
        private string addressText { get => tab.AddressText; set => tab.AddressText = value; }
        private string statusText { get => tab.StatusText; set => tab.StatusText = value; }
        private bool readerView { get => tab.ReaderView; set => tab.ReaderView = value; }
        private bool imagesStopped { get => tab.ImagesStopped; set => tab.ImagesStopped = value; }
        private bool loading { get => tab.Loading; set => tab.Loading = value; }
        private WebUrl loadingUrl { get => tab.LoadingUrl; set => tab.LoadingUrl = value; }
        private bool loadingAddsHistory { get => tab.LoadingAddsHistory; set => tab.LoadingAddsHistory = value; }
        private string loadingPostBody { get => tab.LoadingPostBody; set => tab.LoadingPostBody = value; }
        private bool loadingPostHadPassword { get => tab.LoadingPostHadPassword; set => tab.LoadingPostHadPassword = value; }
        private int loadingRestoreScroll { get => tab.LoadingRestoreScroll; set => tab.LoadingRestoreScroll = value; }

        // "Send the form again?" question: the history step it is for (0 = reload).
        private bool resendPending;
        private int resendDelta;

        // The active tab's layout (inactive tabs keep none).
        private WebLayout layout;

        // Address bar
        private bool addressFocused;
        private bool addressSelectAll;
        private int caret;

        // Form field with the keyboard focus (index into page.Forms.Controls), -1 for none
        private int focusedControl = -1;
        private int fieldCaret;
        private int hoverControl = -1;

        // At most one outstanding queued navigation per tab, and one draining worker.
        private sealed class LoadRequest
        {
            public WebTab Owner;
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
        private bool loadWorkerRunning;
        private bool loadClosed;
        // Only the GUI thread changes this reference; the loader never reads the tab list.
        private volatile WebTab activeLoadTab;

        private int spinner;

        // Mouse
        private int hoverLink = -1;
        private int hoverButton = -1;
        private bool draggingThumb;
        private int dragOffset;
        private string cachedHoverUrl = string.Empty;
        private int cachedHoverLink = -2;

        public WebBrowserApp(int x, int y, Action onClose, string startUrl = null) : base("Web Browser")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 880, 600, "Web Browser");
            Window.CloseAction = Close;
            tabs.Open();
            activeLoadTab = tab;
            bookmarks = WebBookmarks.Load(BookmarksPath);
            Navigate(WebUrl.FromUserInput(startUrl ?? HomeUrl), true, 0);
        }

        // While a page loads, redraw only a few times a second: on one CPU core a
        // full-screen frame every 15 ms would starve the thread that downloads and
        // parses the page.
        private const long LoadingFrameMs = 250;
        private long lastFrameTicks;

        public override bool NeedsContinuousRedraw => ComputeNeedsRedraw();

        private bool ComputeNeedsRedraw()
        {
            if (draggingThumb || downloadsSeenVersion != WebDownloadManager.Version)
                return true;
            for (int i = 0; i < tabs.Count; i++)
                if (tabs[i].LoadedPage != null)
                    return true;
            bool due = (Stopwatch.GetTimestamp() - lastFrameTicks) * 1000 / Stopwatch.Frequency >= LoadingFrameMs;
            if (!due)
                return false;
            return imageFramePending || loading || (panelMode == PanelMode.Downloads && WebDownloadManager.ActiveCount > 0);
        }

        public override void Close()
        {
            lock (loadQueueLock)
            {
                loadClosed = true;
                loadQueue.Clear();
            }
            activeLoadTab = null;
            StopImages();
            // Free the pages now: a cancelled load thread keeps this object alive
            // until its current network read returns. Every tab cancels its own load.
            tabs.ReleaseAll();
            layout = null;
            base.Close();
            closeCallback?.Invoke();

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
            tab.CancelLoad();
            StopImages();
        }

        private void StopImages()
        {
            imageSession?.Cancel();
            imageSession = null;
            imagesPage = null;
            imagesRunning = false;
        }

        private void StartImages()
        {
            WebPage p = page;
            if (p == null || p.IsError || imagesStopped || loading || layout == null)
                return;
            if (imageSession == null || !ReferenceEquals(imagesPage, p))
            {
                StopImages();
                imagesPage = p;
                uint background = layout.Styled ? layout.PageBackground : 0xFFFFFFFF;
                imageSession = WebFetcher.LoadImages(p, background);
            }
            // One viewport ahead/behind is prefetched; distant images remain lazy.
            // Layout stays untouched: use its existing image runs for demand and priority.
            p.Images.BeginVisibilityUpdate();
            int top = Math.Max(0, scrollY - ViewH);
            long bottom = (long)scrollY + ViewH * 2L;
            for (int i = layout.FirstLineAtOrBelow(top); i < layout.Lines.Count; i++)
            {
                WebLine line = layout.Lines[i];
                if (line.Y > bottom) break;
                foreach (WebRun run in line.Runs)
                {
                    if (run.Image == null) continue;
                    long imageTop = (long)line.Y + line.Height - 2 - run.ImageHeight;
                    long imageBottom = imageTop + run.ImageHeight;
                    if (imageBottom < top || imageTop > bottom) continue;
                    bool visible = imageBottom > scrollY && imageTop < (long)scrollY + ViewH;
                    p.Images.MarkUsed(run.Image, visible, visible ? 0 : 1);
                }
            }
            if (layout.WaitsForImages) p.Images.MarkUnknownSizes();
            imagesDirty |= imageSession.Pump();
            imagesRunning = imageSession.IsRunning;
        }

        /// <summary>GUI thread: react to images that arrived (redraw, lay out again when sizes became known).</summary>
        private void PollImages()
        {
            WebPage p = page;
            if (p == null)
                return;
            StartImages();
            int version = p.Images.Version;
            bool finished = !imagesRunning;
            if (version != imagesSeenVersion)
            {
                long now = Stopwatch.GetTimestamp();
                bool due = finished || (now - lastImageLayoutTicks) * 1000 / Stopwatch.Frequency >= ImageRelayoutMs;
                if (layout != null && layout.WaitsForImages && due)
                {
                    // Sizes of images without width/height are known now: lay out again, keeping the place.
                    int keep = scrollY;
                    p.ReleaseLayout();
                    layout = null;
                    EnsureLayout();
                    scrollY = keep;
                    ClampScroll();
                    lastImageLayoutTicks = now;
                }
                imageFramePending = true;
                if (layout == null || !layout.WaitsForImages || due)
                    imagesSeenVersion = version;
            }
            if (finished && imagesDirty)
            {
                imagesDirty = false;
                string summary = imageSession?.Summary;
                if (!string.IsNullOrEmpty(summary) && !loading && statusText.StartsWith("Done", StringComparison.Ordinal) && statusText.IndexOf("images", StringComparison.Ordinal) < 0)
                    statusText += ", " + summary;
                if (!string.IsNullOrEmpty(summary))
                    SerialLine("[WEB_IMAGES] " + summary + " | pool " + HttpConnectionPool.Describe());
                history.Trim();
            }
            else if (!finished)
                imagesDirty = false;

        }

        // ---- navigation -------------------------------------------------------

        private void Navigate(WebUrl url, bool addToHistory, int restoreScroll, string postBody = null, bool postHadPassword = false)
        {
            if (loadClosed)
                return;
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

            WebTab owner = tab;
            int seq = owner.LoadSequence;
            int layoutWidth = ViewW;
            bool styled = !readerView;
            var cancel = new HttpCancellation();
            owner.CancelAction = cancel.Cancel;
            loading = true;
            statusText = "Connecting to " + url.Host + " ...";
            try
            {
                QueueLoad(new LoadRequest
                {
                    Owner = owner,
                    Sequence = seq,
                    Url = url,
                    PostBody = postBody,
                    PostHadPassword = postHadPassword,
                    Cancel = cancel,
                    LayoutWidth = layoutWidth,
                    Styled = styled
                });
            }
            catch (Exception ex)
            {
                owner.CancelLoad();
                FinishLoad(WebPage.Error(url, "Could not start loading", ex.Message));
            }
        }

        private void QueueLoad(LoadRequest request)
        {
            lock (loadQueueLock)
            {
                if (loadClosed)
                {
                    request.Cancel.Cancel();
                    return;
                }
                // Remove cancelled requests, including superseded requests for this tab.
                int count = loadQueue.Count;
                for (int i = 0; i < count; i++)
                {
                    LoadRequest old = loadQueue.Dequeue();
                    if (ReferenceEquals(old.Owner, request.Owner))
                        old.Cancel.Cancel();
                    else if (!old.Cancel.IsCancelled)
                        loadQueue.Enqueue(old);
                }
                if (loadQueue.Count >= WebTabSet.MaxTabs)
                    throw new InvalidOperationException("Browser load queue is full");
                loadQueue.Enqueue(request);
                if (loadWorkerRunning)
                    return;
                loadWorkerRunning = true;
                try
                {
                    var thread = new Thread(LoadWorkerLoop);
                    thread.IsBackground = true;
                    thread.Name = "web-load";
                    thread.Start();
                }
                catch
                {
                    loadWorkerRunning = false;
                    loadQueue.Clear();
                    throw;
                }
            }
        }

        private void LoadWorkerLoop()
        {
            while (true)
            {
                LoadRequest req;
                lock (loadQueueLock)
                {
                    // No permanent sleeping thread keeping the browser alive after close.
                    if (loadClosed || loadQueue.Count == 0)
                    {
                        loadWorkerRunning = false;
                        return;
                    }
                    req = loadQueue.Dequeue();
                }
                if (!req.Cancel.IsCancelled)
                    RunLoad(req);
            }
        }

        private void RunLoad(LoadRequest req)
        {
            WebPage result;
            WebDownloadOffer offer = null;
            try
            {
                result = WebFetcher.Load(req.Url, req.PostBody, req.Cancel, out offer, req.PostHadPassword);
                if (result == null || req.Cancel.IsCancelled)
                    return;
                // A background tab retains no layout. The GUI builds it when selected.
                if (ReferenceEquals(activeLoadTab, req.Owner))
                {
                    long ls = Stopwatch.GetTimestamp();
                    result.GetLayout(req.LayoutWidth, Measurer, req.Styled);
                    result.LayoutMs = (Stopwatch.GetTimestamp() - ls) * 1000 / Stopwatch.Frequency;
                }
            }
            catch (Exception ex)
            {
                result = WebPage.Error(req.Url, "Could not load the page", ex.Message);
                offer = null;
            }
            lock (loadQueueLock)
            {
                if (loadClosed || req.Cancel.IsCancelled)
                    return;
                req.Owner.LoadedOffer = offer;
                req.Owner.LoadedSequence = req.Sequence;
                req.Owner.LoadedPage = result;
            }
        }

        public override void Update()
        {
            PollImages();
            PollDownloads();
            for (int i = 0; i < tabs.Count; i++)
            {
                WebTab t = tabs[i];
                WebPage arrived;
                WebDownloadOffer offer;
                int sequence;
                lock (loadQueueLock)
                {
                    arrived = t.LoadedPage;
                    if (arrived == null)
                        continue;
                    t.LoadedPage = null;
                    offer = t.LoadedOffer;
                    t.LoadedOffer = null;
                    sequence = t.LoadedSequence;
                }
                if (sequence != t.LoadSequence)
                    continue; // a newer navigation or Stop superseded this load
                if (ReferenceEquals(t, tab))
                {
                    loading = false;
                    FinishLoad(arrived);
                }
                else
                {
                    // Finished while another tab is shown: only the history and the page are kept.
                    t.CompleteBackgroundLoad(arrived, sequence);
                    tabs.ApplyBudgets();
                    CollectGarbage("background-load");
                }
                StartOffer(offer);
            }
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
            if (findOpen)
                find.Clear();
            focusedControl = -1;
            hoverControl = -1;
            // Never overwrite an address the user is typing while the page arrives.
            if (!addressFocused && newPage.Url != null)
                addressText = newPage.Url.ToString();
            tab.Title = newPage.Title;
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
                SerialLine("[WEB_TIMING] " + (newPage.Url?.ToString() ?? "?") + " " + FormatSize(newPage.Bytes) + " in " + timing + " | pool " + HttpConnectionPool.Describe());
                newPage.LoadMs = 0;
                // A network load leaves megabytes of buffers behind: free them now.
                history.Trim();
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
                if (imageSession != null)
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

        // ---- tabs ------------------------------------------------------------------

        private const int TabStripH = 28;
        private const int MaxTitleChars = 60;

        private int TabW => Math.Max(60, Math.Min(180, (ContentW - 8 - 28) / Math.Max(1, tabs.Count)));
        private int TabX(int i) => ContentX + 4 + i * TabW;
        private int NewTabX => ContentX + 4 + tabs.Count * TabW + 2;

        /// <summary>Forgets what belonged to the page being left (focus, hover, questions, find bar).</summary>
        private void LeavePageState()
        {
            if (findOpen)
                CloseFind();   // before the layout is dropped: ClampScroll needs it
            panelMode = PanelMode.None;
            StopImages();
            focusedControl = -1;
            addressFocused = false;
            hoverLink = -1;
            hoverControl = -1;
            cachedHoverLink = -2;
            resendPending = false;
            draggingThumb = false;
            layout = null;
            imagesSeenVersion = -1;
        }

        private void NewTab()
        {
            if (tabs.Count >= WebTabSet.MaxTabs)
            {
                statusText = "At most " + WebTabSet.MaxTabs + " tabs can be open";
                return;
            }
            LeavePageState();
            tabs.Open();
            activeLoadTab = tab;
            Navigate(WebUrl.FromUserInput("about:blank"), true, 0);
            FocusAddress();
            addressText = string.Empty;
            caret = 0;
            addressSelectAll = false;
        }

        private void ActivateTab(int index)
        {
            if (index < 0 || index >= tabs.Count || index == tabs.ActiveIndex)
                return;
            LeavePageState();
            tabs.Activate(index);
            activeLoadTab = tab;
            ShowActiveTab();
        }

        private void SwitchTab(int dir)
        {
            if (tabs.Count < 2)
                return;
            ActivateTab(((tabs.ActiveIndex + dir) % tabs.Count + tabs.Count) % tabs.Count);
        }

        /// <summary>The tab just became active: show its page (laid out again), load it again when it was evicted.</summary>
        private void ShowActiveTab()
        {
            WebTab t = tab;
            if (t.Page != null)
            {
                Window.Title = t.Title + " - Web Browser";
                EnsureLayout();
                ClampScroll();
            }
            else if (t.Loading)
            {
                Window.Title = "Loading - Web Browser";
            }
            else if (t.History.Current != null)
            {
                int keep = t.ScrollY;
                Window.Title = t.Title + " - Web Browser";
                WebHistoryEntry e = t.History.Current;
                if (e.IsPost)
                    AskResend(0);
                else
                    Navigate(e.Url, false, keep);
            }
            else
                Navigate(WebUrl.FromUserInput(HomeUrl), true, 0);
            tabs.ApplyBudgets();
        }

        private void CloseTab(int index)
        {
            if (index < 0 || index >= tabs.Count)
                return;
            if (tabs.Count == 1)
            {
                // The last tab becomes a fresh start page.
                LeavePageState();
                tab.CancelLoad();
                history.Clear();
                page = null;
                Navigate(WebUrl.FromUserInput(HomeUrl), true, 0);
                statusText = "Last tab: back to the start page";
                CollectGarbage("tab");
                return;
            }
            bool wasActive = index == tabs.ActiveIndex;
            if (wasActive)
                LeavePageState();
            tabs.Close(index);
            activeLoadTab = tab;
            if (wasActive)
                ShowActiveTab();
            CollectGarbage("tab");
        }

        // ---- find in page ----------------------------------------------------------

        private const int FindBarH = 30;
        private bool findOpen;
        private string findText = string.Empty;
        private readonly WebFind find = new WebFind();

        private int FindBarY => ViewY + ViewH;
        private int FindCloseX => ViewX + ViewW - 34;
        private int FindNextX => FindCloseX - 34;
        private int FindPrevX => FindNextX - 34;

        private void OpenFind()
        {
            if (page == null)
                return;
            panelMode = PanelMode.None;
            addressFocused = false;
            focusedControl = -1;
            if (!findOpen)
            {
                findOpen = true;
                ClampScroll();
            }
            EnsureLayout();
            if (findText.Length > 0)
                RunFind(true);
        }

        private void CloseFind()
        {
            findOpen = false;
            find.Clear();
            ClampScroll();
        }

        /// <summary>Searches for the typed text; <paramref name="scrollTo"/> brings the current match into view.</summary>
        private void RunFind(bool scrollTo)
        {
            EnsureLayout();
            if (layout == null)
                return;
            find.Search(layout, findText, Measurer, scrollY);
            if (scrollTo)
                ShowCurrentMatch();
        }

        private void ShowCurrentMatch()
        {
            int y = find.CurrentLineY;
            if (y < 0 || layout == null)
                return;
            WebLine line = layout.Lines[find.Matches[find.Current].Line];
            if (line.Y < scrollY || line.Y + line.Height > scrollY + ViewH)
            {
                scrollY = Math.Max(0, line.Y - ViewH / 3);
                ClampScroll();
            }
        }

        private void FindStep(int dir)
        {
            if (!findOpen)
                return;
            if (find.Layout == null || !ReferenceEquals(find.Layout, layout))
                RunFind(false);
            if (find.Step(dir) >= 0)
                ShowCurrentMatch();
        }

        /// <summary>The layout changed (resize, images, another page): search again, keeping the current match number.</summary>
        private void RefreshFind()
        {
            int keep = find.Current;
            find.Search(layout, findText, Measurer, scrollY);
            if (keep >= 0 && keep < find.Count)
                find.Current = keep;
        }

        private bool HandleFindKey(KeyEvent key)
        {
            bool shift = (key.Modifiers & ConsoleModifiers.Shift) != 0;
            switch (key.Key)
            {
                case ConsoleKeyEx.Escape:
                    CloseFind();
                    return true;
                case ConsoleKeyEx.Enter:
                case ConsoleKeyEx.NumEnter:
                    FindStep(shift ? -1 : 1);
                    return true;
                case ConsoleKeyEx.Backspace:
                    if (findText.Length > 0)
                    {
                        findText = findText.Substring(0, findText.Length - 1);
                        RunFind(true);
                    }
                    return true;
                case ConsoleKeyEx.UpArrow: EnsureLayout(); scrollY -= 40; ClampScroll(); return true;
                case ConsoleKeyEx.DownArrow: EnsureLayout(); scrollY += 40; ClampScroll(); return true;
                case ConsoleKeyEx.PageUp: EnsureLayout(); scrollY -= Math.Max(40, ViewH - 40); ClampScroll(); return true;
                case ConsoleKeyEx.PageDown: EnsureLayout(); scrollY += Math.Max(40, ViewH - 40); ClampScroll(); return true;
                case ConsoleKeyEx.Tab:
                    return true;
            }
            char c = key.KeyChar;
            if (c == '\0' || char.IsControl(c))
                return false;
            if (findText.Length < WebFind.MaxQueryLength)
            {
                findText += c;
                RunFind(true);
            }
            return true;
        }

        private void DrawFindBar(Canvas canvas)
        {
            int y = FindBarY;
            Color bg = SystemTheme.PanelSurface;
            canvas.DrawFilledRectangle(bg, ViewX, y, ViewW + ScrollbarWidth, FindBarH);
            canvas.DrawFilledRectangle(SystemTheme.Border, ViewX, y, ViewW + ScrollbarWidth, 1);
            ModernFontAtlas.DrawText(canvas, "Find:", ViewX + 8, y + 7, ModernFontSize.Body, SystemTheme.SecondaryText, bg);
            int fx = ViewX + 56, fw = Math.Max(60, FindPrevX - fx - 90);
            Color fieldBg = SystemTheme.InputBackground;
            canvas.DrawFilledRectangle(fieldBg, fx, y + 3, fw, 24);
            canvas.DrawRectangle(addressFocused ? SystemTheme.Border : SystemTheme.Accent, fx, y + 3, fw, 24);
            ModernFontAtlas.DrawTextClipped(canvas, findText, fx + 6, y + 7, fw - 14, ModernFontSize.Body, SystemTheme.PrimaryText, fieldBg);
            if (!addressFocused)
            {
                int cw = Math.Min(fw - 10, ModernFontAtlas.MeasureWidth(findText, ModernFontSize.Body));
                canvas.DrawFilledRectangle(SystemTheme.Accent, fx + 6 + cw, y + 6, 2, 17);
            }
            // The summary is cached: it only changes with the search.
            if (findSummaryKey != find.Current * 100003 + find.Count * 7 + (find.Truncated ? 1 : 0) || findSummaryQuery != findText)
            {
                findSummaryKey = find.Current * 100003 + find.Count * 7 + (find.Truncated ? 1 : 0);
                findSummaryQuery = findText;
                findSummaryText = find.Summary();
            }
            ModernFontAtlas.DrawTextClipped(canvas, findSummaryText, fx + fw + 10, y + 8, FindPrevX - fx - fw - 14, ModernFontSize.Small,
                find.Count == 0 && findText.Length > 0 ? SystemTheme.Error : SystemTheme.MutedText, bg);
            UiControls.DrawButton(canvas, FindPrevX, y + 3, 30, 24, "<", null, UiButtonVariant.Secondary, false);
            UiControls.DrawButton(canvas, FindNextX, y + 3, 30, 24, ">", null, UiButtonVariant.Secondary, false);
            UiControls.DrawButton(canvas, FindCloseX, y + 3, 30, 24, "x", null, UiButtonVariant.Secondary, false);
        }

        private int findSummaryKey = int.MinValue;
        private string findSummaryQuery = string.Empty;
        private string findSummaryText = string.Empty;

        private static readonly Color FindColor = Color.FromArgb(unchecked((int)0xFFFFE066));
        private static readonly Color FindCurrentColor = Color.FromArgb(unchecked((int)0xFFFF9632));
        private static readonly Color FindText = Color.FromArgb(unchecked((int)0xFF000000));

        private void DrawFindMark(Canvas canvas, int matchIndex, int ty, ModernFontSize size, int right)
        {
            WebFindMatch m = find.Matches[matchIndex];
            int x = ViewX + m.X;
            int w = Math.Min(m.Width, right - x - 2);
            if (w <= 0)
                return;
            Color c = matchIndex == find.Current ? FindCurrentColor : FindColor;
            canvas.DrawFilledRectangle(c, x, ty, w, ModernFontAtlas.LineHeight(size));
            ModernFontAtlas.DrawTextClipped(canvas, m.Text, x, ty, w, size, FindText, c);
        }

        // ---- bookmarks and downloads -------------------------------------------------

        private enum PanelMode { None, Bookmarks, Downloads }

        private const int PanelRowH = 38;
        private const int PanelHeaderH = 26;
        private PanelMode panelMode = PanelMode.None;
        private int panelSel;
        private int panelTop;

        private WebBookmarks bookmarks;
        private int bookmarkVersion;
        private WebPage starPage;
        private int starVersion = -1;
        private bool starBookmarked;
        private int downloadsSeenVersion;

        private static string BookmarksPath
        {
            get
            {
                string home = global::ZonderqOS.UserProfileManager.CurrentHome;
                return (home == "/" ? string.Empty : home) + "/.config/zonderq/web-bookmarks.txt";
            }
        }

        private void SaveBookmarks()
        {
            bookmarkVersion++;
            if (!bookmarks.Save(BookmarksPath, out string error))
            {
                statusText = "Could not save the bookmarks: " + Shorten(error, 60);
                return;
            }
            try
            {
                string user = global::ZonderqOS.SecurityContext.CurrentUser;
                if (!string.IsNullOrEmpty(user))
                    global::ZonderqOS.PermissionManager.SetPermission(BookmarksPath, user, 600);
            }
            catch { }
        }

        private void ToggleBookmark()
        {
            string url = page?.Url?.ToString();
            if (page == null || page.IsError || !WebBookmarks.IsBookmarkable(url))
            {
                statusText = "This page cannot be bookmarked";
                return;
            }
            if (bookmarks.Contains(url))
            {
                bookmarks.Remove(url);
                statusText = "Bookmark removed";
            }
            else if (bookmarks.Add(url, page.Title))
                statusText = "Bookmarked (Ctrl+B lists the bookmarks)";
            else
            {
                statusText = bookmarks.Count >= WebBookmarks.MaxEntries ? "The bookmark list is full (200)" : "This page cannot be bookmarked";
                return;
            }
            SaveBookmarks();
        }

        private void TogglePanel(PanelMode mode)
        {
            if (panelMode == mode)
            {
                panelMode = PanelMode.None;
                return;
            }
            panelMode = mode;
            panelSel = 0;
            panelTop = 0;
        }

        private int PanelCount => panelMode == PanelMode.Bookmarks ? bookmarks.Count : panelMode == PanelMode.Downloads ? WebDownloadManager.Count : 0;
        private int PanelW => Math.Max(200, Math.Min(480, ViewW - 16));
        private int PanelX => ViewX + ViewW - PanelW;
        private int PanelVisibleRows => Math.Max(1, Math.Min(8, (ViewH - PanelHeaderH - 8) / PanelRowH));
        private int PanelH => PanelHeaderH + Math.Max(1, Math.Min(PanelCount, PanelVisibleRows)) * PanelRowH + 4;

        private void ClampPanel()
        {
            int n = PanelCount;
            if (panelSel >= n) panelSel = n - 1;
            if (panelSel < 0) panelSel = 0;
            int vis = PanelVisibleRows;
            if (panelSel < panelTop) panelTop = panelSel;
            if (panelSel >= panelTop + vis) panelTop = panelSel - vis + 1;
            if (panelTop < 0) panelTop = 0;
        }

        private bool HandlePanelKey(KeyEvent key)
        {
            switch (key.Key)
            {
                case ConsoleKeyEx.Escape: panelMode = PanelMode.None; return true;
                case ConsoleKeyEx.UpArrow: panelSel--; ClampPanel(); return true;
                case ConsoleKeyEx.DownArrow: panelSel++; ClampPanel(); return true;
                case ConsoleKeyEx.PageUp: panelSel -= PanelVisibleRows; ClampPanel(); return true;
                case ConsoleKeyEx.PageDown: panelSel += PanelVisibleRows; ClampPanel(); return true;
                case ConsoleKeyEx.Home: panelSel = 0; ClampPanel(); return true;
                case ConsoleKeyEx.End: panelSel = PanelCount - 1; ClampPanel(); return true;
                case ConsoleKeyEx.Enter:
                case ConsoleKeyEx.NumEnter: ActivatePanelRow(panelSel); return true;
                case ConsoleKeyEx.Delete: RemovePanelRow(panelSel); return true;
            }
            return false;
        }

        private void ActivatePanelRow(int row)
        {
            if (row < 0 || row >= PanelCount)
                return;
            if (panelMode == PanelMode.Bookmarks)
            {
                string url = bookmarks[row].Url;
                panelMode = PanelMode.None;
                Navigate(WebUrl.FromUserInput(url), true, 0);
            }
            else
            {
                WebDownload d = WebDownloadManager.At(row);
                if (d != null)
                    statusText = d.State == WebDownloadState.Done ? "Saved in " + d.Path : d.Text();
            }
        }

        private void RemovePanelRow(int row)
        {
            if (row < 0 || row >= PanelCount)
                return;
            if (panelMode == PanelMode.Bookmarks)
            {
                bookmarks.RemoveAt(row);
                SaveBookmarks();
                statusText = "Bookmark removed";
            }
            else
            {
                WebDownload d = WebDownloadManager.At(row);
                if (d == null)
                    return;
                if (d.IsActive)
                {
                    WebDownloadManager.Cancel(d);
                    statusText = "Download cancelled: " + d.FileName;
                }
                else
                    WebDownloadManager.Remove(d);
            }
            ClampPanel();
        }

        private void StartOffer(WebDownloadOffer o)
        {
            if (o == null)
                return;
            string error;
            WebDownload d = o.Data != null
                ? WebDownloadManager.StartBytes(o.Url, o.ContentType, o.Data, out error)
                : WebDownloadManager.StartUrl(o.Url, out error);
            if (d == null)
            {
                statusText = "Download not started: " + Shorten(error, 80);
                return;
            }
            statusText = "Downloading " + d.FileName + " to " + WebDownloadManager.DownloadsDirectory;
            panelMode = PanelMode.Downloads;
            panelSel = Math.Max(0, WebDownloadManager.Count - 1);
            ClampPanel();
        }

        private void SaveLink(int linkIndex)
        {
            if (layout == null || linkIndex < 0 || linkIndex >= layout.Links.Count)
                return;
            WebUrl target = layout.Links[linkIndex].Target;
            if (target == null || target.IsAbout)
            {
                statusText = "This link cannot be saved";
                return;
            }
            StartOffer(new WebDownloadOffer { Url = target, Data = null, ContentType = null });
        }

        /// <summary>UI thread: a download finished or failed since the last look.</summary>
        private void PollDownloads()
        {
            int v = WebDownloadManager.Version;
            if (v == downloadsSeenVersion)
                return;
            downloadsSeenVersion = v;
            WebDownloadManager.ApplyPermissions();
            for (int i = 0; i < WebDownloadManager.Count; i++)
            {
                WebDownload d = WebDownloadManager.At(i);
                if (d == null || d.IsActive || d.Announced)
                    continue;
                d.Announced = true;
                statusText = d.State == WebDownloadState.Done ? "Saved: " + d.Path
                           : d.State == WebDownloadState.Cancelled ? "Download cancelled: " + d.FileName
                           : "Download failed: " + d.FileName + " (" + Shorten(d.Error, 60) + ")";
            }
            if (starVersion != bookmarkVersion || !ReferenceEquals(starPage, page))
                RefreshStar();
        }

        private void RefreshStar()
        {
            starPage = page;
            starVersion = bookmarkVersion;
            starBookmarked = page?.Url != null && bookmarks.Contains(page.Url.ToString());
        }

        private void DrawTabs(Canvas canvas)
        {
            int y = ContentY + 3;
            int h = TabStripH - 4;
            int w = TabW - 2;
            for (int i = 0; i < tabs.Count; i++)
            {
                WebTab t = tabs[i];
                bool active = i == tabs.ActiveIndex;
                int x = TabX(i);
                Color bg = active ? SystemTheme.AccentSoft : SystemTheme.PanelSurface;
                canvas.DrawFilledRectangle(bg, x, y, w, h);
                canvas.DrawRectangle(active ? SystemTheme.Accent : SystemTheme.Border, x, y, w, h);
                int tx = x + 8;
                if (t.Loading)
                {
                    canvas.DrawFilledRectangle(SystemTheme.Accent, x + 6, y + 9, 5, 5);
                    tx += 9;
                }
                ModernFontAtlas.DrawTextClipped(canvas, t.Title, tx, y + 5, w - (tx - x) - 18, ModernFontSize.Small,
                    active ? SystemTheme.PrimaryText : SystemTheme.SecondaryText, bg);
                ModernFontAtlas.DrawText(canvas, "x", x + w - 13, y + 5, ModernFontSize.Small, SystemTheme.MutedText, bg);
            }
            if (tabs.Count < WebTabSet.MaxTabs)
            {
                int nx = NewTabX;
                canvas.DrawFilledRectangle(SystemTheme.PanelSurface, nx, y, 24, h);
                canvas.DrawRectangle(SystemTheme.Border, nx, y, 24, h);
                ModernFontAtlas.DrawText(canvas, "+", nx + 8, y + 4, ModernFontSize.Body, SystemTheme.SecondaryText, SystemTheme.PanelSurface);
            }
        }

        private void DrawPanel(Canvas canvas)
        {
            int n = PanelCount;
            int x = PanelX, y = ViewY, w = PanelW, h = PanelH;
            Color bg = SystemTheme.PanelSurface;
            canvas.DrawFilledRectangle(bg, x, y, w, h);
            canvas.DrawRectangle(SystemTheme.Accent, x, y, w, h);
            ModernFontAtlas.DrawTextClipped(canvas,
                panelMode == PanelMode.Bookmarks ? "Bookmarks    Enter: open  Del: remove  Esc: close" : "Downloads    Del: cancel or remove  Esc: close",
                x + 8, y + 6, w - 16, ModernFontSize.Small, SystemTheme.MutedText, bg);
            if (n == 0)
            {
                ModernFontAtlas.DrawTextClipped(canvas,
                    panelMode == PanelMode.Bookmarks ? "No bookmarks yet. Ctrl+D bookmarks the page." : "No downloads yet. Right-click a link to save it.",
                    x + 8, y + PanelHeaderH + 10, w - 16, ModernFontSize.Body, SystemTheme.SecondaryText, bg);
                return;
            }
            int vis = PanelVisibleRows;
            for (int r = 0; r < vis; r++)
            {
                int i = panelTop + r;
                if (i >= n)
                    break;
                int ry = y + PanelHeaderH + r * PanelRowH;
                bool sel = i == panelSel;
                Color rowBg = sel ? SystemTheme.AccentSoft : bg;
                canvas.DrawFilledRectangle(rowBg, x + 2, ry, w - 4, PanelRowH - 2);
                string line1, line2;
                if (panelMode == PanelMode.Bookmarks)
                {
                    WebBookmark b = bookmarks[i];
                    line1 = b.Title;
                    line2 = b.Url;
                }
                else
                {
                    WebDownload d = WebDownloadManager.At(i);
                    if (d == null)
                        break;
                    line1 = d.FileName;
                    line2 = d.Text();
                }
                ModernFontAtlas.DrawTextClipped(canvas, line1, x + 8, ry + 3, w - 40, ModernFontSize.Body, SystemTheme.PrimaryText, rowBg);
                ModernFontAtlas.DrawTextClipped(canvas, line2, x + 8, ry + 20, w - 40, ModernFontSize.Small, SystemTheme.MutedText, rowBg);
                ModernFontAtlas.DrawText(canvas, "x", x + w - 22, ry + 10, ModernFontSize.Body, SystemTheme.SecondaryText, rowBg);
            }
        }

        // ---- geometry ----------------------------------------------------------

        private int ContentX => Window.X + 8;
        private int ContentY => Window.Y + 38;
        private int ContentW => Math.Max(1, Window.Width - 16);
        private int ContentH => Math.Max(1, Window.Height - 46);

        private int ViewX => ContentX;
        private int ViewY => ContentY + TabStripH + ToolbarHeight;
        private int ViewW => Math.Max(60, ContentW - ScrollbarWidth);
        private int ViewH => Math.Max(20, ContentH - TabStripH - ToolbarHeight - StatusHeight - (findOpen ? FindBarH : 0));
        private int ToolbarY => ContentY + TabStripH;
        private int StatusY => ViewY + ViewH + (findOpen ? FindBarH : 0);

        private int AddressX => ContentX + 4 + (ButtonW + 4) * 4;
        private int AddressW => Math.Max(80, ContentW - (AddressX - ContentX) - 54 - 3 * (ButtonW + 4));
        private int GoX => AddressX + AddressW + 6;
        private int ExtraX(int k) => GoX + 48 + k * (ButtonW + 4);

        private void EnsureLayout()
        {
            if (page == null)
                return;
            layout = page.GetLayout(ViewW, Measurer, !readerView);
            if (findOpen && !ReferenceEquals(find.Layout, layout))
                RefreshFind();
        }

        // F7: the reader view ignores the page's style sheets (the browser's dark theme).
        private void ToggleReaderView()
        {
            StopImages();
            page?.Images.TrimDecoded();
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

            if (ctrl && !alt)
            {
                switch (key.Key)
                {
                    case ConsoleKeyEx.T: NewTab(); return;
                    case ConsoleKeyEx.W: CloseTab(tabs.ActiveIndex); return;
                    case ConsoleKeyEx.Tab: SwitchTab(shift ? -1 : 1); return;
                    case ConsoleKeyEx.PageDown: SwitchTab(1); return;
                    case ConsoleKeyEx.PageUp: SwitchTab(-1); return;
                    case ConsoleKeyEx.F: OpenFind(); return;
                    case ConsoleKeyEx.D: ToggleBookmark(); return;
                    case ConsoleKeyEx.B: TogglePanel(PanelMode.Bookmarks); return;
                    case ConsoleKeyEx.J: TogglePanel(PanelMode.Downloads); return;
                }
            }
            if (key.Key == ConsoleKeyEx.F3 && findOpen)
            {
                FindStep(shift ? -1 : 1);
                return;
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

            if (panelMode != PanelMode.None && !addressFocused && HandlePanelKey(key))
                return;
            if (findOpen && !addressFocused && HandleFindKey(key))
                return;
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

            // Bookmarks / downloads list (drawn over the page)
            if (panelMode != PanelMode.None && press)
            {
                if (mouseX >= PanelX && mouseX < PanelX + PanelW && mouseY >= ViewY && mouseY < ViewY + PanelH)
                {
                    HandlePanelClick(mouseX, mouseY);
                    return;
                }
                if (mouseY >= ViewY && mouseY < StatusY)
                {
                    panelMode = PanelMode.None;
                    return;
                }
            }
            if (panelMode != PanelMode.None && mouseX >= PanelX && mouseX < PanelX + PanelW && mouseY >= ViewY + PanelHeaderH && mouseY < ViewY + PanelH)
            {
                int row = panelTop + (mouseY - ViewY - PanelHeaderH) / PanelRowH;
                if (row < PanelCount) panelSel = row;
                return;
            }

            // Find bar
            if (findOpen && press && mouseY >= FindBarY && mouseY < FindBarY + FindBarH)
            {
                if (mouseX >= FindCloseX) CloseFind();
                else if (mouseX >= FindNextX) FindStep(1);
                else if (mouseX >= FindPrevX) FindStep(-1);
                else addressFocused = false;
                return;
            }

            // Tab strip
            if (press && mouseY >= ContentY + 2 && mouseY < ContentY + TabStripH - 1)
            {
                for (int i = 0; i < tabs.Count; i++)
                {
                    int tx = TabX(i);
                    if (mouseX >= tx && mouseX < tx + TabW - 2)
                    {
                        if (mouseX >= tx + TabW - 2 - 18) CloseTab(i);
                        else ActivateTab(i);
                        return;
                    }
                }
                if (tabs.Count < WebTabSet.MaxTabs && mouseX >= NewTabX && mouseX < NewTabX + 24)
                    NewTab();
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
            int barY = ToolbarY + 5;
            if (mouseY >= barY && mouseY < barY + 28)
            {
                for (int b = 0; b < 4; b++)
                {
                    int bx = ContentX + 4 + b * (ButtonW + 4);
                    if (mouseX >= bx && mouseX < bx + ButtonW) hoverButton = b;
                }
                if (mouseX >= GoX && mouseX < GoX + 44) hoverButton = 4;
                for (int k = 0; k < 3; k++)
                    if (mouseX >= ExtraX(k) && mouseX < ExtraX(k) + ButtonW) hoverButton = 5 + k;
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
                        case 5: ToggleBookmark(); break;
                        case 6: TogglePanel(PanelMode.Bookmarks); break;
                        case 7: TogglePanel(PanelMode.Downloads); break;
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
                if (rightClicked && !rightWasClicked && hoverLink >= 0)
                {
                    SaveLink(hoverLink);   // right-click a link: save the file it points to
                    return;
                }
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

        private void HandlePanelClick(int mouseX, int mouseY)
        {
            if (mouseY < ViewY + PanelHeaderH)
                return;
            int row = panelTop + (mouseY - ViewY - PanelHeaderH) / PanelRowH;
            if (row < 0 || row >= PanelCount)
                return;
            panelSel = row;
            if (mouseX >= PanelX + PanelW - 34)
                RemovePanelRow(row);
            else
                ActivatePanelRow(row);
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

            DrawTabs(canvas);
            DrawToolbar(canvas);
            DrawPage(canvas);
            if (resendPending)
                DrawResendBar(canvas);
            DrawScrollbar(canvas);
            if (findOpen)
                DrawFindBar(canvas);
            if (panelMode != PanelMode.None)
                DrawPanel(canvas);
            DrawStatus(canvas);
        }

        private void DrawToolbar(Canvas canvas)
        {
            UiComponents.DrawToolbarStrip(canvas, ContentX + 2, ToolbarY + 2, ContentW - 4, ToolbarHeight - 4);
            int y = ToolbarY + 5;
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
            UiControls.DrawButton(canvas, ExtraX(0), y, ButtonW, 28, "*", null, starBookmarked ? UiButtonVariant.Primary : UiButtonVariant.Secondary, hoverButton == 5);
            UiControls.DrawButton(canvas, ExtraX(1), y, ButtonW, 28, "Bk", null, panelMode == PanelMode.Bookmarks ? UiButtonVariant.Primary : UiButtonVariant.Secondary, hoverButton == 6);
            UiControls.DrawButton(canvas, ExtraX(2), y, ButtonW, 28, "Dl", null, panelMode == PanelMode.Downloads ? UiButtonVariant.Primary : UiButtonVariant.Secondary, hoverButton == 7);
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

            // Block backgrounds first (outer boxes were added first), then their borders;
            // both clipped to the view so nothing spills over the toolbars.
            if (styled)
            {
                int clipL = ViewX, clipR = right, clipT = ViewY, clipB = ViewY + ViewH;
                foreach (WebBox box in layout.Boxes)
                {
                    if (!box.Fill)
                        continue;
                    int x0 = Math.Max(ViewX + box.X, clipL), x1 = Math.Min(ViewX + box.X + box.Width, clipR);
                    int y0 = Math.Max(box.Y, top), y1 = Math.Min(box.Y + box.Height, bottom);
                    if (y1 > y0 && x1 > x0)
                        canvas.DrawFilledRectangle(Argb(box.Color), x0, clipT + y0 - top, x1 - x0, y1 - y0);
                }
                foreach (WebBox box in layout.Boxes)
                    if (box.HasBorder)
                        DrawBoxBorder(canvas, box, Argb(box.BorderColor), top, clipL, clipR, clipT, clipB);
            }

            int first = layout.FirstLineAtOrBelow(top);
            bool marks = findOpen && find.Count > 0 && ReferenceEquals(find.Layout, layout);
            int mi = marks ? find.FirstAtOrAfterLine(first) : 0;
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

                if (marks)
                    while (mi < find.Count && find.Matches[mi].Line < i)
                        mi++;
                int mj = mi;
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
                    if (marks)
                    {
                        while (mj < find.Count && find.Matches[mj].Line == i && find.Matches[mj].Run < r)
                            mj++;
                        while (mj < find.Count && find.Matches[mj].Line == i && find.Matches[mj].Run == r)
                        {
                            DrawFindMark(canvas, mj, ty, size, right);
                            mj++;
                        }
                    }
                }
            }

            if (loading && (page == null || page.Url == null || layout.Lines.Count == 0))
                ModernFontAtlas.DrawText(canvas, "Loading ...", ViewX + 16, ViewY + 16, ModernFontSize.Body, SystemTheme.MutedText, bg);
        }

        private static Color Argb(uint argb) => Color.FromArgb((int)(argb | 0xFF000000));

        /// <summary>Draws one rectangle, clipped to the page view.</summary>
        private static void FillClipped(Canvas canvas, Color color, int x, int y, int w, int h,
            int clipL, int clipR, int clipT, int clipB)
        {
            int x0 = Math.Max(x, clipL), x1 = Math.Min(x + w, clipR);
            int y0 = Math.Max(y, clipT), y1 = Math.Min(y + h, clipB);
            if (x1 > x0 && y1 > y0)
                canvas.DrawFilledRectangle(color, x0, y0, x1 - x0, y1 - y0);
        }

        /// <summary>
        /// A box's four borders in layout coordinates (box.Y is a page coordinate), clipped to the
        /// view. Dashed and dotted styles are drawn as segments; double as two thin lines.
        /// </summary>
        private void DrawBoxBorder(Canvas canvas, WebBox box, Color color, int top,
            int clipL, int clipR, int clipT, int clipB)
        {
            int x = ViewX + box.X, w = box.Width, h = box.Height;
            int y = clipT + box.Y - top;
            int t = box.BorderTop, r = box.BorderRight, b = box.BorderBottom, l = box.BorderLeft;
            switch (box.BorderStyle)
            {
                case CssBorderStyle.Dashed:
                case CssBorderStyle.Dotted:
                {
                    int on = box.BorderStyle == CssBorderStyle.Dotted ? Math.Max(1, l / 2) : Math.Max(2, l * 2);
                    int step = on + Math.Max(1, on / 2);
                    if (t > 0)
                        for (int sx = 0; sx < w; sx += step)
                            FillClipped(canvas, color, x + sx, y, on, t, clipL, clipR, clipT, clipB);
                    if (b > 0)
                        for (int sx = 0; sx < w; sx += step)
                            FillClipped(canvas, color, x + sx, y + h - b, on, b, clipL, clipR, clipT, clipB);
                    if (l > 0)
                        for (int sy = 0; sy < h; sy += step)
                            FillClipped(canvas, color, x, y + sy, l, on, clipL, clipR, clipT, clipB);
                    if (r > 0)
                        for (int sy = 0; sy < h; sy += step)
                            FillClipped(canvas, color, x + w - r, y + sy, r, on, clipL, clipR, clipT, clipB);
                    break;
                }
                case CssBorderStyle.Double:
                {
                    int part = Math.Max(1, t / 3);
                    if (t >= 3)
                    {
                        FillClipped(canvas, color, x, y, w, part, clipL, clipR, clipT, clipB);
                        FillClipped(canvas, color, x, y + t - part, w, part, clipL, clipR, clipT, clipB);
                    }
                    else if (t > 0)
                        FillClipped(canvas, color, x, y, w, t, clipL, clipR, clipT, clipB);
                    part = Math.Max(1, b / 3);
                    if (b >= 3)
                    {
                        FillClipped(canvas, color, x, y + h - b, w, part, clipL, clipR, clipT, clipB);
                        FillClipped(canvas, color, x, y + h - part, w, part, clipL, clipR, clipT, clipB);
                    }
                    else if (b > 0)
                        FillClipped(canvas, color, x, y + h - b, w, b, clipL, clipR, clipT, clipB);
                    FillClipped(canvas, color, x, y + t, l, Math.Max(0, h - t - b), clipL, clipR, clipT, clipB);
                    FillClipped(canvas, color, x + w - r, y + t, r, Math.Max(0, h - t - b), clipL, clipR, clipT, clipB);
                    break;
                }
                default:
                    if (t > 0) FillClipped(canvas, color, x, y, w, t, clipL, clipR, clipT, clipB);
                    if (b > 0) FillClipped(canvas, color, x, y + h - b, w, b, clipL, clipR, clipT, clipB);
                    if (l > 0) FillClipped(canvas, color, x, y + t, l, Math.Max(0, h - t - b), clipL, clipR, clipT, clipB);
                    if (r > 0) FillClipped(canvas, color, x + w - r, y + t, r, Math.Max(0, h - t - b), clipL, clipR, clipT, clipB);
                    break;
            }
        }

        private int[] imageRow = new int[0];

        /// <summary>An image run, clipped to the page view (rows above/below and columns past the right edge).</summary>
        private void DrawImageRun(Canvas canvas, WebRun run, int x, int y, int right, int clipTop, int clipBottom)
        {
            int w = run.Width, h = run.ImageHeight;
            int visibleW = Math.Min(w, right - x - 2);
            if (visibleW <= 0)
                return;
            int top = Math.Max(y, clipTop), bottom = Math.Min(y + h, clipBottom);
            if (bottom <= top)
                return;
            int[] px = run.Image.PixelsAt(w, h);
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
            if (visibleW == w && w == run.Image.Width && h == run.Image.Height)
            {
                canvas.DrawArray(px, x, top, w, bottom - top, (top - y) * w);
                return;
            }
            // Wider than the view: copy the visible part of each row.
            if (imageRow.Length < visibleW)
                imageRow = new int[visibleW];
            for (int row = top; row < bottom; row++)
            {
                if (w == run.Image.Width && h == run.Image.Height)
                    Array.Copy(px, (row - y) * w, imageRow, 0, visibleW);
                else
                    for (int column = 0; column < visibleW; column++)
                        imageRow[column] = run.Image.PixelAt(column, row - y, w, h);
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
            int y = StatusY;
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
