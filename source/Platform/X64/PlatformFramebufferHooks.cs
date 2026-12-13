namespace ZonderqOS.Platform
{
    /// <summary>
    /// x86-64 framebuffer flush hook (no-op; x86 write-combining VRAM does not
    /// require explicit ARMv8 DC CVAC maintenance).
    /// </summary>
    public static class PlatformFramebufferHooks
    {
        public static void Flush()
        {
        }
    }
}
