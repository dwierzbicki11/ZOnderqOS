#nullable disable
using System;
using System.Collections.Generic;

namespace ZonderqOS.Web
{
    /// <summary>One visited page: its address, the loaded page while cached, and how to load it again.</summary>
    public sealed class WebHistoryEntry
    {
        public WebUrl Url;
        public WebPage Page;            // null when dropped from the memory cache
        public int ScrollY;
        /// <summary>The page came from a form POST: loading it again sends the form again.</summary>
        public bool IsPost;
        /// <summary>The POST body, or null when it held a password (then it is never sent again).</summary>
        public string PostBody;

        /// <summary>A POST that can be sent again (after the user agrees).</summary>
        public bool CanResend => IsPost && PostBody != null;
    }

    /// <summary>
    /// Back/forward history with bounded memory: at most <see cref="MaxEntries"/>
    /// entries, and loaded pages kept only within a byte budget (the current page
    /// is always kept; pages nearer to it in history are kept first).
    /// </summary>
    public sealed class WebHistory
    {
        public const int MaxEntries = 100;
        public const long DefaultCacheBudgetBytes = 24L * 1024 * 1024;

        private readonly List<WebHistoryEntry> _entries = new List<WebHistoryEntry>();
        private int _index = -1;

        public long CacheBudgetBytes { get; set; } = DefaultCacheBudgetBytes;

        public int Count => _entries.Count;
        public int Index => _index;
        public WebHistoryEntry Current => _index >= 0 && _index < _entries.Count ? _entries[_index] : null;
        public bool CanGoBack => _index > 0;
        public bool CanGoForward => _index >= 0 && _index < _entries.Count - 1;
        public WebHistoryEntry this[int i] => _entries[i];

        /// <summary>Forgets every entry and cached page (the window closed).</summary>
        public void Clear()
        {
            _entries.Clear();
            _index = -1;
        }

        /// <summary>Drops the loaded page of the current entry (a background tab over its budget); it is loaded again when shown.</summary>
        public void DropCurrentPage()
        {
            if (Current != null && Current.Page != null)
                DropPage(Current.Page);
        }

        /// <summary>Remembers the scroll position of the current entry.</summary>
        public void SaveScroll(int scrollY)
        {
            if (Current != null)
                Current.ScrollY = scrollY;
        }

        /// <summary>
        /// Adds a newly loaded page after the current entry (dropping the forward
        /// entries). A POST body that contained a password is not kept.
        /// </summary>
        public WebHistoryEntry Push(WebUrl url, WebPage page, string postBody = null, bool postHadPassword = false)
        {
            if (_index < _entries.Count - 1)
                _entries.RemoveRange(_index + 1, _entries.Count - _index - 1);
            var e = new WebHistoryEntry
            {
                Url = url,
                Page = page,
                IsPost = postBody != null,
                PostBody = postHadPassword ? null : postBody
            };
            _entries.Add(e);
            _index = _entries.Count - 1;

            if (_entries.Count > MaxEntries)
            {
                int drop = _entries.Count - MaxEntries;
                _entries.RemoveRange(0, drop);
                _index -= drop;
            }
            Trim();
            return e;
        }

        /// <summary>The entry <paramref name="delta"/> steps away, or null; does not move.</summary>
        public WebHistoryEntry Peek(int delta)
        {
            int target = _index + delta;
            return target >= 0 && target < _entries.Count ? _entries[target] : null;
        }

        /// <summary>Moves <paramref name="delta"/> steps; returns the new current entry, or null if out of range.</summary>
        public WebHistoryEntry Go(int delta)
        {
            int target = _index + delta;
            if (target < 0 || target >= _entries.Count)
                return null;
            _index = target;
            return _entries[target];
        }

        /// <summary>Sets the loaded page of the current entry (after a reload) and re-applies the budget.</summary>
        public void SetCurrentPage(WebPage page)
        {
            if (Current == null)
                return;
            Current.Page = page;
            Trim();
        }

        /// <summary>Memory held by the cached pages, as estimated by each page.</summary>
        public long CachedBytes
        {
            get
            {
                long total = 0;
                foreach (WebHistoryEntry e in _entries)
                    if (e.Page != null)
                        total += e.Page.EstimatedBytes;
                return total;
            }
        }

        public int CachedPages
        {
            get
            {
                int n = 0;
                foreach (WebHistoryEntry e in _entries)
                    if (e.Page != null)
                        n++;
                return n;
            }
        }

        /// <summary>
        /// Drops cached pages beyond the budget. Pages are kept outward from the
        /// current entry (current, then -1, +1, -2, +2 ...), so Back and Forward stay fast.
        /// A page shared by several entries is counted once.
        /// </summary>
        public void Trim()
        {
            long used = 0;
            var counted = new List<WebPage>();
            for (int d = 0; d < _entries.Count; d++)
            {
                for (int side = 0; side < (d == 0 ? 1 : 2); side++)
                {
                    int i = side == 0 ? _index - d : _index + d;
                    if (i < 0 || i >= _entries.Count)
                        continue;
                    WebHistoryEntry e = _entries[i];
                    if (e.Page == null)
                        continue;
                    if (counted.Contains(e.Page))
                        continue;
                    long size = e.Page.EstimatedBytes;
                    if (d > 0 && used + size > CacheBudgetBytes)
                    {
                        DropPage(e.Page);
                        continue;
                    }
                    used += size;
                    counted.Add(e.Page);
                }
            }
        }

        private void DropPage(WebPage page)
        {
            foreach (WebHistoryEntry e in _entries)
                if (ReferenceEquals(e.Page, page))
                    e.Page = null;
        }
    }
}
