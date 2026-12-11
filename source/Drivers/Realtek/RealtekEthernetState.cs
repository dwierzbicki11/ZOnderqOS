#pragma warning disable COSMOS0003 // the Cosmos driver kit is marked experimental
using System;
using System.Runtime.InteropServices;
using System.Threading;
using Cosmos.Kernel.HAL.Devices.Network;
using Cosmos.Kernel.HAL.DriverKit;
using Cosmos.Kernel.HAL.DriverKit.Interrupts;
using Cosmos.Kernel.HAL.DriverKit.Resources;
using Cosmos.Kernel.HAL.DriverKit.Threading;
using R = ZonderqOS.Drivers.Realtek.RealtekRegisters;

namespace ZonderqOS.Drivers.Realtek
{
    /// <summary>
    /// One Realtek controller: its C+ descriptor rings (16-byte descriptors: opts1,
    /// opts2, 64-bit buffer address), the transmit path the stack calls and the
    /// receive drain the kit worker runs. The chip owns a descriptor while DescOwn is
    /// set; the driver hands a receive descriptor back by setting it again.
    /// </summary>
    internal sealed class RealtekEthernetState : INetworkInterface
    {
        internal const int RxCount = 64;
        internal const int TxCount = 32;
        internal const int DescriptorBytes = 16;
        internal const int RxRingBytes = RxCount * DescriptorBytes;
        internal const int TxRingBytes = TxCount * DescriptorBytes;
        internal const int RingAlignment = 256;
        internal const int BufferBytes = 2048;
        internal const int BufferAlignment = 4096;
        internal const int RxBuffersBytes = RxCount * BufferBytes;
        internal const int TxBuffersBytes = TxCount * BufferBytes;
        /// <summary>Largest frame the chip accepts (1518 + VLAN tag + FCS, rounded): never spans two buffers.</summary>
        internal const ushort MaxFrameBytes = 1536;
        private const int MinFrameBytes = 60;          // short frames are padded (some chips do not)
        private const int FcsBytes = 4;

        private readonly DeviceBinding _binding;
        private readonly RegisterWindow _registers;
        private readonly MacAddress _mac;
        private readonly RealtekChip _chip;
        private readonly DmaBuffer _rxRing;
        private readonly DmaBuffer _txRing;
        private readonly DmaBuffer _rxBuffers;
        private readonly DmaBuffer _txBuffers;
        private DeviceLock? _lock;
        private NetworkSink? _sink;
        private WorkItem? _drainWork;
        private int _rxNext;
        private int _txNext;
        private volatile bool _linkUp;
        private volatile bool _hasLine;

        public static long FramesReceived;
        public static long FramesTransmitted;
        public static long ReceiveErrors;
        public static long TransmitRingFull;
        public static long Interrupts;

        internal RealtekEthernetState(DeviceBinding binding, RegisterWindow registers, MacAddress mac, RealtekChip chip,
            DmaBuffer rxRing, DmaBuffer txRing, DmaBuffer rxBuffers, DmaBuffer txBuffers)
        {
            _binding = binding;
            _registers = registers;
            _mac = mac;
            _chip = chip;
            _rxRing = rxRing;
            _txRing = txRing;
            _rxBuffers = rxBuffers;
            _txBuffers = txBuffers;
        }

        public string Name => "rtl8169";
        public MacAddress MacAddress => _mac;
        public bool LinkUp
        {
            get => _linkUp;
            internal set => _linkUp = value;
        }

        internal RegisterWindow Registers => _registers;
        internal bool HasLine { get => _hasLine; set => _hasLine = value; }
        internal DeviceLock? Lock { get => _lock; set => _lock = value; }
        internal NetworkSink? Sink { get => _sink; set => _sink = value; }
        internal WorkItem? DrainWork { get => _drainWork; set => _drainWork = value; }

        /// <summary>Every receive descriptor owned by the chip with its buffer; transmit descriptors empty.</summary>
        internal void InitializeRings()
        {
            Span<uint> rx = MemoryMarshal.Cast<byte, uint>(_rxRing.Span);
            for (int i = 0; i < RxCount; i++)
            {
                ulong address = _rxBuffers.PhysicalAddress + (ulong)(i * BufferBytes);
                rx[i * 4 + 1] = 0;
                rx[i * 4 + 2] = (uint)address;
                rx[i * 4 + 3] = (uint)(address >> 32);
                rx[i * 4] = RxOwnedOpts(i);
            }

            Span<uint> tx = MemoryMarshal.Cast<byte, uint>(_txRing.Span);
            for (int i = 0; i < TxCount; i++)
            {
                ulong address = _txBuffers.PhysicalAddress + (ulong)(i * BufferBytes);
                tx[i * 4 + 1] = 0;
                tx[i * 4 + 2] = (uint)address;
                tx[i * 4 + 3] = (uint)(address >> 32);
                tx[i * 4] = i == TxCount - 1 ? R.DescRingEnd : 0u;
            }
            DmaBuffer.WriteBarrier();
            _rxNext = 0;
            _txNext = 0;
        }

        private static uint RxOwnedOpts(int index)
        {
            return R.DescOwn | (index == RxCount - 1 ? R.DescRingEnd : 0u) | (uint)BufferBytes;
        }

        /// <summary>Queues one frame. Called by the stack; false when the ring is full or the frame too long.</summary>
        public bool Transmit(ReadOnlySpan<byte> frame)
        {
            DeviceLock? deviceLock = _lock;
            if (deviceLock is null || frame.Length == 0 || frame.Length > MaxFrameBytes)
                return false;

            using (deviceLock.Acquire())
            {
                int slot = _txNext;
                Span<uint> tx = MemoryMarshal.Cast<byte, uint>(_txRing.Span);
                if ((Volatile.Read(ref tx[slot * 4]) & R.DescOwn) != 0)
                {
                    TransmitRingFull++;
                    return false;   // the chip has not sent what was queued here yet
                }

                Span<byte> buffer = _txBuffers.Span.Slice(slot * BufferBytes, BufferBytes);
                frame.CopyTo(buffer);
                int length = frame.Length;
                if (length < MinFrameBytes)
                {
                    buffer.Slice(length, MinFrameBytes - length).Clear();
                    length = MinFrameBytes;
                }

                tx[slot * 4 + 1] = 0;
                DmaBuffer.WriteBarrier();
                uint opts = R.DescOwn | R.DescFirstFrag | R.DescLastFrag | (uint)length;
                if (slot == TxCount - 1)
                    opts |= R.DescRingEnd;
                Volatile.Write(ref tx[slot * 4], opts);
                DmaBuffer.WriteBarrier();
                _txNext = (slot + 1) % TxCount;
                _registers.Write8(_chip.Is8139 ? R.TxPoll8139 : R.TxPoll, R.TxPollNormalQueue);
                FramesTransmitted++;
                return true;
            }
        }

        /// <summary>Line interrupt: acknowledge what the chip raised (write 1 to clear) and schedule the drain.</summary>
        internal void OnInterrupt(InterruptContext context)
        {
            ushort status = _registers.Read16(R.IntrStatus);
            if (status == 0 || status == 0xFFFF)
                return;     // not ours (the line may be shared) or the device is gone
            _registers.Write16(R.IntrStatus, status);
            Interrupts++;
            WorkItem? drain = _drainWork;
            if (drain is not null)
                context.Schedule(drain);
        }

        /// <summary>Link state, then every frame the chip finished, handing each descriptor back.</summary>
        internal void Drain()
        {
            NetworkSink? sink = _sink;
            byte phy = ReadPhyStatus();
            bool up = (phy & R.PhyStatusLink) != 0;
            if (up != _linkUp)
            {
                _linkUp = up;
                _binding.Log("link " + RealtekEthernetDriver.DescribeLink(phy));
                sink?.LinkChanged(up);
            }

            if (!_hasLine)
            {
                ushort status = _registers.Read16(R.IntrStatus);
                if (status != 0 && status != 0xFFFF)
                    _registers.Write16(R.IntrStatus, status);
            }

            for (int budget = 0; budget < RxCount; budget++)
            {
                int index = _rxNext;
                Span<uint> rx = MemoryMarshal.Cast<byte, uint>(_rxRing.Span);
                uint opts = Volatile.Read(ref rx[index * 4]);
                if ((opts & R.DescOwn) != 0)
                    return;

                // The chip wrote the frame before clearing DescOwn.
                DmaBuffer.ReadBarrier();
                bool whole = (opts & (R.DescFirstFrag | R.DescLastFrag)) == (R.DescFirstFrag | R.DescLastFrag);
                int length = (int)(opts & R.DescSizeMask) - FcsBytes;
                if (whole && (opts & R.RxStatusErrorSummary) == 0 && length >= 14 && length <= BufferBytes - FcsBytes)
                {
                    Deliver(sink, _rxBuffers.Span.Slice(index * BufferBytes, length));
                    FramesReceived++;
                }
                else
                {
                    ReceiveErrors++;
                }

                rx = MemoryMarshal.Cast<byte, uint>(_rxRing.Span);
                rx[index * 4 + 1] = 0;
                DmaBuffer.WriteBarrier();
                Volatile.Write(ref rx[index * 4], RxOwnedOpts(index));
                DmaBuffer.WriteBarrier();
                _rxNext = (index + 1) % RxCount;
            }
        }

        /// <summary>PHYstatus, or for the 8139 a stand-in built from the MII status register.</summary>
        internal byte ReadPhyStatus()
        {
            if (!_chip.Is8139)
                return _registers.Read8(R.PhyStatus);
            bool link = (_registers.Read16(R.BasicModeStatus8139) & R.MiiStatusLink) != 0;
            return link ? (byte)(R.PhyStatusLink | R.PhyStatus100 | R.PhyStatusFullDuplex) : (byte)0;
        }

        private void Deliver(NetworkSink? sink, ReadOnlySpan<byte> payload)
        {
            if (sink is null)
                return;
            try
            {
                sink.Receive(payload);
            }
            catch (Exception exception)
            {
                _binding.Log("a frame's delivery threw: " + exception.Message);
            }
        }
    }
}
