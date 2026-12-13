using System;
using System.Collections.Generic;
using System.IO;
using ZonderqOS.Web;
using ZonderqOS.SystemCore.Networking;

/// <summary>Tests for DownloadManager and WebDownload classes.</summary>
internal static class DownloadManagerTests
{
    private static int _checks;
    private static int _failures;
    private static Action<bool, string> _check;
    private static string _testDownloadsDir;

    public static void Run(Action<bool, string> check)
    {
        _check = check;
        _checks = 0;
        _failures = 0;

        _testDownloadsDir = Path.Combine(Path.GetTempPath(), "ZonderqOS_DownloadTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDownloadsDir);

        try
        {
            WebDownloadCreate();
            WebDownloadStateTransitions();
            WebDownloadProgress();
            DownloadManagerBasic();
            DownloadManagerEvents();
            DownloadManagerClearCompleted();
            DownloadManagerActiveCount();
            DownloadManagerFileNameSanitization();
            DownloadManagerDuplicateHandling();
            DownloadManagerCancel();
        }
        finally
        {
            try
            {
                if (Directory.Exists(_testDownloadsDir))
                    Directory.Delete(_testDownloadsDir, true);
            }
            catch { }
        }

        Console.WriteLine(_failures == 0
            ? "DownloadManagerTests: PASS (" + _checks + " checks)"
            : "DownloadManagerTests: FAIL (" + _failures + " of " + _checks + " checks)");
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

    private static void WebDownloadCreate()
    {
        WebUrl.TryParse("http://example.com/file.txt", out WebUrl url);
        var download = WebDownload.Create(url, "file.txt", _testDownloadsDir);

        Check(download != null, "Create returns non-null");
        Equal(url, download.Url, "Url is set");
        Equal("file.txt", download.FileName, "FileName is set");
        Check(download.FilePath.EndsWith("file.txt"), "FilePath ends with file name");
        Equal(-1, download.TotalBytes, "TotalBytes is -1 initially");
        Equal(0, download.ReceivedBytes, "ReceivedBytes is 0 initially");
        Equal(DownloadState.Starting, download.State, "State is Starting initially");
        Check(download.ErrorMessage == null, "ErrorMessage is null initially");
        Check(download.StartedAt > DateTime.MinValue, "StartedAt is set");
        Check(download.CompletedAt == null, "CompletedAt is null initially");
        Check(download.CancelToken == null, "CancelToken is null initially");
        Check(download.Progress == 0, "Progress is 0 when TotalBytes is -1");
        Check(!download.IsActive, "IsActive is false for Starting state");
        Check(!download.IsComplete, "IsComplete is false for Starting state");
        Check(!download.IsFailed, "IsFailed is false for Starting state");
    }

    private static void WebDownloadStateTransitions()
    {
        WebUrl.TryParse("http://example.com/file.txt", out WebUrl url);
        var download = WebDownload.Create(url, "file.txt", _testDownloadsDir);

        // Starting -> Downloading
        download.Start(1000);
        Equal(1000, download.TotalBytes, "TotalBytes set on Start");
        Equal(DownloadState.Downloading, download.State, "State is Downloading after Start");
        Check(download.IsActive, "IsActive is true for Downloading");
        Check(!download.IsComplete, "IsComplete is false for Downloading");
        Check(!download.IsFailed, "IsFailed is false for Downloading");

        // Downloading -> Completed
        download.UpdateProgress(500);
        Equal(500, download.ReceivedBytes, "ReceivedBytes updated");
        Equal(0.5, download.Progress, "Progress is 0.5 at 500/1000");
        download.Complete();
        Equal(DownloadState.Completed, download.State, "State is Completed");
        Equal(1000, download.ReceivedBytes, "ReceivedBytes equals TotalBytes on Complete");
        Check(download.CompletedAt != null, "CompletedAt is set on Complete");
        Check(download.IsComplete, "IsComplete is true");
        Check(!download.IsActive, "IsActive is false for Completed");
        Check(!download.IsFailed, "IsFailed is false for Completed");
        Check(download.Progress == 1.0, "Progress is 1.0 when complete");

        // Test Failed state
        var download2 = WebDownload.Create(url, "file2.txt", _testDownloadsDir);
        download2.Start(500);
        download2.Fail("Network error");
        Equal(DownloadState.Failed, download2.State, "State is Failed");
        Equal("Network error", download2.ErrorMessage, "ErrorMessage is set");
        Check(download2.CompletedAt != null, "CompletedAt is set on Fail");
        Check(download2.IsFailed, "IsFailed is true");
        Check(!download2.IsActive, "IsActive is false for Failed");
        Check(!download2.IsComplete, "IsComplete is false for Failed");

        // Test Cancelled state
        var download3 = WebDownload.Create(url, "file3.txt", _testDownloadsDir);
        download3.Start(500);
        var cancelToken = new HttpCancellation();
        download3.CancelToken = cancelToken;
        download3.Cancel();
        Equal(DownloadState.Cancelled, download3.State, "State is Cancelled");
        Check(download3.CompletedAt != null, "CompletedAt is set on Cancel");
        Check(cancelToken.IsCancelled, "CancelToken is cancelled");
        Check(download3.IsFailed, "IsFailed is true for Cancelled (IsFailed includes Cancelled)");
        Check(!download3.IsActive, "IsActive is false for Cancelled");
        Check(!download3.IsComplete, "IsComplete is false for Cancelled");
    }

    private static void WebDownloadProgress()
    {
        WebUrl.TryParse("http://example.com/file.txt", out WebUrl url);
        var download = WebDownload.Create(url, "file.txt", _testDownloadsDir);
        download.Start(1000);

        download.UpdateProgress(0);
        Equal(0, download.ReceivedBytes, "Progress 0");
        Equal(0.0, download.Progress, "Progress 0.0");

        download.UpdateProgress(250);
        Equal(250, download.ReceivedBytes, "Progress 250");
        Equal(0.25, download.Progress, "Progress 0.25");

        download.UpdateProgress(1000);
        Equal(1000, download.ReceivedBytes, "Progress 1000");
        Equal(1.0, download.Progress, "Progress 1.0");

        // Progress can exceed total (clamped by Complete)
        download.UpdateProgress(1500);
        Equal(1500, download.ReceivedBytes, "ReceivedBytes can exceed TotalBytes before Complete");
    }

    private static void DownloadManagerBasic()
    {
        var manager = new DownloadManager();
        Equal(_testDownloadsDir, manager.DownloadsDirectory, "Default downloads directory");

        manager.DownloadsDirectory = _testDownloadsDir;
        Equal(_testDownloadsDir, manager.DownloadsDirectory, "DownloadsDirectory can be changed");

        var downloads = manager.Downloads;
        Check(downloads != null, "Downloads returns non-null list");
        Equal(0, downloads.Count, "Downloads list is empty initially");
        Equal(0, manager.ActiveCount, "ActiveCount is 0 initially");
    }

    private static void DownloadManagerEvents()
    {
        var manager = new DownloadManager();
        manager.DownloadsDirectory = _testDownloadsDir;

        WebUrl.TryParse("http://example.com/file.txt", out WebUrl url);
        var cancelToken = new HttpCancellation();

        WebDownload addedDownload = null;
        WebDownload updatedDownload = null;
        WebDownload removedDownload = null;

        manager.DownloadAdded += d => addedDownload = d;
        manager.DownloadUpdated += d => updatedDownload = d;
        manager.DownloadRemoved += d => removedDownload = d;

        var download = manager.StartDownload(url, "file.txt", 1000, cancelToken);

        Check(addedDownload == download, "DownloadAdded event fired with correct download");
        Check(updatedDownload == null, "DownloadUpdated not fired on start");

        manager.UpdateProgress(download, 500);
        Check(updatedDownload == download, "DownloadUpdated fired on progress update");
        Equal(500, download.ReceivedBytes, "Progress updated to 500");

        manager.Complete(download);
        Check(download.State == DownloadState.Completed, "State is Completed");
        Check(updatedDownload == download, "DownloadUpdated fired on complete");

        manager.Remove(download);
        Check(removedDownload == download, "DownloadRemoved fired");
        Equal(0, manager.Downloads.Count, "Download removed from list");
    }

    private static void DownloadManagerClearCompleted()
    {
        var manager = new DownloadManager();
        manager.DownloadsDirectory = _testDownloadsDir;

        WebUrl.TryParse("http://example.com/file1.txt", out WebUrl url1);
        WebUrl.TryParse("http://example.com/file2.txt", out WebUrl url2);
        WebUrl.TryParse("http://example.com/file3.txt", out WebUrl url3);

        var cancelToken = new HttpCancellation();

        var d1 = manager.StartDownload(url1, "file1.txt", 100, cancelToken);
        var d2 = manager.StartDownload(url2, "file2.txt", 200, cancelToken);
        var d3 = manager.StartDownload(url3, "file3.txt", 300, cancelToken);

        manager.Complete(d1);
        manager.Fail(d2, "Error");
        d3.Cancel(); // Cancelled state
        manager.Cancel(d3);

        Equal(3, manager.Downloads.Count, "All 3 downloads in list before clear");
        Equal(0, manager.ActiveCount, "ActiveCount is 0 (all completed/failed/cancelled)");

        manager.ClearCompleted();

        Equal(0, manager.Downloads.Count, "All completed/failed/cancelled downloads cleared");

        // Active downloads should remain
        var d4 = manager.StartDownload(url1, "file4.txt", 400, cancelToken);
        // Don't complete it
        manager.ClearCompleted();
        Equal(1, manager.Downloads.Count, "Active download remains after ClearCompleted");
        Check(manager.Downloads[0] == d4, "Remaining download is the active one");
    }

    private static void DownloadManagerActiveCount()
    {
        var manager = new DownloadManager();
        manager.DownloadsDirectory = _testDownloadsDir;

        WebUrl.TryParse("http://example.com/file.txt", out WebUrl url);
        var cancelToken = new HttpCancellation();

        Equal(0, manager.ActiveCount, "ActiveCount is 0 initially");

        var d1 = manager.StartDownload(url, "file1.txt", 100, cancelToken);
        Equal(1, manager.ActiveCount, "ActiveCount is 1 after Starting");

        d1.Start(100); // Downloading
        Equal(1, manager.ActiveCount, "ActiveCount is 1 in Downloading");

        manager.Complete(d1);
        Equal(0, manager.ActiveCount, "ActiveCount is 0 after Completed");

        var d2 = manager.StartDownload(url, "file2.txt", 200, cancelToken);
        d2.Start(200);
        Equal(1, manager.ActiveCount, "ActiveCount is 1 for new download");

        manager.Fail(d2, "Error");
        Equal(0, manager.ActiveCount, "ActiveCount is 0 after Failed");

        var d3 = manager.StartDownload(url, "file3.txt", 300, cancelToken);
        d3.Start(300);
        manager.Cancel(d3);
        Equal(0, manager.ActiveCount, "ActiveCount is 0 after Cancelled");
    }

    private static void DownloadManagerFileNameSanitization()
    {
        var manager = new DownloadManager();
        manager.DownloadsDirectory = _testDownloadsDir;

        WebUrl.TryParse("http://example.com/file.txt", out WebUrl url);
        var cancelToken = new HttpCancellation();

        // Test invalid filename characters
        var download = WebDownload.Create(url, "file<>:|?*\".txt", _testDownloadsDir);
        Check(!download.FileName.Contains("<"), "Angle brackets sanitized");
        Check(!download.FileName.Contains(">"), "Angle brackets sanitized");
        Check(!download.FileName.Contains(":"), "Colon sanitized");
        Check(!download.FileName.Contains("|"), "Pipe sanitized");
        Check(!download.FileName.Contains("?"), "Question mark sanitized");
        Check(!download.FileName.Contains("*"), "Asterisk sanitized");
        Check(!download.FileName.Contains("\""), "Quote sanitized");
        Check(!download.FileName.Contains("\\"), "Backslash sanitized");
        Check(!download.FileName.Contains("/"), "Forward slash sanitized");

        // Empty filename gets default
        var download2 = WebDownload.Create(url, "", _testDownloadsDir);
        Equal("download", download2.FileName, "Empty filename gets 'download' default");

        // Null filename gets default
        var download3 = WebDownload.Create(url, null, _testDownloadsDir);
        Equal("download", download3.FileName, "Null filename gets 'download' default");
    }

    private static void DownloadManagerDuplicateHandling()
    {
        var manager = new DownloadManager();
        manager.DownloadsDirectory = _testDownloadsDir;

        WebUrl.TryParse("http://example.com/file.txt", out WebUrl url);
        var cancelToken = new HttpCancellation();

        // Create first file
        var d1 = manager.StartDownload(url, "file.txt", 100, cancelToken);
        string path1 = d1.FilePath;
        Check(File.Exists(path1), "First file path exists (as .part or final)");

        // Start second download with same name - should get numbered
        var d2 = manager.StartDownload(url, "file.txt", 200, cancelToken);
        string path2 = d2.FilePath;

        Check(path1 != path2, "Duplicate filenames get different paths");
        Check(path2.Contains("file (1).txt") || path2.Contains("file (2).txt"), "Second file gets numbered suffix");
    }

    private static void DownloadManagerCancel()
    {
        var manager = new DownloadManager();
        manager.DownloadsDirectory = _testDownloadsDir;

        WebUrl.TryParse("http://example.com/file.txt", out WebUrl url);
        var cancelToken = new HttpCancellation();

        var download = manager.StartDownload(url, "file.txt", 1000, cancelToken);
        download.Start(1000);

        Check(download.State == DownloadState.Downloading, "State is Downloading");
        Check(!cancelToken.IsCancelled, "CancelToken not cancelled yet");

        manager.Cancel(download);

        Check(download.State == DownloadState.Cancelled, "State is Cancelled after manager.Cancel");
        Check(cancelToken.IsCancelled, "CancelToken is cancelled");
        Check(download.CompletedAt != null, "CompletedAt is set on cancel");
    }
}
