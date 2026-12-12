using System;
using System.Collections.Generic;
using System.Threading;
using Cosmos.Kernel.Core.Memory;
using Cosmos.Kernel.System.Storage;
using ZonderqOS.Hardware;
using ZonderqOS.Platform.Arm64;
using ZonderqOS.Platform.Arm64.Storage;
using ZonderqOS.SystemCore;

namespace ZonderqOS.Platform
{
    /// <summary>
    /// ARM64 &amp; Raspberry Pi 4B platform health checks (wired into SystemDoctor)
    /// and detailed hardware/firmware diagnostic reporting (used by platdiag / rpi4diag).
    /// </summary>
    public static unsafe class PlatformDiagnostics
    {
        private const ulong Bcm2711GpioBasePhys = 0xFE200000UL;

        public static void RunHealthChecks(List<SystemCheckResult> results)
        {
            if (results == null)
                return;

            var it = Arm64InterruptTimerDiagnostics.Capture();

            // 1. Exception Level, EL1h stack selector, and VBAR alignment
            if (it.CurrentEl == 1u && it.SpSel == 1u && it.VbarAligned)
            {
                results.Add(new SystemCheckResult("arm64-el", SystemCheckSeverity.Pass,
                    "EL1h active (SPSel=1, VBAR=0x" + it.VbarEl1.ToString("X") + ")"));
            }
            else
            {
                results.Add(new SystemCheckResult("arm64-el", SystemCheckSeverity.Fail,
                    "Unexpected EL/stack state: EL=" + it.CurrentEl + " SPSel=" + it.SpSel +
                    " VBAR=0x" + it.VbarEl1.ToString("X")));
            }

            // 2. ARMv8 Generic Timer
            if (it.CntFrqHz > 0 && it.CounterAdvancing && it.TimerEnabled && it.TimerUnmasked)
            {
                string extra = it.BcmSysTimerChecked
                    ? (" bcm1MHz=" + it.BcmSysTimerDeltaUs + "us vs cnt=" + it.GenericTimerMeasuredUs + "us")
                    : string.Empty;
                results.Add(new SystemCheckResult("arm64-timer", SystemCheckSeverity.Pass,
                    "CNTFRQ=" + (it.CntFrqHz / 1000000UL) + "." + ((it.CntFrqHz % 1000000UL) / 100000UL) +
                    " MHz, CNTPCT advancing, CNTP_CTL enabled" + extra));
            }
            else if (it.CntFrqHz > 0 && it.CounterAdvancing)
            {
                results.Add(new SystemCheckResult("arm64-timer", SystemCheckSeverity.Warning,
                    "CNTFRQ=" + it.CntFrqHz + " Hz advancing, CNTP_CTL=0x" + it.CntpCtlEl0.ToString("X")));
            }
            else
            {
                results.Add(new SystemCheckResult("arm64-timer", SystemCheckSeverity.Fail,
                    "ARM Generic Timer invalid (CNTFRQ=" + it.CntFrqHz + ", advancing=" + it.CounterAdvancing + ")"));
            }

            // 3. GIC distributor & IRQ mask state
            if (it.GicFound && it.IrqUnmasked)
            {
                results.Add(new SystemCheckResult("arm64-gic", SystemCheckSeverity.Pass,
                    "GICv" + it.GicVersion + " Dist=0x" + it.GicDistBase.ToString("X") + " IRQs unmasked"));
            }
            else if (it.GicFound)
            {
                results.Add(new SystemCheckResult("arm64-gic", SystemCheckSeverity.Warning,
                    "GICv" + it.GicVersion + " Dist=0x" + it.GicDistBase.ToString("X") + " (DAIF.I masked)"));
            }
            else
            {
                results.Add(new SystemCheckResult("arm64-gic", SystemCheckSeverity.Warning,
                    "ACPI GIC info unavailable (using default GIC mapping)"));
            }

            // 4. Framebuffer
            var fb = Arm64FramebufferDiagnostics.Capture();
            if (fb.Available && fb.Width > 0 && fb.Height > 0)
            {
                results.Add(new SystemCheckResult("arm64-fb", SystemCheckSeverity.Pass,
                    fb.Width + "x" + fb.Height + "x" + fb.BitsPerPixel + " " + fb.PixelFormat +
                    " PTE=" + fb.CachePolicy));
            }
            else
            {
                results.Add(new SystemCheckResult("arm64-fb", SystemCheckSeverity.Warning,
                    "No Limine GOP framebuffer reported"));
            }

            // 5. Raspberry Pi 4B (BCM2711) hardware health checks
            if (Arm64BoardInfo.IsBcm2711)
            {
                if (Bcm2711Mailbox.IsAvailable)
                {
                    results.Add(new SystemCheckResult("rpi4-mailbox", SystemCheckSeverity.Pass,
                        "VideoCore mailbox online (rev=0x" + Bcm2711Mailbox.BoardRevision.ToString("X") +
                        " fw=0x" + Bcm2711Mailbox.FirmwareRevision.ToString("X") + ")"));

                    if (Bcm2711Mailbox.TryGetThrottled(out uint flags))
                    {
                        bool uvNow = (flags & (1u << 0)) != 0u;
                        bool uvPast = (flags & (1u << 16)) != 0u;
                        bool capOrThrot = (flags & ((1u << 1) | (1u << 2) | (1u << 17) | (1u << 18))) != 0u;
                        if (uvNow || uvPast || capOrThrot)
                        {
                            results.Add(new SystemCheckResult("rpi4-power", SystemCheckSeverity.Warning,
                                "Throttled flags=0x" + flags.ToString("X") +
                                (uvNow ? " [UNDER-VOLTAGE NOW]" : uvPast ? " [under-voltage occurred]" : "") +
                                " — check 5V/3A USB-C PSU and cable"));
                        }
                        else
                        {
                            results.Add(new SystemCheckResult("rpi4-power", SystemCheckSeverity.Pass,
                                "Power rail nominal (throttled=0x0)"));
                        }
                    }

                    if (Bcm2711Mailbox.TryGetTemperatureMilliC(out uint mC))
                    {
                        string tempStr = (mC / 1000u) + "." + ((mC % 1000u) / 100u) + " C";
                        if (mC >= 85000u)
                            results.Add(new SystemCheckResult("rpi4-thermal", SystemCheckSeverity.Fail, "SoC temperature CRITICAL: " + tempStr));
                        else if (mC >= 80000u)
                            results.Add(new SystemCheckResult("rpi4-thermal", SystemCheckSeverity.Warning, "SoC temperature HIGH: " + tempStr));
                        else
                            results.Add(new SystemCheckResult("rpi4-thermal", SystemCheckSeverity.Pass, "SoC temperature " + tempStr));
                    }
                }
                else
                {
                    results.Add(new SystemCheckResult("rpi4-mailbox", SystemCheckSeverity.Warning,
                        "VideoCore mailbox unavailable: " + Bcm2711Mailbox.LastError));
                }

                if (PhysicalMemoryDetector.IsUefi3GibCapActive)
                {
                    results.Add(new SystemCheckResult("rpi4-ram-cap", SystemCheckSeverity.Warning,
                        "UEFI 3 GiB RAM limit active on " +
                        (PhysicalMemoryDetector.InstalledBytes / (1024UL * 1024UL)) +
                        " MiB board (required for VL805 3 GiB PCIe DMA unless disabled in EDK2 Setup)"));
                }

                results.Add(new SystemCheckResult("rpi4-sdhci",
                    PlatformStorageInitializer.SdhciRegistered ? SystemCheckSeverity.Pass : SystemCheckSeverity.Warning,
                    "EMMC2 microSD: " + Bcm2711SdhciBlockDevice.LastStatus));
            }
        }

        public static List<string> BuildReportLines()
        {
            var lines = new List<string>(48);
            CpuHardwareInfo cpu = CpuHardwareInfo.Detect();
            var it = Arm64InterruptTimerDiagnostics.Capture();
            var fb = Arm64FramebufferDiagnostics.Capture();

            lines.Add("=== ZonderqOS ARM64 Platform Diagnostics ===");
            lines.Add("Board:         " + Arm64BoardInfo.BoardName + " (kind=" + Arm64BoardInfo.Kind + ")");
            lines.Add("Firmware:      " + Arm64BoardInfo.FirmwareInterface +
                      " (ACPI=" + Arm64BoardInfo.AcpiPresent + ", DTB=" + Arm64BoardInfo.DeviceTreePresent + ")");
            if (Arm64BoardInfo.DeviceTreePresent && !string.IsNullOrEmpty(Arm64BoardInfo.DeviceTree.Compatible))
                lines.Add("DTB Compat:    " + Arm64BoardInfo.DeviceTree.Compatible);

            lines.Add("CPU:           " + cpu.Brand);
            lines.Add("MIDR / MPIDR:  0x" + cpu.Midr.ToString("X8") + " / 0x" + cpu.Mpidr.ToString("X") +
                      " (PA=" + cpu.PhysicalAddressBits + "-bit, EL2=" + cpu.VirtualizationSupported +
                      ", Hypervisor=" + cpu.HypervisorPresent + ")");
            lines.Add("Cache:         L1I=" + FormatBytes(cpu.L1InstructionBytes) +
                      " L1D=" + FormatBytes(cpu.L1DataBytes) +
                      " L2=" + FormatBytes(cpu.L2Bytes) +
                      " L3=" + FormatBytes(cpu.L3Bytes) +
                      " line=" + cpu.CacheLineBytes + " B");
            lines.Add("ISA Flags:     " + cpu.Features);

            lines.Add("Exception/MMU: CurrentEL=EL" + it.CurrentEl +
                      " SPSel=" + it.SpSel + (it.SpSel == 1 ? " (EL1h)" : " (EL1t)") +
                      " DAIF=0x" + it.Daif.ToString("X") +
                      " VBAR=0x" + it.VbarEl1.ToString("X"));
            lines.Add("SysRegs:       SCTLR=0x" + it.SctlrEl1.ToString("X") +
                      " TCR=0x" + it.TcrEl1.ToString("X") +
                      " MAIR=0x" + it.MairEl1.ToString("X") +
                      " PT-Pool=" + Arm64PageTableMapper.TablesUsed + "/" + Arm64PageTableMapper.TablesCapacity);

            lines.Add("GIC:           found=" + it.GicFound + " v" + it.GicVersion +
                      " Dist=0x" + it.GicDistBase.ToString("X") +
                      " CpuIf=0x" + it.GicCpuIfBase.ToString("X") +
                      " Redist=0x" + it.GicRedistBase.ToString("X") +
                      " ITS=" + (it.GicItsFound ? ("0x" + it.GicItsBase.ToString("X")) : "none"));
            lines.Add("Generic Timer: CNTFRQ=" + it.CntFrqHz + " Hz" +
                      " advancing=" + it.CounterAdvancing +
                      " CNTP_CTL=0x" + it.CntpCtlEl0.ToString("X") +
                      " RTC=" + it.RtcStatus);
            if (it.BcmSysTimerChecked)
                lines.Add("BCM 1MHz Check:CLO delta=" + it.BcmSysTimerDeltaUs + " us vs GenericTimer=" + it.GenericTimerMeasuredUs + " us");

            ulong usableMb = PhysicalMemoryDetector.UsableBytes / (1024UL * 1024UL);
            ulong lowMb = PhysicalMemoryDetector.LowMemUsableBytes / (1024UL * 1024UL);
            ulong highMb = PhysicalMemoryDetector.HighMemUsableBytes / (1024UL * 1024UL);
            ulong poolMb = PhysicalMemoryDetector.HeapPoolBytes / (1024UL * 1024UL);
            ulong freePages = 0;
            try { freePages = PageAllocator.FreePageCount; } catch { }
            lines.Add("Memory:        Usable=" + usableMb + " MiB (Low<4G=" + lowMb + " MiB, High>=4G=" + highMb +
                      " MiB) HeapPool=" + poolMb + " MiB FreePages=" + freePages);
            lines.Add("Installed RAM: " +
                      (PhysicalMemoryDetector.InstalledBytesConfirmed
                          ? ((PhysicalMemoryDetector.InstalledBytes / (1024UL * 1024UL)) + " MiB")
                          : "unknown") +
                      " [" + PhysicalMemoryDetector.InstalledSourceText + "]");
            if (PhysicalMemoryDetector.VideoCoreMemoryBytes > 0)
                lines.Add("VideoCore RAM: " + (PhysicalMemoryDetector.VideoCoreMemoryBytes / (1024UL * 1024UL)) +
                          " MiB | UEFI 3 GiB Cap=" + PhysicalMemoryDetector.IsUefi3GibCapActive);

            if (fb.Available)
            {
                lines.Add("Framebuffer:   " + fb.Width + "x" + fb.Height + "x" + fb.BitsPerPixel +
                          " pitch=" + fb.Pitch + " (pad=" + fb.StridePaddingBytes + ") " + fb.PixelFormat);
                lines.Add("FB Mapping:    VA=0x" + fb.VirtualAddress.ToString("X") +
                          " PA=0x" + fb.PhysicalAddress.ToString("X") +
                          " PTE=" + fb.CachePolicy);
            }
            else
            {
                lines.Add("Framebuffer:   unavailable");
            }

            List<DeviceDescriptor> pci;
            bool pciOk = PciSysfsProvider.TryDiscover(out pci);
            lines.Add("PCIe / ECAM:   source=" + PciSysfsProvider.LastSource +
                      " discovered=" + (pciOk && pci != null ? pci.Count : 0));

            lines.Add("Storage:       CosmosDevices=" + StorageManager.DeviceCount +
                      " EMMC2=" + Bcm2711SdhciBlockDevice.LastStatus +
                      " settleWaitMs=" + PlatformStorageInitializer.SettleWaitMs);

            if (Arm64BoardInfo.IsBcm2711)
            {
                lines.Add("RPi4 UART Mux: " + DescribeRpi4Gpio14UartMux());
                if (Bcm2711Mailbox.IsAvailable)
                {
                    var rev = Bcm2711BoardRevision.Decode(Bcm2711Mailbox.BoardRevision);
                    lines.Add("RPi4 OTP Rev:  0x" + Bcm2711Mailbox.BoardRevision.ToString("X") +
                              " (" + rev.ModelName + " PCB " + rev.PcbRevision + ", " + rev.ManufacturerName +
                              ", Serial=0x" + Bcm2711Mailbox.BoardSerial.ToString("X16") + ")");
                    lines.Add("RPi4 Clocks:   ARM=" + (Bcm2711Mailbox.ArmClockHz / 1000000u) +
                              "/" + (Bcm2711Mailbox.ArmMaxClockHz / 1000000u) +
                              " MHz, EMMC2=" + (Bcm2711Mailbox.Emmc2ClockHz / 1000000u) + " MHz");
                    if (Bcm2711Mailbox.TryGetTemperatureMilliC(out uint mC))
                        lines.Add("RPi4 Thermal:  " + (mC / 1000u) + "." + ((mC % 1000u) / 100u) + " C");
                    if (Bcm2711Mailbox.TryGetThrottled(out uint throt))
                        lines.Add("RPi4 Power:    throttled=0x" + throt.ToString("X8"));
                }
            }

            return lines;
        }

        public static void DumpToSerial(List<string> lines)
        {
            if (lines == null) return;
            for (int i = 0; i < lines.Count; i++)
            {
                SerialMemoryTelemetry.WriteAscii("[PLATDIAG] ");
                SerialMemoryTelemetry.WriteAscii(lines[i]);
                SerialMemoryTelemetry.WriteChar('\n');
            }
        }

        private static string DescribeRpi4Gpio14UartMux()
        {
            try
            {
                if (!Arm64PageTableMapper.EnsureBcm2711PeripheralWindowMapped())
                    return "MMIO unmapped";
                ulong hhdm = Arm64PageTableMapper.HhdmOffset;
                uint gpfsel1 = Volatile.Read(ref *(uint*)(hhdm + Bcm2711GpioBasePhys + 0x04UL));
                uint fn14 = (gpfsel1 >> 12) & 0x7u;
                uint fn15 = (gpfsel1 >> 15) & 0x7u;
                string mode = fn14 == 4u ? "ALT0 (PL011 UART0 0xFE201000)"
                            : fn14 == 2u ? "ALT5 (Mini-UART 0xFE215040)"
                            : "GPFSEL1 fn=" + fn14;
                return "GPIO14=" + fn14 + " GPIO15=" + fn15 + " -> " + mode;
            }
            catch
            {
                return "unavailable";
            }
        }

        private static string FormatBytes(ulong bytes)
        {
            if (bytes == 0) return "N/A";
            if (bytes >= 1024UL * 1024UL) return (bytes / (1024UL * 1024UL)) + " MiB";
            if (bytes >= 1024UL) return (bytes / 1024UL) + " KiB";
            return bytes + " B";
        }
    }
}
