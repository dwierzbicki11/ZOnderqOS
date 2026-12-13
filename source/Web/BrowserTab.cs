#nullable disable
using System;
using ZonderqOS.SystemCore.Networking;
using ZonderqOS.Web;

namespace ZonderqOS.Web
{
    /// <summary>
    /// Represents a single browser tab with its own history, page, layout, and UI state.
    /// </summary>
    public sealed class BrowserTab
    {
        public readonly WebHistory History = new WebHistory();
        public WebPage Page;
        public WebLayout Layout;
        public int ScrollY;
        public string AddressText = string.Empty;
        public string Title = "New Tab";
        public bool IsLoading;
        public string StatusText = "Ready";
        public int FocusedControl = -1;
        public int FieldCaret;
        public bool AddressFocused;
        public bool AddressSelectAll;
        public int Caret;
        public bool ReaderView;
        public bool ImagesStopped;
        public int HoverLink = -1;
        public int HoverControl = -1;

        // Image loading state (per-tab)
        public HttpCancellation ImageCancel;
        public volatile bool ImagesRunning;
        public volatile bool ImagesDirty;
        public int ImagesSeenVersion = -1;
        public bool ImageFramePending;
        public long LastImageLayoutTicks;

        // Loading state (per-tab)
        public HttpCancellation LoadCancel;
        public int LoadSequence;
        public volatile WebPage LoadedPage;
        public int LoadedSequence;
        public WebUrl LoadingUrl;
        public bool LoadingAddsHistory;
        public string LoadingPostBody;
        public bool LoadingPostHadPassword;
        public int LoadingRestoreScroll;

        // Form resend state
        public bool ResendPending;
        public int ResendDelta;

        // Drag state
        public bool DraggingThumb;
        public int DragOffset;

        // Cached hover URL for status bar
        public string CachedHoverUrl = string.Empty;
        public int CachedHoverLink = -2;
        public string CachedTitle = string.Empty;

        private const long ImageRelayoutMs = 1500;

        public BrowserTab()
        {
        }

        public void CancelLoad()
        {
            LoadSequence++;
            IsLoading = false;
            LoadCancel?.Cancel();
            LoadCancel = null;
            StopImages();
        }

        public void StopImages()
        {
            ImageCancel?.Cancel();
            ImageCancel = null;
            ImagesRunning = false;
        }

        public void Clear()
        {
            CancelLoad();
            History.Clear();
            Page = null;
            Layout = null;
            LoadedPage = null;
            ScrollY = 0;
            AddressText = string.Empty;
            Title = "New Tab";
            StatusText = "Ready";
            FocusedControl = -1;
            FieldCaret = 0;
            AddressFocused = false;
            AddressSelectAll = false;
            Caret = 0;
            ReaderView = false;
            ImagesStopped = false;
            HoverLink = -1;
            HoverControl = -1;
            ImagesRunning = false;
            ImagesDirty = false;
            ImagesSeenVersion = -1;
            ImageFramePending = false;
            LastImageLayoutTicks = 0;
            ResendPending = false;
            ResendDelta = 0;
            DraggingThumb = false;
            DragOffset = 0;
            CachedHoverUrl = string.Empty;
            CachedHoverLink = -2;
            CachedTitle = string.Empty;
        }
    }
}
