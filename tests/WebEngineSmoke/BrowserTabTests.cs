using System;
using System.Collections.Generic;
using ZonderqOS.Web;

/// <summary>Tests for BrowserTab class.</summary>
internal static class BrowserTabTests
{
    private static int _checks;
    private static int _failures;
    private static Action<bool, string> _check;

    public static void Run(Action<bool, string> check)
    {
        _check = check;
        _checks = 0;
        _failures = 0;

        Construction();
        Clear();
        CancelLoad();
        StopImages();
        StateManagement();
        HistoryIntegration();
        ImageLoadingState();
        LoadingState();
        FormResendState();
        DragState();
        HoverState();

        Console.WriteLine(_failures == 0
            ? "BrowserTabTests: PASS (" + _checks + " checks)"
            : "BrowserTabTests: FAIL (" + _failures + " of " + _checks + " checks)");
    }

    private static void Check(bool ok, string what)
    {
        _checks++;
        if (!ok)
        {
            _failures++;
            _check(false, what);
        }
        else
        {
            _check(true, what);
        }
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        bool ok = EqualityComparer<T>.Default.Equals(expected, actual);
        Check(ok, what + " (expected '" + expected + "', got '" + actual + "')");
    }

    private static void Construction()
    {
        var tab = new BrowserTab();
        Check(tab.History != null, "History is initialized");
        Check(tab.Page == null, "Page is null initially");
        Check(tab.Layout == null, "Layout is null initially");
        Check(tab.ScrollY == 0, "ScrollY is 0 initially");
        Check(tab.AddressText == string.Empty, "AddressText is empty initially");
        Check(tab.Title == "New Tab", "Title is 'New Tab' initially");
        Check(!tab.IsLoading, "IsLoading is false initially");
        Check(tab.StatusText == "Ready", "StatusText is 'Ready' initially");
        Check(tab.FocusedControl == -1, "FocusedControl is -1 initially");
        Check(tab.FieldCaret == 0, "FieldCaret is 0 initially");
        Check(!tab.AddressFocused, "AddressFocused is false initially");
        Check(!tab.AddressSelectAll, "AddressSelectAll is false initially");
        Check(tab.Caret == 0, "Caret is 0 initially");
        Check(!tab.ReaderView, "ReaderView is false initially");
        Check(!tab.ImagesStopped, "ImagesStopped is false initially");
        Check(tab.HoverLink == -1, "HoverLink is -1 initially");
        Check(tab.HoverControl == -1, "HoverControl is -1 initially");
        Check(tab.ImageCancel == null, "ImageCancel is null initially");
        Check(!tab.ImagesRunning, "ImagesRunning is false initially");
        Check(!tab.ImagesDirty, "ImagesDirty is false initially");
        Check(tab.ImagesSeenVersion == -1, "ImagesSeenVersion is -1 initially");
        Check(!tab.ImageFramePending, "ImageFramePending is false initially");
        Check(tab.LastImageLayoutTicks == 0, "LastImageLayoutTicks is 0 initially");
        Check(tab.LoadCancel == null, "LoadCancel is null initially");
        Check(tab.LoadSequence == 0, "LoadSequence is 0 initially");
        Check(tab.LoadedPage == null, "LoadedPage is null initially");
        Check(tab.LoadedSequence == 0, "LoadedSequence is 0 initially");
        Check(tab.LoadingUrl == null, "LoadingUrl is null initially");
        Check(!tab.LoadingAddsHistory, "LoadingAddsHistory is false initially");
        Check(tab.LoadingPostBody == null, "LoadingPostBody is null initially");
        Check(!tab.LoadingPostHadPassword, "LoadingPostHadPassword is false initially");
        Check(tab.LoadingRestoreScroll == 0, "LoadingRestoreScroll is 0 initially");
        Check(!tab.ResendPending, "ResendPending is false initially");
        Check(tab.ResendDelta == 0, "ResendDelta is 0 initially");
        Check(!tab.DraggingThumb, "DraggingThumb is false initially");
        Check(tab.DragOffset == 0, "DragOffset is 0 initially");
        Check(tab.CachedHoverUrl == string.Empty, "CachedHoverUrl is empty initially");
        Check(tab.CachedHoverLink == -2, "CachedHoverLink is -2 initially");
        Check(tab.CachedTitle == string.Empty, "CachedTitle is empty initially");
    }

    private static void Clear()
    {
        var tab = new BrowserTab();
        tab.Page = new WebPage(null, null, "utf-8", 0, false); // This won't work but we test Clear resets state
        tab.ScrollY = 100;
        tab.AddressText = "http://test.com";
        tab.Title = "Test Page";
        tab.IsLoading = true;
        tab.StatusText = "Loading...";
        tab.FocusedControl = 5;
        tab.FieldCaret = 10;
        tab.AddressFocused = true;
        tab.AddressSelectAll = true;
        tab.Caret = 20;
        tab.ReaderView = true;
        tab.ImagesStopped = true;
        tab.HoverLink = 3;
        tab.HoverControl = 2;
        tab.ImagesRunning = true;
        tab.ImagesDirty = true;
        tab.ImagesSeenVersion = 42;
        tab.ImageFramePending = true;
        tab.LastImageLayoutTicks = 12345;
        tab.LoadSequence = 7;
        tab.LoadedSequence = 7;
        tab.LoadingAddsHistory = true;
        tab.LoadingPostBody = "test=data";
        tab.LoadingPostHadPassword = true;
        tab.LoadingRestoreScroll = 50;
        tab.ResendPending = true;
        tab.ResendDelta = -1;
        tab.DraggingThumb = true;
        tab.DragOffset = 25;
        tab.CachedHoverUrl = "http://hover.com";
        tab.CachedHoverLink = 1;
        tab.CachedTitle = "Hover Title";

        tab.Clear();

        Check(tab.Page == null, "Page is null after Clear");
        Check(tab.Layout == null, "Layout is null after Clear");
        Check(tab.ScrollY == 0, "ScrollY is 0 after Clear");
        Check(tab.AddressText == string.Empty, "AddressText is empty after Clear");
        Check(tab.Title == "New Tab", "Title is 'New Tab' after Clear");
        Check(!tab.IsLoading, "IsLoading is false after Clear");
        Check(tab.StatusText == "Ready", "StatusText is 'Ready' after Clear");
        Check(tab.FocusedControl == -1, "FocusedControl is -1 after Clear");
        Check(tab.FieldCaret == 0, "FieldCaret is 0 after Clear");
        Check(!tab.AddressFocused, "AddressFocused is false after Clear");
        Check(!tab.AddressSelectAll, "AddressSelectAll is false after Clear");
        Check(tab.Caret == 0, "Caret is 0 after Clear");
        Check(!tab.ReaderView, "ReaderView is false after Clear");
        Check(!tab.ImagesStopped, "ImagesStopped is false after Clear");
        Check(tab.HoverLink == -1, "HoverLink is -1 after Clear");
        Check(tab.HoverControl == -1, "HoverControl is -1 after Clear");
        Check(!tab.ImagesRunning, "ImagesRunning is false after Clear");
        Check(!tab.ImagesDirty, "ImagesDirty is false after Clear");
        Check(tab.ImagesSeenVersion == -1, "ImagesSeenVersion is -1 after Clear");
        Check(!tab.ImageFramePending, "ImageFramePending is false after Clear");
        Check(tab.LastImageLayoutTicks == 0, "LastImageLayoutTicks is 0 after Clear");
        Check(tab.ResendPending == false, "ResendPending is false after Clear");
        Check(tab.ResendDelta == 0, "ResendDelta is 0 after Clear");
        Check(!tab.DraggingThumb, "DraggingThumb is false after Clear");
        Check(tab.DragOffset == 0, "DragOffset is 0 after Clear");
        Check(tab.CachedHoverUrl == string.Empty, "CachedHoverUrl is empty after Clear");
        Check(tab.CachedHoverLink == -2, "CachedHoverLink is -2 after Clear");
        Check(tab.CachedTitle == string.Empty, "CachedTitle is empty after Clear");
    }

    private static void CancelLoad()
    {
        var tab = new BrowserTab();
        tab.LoadSequence = 5;
        tab.IsLoading = true;
        var cancel = new ZonderqOS.SystemCore.Networking.HttpCancellation();
        tab.LoadCancel = cancel;
        tab.ImagesRunning = true;

        tab.CancelLoad();

        Check(tab.LoadSequence == 6, "LoadSequence incremented");
        Check(!tab.IsLoading, "IsLoading is false");
        Check(cancel.IsCancelled, "LoadCancel was cancelled");
        Check(tab.LoadCancel == null, "LoadCancel is cleared");
        Check(!tab.ImagesRunning, "ImagesRunning is false (StopImages called)");
    }

    private static void StopImages()
    {
        var tab = new BrowserTab();
        var cancel = new ZonderqOS.SystemCore.Networking.HttpCancellation();
        tab.ImageCancel = cancel;
        tab.ImagesRunning = true;

        tab.StopImages();

        Check(cancel.IsCancelled, "ImageCancel was cancelled");
        Check(tab.ImageCancel == null, "ImageCancel is cleared");
        Check(!tab.ImagesRunning, "ImagesRunning is false");
    }

    private static void StateManagement()
    {
        var tab = new BrowserTab();

        // Test setting various states
        tab.IsLoading = true;
        Check(tab.IsLoading, "IsLoading can be set to true");

        tab.StatusText = "Custom status";
        Equal("Custom status", tab.StatusText, "StatusText can be set");

        tab.AddressText = "http://example.com";
        Equal("http://example.com", tab.AddressText, "AddressText can be set");

        tab.Title = "Example";
        Equal("Example", tab.Title, "Title can be set");

        tab.ScrollY = 500;
        Equal(500, tab.ScrollY, "ScrollY can be set");

        tab.FocusedControl = 3;
        Equal(3, tab.FocusedControl, "FocusedControl can be set");

        tab.ReaderView = true;
        Check(tab.ReaderView, "ReaderView can be set to true");

        tab.ImagesStopped = true;
        Check(tab.ImagesStopped, "ImagesStopped can be set to true");
    }

    private static void HistoryIntegration()
    {
        var tab = new BrowserTab();
        Check(tab.History != null, "Tab has a History instance");
        Check(tab.History.Count == 0, "History starts empty");
        Check(!tab.History.CanGoBack, "CanGoBack is false initially");
        Check(!tab.History.CanGoForward, "CanGoForward is false initially");

        WebUrl.TryParse("http://test1.com/", out WebUrl u1);
        WebUrl.TryParse("http://test2.com/", out WebUrl u2);
        tab.History.Push(u1, null);
        tab.History.Push(u2, null);

        Check(tab.History.Count == 2, "History has 2 entries after pushes");
        Check(tab.History.Index == 1, "History index is at newest entry");
        Check(tab.History.Current.Url.Host == "test2.com", "Current entry is test2.com");
        Check(tab.History.CanGoBack, "CanGoBack is true after navigation");
        Check(!tab.History.CanGoForward, "CanGoForward is false at end");
    }

    private static void ImageLoadingState()
    {
        var tab = new BrowserTab();

        tab.ImageCancel = new ZonderqOS.SystemCore.Networking.HttpCancellation();
        tab.ImagesRunning = true;
        tab.ImagesDirty = true;
        tab.ImagesSeenVersion = 5;
        tab.ImageFramePending = true;
        tab.LastImageLayoutTicks = 1000;

        Check(tab.ImageCancel != null, "ImageCancel can be set");
        Check(tab.ImagesRunning, "ImagesRunning can be true");
        Check(tab.ImagesDirty, "ImagesDirty can be true");
        Check(tab.ImagesSeenVersion == 5, "ImagesSeenVersion can be set");
        Check(tab.ImageFramePending, "ImageFramePending can be true");
        Check(tab.LastImageLayoutTicks == 1000, "LastImageLayoutTicks can be set");

        tab.StopImages();
        Check(!tab.ImagesRunning, "StopImages clears ImagesRunning");
        Check(tab.ImageCancel == null, "StopImages clears ImageCancel");
    }

    private static void LoadingState()
    {
        var tab = new BrowserTab();

        WebUrl.TryParse("http://loading.com/", out WebUrl url);
        tab.LoadCancel = new ZonderqOS.SystemCore.Networking.HttpCancellation();
        tab.LoadSequence = 10;
        tab.LoadedPage = null;
        tab.LoadedSequence = 10;
        tab.LoadingUrl = url;
        tab.LoadingAddsHistory = true;
        tab.LoadingPostBody = "post=data";
        tab.LoadingPostHadPassword = false;
        tab.LoadingRestoreScroll = 200;

        Check(tab.LoadCancel != null, "LoadCancel can be set");
        Check(tab.LoadSequence == 10, "LoadSequence can be set");
        Check(tab.LoadedPage == null, "LoadedPage is null initially");
        Check(tab.LoadedSequence == 10, "LoadedSequence can be set");
        Check(tab.LoadingUrl == url, "LoadingUrl can be set");
        Check(tab.LoadingAddsHistory, "LoadingAddsHistory can be true");
        Check(tab.LoadingPostBody == "post=data", "LoadingPostBody can be set");
        Check(!tab.LoadingPostHadPassword, "LoadingPostHadPassword can be false");
        Check(tab.LoadingRestoreScroll == 200, "LoadingRestoreScroll can be set");

        tab.CancelLoad();
        Check(tab.LoadSequence == 11, "CancelLoad increments LoadSequence");
        Check(tab.LoadCancel == null, "CancelLoad clears LoadCancel");
    }

    private static void FormResendState()
    {
        var tab = new BrowserTab();

        tab.ResendPending = true;
        tab.ResendDelta = -2;

        Check(tab.ResendPending, "ResendPending can be true");
        Check(tab.ResendDelta == -2, "ResendDelta can be set");

        tab.Clear();
        Check(!tab.ResendPending, "Clear resets ResendPending");
        Check(tab.ResendDelta == 0, "Clear resets ResendDelta");
    }

    private static void DragState()
    {
        var tab = new BrowserTab();

        tab.DraggingThumb = true;
        tab.DragOffset = 30;

        Check(tab.DraggingThumb, "DraggingThumb can be true");
        Check(tab.DragOffset == 30, "DragOffset can be set");

        tab.Clear();
        Check(!tab.DraggingThumb, "Clear resets DraggingThumb");
        Check(tab.DragOffset == 0, "Clear resets DragOffset");
    }

    private static void HoverState()
    {
        var tab = new BrowserTab();

        tab.HoverLink = 7;
        tab.HoverControl = 4;
        tab.CachedHoverUrl = "http://cached.com";
        tab.CachedHoverLink = 7;
        tab.CachedTitle = "Cached Page";

        Check(tab.HoverLink == 7, "HoverLink can be set");
        Check(tab.HoverControl == 4, "HoverControl can be set");
        Check(tab.CachedHoverUrl == "http://cached.com", "CachedHoverUrl can be set");
        Check(tab.CachedHoverLink == 7, "CachedHoverLink can be set");
        Check(tab.CachedTitle == "Cached Page", "CachedTitle can be set");

        tab.Clear();
        Check(tab.HoverLink == -1, "Clear resets HoverLink");
        Check(tab.HoverControl == -1, "Clear resets HoverControl");
        Check(tab.CachedHoverUrl == string.Empty, "Clear resets CachedHoverUrl");
        Check(tab.CachedHoverLink == -2, "Clear resets CachedHoverLink");
        Check(tab.CachedTitle == string.Empty, "Clear resets CachedTitle");
    }
}
