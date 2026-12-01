using System.Drawing;
using System.IO;
using Cosmos.Kernel.System.Graphics;

namespace ZonderqOS.GUI.Icons
{
    public static class IconManager
    {
        private const int IconSize = 18;
        private const int LargeIconSize = 40;
        private const int IconCount = (int)IconType.FileTxt + 1;
        private const int MaxScaledCacheEntries = 256;
        // Do not replace a small cached icon with a huge, transient zoom size.
        private const int MaxReplacementArea = 128 * 128;
        private const string CacheDirectory = "/var/cache/zonderq-icons";

        // Source PNGs are decoded once during GUI startup and their raw pixel buffers
        // are held strongly for the whole GUI session by the hot render path.
        private static readonly int[][] sourcePixels = new int[IconCount][];
        private static readonly int[] sourceWidths = new int[IconCount];
        private static readonly int[] sourceHeights = new int[IconCount];
        private static readonly bool[] sourceLoadAttempted = new bool[IconCount];
        private static readonly bool[] sourceUseRuns = new bool[IconCount];
        private static readonly bool[] sourceIsMonochromeDark = new bool[IconCount];

        // Every requested icon/size pair is scaled once. Later frames only reuse the
        // same persistent int[]; Canvas.DrawImage(image, x, y, w, h) is never used.
        private static readonly int[][] scaledPixels = new int[MaxScaledCacheEntries][];
        private static readonly bool[] scaledUseRuns = new bool[MaxScaledCacheEntries];
        // Set on actual use; a GUI-thread sweep only drops entries untouched
        // since the previous sweep. Source PNG pixels remain permanently cached.
        private static readonly bool[] scaledTouchedSinceSweep = new bool[MaxScaledCacheEntries];
        private static readonly IconType[] scaledTypes = new IconType[MaxScaledCacheEntries];
        private static readonly int[] scaledWidths = new int[MaxScaledCacheEntries];
        private static readonly int[] scaledHeights = new int[MaxScaledCacheEntries];
        private static int scaledCacheCount;
        private static int nextScaledEvictionSlot;

        // Two recent sizes per icon: desktop and file-manager views often
        // alternate sizes each frame. A single recent slot still scanned up
        // to 256 cache entries on every second draw. Keep both hints bounded;
        // eviction may invalidate either, so every hit checks the full key.
        private static readonly int[] scaledRecentSlots = new int[IconCount];
        private static readonly int[] scaledPreviousSlots = new int[IconCount];

        // Core chrome/shell icons needed immediately on Login, Lock, Taskbar, and Desktop.
        // Remaining specialized app/file-type icons decode lazily on first DrawScaled call.
        private static readonly IconType[] CorePreloadIcons =
        {
            IconType.Start, IconType.Terminal, IconType.FileManager, IconType.Settings,
            IconType.About, IconType.Folder, IconType.File, IconType.Close,
            IconType.Maximize, IconType.Restore, IconType.Refresh, IconType.Search,
            IconType.Trash, IconType.Reboot, IconType.Shutdown, IconType.Network,
            IconType.Play, IconType.Install
        };

        public static void Preload()
        {
            try
            {
                Directory.CreateDirectory(CacheDirectory);
            }
            catch
            {
            }

            for (int i = 0; i < CorePreloadIcons.Length; i++)
                EnsureSource(CorePreloadIcons[i]);
        }

        /// <summary>
        /// Clears runtime-scaled icon caches at session boundaries while preserving
        /// preloaded source PNG bitmaps used by desktop and titlebar icons.
        /// </summary>
        public static void ClearSessionCache()
        {
            for (int i = 0; i < MaxScaledCacheEntries; i++)
            {
                scaledPixels[i] = null;
                scaledTypes[i] = default;
                scaledWidths[i] = 0;
                scaledHeights[i] = 0;
                scaledUseRuns[i] = false;
                scaledTouchedSinceSweep[i] = false;
            }

            scaledCacheCount = 0;
            nextScaledEvictionSlot = 0;
            System.Array.Clear(scaledRecentSlots, 0, scaledRecentSlots.Length);
            System.Array.Clear(scaledPreviousSlots, 0, scaledPreviousSlots.Length);
        }

        public static void Draw(Canvas canvas, IconType type, int x, int y, Color color)
        {
            DrawTinted(canvas, type, x, y, IconSize, IconSize, color);
        }

        /// <summary>
        /// Allocation-free render path. The source PNG is decoded once and every
        /// requested size is cached after its first use. Dark monochrome PNG icons
        /// automatically tint to the active theme foreground so they remain crisp
        /// across all 8 ZonderqOS themes without opaque white backing plates.
        /// </summary>
        public static void DrawScaled(Canvas canvas, IconType type, int x, int y, int width, int height)
        {
            if (canvas == null || width <= 0 || height <= 0)
                return;

            // A scrolled-out icon must not decode PNGs, scan the scaled cache,
            // or allocate a new scaled bitmap. Use wide coordinates so extreme
            // window offsets cannot overflow the visibility calculation.
            if ((long)x >= canvas.Width || (long)y >= canvas.Height ||
                (long)x + width <= 0 || (long)y + height <= 0)
                return;

            type = CanonicalizeType(type);
            if (!EnsureSource(type))
                return;

            int sourceIndex = (int)type;
            int sourceWidth = sourceWidths[sourceIndex];
            int sourceHeight = sourceHeights[sourceIndex];
            int[] source = sourcePixels[sourceIndex];

            if (source == null || sourceWidth <= 0 || sourceHeight <= 0)
                return;

#if !ZONDERQ_PERF_HOST_TEST
            if (sourceIsMonochromeDark[sourceIndex])
            {
                DrawTintedCore(canvas, type, sourceIndex, source, sourceWidth, sourceHeight,
                    x, y, width, height, SystemTheme.PrimaryText, false, default);
                return;
            }
#endif

            if (sourceWidth == width && sourceHeight == height)
            {
                if (sourceUseRuns[sourceIndex])
                    BlitRuns(canvas, source, width, height, x, y);
                else
                    BlitPoints(canvas, source, width, height, x, y);
                return;
            }

            int[] pixels = GetScaledPixels(type, source, sourceWidth, sourceHeight, width, height);
            if (pixels != null)
            {
                if (scaledUseRuns[scaledRecentSlots[sourceIndex]])
                    BlitRuns(canvas, pixels, width, height, x, y);
                else
                    BlitPoints(canvas, pixels, width, height, x, y);
                return;
            }

            // Fixed cache exhausted: keep the icon visible with direct scaling, still
            // without allocating a temporary frame buffer.
            BlitScaledDirect(canvas, source, sourceWidth, sourceHeight, x, y, width, height);
        }

        /// <summary>
        /// Renders an icon tinted to a specific foreground color using the shared
        /// scaled pixel cache (zero per-frame heap allocations).
        /// </summary>
        public static void DrawTinted(Canvas canvas, IconType type, int x, int y, int width, int height, Color tint)
        {
            DrawTintedInternal(canvas, type, x, y, width, height, tint, false, default);
        }

        /// <summary>
        /// Renders an anti-aliased tinted icon blended cleanly against a known solid
        /// background color using integer math (zero heap allocations).
        /// </summary>
        public static void DrawTinted(Canvas canvas, IconType type, int x, int y, int width, int height,
            Color tint, Color background)
        {
            DrawTintedInternal(canvas, type, x, y, width, height, tint, true, background);
        }

        /// <summary>
        /// Returns a cohesive Plasma 6 / Fluent Design category accent color for an app icon squircle badge.
        /// </summary>
        public static Color GetBadgeColor(IconType type)
        {
            switch (type)
            {
                case IconType.Folder:
                case IconType.FileManager:
                    return Color.FromArgb(36, 126, 224);   // Azure Blue
                case IconType.Terminal:
                    return Color.FromArgb(24, 132, 108);   // Deep Emerald Teal
                case IconType.Settings:
                    return Color.FromArgb(88, 104, 212);   // Slate Indigo
                case IconType.Network:
                case IconType.Wifi:
                case IconType.Ethernet:
                    return Color.FromArgb(20, 146, 198);   // Ocean Cyan
                case IconType.DiskManager:
                case IconType.HardDisk:
                    return Color.FromArgb(206, 122, 34);   // Warm Amber
                case IconType.File:
                case IconType.FileTxt:
                case IconType.FileDoc:
                case IconType.FileDocx:
                case IconType.Open:
                case IconType.Save:
                    return Color.FromArgb(66, 122, 198);   // Cool Steel Blue
                case IconType.ImageViewer:
                case IconType.FilePng:
                case IconType.FileJpg:
                case IconType.FileBmp:
                case IconType.FileSvg:
                case IconType.Paint:
                    return Color.FromArgb(140, 84, 206);   // Royal Violet
                case IconType.Calculator:
                    return Color.FromArgb(28, 150, 140);   // Mint Teal
                case IconType.Calendar:
                    return Color.FromArgb(208, 78, 102);   // Coral Rose
                case IconType.AppCenter:
                case IconType.Install:
                    return Color.FromArgb(52, 112, 230);   // Vibrant Cobalt
                case IconType.About:
                case IconType.Search:
                    return Color.FromArgb(42, 142, 210);   // Sky Blue
                case IconType.HexViewer:
                case IconType.Rotate:
                    return Color.FromArgb(106, 90, 176);   // Deep Purple
                case IconType.Play:
                    return Color.FromArgb(196, 66, 140);   // Magenta Berry
                case IconType.Reboot:
                case IconType.Refresh:
                    return Color.FromArgb(196, 132, 32);   // Golden Amber
                case IconType.Shutdown:
                case IconType.Trash:
                case IconType.Close:
                    return Color.FromArgb(196, 58, 70);    // Crimson Rose
                case IconType.FilePdf:
                    return Color.FromArgb(192, 66, 62);    // Document Red
                default:
                    return Color.FromArgb(56, 118, 204);   // Zonderq Blue
            }
        }

        /// <summary>
        /// Renders a sculpted rounded-squircle application icon badge with category color,
        /// subtle top sheen, bottom depth edge, and crisp white tinted glyph inside.
        /// </summary>
        public static void DrawBadge(Canvas canvas, IconType type, int x, int y, int size, int radius = 10)
        {
            if (canvas == null || size <= 0)
                return;

            Color bg = GetBadgeColor(type);
            DrawBadgeWithColor(canvas, type, x, y, size, radius, bg, Color.FromArgb(248, 250, 255));
        }

        public static void DrawBadgeWithColor(Canvas canvas, IconType type, int x, int y, int size,
            int radius, Color badgeBg, Color glyphColor)
        {
            if (canvas == null || size <= 0)
                return;

            int r = radius;
            if (r > size / 3) r = size / 3;
            if (r < 2) r = 2;

            Color topSheen = Color.FromArgb(
                System.Math.Min(255, badgeBg.R + 26),
                System.Math.Min(255, badgeBg.G + 26),
                System.Math.Min(255, badgeBg.B + 28));
            Color bottomEdge = Color.FromArgb(
                System.Math.Max(0, badgeBg.R - 28),
                System.Math.Max(0, badgeBg.G - 28),
                System.Math.Max(0, badgeBg.B - 24));

            UiPainter.RoundedFill(canvas, x, y, size, size, r, badgeBg);
            if (size >= 18)
            {
                int sheenW = System.Math.Max(2, size - r * 2);
                canvas.DrawFilledRectangle(topSheen, x + r, y + 1, sheenW, 1);
                canvas.DrawFilledRectangle(bottomEdge, x + r, y + size - 2, sheenW, 1);
            }

            int pad = System.Math.Max(3, size / 5);
            int glyphSize = System.Math.Max(8, size - pad * 2);
            DrawTintedInternal(canvas, type, x + pad, y + pad, glyphSize, glyphSize, glyphColor, true, badgeBg);
        }

        private static void DrawTintedInternal(Canvas canvas, IconType type, int x, int y, int width, int height,
            Color tint, bool blendBackground, Color background)
        {
            if (canvas == null || width <= 0 || height <= 0)
                return;

            if ((long)x >= canvas.Width || (long)y >= canvas.Height ||
                (long)x + width <= 0 || (long)y + height <= 0)
                return;

            type = CanonicalizeType(type);
            if (!EnsureSource(type))
                return;

            int sourceIndex = (int)type;
            int sourceWidth = sourceWidths[sourceIndex];
            int sourceHeight = sourceHeights[sourceIndex];
            int[] source = sourcePixels[sourceIndex];

            if (source == null || sourceWidth <= 0 || sourceHeight <= 0)
                return;

            DrawTintedCore(canvas, type, sourceIndex, source, sourceWidth, sourceHeight,
                x, y, width, height, tint, blendBackground, background);
        }

        private static void DrawTintedCore(Canvas canvas, IconType type, int sourceIndex, int[] source,
            int sourceWidth, int sourceHeight, int x, int y, int width, int height,
            Color tint, bool blendBackground, Color background)
        {
            if (sourceWidth == width && sourceHeight == height)
            {
                BlitTinted(canvas, source, width, height, x, y, tint, blendBackground, background);
                return;
            }

            int[] pixels = GetScaledPixels(type, source, sourceWidth, sourceHeight, width, height);
            if (pixels != null)
            {
                BlitTinted(canvas, pixels, width, height, x, y, tint, blendBackground, background);
                return;
            }

            BlitScaledDirectTinted(canvas, source, sourceWidth, sourceHeight, x, y, width, height,
                tint, blendBackground, background);
        }

        private static bool EnsureSource(IconType type)
        {
            type = CanonicalizeType(type);
            int index = (int)type;
            if (index < 0 || index >= IconCount)
                return false;

            if (sourcePixels[index] != null)
                return true;

            if (sourceLoadAttempted[index])
                return false;

            sourceLoadAttempted[index] = true;

            try
            {
                byte[] data = GetResource(type);
                if (data == null || data.Length == 0)
                    return false;

                // Path-based PNG decoding is the proven Cosmos Gen3 path used by the
                // original GUI. Embedded bytes are written once; normal rendering does
                // not perform file IO or decode/scale allocations.
                Directory.CreateDirectory(CacheDirectory);
                string path = Path.Combine(CacheDirectory, GetFileName(type));
                if (!File.Exists(path))
                    File.WriteAllBytes(path, data);

                Png decoded = new Png(path);
                int width = (int)decoded.Width;
                int height = (int)decoded.Height;
                int[] pixels = decoded.RawData;

                if (width <= 0 || height <= 0 || pixels == null || pixels.Length < width * height)
                    return false;

                sourceWidths[index] = width;
                sourceHeights[index] = height;
                sourcePixels[index] = pixels;
                sourceUseRuns[index] = ShouldCoalesce(pixels, width, height);
                sourceIsMonochromeDark[index] = DetectMonochromeDark(pixels, width, height);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static int[] GetScaledPixels(IconType type, int[] source, int sourceWidth, int sourceHeight,
            int width, int height)
        {
            int typeIndex = (int)type;
            bool validType = typeIndex >= 0 && typeIndex < IconCount;
            if (validType)
            {
                int recent = scaledRecentSlots[typeIndex];
                if (recent < scaledCacheCount &&
                    scaledTypes[recent] == type &&
                    scaledWidths[recent] == width &&
                    scaledHeights[recent] == height)
                    {
                        scaledTouchedSinceSweep[recent] = true;
                        return scaledPixels[recent];
                    }

                int previous = scaledPreviousSlots[typeIndex];
                if (previous != recent && previous < scaledCacheCount &&
                    scaledTypes[previous] == type &&
                    scaledWidths[previous] == width &&
                    scaledHeights[previous] == height)
                {
                    scaledPreviousSlots[typeIndex] = recent;
                    scaledRecentSlots[typeIndex] = previous;
                    scaledTouchedSinceSweep[previous] = true;
                    return scaledPixels[previous];
                }
            }

            for (int i = 0; i < scaledCacheCount; i++)
            {
                if (scaledTypes[i] == type && scaledWidths[i] == width && scaledHeights[i] == height)
                {
                    if (validType)
                    {
                        scaledPreviousSlots[typeIndex] = scaledRecentSlots[typeIndex];
                        scaledRecentSlots[typeIndex] = i;
                    }
                    scaledTouchedSinceSweep[i] = true;
                    return scaledPixels[i];
                }
            }

            // A permanently full cache used to force division-heavy direct
            // scaling on every subsequent frame. Recycle one bounded slot for
            // normal icon sizes; very large transient requests stay uncached.
            if (scaledCacheCount >= MaxScaledCacheEntries &&
                (long)width * height > MaxReplacementArea)
                return null;

            // When a full cache recycles a slot with the same pixel count,
            // overwrite its private buffer instead of allocating another array.
            // No caller retains these arrays outside a synchronous DrawScaled.
            // A differently shaped icon with equal area is safe: the new width
            // and height are recorded below, after every pixel is rewritten.
            int slot = scaledCacheCount == MaxScaledCacheEntries
                ? nextScaledEvictionSlot : scaledCacheCount;
            int[] destination = null;
            long pixelCount = (long)width * height;
            if (pixelCount <= 0 || pixelCount > int.MaxValue)
                return null;
            if (scaledCacheCount == MaxScaledCacheEntries &&
                scaledPixels[slot] != null &&
                scaledPixels[slot].Length == (int)pixelCount)
                destination = scaledPixels[slot];
            if (destination == null)
            {
                try
                {
                    destination = new int[(int)pixelCount];
                }
                catch
                {
                    return null;
                }
            }

            int xRatio = ((sourceWidth << 16) / width) + 1;
            int yRatio = ((sourceHeight << 16) / height) + 1;

            for (int dy = 0; dy < height; dy++)
            {
                int sy = (dy * yRatio) >> 16;
                if (sy >= sourceHeight) sy = sourceHeight - 1;
                int sourceRow = sy * sourceWidth;
                int destinationRow = dy * width;

                for (int dx = 0; dx < width; dx++)
                {
                    int sx = (dx * xRatio) >> 16;
                    if (sx >= sourceWidth) sx = sourceWidth - 1;
                    destination[destinationRow + dx] = source[sourceRow + sx];
                }
            }

            if (scaledCacheCount == MaxScaledCacheEntries)
                nextScaledEvictionSlot = (nextScaledEvictionSlot + 1) % MaxScaledCacheEntries;
            else
                scaledCacheCount = slot + 1;
            scaledTypes[slot] = type;
            scaledWidths[slot] = width;
            scaledHeights[slot] = height;
            scaledPixels[slot] = destination;
            scaledTouchedSinceSweep[slot] = true;
            scaledUseRuns[slot] = ShouldCoalesce(destination, width, height);
            if (validType)
            {
                scaledPreviousSlots[typeIndex] = scaledRecentSlots[typeIndex];
                scaledRecentSlots[typeIndex] = slot;
            }
            return destination;
        }

        // Classification happens only when PNGs are decoded or a new size is
        // cached, NEVER in the per-frame blitter. A gradient keeps the original
        // point-only path with no repeated per-pixel color probing.
        /// <summary>
        /// GUI-THREAD ONLY. Evict a bounded number of cold scaled-image buffers.
        /// Touch markers are reset on each sweep, so only entries unused across
        /// two consecutive sweep windows are eligible for removal.
        /// Never remove source pixels or buffers while the renderer is running.
        /// Dropped arrays become GC candidates; this does not reclaim pages yet.
        /// </summary>
        internal static int TrimColdScaledCache(int maxBuffers, out ulong candidateBytes)
        {
            candidateBytes = 0;
            if (maxBuffers <= 0 || scaledCacheCount == 0)
                return 0;

            int oldCount = scaledCacheCount;
            bool anyTouchedSinceLastSweep = false;
            for (int i = 0; i < oldCount; i++)
            {
                if (scaledTouchedSinceSweep[i])
                {
                    anyTouchedSinceLastSweep = true;
                    break;
                }
            }
            // Do not evict visible desktop icons if GUI skipped scene redraws across sweeps.
            if (!anyTouchedSinceLastSweep)
                return 0;

            int write = 0;
            int removed = 0;

            for (int read = 0; read < oldCount; read++)
            {
                int[] pixels = scaledPixels[read];
                bool cold = !scaledTouchedSinceSweep[read];
                if (pixels != null && cold && removed < maxBuffers)
                {
                    candidateBytes += (ulong)pixels.Length * sizeof(int);
                    removed++;
                    continue;
                }

                if (write != read)
                {
                    scaledPixels[write] = pixels;
                    scaledTypes[write] = scaledTypes[read];
                    scaledWidths[write] = scaledWidths[read];
                    scaledHeights[write] = scaledHeights[read];
                    scaledUseRuns[write] = scaledUseRuns[read];
                }

                scaledTouchedSinceSweep[write] = false;
                write++;
            }

            for (int i = write; i < oldCount; i++)
            {
                scaledPixels[i] = null;
                scaledTypes[i] = default;
                scaledWidths[i] = 0;
                scaledHeights[i] = 0;
                scaledUseRuns[i] = false;
                scaledTouchedSinceSweep[i] = false;
            }

            scaledCacheCount = write;
            if (write < MaxScaledCacheEntries)
                nextScaledEvictionSlot = 0;

            if (removed > 0)
            {
                // Compaction changes slot indices; discard hints, never image data.
                System.Array.Clear(scaledRecentSlots, 0, scaledRecentSlots.Length);
                System.Array.Clear(scaledPreviousSlots, 0, scaledPreviousSlots.Length);
            }
            return removed;
        }

        private static bool ShouldCoalesce(int[] pixels, int width, int height)
        {
            int opaque = 0;
            int grouped = 0;
            int nonOpaque = 0;
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                for (int x = 0; x < width;)
                {
                    int argb = pixels[row + x];
                    if (((uint)argb >> 24) != 255)
                    {
                        nonOpaque++;
                        x++;
                        continue;
                    }

                    int end = x + 1;
                    while (end < width && pixels[row + end] == argb)
                        end++;
                    int run = end - x;
                    opaque += run;
                    if (run >= 3)
                        grouped += run;
                    x = end;
                }
            }

            // Require substantial opaque runs before paying for the run scanner.
            // Conservative false negatives are harmless: DrawPoint is identical.
            // Mixed-alpha PNGs are better served by the original point
            // renderer: checking runs around transparency can cost more than
            // the saved calls. Allow at most 5% non-opaque pixels.
            return grouped >= 6 && nonOpaque * 20 <= width * height &&
                (long)grouped * 3 >= (long)opaque * 2 &&
                grouped >= width * height / 4;
        }

        // Preserve the original point-only path as a separate method. A
        // gradient/alpha icon must not pay for run detection or a per-row
        // dispatch; the one-time cache classification selects the renderer.
        private static void BlitPoints(Canvas canvas, int[] pixels, int width, int height, int x, int y)
        {
            int startX = x < 0 ? -x : 0;
            int startY = y < 0 ? -y : 0;
            int endX = width;
            int endY = height;
            if (x + endX > canvas.Width) endX = canvas.Width - x;
            if (y + endY > canvas.Height) endY = canvas.Height - y;
            if (startX >= endX || startY >= endY)
                return;

            for (int py = startY; py < endY; py++)
            {
                int row = py * width;
                for (int px = startX; px < endX; px++)
                {
                    int argb = pixels[row + px];
                    if (((uint)argb >> 24) == 0)
                        continue;
                    canvas.DrawPoint(Color.FromArgb(argb), x + px, y + py);
                }
            }
        }

        private static void BlitRuns(Canvas canvas, int[] pixels, int width, int height, int x, int y)
        {
            int startX = x < 0 ? -x : 0;
            int startY = y < 0 ? -y : 0;
            int endX = width;
            int endY = height;
            if (x + endX > canvas.Width) endX = canvas.Width - x;
            if (y + endY > canvas.Height) endY = canvas.Height - y;
            if (startX >= endX || startY >= endY)
                return;

            for (int py = startY; py < endY; py++)
            {
                int row = py * width;
                int destinationY = y + py;
                for (int px = startX; px < endX;)
                {
                    int argb = pixels[row + px];
                    uint alpha = (uint)argb >> 24;
                    if (alpha == 0)
                    {
                        px++;
                        continue;
                    }

                    // Filled rectangles only for fully opaque identical runs.
                    // Keep DrawPoint for partial alpha to preserve Canvas.
                    if (alpha == 255)
                    {
                        int end = px + 1;
                        while (end < endX && pixels[row + end] == argb)
                            end++;

                        Color ink = Color.FromArgb(argb);
                        if (end - px >= 3)
                            canvas.DrawFilledRectangle(ink, x + px, destinationY, end - px, 1);
                        else
                            for (int col = px; col < end; col++)
                                canvas.DrawPoint(ink, x + col, destinationY);
                        px = end;
                        continue;
                    }

                    canvas.DrawPoint(Color.FromArgb(argb), x + px, destinationY);
                    px++;
                }
            }
        }

        // Large transient sizes retain the original allocation-free direct
        // fallback. Host A/B measurements showed that quotient/remainder
        // stepping was slower than the original division loop with Canvas.
        // Only clipping uses wide intermediates to handle extreme offsets.
        private static void BlitScaledDirect(Canvas canvas, int[] source, int sourceWidth, int sourceHeight,
            int x, int y, int width, int height)
        {
            int startX = x < 0 ? (int)System.Math.Min((long)width, -(long)x) : 0;
            int startY = y < 0 ? (int)System.Math.Min((long)height, -(long)y) : 0;
            int endX = width;
            int endY = height;
            if ((long)x + endX > canvas.Width) endX = (int)((long)canvas.Width - x);
            if ((long)y + endY > canvas.Height) endY = (int)((long)canvas.Height - y);
            if (startX >= endX || startY >= endY)
                return;

            for (int dy = startY; dy < endY; dy++)
            {
                int sy = (dy * sourceHeight) / height;
                int sourceRow = sy * sourceWidth;
                int destinationY = y + dy;
                for (int dx = startX; dx < endX; dx++)
                {
                    int sx = (dx * sourceWidth) / width;
                    int argb = source[sourceRow + sx];
                    if (((uint)argb >> 24) == 0)
                        continue;
                    canvas.DrawPoint(Color.FromArgb(argb), x + dx, destinationY);
                }
            }
        }

        private static bool DetectMonochromeDark(int[] pixels, int width, int height)
        {
            int visible = 0;
            int total = width * height;
            int step = total > 4096 ? 4 : 1;
            for (int i = 0; i < total; i += step)
            {
                int argb = pixels[i];
                uint alpha = (uint)argb >> 24;
                if (alpha < 32)
                    continue;
                visible++;
                int r = (argb >> 16) & 0xFF;
                int g = (argb >> 8) & 0xFF;
                int b = argb & 0xFF;
                if (r > 64 || g > 64 || b > 64)
                    return false;
            }
            return visible > 0;
        }

        private static void BlitTinted(Canvas canvas, int[] pixels, int width, int height, int x, int y,
            Color tint, bool blendBackground, Color background)
        {
            int startX = x < 0 ? -x : 0;
            int startY = y < 0 ? -y : 0;
            int endX = width;
            int endY = height;
            if (x + endX > canvas.Width) endX = canvas.Width - x;
            if (y + endY > canvas.Height) endY = canvas.Height - y;
            if (startX >= endX || startY >= endY)
                return;

            int tr = tint.R;
            int tg = tint.G;
            int tb = tint.B;
            int br = background.R;
            int bg = background.G;
            int bb = background.B;

            for (int py = startY; py < endY; py++)
            {
                int row = py * width;
                int destinationY = y + py;
                for (int px = startX; px < endX;)
                {
                    uint alpha = (uint)pixels[row + px] >> 24;
                    if (alpha < 32)
                    {
                        px++;
                        continue;
                    }

                    if (alpha >= 200 || (!blendBackground && alpha >= 96))
                    {
                        int end = px + 1;
                        uint threshold = blendBackground ? 200u : 96u;
                        while (end < endX && ((uint)pixels[row + end] >> 24) >= threshold)
                            end++;

                        int run = end - px;
                        if (run >= 2)
                            canvas.DrawFilledRectangle(tint, x + px, destinationY, run, 1);
                        else
                            canvas.DrawPoint(tint, x + px, destinationY);
                        px = end;
                        continue;
                    }

                    if (blendBackground)
                    {
                        int a = (int)alpha;
                        int inv = 255 - a;
                        Color blended = Color.FromArgb(
                            (tr * a + br * inv) / 255,
                            (tg * a + bg * inv) / 255,
                            (tb * a + bb * inv) / 255);
                        canvas.DrawPoint(blended, x + px, destinationY);
                    }
                    px++;
                }
            }
        }

        private static void BlitScaledDirectTinted(Canvas canvas, int[] source, int sourceWidth, int sourceHeight,
            int x, int y, int width, int height, Color tint, bool blendBackground, Color background)
        {
            int startX = x < 0 ? (int)System.Math.Min((long)width, -(long)x) : 0;
            int startY = y < 0 ? (int)System.Math.Min((long)height, -(long)y) : 0;
            int endX = width;
            int endY = height;
            if ((long)x + endX > canvas.Width) endX = (int)((long)canvas.Width - x);
            if ((long)y + endY > canvas.Height) endY = (int)((long)canvas.Height - y);
            if (startX >= endX || startY >= endY)
                return;

            int tr = tint.R, tg = tint.G, tb = tint.B;
            int br = background.R, bg = background.G, bb = background.B;

            for (int dy = startY; dy < endY; dy++)
            {
                int sy = (dy * sourceHeight) / height;
                int sourceRow = sy * sourceWidth;
                int destinationY = y + dy;
                for (int dx = startX; dx < endX; dx++)
                {
                    int sx = (dx * sourceWidth) / width;
                    uint alpha = (uint)source[sourceRow + sx] >> 24;
                    if (alpha < 48)
                        continue;
                    if (alpha >= 200 || !blendBackground)
                    {
                        canvas.DrawPoint(tint, x + dx, destinationY);
                    }
                    else
                    {
                        int a = (int)alpha;
                        int inv = 255 - a;
                        canvas.DrawPoint(Color.FromArgb(
                            (tr * a + br * inv) / 255,
                            (tg * a + bg * inv) / 255,
                            (tb * a + bb * inv) / 255), x + dx, destinationY);
                    }
                }
            }
        }

        private static IconType CanonicalizeType(IconType type)
        {
            return type == IconType.FileManager ? IconType.Folder : type;
        }

        private static byte[] GetResource(IconType type)
        {
            switch (type)
            {
                case IconType.Terminal: return IconResources.Terminal;
                case IconType.FileManager:
                case IconType.Folder: return IconResources.Folder;
                case IconType.File: return IconResources.File;
                case IconType.Settings: return IconResources.Settings;
                case IconType.About: return IconResources.About;
                case IconType.Close: return IconResources.Close;
                case IconType.Maximize: return IconResources.Maximize;
                case IconType.Restore: return IconResources.Restore;
                case IconType.Start: return IconResources.Start;
                case IconType.ArrowUp: return IconResources.ArrowUp;
                case IconType.Refresh: return IconResources.Refresh;
                case IconType.Search: return IconResources.Search;
                case IconType.Trash: return IconResources.Trash;
                case IconType.Reboot: return IconResources.Reboot;
                case IconType.Shutdown: return IconResources.Shutdown;
                case IconType.ImageViewer: return IconResources.ImageViewer;
                case IconType.Calculator: return IconResources.Calculator;
                case IconType.Paint: return IconResources.Paint;
                case IconType.Network: return IconResources.Network;
                case IconType.DiskManager: return IconResources.DiskManager;
                case IconType.HexViewer: return IconResources.HexViewer;
                case IconType.Calendar: return IconResources.Calendar;
                case IconType.AppCenter: return IconResources.AppCenter;
                case IconType.Open: return IconResources.Open;
                case IconType.Save: return IconResources.Save;
                case IconType.ZoomIn: return IconResources.ZoomIn;
                case IconType.ZoomOut: return IconResources.ZoomOut;
                case IconType.Rotate: return IconResources.Rotate;
                case IconType.Pencil: return IconResources.Pencil;
                case IconType.Eraser: return IconResources.Eraser;
                case IconType.Wifi: return IconResources.Wifi;
                case IconType.Ethernet: return IconResources.Ethernet;
                case IconType.Install: return IconResources.Install;
                case IconType.Play: return IconResources.Play;
                case IconType.HardDisk: return IconResources.HardDisk;
                case IconType.List: return IconResources.List;
                case IconType.FileBmp: return IconResources.FileBmp;
                case IconType.FileDoc: return IconResources.FileDoc;
                case IconType.FileDocx: return IconResources.FileDocx;
                case IconType.FileJpg: return IconResources.FileJpg;
                case IconType.FilePdf: return IconResources.FilePdf;
                case IconType.FilePng: return IconResources.FilePng;
                case IconType.FileSvg: return IconResources.FileSvg;
                case IconType.FileTxt: return IconResources.FileTxt;
                default: return null;
            }
        }

        private static string GetFileName(IconType type)
        {
            switch (type)
            {
                case IconType.Terminal: return "terminal-2.png";
                case IconType.FileManager:
                case IconType.Folder: return "folder.png";
                case IconType.File: return "file.png";
                case IconType.Settings: return "settings-2.png";
                case IconType.About: return "info-circle.png";
                case IconType.Close: return "square-rounded-x.png";
                case IconType.Maximize: return "arrows-maximize.png";
                case IconType.Restore: return "restore.png";
                case IconType.Start: return "home.png";
                case IconType.ArrowUp: return "arrow-up.png";
                case IconType.Refresh: return "refresh.png";
                case IconType.Search: return "search.png";
                case IconType.Trash: return "trash.png";
                case IconType.Reboot: return "reboot.png";
                case IconType.Shutdown: return "shutdown.png";
                case IconType.ImageViewer: return "image.png";
                case IconType.Calculator: return "calc.png";
                case IconType.Paint: return "Design-Paint-Palette-Tray--Streamline-Nova.png";
                case IconType.Network: return "Network-Global--Streamline-Nova.png";
                case IconType.DiskManager: return "disk_manager.png";
                case IconType.HexViewer: return "hexviewer.png";
                case IconType.Calendar: return "calendar.png";
                case IconType.AppCenter: return "app.png";
                case IconType.Open: return "open.png";
                case IconType.Save: return "save.png";
                case IconType.ZoomIn: return "zoom-in.png";
                case IconType.ZoomOut: return "zoom-out.png";
                case IconType.Rotate: return "rotate.png";
                case IconType.Pencil: return "pencil.png";
                case IconType.Eraser: return "eraser.png";
                case IconType.Wifi: return "wifi.png";
                case IconType.Ethernet: return "ethernet.png";
                case IconType.Install: return "install.png";
                case IconType.Play: return "play.png";
                case IconType.HardDisk: return "Hard-Disk--Streamline-Flex-Remix.png";
                case IconType.List: return "list.png";
                case IconType.FileBmp: return "file-type-bmp.png";
                case IconType.FileDoc: return "file-type-doc.png";
                case IconType.FileDocx: return "file-type-docx.png";
                case IconType.FileJpg: return "file-type-jpg.png";
                case IconType.FilePdf: return "file-type-pdf.png";
                case IconType.FilePng: return "file-type-png.png";
                case IconType.FileSvg: return "file-type-svg.png";
                case IconType.FileTxt: return "file-type-txt.png";
                default: return "icon.png";
            }
        }

        public static int Size { get { return IconSize; } }
        public static int LargeSize { get { return LargeIconSize; } }
    }
}
