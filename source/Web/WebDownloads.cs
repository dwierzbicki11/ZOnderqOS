#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using ZonderqOS.SystemCore.Networking;

namespace ZonderqOS.Web
{
    /// <summary>
    /// Saves files to the user's Downloads folder: from bytes already in memory or streamed from a
    /// link, on a background thread, with progress and cancel. A file is never opened or run, never
    /// overwrites another one (a number is added), and is at most 32 MB.
    /// </summary>
    public static class WebDownloadManager
    {
        public const int MaxEntries = 16;
        public const int MaxActive = 2;

        private static readonly object Gate = new object();
        private static readonly List<WebDownload> Entries = new List<WebDownload>();

        /// <summary>Bumped whenever an entry is added or finishes: the UI redraws on a change.</summary>
        public static volatile int Version;

        public static int Count { get { lock (Gate) return Entries.Count; } }
        public static WebDownload At(int i) { lock (Gate) return i >= 0 && i < Entries.Count ? Entries[i] : null; }
        public static int ActiveCount
        {
            get
            {
                lock (Gate)
                {
                    int n = 0;
                    foreach (WebDownload d in Entries) if (d.IsActive) n++;
                    return n;
                }
            }
        }

        public static string DownloadsDirectory
        {
            get
            {
                string home = global::ZonderqOS.UserProfileManager.CurrentHome;
                return (home == "/" ? string.Empty : home) + "/Downloads";
            }
        }

        /// <summary>Saves bytes already received. Returns null (with <paramref name="error"/>) when it cannot start.</summary>
        public static WebDownload StartBytes(WebUrl source, string contentType, byte[] data, out string error)
        {
            if (data == null || data.Length > WebDownloadNames.MaxDownloadBytes)
            {
                error = "The file is larger than " + WebDownloadNames.FormatSize(WebDownloadNames.MaxDownloadBytes) + ".";
                return null;
            }
            WebDownload d = Begin(source, WebDownloadNames.FromUrl(source, contentType), out error);
            if (d == null)
                return null;
            d.Total = data.Length;
            RunThread(d, () =>
            {
                string part = d.Path + ".part";
                File.WriteAllBytes(part, data);
                File.Move(part, d.Path);
                d.Received = data.Length;
            });
            return d;
        }

        /// <summary>Streams a link to the Downloads folder (up to 32 MB).</summary>
        public static WebDownload StartUrl(WebUrl source, out string error)
        {
            if (source == null || source.IsAbout)
            {
                error = "This address cannot be saved.";
                return null;
            }
            WebDownload d = Begin(source, WebDownloadNames.FromUrl(source, null), out error);
            if (d == null)
                return null;
            var cancel = new HttpCancellation();
            d.CancelAction = cancel.Cancel;
            string url = source.DocumentUrl;
            RunThread(d, () =>
            {
                HttpDownloadOptions options = WebFetcher.NewOptions(WebFetcher.RequestKind.Page, source, WebDownloadNames.MaxDownloadBytes, cancel);
                options.MaxRedirects = 8;
                options.ReuseConnections = false;   // a long transfer should not hold a pooled connection
                HttpDownloadResult r = HttpStreamClient.DownloadToFile(url, d.Path, null, options, (got, total) =>
                {
                    d.Received = got;
                    if (total > 0) d.Total = total;
                });
                if (r == null || !r.Success)
                {
                    if (r != null && r.Error == HttpCancellation.CancelledError)
                        throw new OperationCanceledException();
                    throw new IOException(r == null ? "no response" : (string.IsNullOrEmpty(r.Error) ? "download failed" : r.Error));
                }
                d.Received = r.BytesReceived;
            }, cancel);
            return d;
        }

        public static void Cancel(WebDownload d)
        {
            if (d != null && d.IsActive)
                d.CancelAction?.Invoke();
            if (d != null && d.IsActive && d.CancelAction == null)
                d.State = WebDownloadState.Cancelled;   // bytes in memory: the write is short, the file is removed by the thread
        }

        /// <summary>Removes a finished entry from the list (the file stays on disk).</summary>
        public static bool Remove(WebDownload d)
        {
            lock (Gate)
            {
                if (d == null || d.IsActive) return false;
                bool ok = Entries.Remove(d);
                if (ok) Version++;
                return ok;
            }
        }

        /// <summary>UI thread: gives a finished file to its owner (the file system rules are applied there, not on the download thread).</summary>
        public static void ApplyPermissions()
        {
            lock (Gate)
            {
                foreach (WebDownload d in Entries)
                {
                    if (d.State != WebDownloadState.Done || d.PermissionsApplied)
                        continue;
                    d.PermissionsApplied = true;
                    try
                    {
                        string user = global::ZonderqOS.SecurityContext.CurrentUser;
                        if (!string.IsNullOrEmpty(user))
                            global::ZonderqOS.PermissionManager.SetPermission(d.Path, user, 600);
                    }
                    catch { }
                }
            }
        }

        private static WebDownload Begin(WebUrl source, string name, out string error)
        {
            error = null;
            string dir = DownloadsDirectory;
            try
            {
                lock (Gate)
                {
                    if (ActiveCount >= MaxActive)
                    {
                        error = "Two downloads are already running.";
                        return null;
                    }
                    if (Entries.Count >= MaxEntries && !DropOldestFinished())
                    {
                        error = "The download list is full.";
                        return null;
                    }
                    if (!Directory.Exists(dir))
                        Directory.CreateDirectory(dir);
                    string user = global::ZonderqOS.SecurityContext.CurrentUser;
                    if (!global::ZonderqOS.SecurityContext.IsAuthenticated ||
                        !global::ZonderqOS.PermissionManager.CanCreate(dir + "/" + name, user))
                    {
                        error = "No permission to write to " + dir;
                        return null;
                    }
                    string unique = WebDownloadNames.Unique(name, n => NameTaken(dir + "/" + n));
                    if (unique == null)
                    {
                        error = "Too many files with this name.";
                        return null;
                    }
                    var d = new WebDownload { Url = source?.ToString() ?? string.Empty, FileName = unique, Path = dir + "/" + unique };
                    Entries.Add(d);
                    Version++;
                    return d;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private static bool NameTaken(string path)
        {
            if (File.Exists(path) || File.Exists(path + ".part") || Directory.Exists(path))
                return true;
            foreach (WebDownload e in Entries)
                if (e.IsActive && string.Equals(e.Path, path, StringComparison.Ordinal))
                    return true;
            return false;
        }

        private static bool DropOldestFinished()
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                if (!Entries[i].IsActive)
                {
                    Entries.RemoveAt(i);
                    return true;
                }
            }
            return false;
        }

        private static void RunThread(WebDownload d, Action work, HttpCancellation cancel = null)
        {
            try
            {
                var thread = new Thread(() =>
                {
                    try
                    {
                        work();
                        if (d.State == WebDownloadState.Cancelled)
                            File.Delete(d.Path);   // cancelled while the (short) write was running
                        else
                            d.State = WebDownloadState.Done;
                    }
                    catch (OperationCanceledException)
                    {
                        d.State = WebDownloadState.Cancelled;
                    }
                    catch (Exception ex)
                    {
                        d.Error = ex.Message;
                        d.State = (cancel != null && cancel.IsCancelled) ? WebDownloadState.Cancelled : WebDownloadState.Failed;
                    }
                    if (d.State != WebDownloadState.Done)
                    {
                        try { File.Delete(d.Path + ".part"); } catch { }
                    }
                    Version++;
                });
                thread.IsBackground = true;
                thread.Name = "web-download";
                thread.Start();
            }
            catch (Exception ex)
            {
                d.Error = ex.Message;
                d.State = WebDownloadState.Failed;
                Version++;
            }
        }
    }
}
