#nullable disable
using System;
using System.Collections.Generic;

namespace ZonderqOS.Web
{
    /// <summary>
    /// One browser tab: its own history, scroll position, address and load state.
    /// The load fields are written by the loading thread (volatile hand-off) and read by the UI thread.
    /// </summary>
    public sealed class WebTab
    {
        public readonly WebHistory History = new WebHistory();
        public WebPage Page;
        public int ScrollY;
        public string AddressText = string.Empty;
        public string Title = "New tab";
        public string StatusText = "Ready";
        public bool ReaderView;
        public bool ImagesStopped;

        // Loading (background thread -> UI thread hand-off)
        public int LoadSequence;
        public volatile bool Loading;
        public volatile WebPage LoadedPage;
        public int LoadedSequence;
        public WebUrl LoadingUrl;
        public bool LoadingAddsHistory;
        public string LoadingPostBody;
        public bool LoadingPostHadPassword;
        public int LoadingRestoreScroll;
        /// <summary>Cancels the running load (set by the app: it stops the HTTP request).</summary>
        public Action CancelAction;
        /// <summary>A file the loader found instead of a page (set before <see cref="LoadedPage"/>).</summary>
        public volatile WebDownloadOffer LoadedOffer;

        /// <summary>Cancels the load in progress; a result that still arrives is ignored.</summary>
        public void CancelLoad()
        {
            LoadSequence++;
            Loading = false;
            Action cancel = CancelAction;
            CancelAction = null;
            cancel?.Invoke();
        }

        /// <summary>The tab is closed: stop loading and let go of every page.</summary>
        public void Release()
        {
            CancelLoad();
            LoadedPage = null;
            LoadedOffer = null;
            History.Clear();
            Page = null;
        }

        /// <summary>
        /// A page finished loading while this tab was in the background: record it in the history
        /// (no layout is kept for a background tab). Returns false when the result is stale.
        /// </summary>
        public bool CompleteBackgroundLoad(WebPage newPage, int sequence)
        {
            if (sequence != LoadSequence || newPage == null)
                return false;
            Loading = false;
            Page = newPage;
            Title = newPage.Title;
            if (newPage.Url != null)
                AddressText = newPage.Url.ToString();
            if (LoadingAddsHistory)
                History.Push(newPage.Url ?? LoadingUrl, newPage, LoadingPostBody, LoadingPostHadPassword);
            else
                History.SetCurrentPage(newPage);
            ScrollY = LoadingRestoreScroll > 0 ? LoadingRestoreScroll : 0;
            LoadingAddsHistory = false;
            LoadingPostBody = null;
            LoadingPostHadPassword = false;
            newPage.ReleaseLayout();
            StatusText = newPage.IsError ? "Error" : "Done";
            return true;
        }

        /// <summary>The tab went to the background: drop its layout, and its page too when over <paramref name="budgetBytes"/>.</summary>
        public void GoToBackground(long budgetBytes)
        {
            Page?.ReleaseLayout();
            History.CacheBudgetBytes = budgetBytes;
            History.Trim();
            WebHistoryEntry cur = History.Current;
            if (cur != null && cur.Page != null && History.CachedBytes > budgetBytes)
                History.DropCurrentPage();
            if (cur != null && cur.Page == null && Page != null)
                Page = null;   // evicted: loaded again when the tab is shown
        }
    }

    /// <summary>The open tabs (at most <see cref="MaxTabs"/>) and which one is active.</summary>
    public sealed class WebTabSet
    {
        public const int MaxTabs = 8;
        public const long ActiveBudgetBytes = WebHistory.DefaultCacheBudgetBytes;
        /// <summary>Shared by all background tabs together.</summary>
        public const long BackgroundTotalBudgetBytes = 16L * 1024 * 1024;
        public const long MinBackgroundBudgetBytes = 1L * 1024 * 1024;

        private readonly List<WebTab> _tabs = new List<WebTab>();
        private int _active = -1;

        public int Count => _tabs.Count;
        public int ActiveIndex => _active;
        public WebTab Active => _active >= 0 && _active < _tabs.Count ? _tabs[_active] : null;
        public WebTab this[int i] => _tabs[i];

        /// <summary>Adds a tab (after the active one) and makes it active; null when the limit is reached.</summary>
        public WebTab Open()
        {
            if (_tabs.Count >= MaxTabs)
                return null;
            var tab = new WebTab();
            int at = _active < 0 ? 0 : _active + 1;
            _tabs.Insert(at, tab);
            Activate(at);
            return tab;
        }

        /// <summary>Makes tab <paramref name="index"/> active; the previous one goes to the background.</summary>
        public bool Activate(int index)
        {
            if (index < 0 || index >= _tabs.Count)
                return false;
            _active = index;
            ApplyBudgets();
            return true;
        }

        public void Next()
        {
            if (_tabs.Count > 1)
                Activate((_active + 1) % _tabs.Count);
        }

        public void Previous()
        {
            if (_tabs.Count > 1)
                Activate((_active + _tabs.Count - 1) % _tabs.Count);
        }

        /// <summary>Closes a tab and releases it; the last tab cannot be closed (returns false).</summary>
        public bool Close(int index)
        {
            if (index < 0 || index >= _tabs.Count || _tabs.Count <= 1)
                return false;
            WebTab tab = _tabs[index];
            _tabs.RemoveAt(index);
            tab.Release();
            if (index < _active)
                _active--;
            else if (index == _active)
                _active = Math.Min(index, _tabs.Count - 1);
            ApplyBudgets();
            return true;
        }

        /// <summary>The window is closing: cancel every load and drop every page (the tabs stay, empty).</summary>
        public void ReleaseAll()
        {
            foreach (WebTab t in _tabs)
                t.Release();
        }

        public long BackgroundBudget
        {
            get
            {
                int background = Math.Max(1, _tabs.Count - 1);
                return Math.Max(MinBackgroundBudgetBytes, BackgroundTotalBudgetBytes / background);
            }
        }

        /// <summary>Active tab: the full history budget; background tabs share a smaller one.</summary>
        public void ApplyBudgets()
        {
            long bg = BackgroundBudget;
            for (int i = 0; i < _tabs.Count; i++)
            {
                if (i == _active)
                {
                    _tabs[i].History.CacheBudgetBytes = ActiveBudgetBytes;
                    _tabs[i].History.Trim();
                }
                else
                    _tabs[i].GoToBackground(bg);
            }
        }

        /// <summary>Memory held by every tab's cached pages.</summary>
        public long TotalCachedBytes
        {
            get
            {
                long total = 0;
                foreach (WebTab t in _tabs)
                    total += t.History.CachedBytes;
                return total;
            }
        }
    }
}
