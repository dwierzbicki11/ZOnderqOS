#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using ZonderqOS.SystemCore.Networking;

namespace ZonderqOS.Web
{
    /// <summary>
    /// Represents a file download with progress tracking.
    /// </summary>
    public sealed class WebDownload
    {
        public readonly WebUrl Url;
        public readonly string FileName;
        public readonly string FilePath;
        public readonly long TotalBytes;
        public long ReceivedBytes;
        public DownloadState State;
        public string ErrorMessage;
        public DateTime StartedAt;
        public DateTime? CompletedAt;
        public HttpCancellation CancelToken;

        private WebDownload(WebUrl url, string fileName, string filePath, long totalBytes)
        {
            Url = url;
            FileName = fileName;
            FilePath = filePath;
            TotalBytes = totalBytes;
            ReceivedBytes = 0;
            State = DownloadState.Starting;
            StartedAt = DateTime.Now;
        }

        public double Progress => TotalBytes > 0 ? (double)ReceivedBytes / TotalBytes : 0;
        public bool IsActive => State == DownloadState.Starting || State == DownloadState.Downloading;
        public bool IsComplete => State == DownloadState.Completed;
        public bool IsFailed => State == DownloadState.Failed || State == DownloadState.Cancelled;

        public static WebDownload Create(WebUrl url, string suggestedFileName, string downloadsDir)
        {
            if (!Directory.Exists(downloadsDir))
                Directory.CreateDirectory(downloadsDir);

            string fileName = suggestedFileName;
            if (string.IsNullOrWhiteSpace(fileName))
                fileName = "download";

            // Sanitize filename
            foreach (char c in Path.GetInvalidFileNameChars())
                fileName = fileName.Replace(c, '_');

            string filePath = Path.Combine(downloadsDir, fileName);
            int counter = 1;
            string baseName = Path.GetFileNameWithoutExtension(filePath);
            string ext = Path.GetExtension(filePath);
            while (File.Exists(filePath))
            {
                filePath = Path.Combine(downloadsDir, baseName + " (" + counter + ")" + ext);
                counter++;
            }

            return new WebDownload(url, Path.GetFileName(filePath), filePath, -1);
        }

        public void Start(long totalBytes)
        {
            TotalBytes = totalBytes;
            State = DownloadState.Downloading;
        }

        public void UpdateProgress(long receivedBytes)
        {
            ReceivedBytes = receivedBytes;
        }

        public void Complete()
        {
            State = DownloadState.Completed;
            CompletedAt = DateTime.Now;
            ReceivedBytes = TotalBytes;
        }

        public void Fail(string error)
        {
            State = DownloadState.Failed;
            ErrorMessage = error;
            CompletedAt = DateTime.Now;
        }

        public void Cancel()
        {
            State = DownloadState.Cancelled;
            CompletedAt = DateTime.Now;
            CancelToken?.Cancel();
        }
    }

    public enum DownloadState
    {
        Starting,
        Downloading,
        Completed,
        Failed,
        Cancelled
    }

    /// <summary>
    /// Manages all downloads for the browser.
    /// </summary>
    public sealed class DownloadManager
    {
        public const string DefaultDownloadsDir = "/home/Downloads";

        private readonly object _lock = new object();
        private readonly List<WebDownload> _downloads = new List<WebDownload>();
        public event Action<WebDownload> DownloadAdded;
        public event Action<WebDownload> DownloadUpdated;
        public event Action<WebDownload> DownloadRemoved;

        public string DownloadsDirectory { get; set; } = DefaultDownloadsDir;

        public IReadOnlyList<WebDownload> Downloads
        {
            get
            {
                lock (_lock)
                {
                    return new List<WebDownload>(_downloads);
                }
            }
        }

        public WebDownload StartDownload(WebUrl url, string suggestedFileName, long contentLength, HttpCancellation cancelToken)
        {
            var download = WebDownload.Create(url, suggestedFileName, DownloadsDirectory);
            download.CancelToken = cancelToken;
            if (contentLength > 0)
                download.Start(contentLength);
            else
                download.State = DownloadState.Downloading;

            lock (_lock)
            {
                _downloads.Add(download);
            }
            DownloadAdded?.Invoke(download);
            return download;
        }

        public void UpdateProgress(WebDownload download, long receivedBytes)
        {
            download.UpdateProgress(receivedBytes);
            DownloadUpdated?.Invoke(download);
        }

        public void Complete(WebDownload download)
        {
            download.Complete();
            DownloadUpdated?.Invoke(download);
        }

        public void Fail(WebDownload download, string error)
        {
            download.Fail(error);
            DownloadUpdated?.Invoke(download);
        }

        public void Cancel(WebDownload download)
        {
            download.Cancel();
            DownloadUpdated?.Invoke(download);
        }

        public void Remove(WebDownload download)
        {
            lock (_lock)
            {
                _downloads.Remove(download);
            }
            DownloadRemoved?.Invoke(download);
        }

        public void ClearCompleted()
        {
            List<WebDownload> toRemove;
            lock (_lock)
            {
                toRemove = _downloads.FindAll(d => d.IsComplete || d.IsFailed || d.IsCancelled);
                foreach (var d in toRemove)
                    _downloads.Remove(d);
            }
            foreach (var d in toRemove)
                DownloadRemoved?.Invoke(d);
        }

        public int ActiveCount
        {
            get
            {
                lock (_lock)
                {
                    int count = 0;
                    foreach (var d in _downloads)
                        if (d.IsActive) count++;
                    return count;
                }
            }
        }
    }
}
