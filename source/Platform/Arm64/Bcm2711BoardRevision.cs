namespace ZonderqOS.Platform.Arm64
{
    /// <summary>
    /// Decodes Raspberry Pi new-style OTP board revision codes (bit 23 == 1),
    /// specifically supporting BCM2711 Raspberry Pi 4 Model B, Pi 400, and CM4.
    /// Reference: Raspberry Pi Documentation — Revision Codes.
    /// </summary>
    public sealed class Bcm2711BoardRevisionInfo
    {
        public uint RawCode;
        public bool IsNewStyle;
        public string ModelName = "Unknown Raspberry Pi";
        public string ProcessorName = "Unknown";
        public string ManufacturerName = "Unknown";
        public string PcbRevision = "1.0";
        public ulong InstalledRamMiB;
        public ulong InstalledRamBytes => InstalledRamMiB * 1024UL * 1024UL;
        public bool IsBcm2711Family;
    }

    public static class Bcm2711BoardRevision
    {
        public static Bcm2711BoardRevisionInfo Decode(uint code)
        {
            var info = new Bcm2711BoardRevisionInfo
            {
                RawCode = code,
                IsNewStyle = ((code >> 23) & 1u) != 0u
            };

            if (!info.IsNewStyle || code == 0u)
                return info;

            uint pcbRev = code & 0xFu;
            uint modelType = (code >> 4) & 0xFFu;
            uint processor = (code >> 12) & 0xFu;
            uint manufacturer = (code >> 16) & 0xFu;
            uint memCode = (code >> 20) & 0x7u;

            info.PcbRevision = "1." + pcbRev;
            info.InstalledRamMiB = DecodeMemoryMiB(memCode);
            info.ProcessorName = DecodeProcessor(processor);
            info.ManufacturerName = DecodeManufacturer(manufacturer);
            info.ModelName = DecodeModel(modelType);
            info.IsBcm2711Family = processor == 3u || modelType == 0x11u || modelType == 0x13u || modelType == 0x14u;

            return info;
        }

        private static ulong DecodeMemoryMiB(uint memCode)
        {
            switch (memCode)
            {
                case 0u: return 256UL;
                case 1u: return 512UL;
                case 2u: return 1024UL;
                case 3u: return 2048UL;
                case 4u: return 4096UL;
                case 5u: return 8192UL;
                case 6u: return 16384UL;
                default: return 0UL;
            }
        }

        private static string DecodeProcessor(uint processor)
        {
            switch (processor)
            {
                case 0u: return "BCM2835";
                case 1u: return "BCM2836";
                case 2u: return "BCM2837";
                case 3u: return "BCM2711";
                case 4u: return "BCM2712";
                default: return "Unknown-SoC-" + processor;
            }
        }

        private static string DecodeManufacturer(uint manufacturer)
        {
            switch (manufacturer)
            {
                case 0u: return "Sony UK";
                case 1u: return "Egoman";
                case 2u: return "Embest";
                case 3u: return "Sony Japan";
                case 4u: return "Embest";
                case 5u: return "Stadium";
                default: return "Unknown-" + manufacturer;
            }
        }

        private static string DecodeModel(uint modelType)
        {
            switch (modelType)
            {
                case 0x08u: return "Raspberry Pi 3 Model B";
                case 0x0Du: return "Raspberry Pi 3 Model B+";
                case 0x11u: return "Raspberry Pi 4 Model B";
                case 0x12u: return "Raspberry Pi Zero 2 W";
                case 0x13u: return "Raspberry Pi 400";
                case 0x14u: return "Raspberry Pi Compute Module 4";
                case 0x17u: return "Raspberry Pi 5";
                default: return "Raspberry Pi (Model 0x" + modelType.ToString("X2") + ")";
            }
        }
    }
}
