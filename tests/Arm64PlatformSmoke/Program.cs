using System;
using System.Collections.Generic;
using System.Text;
using ZonderqOS.Platform.Arm64;

internal static class Program
{
    private static int s_passed;
    private static int s_failed;

    private static void Check(bool cond, string name, string detail = "")
    {
        if (cond)
        {
            s_passed++;
            Console.WriteLine("PASS " + name);
        }
        else
        {
            s_failed++;
            Console.WriteLine("FAIL " + name + (string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")"));
        }
    }

    private static int Main()
    {
        TestMidrDecoding();
        TestIsaAndCapabilities();
        TestCacheTopology();
        TestBcm2711BoardRevisions();
        TestFdtReader();

        Console.WriteLine($"Arm64PlatformSmoke: {s_passed} passed, {s_failed} failed");
        return s_failed == 0 ? 0 : 1;
    }

    private static void TestMidrDecoding()
    {
        var a72 = Arm64CpuDecoder.DecodeMidr(0x410FD083UL);
        Check(a72.VendorName == "ARM", "MIDR Cortex-A72 vendor", a72.VendorName);
        Check(a72.CoreName == "Cortex-A72", "MIDR Cortex-A72 core", a72.CoreName);
        Check(a72.RevisionTag == "r0p3", "MIDR Cortex-A72 rev", a72.RevisionTag);
        Check(a72.PartNumber == 0xD08, "MIDR Cortex-A72 part", a72.PartNumber.ToString("X"));

        var a53 = Arm64CpuDecoder.DecodeMidr(0x410FD034UL);
        Check(a53.CoreName == "Cortex-A53" && a53.RevisionTag == "r0p4", "MIDR Cortex-A53 r0p4", a53.CoreName + " " + a53.RevisionTag);

        var unk = Arm64CpuDecoder.DecodeMidr(0x990F0001UL);
        Check(unk.VendorName.StartsWith("ARM-Impl-0x99", StringComparison.Ordinal), "MIDR unknown implementer", unk.VendorName);
    }

    private static void TestIsaAndCapabilities()
    {
        // BCM2711 Cortex-A72: FP=0, AdvSIMD=0, EL2=2, EL3=2; CRC32=1, no AES/SHA
        ulong pfr0Rpi4 = 0x0000000000002222UL;
        ulong isar0Rpi4 = 0x0000000000010000UL;
        string featsRpi4 = Arm64CpuDecoder.DecodeIsaFeatures(pfr0Rpi4, isar0Rpi4, 0UL);
        Check(featsRpi4.Contains("fp") && featsRpi4.Contains("asimd") && featsRpi4.Contains("crc32"),
            "ISA BCM2711 baseline flags", featsRpi4);
        Check(!featsRpi4.Contains("aes") && !featsRpi4.Contains("sha1"),
            "ISA BCM2711 excludes absent crypto", featsRpi4);

        // Full crypto set: AES=2 (aes+pmull), SHA1=1, SHA2=1, CRC32=1
        ulong isar0Crypto = 0x0000000000011120UL;
        string featsCrypto = Arm64CpuDecoder.DecodeIsaFeatures(pfr0Rpi4, isar0Crypto, 0UL);
        Check(featsCrypto.Contains("aes") && featsCrypto.Contains("pmull") &&
              featsCrypto.Contains("sha1") && featsCrypto.Contains("sha2") && featsCrypto.Contains("crc32"),
            "ISA crypto flags", featsCrypto);

        // FP=0xF, AdvSIMD=0xF (not implemented)
        ulong pfr0NoFp = 0x0000000000FF0000UL;
        string featsNoFp = Arm64CpuDecoder.DecodeIsaFeatures(pfr0NoFp, 0UL, 0UL);
        Check(!featsNoFp.Contains("fp") && !featsNoFp.Contains("asimd"), "ISA FP/ASIMD absent", featsNoFp);

        Check(Arm64CpuDecoder.SupportsEl2Virtualization(0x0000000000002222UL), "EL2 present");
        Check(!Arm64CpuDecoder.SupportsEl2Virtualization(0x0000000000002022UL), "EL2 absent");

        Check(Arm64CpuDecoder.DecodePhysicalAddressBits(0x2UL) == 40, "PA bits 40");
        Check(Arm64CpuDecoder.DecodePhysicalAddressBits(0x5UL) == 48, "PA bits 48");
    }

    private static void TestCacheTopology()
    {
        // Legacy CCSIDR: LineSize=2 (64B), 2 ways (1), 256 sets (255) -> 32 KiB
        ulong l1dCcsidr = (255UL << 13) | (1UL << 3) | 2UL;
        // 3 ways (2), 256 sets (255), 64B -> 48 KiB (Cortex-A72 L1I)
        ulong l1iCcsidr = (255UL << 13) | (2UL << 3) | 2UL;
        // 16 ways (15), 1024 sets (1023), 64B -> 1 MiB (Cortex-A72 L2)
        ulong l2Ccsidr = (1023UL << 13) | (15UL << 3) | 2UL;

        Check(Arm64CpuDecoder.DecodeCcsidrBytes(l1dCcsidr, ccidx: false) == 32768UL, "CCSIDR legacy 32KiB L1D");
        Check(Arm64CpuDecoder.DecodeCcsidrBytes(l2Ccsidr, ccidx: false) == 1048576UL, "CCSIDR legacy 1MiB L2");

        // ARMv8.3-CCIDX: 64B line (2), 4 ways (3), 256 sets (255) -> 64 KiB
        ulong ccidx64k = (255UL << 32) | (3UL << 3) | 2UL;
        Check(Arm64CpuDecoder.DecodeCcsidrBytes(ccidx64k, ccidx: true) == 65536UL, "CCSIDR CCIDX 64KiB");

        // CLIDR: L1 separate (3), L2 unified (4) => 0x23; CTR_EL0 DminLine=4 => 64B
        var topo = Arm64CpuDecoder.DecodeCacheTopology(0x23UL, 0x00040000UL, 0UL, csselr =>
        {
            if (csselr == 0u) return l1dCcsidr;
            if (csselr == 1u) return l1iCcsidr;
            if (csselr == 2u) return l2Ccsidr;
            return 0UL;
        });

        Check(topo.L1InstructionBytes == 49152UL, "Topology L1I 48KiB", topo.L1InstructionBytes.ToString());
        Check(topo.L1DataBytes == 32768UL, "Topology L1D 32KiB", topo.L1DataBytes.ToString());
        Check(topo.L2UnifiedBytes == 1048576UL, "Topology L2 1MiB", topo.L2UnifiedBytes.ToString());
        Check(topo.CacheLineBytes == 64, "Topology line size 64B", topo.CacheLineBytes.ToString());
    }

    private static void TestBcm2711BoardRevisions()
    {
        var pi4_4g = Bcm2711BoardRevision.Decode(0xC03111u);
        Check(pi4_4g.IsNewStyle && pi4_4g.IsBcm2711Family, "Rev 0xC03111 new-style BCM2711");
        Check(pi4_4g.ModelName == "Raspberry Pi 4 Model B", "Rev 0xC03111 model", pi4_4g.ModelName);
        Check(pi4_4g.InstalledRamMiB == 4096UL, "Rev 0xC03111 4GB", pi4_4g.InstalledRamMiB.ToString());
        Check(pi4_4g.ProcessorName == "BCM2711" && pi4_4g.ManufacturerName == "Sony UK", "Rev 0xC03111 SoC/Mfg");

        var pi4_8g = Bcm2711BoardRevision.Decode(0xD03114u);
        Check(pi4_8g.InstalledRamMiB == 8192UL && pi4_8g.PcbRevision == "1.4", "Rev 0xD03114 8GB rev 1.4");

        var pi4_1g = Bcm2711BoardRevision.Decode(0xA03111u);
        Check(pi4_1g.InstalledRamMiB == 1024UL, "Rev 0xA03111 1GB");

        var pi400 = Bcm2711BoardRevision.Decode(0xC03130u);
        Check(pi400.ModelName == "Raspberry Pi 400" && pi400.IsBcm2711Family, "Rev 0xC03130 Pi 400", pi400.ModelName);

        var oldStyle = Bcm2711BoardRevision.Decode(0x000Eu);
        Check(!oldStyle.IsNewStyle, "Old-style revision rejected");
    }

    private static void TestFdtReader()
    {
        byte[] blob = BuildTestFdtBlob();
        var fdt = Arm64FdtReader.ParseBytes(blob);

        Check(fdt.Valid, "FDT valid");
        Check(fdt.Model == "Raspberry Pi 4 Model B", "FDT model", fdt.Model);
        Check(fdt.Compatible.Contains("brcm,bcm2711"), "FDT compatible", fdt.Compatible);
        Check(fdt.CpuNodeCount == 2, "FDT cpu node count", fdt.CpuNodeCount.ToString());
        Check(fdt.PsciMethod == "smc", "FDT PSCI method", fdt.PsciMethod);
        Check(fdt.HasBcm2711Pcie, "FDT brcm,bcm2711-pcie detected");
        Check(fdt.HasGenericEcam, "FDT pci-host-ecam-generic detected");
        Check(fdt.EcamBaseAddress == 0x4010000000UL, "FDT ECAM base", "0x" + fdt.EcamBaseAddress.ToString("X"));
        Check(fdt.EcamSize == 0x10000000UL, "FDT ECAM size", "0x" + fdt.EcamSize.ToString("X"));
        Check(fdt.EcamStartBus == 0 && fdt.EcamEndBus == 255, "FDT ECAM bus-range");

        // Negative cases
        byte[] badMagic = (byte[])blob.Clone();
        badMagic[0] = 0x00;
        Check(!Arm64FdtReader.ParseBytes(badMagic).Valid, "FDT bad magic rejected");

        byte[] truncated = new byte[blob.Length - 8];
        Array.Copy(blob, truncated, truncated.Length);
        Check(!Arm64FdtReader.ParseBytes(truncated).Valid, "FDT truncated blob rejected");

        Check(!Arm64FdtReader.ParseBytes(null).Valid, "FDT null rejected");
        Check(!Arm64FdtReader.ParseBytes(new byte[16]).Valid, "FDT short buffer rejected");
    }

    private static byte[] BuildTestFdtBlob()
    {
        var strings = new List<byte>();
        var stringOffsets = new Dictionary<string, uint>();
        uint AddString(string s)
        {
            if (stringOffsets.TryGetValue(s, out uint existing))
                return existing;
            uint off = (uint)strings.Count;
            stringOffsets[s] = off;
            strings.AddRange(Encoding.ASCII.GetBytes(s));
            strings.Add(0);
            return off;
        }

        var st = new List<byte>();
        void EmitBe32(List<byte> dst, uint v)
        {
            dst.Add((byte)(v >> 24));
            dst.Add((byte)(v >> 16));
            dst.Add((byte)(v >> 8));
            dst.Add((byte)v);
        }
        void Pad4(List<byte> dst)
        {
            while ((dst.Count & 3) != 0) dst.Add(0);
        }
        void BeginNode(string name)
        {
            EmitBe32(st, 1u);
            st.AddRange(Encoding.ASCII.GetBytes(name));
            st.Add(0);
            Pad4(st);
        }
        void EndNode() => EmitBe32(st, 2u);
        void PropRaw(string name, byte[] val)
        {
            EmitBe32(st, 3u);
            EmitBe32(st, (uint)val.Length);
            EmitBe32(st, AddString(name));
            st.AddRange(val);
            Pad4(st);
        }
        void PropU32(string name, params uint[] cells)
        {
            var buf = new List<byte>(cells.Length * 4);
            foreach (uint c in cells) EmitBe32(buf, c);
            PropRaw(name, buf.ToArray());
        }
        void PropStr(string name, params string[] items)
        {
            var buf = new List<byte>();
            foreach (string s in items)
            {
                buf.AddRange(Encoding.ASCII.GetBytes(s));
                buf.Add(0);
            }
            PropRaw(name, buf.ToArray());
        }

        BeginNode("");
        PropU32("#address-cells", 2u);
        PropU32("#size-cells", 2u);
        PropStr("model", "Raspberry Pi 4 Model B");
        PropStr("compatible", "raspberrypi,4-model-b", "brcm,bcm2711");

        BeginNode("cpus");
        BeginNode("cpu@0"); EndNode();
        BeginNode("cpu@1"); EndNode();
        EndNode();

        BeginNode("psci");
        PropStr("compatible", "arm,psci-1.0");
        PropStr("method", "smc");
        EndNode();

        BeginNode("pcie@7d500000");
        PropStr("compatible", "brcm,bcm2711-pcie");
        EndNode();

        BeginNode("pcie@4010000000");
        PropStr("compatible", "pci-host-ecam-generic");
        PropU32("reg", 0x00000040u, 0x10000000u, 0x00000000u, 0x10000000u);
        PropU32("bus-range", 0u, 255u);
        EndNode();

        EndNode(); // root
        EmitBe32(st, 9u); // FDT_END

        uint offMemRsvmap = 40u;
        uint offDtStruct = 56u; // 40B header + 16B empty mem_rsvmap
        uint offDtStrings = offDtStruct + (uint)st.Count;
        uint totalSize = offDtStrings + (uint)strings.Count;

        var blob = new List<byte>((int)totalSize);
        EmitBe32(blob, 0xD00DFEEDu);     // magic
        EmitBe32(blob, totalSize);       // totalsize
        EmitBe32(blob, offDtStruct);     // off_dt_struct
        EmitBe32(blob, offDtStrings);    // off_dt_strings
        EmitBe32(blob, offMemRsvmap);    // off_mem_rsvmap
        EmitBe32(blob, 17u);             // version
        EmitBe32(blob, 16u);             // last_comp_version
        EmitBe32(blob, 0u);              // boot_cpuid_phys
        EmitBe32(blob, (uint)strings.Count);
        EmitBe32(blob, (uint)st.Count);
        for (int i = 0; i < 16; i++) blob.Add(0); // empty mem_rsvmap
        blob.AddRange(st);
        blob.AddRange(strings);
        return blob.ToArray();
    }
}
