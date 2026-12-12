using ZonderqOS.Platform.Arm64;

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
    /// ARM64 physical memory enrichment: queries BCM2711 OTP board revision and
    /// VideoCore memory split on Raspberry Pi 4B, and flags when the default
    /// EDK2 UEFI 3 GiB RAM limit is capping a 4 GB or 8 GB board.
    /// </summary>
    public static class PlatformMemoryProbe
    {
        public static PlatformMemoryDetails Probe(
            ulong usableBytes,
            ulong firmwareVisibleBytes,
            ulong lowMemUsableBytes,
            ulong highMemUsableBytes)
        {
            var details = new PlatformMemoryDetails
            {
                InstalledConfirmed = false,
                InstalledBytes = 0,
                InstalledSourceText = "unknown (SMBIOS unavailable in Cosmos 3.0.100; Limine memmap used)",
                VideoCoreMemoryBytes = 0,
                IsUefi3GibCapActive = false
            };

            try
            {
                if (Arm64BoardInfo.IsBcm2711 && Bcm2711Mailbox.IsAvailable)
                {
                    details.VideoCoreMemoryBytes = Bcm2711Mailbox.VcMemorySize;
                    uint revCode = Bcm2711Mailbox.BoardRevision;
                    Bcm2711BoardRevisionInfo rev = Bcm2711BoardRevision.Decode(revCode);
                    if (rev.IsNewStyle && rev.InstalledRamMiB > 0)
                    {
                        details.InstalledConfirmed = true;
                        details.InstalledBytes = rev.InstalledRamBytes;
                        details.InstalledSourceText =
                            "BCM2711 OTP rev 0x" + rev.RawCode.ToString("X") + " (" + rev.ModelName + ")";

                        // Raspberry Pi 4 UEFI firmware defaults to "Limit RAM to 3 GB" so
                        // 32-bit DMA peripherals (including VL805 PCIe) stay within 0..3 GiB.
                        const ulong CapThresholdBytes = 3400UL * 1024UL * 1024UL;
                        if (rev.InstalledRamMiB >= 4096UL &&
                            firmwareVisibleBytes > 0 &&
                            firmwareVisibleBytes < CapThresholdBytes &&
                            highMemUsableBytes == 0)
                        {
                            details.IsUefi3GibCapActive = true;
                        }
                    }
                }
            }
            catch { }

            return details;
        }
    }
}
