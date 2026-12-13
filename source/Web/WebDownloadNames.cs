#nullable disable
using System;
using System.Collections.Generic;
using System.Text;

namespace ZonderqOS.Web
{
    /// <summary>A response the browser cannot show, offered to the download list by the page loader.</summary>
    public sealed class WebDownloadOffer
    {
        public WebUrl Url;
        /// <summary>The bytes when they were already downloaded (small files); null when the file must be fetched again (too big for a page).</summary>
        public byte[] Data;
        public string ContentType;
    }

    public enum WebDownloadState { Running, Done, Failed, Cancelled }

    /// <summary>One download as the list shows it. Written by the download thread, read by the UI thread.</summary>
    public sealed class WebDownload
    {
        public string Url;
        public string FileName;
        public volatile string Path;          // where it is (being) saved
        public volatile WebDownloadState State = WebDownloadState.Running;
        public long Received;                 // bytes so far (a torn read only shows a slightly old number)
        public long Total = -1;               // -1 when the server did not say
        public volatile string Error;
        public volatile bool PermissionsApplied;
        public Action CancelAction;
        /// <summary>The UI told the user how this one ended.</summary>
        public bool Announced;

        public bool IsActive => State == WebDownloadState.Running;

        private string _text = string.Empty;
        private long _textKey = -1;

        /// <summary>
        /// <see cref="Describe"/>, rebuilt only when the state or the percent changes (the list draws it every frame).
        /// </summary>
        public string Text()
        {
            long total = Total;
            long key = (long)State * 1000000000L + (total > 0 ? Received * 100 / total : Received / 65536) * 10 + (total > 0 ? 1 : 0);
            if (key != _textKey)
            {
                _textKey = key;
                _text = Describe();
            }
            return _text;
        }

        /// <summary>"37%  1.2 MB / 3.3 MB", "1.2 MB" (size unknown), "Saved", "Failed: why".</summary>
        public string Describe()
        {
            switch (State)
            {
                case WebDownloadState.Done: return "Saved " + WebDownloadNames.FormatSize(Received) + " to " + Path;
                case WebDownloadState.Cancelled: return "Cancelled";
                case WebDownloadState.Failed: return "Failed: " + (Error ?? "error");
                default:
                    long total = Total;
                    long got = Received;
                    if (total > 0)
                        return (got * 100 / total) + "%  " + WebDownloadNames.FormatSize(got) + " / " + WebDownloadNames.FormatSize(total);
                    return WebDownloadNames.FormatSize(got);
            }
        }
    }

    /// <summary>File names for saved downloads: safe, bounded, and never overwriting an existing file.</summary>
    public static class WebDownloadNames
    {
        public const int MaxNameLength = 96;
        public const int MaxExtensionLength = 12;
        public const long MaxDownloadBytes = 32L * 1024 * 1024;
        public const string Fallback = "download";

        /// <summary>A file name from the last part of an address path (percent escapes decoded), with a type-based extension when it has none.</summary>
        public static string FromUrl(WebUrl url, string contentType)
        {
            string path = url?.Path ?? string.Empty;
            int slash = path.LastIndexOf('/');
            string raw = slash >= 0 ? path.Substring(slash + 1) : path;
            if (raw.Length == 0 && url != null)
                raw = url.Host ?? string.Empty;
            return Sanitize(PercentDecode(raw), contentType);
        }

        /// <summary>
        /// Makes <paramref name="raw"/> safe as one file name: no path separators or "..", no control
        /// characters or characters the file systems reject, no leading or trailing dots, at most
        /// <see cref="MaxNameLength"/> characters (the extension is kept).
        /// </summary>
        public static string Sanitize(string raw, string contentType = null)
        {
            var sb = new StringBuilder();
            if (raw != null)
            {
                foreach (char c in raw)
                {
                    if (sb.Length >= 2048)
                        break;
                    sb.Append(IsSafeChar(c) ? c : '_');
                }
            }
            string name = sb.ToString().Trim().Trim('.').Trim();
            // A name made only of replaced characters is no name.
            bool anyReal = false;
            foreach (char c in name)
                if (c != '_' && c != ' ' && c != '.') { anyReal = true; break; }
            if (!anyReal)
                name = Fallback;

            // Collapse ".." inside the name too (it is harmless in one file name, but never wanted).
            while (name.IndexOf("..", StringComparison.Ordinal) >= 0)
                name = name.Replace("..", ".");

            int dot = name.LastIndexOf('.');
            string ext = dot > 0 ? name.Substring(dot) : string.Empty;
            if (ext.Length > MaxExtensionLength)
            {
                ext = string.Empty;
                dot = -1;
            }
            string stem = dot > 0 ? name.Substring(0, dot) : name;
            if (ext.Length == 0)
                ext = ExtensionFor(contentType);
            int room = MaxNameLength - ext.Length;
            if (stem.Length > room)
                stem = stem.Substring(0, Math.Max(1, room));
            stem = stem.TrimEnd('.', ' ');
            if (stem.Length == 0)
                stem = Fallback;
            return stem + ext;
        }

        private static bool IsSafeChar(char c)
        {
            if (c < ' ' || c == 0x7F)
                return false;
            switch (c)
            {
                case '/': case '\\': case ':': case '*': case '?': case '"': case '<': case '>': case '|':
                    return false;
            }
            if (c < 0x7F)
                return true;
            return char.IsLetterOrDigit(c);   // national letters stay, symbols and format characters go
        }

        public static string ExtensionFor(string contentType)
        {
            if (string.IsNullOrEmpty(contentType))
                return string.Empty;
            string t = contentType.ToLowerInvariant();
            int semi = t.IndexOf(';');
            if (semi >= 0) t = t.Substring(0, semi);
            t = t.Trim();
            switch (t)
            {
                case "application/pdf": return ".pdf";
                case "application/zip": return ".zip";
                case "application/gzip": case "application/x-gzip": return ".gz";
                case "application/x-tar": return ".tar";
                case "application/x-7z-compressed": return ".7z";
                case "application/octet-stream": return ".bin";
                case "audio/mpeg": return ".mp3";
                case "audio/ogg": return ".ogg";
                case "video/mp4": return ".mp4";
                case "video/webm": return ".webm";
                case "image/svg+xml": return ".svg";
                case "image/bmp": return ".bmp";
                case "text/csv": return ".csv";
                case "application/json": return ".json";
                default: return string.Empty;
            }
        }

        /// <summary>
        /// <paramref name="name"/> if <paramref name="exists"/> says it is free, else "stem (1).ext", "stem (2).ext" ...
        /// Returns null when 999 names are taken.
        /// </summary>
        public static string Unique(string name, Func<string, bool> exists)
        {
            if (!exists(name))
                return name;
            int dot = name.LastIndexOf('.');
            string stem = dot > 0 ? name.Substring(0, dot) : name;
            string ext = dot > 0 ? name.Substring(dot) : string.Empty;
            for (int n = 1; n < 1000; n++)
            {
                string candidate = stem + " (" + n + ")" + ext;
                if (!exists(candidate))
                    return candidate;
            }
            return null;
        }

        public static string PercentDecode(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('%') < 0)
                return s ?? string.Empty;
            var bytes = new List<byte>(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '%' && i + 2 < s.Length && Hex(s[i + 1]) >= 0 && Hex(s[i + 2]) >= 0)
                {
                    bytes.Add((byte)(Hex(s[i + 1]) * 16 + Hex(s[i + 2])));
                    i += 2;
                }
                else if (c < 0x80)
                    bytes.Add((byte)c);
                else
                    foreach (byte b in Encoding.UTF8.GetBytes(c.ToString()))
                        bytes.Add(b);
            }
            return Encoding.UTF8.GetString(bytes.ToArray());
        }

        private static int Hex(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024) + " KB";
            return (bytes / (1024 * 1024)) + "." + (bytes % (1024 * 1024) * 10 / (1024 * 1024)) + " MB";
        }
    }
}
