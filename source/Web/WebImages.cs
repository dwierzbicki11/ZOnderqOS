// Image metadata and cache are owned by the UI. Workers only return detached decode results.
using System;
using System.Collections.Generic;

namespace ZonderqOS.Web
{
    public enum WebImageState { Pending, Ready, Failed }

    public sealed class WebImage
    {
        public WebUrl Url;
        public byte[] InlineData;
        public volatile WebImageState State;
        public string FailReason;
        public int TargetWidth, TargetHeight;
        public int NaturalWidth, NaturalHeight, Width, Height;
        public int[] Pixels;
        public bool InFlight, Eligible, Visible;
        public int Priority;
        internal long LastUsed;

        // Deliberately never allocates a display-size copy. The renderer samples source pixels.
        public int[] PixelsAt(int w, int h) => State == WebImageState.Ready && w > 0 && h > 0 ? Pixels : null;
        public int PixelAt(int x, int y, int displayWidth, int displayHeight)
        {
            if (Pixels == null || Width <= 0 || Height <= 0 || displayWidth <= 0 || displayHeight <= 0) return 0;
            int sx = (int)Math.Min(Width - 1L, Math.Max(0L, (long)x * Width / displayWidth));
            int sy = (int)Math.Min(Height - 1L, Math.Max(0L, (long)y * Height / displayHeight));
            return Pixels[sy * Width + sx];
        }
        public long EstimatedBytes => 128 + (Pixels == null ? 0 : (long)Pixels.Length * 4) + (InlineData == null ? 0 : InlineData.Length);
    }

    public sealed class WebImageDecodeResult
    {
        public WebBitmap Bitmap;
        public int NaturalWidth, NaturalHeight;
        public string Error;
        public bool Retry;
        public long Bytes => Bitmap?.Pixels == null ? 0 : (long)Bitmap.Pixels.Length * 4;
    }

    /// <summary>Global in-flight accounting, including queued downloads and unpublished results.</summary>
    public static class WebImageMemory
    {
        public const long GlobalBudgetBytes = 128L * 1024 * 1024;
        public const long WorkReservationBytes = 8L * 1024 * 1024;
        private static readonly object Gate = new object();
        private static long _reserved;
        public static long ReservedBytes { get { lock (Gate) return _reserved; } }
        public static bool TryReserve(long bytes, out Lease lease)
        {
            lease = null;
            lock (Gate)
            {
                if (bytes < 0 || bytes > GlobalBudgetBytes - _reserved) return false;
                _reserved += bytes;
                lease = new Lease(bytes);
                return true;
            }
        }
        public sealed class Lease : IDisposable
        {
            private long _bytes;
            private bool _disposed;
            internal Lease(long bytes) { _bytes = bytes; }
            public long Bytes { get { lock (Gate) return _bytes; } }
            public bool TryResize(long bytes)
            {
                lock (Gate)
                {
                    if (_disposed || bytes < 0 || bytes > GlobalBudgetBytes - (_reserved - _bytes)) return false;
                    _reserved += bytes - _bytes;
                    _bytes = bytes;
                    return true;
                }
            }
            public void Dispose()
            {
                lock (Gate)
                {
                    if (_disposed) return;
                    _reserved -= _bytes;
                    _bytes = 0;
                    _disposed = true;
                }
            }
        }
    }

    public sealed class WebImageSet
    {
        public const int MaxImages = 256;
        public const int MaxInlineBytes = 2 * 1024 * 1024;
        public const long SourceBudgetBytes = 8L * 1024 * 1024;
        private readonly List<WebImage> _list = new List<WebImage>();
        private readonly Dictionary<string, WebImage> _byKey = new Dictionary<string, WebImage>(StringComparer.Ordinal);
        private long _sourceBytes, _keyBytes, _clock;
        private int _version;
        public int Version => _version;
        internal void Touch() => _version++;
        public int Count => _list.Count;

        public WebImage Get(WebUrl baseUrl, string src)
        {
            if (string.IsNullOrWhiteSpace(src)) return null;
            src = src.Trim();
            WebUrl url = null;
            string key;
            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                if (src.Length > MaxInlineBytes * 4 / 3 + 64) return null;
                key = src;
            }
            else
            {
                url = baseUrl?.Resolve(src);
                if (url == null || url.IsAbout) return null;
                key = url.DocumentUrl;
            }
            if (_byKey.TryGetValue(key, out WebImage found)) return found;
            if (_list.Count >= MaxImages) return null;
            long keyBytes = (long)key.Length * 2 + 64;
            if (url != null)
                keyBytes += 96 + 2L * (url.Scheme.Length + url.Host.Length + url.Path.Length +
                    (long)(url.Query?.Length ?? 0) + (url.Fragment?.Length ?? 0));
            long encodedUpperBound = url == null ? (long)src.Length * 3 / 4 : 0;
            if (keyBytes + encodedUpperBound > SourceBudgetBytes - _sourceBytes) return null;
            byte[] inline = url == null ? DecodeDataUri(src) : null;
            if (url == null && (inline == null || inline.Length > MaxInlineBytes)) return null;
            var img = new WebImage { Url = url, InlineData = inline };
            _list.Add(img);
            _byKey.Add(key, img);
            _keyBytes += keyBytes;
            _sourceBytes += keyBytes + (inline == null ? 0 : inline.Length);
            return img;
        }

        public void BeginVisibilityUpdate()
        {
            foreach (WebImage img in _list) { img.Visible = false; img.Eligible = false; img.Priority = int.MaxValue; }
        }
        public void MarkUsed(WebImage img, bool visible, int priority)
        {
            if (img == null) return;
            img.Eligible = true;
            img.Visible |= visible;
            img.Priority = Math.Min(img.Priority, priority);
            img.LastUsed = ++_clock;
        }
        public bool TryClaimNext(out WebImage image)
        {
            image = null;
            foreach (WebImage img in _list)
                if (img.State == WebImageState.Pending && !img.InFlight && img.Eligible &&
                    (image == null || img.Priority < image.Priority)) image = img;
            if (image == null) return false;
            image.InFlight = true;
            return true;
        }
        public void ReleaseClaim(WebImage img) { if (img != null) img.InFlight = false; }
        // Legacy synchronous callers; asynchronous dispatch must use TryClaimNext.
        public WebImage NextPending()
        {
            foreach (WebImage img in _list) if (img.State == WebImageState.Pending && !img.InFlight) return img;
            return null;
        }
        public bool HasPending => NextPending() != null;

        public bool Publish(WebImage img, WebImageDecodeResult result)
        {
            img.InFlight = false;
            if (result == null || result.Retry) return false;
            if (result.Bitmap == null || result.Bitmap.Pixels == null)
            {
                img.FailReason = result.Error ?? "could not decode";
                img.State = WebImageState.Failed;
                Touch();
                return false;
            }
            long needed = result.Bytes;
            while (PixelBytes + needed > WebImageLoader.PagePixelBudgetBytes)
            {
                WebImage oldest = null;
                foreach (WebImage candidate in _list)
                    if (candidate != img && candidate.Pixels != null && !candidate.Visible && !candidate.InFlight &&
                        (oldest == null || candidate.LastUsed < oldest.LastUsed)) oldest = candidate;
                if (oldest == null)
                {
                    img.FailReason = "page image memory budget reached";
                    img.State = WebImageState.Failed;
                    Touch();
                    return false;
                }
                oldest.Pixels = null;
                oldest.State = WebImageState.Pending;
                oldest.Eligible = false;
                Touch();
            }
            img.Pixels = result.Bitmap.Pixels;
            img.Width = result.Bitmap.Width; img.Height = result.Bitmap.Height;
            img.NaturalWidth = result.NaturalWidth; img.NaturalHeight = result.NaturalHeight;
            img.FailReason = null;
            img.State = WebImageState.Ready;
            img.LastUsed = ++_clock;
            Touch();
            return true;
        }
        public void TrimDecoded()
        {
            foreach (WebImage img in _list)
                if (img.Pixels != null) { img.Pixels = null; img.State = WebImageState.Pending; img.Eligible = false; }
            Touch();
        }
        public long EstimatedBytes
        {
            get { long total = _keyBytes; foreach (WebImage img in _list) total += img.EstimatedBytes; return total; }
        }
        public long PixelBytes
        {
            get { long total = 0; foreach (WebImage img in _list) if (img.Pixels != null) total += (long)img.Pixels.Length * 4; return total; }
        }
        public static byte[] DecodeDataUri(string src)
        {
            if (src == null || !src.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || src.Length > MaxInlineBytes * 4 / 3 + 64) return null;
            int comma = src.IndexOf(',');
            if (comma < 5) return null;
            string head = src.Substring(5, comma - 5).ToLowerInvariant();
            if (!head.StartsWith("image/") || !head.EndsWith(";base64")) return null;
            try { return Convert.FromBase64String(src.Substring(comma + 1).Trim()); }
            catch (FormatException) { return null; }
        }
    }

    public static class WebImageLoader
    {
        public const long PagePixelBudgetBytes = 16L * 1024 * 1024;
        public const int MaxNaturalWidth = 1024;

        public static WebImageDecodeResult Decode(byte[] data, int targetWidth, int targetHeight, uint background, WebImageMemory.Lease lease = null)
        {
            var result = new WebImageDecodeResult();
            WebImageFormat format = WebImageCodec.Sniff(data);
            if (format == WebImageFormat.Svg || format == WebImageFormat.Unknown || format == WebImageFormat.Bmp)
            { result.Error = format == WebImageFormat.Unknown ? "unknown format" : format + " is not supported"; return result; }
            if (!WebImageCodec.ReadSize(data, out int nw, out int nh)) { result.Error = "broken header"; return result; }
            if ((long)nw * nh > WebImageCodec.MaxDecodePixels) { result.Error = "too large (" + nw + "x" + nh + ")"; return result; }
            int w = targetWidth, h = targetHeight;
            if (w <= 0 || h <= 0) { w = Math.Min(nw, MaxNaturalWidth); h = Math.Max(1, (int)((long)nh * w / nw)); }
            if (w > nw || h > nh) { w = nw; h = nh; }
            if (!WebImageCodec.TryGetDecodeMemory(data, WebImageCodec.MaxDecodePixels, out long decodeBytes))
            { result.Error = "unsupported or oversized decoder memory"; return result; }
            long required = decodeBytes + (data == null ? 0 : data.Length) + (long)w * h * 4;
            if (required > WebImageMemory.GlobalBudgetBytes) { result.Error = "decoder memory budget reached"; return result; }
            if (lease != null && !lease.TryResize(required)) { result.Retry = true; return result; }
            WebBitmap bmp = WebImageCodec.DecodeBounded(data, WebImageCodec.MaxDecodePixels);
            if (bmp == null) { result.Error = "could not decode"; return result; }
            result.Bitmap = new WebBitmap { Width = w, Height = h, Pixels = WebImageCodec.Scale(bmp, w, h, background) };
            result.NaturalWidth = nw; result.NaturalHeight = nh;
            return result;
        }
        public static bool Finish(WebImageSet set, WebImage img, byte[] data, uint background)
        {
            if (!WebImageMemory.TryReserve(WebImageMemory.WorkReservationBytes, out WebImageMemory.Lease lease)) return false;
            using (lease) return set.Publish(img, Decode(data, img.TargetWidth, img.TargetHeight, background, lease));
        }
    }
}
