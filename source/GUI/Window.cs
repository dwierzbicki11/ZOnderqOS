using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Graphics.Fonts;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI
{
    public class Window : Widget
    {
        public string Title { get; set; }
        public List<Widget> Children { get; } = new List<Widget>();
        public bool IsMaximized { get; private set; }
        public bool IsMinimized { get; private set; }
        private bool isActive;
        private float focusProgress;
        private int openingFrames = 8;
        public bool IsActive
        {
            get => isActive;
            set
            {
                if (isActive == value)
                    return;
                isActive = value;
                if (!value)
                {
                    // A release can be delivered to a different window after
                    // focus switches. Do not resume an old drag/resize when
                    // this window is activated again.
                    lastTitleClickTimestamp = 0;
                    dragging = false;
                    resizing = false;
                    resizeMode = 0;
                    hoveredResizeMode = 0;
                    hoveredControl = 0;
                }
                UiAnimator.RequestFrames();
            }
        }
        public System.Action CloseAction { get; set; }

        private int restoreX, restoreY, restoreWidth, restoreHeight;
        private static int desktopWidth, desktopHeight;
        private int observedDesktopWidth, observedDesktopHeight;
        private bool dragging;
        private int dragOffsetX, dragOffsetY;
        private int hoveredControl;

        private bool resizing;
        private int resizeMode;
        private int hoveredResizeMode;
        private int resizeStartMouseX, resizeStartMouseY;
        private int resizeStartX, resizeStartY, resizeStartWidth, resizeStartHeight;
        private long lastTitleClickTimestamp;
        private int lastTitleClickX, lastTitleClickY;

        private const int TitleBarHeight = UiMetrics.HeaderHeight;
        private const int ButtonSize = 30;
        private const int ButtonTop = 4;
        private const int RightPadding = 4;
        private const int ResizeBorder = 6;
        private const int MinWidth = UiMetrics.MinimumWindowWidth;
        private const int MinHeight = UiMetrics.MinimumWindowHeight;

        private const int ResizeLeft = 1;
        private const int ResizeRight = 2;
        private const int ResizeTop = 4;
        private const int ResizeBottom = 8;

        // On very small firmware framebuffers, three 30px caption buttons
        // would extend to the left of the window. Keep Close first, then
        // Maximize and Minimize only when each complete button fits.
        private int VisibleCaptionControls()
        {
            // A 38px caption cannot fit on a shorter desktop. In that
            // case do not expose clickable controls outside the window.
            if (Height < TitleBarHeight)
                return 0;
            int usableWidth = Width - RightPadding;
            return usableWidth < ButtonSize ? 0 :
                System.Math.Min(3, usableWidth / ButtonSize);
        }

        public static void ConfigureDesktop(int width, int height)
        {
            desktopWidth = width;
            desktopHeight = height;
        }

        // Keyboard events can arrive before the first Render/ContainsPoint
        // after a display-mode change. Let app layout code synchronize the
        // window before calculating visible controls or acting on a selection.
        public void EnsureDesktopBounds()
        {
            SyncDesktopBounds();
        }

        public Window(int x, int y, int width, int height, string title) : base(x, y, width, height)
        {
            Title = title;
            // Application defaults can be larger than the actual framebuffer
            // (Settings 1080x720, Calculator 500x690). Fit the initial window
            // before creating child controls so click coordinates stay aligned.
            // Never invent a display resolution: this is only a GUI layout cap.
            ConstrainToDesktop();
            observedDesktopWidth = desktopWidth;
            observedDesktopHeight = desktopHeight;
            UiAnimator.RequestFrames();
        }

        // Keep the whole caption and client area on the usable desktop.
        // Also used when restoring a window after the display mode changes.
        private void ConstrainToDesktop()
        {
            if (desktopWidth <= 0 || desktopHeight <= 0)
                return;

            // Leave breathing room on HD+; on 800x600 use all available pixels.
            int margin = desktopWidth >= 1000 && desktopHeight >= 700 ? 12 : 0;
            int availableWidth = System.Math.Max(1, desktopWidth - margin * 2);
            int availableHeight = System.Math.Max(1, desktopHeight - margin * 2);
            int minW = System.Math.Min(MinWidth, availableWidth);
            int minH = System.Math.Min(MinHeight, availableHeight);

            Width = System.Math.Max(minW, System.Math.Min(Width, availableWidth));
            Height = System.Math.Max(minH, System.Math.Min(Height, availableHeight));
            int x = System.Math.Max(margin, System.Math.Min(X, desktopWidth - Width - margin));
            int y = System.Math.Max(margin, System.Math.Min(Y, desktopHeight - Height - margin));
            MoveTo(x, y);
        }

        // Reflow existing windows only when the real desktop dimensions change.
        // Normal windows are clamped; maximized windows follow the new bounds.
        private void SyncDesktopBounds()
        {
            if (observedDesktopWidth == desktopWidth && observedDesktopHeight == desktopHeight)
                return;

            observedDesktopWidth = desktopWidth;
            observedDesktopHeight = desktopHeight;

            // A resize/drag started in the previous display mode holds old
            // screen coordinates. Cancel it before applying new bounds;
            // otherwise the next mouse-move can put the window off-screen.
            dragging = false;
            resizing = false;
            resizeMode = 0;
            hoveredResizeMode = 0;
            hoveredControl = 0;
            lastTitleClickTimestamp = 0;
            if (desktopWidth <= 0 || desktopHeight <= 0)
                return;

            if (IsMaximized)
            {
                MoveTo(0, 0);
                Width = desktopWidth;
                Height = desktopHeight;
            }
            else
            {
                ConstrainToDesktop();
            }

            UiAnimator.RequestFrames();
        }

        public void AddChild(Widget widget)
        {
            widget.X += X;
            widget.Y += Y;
            Children.Add(widget);
        }

        public void ClearChildren()
        {
            for (int i = 0; i < Children.Count; i++)
            {
                if (Children[i] is Button btn)
                {
                    btn.OnClick = null;
                }
            }
            Children.Clear();
        }

        private void MoveTo(int newX, int newY)
        {
            int dx = newX - X;
            int dy = newY - Y;
            if (dx == 0 && dy == 0)
                return;

            X = newX;
            Y = newY;
            for (int i = 0; i < Children.Count; i++)
            {
                Children[i].X += dx;
                Children[i].Y += dy;
            }
        }

        public void Minimize()
        {
            dragging = false;
            resizing = false;
            hoveredControl = 0;
            hoveredResizeMode = 0;
            // A quick taskbar restore must not reuse the title-bar click
            // from before minimization as the first half of a double-click.
            lastTitleClickTimestamp = 0;
            IsMinimized = true;
            Visible = false;
            IsActive = false;
        }

        public void RestoreFromMinimized()
        {
            dragging = false;
            resizing = false;
            resizeMode = 0;
            hoveredResizeMode = 0;
            hoveredControl = 0;
            lastTitleClickTimestamp = 0;
            IsMinimized = false;
            Visible = true;
            if (IsMaximized && desktopWidth > 0 && desktopHeight > 0)
            {
                MoveTo(0, 0);
                Width = desktopWidth;
                Height = desktopHeight;
            }
            else
            {
                ConstrainToDesktop();
            }
            observedDesktopWidth = desktopWidth;
            observedDesktopHeight = desktopHeight;
            openingFrames = 8;
            UiAnimator.RequestFrames();
        }

        public void ToggleMinimize()
        {
            if (IsMinimized)
                RestoreFromMinimized();
            else
                Minimize();
        }

        public void ToggleMaximize()
        {
            if (IsMinimized)
            {
                RestoreFromMinimized();
                return;
            }

            SyncDesktopBounds();
            dragging = false;
            resizing = false;
            hoveredResizeMode = 0;

            if (!IsMaximized)
            {
                if (desktopWidth <= 0 || desktopHeight <= 0)
                    return;

                ConstrainToDesktop();
                restoreX = X;
                restoreY = Y;
                restoreWidth = Width;
                restoreHeight = Height;
                MoveTo(0, 0);
                Width = desktopWidth;
                Height = desktopHeight;
                IsMaximized = true;
            }
            else
            {
                MoveTo(restoreX, restoreY);
                Width = restoreWidth;
                Height = restoreHeight;
                IsMaximized = false;
                ConstrainToDesktop();
            }
        }

        public bool ContainsPoint(int mouseX, int mouseY)
        {
            if (!Visible || IsMinimized)
                return false;

            // Input hit-testing can precede the first render after a mode
            // change. Reflow here so focus and clicks use the new framebuffer
            // bounds instead of a stale rectangle from the previous mode.
            SyncDesktopBounds();
            return mouseX >= X && mouseX < X + Width &&
                mouseY >= Y && mouseY < Y + Height;
        }

        public void HandleMouse(int mouseX, int mouseY, bool isClicked, bool wasClicked)
        {
            if (!Visible || IsMinimized)
                return;

            SyncDesktopBounds();

            // A modal overlay can consume the release of a title-bar drag or
            // edge resize. A later fresh press must start a NEW gesture,
            // not continue moving/resizing the window from stale coordinates.
            // A normal held press (wasClicked == true) keeps its gesture.
            if (isClicked && !wasClicked && (dragging || resizing))
            {
                dragging = false;
                resizing = false;
                resizeMode = 0;
                lastTitleClickTimestamp = 0;
            }

            int visibleControls = VisibleCaptionControls();
            int closeX = X + Width - RightPadding - ButtonSize;
            int maximizeX = closeX - ButtonSize;
            int minimizeX = maximizeX - ButtonSize;
            bool inControlsY = mouseY >= Y + ButtonTop && mouseY < Y + ButtonTop + ButtonSize;

            int previousHoveredControl = hoveredControl;
            hoveredControl = 0;
            if (inControlsY && mouseX >= X && mouseX < X + Width)
            {
                if (visibleControls >= 1 && mouseX >= closeX && mouseX < closeX + ButtonSize)
                    hoveredControl = 3;
                else if (visibleControls >= 2 && mouseX >= maximizeX && mouseX < maximizeX + ButtonSize)
                    hoveredControl = 2;
                else if (visibleControls >= 3 && mouseX >= minimizeX && mouseX < minimizeX + ButtonSize)
                    hoveredControl = 1;
            }

            if (previousHoveredControl != hoveredControl)
                UiAnimator.RequestFrames();
            hoveredResizeMode = hoveredControl == 0 && !IsMaximized
                ? GetResizeMode(mouseX, mouseY)
                : 0;

            if (!isClicked)
            {
                dragging = false;
                resizing = false;
                resizeMode = 0;
                return;
            }

            if (resizing)
            {
                ApplyResize(mouseX, mouseY);
                return;
            }

            if (dragging)
            {
                if (IsMaximized)
                {
                    // A maximized window can be pulled down by its caption.
                    // Wait for an actual drag so a normal click or a
                    // double-click still toggles maximize without a jump.
                    int movedX = mouseX - (X + dragOffsetX);
                    int movedY = mouseY - (Y + dragOffsetY);
                    if (System.Math.Abs(movedX) <= 6 && System.Math.Abs(movedY) <= 6)
                        return;

                    int maximizedWidth = Width;
                    int pressedOffsetX = dragOffsetX;
                    int pressedOffsetY = dragOffsetY;
                    ToggleMaximize();
                    if (IsMaximized)
                        return;

                    // Preserve the pointer's horizontal fraction of the
                    // caption after restoring the smaller window. Otherwise
                    // a drag from the right side teleports the window.
                    dragOffsetX = System.Math.Max(0, System.Math.Min(Width - 1,
                        (int)((long)pressedOffsetX * Width / System.Math.Max(1, maximizedWidth))));
                    dragOffsetY = System.Math.Max(0, System.Math.Min(TitleBarHeight - 1, pressedOffsetY));
                    dragging = true;
                    lastTitleClickTimestamp = 0;
                }

                if (!IsMaximized)
                {
                    int newX = mouseX - dragOffsetX;
                    int newY = mouseY - dragOffsetY;
                    // Moving the window is a drag, not the first click
                    // of a future title-bar double-click.
                    if (newX != X || newY != Y)
                        lastTitleClickTimestamp = 0;
                    // Dragging must respect the same desktop inset as
                    // construction and restore, including the taskbar-free
                    // work area. Otherwise a window jumps into the margin
                    // and is moved back on the next desktop reflow.
                    int margin = desktopWidth >= 1000 && desktopHeight >= 700 ? 12 : 0;
                    int maxX = System.Math.Max(margin, desktopWidth - Width - margin);
                    int maxY = System.Math.Max(margin, desktopHeight - Height - margin);
                    MoveTo(System.Math.Max(margin, System.Math.Min(newX, maxX)),
                        System.Math.Max(margin, System.Math.Min(newY, maxY)));
                }
                return;
            }

            if (wasClicked)
                return;

            // Caption buttons and resize handles are separate gestures.
            // They must not prime a later title-bar double-click.
            if (hoveredControl != 0 || hoveredResizeMode != 0)
                lastTitleClickTimestamp = 0;

            if (hoveredControl == 1)
            {
                Minimize();
                return;
            }
            if (hoveredControl == 2)
            {
                ToggleMaximize();
                return;
            }
            if (hoveredControl == 3)
            {
                CloseAction?.Invoke();
                return;
            }

            if (hoveredResizeMode != 0)
            {
                BeginResize(mouseX, mouseY, hoveredResizeMode);
                return;
            }

            // A short window has no painted caption; clicks in the
            // theoretical 38px strip outside its bounds cannot start a drag.
            bool inTitle = Height >= TitleBarHeight &&
                mouseY >= Y && mouseY < Y + TitleBarHeight && mouseY < Y + Height &&
                mouseX >= X && mouseX < X + Width;
            int controlsLeft = X + Width - RightPadding - visibleControls * ButtonSize;
            if (!inTitle || (visibleControls > 0 && mouseX >= controlsLeft))
            {
                lastTitleClickTimestamp = 0;
                return;
            }

            // Frame counts are not elapsed time: a slow disk operation or
            // rendering stall must not turn two distant clicks into a double-click.
            long now = Stopwatch.GetTimestamp();
            long elapsed = now - lastTitleClickTimestamp;
            bool doubleClick = lastTitleClickTimestamp > 0 && elapsed >= 0 &&
                elapsed <= Stopwatch.Frequency / 2 &&
                System.Math.Abs(mouseX - lastTitleClickX) <= 12 &&
                System.Math.Abs(mouseY - lastTitleClickY) <= 12;
            lastTitleClickTimestamp = now;
            lastTitleClickX = mouseX;
            lastTitleClickY = mouseY;
            if (doubleClick)
            {
                lastTitleClickTimestamp = 0;
                ToggleMaximize();
                return;
            }

            // Arm caption dragging even while maximized. A release
            // without pointer motion remains an ordinary click.
            dragging = true;
            dragOffsetX = mouseX - X;
            dragOffsetY = mouseY - Y;
        }

        private int GetResizeMode(int mouseX, int mouseY)
        {
            if (mouseX < X || mouseX >= X + Width || mouseY < Y || mouseY >= Y + Height)
                return 0;

            int mode = 0;
            if (mouseX < X + ResizeBorder)
                mode |= ResizeLeft;
            else if (mouseX >= X + Width - ResizeBorder)
                mode |= ResizeRight;

            if (mouseY < Y + ResizeBorder)
                mode |= ResizeTop;
            else if (mouseY >= Y + Height - ResizeBorder)
                mode |= ResizeBottom;

            return mode;
        }

        private void BeginResize(int mouseX, int mouseY, int mode)
        {
            resizing = true;
            resizeMode = mode;
            resizeStartMouseX = mouseX;
            resizeStartMouseY = mouseY;
            resizeStartX = X;
            resizeStartY = Y;
            resizeStartWidth = Width;
            resizeStartHeight = Height;
        }

        private void ApplyResize(int mouseX, int mouseY)
        {
            int dx = mouseX - resizeStartMouseX;
            int dy = mouseY - resizeStartMouseY;
            int newX = resizeStartX;
            int newY = resizeStartY;
            int newWidth = resizeStartWidth;
            int newHeight = resizeStartHeight;

            // Use the same inset for drag, resize and restore. A resize
            // should never push a normal window into the taskbar or past
            // the visible HD+ margin, even when the pointer leaves the edge.
            int margin = desktopWidth >= 1000 && desktopHeight >= 700 ? 12 : 0;
            if ((resizeMode & ResizeLeft) != 0)
            {
                int right = System.Math.Min(desktopWidth - margin, resizeStartX + resizeStartWidth);
                int minWidth = System.Math.Min(MinWidth, System.Math.Max(1, right - margin));
                newX = System.Math.Max(margin, System.Math.Min(resizeStartX + dx, right - minWidth));
                newWidth = right - newX;
            }
            else if ((resizeMode & ResizeRight) != 0)
            {
                int maxWidth = System.Math.Max(1, desktopWidth - margin - resizeStartX);
                int minWidth = System.Math.Min(MinWidth, maxWidth);
                newWidth = System.Math.Max(minWidth, System.Math.Min(resizeStartWidth + dx, maxWidth));
            }

            if ((resizeMode & ResizeTop) != 0)
            {
                int bottom = System.Math.Min(desktopHeight - margin, resizeStartY + resizeStartHeight);
                int minHeight = System.Math.Min(MinHeight, System.Math.Max(1, bottom - margin));
                newY = System.Math.Max(margin, System.Math.Min(resizeStartY + dy, bottom - minHeight));
                newHeight = bottom - newY;
            }
            else if ((resizeMode & ResizeBottom) != 0)
            {
                int maxHeight = System.Math.Max(1, desktopHeight - margin - resizeStartY);
                int minHeight = System.Math.Min(MinHeight, maxHeight);
                newHeight = System.Math.Max(minHeight, System.Math.Min(resizeStartHeight + dy, maxHeight));
            }

            MoveTo(newX, newY);
            Width = newWidth;
            Height = newHeight;
        }

        public override void Render(Canvas canvas)
        {
            if (!Visible || IsMinimized)
                return;

            SyncDesktopBounds();
            focusProgress = UiAnimator.Approach(focusProgress, IsActive ? 1f : 0f, 0.22f);
            Color inactiveBar = SystemTheme.IsLightTheme
                ? Color.FromArgb(220, 227, 236)
                : Color.FromArgb(18, 23, 30);
            Color activeBar = UiAnimator.Blend(UiPalette.WindowTitlebar, UiPalette.AccentSoft, 0.32f);
            Color border = UiAnimator.Blend(UiPalette.WindowBorder, UiPalette.AccentBorder, focusProgress);
            Color titleBar = UiAnimator.Blend(inactiveBar, activeBar, focusProgress);
            Color titleText = UiAnimator.Blend(UiPalette.TextMuted, UiPalette.Text, focusProgress);

            if (!IsMaximized)
                UiPainter.Shadow(canvas, X, Y, Width, Height, UiMetrics.WindowRadius);

            UiPainter.RoundedPanel(canvas, X, Y, Width, Height,
                IsMaximized ? 0 : UiMetrics.WindowRadius, UiPalette.WindowBackground, border);
            // On exceptionally small firmware modes, the normal 38px
            // caption is taller than the entire window. Do not submit
            // negative or off-window title rectangles to the framebuffer.
            if (Width >= 3 && Height >= TitleBarHeight)
            {
                if (IsMaximized)
                    canvas.DrawFilledRectangle(titleBar, X + 1, Y + 1, Width - 2, TitleBarHeight - 1);
                else
                    UiPainter.RoundedTop(canvas, X + 1, Y + 1, Width - 2,
                        TitleBarHeight - 1, UiMetrics.WindowRadius - 1, titleBar);
            }

            if (openingFrames > 0)
                openingFrames--;
            if (focusProgress > 0f && Width > 24 && Height >= 4)
            {
                int barMargin = IsMaximized ? 0 : 12;
                int barWidth = Width - barMargin * 2;
                canvas.DrawFilledRectangle(UiPalette.Accent, X + barMargin, Y + 1,
                    System.Math.Max(1, barWidth), 2);
            }

            if (Width >= 3 && Height > TitleBarHeight)
                canvas.DrawLine(IsActive ? UiPalette.Border : inactiveBar, X + 1, Y + TitleBarHeight,
                    X + Width - 2, Y + TitleBarHeight);
            int visibleControls = VisibleCaptionControls();
            int titleWidth = Width - visibleControls * ButtonSize - 28;
            if (Height >= TitleBarHeight && titleWidth > 0)
            {
                int titleLead = Width >= 180 ? 28 : 14;
                int titleDrawW = titleLead == 28 ? System.Math.Max(1, titleWidth - 14) : titleWidth;
                if (titleLead == 28)
                {
                    // Subtle active/inactive window indicator pill on left of title
                    Color pillColor = IsActive ? UiPalette.Accent : UiPalette.TextMuted;
                    UiPainter.RoundedFill(canvas, X + 12, Y + 14, 8, 10, 4, pillColor);
                }
                UiTypography.Heading(canvas, Title, X + titleLead, Y + 7,
                    titleDrawW, titleText, titleBar);
            }

            int closeX = X + Width - RightPadding - ButtonSize;
            int maximizeX = closeX - ButtonSize;
            int minimizeX = maximizeX - ButtonSize;
            int buttonY = Y + ButtonTop;

            if (visibleControls >= 3)
            {
                DrawCaptionButton(canvas, minimizeX, buttonY, 1, titleBar);
                Color minFg = hoveredControl == 1 ? UiPalette.Text : titleText;
                canvas.DrawFilledRectangle(minFg, minimizeX + 10, buttonY + 16, 10, 2);
            }

            if (visibleControls >= 2)
            {
                DrawCaptionButton(canvas, maximizeX, buttonY, 2, titleBar);
                if (IsMaximized)
                {
                    canvas.DrawRectangle(titleText, maximizeX + 11, buttonY + 9, 9, 8);
                    canvas.DrawRectangle(titleText, maximizeX + 9, buttonY + 12, 9, 8);
                }
                else
                {
                    canvas.DrawRectangle(titleText, maximizeX + 9, buttonY + 10, 11, 10);
                    canvas.DrawLine(titleText, maximizeX + 9, buttonY + 11, maximizeX + 19, buttonY + 11);
                }
            }

            if (visibleControls >= 1)
            {
                DrawCaptionButton(canvas, closeX, buttonY, 3, titleBar);
                Color closeFg = hoveredControl == 3
                    ? Color.White
                    : (IsActive ? (SystemTheme.IsLightTheme ? Color.FromArgb(164, 42, 52) : Color.FromArgb(242, 134, 142)) : titleText);
                canvas.DrawLine(closeFg, closeX + 10, buttonY + 10, closeX + 19, buttonY + 19);
                canvas.DrawLine(closeFg, closeX + 11, buttonY + 10, closeX + 19, buttonY + 18);
                canvas.DrawLine(closeFg, closeX + 19, buttonY + 10, closeX + 10, buttonY + 19);
                canvas.DrawLine(closeFg, closeX + 18, buttonY + 10, closeX + 10, buttonY + 18);
            }

            if (!IsMaximized && hoveredResizeMode != 0)
                DrawResizeHint(canvas, hoveredResizeMode);

            for (int i = 0; i < Children.Count; i++)
                Children[i].Render(canvas);
        }

        private void DrawResizeHint(Canvas canvas, int mode)
        {
            Color hint = SystemTheme.Accent;
            if ((mode & ResizeLeft) != 0)
                canvas.DrawFilledRectangle(hint, X, Y + 8, 2, System.Math.Max(1, Height - 16));
            if ((mode & ResizeRight) != 0)
                canvas.DrawFilledRectangle(hint, X + Width - 2, Y + 8, 2, System.Math.Max(1, Height - 16));
            if ((mode & ResizeTop) != 0)
                canvas.DrawFilledRectangle(hint, X + 8, Y, System.Math.Max(1, Width - 16), 2);
            if ((mode & ResizeBottom) != 0)
                canvas.DrawFilledRectangle(hint, X + 8, Y + Height - 2, System.Math.Max(1, Width - 16), 2);
        }

        private void DrawCaptionButton(Canvas canvas, int x, int y, int control, Color titleBar)
        {
            int px = x + 2;
            int py = y + 2;
            int size = ButtonSize - 4;
            bool isHover = hoveredControl == control;

            if (isHover)
            {
                Color hover = control == 3
                    ? Color.FromArgb(196, 52, 62)
                    : SystemTheme.AccentSoft;
                Color edge = control == 3
                    ? Color.FromArgb(228, 86, 94)
                    : SystemTheme.AccentBorder;

                UiPainter.RoundedPanel(canvas, px, py, size, size, 7, hover, edge);
                return;
            }

            // Subtle sculpted resting pill for modern Plasma 6 / Fluent caption controls
            Color restBg = control == 3 && IsActive
                ? (SystemTheme.IsLightTheme ? Color.FromArgb(244, 224, 227) : Color.FromArgb(52, 28, 34))
                : UiAnimator.Blend(titleBar, SystemTheme.PanelSurface, 0.55f);
            Color restBorder = control == 3 && IsActive
                ? (SystemTheme.IsLightTheme ? Color.FromArgb(222, 176, 182) : Color.FromArgb(92, 46, 54))
                : SystemTheme.Border;
            UiPainter.RoundedPanel(canvas, px, py, size, size, 7, restBg, restBorder);
        }
    }
}
