using System;
using ZonderqOS.Web;

namespace ZonderqOS.GUI
{
    // Use the same managed PNG decoder as the kernel. Cosmos fallback is unavailable on the host.
    internal static class PngLoader
    {
        public static bool TryDecode(byte[] bytes, out int width, out int height, out int[] pixels)
        {
            WebBitmap bitmap = WebPng.Decode(bytes, 16L * 1024 * 1024);
            width = bitmap?.Width ?? 0;
            height = bitmap?.Height ?? 0;
            pixels = bitmap?.Pixels;
            return pixels != null;
        }
    }
}

namespace ZonderqOS.SystemCore
{
    internal static class SmpWorkerPool
    {
        public static void ParallelFor(int count, Action<int> operation)
        {
            for (int i = 0; i < count; i++)
                operation(i);
        }
    }
}
