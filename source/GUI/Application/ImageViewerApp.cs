using System;
using System.Drawing;
using System.IO;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Icons;
using ZonderqOS.SystemCore;
using CosmosBitmap = Cosmos.Kernel.System.Graphics.Bitmap;

namespace ZonderqOS.GUI.Apps
{
    /// <summary>
    /// Native PNG/BMP viewer for ZOnderqOS. The source image is decoded only when a
    /// file is opened/reloaded. A scaled preview Bitmap is rebuilt only after an
    /// explicit zoom/rotate/navigation action or after window resizing has finished.
    /// Stable rendering uses the unscaled DrawImage overload, so leaving this window
    /// open does not create a new scaled pixel buffer every GUI frame.
    /// </summary>
    public sealed class ImageViewerApp : Application
    {
        private static Color Surface => SystemTheme.WindowBackground;
        private static Color Toolbar => SystemTheme.PanelSurface;
        private static Color ToolbarHover => SystemTheme.ButtonBackground;
        private static Color Border => SystemTheme.Border;
        private static Color Text => SystemTheme.PrimaryText;
        private static Color Muted => SystemTheme.MutedText;
        private static Color ViewBackground => SystemTheme.ChartBackground;

        private const int ToolbarHeight = 48;
        // The seven actions share geometry for painting and hit testing.
        private static readonly IconType[] ToolbarIcons =
        {
            IconType.ArrowUp, IconType.ArrowUp, IconType.ZoomOut,
            IconType.ZoomIn, IconType.Rotate, IconType.ImageViewer,
            IconType.Refresh
        };
        private const int FooterHeight = 30;
        private const int MaxSiblingImages = 128;
        private const int MaxPreviewWidth = 1600;
        private const int MaxPreviewHeight = 900;

        private int[] sourcePixels;
        private int sourceWidth;
        private int sourceHeight;
        private CosmosBitmap previewBitmap;
        private int previewWidth;
        private int previewHeight;
        private static int[] sharedRxMapScratch;
        private int[] rxMapScratch;
        private int preparedAreaWidth = -1;
        private int preparedAreaHeight = -1;
        private bool previewDirty = true;
        // A failed allocation/decode of the scaled preview must not be retried
        // every GUI frame. Retry on a new viewport size or an explicit action.
        private bool previewFailed;
        private bool leftButtonDown;

        private string currentPath = string.Empty;
        private string displayName = "NO IMAGE";
        private string status = "Open a PNG or BMP file from File Manager";
        private readonly string[] siblingImages = new string[MaxSiblingImages];
        private int siblingCount;
        private int siblingIndex = -1;
        private readonly Action closeCallback;

        // Rotation: 0, 90, 180, 270 degrees clockwise.
        private int rotation;
        private int zoomPercent = 100;
        private bool fitToWindow = true;

        public ImageViewerApp(int x, int y, string path, Action onClose) : base("Photos")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 980, 650, "Photos - ZOnderqOS");
            Window.CloseAction = Close;

            if (!string.IsNullOrEmpty(path))
                LoadImage(path, true);
        }

        public override void Close()
        {
            if (!IsRunning)
                return;

            sourcePixels = null;
            sourceWidth = 0;
            sourceHeight = 0;
            previewBitmap = null;
            previewWidth = 0;
            previewHeight = 0;
            rxMapScratch = null;
            sharedRxMapScratch = null;
            currentPath = string.Empty;
            displayName = string.Empty;
            status = string.Empty;
            for (int i = 0; i < siblingImages.Length; i++)
                siblingImages[i] = null;
            siblingCount = 0;
            siblingIndex = -1;
            base.Close();
            closeCallback?.Invoke();
        }

        public override void Update()
        {
            // A taskbar switch or minimize can consume the mouse release.
            // Do not leave preview regeneration blocked by a stale press
            // when this viewer is restored or the display mode changes.
            if (!Window.IsActive || Window.IsMinimized)
                leftButtonDown = false;
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            if (key == null)
                return;

            if (key.Key == ConsoleKeyEx.Escape)
            {
                Close();
                return;
            }

            if (key.Key == ConsoleKeyEx.LeftArrow)
            {
                NavigateSibling(-1);
                return;
            }

            if (key.Key == ConsoleKeyEx.RightArrow)
            {
                NavigateSibling(1);
                return;
            }

            if (key.Key == ConsoleKeyEx.F5)
            {
                ReloadImage();
                return;
            }

            char ch = key.KeyChar;
            if (ch == '+' || ch == '=')
            {
                ChangeZoom(25);
                return;
            }
            if (ch == '-' || ch == '_')
            {
                ChangeZoom(-25);
                return;
            }
            if (ch == 'f' || ch == 'F')
            {
                fitToWindow = true;
                zoomPercent = 100;
                previewDirty = true;
                status = "Fit to window";
                return;
            }
            if (ch == 'r' || ch == 'R')
            {
                RotateClockwise();
            }
        }

        public override void HandleMouse(int mouseX, int mouseY, bool left, bool oldLeft)
        {
            Window.HandleMouse(mouseX, mouseY, left, oldLeft);
            leftButtonDown = left;

            if (!Window.Visible || Window.IsMinimized)
                return;

            if (!left && oldLeft)
            {
                int areaWidth = GetViewportWidth() - 16;
                int areaHeight = GetViewportHeight() - 16;
                if (areaWidth != preparedAreaWidth || areaHeight != preparedAreaHeight)
                    previewDirty = true;
            }

            if (!left || oldLeft)
                return;

            int toolbarY = Window.Y + 38;
            int localX = mouseX - (Window.X + 10);
            int localY = mouseY - toolbarY;
            if (localX < 0 || localX >= Window.Width - 20 ||
                localY < 5 || localY >= 43)
                return;

            for (int i = 0; i < ToolbarIcons.Length; i++)
            {
                int buttonX;
                int buttonWidth;
                if (!TryToolbarButtonBounds(i, out buttonX, out buttonWidth))
                    break;
                if (localX < buttonX || localX >= buttonX + buttonWidth)
                    continue;

                switch (i)
                {
                    case 0: NavigateSibling(-1); break;
                    case 1: NavigateSibling(1); break;
                    case 2: ChangeZoom(-25); break;
                    case 3: ChangeZoom(25); break;
                    case 4: RotateClockwise(); break;
                    case 5:
                        fitToWindow = true;
                        zoomPercent = 100;
                        previewDirty = true;
                        status = "Fit to window";
                        break;
                    case 6: ReloadImage(); break;
                }
                return;
            }
        }

        public override void Render(Canvas canvas)
        {
            if (!Window.Visible || !IsRunning)
                return;

            base.Render(canvas);
            if (Window.IsMinimized)
                return;

            RenderToolbar(canvas);
            RenderViewport(canvas);
            RenderFooter(canvas);
        }

        private void RenderToolbar(Canvas canvas)
        {
            int x = Window.X + 10;
            int y = Window.Y + 38;
            int width = Window.Width - 20;

            UiComponents.DrawToolbarStrip(canvas, x, y, width, ToolbarHeight);

            for (int i = 0; i < ToolbarIcons.Length; i++)
            {
                int buttonX;
                int buttonWidth;
                if (!TryToolbarButtonBounds(i, out buttonX, out buttonWidth))
                    break;
                string label = i == 0 ? "<" : (i == 1 ? ">" : null);
                DrawToolbarButton(canvas, x + buttonX, y + 5, buttonWidth, ToolbarIcons[i], label);
            }

            int lastX;
            int lastWidth;
            if (TryToolbarButtonBounds(6, out lastX, out lastWidth))
            {
                int infoX = x + lastX + lastWidth + 14;
                if (infoX < x + width - 120)
                {
                    ModernFontAtlas.DrawTextClipped(canvas, displayName, infoX, y + 6,
                        System.Math.Max(20, x + width - infoX - 92), ModernFontSize.Body, Text, Toolbar);
                    ModernFontAtlas.DrawUInt(canvas, (ulong)zoomPercent, "%", infoX, y + 25,
                        ModernFontSize.Small, Muted, Toolbar);
                    if (fitToWindow)
                        UiComponents.DrawStatusBadge(canvas, infoX + 46, y + 23, 48, 19, "FIT", SystemTheme.Accent);
                }
            }
        }

        private bool TryToolbarButtonBounds(int index, out int left, out int width)
        {
            left = 4;
            width = 0;
            if (index < 0 || index >= ToolbarIcons.Length)
                return false;

            int toolbarWidth = Window.Width - 20;
            bool compact = toolbarWidth < 324;
            for (int i = 0; i < index; i++)
                left += (compact ? 32 : (i < 2 ? 36 : 44)) + 4;

            width = compact ? 32 : (index < 2 ? 36 : 44);
            return left + width <= toolbarWidth - 4;
        }

        private static void DrawToolbarButton(Canvas canvas, int x, int y, int width, IconType icon, string text)
        {
            UiPainter.RoundedPanel(canvas, x, y, width, 38, UiMetrics.ButtonRadius, ToolbarHover, Border);

            if (!string.IsNullOrEmpty(text))
            {
                ModernFontAtlas.DrawTextCentered(canvas, text, x, y + 11, width, ModernFontSize.Body, Text, ToolbarHover);
                return;
            }

            IconManager.DrawTinted(canvas, icon, x + (width - 20) / 2, y + 9, 20, 20, Text, ToolbarHover);
        }

        private void RenderViewport(Canvas canvas)
        {
            int x = Window.X + 10;
            int y = Window.Y + 92;
            int width = GetViewportWidth();
            int height = GetViewportHeight();

            UiPainter.RoundedPanel(canvas, x, y, width, height, UiMetrics.TileRadius, ViewBackground, Border);

            if (sourcePixels == null || sourceWidth <= 0 || sourceHeight <= 0)
            {
                if (width >= 100 && height >= 180)
                {
                    int cardW = System.Math.Min(width - 40, 360);
                    int cardH = System.Math.Min(height - 40, 148);
                    UiComponents.DrawEmptyState(canvas,
                        x + (width - cardW) / 2, y + (height - cardH) / 2, cardW, cardH,
                        IconType.ImageViewer, "NO IMAGE OPEN",
                        "Open PNG/BMP by double-clicking in File Manager");
                }
                else if (width >= 40 && height >= 20)
                {
                    ModernFontAtlas.DrawTextClipped(canvas, "NO IMAGE OPEN",
                        x + 6, y + (height - 14) / 2, width - 12, ModernFontSize.Small, Text, ViewBackground);
                }
                return;
            }

            int areaWidth = System.Math.Max(1, width - 16);
            int areaHeight = System.Math.Max(1, height - 16);

            // During live window resize keep the existing preview. The bitmap is
            // rebuilt once after button release instead of allocating at every size.
            bool areaChanged = preparedAreaWidth != areaWidth || preparedAreaHeight != areaHeight;
            if ((!leftButtonDown || previewBitmap == null) &&
                (previewDirty || areaChanged || (previewBitmap == null && !previewFailed)))
            {
                try
                {
                    PreparePreview(areaWidth, areaHeight);
                }
                catch (Exception)
                {
                    // A malformed image or failed bitmap allocation must not
                    // escape Render() and terminate the desktop. Record this
                    // viewport so the next frame does not retry indefinitely.
                    previewFailed = true;
                    previewDirty = false;
                    preparedAreaWidth = areaWidth;
                    preparedAreaHeight = areaHeight;
                    status = "Cannot render preview";
                }
            }

            // A previously prepared bitmap may be larger than the viewport
            // while a window is being dragged smaller. Never paint it over
            // the footer, taskbar or another window before mouse release.
            if (previewBitmap == null || previewWidth <= 0 || previewHeight <= 0 ||
                previewWidth > areaWidth || previewHeight > areaHeight)
                return;

            int drawX = x + (width - previewWidth) / 2;
            int drawY = y + (height - previewHeight) / 2;
            canvas.DrawImage(previewBitmap, drawX, drawY);
        }

        private void RenderFooter(Canvas canvas)
        {
            int x = Window.X + 10;
            int y = Window.Y + Window.Height - FooterHeight - 6;
            int width = Window.Width - 20;
            UiPainter.RoundedPanel(canvas, x, y, width, FooterHeight, UiMetrics.ButtonRadius, Toolbar, Border);
            UiPainter.RoundedFill(canvas, x + 9, y + 11, 7, 7, 3, SystemTheme.Accent);
            ModernFontAtlas.DrawTextClipped(canvas, status, x + 22, y + 8,
                System.Math.Max(20, width - 30), ModernFontSize.Small, Muted, Toolbar);
        }

        private int GetViewportWidth()
        {
            return System.Math.Max(1, Window.Width - 20);
        }

        private int GetViewportHeight()
        {
            // Never let the preview overlap the footer on short desktops.
            return System.Math.Max(1, Window.Height - 132);
        }

        private void ChangeZoom(int delta)
        {
            if (sourcePixels == null)
                return;

            fitToWindow = false;
            zoomPercent = System.Math.Max(25, System.Math.Min(300, zoomPercent + delta));
            previewDirty = true;
            status = "Zoom changed";
        }

        private void RotateClockwise()
        {
            if (sourcePixels == null)
                return;

            rotation = (rotation + 1) & 3;
            previewDirty = true;
            status = "Rotated 90 degrees";
        }

        private void ReloadImage()
        {
            if (string.IsNullOrEmpty(currentPath))
            {
                status = "No file to reload";
                return;
            }

            LoadImage(currentPath, false);
        }

        private void NavigateSibling(int delta)
        {
            if (siblingCount <= 1 || siblingIndex < 0 || (delta != -1 && delta != 1))
            {
                status = "No adjacent image";
                return;
            }

            // A FAT32 entry may disappear or become unreadable after the
            // directory was scanned. Do not trap Left/Right on that one bad
            // entry forever: try each *other* sibling at most once.
            int next = siblingIndex;
            int attempts = siblingCount - 1;
            for (int i = 0; i < attempts; i++)
            {
                next += delta;
                if (next < 0)
                    next = siblingCount - 1;
                else if (next >= siblingCount)
                    next = 0;

                string candidate = siblingImages[next];
                if (string.IsNullOrEmpty(candidate))
                    continue;

                LoadImage(candidate, false);
                // LoadImage commits currentPath only after a successful decode.
                // On failure the previous image and sibling index stay intact.
                if (string.Equals(currentPath, candidate, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            status = "No available adjacent image";
        }

        private void LoadImage(string path, bool rebuildSiblings)
        {
            path = (path ?? string.Empty).Trim().Replace('\\', '/');
            if (string.IsNullOrEmpty(path))
            {
                status = "Image file not found";
                return;
            }

            try
            {
                // Image navigation bypasses File Manager's OpenEntry gate.
                // Repeat the same session ACL checks for each sibling and
                // reload; a cached directory listing is not authorization.
                if (!CanReadImageInSession(path))
                {
                    status = "Image access denied";
                    return;
                }

                // Even the existence check can fail on a removed FAT32 volume.
                // Keep the previously decoded image when opening a bad sibling.
                if (!File.Exists(path))
                {
                    status = "Image file not found";
                    return;
                }

                // Cosmos decoders allocate their full pixel arrays internally.
                // Reject oversized or malformed dimensions before decoding so
                // a crafted FAT32 image cannot exhaust the desktop heap.
                bool photo = global::ZonderqOS.GUI.PngLoader.IsPhotoPath(path);
                if (IsImagePath(path) && !photo &&
                    !ImageHeaderGuard.IsSafeToDecode(path,
                        path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)))
                {
                    status = "Invalid image or file too large";
                    return;
                }

                int[] pixels;
                int width;
                int height;

                if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    if (!global::ZonderqOS.GUI.PngLoader.TryLoad(path, out width, out height, out pixels))
                    {
                        status = "Invalid PNG image";
                        return;
                    }
                }
                else if (path.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase))
                {
                    CosmosBitmap image = new CosmosBitmap(path);
                    width = image.Width;
                    height = image.Height;
                    pixels = image.RawData;
                }
                else if (photo)
                {
                    if (!global::ZonderqOS.GUI.PngLoader.TryLoadPhoto(path, out width, out height, out pixels, out string photoError))
                    {
                        status = photoError ?? "Invalid image";
                        return;
                    }
                }
                else
                {
                    status = "Supported formats: PNG, JPEG, GIF, WebP and BMP";
                    return;
                }

                if (width <= 0 || height <= 0 || pixels == null ||
                    (long)width * height > pixels.Length)
                {
                    status = "Invalid image";
                    return;
                }

                // Finish all potentially throwing path operations before
                // committing the new image. A failed decode/navigation must
                // not blank a previously valid image or corrupt its title.
                string name = Path.GetFileName(path);
                if (string.IsNullOrEmpty(name))
                    name = path;

                sourcePixels = pixels;
                sourceWidth = width;
                sourceHeight = height;
                currentPath = path;
                displayName = name;
                Window.Title = "Photos - " + displayName;

                // A mouse-held toolbar navigation must never display pixels
                // from the previous file while the new preview is pending.
                previewBitmap = null;
                previewWidth = 0;
                previewHeight = 0;
                previewFailed = false;
                rotation = 0;
                zoomPercent = 100;
                fitToWindow = true;
                previewDirty = true;
                preparedAreaWidth = -1;
                preparedAreaHeight = -1;
                status = "Image loaded";

                if (rebuildSiblings || siblingCount == 0 || !IsCurrentDirectoryInSiblingList())
                    RebuildSiblingList(path);
                else
                    FindSiblingIndex(path);
            }
            catch (Exception ex)
            {
                // The current image remains usable after a corrupt file,
                // permission error or transient FAT32 read failure.
                status = "Image error: " + ex.Message;
            }
        }

        private static bool CanReadImageInSession(string path)
        {
            if (!SecurityContext.IsAuthenticated ||
                string.IsNullOrEmpty(SecurityContext.CurrentUser) ||
                !FileClipboard.IsSafeAbsolutePath(path))
                return false;

            string directory = Path.GetDirectoryName(path);
            return !string.IsNullOrEmpty(directory) &&
                   PermissionManager.CanRead(directory, SecurityContext.CurrentUser) &&
                   PermissionManager.CanRead(path, SecurityContext.CurrentUser);
        }

        private bool IsCurrentDirectoryInSiblingList()
        {
            if (siblingCount <= 0 || string.IsNullOrEmpty(currentPath))
                return false;

            string currentDirectory = Path.GetDirectoryName(currentPath) ?? string.Empty;
            string siblingDirectory = Path.GetDirectoryName(siblingImages[0]) ?? string.Empty;
            // FAT32 paths are case-insensitive, including their directory names.
            return string.Equals(currentDirectory, siblingDirectory, StringComparison.OrdinalIgnoreCase);
        }

        private void RebuildSiblingList(string path)
        {
            for (int i = 0; i < siblingImages.Length; i++)
                siblingImages[i] = null;
            siblingCount = 0;
            siblingIndex = -1;

            try
            {
                string directory = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(directory) || !CanReadImageInSession(path) ||
                    !Directory.Exists(directory))
                    return;

                string[] files = Directory.GetFiles(directory);
                bool currentFound = false;
                for (int i = 0; i < files.Length && siblingCount < MaxSiblingImages; i++)
                {
                    string file = (files[i] ?? string.Empty).Replace('\\', '/');
                    if (!IsImagePath(file) || !CanReadImageInSession(file))
                        continue;
                    if (string.Equals(file, path, StringComparison.OrdinalIgnoreCase))
                        currentFound = true;
                    siblingImages[siblingCount++] = file;
                }

                // The directory may contain thousands of images. The capped
                // sibling list must still include the image actually opened,
                // otherwise Left/Right navigation is silently disabled.
                if (!currentFound && IsImagePath(path))
                {
                    if (siblingCount == MaxSiblingImages)
                        siblingImages[siblingCount - 1] = path;
                    else
                        siblingImages[siblingCount++] = path;
                }

                FindSiblingIndex(path);
            }
            catch
            {
                siblingCount = 0;
                siblingIndex = -1;
            }
        }

        private void FindSiblingIndex(string path)
        {
            siblingIndex = -1;
            for (int i = 0; i < siblingCount; i++)
            {
                if (string.Equals(siblingImages[i], path, StringComparison.OrdinalIgnoreCase))
                {
                    siblingIndex = i;
                    return;
                }
            }
        }

        private static bool IsImagePath(string path)
        {
            return !string.IsNullOrEmpty(path) &&
                   (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase) ||
                    global::ZonderqOS.GUI.PngLoader.IsPhotoPath(path));
        }

        private void PreparePreview(int areaWidth, int areaHeight)
        {
            if (sourcePixels == null || sourceWidth <= 0 || sourceHeight <= 0)
                return;

            areaWidth = System.Math.Max(1, areaWidth);
            areaHeight = System.Math.Max(1, areaHeight);

            int rotatedWidth = (rotation & 1) == 0 ? sourceWidth : sourceHeight;
            int rotatedHeight = (rotation & 1) == 0 ? sourceHeight : sourceWidth;

            int fitWidth;
            int fitHeight;
            if ((long)rotatedWidth * areaHeight > (long)rotatedHeight * areaWidth)
            {
                fitWidth = areaWidth;
                fitHeight = System.Math.Max(1, (int)((long)rotatedHeight * areaWidth / rotatedWidth));
            }
            else
            {
                fitHeight = areaHeight;
                fitWidth = System.Math.Max(1, (int)((long)rotatedWidth * areaHeight / rotatedHeight));
            }

            int targetWidth = fitToWindow
                ? fitWidth
                : System.Math.Max(1, (int)((long)fitWidth * zoomPercent / 100L));
            int targetHeight = fitToWindow
                ? fitHeight
                : System.Math.Max(1, (int)((long)fitHeight * zoomPercent / 100L));

            if (targetWidth > MaxPreviewWidth || targetHeight > MaxPreviewHeight)
            {
                if ((long)targetWidth * MaxPreviewHeight > (long)targetHeight * MaxPreviewWidth)
                {
                    targetHeight = System.Math.Max(1, (int)((long)targetHeight * MaxPreviewWidth / targetWidth));
                    targetWidth = MaxPreviewWidth;
                }
                else
                {
                    targetWidth = System.Math.Max(1, (int)((long)targetWidth * MaxPreviewHeight / targetHeight));
                    targetHeight = MaxPreviewHeight;
                }
            }

            // A zoomed image can exceed the viewport. Draw a centered crop
            // instead of letting Canvas.DrawImage overwrite other windows or
            // the footer. Only allocate the visible pixel rectangle.
            int visibleWidth = System.Math.Min(targetWidth, areaWidth);
            int visibleHeight = System.Math.Min(targetHeight, areaHeight);
            int cropX = (targetWidth - visibleWidth) / 2;
            int cropY = (targetHeight - visibleHeight) / 2;

            // Drop previous scaled bitmap before allocating a new one so two full
            // preview buffers do not overlap on the heap during resize/zoom.
            previewBitmap = null;
            previewWidth = 0;
            previewHeight = 0;

            CosmosBitmap preview = new CosmosBitmap(visibleWidth, visibleHeight, ColorDepth.ColorDepth32);
            int[] destination = preview.RawData;
            if (destination == null || (long)destination.Length < (long)visibleWidth * visibleHeight)
            {
                previewFailed = true;
                previewDirty = false;
                preparedAreaWidth = areaWidth;
                preparedAreaHeight = areaHeight;
                status = "Cannot render preview";
                return;
            }

            if (sharedRxMapScratch == null || sharedRxMapScratch.Length < visibleWidth)
                sharedRxMapScratch = new int[System.Math.Max(MaxPreviewWidth, visibleWidth)];
            rxMapScratch = sharedRxMapScratch;

            for (int dx = 0; dx < visibleWidth; dx++)
            {
                int rx = (int)((long)(dx + cropX) * rotatedWidth / targetWidth);
                if (rx >= rotatedWidth) rx = rotatedWidth - 1;
                rxMapScratch[dx] = rx;
            }

            int background = ViewBackground.ToArgb();
            for (int dy = 0; dy < visibleHeight; dy++)
            {
                int ry = (int)((long)(dy + cropY) * rotatedHeight / targetHeight);
                if (ry >= rotatedHeight) ry = rotatedHeight - 1;
                int row = dy * visibleWidth;

                for (int dx = 0; dx < visibleWidth; dx++)
                {
                    int rx = rxMapScratch[dx];

                    int sx;
                    int sy;
                    if (rotation == 0)
                    {
                        sx = rx;
                        sy = ry;
                    }
                    else if (rotation == 1)
                    {
                        sx = ry;
                        sy = sourceHeight - 1 - rx;
                    }
                    else if (rotation == 2)
                    {
                        sx = sourceWidth - 1 - rx;
                        sy = sourceHeight - 1 - ry;
                    }
                    else
                    {
                        sx = sourceWidth - 1 - ry;
                        sy = rx;
                    }

                    int argb = sourcePixels[sy * sourceWidth + sx];
                    destination[row + dx] = CompositeOnBackground(argb, background);
                }
            }

            previewBitmap = preview;
            previewWidth = visibleWidth;
            previewHeight = visibleHeight;
            preparedAreaWidth = areaWidth;
            preparedAreaHeight = areaHeight;
            previewDirty = false;
            previewFailed = false;
        }

        private static int CompositeOnBackground(int foreground, int background)
        {
            int alpha = (int)((uint)foreground >> 24);
            if (alpha >= 255)
                return foreground;
            if (alpha <= 0)
                return background;

            int inverse = 255 - alpha;
            int fr = (foreground >> 16) & 255;
            int fg = (foreground >> 8) & 255;
            int fb = foreground & 255;
            int br = (background >> 16) & 255;
            int bg = (background >> 8) & 255;
            int bb = background & 255;

            int r = (fr * alpha + br * inverse) / 255;
            int g = (fg * alpha + bg * inverse) / 255;
            int b = (fb * alpha + bb * inverse) / 255;
            return unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
        }
    }
}
