namespace ZonderqOS.Platform
{
    /// <summary>
    /// x86-64 storage pre-initialization hook (no-op; stock AHCI/NVMe/VirtIO/USB
    /// storage drivers are already registered by Cosmos HAL).
    /// </summary>
    public static class PlatformStorageInitializer
    {
        public static void Initialize()
        {
        }
    }
}
