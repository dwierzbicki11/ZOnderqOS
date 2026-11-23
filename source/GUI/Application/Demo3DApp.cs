using System;
using System.Diagnostics;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI.Graphics3D;
using ZonderqOS.GUI.Icons;

namespace ZonderqOS.GUI.Apps
{
    /// <summary>
    /// 3D Demoscene Studio powered by ZonderqOS SoftwareRenderer3D (Stage 6).
    /// Supports 4 3D models (Cube, Pyramid, Octahedron Diamond, and full triangulated 3D Torus),
    /// 4 rendering pipelines (Wireframe, Flat Shaded, Z-Buffered Lit, Z-Buffered Textured),
    /// interactive mouse rotation, and live FPS / Frame-Time (ms) / Z-Buffer memory diagnostics.
    /// </summary>
    public sealed class Demo3DApp : Application
    {
        private struct Edge
        {
            public int A, B;
            public Edge(int a, int b) { A = a; B = b; }
        }

        private const int ViewportWidth = 448;
        private const int ViewportHeight = 310;

        private int currentShape; // 0: Cube, 1: Pyramid, 2: Diamond, 3: Torus
        private RenderMode3D renderMode = RenderMode3D.ZBufferedTextured;
        private bool isRotating = false;

        private float rotX = 0.45f;
        private float rotY = 0.65f;
        private float rotZ = 0.0f;

        private int lastMouseX = -1;
        private int lastMouseY = -1;
        private bool isDragging;

        private long lastFpsTicks;
        private int frameCount;
        private int currentFps = 60;
        private long toneEndTicks;
        private readonly Action closeCallback;

        private SoftwareRenderer3D renderer;
        private Vertex3D[] vertices;
        private Triangle3D[] faces;
        private Edge[] edges;
        private int[] screenXBuffer = new int[32];
        private int[] screenYBuffer = new int[32];
        private bool sceneDirty = true;

        public Demo3DApp(int x, int y, Action onClose) : base("3D Demoscene")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 480, 440, "3D Demoscene Studio");
            Window.CloseAction = Close;
            renderer = new SoftwareRenderer3D(ViewportWidth, ViewportHeight);
            LoadShape(0);
        }

        public override bool NeedsContinuousRedraw => isRotating || isDragging;

        public override void Close()
        {
            isRotating = false;
            isDragging = false;
            ZonderqOS.Hardware.Speaker.Stop();
            renderer = null;
            vertices = null;
            faces = null;
            edges = null;
            screenXBuffer = null;
            screenYBuffer = null;
            base.Close();
            closeCallback?.Invoke();
        }

        public override void Update()
        {
            if (isDragging && (Window == null || !Window.Visible || Window.IsMinimized || !Window.IsActive))
                isDragging = false;

            long now = Stopwatch.GetTimestamp();

            if (toneEndTicks > 0 && now >= toneEndTicks)
            {
                ZonderqOS.Hardware.Speaker.Stop();
                toneEndTicks = 0;
            }

            if (isRotating && !isDragging)
            {
                rotX += 0.025f;
                rotY += 0.035f;
                rotZ += 0.015f;
                sceneDirty = true;
            }

            frameCount++;
            long freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000;
            if (lastFpsTicks == 0) lastFpsTicks = now;
            if (now - lastFpsTicks >= freq)
            {
                currentFps = frameCount;
                frameCount = 0;
                lastFpsTicks = now;
            }
        }

        private void PlayTone(ushort freq, int durationMs)
        {
            ZonderqOS.Hardware.Speaker.Tone(freq);
            long clock = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000;
            toneEndTicks = Stopwatch.GetTimestamp() + (clock * durationMs) / 1000;
        }

        private void CycleRenderMode()
        {
            renderMode = (RenderMode3D)(((int)renderMode + 1) % 4);
            sceneDirty = true;
        }

        private void LoadShape(int shape)
        {
            currentShape = shape;
            sceneDirty = true;

            if (shape == 0) // Cube
            {
                vertices = new Vertex3D[]
                {
                    new Vertex3D(-1, -1, -1), new Vertex3D(1, -1, -1), new Vertex3D(1, 1, -1), new Vertex3D(-1, 1, -1),
                    new Vertex3D(-1, -1,  1), new Vertex3D(1, -1,  1), new Vertex3D(1, 1,  1), new Vertex3D(-1, 1,  1)
                };

                edges = new Edge[]
                {
                    new Edge(0,1), new Edge(1,2), new Edge(2,3), new Edge(3,0),
                    new Edge(4,5), new Edge(5,6), new Edge(6,7), new Edge(7,4),
                    new Edge(0,4), new Edge(1,5), new Edge(2,6), new Edge(3,7)
                };

                faces = new Triangle3D[]
                {
                    new Triangle3D(0, 1, 2, Color.FromArgb(64, 143, 204), 0, 0, 1, 0, 1, 1),
                    new Triangle3D(0, 2, 3, Color.FromArgb(64, 143, 204), 0, 0, 1, 1, 0, 1),
                    new Triangle3D(5, 4, 7, Color.FromArgb(235, 65, 65),  0, 0, 1, 0, 1, 1),
                    new Triangle3D(5, 7, 6, Color.FromArgb(235, 65, 65),  0, 0, 1, 1, 0, 1),
                    new Triangle3D(3, 2, 6, Color.FromArgb(60, 200, 100), 0, 0, 1, 0, 1, 1),
                    new Triangle3D(3, 6, 7, Color.FromArgb(60, 200, 100), 0, 0, 1, 1, 0, 1),
                    new Triangle3D(4, 5, 1, Color.FromArgb(240, 195, 45), 0, 0, 1, 0, 1, 1),
                    new Triangle3D(4, 1, 0, Color.FromArgb(240, 195, 45), 0, 0, 1, 1, 0, 1),
                    new Triangle3D(4, 0, 3, Color.FromArgb(245, 55, 150), 0, 0, 1, 0, 1, 1),
                    new Triangle3D(4, 3, 7, Color.FromArgb(245, 55, 150), 0, 0, 1, 1, 0, 1),
                    new Triangle3D(1, 5, 6, Color.FromArgb(90, 205, 240), 0, 0, 1, 0, 1, 1),
                    new Triangle3D(1, 6, 2, Color.FromArgb(90, 205, 240), 0, 0, 1, 1, 0, 1)
                };
            }
            else if (shape == 1) // Pyramid
            {
                vertices = new Vertex3D[]
                {
                    new Vertex3D(-1.1f, -0.8f, -1.1f), new Vertex3D(1.1f, -0.8f, -1.1f),
                    new Vertex3D(1.1f, -0.8f, 1.1f), new Vertex3D(-1.1f, -0.8f, 1.1f),
                    new Vertex3D(0, 1.2f, 0)
                };

                edges = new Edge[]
                {
                    new Edge(0,1), new Edge(1,2), new Edge(2,3), new Edge(3,0),
                    new Edge(0,4), new Edge(1,4), new Edge(2,4), new Edge(3,4)
                };

                faces = new Triangle3D[]
                {
                    new Triangle3D(0, 1, 4, Color.FromArgb(240, 195, 45), 0, 0, 1, 0, 0.5f, 1),
                    new Triangle3D(1, 2, 4, Color.FromArgb(235, 65, 65),  0, 0, 1, 0, 0.5f, 1),
                    new Triangle3D(2, 3, 4, Color.FromArgb(60, 200, 100), 0, 0, 1, 0, 0.5f, 1),
                    new Triangle3D(3, 0, 4, Color.FromArgb(64, 143, 204), 0, 0, 1, 0, 0.5f, 1),
                    new Triangle3D(3, 2, 1, Color.FromArgb(140, 100, 220), 0, 0, 1, 0, 1, 1),
                    new Triangle3D(3, 1, 0, Color.FromArgb(140, 100, 220), 0, 0, 1, 1, 0, 1)
                };
            }
            else if (shape == 2) // Diamond / Octahedron
            {
                vertices = new Vertex3D[]
                {
                    new Vertex3D(0,  1.4f, 0),
                    new Vertex3D(-1.1f, 0, 0), new Vertex3D(0, 0, -1.1f),
                    new Vertex3D(1.1f, 0, 0), new Vertex3D(0, 0,  1.1f),
                    new Vertex3D(0, -1.4f, 0)
                };

                edges = new Edge[]
                {
                    new Edge(0,1), new Edge(0,2), new Edge(0,3), new Edge(0,4),
                    new Edge(1,2), new Edge(2,3), new Edge(3,4), new Edge(4,1),
                    new Edge(5,1), new Edge(5,2), new Edge(5,3), new Edge(5,4)
                };

                faces = new Triangle3D[]
                {
                    new Triangle3D(0, 1, 2, Color.FromArgb(90, 205, 240)),
                    new Triangle3D(0, 2, 3, Color.FromArgb(64, 143, 204)),
                    new Triangle3D(0, 3, 4, Color.FromArgb(140, 100, 220)),
                    new Triangle3D(0, 4, 1, Color.FromArgb(245, 55, 150)),
                    new Triangle3D(5, 2, 1, Color.FromArgb(60, 200, 100)),
                    new Triangle3D(5, 3, 2, Color.FromArgb(240, 195, 45)),
                    new Triangle3D(5, 4, 3, Color.FromArgb(235, 65, 65)),
                    new Triangle3D(5, 1, 4, Color.FromArgb(220, 120, 40))
                };
            }
            else // Full 3D Triangulated Torus (with solid Z-buffered faces and edges)
            {
                const int ringSegs = 10;
                const int tubeSegs = 6;
                vertices = new Vertex3D[ringSegs * tubeSegs];
                edges = new Edge[ringSegs * tubeSegs * 2];
                faces = new Triangle3D[ringSegs * tubeSegs * 2];

                float majorR = 1.05f;
                float minorR = 0.42f;
                int eIdx = 0;
                int fIdx = 0;

                for (int i = 0; i < ringSegs; i++)
                {
                    float uAngle = (i * 6.2831853f) / ringSegs;
                    float cosU = SoftwareRenderer3D.FastCos(uAngle);
                    float sinU = SoftwareRenderer3D.FastSin(uAngle);

                    for (int j = 0; j < tubeSegs; j++)
                    {
                        float vAngle = (j * 6.2831853f) / tubeSegs;
                        float cosV = SoftwareRenderer3D.FastCos(vAngle);
                        float sinV = SoftwareRenderer3D.FastSin(vAngle);

                        float r = majorR + minorR * cosV;
                        int vIdx = i * tubeSegs + j;
                        vertices[vIdx] = new Vertex3D(r * cosU, r * sinU, minorR * sinV);

                        int nextI = (i + 1) % ringSegs;
                        int nextJ = (j + 1) % tubeSegs;
                        int vRight = nextI * tubeSegs + j;
                        int vUp = i * tubeSegs + nextJ;
                        int vDiag = nextI * tubeSegs + nextJ;

                        edges[eIdx++] = new Edge(vIdx, vRight);
                        edges[eIdx++] = new Edge(vIdx, vUp);

                        Color ringColor = (i & 1) == 0
                            ? Color.FromArgb(64, 155, 230)
                            : Color.FromArgb(235, 75, 165);
                        faces[fIdx++] = new Triangle3D(vIdx, vRight, vDiag, ringColor, 0, 0, 1, 0, 1, 1);
                        faces[fIdx++] = new Triangle3D(vIdx, vDiag, vUp, ringColor, 0, 0, 1, 1, 0, 1);
                    }
                }
            }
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

            if (key.Key == ConsoleKeyEx.Spacebar)
            {
                isRotating = !isRotating;
                PlayTone(500, 20);
                return;
            }

            if (key.Key == ConsoleKeyEx.Tab)
            {
                CycleRenderMode();
                PlayTone(600, 20);
                return;
            }

            if (key.Key == ConsoleKeyEx.D1) LoadShape(0);
            else if (key.Key == ConsoleKeyEx.D2) LoadShape(1);
            else if (key.Key == ConsoleKeyEx.D3) LoadShape(2);
            else if (key.Key == ConsoleKeyEx.D4) LoadShape(3);
        }

        public override void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            base.HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked, rightClicked, rightWasClicked);

            if (!Window.Visible || Window.IsMinimized)
                return;

            int contentX = Window.X + 8;
            int contentY = Window.Y + 38;
            int vpX = contentX + 12;
            int vpY = contentY + 10;

            if (leftClicked)
            {
                if (mouseX >= vpX && mouseX < vpX + ViewportWidth && mouseY >= vpY && mouseY < vpY + ViewportHeight)
                {
                    if (leftWasClicked && lastMouseX >= 0 && lastMouseY >= 0)
                    {
                        int dx = mouseX - lastMouseX;
                        int dy = mouseY - lastMouseY;
                        rotY += dx * 0.015f;
                        rotX += dy * 0.015f;
                        isDragging = true;
                        sceneDirty = true;
                    }
                    lastMouseX = mouseX;
                    lastMouseY = mouseY;
                }
            }
            else
            {
                isDragging = false;
                lastMouseX = -1;
                lastMouseY = -1;
            }

            int btnY = contentY + 330;
            int btnH = 26;

            if (leftClicked && !leftWasClicked)
            {
                if (Hit(mouseX, mouseY, contentX + 14, btnY, 74, btnH)) { LoadShape(0); PlayTone(650, 25); return; }
                if (Hit(mouseX, mouseY, contentX + 94, btnY, 74, btnH)) { LoadShape(1); PlayTone(700, 25); return; }
                if (Hit(mouseX, mouseY, contentX + 174, btnY, 74, btnH)) { LoadShape(2); PlayTone(750, 25); return; }
                if (Hit(mouseX, mouseY, contentX + 254, btnY, 74, btnH)) { LoadShape(3); PlayTone(800, 25); return; }

                if (Hit(mouseX, mouseY, contentX + 336, btnY, 124, btnH))
                {
                    CycleRenderMode();
                    PlayTone(600, 25);
                    return;
                }

                if (Hit(mouseX, mouseY, contentX + 14, btnY + 32, 100, 22))
                {
                    isRotating = !isRotating;
                    PlayTone(520, 20);
                    return;
                }
            }
        }

        private static bool Hit(int mx, int my, int x, int y, int w, int h)
        {
            return mx >= x && mx < x + w && my >= y && my < y + h;
        }

        public override void Render(Canvas canvas)
        {
            if (!Window.Visible || Window.IsMinimized || renderer == null)
                return;

            base.Render(canvas);

            int contentX = Window.X + 8;
            int contentY = Window.Y + 38;
            int contentWidth = Math.Max(1, Window.Width - 16);
            int contentHeight = Math.Max(1, Window.Height - 46);

            Color surface = SystemTheme.Surface;
            Color viewportBg = Color.FromArgb(8, 11, 15);
            Color border = SystemTheme.Border;
            Color mutedColor = SystemTheme.TextMuted;

            canvas.DrawFilledRectangle(surface, contentX, contentY, contentWidth, contentHeight);

            int vpX = contentX + 12;
            int vpY = contentY + 10;

            canvas.DrawFilledRectangle(viewportBg, vpX, vpY, ViewportWidth, ViewportHeight);
            canvas.DrawRectangle(border, vpX - 1, vpY - 1, ViewportWidth + 2, ViewportHeight + 2);

            Color gridLine = Color.FromArgb(14, 19, 26);
            for (int gx = vpX + 32; gx < vpX + ViewportWidth; gx += 32)
                canvas.DrawFilledRectangle(gridLine, gx, vpY, 1, ViewportHeight);
            for (int gy = vpY + 31; gy < vpY + ViewportHeight; gy += 31)
                canvas.DrawFilledRectangle(gridLine, vpX, gy, ViewportWidth, 1);

            if (renderMode != RenderMode3D.Wireframe && faces != null && faces.Length > 0)
            {
                if (sceneDirty || renderMode == RenderMode3D.FlatShaded)
                {
                    renderer.ClearBuffers(viewportBg);
                    renderer.RenderMesh(
                        canvas, vpX, vpY, vertices, faces,
                        rotX, rotY, rotZ, 3.6f, 175.0f, renderMode);
                    sceneDirty = false;
                }
                else
                {
                    renderer.BlitCachedFrame(canvas, vpX, vpY);
                }
            }
            else if (edges != null && vertices != null)
            {
                RenderWireframe(canvas, vpX, vpY);
            }

            // Telemetry Overlay (Top Left of Viewport, Noto Sans AA, zero heap allocations)
            Color hudFg = Color.FromArgb(236, 242, 248);
            Color hudMuted = Color.FromArgb(148, 166, 184);
            ModernFontAtlas.DrawTextClipped(canvas, "3D SOFTWARE ENGINE (CPU SCANLINE Z-BUFFER)",
                vpX + 10, vpY + 8, ViewportWidth - 20, ModernFontSize.Small, SystemTheme.Accent, viewportBg);

            ModernFontAtlas.DrawText(canvas, "FPS:", vpX + 10, vpY + 24, ModernFontSize.Small, hudMuted, viewportBg);
            int fpsW = ModernFontAtlas.DrawUInt(canvas, (ulong)Math.Max(0, currentFps), "", vpX + 38, vpY + 24, ModernFontSize.Small, hudFg, viewportBg);
            ModernFontAtlas.DrawText(canvas, "Frame:", vpX + 46 + fpsW, vpY + 24, ModernFontSize.Small, hudMuted, viewportBg);
            int fValX = vpX + 86 + fpsW;
            int fmW = ModernFontAtlas.DrawUInt(canvas, (ulong)(renderer.LastFrameTimeTenthsMs / 10), ".", fValX, vpY + 24, ModernFontSize.Small, hudFg, viewportBg);
            ModernFontAtlas.DrawUInt(canvas, (ulong)(renderer.LastFrameTimeTenthsMs % 10), " ms", fValX + fmW, vpY + 24, ModernFontSize.Small, hudFg, viewportBg);

            ModernFontAtlas.DrawText(canvas, "Tris:", vpX + 10, vpY + 40, ModernFontSize.Small, hudMuted, viewportBg);
            int triW = ModernFontAtlas.DrawUInt(canvas, (ulong)Math.Max(0, renderer.VisibleTrianglesLastFrame), "", vpX + 38, vpY + 40, ModernFontSize.Small, hudFg, viewportBg);
            ModernFontAtlas.DrawText(canvas, "Z-Buf:", vpX + 48 + triW, vpY + 40, ModernFontSize.Small, hudMuted, viewportBg);
            ModernFontAtlas.DrawUInt(canvas, (ulong)renderer.AllocatedBufferKiB, " KiB", vpX + 86 + triW, vpY + 40, ModernFontSize.Small, hudFg, viewportBg);

            ModernFontAtlas.DrawText(canvas, "Xfm/Rst/Blt (0.1ms):", vpX + 10, vpY + 56, ModernFontSize.Small, hudMuted, viewportBg);
            int bx = vpX + 124;
            bx += ModernFontAtlas.DrawUInt(canvas, (ulong)Math.Max(0, renderer.LastTransformTenthsMs), "/", bx, vpY + 56, ModernFontSize.Small, hudFg, viewportBg);
            bx += ModernFontAtlas.DrawUInt(canvas, (ulong)Math.Max(0, renderer.LastRasterTenthsMs), "/", bx, vpY + 56, ModernFontSize.Small, hudFg, viewportBg);
            ModernFontAtlas.DrawUInt(canvas, (ulong)Math.Max(0, renderer.LastBlitTenthsMs), "", bx, vpY + 56, ModernFontSize.Small, hudFg, viewportBg);

            int btnY = contentY + 330;
            int btnH = 26;

            DrawBtn(canvas, "Cube", contentX + 14, btnY, 74, btnH, currentShape == 0);
            DrawBtn(canvas, "Pyramid", contentX + 94, btnY, 74, btnH, currentShape == 1);
            DrawBtn(canvas, "Diamond", contentX + 174, btnY, 74, btnH, currentShape == 2);
            DrawBtn(canvas, "Torus", contentX + 254, btnY, 74, btnH, currentShape == 3);

            string modeLabel = renderMode == RenderMode3D.Wireframe ? "Wireframe" :
                               renderMode == RenderMode3D.FlatShaded ? "Flat Shaded" :
                               renderMode == RenderMode3D.ZBufferedLit ? "Z-Buf Lit" : "Textured";
            DrawBtn(canvas, modeLabel, contentX + 336, btnY, 124, btnH, renderMode != RenderMode3D.Wireframe);

            string rotLabel = isRotating ? "Rotate: ON" : "Rotate: OFF";
            DrawBtn(canvas, rotLabel, contentX + 14, btnY + 32, 94, 22, isRotating);

            ModernFontAtlas.DrawTextClipped(canvas, "Drag mouse to rotate  |  Space: Rotate  |  Tab: Mode",
                contentX + 116, btnY + 35, Math.Max(40, contentWidth - 126), ModernFontSize.Small, mutedColor, surface);
        }

        private void RenderWireframe(Canvas canvas, int vpX, int vpY)
        {
            float sinX = SoftwareRenderer3D.FastSin(rotX), cosX = SoftwareRenderer3D.FastCos(rotX);
            float sinY = SoftwareRenderer3D.FastSin(rotY), cosY = SoftwareRenderer3D.FastCos(rotY);
            float sinZ = SoftwareRenderer3D.FastSin(rotZ), cosZ = SoftwareRenderer3D.FastCos(rotZ);

            int centerX = vpX + ViewportWidth / 2;
            int centerY = vpY + ViewportHeight / 2;
            int count = vertices.Length;
            if (screenXBuffer.Length < count)
            {
                screenXBuffer = new int[count];
                screenYBuffer = new int[count];
            }

            for (int i = 0; i < count; i++)
            {
                Vertex3D v = vertices[i];
                float x1 = v.X * cosY - v.Z * sinY;
                float z1 = v.X * sinY + v.Z * cosY;
                float y2 = v.Y * cosX - z1 * sinX;
                float z2 = v.Y * sinX + z1 * cosX;
                float x3 = x1 * cosZ - y2 * sinZ;
                float y3 = x1 * sinZ + y2 * cosZ;
                float invZ = 1.0f / Math.Max(0.5f, z2 + 3.6f);

                screenXBuffer[i] = centerX + (int)(x3 * 175.0f * invZ);
                screenYBuffer[i] = centerY - (int)(y3 * 175.0f * invZ);
            }

            Color edgeColor = SystemTheme.Accent;
            for (int e = 0; e < edges.Length; e++)
            {
                Edge edge = edges[e];
                canvas.DrawLine(edgeColor, screenXBuffer[edge.A], screenYBuffer[edge.A], screenXBuffer[edge.B], screenYBuffer[edge.B]);
            }
        }

        private static void DrawBtn(Canvas canvas, string text, int x, int y, int w, int h, bool active)
        {
            Color bg = active ? SystemTheme.SurfaceSelected : SystemTheme.ButtonBackground;
            Color border = active ? SystemTheme.AccentBorder : SystemTheme.Border;
            UiPainter.RoundedPanel(canvas, x, y, w, h, UiMetrics.TileRadius, bg, border);
            ModernFontAtlas.DrawTextCentered(canvas, text, x + 2, y + (h - 14) / 2, w - 4,
                ModernFontSize.Small, active ? SystemTheme.Accent : SystemTheme.PrimaryText, bg);
        }
    }
}
