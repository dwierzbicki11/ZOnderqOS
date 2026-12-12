#pragma warning disable COSMOS0003 // the Cosmos driver kit is marked experimental
using System;
using Cosmos.Kernel.HAL.Devices.Input;
using Cosmos.Kernel.HAL.DriverKit;
using Cosmos.Kernel.HAL.DriverKit.Buses.Usb;

namespace ZonderqOS.Drivers.UsbHid
{
    /// <summary>
    /// HID mouse in REPORT protocol, parsed from the device's own report descriptor.
    /// Cosmos' own UsbMouseDriver forces the boot protocol, whose 3-byte report has
    /// no wheel (many mice only add the wheel byte in report protocol, and a mouse
    /// that offers no boot interface is not bound at all). This driver has a higher
    /// priority, so the kit offers it first; whenever the descriptor is not a
    /// relative mouse it declines and Cosmos' driver gets the interface as before.
    /// Pointer movement, buttons and the wheel go to the same Cosmos pointer sink,
    /// so MouseManager (position, buttons, ScrollDelta) works unchanged.
    /// </summary>
    [Driver(Feature = DriverFeature.Mouse)]
    public sealed class UsbHidMouseDriver : Driver
    {
        private const byte HidClass = 0x03;
        private const byte BootSubclass = 0x01;
        private const byte MouseProtocol = 0x02;
        private const byte SetProtocolRequest = 0x0B;
        private const byte SetIdleRequest = 0x0A;
        private const byte GetDescriptorRequest = 0x06;
        private const ushort ReportProtocol = 1;
        private const int MaxDescriptorBytes = 1024;

        /// <summary>One line describing the last probe, for diagnostics.</summary>
        public static string LastProbeSummary { get; private set; } = string.Empty;

        private readonly DeviceMatch[] _matches =
        {
            // Boot mouse interfaces (the ones Cosmos' driver also wants) ...
            new UsbMatch(interfaceClass: HidClass, interfaceSubclass: BootSubclass, interfaceProtocol: MouseProtocol),
            // ... and plain HID interfaces without the boot subclass (gaming mice, receivers).
            new UsbMatch(interfaceClass: HidClass, interfaceSubclass: 0),
        };

        public override string Name => nameof(UsbHidMouseDriver);
        public override ReadOnlySpan<DeviceMatch> Matches => _matches;

        /// <summary>Ahead of the stock drivers (priority 0).</summary>
        public override int Priority => 50;

        public override ProbeResult Probe(DeviceBinding binding)
        {
            UsbAccess usb = binding.Node.Access<UsbAccess>();
            UsbEndpoint endpoint = usb.FindEndpoint(UsbEndpointType.Interrupt, isIn: true);
            if (endpoint == null)
                return ProbeResult.Declined("no interrupt IN endpoint");

            // The HID descriptor inside the configuration descriptor tells the report descriptor length.
            int reportLength = FindReportDescriptorLength(usb);
            if (reportLength <= 0 || reportLength > MaxDescriptorBytes)
                return ProbeResult.Declined("no HID report descriptor length");

            byte[] descriptor = new byte[reportLength];
            UsbTransferStatus status = usb.ControlIn(
                UsbRequestType.Standard | UsbRequestType.Interface, GetDescriptorRequest,
                (ushort)(0x22 << 8), usb.InterfaceNumber, descriptor);
            if (status != UsbTransferStatus.Success)
                return ProbeResult.Declined("report descriptor not readable");

            HidMouseReportLayout layout = HidMouseReportLayout.Parse(descriptor);
            if (!layout.Valid)
                return ProbeResult.Declined("not a relative HID mouse");

            // Make sure the device is in REPORT protocol (firmware may have left it in boot). Optional.
            usb.ControlOut(UsbRequestType.Class | UsbRequestType.Interface, SetProtocolRequest, ReportProtocol, usb.InterfaceNumber);
            usb.ControlOut(UsbRequestType.Class | UsbRequestType.Interface, SetIdleRequest, 0, usb.InterfaceNumber);

            UsbHidMouseState state = new UsbHidMouseState(layout);
            binding.DriverState = state;
            state.Sink = binding.PublishPointer(state);
            if (!usb.OpenInterruptPipe(binding, endpoint, state.OnReport, out _))
                return ProbeResult.Failed("could not open the report pipe");

            LastProbeSummary = "HID mouse report protocol: descriptor " + reportLength + " B, buttons " + layout.ButtonCount +
                ", x/y " + layout.XSize + "/" + layout.YSize + " bit, wheel " + (layout.WheelBit >= 0 ? layout.WheelSize + " bit" : "none") +
                ", hwheel " + (layout.PanBit >= 0 ? "yes" : "no") + ", report id " + (layout.UsesReportId ? layout.ReportId.ToString() : "none");
            binding.Log(LastProbeSummary);
            return ProbeResult.Bound;
        }

        /// <summary>Walks the configuration descriptor to this interface's HID class descriptor (type 0x21).</summary>
        private static int FindReportDescriptorLength(UsbAccess usb)
        {
            ReadOnlySpan<byte> cfg = usb.Configuration;
            bool inOurs = false;
            int i = 0;
            while (i + 2 <= cfg.Length)
            {
                int len = cfg[i];
                if (len < 2 || i + len > cfg.Length)
                    break;
                int type = cfg[i + 1];
                if (type == 0x04 && len >= 9) // interface
                    inOurs = cfg[i + 2] == usb.InterfaceNumber && cfg[i + 3] == 0;
                else if (type == 0x21 && inOurs && len >= 9) // HID
                {
                    int count = cfg[i + 5];
                    for (int d = 0; d < count && 6 + d * 3 + 2 < len; d++)
                    {
                        if (cfg[i + 6 + d * 3] == 0x22)
                            return cfg[i + 7 + d * 3] | (cfg[i + 8 + d * 3] << 8);
                    }
                }
                i += len;
            }
            return 0;
        }
    }

    internal sealed class UsbHidMouseState : IPointer
    {
        private readonly HidMouseReportLayout layout;
        private readonly int baseBit;

        public UsbHidMouseState(HidMouseReportLayout layout)
        {
            this.layout = layout;
            baseBit = layout.UsesReportId ? 8 : 0;
        }

        public string Name => "usb-hid-mouse";
        public PointerSink Sink { get; set; }

        /// <summary>Interrupt/drain context: allocation-free, only reads the span and calls the sink.</summary>
        public void OnReport(ReadOnlySpan<byte> report)
        {
            HidMouseReportLayout l = layout;
            if (report.Length < l.MinReportBytes)
                return;
            if (l.UsesReportId && report[0] != l.ReportId)
                return;

            PointerButtons buttons = PointerButtons.None;
            if (l.ButtonsBit >= 0)
            {
                int b = HidMouseReportLayout.ReadField(report, baseBit + l.ButtonsBit, l.ButtonCount, false);
                if ((b & 1) != 0) buttons |= PointerButtons.Left;
                if ((b & 2) != 0) buttons |= PointerButtons.Right;
                if ((b & 4) != 0) buttons |= PointerButtons.Middle;
            }

            int dx = HidMouseReportLayout.ReadField(report, baseBit + l.XBit, l.XSize, l.XSigned);
            int dy = HidMouseReportLayout.ReadField(report, baseBit + l.YBit, l.YSize, l.YSigned);
            int wheel = 0;
            if (l.WheelBit >= 0)
            {
                wheel = HidMouseReportLayout.ReadField(report, baseBit + l.WheelBit, l.WheelSize, l.WheelSigned);
                // Cosmos' ring: positive = toward the user (scroll down). HID: positive = away.
                wheel = -wheel;
                if (wheel > 127) wheel = 127; else if (wheel < -127) wheel = -127;
            }

            PointerSink sink = Sink;
            if (sink != null)
                sink.ReportRelative(dx, dy, buttons, wheel);
        }
    }
}
