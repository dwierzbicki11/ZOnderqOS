#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ZonderqOS.Web
{
    public sealed class WebBookmark
    {
        public string Url;
        public string Title;
    }

    /// <summary>
    /// The user's bookmarks: at most <see cref="MaxEntries"/>, kept in a small text file
    /// (first line "ZQBM1", then one "address TAB title" line per bookmark). The file is written
    /// to a temporary name and renamed, and a damaged file is tolerated (bad lines are skipped).
    /// </summary>
    public sealed class WebBookmarks
    {
        public const int MaxEntries = 200;
        public const int MaxUrlLength = 1000;
        public const int MaxTitleLength = 100;
        public const long MaxFileBytes = 256 * 1024;
        private const string Header = "ZQBM1";

        private readonly List<WebBookmark> _items = new List<WebBookmark>();

        public int Count => _items.Count;
        public WebBookmark this[int i] => _items[i];

        public int IndexOf(string url)
        {
            for (int i = 0; i < _items.Count; i++)
                if (string.Equals(_items[i].Url, url, StringComparison.Ordinal))
                    return i;
            return -1;
        }

        public bool Contains(string url) => IndexOf(url) >= 0;

        /// <summary>Only http, https pages are worth keeping (not about: pages, data: or file names with control characters).</summary>
        public static bool IsBookmarkable(string url)
        {
            if (string.IsNullOrEmpty(url) || url.Length > MaxUrlLength)
                return false;
            if (!(url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                return false;
            foreach (char c in url)
                if (c <= ' ' || c == 0x7F)
                    return false;
            return true;
        }

        /// <summary>One printable line without tabs or line breaks, cut to <see cref="MaxTitleLength"/>.</summary>
        public static string CleanTitle(string title, string fallback)
        {
            var sb = new StringBuilder();
            if (title != null)
            {
                foreach (char c in title)
                {
                    if (sb.Length >= MaxTitleLength) break;
                    sb.Append(char.IsControl(c) ? ' ' : c);
                }
            }
            string t = sb.ToString().Trim();
            return t.Length > 0 ? t : fallback ?? string.Empty;
        }

        /// <summary>Adds a bookmark; false when it is not bookmarkable, already there, or the list is full.</summary>
        public bool Add(string url, string title)
        {
            if (!IsBookmarkable(url) || _items.Count >= MaxEntries || Contains(url))
                return false;
            _items.Add(new WebBookmark { Url = url, Title = CleanTitle(title, url) });
            return true;
        }

        public bool Remove(string url)
        {
            int i = IndexOf(url);
            if (i < 0) return false;
            _items.RemoveAt(i);
            return true;
        }

        public bool RemoveAt(int index)
        {
            if (index < 0 || index >= _items.Count) return false;
            _items.RemoveAt(index);
            return true;
        }

        public string Serialize()
        {
            var sb = new StringBuilder();
            sb.Append(Header).Append('\n');
            foreach (WebBookmark b in _items)
                sb.Append(b.Url).Append('\t').Append(CleanTitle(b.Title, b.Url)).Append('\n');
            return sb.ToString();
        }

        /// <summary>Reads the file text; returns null when it is not a bookmark file at all (wrong header).</summary>
        public static WebBookmarks Parse(string text)
        {
            if (text == null)
                return null;
            string[] lines = text.Split('\n');
            if (lines.Length == 0 || lines[0].Trim() != Header)
                return null;
            var result = new WebBookmarks();
            for (int i = 1; i < lines.Length && result._items.Count < MaxEntries; i++)
            {
                string line = lines[i].TrimEnd('\r');
                int tab = line.IndexOf('\t');
                string url = tab < 0 ? line : line.Substring(0, tab);
                string title = tab < 0 ? string.Empty : line.Substring(tab + 1);
                result.Add(url, title);   // skips bad addresses and duplicates
            }
            return result;
        }

        /// <summary>Loads the file (or its backup after an interrupted save); an empty list when none is usable.</summary>
        public static WebBookmarks Load(string path)
        {
            WebBookmarks r = TryRead(path);
            if (r == null)
                r = TryRead(path + ".bak");
            return r ?? new WebBookmarks();
        }

        private static WebBookmarks TryRead(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return null;
                string text = File.ReadAllText(path);
                if (text.Length > MaxFileBytes)
                    return null;
                return Parse(text);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Writes the list: temporary file, then rename (the old file is kept as .bak until the new one is in place).</summary>
        public bool Save(string path, out string error)
        {
            error = null;
            string temp = path + ".tmp";
            string backup = path + ".bak";
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                if (File.Exists(temp))
                    File.Delete(temp);
                File.WriteAllText(temp, Serialize());
                if (File.Exists(backup))
                    File.Delete(backup);
                if (File.Exists(path))
                    File.Move(path, backup);
                try
                {
                    File.Move(temp, path);
                }
                catch
                {
                    if (!File.Exists(path) && File.Exists(backup))
                        File.Move(backup, path);
                    throw;
                }
                if (File.Exists(backup))
                    File.Delete(backup);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                return false;
            }
        }
    }
}
