namespace ZonderqOS.Platform
{
    public struct PlatformMemoryDetails
    {
        public bool InstalledConfirmed;
        public ulong InstalledBytes;
        public string InstalledSourceText;
        public ulong VideoCoreMemoryBytes;
        public bool IsUefi3GibCapActive;
    }

    /// <summary>
    /// x86-64 physical memory probe preserving existing Limine-only semantics.
    /// </summary>
    public static class PlatformMemoryProbe
    {
        public static PlatformMemoryDetails Probe(
            ulong usableBytes,
            ulong firmwareVisibleBytes,
            ulong lowMemUsableBytes,
            ulong highMemUsableBytes)
        {
            return new PlatformMemoryDetails
            {
                InstalledConfirmed = false,
                InstalledBytes = 0,
                InstalledSourceText = "unknown (SMBIOS unavailable in Cosmos 3.0.95)",
                VideoCoreMemoryBytes = 0,
                IsUefi3GibCapActive = false
            };
        }
    }
}
