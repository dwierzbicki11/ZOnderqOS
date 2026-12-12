using Cosmos.Kernel.Boot.Limine;

namespace ZonderqOS.Platform.Arm64
{
    public sealed class Arm64FramebufferSnapshot
    {
        public bool Available;
        public ulong VirtualAddress;
        public ulong PhysicalAddress;
        public ulong Width;
        public ulong Height;
        public ulong Pitch;
        public ushort BitsPerPixel;
        public ulong StridePaddingBytes;
        public byte RedMaskSize;
        public byte RedMaskShift;
        public byte GreenMaskSize;
        public byte GreenMaskShift;
        public byte BlueMaskSize;
        public byte BlueMaskShift;
        public string PixelFormat = "unknown";
        public ulong EdidSize;
        public bool PteInspected;
        public byte MairAttribute;
        public string CachePolicy = "unknown";
        public bool IsWriteBackCacheable;
    }

    /// <summary>
    /// Inspects the Limine UEFI GOP / VideoCore / ramfb framebuffer on ARM64,
    /// including stride padding, RGB channel layout, and TTBR1_EL1 PTE cache policy.
    /// </summary>
    public static unsafe class Arm64FramebufferDiagnostics
    {
        public static Arm64FramebufferSnapshot Capture()
        {
            var s = new Arm64FramebufferSnapshot();

            try
            {
                LimineFramebufferResponse* resp = Limine.Framebuffer.Response;
                if (resp == null || resp->FramebufferCount == 0 || resp->Framebuffers == null)
                    return s;

                LimineFramebuffer* fb = resp->Framebuffers[0];
                if (fb == null || fb->Address == null)
                    return s;

                s.Available = true;
                s.VirtualAddress = (ulong)fb->Address;
                s.PhysicalAddress = Arm64NativeRegs.VaToPa(s.VirtualAddress);
                s.Width = fb->Width;
                s.Height = fb->Height;
                s.Pitch = fb->Pitch;
                s.BitsPerPixel = fb->BitsPerPixel;
                ulong rowBytes = s.Width * (ulong)(s.BitsPerPixel / 8);
                s.StridePaddingBytes = s.Pitch >= rowBytes ? (s.Pitch - rowBytes) : 0UL;
                s.RedMaskSize = fb->RedMaskSize;
                s.RedMaskShift = fb->RedMaskShift;
                s.GreenMaskSize = fb->GreenMaskSize;
                s.GreenMaskShift = fb->GreenMaskShift;
                s.BlueMaskSize = fb->BlueMaskSize;
                s.BlueMaskShift = fb->BlueMaskShift;
                s.PixelFormat = FormatPixelLayout(fb);
                s.EdidSize = fb->EdidSize;

                if (Arm64PageTableMapper.TryInspectVirtualAddressAttribute(
                        s.VirtualAddress, out byte mairAttr, out _))
                {
                    s.PteInspected = true;
                    s.MairAttribute = mairAttr;
                    s.CachePolicy = Arm64PageTableMapper.DescribeMairAttribute(mairAttr);
                    // MAIR 0xFF (Normal WB) or outer/inner WB attributes require explicit D-cache clean.
                    s.IsWriteBackCacheable = (mairAttr & 0x0Fu) >= 0x0Cu && ((mairAttr >> 4) & 0x0Fu) >= 0x0Cu;
                }
            }
            catch { }

            return s;
        }

        private static string FormatPixelLayout(LimineFramebuffer* fb)
        {
            if (fb->BitsPerPixel == 32 && fb->RedMaskSize == 8 && fb->GreenMaskSize == 8 && fb->BlueMaskSize == 8)
            {
                if (fb->RedMaskShift == 16 && fb->GreenMaskShift == 8 && fb->BlueMaskShift == 0)
                    return "XRGB8888 (BGRA byte order)";
                if (fb->RedMaskShift == 0 && fb->GreenMaskShift == 8 && fb->BlueMaskShift == 16)
                    return "XBGR8888 (RGBA byte order)";
            }

            return "R" + fb->RedMaskSize + "@" + fb->RedMaskShift +
                   " G" + fb->GreenMaskSize + "@" + fb->GreenMaskShift +
                   " B" + fb->BlueMaskSize + "@" + fb->BlueMaskShift;
        }
    }
}
