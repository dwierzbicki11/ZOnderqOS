using System;
using System.Drawing;
using System.Threading;
using Cosmos.Kernel.System.Graphics;
using ZonderqOS.GUI;
using ZonderqOS.Security;

namespace ZonderqOS.GUI.Apps
{
    /// <summary>
    /// Live ZonderqOS Network Center showing discovered Cosmos 3.0.97 adapters
    /// (Intel E1000E / VirtIO-Net), IPv4/DHCP/DNS status, and interactive actions.
    /// Zero allocations on idle Render() frames; no continuous redraw loop.
    /// </summary>
    public sealed class NetworkCenterApp : Application
    {
        private static readonly Color Surface = Color.FromArgb(20, 24, 30);
        private static readonly Color Panel = Color.FromArgb(28, 35, 45);
        private static readonly Color Border = Color.FromArgb(52, 66, 84);
        private static readonly Color TextColor = Color.FromArgb(240, 245, 250);
        private static readonly Color Muted = Color.FromArgb(145, 160, 178);
        private static readonly Color Accent = Color.FromArgb(45, 145, 235);
        private static readonly Color Good = Color.FromArgb(55, 215, 105);
        private static readonly Color Warn = Color.FromArgb(245, 195, 45);
        private static readonly Color Danger = Color.FromArgb(235, 75, 75);

        private const int HeaderHeight = 36;
        private readonly Action closeCallback;

        private string adapterName = "NONE";
        private string macText = "--";
        private string linkText = "DOWN";
        private string ipText = "0.0.0.0";
        private string maskText = "0.0.0.0";
        private string gwText = "0.0.0.0";
        private string dnsText = "0.0.0.0";
        private string dhcpLeaseText = "N/A";
        private string trafficText = "RX: 0 pkts (0 B) | TX: 0 pkts (0 B)";
        private bool isOnline;
        private string statusLine = "Ready";
        private Color statusColor = Muted;
        private int dhcpJobInFlight;
        private volatile bool dhcpSnapshotDirty;
        private volatile bool dhcpLastOk;
        private volatile string dhcpLastMessage;

        public NetworkCenterApp(int x, int y, ApplicationManager manager, Action onClose)
            : base("Network Center")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 580, 390, "ZonderqOS Network Center");
            Window.CloseAction = Close;
            RefreshSnapshot();
        }

        private void RefreshSnapshot()
        {
            Network.Refresh();
            NetworkDeviceInfo dev = Network.ActiveDevice;
            isOnline = Network.IsReady;
            if (dev == null)
            {
                adapterName = "NONE (Plug Ethernet or Phone USB Tethering)";
                macText = "--";
                linkText = "NO ADAPTER";
                ipText = "0.0.0.0";
                maskText = "0.0.0.0";
                gwText = "0.0.0.0";
                dnsText = "0.0.0.0";
                dhcpLeaseText = "N/A (No active adapter)";
                trafficText = Network.FormatTrafficCounters(0, 0, 0, 0, 0, 0);
            }
            else
            {
                adapterName = (dev.Name ?? "nic0") + " [" + (dev.InterfaceKind ?? "Ethernet") + "]";
                macText = dev.MacAddress ?? "--";
                linkText = dev.Ready && dev.LinkUp ? "UP (READY)" : (dev.LinkUp ? "UP (NOT READY)" : "DOWN");
                ipText = dev.IpAddress ?? "0.0.0.0";
                maskText = dev.SubnetMask ?? "0.0.0.0";
                gwText = dev.DefaultGateway ?? "0.0.0.0";
                dnsText = dev.DnsServer ?? Network.CurrentDnsServer ?? "0.0.0.0";
                dhcpLeaseText = dev.DhcpEnabled
                    ? (dev.DhcpLeaseSeconds > 0
                        ? ("ACTIVE (" + dev.DhcpRemainingSeconds + "s / " + dev.DhcpLeaseSeconds + "s, srv " + dev.DhcpServer + ")")
                        : "DHCP (No lease acquired)")
                    : "STATIC IPv4";
                trafficText = Network.FormatTrafficCounters(
                    dev.RxPackets, dev.RxBytes, dev.RxErrors,
                    dev.TxPackets, dev.TxBytes, dev.TxErrors);
            }
            statusLine = Network.LastStatusMessage ?? "Ready";
            statusColor = isOnline ? Good : Muted;
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            base.HandleKeyboard(key);
            if (key == null) return;
            if (key.Key == ConsoleKeyEx.Escape)
                Close();
            else if (key.Key == ConsoleKeyEx.F5)
                RefreshSnapshot();
        }

        public override void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            base.HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked, rightClicked, rightWasClicked);
            if (!Window.Visible || Window.IsMinimized || !leftClicked || leftWasClicked)
                return;

            int wx = Window.X;
            int wy = Window.Y + HeaderHeight;
            int btnY = wy + 290;

            // Button 1: RENEW DHCP (async background thread so GUI never freezes or spins CPU)
            if (Hit(mouseX, mouseY, wx + 16, btnY, 130, 28))
            {
                if (!SecurityContext.IsAuthenticated || SecurityContext.CurrentUid != 0)
                {
                    statusLine = "Root privileges required to reconfigure DHCP.";
                    statusColor = Danger;
                    return;
                }
                if (Interlocked.CompareExchange(ref dhcpJobInFlight, 1, 0) != 0)
                {
                    statusLine = "DHCP operation already in progress...";
                    statusColor = Accent;
                    return;
                }
                statusLine = "Renewing DHCP lease...";
                statusColor = Accent;
                try
                {
                    var thread = new Thread(() =>
                    {
                        try
                        {
                            bool ok = Network.RenewDhcp();
                            dhcpLastOk = ok;
                            dhcpLastMessage = Network.LastStatusMessage ?? (ok ? "DHCP lease active." : "DHCP failed.");
                        }
                        catch (Exception ex)
                        {
                            dhcpLastOk = false;
                            dhcpLastMessage = "DHCP error: " + ex.Message;
                        }
                        finally
                        {
                            dhcpSnapshotDirty = true;
                            Interlocked.Exchange(ref dhcpJobInFlight, 0);
                        }
                    });
                    thread.IsBackground = true;
                    thread.Name = "net-ui-dhcp";
                    thread.Start();
                }
                catch
                {
                    Interlocked.Exchange(ref dhcpJobInFlight, 0);
                    statusLine = "Failed to start DHCP worker thread.";
                    statusColor = Danger;
                }
                return;
            }

            // Button 2: RELEASE DHCP
            if (Hit(mouseX, mouseY, wx + 154, btnY, 120, 28))
            {
                if (!SecurityContext.IsAuthenticated || SecurityContext.CurrentUid != 0)
                {
                    statusLine = "Root privileges required to release DHCP lease.";
                    statusColor = Danger;
                    return;
                }
                bool ok = Network.ReleaseDhcp();
                RefreshSnapshot();
                statusLine = Network.LastStatusMessage ?? (ok ? "DHCP lease released." : "DHCP release failed.");
                statusColor = ok ? Warn : Danger;
                return;
            }

            // Button 3: TEST DNS (github.com)
            if (Hit(mouseX, mouseY, wx + 282, btnY, 160, 28))
            {
                if (!Network.IsReady)
                {
                    statusLine = "Network offline. Click RENEW DHCP first.";
                    statusColor = Warn;
                    return;
                }
                string ip = Network.ResolveDns("github.com");
                RefreshSnapshot();
                if (!string.IsNullOrEmpty(ip))
                {
                    statusLine = "DNS OK: github.com -> " + ip;
                    statusColor = Good;
                }
                else
                {
                    statusLine = "DNS lookup failed for github.com";
                    statusColor = Danger;
                }
                return;
            }

            // Button 4: REFRESH
            if (Hit(mouseX, mouseY, wx + 450, btnY, 114, 28))
            {
                RefreshSnapshot();
                statusLine = "Interface snapshot refreshed.";
                statusColor = Accent;
            }
        }

        public override void Close()
        {
            base.Close();
            closeCallback?.Invoke();
        }

        public override void Render(Canvas canvas)
        {
            if (Window == null || !Window.Visible || Window.IsMinimized)
                return;

            if (dhcpSnapshotDirty)
            {
                dhcpSnapshotDirty = false;
                RefreshSnapshot();
                statusLine = dhcpLastMessage ?? Network.LastStatusMessage ?? "Ready";
                statusColor = dhcpLastOk ? Good : Danger;
            }

            base.Render(canvas);
            int wx = Window.X;
            int wy = Window.Y + HeaderHeight;
            int ww = Window.Width;
            int wh = Window.Height - HeaderHeight;

            canvas.DrawFilledRectangle(Surface, wx + 1, wy, ww - 2, wh - 1);

            // Status Banner
            canvas.DrawFilledRectangle(Panel, wx + 16, wy + 12, ww - 32, 42);
            canvas.DrawRectangle(isOnline ? Good : Border, wx + 16, wy + 12, ww - 32, 42);
            SmallTextRenderer.Draw(canvas, isOnline ? "NETWORK ONLINE (TLS 1.2/1.3 OTA READY)" : "NETWORK OFFLINE",
                wx + 28, wy + 22, isOnline ? Good : Warn);
            SmallTextRenderer.DrawClipped(canvas, adapterName, wx + 28, wy + 38, ww - 56, Muted);

            // Details Card
            canvas.DrawFilledRectangle(Panel, wx + 16, wy + 64, ww - 32, 214);
            canvas.DrawRectangle(Border, wx + 16, wy + 64, ww - 32, 214);

            DrawRow(canvas, wx + 28, wy + 76, "MAC ADDRESS:", macText);
            DrawRow(canvas, wx + 28, wy + 100, "LINK STATE:", linkText);
            DrawRow(canvas, wx + 28, wy + 124, "IPv4 ADDRESS:", ipText);
            DrawRow(canvas, wx + 28, wy + 148, "SUBNET MASK:", maskText);
            DrawRow(canvas, wx + 28, wy + 172, "GATEWAY:", gwText);
            DrawRow(canvas, wx + 28, wy + 196, "DNS SERVER:", dnsText);
            DrawRow(canvas, wx + 28, wy + 220, "DHCP LEASE:", dhcpLeaseText);
            DrawRow(canvas, wx + 28, wy + 244, "TRAFFIC:", trafficText);

            // Action Buttons
            int btnY = wy + 290;
            DrawButton(canvas, wx + 16, btnY, 130, 28, "RENEW DHCP", Accent);
            DrawButton(canvas, wx + 154, btnY, 120, 28, "RELEASE DHCP", Panel);
            DrawButton(canvas, wx + 282, btnY, 160, 28, "TEST DNS (GITHUB)", Panel);
            DrawButton(canvas, wx + 450, btnY, 114, 28, "REFRESH", Panel);

            // Status Footer
            SmallTextRenderer.DrawClipped(canvas, statusLine, wx + 16, wy + 330, ww - 32, statusColor);
        }

        private static void DrawRow(Canvas canvas, int x, int y, string label, string value)
        {
            SmallTextRenderer.Draw(canvas, label, x, y, Muted);
            SmallTextRenderer.DrawClipped(canvas, value, x + 150, y, 340, TextColor);
        }

        private static void DrawButton(Canvas canvas, int x, int y, int w, int h, string text, Color bg)
        {
            canvas.DrawFilledRectangle(bg, x, y, w, h);
            canvas.DrawRectangle(Border, x, y, w, h);
            SmallTextRenderer.DrawClipped(canvas, text, x + 10, y + 10, w - 20, TextColor);
        }

        private static bool Hit(int mx, int my, int x, int y, int w, int h)
        {
            return mx >= x && mx < x + w && my >= y && my < y + h;
        }
    }
}
