using System;
using System.IO;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.Web;

namespace ZonderqOS.GUI
{
    /// <summary>
    /// PNG decoding for the desktop (wallpaper, icons, Image Viewer) through ZonderqOS's
    /// own decoder (WebPng). Cosmos's bundled BigGustave decoder computes the row length
    /// of palette images below 8 bits per pixel without rounding up, which shears images
    /// whose rows end mid-byte; it is kept only as a fallback for files ours refuses.
    /// Pixels are ARGB ints, as Cosmos images hold them.
    /// </summary>
    public static class PngLoader
    {
        /// <summary>Desktop limit: 16 megapixels (64 MB of pixels).</summary>
        public const long MaxPixels = 16L * 1024 * 1024;

        public static bool TryDecode(byte[] data, out int width, out int height, out int[] pixels)
        {
            width = height = 0;
            pixels = null;
            WebBitmap bmp = null;
            try { bmp = WebPng.Decode(data, MaxPixels); }
            catch { bmp = null; }
            if (bmp != null && bmp.Pixels != null && bmp.Width > 0 && bmp.Height > 0 &&
                bmp.Pixels.Length >= bmp.Width * bmp.Height)
            {
                width = bmp.Width;
                height = bmp.Height;
                pixels = bmp.Pixels;
                return true;
            }

            try
            {
                Png fallback = new Png(data);
                width = (int)fallback.Width;
                height = (int)fallback.Height;
                pixels = fallback.RawData;
                return width > 0 && height > 0 && pixels != null && pixels.Length >= width * height;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryLoad(string path, out int width, out int height, out int[] pixels)
        {
            width = height = 0;
            pixels = null;
            byte[] data;
            try { data = File.ReadAllBytes(path); }
            catch { return false; }
            return TryDecode(data, out width, out height, out pixels);
        }

        /// <summary>Largest JPEG/GIF/WebP file the desktop reads into memory.</summary>
        public const long MaxEncodedBytes = 32L * 1024 * 1024;

        /// <summary>
        /// JPEG, GIF or WebP from a file, through the browser's decoders with the desktop's
        /// pixel limit. The header size is checked before any pixel memory is allocated.
        /// </summary>
        public static bool TryLoadPhoto(string path, out int width, out int height, out int[] pixels, out string error)
        {
            width = height = 0;
            pixels = null;
            error = null;
            byte[] data;
            try
            {
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > MaxEncodedBytes)
                {
                    error = "File too large";
                    return false;
                }
                data = File.ReadAllBytes(path);
            }
            catch
            {
                error = "Cannot read the file";
                return false;
            }
            if (!WebImageCodec.ReadSize(data, out int w, out int h) || w <= 0 || h <= 0)
            {
                error = "Not a JPEG, GIF or WebP image";
                return false;
            }
            if (w > 16384 || h > 16384 || (long)w * h > MaxPixels)
            {
                error = "Image too large (" + w + "x" + h + ")";
                return false;
            }
            WebBitmap bmp = WebImageCodec.Decode(data, MaxPixels);
            if (bmp == null || bmp.Pixels == null || bmp.Pixels.Length < bmp.Width * bmp.Height)
            {
                error = "Unsupported or damaged image";
                return false;
            }
            width = bmp.Width;
            height = bmp.Height;
            pixels = bmp.Pixels;
            return true;
        }

        public static bool IsPhotoPath(string path)
        {
            return !string.IsNullOrEmpty(path) &&
                   (path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>A Cosmos image for Canvas.DrawImage, or null.</summary>
        public static Image LoadImage(string path)
        {
            if (!TryLoad(path, out int width, out int height, out int[] pixels))
                return null;
            var image = new Bitmap(width, height, ColorDepth.ColorDepth32);
            Array.Copy(pixels, image.RawData, width * height);
            return image;
        }
    }
}
