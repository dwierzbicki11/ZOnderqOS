using System;
using System.Threading;

namespace ZonderqOS.Platform.Arm64
{
    public sealed class Arm64InterruptTimerSnapshot
    {
        public uint CurrentEl;
        public uint SpSel;
        public ulong Daif;
        public bool IrqUnmasked;
        public bool FiqUnmasked;
        public ulong VbarEl1;
        public bool VbarAligned;
        public ulong SctlrEl1;
        public ulong TcrEl1;
        public ulong MairEl1;

        public ulong CntFrqHz;
        public ulong CntPctStart;
        public ulong CntPctEnd;
        public bool CounterAdvancing;
        public ulong CntpCtlEl0;
        public bool TimerEnabled;
        public bool TimerUnmasked;

        public bool BcmSysTimerChecked;
        public uint BcmSysTimerDeltaUs;
        public ulong GenericTimerMeasuredUs;

        public bool GicFound;
        public byte GicVersion;
        public ulong GicDistBase;
        public ulong GicCpuIfBase;
        public ulong GicRedistBase;
        public bool GicItsFound;
        public ulong GicItsBase;

        public bool RtcWallClockValid;
        public string RtcStatus = string.Empty;
    }

    /// <summary>
    /// Live read-only inspection of ARMv8-A exception state, Generic Timer,
    /// BCM2711 1 MHz System Timer cross-check, GICv2/GICv3, and RTC availability.
    /// </summary>
    public static unsafe class Arm64InterruptTimerDiagnostics
    {
        private const ulong Bcm2711SysTimerCloPhys = 0xFE003004UL;

        public static Arm64InterruptTimerSnapshot Capture()
        {
            var s = new Arm64InterruptTimerSnapshot();

            try
            {
                s.CurrentEl = (uint)((Arm64NativeRegs.ReadCurrentEl() >> 2) & 0x3UL);
                s.SpSel = (uint)(Arm64NativeRegs.ReadSpSel() & 0x1UL);
                s.Daif = Arm64NativeRegs.ReadDaif();
                s.IrqUnmasked = (s.Daif & (1UL << 7)) == 0;
                s.FiqUnmasked = (s.Daif & (1UL << 6)) == 0;
                s.VbarEl1 = Arm64NativeRegs.ReadVbarEl1();
                s.VbarAligned = s.VbarEl1 != 0 && (s.VbarEl1 & 0x7FFUL) == 0;
                s.SctlrEl1 = Arm64NativeRegs.ReadSctlrEl1();
                s.TcrEl1 = Arm64NativeRegs.ReadTcrEl1();
                s.MairEl1 = Arm64NativeRegs.ReadMairEl1();

                s.CntFrqHz = Arm64NativeRegs.ReadCntFrqEl0();
                s.CntpCtlEl0 = Arm64NativeRegs.ReadCntpCtlEl0();
                s.TimerEnabled = (s.CntpCtlEl0 & 1UL) != 0;
                s.TimerUnmasked = (s.CntpCtlEl0 & 2UL) == 0;

                s.CntPctStart = Arm64NativeRegs.ReadCntPctEl0();
                for (int i = 0; i < 2000; i++)
                    Arm64NativeRegs.DsbIsh();
                s.CntPctEnd = Arm64NativeRegs.ReadCntPctEl0();
                s.CounterAdvancing = s.CntPctEnd > s.CntPctStart;
            }
            catch { }

            try
            {
                s.GicFound = Arm64BoardInfo.GicFound;
                s.GicVersion = Arm64BoardInfo.GicVersion;
                s.GicDistBase = Arm64BoardInfo.GicDistributorBase;
                s.GicCpuIfBase = Arm64BoardInfo.GicCpuInterfaceBase;
                s.GicRedistBase = Arm64BoardInfo.GicRedistributorBase;
                s.GicItsFound = Arm64BoardInfo.GicItsFound;
                s.GicItsBase = Arm64BoardInfo.GicItsBase;
            }
            catch { }

            // On BCM2711, cross-check Generic Timer (54 MHz) against the independent 1 MHz System Timer (CLO).
            try
            {
                if (Arm64BoardInfo.IsBcm2711 && s.CntFrqHz > 0 && Arm64PageTableMapper.EnsureBcm2711PeripheralWindowMapped())
                {
                    ulong cloVa = Arm64PageTableMapper.HhdmOffset + Bcm2711SysTimerCloPhys;
                    uint cloStart = Volatile.Read(ref *(uint*)cloVa);
                    ulong cntStart = Arm64NativeRegs.ReadCntPctEl0();
                    ulong targetTicks = s.CntFrqHz / 2000UL; // ~500 us
                    if (targetTicks < 100UL) targetTicks = 100UL;

                    int guard = 0;
                    while (Arm64NativeRegs.ReadCntPctEl0() - cntStart < targetTicks && guard++ < 500000) { }

                    ulong cntEnd = Arm64NativeRegs.ReadCntPctEl0();
                    uint cloEnd = Volatile.Read(ref *(uint*)cloVa);
                    s.BcmSysTimerChecked = true;
                    s.BcmSysTimerDeltaUs = cloEnd - cloStart;
                    s.GenericTimerMeasuredUs = ((cntEnd - cntStart) * 1000000UL) / s.CntFrqHz;
                }
            }
            catch { }

            try
            {
                int year = DateTime.UtcNow.Year;
                s.RtcWallClockValid = year >= 2024 && year <= 2099;
                if (s.RtcWallClockValid)
                {
                    s.RtcStatus = "valid (UEFI Runtime / RTC)";
                }
                else if (Arm64BoardInfo.IsBcm2711)
                {
                    s.RtcStatus = "no battery-backed RTC on stock Raspberry Pi 4B (monotonic timer fallback)";
                }
                else
                {
                    s.RtcStatus = "wall clock unavailable (monotonic timer fallback)";
                }
            }
            catch
            {
                s.RtcStatus = "unknown";
            }

            return s;
        }
    }
}
