using ZonderqOS.Platform.Arm64;

namespace ZonderqOS.Platform
{
    /// <summary>
    /// ARM64 framebuffer write-barrier and conditional D-cache clean hook.
    /// Ensures direct VRAM writes (BootSplash handoff, KernelPanic) are visible
    /// to the VideoCore/display scanout engine even when firmware leaves the
    /// framebuffer mapped Normal Write-Back.
    /// </summary>
    public static class PlatformFramebufferHooks
    {
        private static bool s_inspected;
        private static ulong s_fbVa;
        private static ulong s_fbBytes;
        private static bool s_needsCacheClean;
        private static ulong s_cacheLineBytes = 64UL;

        public static void Flush()
        {
            try
            {
                EnsureInspected();
                Arm64NativeRegs.DsbIshSt();

                if (s_needsCacheClean && s_fbVa != 0 && s_fbBytes > 0)
                {
                    ulong line = s_cacheLineBytes >= 16UL ? s_cacheLineBytes : 64UL;
                    ulong end = s_fbVa + s_fbBytes;
                    for (ulong addr = s_fbVa & ~(line - 1UL); addr < end; addr += line)
                        Arm64NativeRegs.DcCvac(addr);
                    Arm64NativeRegs.DsbIsh();
                }
            }
            catch { }
        }

        private static void EnsureInspected()
        {
            if (s_inspected)
                return;
            s_inspected = true;

            Arm64FramebufferSnapshot fb = Arm64FramebufferDiagnostics.Capture();
            if (!fb.Available)
                return;

            s_fbVa = fb.VirtualAddress;
            ulong totalBytes = fb.Height * fb.Pitch;
            // Cap clean span to 32 MiB to guard against malformed firmware metadata.
            if (totalBytes > 32UL * 1024UL * 1024UL)
                totalBytes = 32UL * 1024UL * 1024UL;
            s_fbBytes = totalBytes;
            s_needsCacheClean = fb.PteInspected && fb.IsWriteBackCacheable;
            int lineBytes = Arm64CpuDecoder.DecodeCacheLineBytes(Arm64NativeRegs.ReadCtrEl0());
            s_cacheLineBytes = lineBytes > 0 ? (ulong)lineBytes : 64UL;
        }
    }
}
