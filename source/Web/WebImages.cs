// ZonderqOS Web - the images of a page: registered by the layout, loaded in the background.
using System;
using System.Collections.Generic;

namespace ZonderqOS.Web
{
    public enum WebImageState { Pending, Ready, Failed }

    /// <summary>One image source of a page (shared by every &lt;img&gt; with the same address).</summary>
    public sealed class WebImage
    {
        public WebUrl Url;              // null for a data: image
        public byte[] InlineData;       // the bytes of a data: image
        public volatile WebImageState State;
        public string FailReason;

        /// <summary>The largest size a layout showed it at (0 = unknown): the loader scales to this.</summary>
        public int TargetWidth, TargetHeight;

        // Set once, before State becomes Ready.
        public int NaturalWidth, NaturalHeight;
        public int Width, Height;       // the size of Pixels
        public int[] Pixels;            // opaque 0xFFRRGGBB (transparency already laid over the page background)

        private int[] _scaled;
        private int _scaledW, _scaledH;

        /// <summary>The pixels at w x h (scaled once and kept for the next frames). Null until Ready.</summary>
        public int[] PixelsAt(int w, int h)
        {
            if (State != WebImageState.Ready || Pixels == null || w <= 0 || h <= 0)
                return null;
            if (w == Width && h == Height)
                return Pixels;
            if (_scaled != null && _scaledW == w && _scaledH == h)
                return _scaled;
            _scaled = WebImageCodec.Scale(new WebBitmap { Width = Width, Height = Height, Pixels = Pixels }, w, h, 0xFFFFFFFF);
            _scaledW = w;
            _scaledH = h;
            return _scaled;
        }

        public long EstimatedBytes =>
            96 + (Pixels != null ? (long)Pixels.Length * 4 : 0) + (_scaled != null ? (long)_scaled.Length * 4 : 0) +
            (InlineData != null ? InlineData.Length : 0);
    }

    /// <summary>The images a page's layouts asked for, in document order.</summary>
    public sealed class WebImageSet
    {
        public const int MaxImages = 80;
        public const int MaxInlineBytes = 256 * 1024;

        private readonly object _lock = new object();
        private readonly List<WebImage> _list = new List<WebImage>();
        private readonly Dictionary<string, WebImage> _byKey = new Dictionary<string, WebImage>(StringComparer.Ordinal);
        private volatile int _version;

        /// <summary>Changes whenever an image finishes loading (or fails).</summary>
        public int Version => _version;

        internal void Touch() => _version++;

        public int Count { get { lock (_lock) return _list.Count; } }

        /// <summary>The image for an &lt;img&gt; source, or null (unsupported address or too many images).</summary>
        public WebImage Get(WebUrl baseUrl, string src)
        {
            if (string.IsNullOrWhiteSpace(src))
                return null;
            src = src.Trim();
            string key;
            byte[] inline = null;
            WebUrl url = null;
            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                if (src.Length > MaxInlineBytes * 4 / 3 + 64)
                    return null;
                key = src;
            }
            else
            {
                url = baseUrl?.Resolve(src);
                if (url == null || url.IsAbout)
                    return null;
                key = url.DocumentUrl;
            }
            lock (_lock)
            {
                if (_byKey.TryGetValue(key, out WebImage found))
                    return found;
                if (_list.Count >= MaxImages)
                    return null;
                if (url == null)
                {
                    inline = DecodeDataUri(src);
                    if (inline == null)
                        return null;
                }
                var img = new WebImage { Url = url, InlineData = inline };
                _list.Add(img);
                _byKey[key] = img;
                return img;
            }
        }

        /// <summary>The next image waiting to load, or null.</summary>
        public WebImage NextPending()
        {
            lock (_lock)
            {
                foreach (WebImage i in _list)
                    if (i.State == WebImageState.Pending)
                        return i;
                return null;
            }
        }

        public bool HasPending => NextPending() != null;

        public long EstimatedBytes
        {
            get
            {
                lock (_lock)
                {
                    long total = 0;
                    foreach (WebImage i in _list) total += i.EstimatedBytes;
                    return total;
                }
            }
        }

        public long PixelBytes
        {
            get
            {
                lock (_lock)
                {
                    long total = 0;
                    foreach (WebImage i in _list) if (i.Pixels != null) total += (long)i.Pixels.Length * 4;
                    return total;
                }
            }
        }

        /// <summary>The bytes of a base64 data: URI with an image type (null otherwise).</summary>
        public static byte[] DecodeDataUri(string src)
        {
            int comma = src.IndexOf(',');
            if (comma < 0)
                return null;
            string head = src.Substring(5, comma - 5).ToLowerInvariant();
            if (!head.StartsWith("image/") || !head.EndsWith(";base64"))
                return null;
            try
            {
                return Convert.FromBase64String(src.Substring(comma + 1).Trim());
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }

    /// <summary>Turns downloaded bytes into a ready image, within the page's pixel budget.</summary>
    public static class WebImageLoader
    {
        /// <summary>Decoded pixels kept for one page.</summary>
        public const long PagePixelBudgetBytes = 16L * 1024 * 1024;
        /// <summary>The widest an image without a declared size is kept at.</summary>
        public const int MaxNaturalWidth = 1024;

        /// <summary>Decodes, scales and stores; returns false (and marks the image Failed) when it cannot be shown.</summary>
        public static bool Finish(WebImageSet set, WebImage img, byte[] data, uint background)
        {
            WebImageFormat format = WebImageCodec.Sniff(data);
            string reason = null;
            WebBitmap bmp = null;
            if (format == WebImageFormat.Svg || format == WebImageFormat.WebP || format == WebImageFormat.Unknown || format == WebImageFormat.Bmp)
                reason = format == WebImageFormat.Unknown ? "unknown format" : format + " is not supported";
            else if (!WebImageCodec.ReadSize(data, out int nw, out int nh))
                reason = "broken header";
            else if ((long)nw * nh > WebImageCodec.MaxDecodePixels)
                reason = "too large (" + nw + "x" + nh + ")";
            else if ((bmp = WebImageCodec.Decode(data)) == null)
                reason = format == WebImageFormat.Png && WebImageCodec.DecodePng == null ? "PNG is not supported" : "could not decode";

            if (bmp == null)
            {
                img.FailReason = reason;
                img.State = WebImageState.Failed;
                set.Touch();
                return false;
            }

            int w = img.TargetWidth, h = img.TargetHeight;
            if (w <= 0 || h <= 0)
            {
                w = Math.Min(bmp.Width, MaxNaturalWidth);
                h = Math.Max(1, (int)((long)bmp.Height * w / bmp.Width));
            }
            // Never enlarge in memory: a bigger display size is scaled when drawn.
            if (w > bmp.Width || h > bmp.Height)
            {
                w = bmp.Width;
                h = bmp.Height;
            }
            if (set.PixelBytes + (long)w * h * 4 > PagePixelBudgetBytes)
            {
                img.FailReason = "page image memory budget reached";
                img.State = WebImageState.Failed;
                set.Touch();
                return false;
            }
            img.Pixels = WebImageCodec.Scale(bmp, w, h, background);
            img.Width = w;
            img.Height = h;
            img.NaturalWidth = bmp.Width;
            img.NaturalHeight = bmp.Height;
            img.InlineData = null;
            img.State = WebImageState.Ready;
            set.Touch();
            return true;
        }
    }
}
