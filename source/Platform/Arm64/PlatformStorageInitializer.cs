using Cosmos.Kernel.System.Storage;
using ZonderqOS.Platform.Arm64;
using ZonderqOS.Platform.Arm64.Storage;
using ZonderqOS.Storage;

namespace ZonderqOS.Platform
{
    /// <summary>
    /// ARM64 storage pre-initialization hook executed right before Disk.Initialize().
    ///  1. On Raspberry Pi 4B (BCM2711), initializes the Arasan EMMC2 microSD controller
    ///     and registers the card with Cosmos StorageManager for automatic MBR/GPT mount.
    ///  2. When booting non-Live and no block device has settled yet (e.g., USB Mass Storage
    ///     enumerating asynchronously behind the Pi 4 VL805 internal hub), waits up to 1200 ms.
    /// </summary>
    public static class PlatformStorageInitializer
    {
        private static bool s_initialized;
        public static bool SdhciRegistered { get; private set; }
        public static int SettleWaitMs { get; private set; }

        public static void Initialize()
        {
            if (s_initialized)
                return;
            s_initialized = true;

            try
            {
                if (Arm64BoardInfo.IsBcm2711)
                {
                    if (Bcm2711SdhciBlockDevice.TryInitialize(out Bcm2711SdhciBlockDevice sdDevice) &&
                        sdDevice != null)
                    {
                        StorageManager.RegisterDevice(sdDevice);
                        SdhciRegistered = true;
                    }
                }
            }
            catch
            {
                SdhciRegistered = false;
            }

            // Bounded <= 1200 ms settle window if booting persistent (non-optical) with no disks yet.
            try
            {
                LimineBootMediaDetector.Initialize();
                if (!LimineBootMediaDetector.IsOpticalBootMedia && StorageManager.DeviceCount == 0)
                {
                    ulong freq = Arm64NativeRegs.ReadCntFrqEl0();
                    if (freq == 0UL) freq = 54000000UL;
                    ulong stepTicks = (freq * 50UL) / 1000UL;
                    for (int step = 0; step < 24 && StorageManager.DeviceCount == 0; step++)
                    {
                        ulong start = Arm64NativeRegs.ReadCntPctEl0();
                        while (Arm64NativeRegs.ReadCntPctEl0() - start < stepTicks) { }
                        SettleWaitMs = (step + 1) * 50;
                    }
                }
            }
            catch { }
        }
    }
}
