using System;
using System.Threading;
using Cosmos.Kernel.HAL.Devices.Storage;

namespace ZonderqOS.Platform.Arm64.Storage
{
#pragma warning disable COSMOS0003
    /// <summary>
    /// Native BCM2711 Arasan EMMC2 (0xFE340000) SDHCI v3.0 PIO block device driver
    /// for Raspberry Pi 4B microSD cards (SD / SDHC / SDXC).
    ///
    /// Every register access is strictly 32-bit aligned as required by BCM2711 Arasan
    /// EMMC2 silicon (8-bit and 16-bit MMIO writes are dropped or corrupted on Pi 4).
    /// </summary>
    public sealed unsafe class Bcm2711SdhciBlockDevice : IBlockDevice, IRemovableMedia
    {
        private const ulong Emmc2PhysBase = 0xFE340000UL;
        private const ulong SectorBytes = 512UL;
        private const int MaxBlocksPerTransfer = 64;

        private readonly ulong regs;
        private readonly bool highCapacity;
        private readonly bool readOnly;
        private readonly ulong blockCount;
        private readonly string deviceName;

        public static string LastStatus { get; private set; } = "not probed";
        public static Bcm2711SdhciBlockDevice Instance { get; private set; }

        private Bcm2711SdhciBlockDevice(ulong regsVirt, ulong sectors, bool sdhc, bool isReadOnly, string name)
        {
            regs = regsVirt;
            blockCount = sectors;
            highCapacity = sdhc;
            readOnly = isReadOnly;
            deviceName = name;
        }

        public ulong BlockCount => blockCount;
        public ulong BlockSize => SectorBytes;
        public string Name => deviceName;
        public bool IsReadOnly => readOnly;
        public bool IsRemovable => true;
        public bool HasMedia => (ReadReg(SdhciProtocol.RegPresentState) & SdhciProtocol.PresentCardInserted) != 0u;

        public static bool TryInitialize(out Bcm2711SdhciBlockDevice device)
        {
            device = null;

            if (!Arm64BoardInfo.IsBcm2711)
            {
                LastStatus = "skipped (not a BCM2711 board)";
                return false;
            }

            if (!Arm64PageTableMapper.EnsureBcm2711PeripheralWindowMapped())
            {
                LastStatus = "failed (BCM2711 MMIO window unmapped)";
                return false;
            }

            ulong regsVirt = Arm64PageTableMapper.HhdmOffset + Emmc2PhysBase;
            if (regsVirt == Emmc2PhysBase)
            {
                LastStatus = "failed (HHDM unavailable)";
                return false;
            }

            uint present = Volatile.Read(ref *(uint*)(regsVirt + SdhciProtocol.RegPresentState));
            if ((present & SdhciProtocol.PresentCardInserted) == 0u)
            {
                LastStatus = "no microSD card inserted";
                return false;
            }

            bool isRo = (present & SdhciProtocol.PresentWriteProtectPin) == 0u;

            // Resolve EMMC2 base clock (Mailbox -> CAPABILITIES0 -> 100 MHz fallback)
            uint baseClockHz = 0u;
            if (Bcm2711Mailbox.IsAvailable)
                baseClockHz = Bcm2711Mailbox.Emmc2ClockHz;
            if (baseClockHz == 0u)
            {
                uint caps0 = Volatile.Read(ref *(uint*)(regsVirt + SdhciProtocol.RegCapabilities0));
                uint capMhz = (caps0 >> 8) & 0xFFu;
                if (capMhz >= 10u && capMhz <= 250u)
                    baseClockHz = capMhz * 1000000u;
            }
            if (baseClockHz == 0u)
                baseClockHz = 100000000u;

            // 1. Software Reset All
            WriteReg(regsVirt, SdhciProtocol.RegClockTimeoutReset, SdhciProtocol.ResetAll);
            if (!WaitUntilClear(regsVirt, SdhciProtocol.RegClockTimeoutReset, SdhciProtocol.ResetAll, 200))
            {
                LastStatus = "failed (EMMC2 reset timeout)";
                return false;
            }

            // 2. Enable 3.3V bus power and 400 kHz identification clock + max data timeout (0xE)
            WriteReg(regsVirt, SdhciProtocol.RegHostCtrlPower, SdhciProtocol.PowerBusOn | SdhciProtocol.PowerVoltage33V);
            DelayMicros(2000);
            if (!ConfigureClock(regsVirt, baseClockHz, 400000u))
            {
                LastStatus = "failed (400 kHz clock stabilization timeout)";
                return false;
            }

            // 3. Polled mode: enable all status flags, keep IRQ line signals masked
            WriteReg(regsVirt, SdhciProtocol.RegIntStatus, 0xFFFFFFFFu);
            WriteReg(regsVirt, SdhciProtocol.RegIntStatusEnable, 0xFFFFFFFFu);
            WriteReg(regsVirt, SdhciProtocol.RegIntSignalEnable, 0u);
            DelayMicros(1000);

            // 4. CMD0 (GO_IDLE_STATE)
            if (!SendCommand(regsVirt, 0, 0u, SdhciResponseType.None, out _, out _, out _, out _))
            {
                LastStatus = "failed (CMD0)";
                return false;
            }

            // 5. CMD8 (SEND_IF_COND, 2.7-3.6V + check pattern 0xAA)
            bool v2Card = SendCommand(regsVirt, 8, 0x000001AAu, SdhciResponseType.R7, out uint r8, out _, out _, out _)
                          && (r8 & 0xFFu) == 0xAAu;
            if (!v2Card)
                ResetCmdDat(regsVirt);

            // 6. ACMD41 (SD_SEND_OP_COND) up to 1200 ms
            uint acmd41Arg = 0x00FF8000u | (v2Card ? 0x40000000u : 0u);
            uint ocr = 0u;
            ulong deadline = DeadlineFromMs(1200);
            bool ready = false;
            while (Arm64NativeRegs.ReadCntPctEl0() < deadline)
            {
                if (!SendCommand(regsVirt, 55, 0u, SdhciResponseType.R1, out _, out _, out _, out _))
                {
                    ResetCmdDat(regsVirt);
                    DelayMicros(5000);
                    continue;
                }
                if (SendCommand(regsVirt, 41, acmd41Arg, SdhciResponseType.R3, out ocr, out _, out _, out _) &&
                    (ocr & 0x80000000u) != 0u)
                {
                    ready = true;
                    break;
                }
                DelayMicros(10000);
            }
            if (!ready)
            {
                LastStatus = "failed (ACMD41 card power-up timeout)";
                return false;
            }
            bool sdhc = (ocr & 0x40000000u) != 0u;

            // 7. CMD2 (ALL_SEND_CID)
            if (!SendCommand(regsVirt, 2, 0u, SdhciResponseType.R2, out uint cid0, out uint cid1, out uint cid2, out uint cid3))
            {
                LastStatus = "failed (CMD2 CID)";
                return false;
            }
            SdhciCidInfo cid = SdhciProtocol.ParseCidInfo(cid3, cid2, cid1, cid0);

            // 8. CMD3 (SEND_RELATIVE_ADDR)
            if (!SendCommand(regsVirt, 3, 0u, SdhciResponseType.R6, out uint r3, out _, out _, out _))
            {
                LastStatus = "failed (CMD3 RCA)";
                return false;
            }
            uint rca = r3 & 0xFFFF0000u;

            // 9. CMD9 (SEND_CSD) -> decode real sector capacity
            if (!SendCommand(regsVirt, 9, rca, SdhciResponseType.R2, out uint csd0, out uint csd1, out uint csd2, out uint csd3))
            {
                LastStatus = "failed (CMD9 CSD)";
                return false;
            }
            ulong sectors = SdhciProtocol.ParseCsdSectorCount(csd3, csd2, csd1, csd0);
            if (sectors == 0UL)
            {
                LastStatus = "failed (invalid CSD capacity)";
                return false;
            }

            // 10. CMD7 (SELECT_CARD)
            if (!SendCommand(regsVirt, 7, rca, SdhciResponseType.R1b, out _, out _, out _, out _))
            {
                LastStatus = "failed (CMD7 select)";
                return false;
            }

            // 11. SDSC requires explicit CMD16 (SET_BLOCKLEN = 512)
            if (!sdhc)
            {
                if (!SendCommand(regsVirt, 16, 512u, SdhciResponseType.R1, out _, out _, out _, out _))
                {
                    LastStatus = "failed (CMD16 blocklen)";
                    return false;
                }
            }

            // 12. Switch to 4-bit bus width (ACMD6 arg=2) and 25 MHz transfer clock
            if (SendCommand(regsVirt, 55, rca, SdhciResponseType.R1, out _, out _, out _, out _) &&
                SendCommand(regsVirt, 6, 2u, SdhciResponseType.R1, out _, out _, out _, out _))
            {
                uint hc = ReadReg(regsVirt, SdhciProtocol.RegHostCtrlPower);
                WriteReg(regsVirt, SdhciProtocol.RegHostCtrlPower, hc | SdhciProtocol.HostCtrl4BitBus);
            }
            else
            {
                ResetCmdDat(regsVirt);
            }

            ConfigureClock(regsVirt, baseClockHz, 25000000u);

            string prod = string.IsNullOrEmpty(cid.ProductName) ? "SD" : cid.ProductName;
            string name = "mmcblk0-emmc2-" + prod;
            device = new Bcm2711SdhciBlockDevice(regsVirt, sectors, sdhc, isRo, name);
            Instance = device;
            ulong mb = (sectors * SectorBytes) / (1024UL * 1024UL);
            LastStatus = "online (" + prod + ", " + mb + " MiB, " + (sdhc ? "SDHC/SDXC" : "SDSC") +
                         (isRo ? ", read-only" : ", rw") + ")";
            return true;
        }

        public void ReadBlock(ulong blockNo, ulong blockCount, Span<byte> data)
        {
            ValidateTransfer(blockNo, blockCount, data.Length);

            ulong remaining = blockCount;
            ulong lba = blockNo;
            int offset = 0;

            while (remaining > 0UL)
            {
                int chunk = remaining > (ulong)MaxBlocksPerTransfer ? MaxBlocksPerTransfer : (int)remaining;
                ReadChunk(lba, chunk, data.Slice(offset, chunk * (int)SectorBytes));
                lba += (ulong)chunk;
                offset += chunk * (int)SectorBytes;
                remaining -= (ulong)chunk;
            }
        }

        public void WriteBlock(ulong blockNo, ulong blockCount, ReadOnlySpan<byte> data)
        {
            if (readOnly)
                throw new InvalidOperationException("BCM2711 microSD card is write-protected.");
            ValidateTransfer(blockNo, blockCount, data.Length);

            ulong remaining = blockCount;
            ulong lba = blockNo;
            int offset = 0;

            while (remaining > 0UL)
            {
                int chunk = remaining > (ulong)MaxBlocksPerTransfer ? MaxBlocksPerTransfer : (int)remaining;
                WriteChunk(lba, chunk, data.Slice(offset, chunk * (int)SectorBytes));
                lba += (ulong)chunk;
                offset += chunk * (int)SectorBytes;
                remaining -= (ulong)chunk;
            }
        }

        public void Flush()
        {
            Arm64NativeRegs.DsbSy();
        }

        private void ValidateTransfer(ulong blockNo, ulong count, int bufferBytes)
        {
            if (count == 0UL || blockNo >= blockCount || count > blockCount - blockNo)
                throw new ArgumentOutOfRangeException(nameof(blockNo));
            ulong needed = count * SectorBytes;
            if (needed > int.MaxValue || (ulong)bufferBytes < needed)
                throw new ArgumentException("SDHCI transfer buffer is too small.");
        }

        private void ReadChunk(ulong lba, int blocks, Span<byte> dst)
        {
            if (!WaitUntilClear(regs, SdhciProtocol.RegPresentState,
                    SdhciProtocol.PresentCmdInhibit | SdhciProtocol.PresentDatInhibit, 500))
            {
                ResetCmdDat(regs);
                throw new TimeoutException("SDHCI busy before read.");
            }

            WriteReg(regs, SdhciProtocol.RegIntStatus, 0xFFFFFFFFu);
            // Block Size = 512 (low 16), Block Count = blocks (high 16)
            WriteReg(regs, SdhciProtocol.RegBlkSizeCount, ((uint)blocks << 16) | 512u);

            uint arg = highCapacity ? checked((uint)lba) : checked((uint)(lba * SectorBytes));
            bool multi = blocks > 1;
            byte cmdIdx = multi ? (byte)18 : (byte)17;
            uint cmdTm = SdhciProtocol.BuildCommandWord(
                cmdIdx, SdhciResponseType.R1, isData: true, isRead: true,
                multiBlock: multi, blockCountEnable: multi, autoCmd12: multi);

            WriteReg(regs, SdhciProtocol.RegArg1, arg);
            WriteReg(regs, SdhciProtocol.RegCmdTm, cmdTm);

            if (!WaitForIntBit(regs, SdhciProtocol.IntCmdComplete, 500))
            {
                ResetCmdDat(regs);
                throw new TimeoutException("SDHCI read command failed.");
            }
            WriteReg(regs, SdhciProtocol.RegIntStatus, SdhciProtocol.IntCmdComplete);

            int bytePos = 0;
            for (int b = 0; b < blocks; b++)
            {
                if (!WaitForIntBit(regs, SdhciProtocol.IntBufReadReady, 500))
                {
                    ResetCmdDat(regs);
                    throw new TimeoutException("SDHCI read FIFO ready timeout.");
                }
                WriteReg(regs, SdhciProtocol.RegIntStatus, SdhciProtocol.IntBufReadReady);

                for (int w = 0; w < 128; w++)
                {
                    uint word = ReadReg(regs, SdhciProtocol.RegData);
                    dst[bytePos++] = (byte)word;
                    dst[bytePos++] = (byte)(word >> 8);
                    dst[bytePos++] = (byte)(word >> 16);
                    dst[bytePos++] = (byte)(word >> 24);
                }
            }

            if (!WaitForIntBit(regs, SdhciProtocol.IntTransferComplete, 500))
            {
                ResetCmdDat(regs);
                throw new TimeoutException("SDHCI read transfer complete timeout.");
            }
            WriteReg(regs, SdhciProtocol.RegIntStatus, SdhciProtocol.IntTransferComplete);
        }

        private void WriteChunk(ulong lba, int blocks, ReadOnlySpan<byte> src)
        {
            if (!WaitUntilClear(regs, SdhciProtocol.RegPresentState,
                    SdhciProtocol.PresentCmdInhibit | SdhciProtocol.PresentDatInhibit, 500))
            {
                ResetCmdDat(regs);
                throw new TimeoutException("SDHCI busy before write.");
            }

            WriteReg(regs, SdhciProtocol.RegIntStatus, 0xFFFFFFFFu);
            WriteReg(regs, SdhciProtocol.RegBlkSizeCount, ((uint)blocks << 16) | 512u);

            uint arg = highCapacity ? checked((uint)lba) : checked((uint)(lba * SectorBytes));
            bool multi = blocks > 1;
            byte cmdIdx = multi ? (byte)25 : (byte)24;
            uint cmdTm = SdhciProtocol.BuildCommandWord(
                cmdIdx, SdhciResponseType.R1, isData: true, isRead: false,
                multiBlock: multi, blockCountEnable: multi, autoCmd12: multi);

            WriteReg(regs, SdhciProtocol.RegArg1, arg);
            WriteReg(regs, SdhciProtocol.RegCmdTm, cmdTm);

            if (!WaitForIntBit(regs, SdhciProtocol.IntCmdComplete, 500))
            {
                ResetCmdDat(regs);
                throw new TimeoutException("SDHCI write command failed.");
            }
            WriteReg(regs, SdhciProtocol.RegIntStatus, SdhciProtocol.IntCmdComplete);

            int bytePos = 0;
            for (int b = 0; b < blocks; b++)
            {
                if (!WaitForIntBit(regs, SdhciProtocol.IntBufWriteReady, 1000))
                {
                    ResetCmdDat(regs);
                    throw new TimeoutException("SDHCI write FIFO ready timeout.");
                }
                WriteReg(regs, SdhciProtocol.RegIntStatus, SdhciProtocol.IntBufWriteReady);

                for (int w = 0; w < 128; w++)
                {
                    uint word = (uint)src[bytePos]
                              | ((uint)src[bytePos + 1] << 8)
                              | ((uint)src[bytePos + 2] << 16)
                              | ((uint)src[bytePos + 3] << 24);
                    bytePos += 4;
                    WriteReg(regs, SdhciProtocol.RegData, word);
                }
            }

            if (!WaitForIntBit(regs, SdhciProtocol.IntTransferComplete, 1000))
            {
                ResetCmdDat(regs);
                throw new TimeoutException("SDHCI write transfer complete timeout.");
            }
            WriteReg(regs, SdhciProtocol.RegIntStatus, SdhciProtocol.IntTransferComplete);
        }

        private static bool ConfigureClock(ulong regsVirt, uint baseClockHz, uint targetHz)
        {
            // Stop SD clock first while keeping data timeout counter = 0xE
            uint cur = ReadReg(regsVirt, SdhciProtocol.RegClockTimeoutReset);
            WriteReg(regsVirt, SdhciProtocol.RegClockTimeoutReset, cur & ~SdhciProtocol.ClkSdEnable);
            DelayMicros(50);

            uint low16 = SdhciProtocol.ComputeClockControlLow16(baseClockHz, targetHz);
            uint clkWord = (0x000Eu << 16) | low16;
            WriteReg(regsVirt, SdhciProtocol.RegClockTimeoutReset, clkWord);

            ulong deadline = DeadlineFromMs(200);
            while ((ReadReg(regsVirt, SdhciProtocol.RegClockTimeoutReset) & SdhciProtocol.ClkInternalStable) == 0u)
            {
                if (Arm64NativeRegs.ReadCntPctEl0() >= deadline)
                    return false;
            }

            WriteReg(regsVirt, SdhciProtocol.RegClockTimeoutReset, clkWord | SdhciProtocol.ClkSdEnable);
            DelayMicros(100);
            return true;
        }

        private static bool SendCommand(
            ulong regsVirt,
            byte cmdIndex,
            uint arg,
            SdhciResponseType respType,
            out uint r0,
            out uint r1,
            out uint r2,
            out uint r3)
        {
            r0 = r1 = r2 = r3 = 0u;
            uint inhibitMask = respType == SdhciResponseType.R1b
                ? (SdhciProtocol.PresentCmdInhibit | SdhciProtocol.PresentDatInhibit)
                : SdhciProtocol.PresentCmdInhibit;
            if (!WaitUntilClear(regsVirt, SdhciProtocol.RegPresentState, inhibitMask, 200))
                return false;

            WriteReg(regsVirt, SdhciProtocol.RegIntStatus, 0xFFFFFFFFu);
            WriteReg(regsVirt, SdhciProtocol.RegArg1, arg);
            WriteReg(regsVirt, SdhciProtocol.RegCmdTm, SdhciProtocol.BuildCommandWord(cmdIndex, respType));

            if (!WaitForIntBit(regsVirt, SdhciProtocol.IntCmdComplete, 300))
                return false;
            WriteReg(regsVirt, SdhciProtocol.RegIntStatus, SdhciProtocol.IntCmdComplete);

            r0 = ReadReg(regsVirt, SdhciProtocol.RegResp0);
            r1 = ReadReg(regsVirt, SdhciProtocol.RegResp1);
            r2 = ReadReg(regsVirt, SdhciProtocol.RegResp2);
            r3 = ReadReg(regsVirt, SdhciProtocol.RegResp3);

            if (respType == SdhciResponseType.R1b)
            {
                if (!WaitForIntBit(regsVirt, SdhciProtocol.IntTransferComplete, 500))
                    return false;
                WriteReg(regsVirt, SdhciProtocol.RegIntStatus, SdhciProtocol.IntTransferComplete);
            }

            return true;
        }

        private static void ResetCmdDat(ulong regsVirt)
        {
            uint cur = ReadReg(regsVirt, SdhciProtocol.RegClockTimeoutReset);
            WriteReg(regsVirt, SdhciProtocol.RegClockTimeoutReset, cur | SdhciProtocol.ResetCmd | SdhciProtocol.ResetDat);
            WaitUntilClear(regsVirt, SdhciProtocol.RegClockTimeoutReset, SdhciProtocol.ResetCmd | SdhciProtocol.ResetDat, 100);
            WriteReg(regsVirt, SdhciProtocol.RegIntStatus, 0xFFFFFFFFu);
        }

        private static bool WaitForIntBit(ulong regsVirt, uint bit, int timeoutMs)
        {
            ulong deadline = DeadlineFromMs(timeoutMs);
            while (true)
            {
                uint st = ReadReg(regsVirt, SdhciProtocol.RegIntStatus);
                if ((st & SdhciProtocol.IntErrorMask) != 0u)
                    return false;
                if ((st & bit) != 0u)
                    return true;
                if (Arm64NativeRegs.ReadCntPctEl0() >= deadline)
                    return false;
            }
        }

        private static bool WaitUntilClear(ulong regsVirt, ulong offset, uint mask, int timeoutMs)
        {
            ulong deadline = DeadlineFromMs(timeoutMs);
            while ((ReadReg(regsVirt, offset) & mask) != 0u)
            {
                if (Arm64NativeRegs.ReadCntPctEl0() >= deadline)
                    return false;
            }
            return true;
        }

        private uint ReadReg(ulong offset) => ReadReg(regs, offset);

        private static uint ReadReg(ulong baseVirt, ulong offset)
        {
            return Volatile.Read(ref *(uint*)(baseVirt + offset));
        }

        private static void WriteReg(ulong baseVirt, ulong offset, uint value)
        {
            Volatile.Write(ref *(uint*)(baseVirt + offset), value);
            Arm64NativeRegs.DsbSy();
        }

        private static ulong DeadlineFromMs(int ms)
        {
            ulong freq = Arm64NativeRegs.ReadCntFrqEl0();
            ulong now = Arm64NativeRegs.ReadCntPctEl0();
            if (freq == 0UL) freq = 54000000UL;
            return now + (freq * (ulong)ms) / 1000UL;
        }

        private static void DelayMicros(ulong us)
        {
            ulong freq = Arm64NativeRegs.ReadCntFrqEl0();
            if (freq == 0UL) freq = 54000000UL;
            ulong start = Arm64NativeRegs.ReadCntPctEl0();
            ulong ticks = (freq * us) / 1000000UL;
            if (ticks == 0UL) ticks = 1UL;
            while (Arm64NativeRegs.ReadCntPctEl0() - start < ticks) { }
        }
    }
#pragma warning restore COSMOS0003
}
