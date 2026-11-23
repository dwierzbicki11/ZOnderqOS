using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.Hardware;
using ZonderqOS.Platform;

namespace ZonderqOS.GUI.Graphics3D
{
    public struct Vertex3D
    {
        public float X, Y, Z;
        public float U, V;

        public Vertex3D(float x, float y, float z, float u = 0f, float v = 0f)
        {
            X = x;
            Y = y;
            Z = z;
            U = u;
            V = v;
        }
    }

    public struct Triangle3D
    {
        public int A, B, C;
        public float Ua, Va;
        public float Ub, Vb;
        public float Uc, Vc;
        public Color BaseColor;

        public Triangle3D(int a, int b, int c, Color color,
            float ua = 0f, float va = 0f, float ub = 1f, float vb = 0f, float uc = 1f, float vc = 1f)
        {
            A = a;
            B = b;
            C = c;
            BaseColor = color;
            Ua = ua;
            Va = va;
            Ub = ub;
            Vb = vb;
            Uc = uc;
            Vc = vc;
        }
    }

    public enum RenderMode3D
    {
        Wireframe = 0,
        FlatShaded = 1,
        ZBufferedLit = 2,
        ZBufferedTextured = 3
    }

    /// <summary>
    /// Optimized Z-buffered 3D CPU software rendering engine for ZonderqOS v2.0.0-alfa (Stage 9).
    /// Optimizations:
    ///   - Incremental horizontal scanline Z-buffer rasterizer (eliminates per-pixel barycentric multiplies).
    ///   - Dirty-rectangle bounding-box clear & span-coalesced framebuffer blit (skips empty viewport rows).
    ///   - Zero per-frame heap allocations (pre-allocated Z-buffer, color buffer, vertex scratch arrays).
    ///   - Honest per-stage timing breakdown (Transform / Raster / Blit in tenths of ms) and honest
    ///     hardware probing (never presents CPU software rendering as hardware GPU acceleration).
    /// </summary>
    public sealed class SoftwareRenderer3D
    {
        private readonly int width;
        private readonly int height;
        private readonly float[] zBuffer;
        private readonly int[] colorBuffer;

        private float[] projX = new float[64];
        private float[] projY = new float[64];
        private float[] projInvZ = new float[64];
        private float[] viewX = new float[64];
        private float[] viewY = new float[64];
        private float[] viewZ = new float[64];

        // Track dirty bounding box across frames so ClearBuffers and Blit only touch active rows
        private int dirtyMinX;
        private int dirtyMaxX = -1;
        private int dirtyMinY;
        private int dirtyMaxY = -1;
        private bool fullClearRequired = true;

        public int VisibleTrianglesLastFrame { get; private set; }
        public int CulledTrianglesLastFrame { get; private set; }
        public long LastFrameTimeTenthsMs { get; private set; }
        public long LastTransformTenthsMs { get; private set; }
        public long LastRasterTenthsMs { get; private set; }
        public long LastBlitTenthsMs { get; private set; }
        public int AllocatedBufferKiB => (zBuffer.Length * sizeof(float) + colorBuffer.Length * sizeof(int)) / 1024;
        public string ActiveBackendName { get; private set; } = "CPU Software Rasterizer (Scanline Z-Buffer)";
        public string Hardware3DProbeStatus { get; private set; } = "No 3D GPU Driver Bound (Framebuffer Only)";

        private static float[] sharedZBuffer;
        private static int[] sharedColorBuffer;
        private static int sharedPixelCapacity;

        public SoftwareRenderer3D(int viewportWidth, int viewportHeight)
        {
            width = Math.Max(16, Math.Min(1920, viewportWidth));
            height = Math.Max(16, Math.Min(1080, viewportHeight));
            int pixels = width * height;
            if (sharedZBuffer != null && sharedColorBuffer != null && sharedPixelCapacity >= pixels)
            {
                zBuffer = sharedZBuffer;
                colorBuffer = sharedColorBuffer;
                Array.Clear(zBuffer, 0, pixels);
                Array.Clear(colorBuffer, 0, pixels);
            }
            else
            {
                zBuffer = new float[pixels];
                colorBuffer = new int[pixels];
                sharedZBuffer = zBuffer;
                sharedColorBuffer = colorBuffer;
                sharedPixelCapacity = pixels;
            }
            ProbeGraphicsHardwareCapabilities();
        }

        public static bool SampleCheckerboardTexture(float u, float v, int tiles)
        {
            u = u < 0f ? -u : u;
            v = v < 0f ? -v : v;
            int index = (int)(u * tiles) + (int)(v * tiles);
            return (index & 1) == 0;
        }

        public static string ProbeHardware3DCapability()
        {
            try
            {
                List<DeviceDescriptor> pciList;
                if (PciSysfsProvider.TryDiscover(out pciList) && pciList != null)
                {
                    for (int i = 0; i < pciList.Count; i++)
                    {
                        var dev = pciList[i];
                        if (dev == null || dev.ClassCode != 0x03)
                            continue;
                        if (dev.VendorId == 0x15AD && dev.DeviceId == 0x0405)
                            return "VMware SVGA-II [15AD:0405] (PCI Detected; SVGA3D FIFO Unbound - Software Z-Buffer Active)";
                        if (dev.VendorId == 0x1AF4 && dev.DeviceId == 0x1050)
                            return "VirtIO-GPU [1AF4:1050] (PCI Detected; Virgl 3D Unbound - Software Z-Buffer Active)";
                        if (dev.VendorId == 0x1234 && dev.DeviceId == 0x1111)
                            return "QEMU Bochs/StdVGA [1234:1111] (2D Framebuffer Only - Software Z-Buffer Active)";
                        if (dev.VendorId == 0x8086)
                            return "Intel HD Graphics [" + dev.VendorId.ToString("X4") + ":" + dev.DeviceId.ToString("X4") + "] (UEFI GOP Framebuffer - Software Z-Buffer Active)";
                    }
                }
            }
            catch
            {
            }
            return "Linear Framebuffer Only (CPU Software Z-Buffer Active)";
        }

        private void ProbeGraphicsHardwareCapabilities()
        {
            try
            {
                List<DeviceDescriptor> pciList;
                if (PciSysfsProvider.TryDiscover(out pciList) && pciList != null)
                {
                    for (int i = 0; i < pciList.Count; i++)
                    {
                        var dev = pciList[i];
                        if (dev == null || dev.ClassCode != 0x03)
                            continue;

                        if (dev.VendorId == 0x15AD && dev.DeviceId == 0x0405)
                        {
                            Hardware3DProbeStatus = "VMware SVGA II PCI Detected (15AD:0405 - Software Fallback Active)";
                            return;
                        }
                        if (dev.VendorId == 0x1AF4 && dev.DeviceId == 0x1050)
                        {
                            Hardware3DProbeStatus = "VirtIO-GPU PCI Detected (1AF4:1050 - Software Fallback Active)";
                            return;
                        }
                        if (dev.VendorId == 0x8086)
                        {
                            Hardware3DProbeStatus = "Intel HD Graphics Detected (8086:" + dev.DeviceId.ToString("X4") + " - GOP Framebuffer)";
                            return;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        public void ClearBuffers(Color background)
        {
            int bgArgb = background.ToArgb();
            if (fullClearRequired)
            {
                Array.Fill(colorBuffer, bgArgb);
                Array.Clear(zBuffer, 0, zBuffer.Length);
                fullClearRequired = false;
            }
            else if (dirtyMaxY >= dirtyMinY && dirtyMaxX >= dirtyMinX)
            {
                int y0 = Math.Max(0, dirtyMinY);
                int y1 = Math.Min(height - 1, dirtyMaxY);
                int x0 = Math.Max(0, dirtyMinX);
                int x1 = Math.Min(width - 1, dirtyMaxX);
                int span = x1 - x0 + 1;
                if (span > 0)
                {
                    for (int y = y0; y <= y1; y++)
                    {
                        int off = y * width + x0;
                        Array.Clear(zBuffer, off, span);
                        Array.Fill(colorBuffer, bgArgb, off, span);
                    }
                }
            }

            dirtyMinX = width;
            dirtyMaxX = -1;
            dirtyMinY = height;
            dirtyMaxY = -1;
        }

        /// <summary>
        /// Fast path when scene orientation/geometry has not changed: skips Clear + Transform + Raster
        /// and directly blits the previously rasterized dirty region.
        /// </summary>
        public void BlitCachedFrame(Canvas canvas, int viewportX, int viewportY)
        {
            if (canvas == null || dirtyMaxY < dirtyMinY || dirtyMaxX < dirtyMinX)
                return;
            long t0 = Stopwatch.GetTimestamp();
            BlitColorBufferToCanvas(canvas, viewportX, viewportY);
            long t1 = Stopwatch.GetTimestamp();
            long freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000;
            LastTransformTenthsMs = 0;
            LastRasterTenthsMs = 0;
            LastBlitTenthsMs = Math.Max(1L, ((t1 - t0) * 10000L) / freq);
            LastFrameTimeTenthsMs = LastBlitTenthsMs;
        }

        public void RenderMesh(
            Canvas canvas,
            int viewportX,
            int viewportY,
            Vertex3D[] vertices,
            Triangle3D[] triangles,
            float rotX,
            float rotY,
            float rotZ,
            float cameraDistance,
            float fov,
            RenderMode3D mode)
        {
            long startTicks = Stopwatch.GetTimestamp();
            VisibleTrianglesLastFrame = 0;
            CulledTrianglesLastFrame = 0;

            if (canvas == null || vertices == null || triangles == null || vertices.Length == 0)
                return;

            int vCount = vertices.Length;
            EnsureVertexScratch(vCount);

            float sinX = FastSin(rotX), cosX = FastCos(rotX);
            float sinY = FastSin(rotY), cosY = FastCos(rotY);
            float sinZ = FastSin(rotZ), cosZ = FastCos(rotZ);

            float halfW = width * 0.5f;
            float halfH = height * 0.5f;

            for (int i = 0; i < vCount; i++)
            {
                Vertex3D v = vertices[i];
                float x1 = v.X * cosY - v.Z * sinY;
                float z1 = v.X * sinY + v.Z * cosY;

                float y2 = v.Y * cosX - z1 * sinX;
                float z2 = v.Y * sinX + z1 * cosX;

                float x3 = x1 * cosZ - y2 * sinZ;
                float y3 = x1 * sinZ + y2 * cosZ;

                float depth = z2 + cameraDistance;
                if (depth < 0.35f) depth = 0.35f;
                float invZ = 1.0f / depth;

                viewX[i] = x3;
                viewY[i] = y3;
                viewZ[i] = depth;
                projInvZ[i] = invZ;
                projX[i] = halfW + x3 * fov * invZ;
                projY[i] = halfH - y3 * fov * invZ;
            }

            long afterTransformTicks = Stopwatch.GetTimestamp();

            if (mode == RenderMode3D.ZBufferedLit || mode == RenderMode3D.ZBufferedTextured)
            {
                bool textured = mode == RenderMode3D.ZBufferedTextured;
                for (int t = 0; t < triangles.Length; t++)
                {
                    Triangle3D tri = triangles[t];
                    int ia = tri.A, ib = tri.B, ic = tri.C;
                    if ((uint)ia >= (uint)vCount || (uint)ib >= (uint)vCount || (uint)ic >= (uint)vCount)
                        continue;

                    float ax = projX[ia], ay = projY[ia];
                    float bx = projX[ib], by = projY[ib];
                    float cx = projX[ic], cy = projY[ic];

                    // 2D signed area backface culling
                    float area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
                    if (area <= 0.5f)
                    {
                        CulledTrianglesLastFrame++;
                        continue;
                    }

                    VisibleTrianglesLastFrame++;

                    // Directional + ambient Lambertian lighting
                    float ux = viewX[ib] - viewX[ia], uy = viewY[ib] - viewY[ia], uz = viewZ[ib] - viewZ[ia];
                    float vx = viewX[ic] - viewX[ia], vy = viewY[ic] - viewY[ia], vz = viewZ[ic] - viewZ[ia];
                    float nx = uy * vz - uz * vy;
                    float ny = uz * vx - ux * vz;
                    float nz = ux * vy - uy * vx;
                    float nLen = FastSqrt(nx * nx + ny * ny + nz * nz);
                    float diffuse = 0.5f;
                    if (nLen > 0.0001f)
                    {
                        float invLen = 1.0f / nLen;
                        float dot = -((nx * invLen) * -0.42f + (ny * invLen) * 0.58f + (nz * invLen) * -0.69f);
                        if (dot < 0f) dot = -dot * 0.35f;
                        diffuse = Math.Clamp(dot, 0.0f, 1.0f);
                    }
                    float lightIntensity = 0.32f + 0.68f * diffuse;

                    RasterizeTriangleScanlineZBuffer(
                        ax, ay, projInvZ[ia], tri.Ua, tri.Va,
                        bx, by, projInvZ[ib], tri.Ub, tri.Vb,
                        cx, cy, projInvZ[ic], tri.Uc, tri.Vc,
                        tri.BaseColor,
                        lightIntensity,
                        textured);
                }

                long afterRasterTicks = Stopwatch.GetTimestamp();
                BlitColorBufferToCanvas(canvas, viewportX, viewportY);
                long endTicks = Stopwatch.GetTimestamp();

                long freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000;
                LastTransformTenthsMs = ((afterTransformTicks - startTicks) * 10000L) / freq;
                LastRasterTenthsMs = ((afterRasterTicks - afterTransformTicks) * 10000L) / freq;
                LastBlitTenthsMs = ((endTicks - afterRasterTicks) * 10000L) / freq;
                LastFrameTimeTenthsMs = Math.Max(1L, ((endTicks - startTicks) * 10000L) / freq);
            }
            else if (mode == RenderMode3D.FlatShaded)
            {
                for (int t = 0; t < triangles.Length; t++)
                {
                    Triangle3D tri = triangles[t];
                    int ax = (int)projX[tri.A], ay = (int)projY[tri.A];
                    int bx = (int)projX[tri.B], by = (int)projY[tri.B];
                    int cx = (int)projX[tri.C], cy = (int)projY[tri.C];

                    int crossZ = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
                    if (crossZ <= 0)
                    {
                        CulledTrianglesLastFrame++;
                        continue;
                    }

                    VisibleTrianglesLastFrame++;
                    float intensity = 0.50f + Math.Min(0.50f, Math.Max(0.0f, crossZ / 11000.0f));
                    Color col = Color.FromArgb(
                        (int)(tri.BaseColor.R * intensity),
                        (int)(tri.BaseColor.G * intensity),
                        (int)(tri.BaseColor.B * intensity));
                    DrawFlatScanlineTriangle(canvas, viewportX + ax, viewportY + ay, viewportX + bx, viewportY + by, viewportX + cx, viewportY + cy, col);
                }

                long endTicks = Stopwatch.GetTimestamp();
                long freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000;
                LastTransformTenthsMs = ((afterTransformTicks - startTicks) * 10000L) / freq;
                LastRasterTenthsMs = ((endTicks - afterTransformTicks) * 10000L) / freq;
                LastBlitTenthsMs = 0;
                LastFrameTimeTenthsMs = Math.Max(1L, ((endTicks - startTicks) * 10000L) / freq);
            }
        }

        /// <summary>
        /// Incremental scanline Z-buffer rasterizer: sorts vertices by Y and interpolates
        /// X, 1/Z, U, V linearly along edges and across horizontal spans with simple additions.
        /// </summary>
        private void RasterizeTriangleScanlineZBuffer(
            float x0, float y0, float iz0, float u0, float v0,
            float x1, float y1, float iz1, float u1, float v1,
            float x2, float y2, float iz2, float u2, float v2,
            Color baseColor,
            float lightIntensity,
            bool textured)
        {
            // Sort vertices vertically so y0 <= y1 <= y2
            if (y0 > y1) { SwapF(ref x0, ref x1); SwapF(ref y0, ref y1); SwapF(ref iz0, ref iz1); SwapF(ref u0, ref u1); SwapF(ref v0, ref v1); }
            if (y0 > y2) { SwapF(ref x0, ref x2); SwapF(ref y0, ref y2); SwapF(ref iz0, ref iz2); SwapF(ref u0, ref u2); SwapF(ref v0, ref v2); }
            if (y1 > y2) { SwapF(ref x1, ref x2); SwapF(ref y1, ref y2); SwapF(ref iz1, ref iz2); SwapF(ref u1, ref u2); SwapF(ref v1, ref v2); }

            float totalH = y2 - y0;
            if (totalH < 0.5f)
                return;

            int yStart = Math.Max(0, (int)Math.Ceiling(y0 - 0.5f));
            int yEnd = Math.Min(height - 1, (int)Math.Floor(y2 - 0.5f));
            if (yStart > yEnd)
                return;

            int litR = Math.Clamp((int)(baseColor.R * lightIntensity), 0, 255);
            int litG = Math.Clamp((int)(baseColor.G * lightIntensity), 0, 255);
            int litB = Math.Clamp((int)(baseColor.B * lightIntensity), 0, 255);
            int solidArgb = (255 << 24) | (litR << 16) | (litG << 8) | litB;
            int darkArgb = (255 << 24) | ((litR * 55 / 100) << 16) | ((litG * 55 / 100) << 8) | (litB * 55 / 100);

            float invTotalH = 1.0f / totalH;
            float upperH = y1 - y0;
            float lowerH = y2 - y1;
            float invUpperH = upperH > 0.001f ? 1.0f / upperH : 0f;
            float invLowerH = lowerH > 0.001f ? 1.0f / lowerH : 0f;

            // Update vertical dirty bounds
            if (yStart < dirtyMinY) dirtyMinY = yStart;
            if (yEnd > dirtyMaxY) dirtyMaxY = yEnd;

            for (int py = yStart; py <= yEnd; py++)
            {
                float fy = py + 0.5f;
                float tLong = (fy - y0) * invTotalH;
                float xA = x0 + (x2 - x0) * tLong;
                float izA = iz0 + (iz2 - iz0) * tLong;
                float uA = u0 + (u2 - u0) * tLong;
                float vA = v0 + (v2 - v0) * tLong;

                float xB, izB, uB, vB;
                if (fy < y1 && invUpperH > 0f)
                {
                    float tShort = (fy - y0) * invUpperH;
                    xB = x0 + (x1 - x0) * tShort;
                    izB = iz0 + (iz1 - iz0) * tShort;
                    uB = u0 + (u1 - u0) * tShort;
                    vB = v0 + (v1 - v0) * tShort;
                }
                else if (invLowerH > 0f)
                {
                    float tShort = (fy - y1) * invLowerH;
                    xB = x1 + (x2 - x1) * tShort;
                    izB = iz1 + (iz2 - iz1) * tShort;
                    uB = u1 + (u2 - u1) * tShort;
                    vB = v1 + (v2 - v1) * tShort;
                }
                else
                {
                    continue;
                }

                if (xA > xB)
                {
                    SwapF(ref xA, ref xB);
                    SwapF(ref izA, ref izB);
                    SwapF(ref uA, ref uB);
                    SwapF(ref vA, ref vB);
                }

                int xStart = Math.Max(0, (int)Math.Ceiling(xA - 0.5f));
                int xEnd = Math.Min(width - 1, (int)Math.Floor(xB - 0.5f));
                if (xStart > xEnd)
                    continue;

                if (xStart < dirtyMinX) dirtyMinX = xStart;
                if (xEnd > dirtyMaxX) dirtyMaxX = xEnd;

                float spanW = xB - xA;
                float invSpan = spanW > 0.001f ? 1.0f / spanW : 0f;
                float dIz = (izB - izA) * invSpan;
                float prestep = (xStart + 0.5f) - xA;
                float iz = izA + dIz * prestep;
                int rowOffset = py * width;

                if (!textured)
                {
                    for (int px = xStart; px <= xEnd; px++)
                    {
                        int idx = rowOffset + px;
                        if (iz > zBuffer[idx])
                        {
                            zBuffer[idx] = iz;
                            colorBuffer[idx] = solidArgb;
                        }
                        iz += dIz;
                    }
                }
                else
                {
                    float dU = (uB - uA) * invSpan;
                    float dV = (vB - vA) * invSpan;
                    float u = uA + dU * prestep;
                    float v = vA + dV * prestep;

                    for (int px = xStart; px <= xEnd; px++)
                    {
                        int idx = rowOffset + px;
                        if (iz > zBuffer[idx])
                        {
                            zBuffer[idx] = iz;
                            int tu = (int)(u < 0f ? -u * 4f : u * 4f);
                            int tv = (int)(v < 0f ? -v * 4f : v * 4f);
                            colorBuffer[idx] = ((tu + tv) & 1) == 0 ? solidArgb : darkArgb;
                        }
                        iz += dIz;
                        u += dU;
                        v += dV;
                    }
                }
            }
        }

        private void BlitColorBufferToCanvas(Canvas canvas, int viewportX, int viewportY)
        {
            if (dirtyMaxY < dirtyMinY || dirtyMaxX < dirtyMinX)
                return;

            int y0 = Math.Max(0, dirtyMinY);
            int y1 = Math.Min(height - 1, dirtyMaxY);
            int x0 = Math.Max(0, dirtyMinX);
            int x1 = Math.Min(width - 1, dirtyMaxX);

            for (int y = y0; y <= y1; y++)
            {
                int py = viewportY + y;
                if (py < 0 || py >= canvas.Height)
                    continue;

                int rowOffset = y * width;
                int x = x0;
                while (x <= x1)
                {
                    if (zBuffer[rowOffset + x] <= 0.0f)
                    {
                        x++;
                        continue;
                    }

                    int argb = colorBuffer[rowOffset + x];
                    int runStart = x++;
                    while (x <= x1 && zBuffer[rowOffset + x] > 0.0f && colorBuffer[rowOffset + x] == argb)
                        x++;

                    int px = viewportX + runStart;
                    int runLen = x - runStart;
                    if (px < 0)
                    {
                        runLen += px;
                        px = 0;
                    }
                    if (px + runLen > canvas.Width)
                        runLen = (int)canvas.Width - px;
                    if (runLen > 0)
                        canvas.DrawFilledRectangle(Color.FromArgb(argb), px, py, runLen, 1);
                }
            }
        }

        private static void DrawFlatScanlineTriangle(Canvas canvas, int x1, int y1, int x2, int y2, int x3, int y3, Color color)
        {
            if (y1 > y2) { Swap(ref x1, ref x2); Swap(ref y1, ref y2); }
            if (y1 > y3) { Swap(ref x1, ref x3); Swap(ref y1, ref y3); }
            if (y2 > y3) { Swap(ref x2, ref x3); Swap(ref y2, ref y3); }

            int totalH = y3 - y1;
            if (totalH == 0) return;

            for (int y = y1; y <= y3; y++)
            {
                bool secondHalf = y > y2 || y2 == y1;
                int segmentH = secondHalf ? y3 - y2 : y2 - y1;
                if (segmentH == 0) continue;

                float alpha = (float)(y - y1) / totalH;
                float beta = (float)(y - (secondHalf ? y2 : y1)) / segmentH;

                int ax = x1 + (int)((x3 - x1) * alpha);
                int bx = secondHalf ? x2 + (int)((x3 - x2) * beta) : x1 + (int)((x2 - x1) * beta);

                if (ax > bx) Swap(ref ax, ref bx);
                canvas.DrawFilledRectangle(color, ax, y, Math.Max(1, bx - ax + 1), 1);
            }
        }

        private static void Swap(ref int a, ref int b)
        {
            int t = a; a = b; b = t;
        }

        private static void SwapF(ref float a, ref float b)
        {
            float t = a; a = b; b = t;
        }

        private void EnsureVertexScratch(int count)
        {
            if (projX.Length >= count)
                return;
            int next = Math.Max(count, projX.Length * 2);
            projX = new float[next];
            projY = new float[next];
            projInvZ = new float[next];
            viewX = new float[next];
            viewY = new float[next];
            viewZ = new float[next];
        }

        public static float FastSin(float rad)
        {
            const float PI = 3.14159265f;
            const float TWO_PI = 6.2831853f;
            rad = rad % TWO_PI;
            if (rad > PI) rad -= TWO_PI;
            if (rad < -PI) rad += TWO_PI;

            float abs = rad < 0 ? -rad : rad;
            float num = 16.0f * rad * (PI - abs);
            float den = 5.0f * PI * PI - 4.0f * abs * (PI - abs);
            return den != 0 ? num / den : 0;
        }

        public static float FastCos(float rad) => FastSin(rad + 1.57079632f);

        private static float FastSqrt(float x)
        {
            if (x <= 0f) return 0f;
            return (float)Math.Sqrt(x);
        }
    }
}
