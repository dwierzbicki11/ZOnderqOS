using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using Cosmos.Kernel.System.Graphics;
using Cosmos.Kernel.System.Input;
using ZonderqOS.GUI;
using ZonderqOS.Security;
using ZonderqOS.SystemCore.Networking;

namespace ZonderqOS.GUI.Apps
{
    /// <summary>
    /// Full ZonderqOS Network Manager GUI operating directly on real Cosmos Gen3 3.0.100
    /// network stack & PCI hardware inventory (never fabricated/demo data).
    /// Supports interface selection, DHCP / Static IPv4 editing & persistence,
    /// Connect / Disconnect / Renew DHCP, Ping & DNS Lookup diagnostics, and live TX/RX counters.
    /// Integrated with SystemTheme, UiPainter, NotificationService, and SettingsApp.
    /// </summary>
    public sealed class NetworkCenterApp : Application
    {
        private const int HeaderHeight = 38;
        private const int FieldNone = -1;
        private const int FieldIp = 0;
        private const int FieldMask = 1;
        private const int FieldGateway = 2;
        private const int FieldDns = 3;
        private const int FieldDiagTarget = 4;

        private static Color Surface => SystemTheme.WindowBackground;
        private static Color SidebarBg => SystemTheme.SidebarSurface;
        private static Color Panel => SystemTheme.SurfaceElevated;
        private static Color PanelHover => SystemTheme.SurfaceHover;
        private static Color Border => SystemTheme.Border;
        private static Color TextColor => SystemTheme.PrimaryText;
        private static Color Muted => SystemTheme.MutedText;
        private static Color Accent => SystemTheme.Accent;
        private static Color Good => SystemTheme.Success;
        private static Color Warn => SystemTheme.Warning;
        private static Color Danger => SystemTheme.Error;

        private readonly Action closeCallback;
        private readonly List<NetworkDeviceInfo> interfaceSnapshot = new List<NetworkDeviceInfo>(8);

        private int selectedInterfaceIndex;
        private bool editUseDhcp = true;
        private string editIp = "10.0.2.15";
        private string editMask = "255.255.255.0";
        private string editGateway = "10.0.2.2";
        private string editDns = "10.0.2.3";
        private string diagTarget = "10.0.2.2";
        private int focusedField = FieldNone;

        private string diagOutput = "Ready. Enter a host/IP and click PING or DNS LOOKUP.";
        private Color diagColor = Color.FromArgb(145, 160, 178);
        private string statusLine = "Ready (F5 to refresh)";
        private Color statusColor = Color.FromArgb(145, 160, 178);

        private int asyncJobInFlight;
        private volatile bool asyncSnapshotDirty;
        private volatile bool asyncLastOk;
        private volatile string asyncLastStatus;
        private volatile string asyncLastDiag;
        private volatile bool asyncUpdateDiag;

        public NetworkCenterApp(int x, int y, ApplicationManager manager, Action onClose)
            : base("Network Manager")
        {
            closeCallback = onClose;
            Window = new Window(x, y, 860, 560, "Network Manager - ZonderqOS");
            Window.CloseAction = Close;

            SystemSettings.Load();
            LoadConfigFieldsFromSettings();
            RefreshSnapshot();
            if (Network.ActiveDevice != null && !string.IsNullOrEmpty(Network.ActiveDevice.DefaultGateway) &&
                Network.ActiveDevice.DefaultGateway != "0.0.0.0")
            {
                diagTarget = Network.ActiveDevice.DefaultGateway;
            }
        }

        private void LoadConfigFieldsFromSettings()
        {
            editUseDhcp = SystemSettings.NetworkUseDhcp;
            editIp = string.IsNullOrEmpty(SystemSettings.StaticIpAddress) ? "10.0.2.15" : SystemSettings.StaticIpAddress;
            editMask = string.IsNullOrEmpty(SystemSettings.StaticSubnetMask) ? "255.255.255.0" : SystemSettings.StaticSubnetMask;
            editGateway = string.IsNullOrEmpty(SystemSettings.StaticGateway) ? "10.0.2.2" : SystemSettings.StaticGateway;
            editDns = string.IsNullOrEmpty(SystemSettings.DnsServer) ? "10.0.2.3" : SystemSettings.DnsServer;
        }

        private void RefreshSnapshot()
        {
            Network.Refresh();
            interfaceSnapshot.Clear();
            IReadOnlyList<NetworkDeviceInfo> all = Network.AllDetectedInterfaces;
            for (int i = 0; i < all.Count; i++)
                interfaceSnapshot.Add(all[i]);

            if (interfaceSnapshot.Count == 0)
            {
                selectedInterfaceIndex = -1;
            }
            else if (selectedInterfaceIndex < 0 || selectedInterfaceIndex >= interfaceSnapshot.Count)
            {
                selectedInterfaceIndex = 0;
                for (int i = 0; i < interfaceSnapshot.Count; i++)
                {
                    if (interfaceSnapshot[i] == Network.ActiveDevice)
                    {
                        selectedInterfaceIndex = i;
                        break;
                    }
                }
            }

            statusLine = Network.LastStatusMessage ?? "Ready";
            statusColor = Network.IsReady ? Good : Muted;
        }

        private NetworkDeviceInfo GetSelectedDevice()
        {
            if (selectedInterfaceIndex >= 0 && selectedInterfaceIndex < interfaceSnapshot.Count)
                return interfaceSnapshot[selectedInterfaceIndex];
            return Network.ActiveDevice;
        }

        public override void HandleKeyboard(KeyEvent key)
        {
            base.HandleKeyboard(key);
            if (key == null)
                return;

            if (key.Key == ConsoleKeyEx.Escape)
            {
                if (focusedField != FieldNone)
                {
                    focusedField = FieldNone;
                    return;
                }
                Close();
                return;
            }

            if (key.Key == ConsoleKeyEx.F5)
            {
                RefreshSnapshot();
                SetStatus("Network interfaces and traffic counters refreshed.", Accent);
                return;
            }

            if (key.Key == ConsoleKeyEx.Tab)
            {
                if (focusedField == FieldNone)
                    focusedField = editUseDhcp ? FieldDiagTarget : FieldIp;
                else if (focusedField == FieldDiagTarget)
                    focusedField = editUseDhcp ? FieldDiagTarget : FieldIp;
                else
                    focusedField = focusedField + 1;
                return;
            }

            if (focusedField != FieldNone)
            {
                if (key.Key == ConsoleKeyEx.Enter)
                {
                    if (focusedField == FieldDiagTarget)
                        RunPingAsync();
                    else
                        SaveAndApplyConfiguration();
                    return;
                }

                if (key.Key == ConsoleKeyEx.Backspace)
                {
                    SetFieldValue(focusedField, TrimLastChar(GetFieldValue(focusedField)));
                    return;
                }

                if (key.Key == ConsoleKeyEx.Delete)
                {
                    SetFieldValue(focusedField, string.Empty);
                    return;
                }

                char ch = key.KeyChar;
                if (focusedField == FieldDiagTarget)
                {
                    if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
                        (ch >= '0' && ch <= '9') || ch == '.' || ch == '-')
                    {
                        string cur = GetFieldValue(focusedField);
                        if (cur.Length < 48)
                            SetFieldValue(focusedField, cur + ch);
                    }
                }
                else
                {
                    if ((ch >= '0' && ch <= '9') || ch == '.')
                    {
                        string cur = GetFieldValue(focusedField);
                        if (cur.Length < 15)
                            SetFieldValue(focusedField, cur + ch);
                    }
                }
            }
        }

        public override void HandleMouse(int mouseX, int mouseY, bool leftClicked, bool leftWasClicked,
            bool rightClicked, bool rightWasClicked)
        {
            base.HandleMouse(mouseX, mouseY, leftClicked, leftWasClicked, rightClicked, rightWasClicked);
            if (Window == null || !Window.Visible || Window.IsMinimized || !leftClicked || leftWasClicked)
                return;

            GetLayout(out int sideX, out int sideY, out int sideW, out int sideH,
                      out int mainX, out int mainY, out int mainW, out int mainH);

            // 1. Left panel: interface selection
            int itemY = sideY + 34;
            for (int i = 0; i < interfaceSnapshot.Count && i < 6; i++)
            {
                if (Hit(mouseX, mouseY, sideX + 8, itemY, sideW - 16, 66))
                {
                    selectedInterfaceIndex = i;
                    focusedField = FieldNone;
                    NetworkDeviceInfo picked = interfaceSnapshot[i];
                    if (picked.DriverSupported && picked.AdapterIndex >= 0 && picked != Network.ActiveDevice)
                    {
                        if (SecurityContext.IsAuthenticated && SecurityContext.CurrentUid == 0)
                        {
                            Network.SetActiveDevice(picked.AdapterIndex);
                            RefreshSnapshot();
                            SetStatus("Switched active interface to " + picked.Name + ".", Good);
                        }
                        else
                        {
                            SetStatus("Selected " + picked.Name + " (root required to change active adapter).", Warn);
                        }
                    }
                    else if (!picked.DriverSupported)
                    {
                        SetStatus("Hardware " + picked.VendorDeviceId + " detected via PCI, but no Cosmos " + ZonderqOS.SystemCore.KernelBuildInfo.CosmosSdkVersion + " driver is bound.", Warn);
                    }
                    else
                    {
                        SetStatus("Viewing interface " + picked.Name + " (" + picked.HardwareModel + ").", Accent);
                    }
                    return;
                }
                itemY += 72;
            }

            // 2. Action Bar buttons (Connect / Disconnect / Renew DHCP / Refresh)
            int actionY = mainY + 186;
            int btnGap = 8;
            int btnW = (mainW - 3 * btnGap) / 4;
            if (Hit(mouseX, mouseY, mainX, actionY, btnW, 28))
            {
                focusedField = FieldNone;
                RunConnectAsync();
                return;
            }
            if (Hit(mouseX, mouseY, mainX + (btnW + btnGap), actionY, btnW, 28))
            {
                focusedField = FieldNone;
                RunDisconnect();
                return;
            }
            if (Hit(mouseX, mouseY, mainX + 2 * (btnW + btnGap), actionY, btnW, 28))
            {
                focusedField = FieldNone;
                RunRenewDhcpAsync();
                return;
            }
            if (Hit(mouseX, mouseY, mainX + 3 * (btnW + btnGap), actionY, btnW, 28))
            {
                focusedField = FieldNone;
                RefreshSnapshot();
                SetStatus("Snapshot refreshed from live Cosmos network stack.", Accent);
                return;
            }

            // 3. IPv4 Config card (Mode toggle + 4 text fields + Save Config)
            int cfgY = mainY + 224;
            if (Hit(mouseX, mouseY, mainX + 12, cfgY + 8, 170, 24))
            {
                editUseDhcp = !editUseDhcp;
                focusedField = editUseDhcp ? FieldNone : FieldIp;
                SetStatus(editUseDhcp ? "Selected DHCP mode (click SAVE CONFIG to apply & persist)."
                                      : "Selected Static IPv4 mode (edit fields, then click SAVE CONFIG).", Accent);
                return;
            }
            if (Hit(mouseX, mouseY, mainX + mainW - 144, cfgY + 8, 132, 24))
            {
                focusedField = FieldNone;
                SaveAndApplyConfiguration();
                return;
            }

            int colW = (mainW - 36) / 2;
            int fRow1Y = cfgY + 42;
            int fRow2Y = cfgY + 74;
            if (Hit(mouseX, mouseY, mainX + 12, fRow1Y, colW, 24)) { editUseDhcp = false; focusedField = FieldIp; return; }
            if (Hit(mouseX, mouseY, mainX + 24 + colW, fRow1Y, colW, 24)) { editUseDhcp = false; focusedField = FieldMask; return; }
            if (Hit(mouseX, mouseY, mainX + 12, fRow2Y, colW, 24)) { editUseDhcp = false; focusedField = FieldGateway; return; }
            if (Hit(mouseX, mouseY, mainX + 24 + colW, fRow2Y, colW, 24)) { editUseDhcp = false; focusedField = FieldDns; return; }

            // 4. Diagnostics card (Target input + GW/GITHUB presets + PING + DNS LOOKUP)
            int diagY = cfgY + 116;
            int targetW = Math.Max(140, mainW - 280);
            if (Hit(mouseX, mouseY, mainX + 12, diagY + 30, targetW, 24))
            {
                focusedField = FieldDiagTarget;
                return;
            }
            int dx = mainX + 20 + targetW;
            if (Hit(mouseX, mouseY, dx, diagY + 30, 42, 24))
            {
                NetworkDeviceInfo dev = GetSelectedDevice();
                diagTarget = (dev != null && !string.IsNullOrEmpty(dev.DefaultGateway) && dev.DefaultGateway != "0.0.0.0")
                    ? dev.DefaultGateway : "10.0.2.2";
                return;
            }
            if (Hit(mouseX, mouseY, dx + 48, diagY + 30, 62, 24))
            {
                diagTarget = "github.com";
                return;
            }
            if (Hit(mouseX, mouseY, dx + 116, diagY + 30, 62, 24))
            {
                focusedField = FieldNone;
                RunPingAsync();
                return;
            }
            if (Hit(mouseX, mouseY, dx + 184, diagY + 30, 76, 24))
            {
                focusedField = FieldNone;
                RunDnsLookupAsync();
                return;
            }

            focusedField = FieldNone;
        }

        private bool RequireRootUi(string actionName)
        {
            if (SecurityContext.IsAuthenticated && SecurityContext.CurrentUid == 0)
                return true;
            SetStatus("Root privileges required to " + actionName + ".", Danger);
            try { NotificationService.Post(NotificationKind.Warning, "NETWORK", "Permission Denied", "Root privileges required to " + actionName + "."); } catch { }
            return false;
        }

        private void SaveAndApplyConfiguration()
        {
            if (!RequireRootUi("save network configuration"))
                return;

            if (editUseDhcp)
            {
                SystemSettings.SetNetworkModeDhcp(true);
                SetStatus("Saved DHCP mode to /etc/zonderq/settings.conf. Acquiring lease...", Accent);
                RunConnectAsync();
                return;
            }

            if (!NetworkValidation.IsValidContiguousSubnetMask(editMask, out _))
            {
                SetStatus("Invalid subnet mask '" + editMask + "' (must be contiguous CIDR /8../30).", Danger);
                return;
            }
            if (!NetworkValidation.IsValidUnicastHostIpv4(editIp, editMask))
            {
                SetStatus("Invalid static IPv4 host address '" + editIp + "' for mask '" + editMask + "'.", Danger);
                return;
            }
            if (!NetworkValidation.IsGatewayReachableOnSubnet(editIp, editMask, editGateway))
            {
                SetStatus("Gateway '" + editGateway + "' is not reachable on subnet " + NetworkValidation.FormatNetworkCidr(editIp, editMask) + ".", Danger);
                return;
            }
            if (!NetworkValidation.TryParseIpv4UInt32(editDns, out _))
            {
                SetStatus("Invalid DNS server IPv4 address '" + editDns + "'.", Danger);
                return;
            }

            if (!SystemSettings.SetStaticNetwork(editIp, editMask, editGateway, editDns))
            {
                SetStatus("Failed to save static IPv4 configuration to /etc/zonderq/settings.conf.", Danger);
                return;
            }

            bool ok = Network.ConfigureStatic(editIp, editMask, editGateway, editDns);
            RefreshSnapshot();
            if (ok)
            {
                SetStatus("Static IPv4 saved & applied: " + editIp + " (GW " + editGateway + ", DNS " + editDns + ").", Good);
                try { NotificationService.Post(NotificationKind.Success, "NETWORK", "Static IPv4 Saved", editIp + " / " + editMask); } catch { }
            }
            else
            {
                SetStatus("Saved to settings.conf, but apply failed: " + Network.LastStatusMessage, Warn);
            }
        }

        private void RunDisconnect()
        {
            if (!RequireRootUi("disconnect network"))
                return;
            bool ok = Network.DisconnectActiveInterface();
            RefreshSnapshot();
            SetStatus(Network.LastStatusMessage ?? (ok ? "Disconnected." : "Disconnect failed."), ok ? Warn : Danger);
        }

        private void RunConnectAsync()
        {
            if (!RequireRootUi("connect network"))
                return;
            StartOneShotWorker("Connecting interface...", false, () =>
            {
                bool ok = Network.ConnectActiveInterface();
                return (ok, Network.LastStatusMessage ?? (ok ? "Connected." : "Connect failed."), null);
            });
        }

        private void RunRenewDhcpAsync()
        {
            if (!RequireRootUi("renew DHCP"))
                return;
            StartOneShotWorker("Renewing DHCPv4 lease...", false, () =>
            {
                bool ok = Network.RenewDhcp();
                return (ok, Network.LastStatusMessage ?? (ok ? "DHCP lease renewed." : "DHCP renew failed."), null);
            });
        }

        private void RunPingAsync()
        {
            string target = (diagTarget ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(target))
            {
                diagOutput = "Enter a target IPv4 address or hostname for Ping.";
                diagColor = Warn;
                return;
            }
            StartOneShotWorker("Pinging " + target + "...", true, () =>
            {
                bool ok = Network.TryPingSingleOrMulti(target, 2, 2500, out string ip, out int sent, out int rec,
                    out int minMs, out int maxMs, out int avgMs, out string err);
                string diag = ok
                    ? ("PING OK " + target + " (" + ip + "): " + rec + "/" + sent + " replies, rtt min/avg/max = " + minMs + "/" + avgMs + "/" + maxMs + " ms")
                    : ("PING FAIL (" + target + "): " + err);
                return (ok, ok ? "Ping succeeded." : ("Ping failed: " + err), diag);
            });
        }

        private void RunDnsLookupAsync()
        {
            string target = (diagTarget ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(target))
            {
                diagOutput = "Enter a domain name for DNS Lookup.";
                diagColor = Warn;
                return;
            }
            StartOneShotWorker("Resolving DNS for " + target + "...", true, () =>
            {
                bool ok = Network.TryNslookup(target, null, 3500, false, out string ip, out string server,
                    out bool cached, out int ms, out string err);
                string diag = ok
                    ? ("DNS OK: " + target + " -> " + ip + " (srv " + server + ", " + ms + " ms, " + (cached ? "cached" : "live") + ")")
                    : ("DNS FAIL (" + target + "): " + err);
                return (ok, ok ? "DNS lookup succeeded." : ("DNS failed: " + err), diag);
            });
        }

        private void StartOneShotWorker(string pendingMessage, bool isDiag, Func<(bool ok, string status, string diag)> work)
        {
            if (Interlocked.CompareExchange(ref asyncJobInFlight, 1, 0) != 0)
            {
                SetStatus("Another network operation is already in progress...", Warn);
                return;
            }
            SetStatus(pendingMessage, Accent);
            if (isDiag)
            {
                diagOutput = pendingMessage;
                diagColor = Accent;
            }
            try
            {
                var thread = new Thread(() =>
                {
                    try
                    {
                        var res = work();
                        asyncLastOk = res.ok;
                        asyncLastStatus = res.status;
                        asyncLastDiag = res.diag;
                        asyncUpdateDiag = isDiag;
                    }
                    catch (Exception ex)
                    {
                        asyncLastOk = false;
                        asyncLastStatus = "Network error: " + ex.Message;
                        asyncLastDiag = isDiag ? ("Error: " + ex.Message) : null;
                        asyncUpdateDiag = isDiag;
                    }
                    finally
                    {
                        asyncSnapshotDirty = true;
                        Interlocked.Exchange(ref asyncJobInFlight, 0);
                    }
                });
                thread.IsBackground = true;
                thread.Name = "net-mgr-op";
                thread.Start();
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref asyncJobInFlight, 0);
                SetStatus("Could not start network task: " + ex.Message, Danger);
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

            if (asyncSnapshotDirty)
            {
                asyncSnapshotDirty = false;
                RefreshSnapshot();
                SetStatus(asyncLastStatus ?? Network.LastStatusMessage ?? "Ready", asyncLastOk ? Good : Danger);
                if (asyncUpdateDiag && !string.IsNullOrEmpty(asyncLastDiag))
                {
                    diagOutput = asyncLastDiag;
                    diagColor = asyncLastOk ? Good : Danger;
                }
            }

            base.Render(canvas);

            GetLayout(out int sideX, out int sideY, out int sideW, out int sideH,
                      out int mainX, out int mainY, out int mainW, out int mainH);

            int clientTop = Window.Y + HeaderHeight;
            int clientH = Math.Max(1, Window.Height - HeaderHeight - 1);
            canvas.DrawFilledRectangle(Surface, Window.X + 1, clientTop, Window.Width - 2, clientH);
            canvas.DrawFilledRectangle(SidebarBg, sideX, sideY, sideW, sideH);
            canvas.DrawLine(Border, sideX + sideW, sideY, sideX + sideW, sideY + sideH);

            // Left panel: Detected Interfaces
            UiTypography.Subheading(canvas, "Interfaces", sideX + 12, sideY + 8, sideW - 24, TextColor, SidebarBg);
            int itemY = sideY + 34;
            if (interfaceSnapshot.Count == 0)
            {
                SmallTextRenderer.DrawClipped(canvas, "No PCI/USB NIC detected", sideX + 12, itemY + 6, sideW - 24, Muted);
            }
            else
            {
                for (int i = 0; i < interfaceSnapshot.Count && i < 6; i++)
                {
                    NetworkDeviceInfo d = interfaceSnapshot[i];
                    bool sel = i == selectedInterfaceIndex;
                    Color bg = sel ? SystemTheme.SurfaceSelected : Panel;
                    Color edge = sel ? Accent : Border;
                    UiPainter.RoundedPanel(canvas, sideX + 8, itemY, sideW - 16, 66, UiMetrics.TileRadius, bg, edge);
                    if (sel)
                        UiPainter.RoundedFill(canvas, sideX + 10, itemY + 8, 3, 50, 1, Accent);

                    Color badgeCol = !d.DriverSupported ? Warn
                        : (d.Ready && d.LinkUp && d.IpAddress != "0.0.0.0" ? Good : Danger);
                    UiPainter.RoundedFill(canvas, sideX + 16, itemY + 11, 7, 7, 3, badgeCol);
                    ModernFontAtlas.DrawTextClipped(canvas, d.Name + " (" + d.PciAddress + ")", sideX + 28, itemY + 8, sideW - 44, ModernFontSize.Small, TextColor, bg);
                    SmallTextRenderer.DrawClipped(canvas, d.HardwareModel, sideX + 16, itemY + 28, sideW - 32, Muted);
                    SmallTextRenderer.DrawClipped(canvas, d.StatusLabel, sideX + 16, itemY + 45, sideW - 32, badgeCol);
                    itemY += 72;
                }
            }

            // Right panel: Selected Interface Live Details
            NetworkDeviceInfo dev = GetSelectedDevice();
            bool online = dev != null && dev.DriverSupported && dev.Ready && dev.LinkUp && dev.IpAddress != "0.0.0.0";
            Color statusAccent = dev == null ? Warn : (!dev.DriverSupported ? Warn : (online ? Good : Danger));
            UiComponents.DrawDashboardCard(canvas, mainX, mainY, mainW, 176, "ACTIVE INTERFACE DETAILS", statusAccent);
            if (dev == null)
            {
                ModernFontAtlas.DrawTextClipped(canvas, "DISCONNECTED (NO ADAPTER DETECTED)", mainX + 12, mainY + 34, mainW - 24, ModernFontSize.Body, Warn, Panel);
                ModernFontAtlas.DrawTextClipped(canvas, "Supported: Intel E1000E, VirtIO-Net, USB Tethering (RNDIS/CDC-ECM/CDC-NCM)", mainX + 12, mainY + 58, mainW - 24, ModernFontSize.Small, Muted, Panel);
            }
            else
            {
                string badgeText = !dev.DriverSupported ? "NO DRIVER" : (online ? "CONNECTED" : "OFFLINE");
                UiComponents.DrawStatusBadge(canvas, mainX + mainW - 118, mainY + 5, 108, 19, badgeText, statusAccent);

                string hdr = !dev.DriverSupported
                    ? (dev.HardwareModel + " [" + dev.VendorDeviceId + "]")
                    : (dev.Name + " - " + dev.HardwareModel);
                ModernFontAtlas.DrawTextClipped(canvas, hdr, mainX + 12, mainY + 30, mainW - 24,
                    ModernFontSize.Body, TextColor, Panel);

                int col2X = mainX + mainW / 2;
                DrawKv(canvas, mainX + 12, mainY + 52, "MAC:", dev.MacAddress, col2X - mainX - 20);
                DrawKv(canvas, col2X, mainY + 52, "LINK:", dev.DriverSupported ? (dev.LinkUp ? "UP (READY)" : "DOWN") : "NO DRIVER", mainW / 2 - 16);

                DrawKv(canvas, mainX + 12, mainY + 72, "IPv4:", dev.IpAddress, col2X - mainX - 20);
                DrawKv(canvas, col2X, mainY + 72, "MASK:", dev.SubnetMask, mainW / 2 - 16);

                DrawKv(canvas, mainX + 12, mainY + 92, "GATEWAY:", dev.DefaultGateway, col2X - mainX - 20);
                DrawKv(canvas, col2X, mainY + 92, "DNS:", dev.DnsServer, mainW / 2 - 16);

                string dhcpTxt = !dev.DriverSupported ? "N/A (PCI card has no bound Cosmos driver)"
                    : (dev.DhcpEnabled
                        ? (dev.DhcpLeaseSeconds > 0 ? ("DHCP Active (" + dev.DhcpRemainingSeconds + "s / " + dev.DhcpLeaseSeconds + "s, srv " + dev.DhcpServer + ")") : "DHCP (No Lease)")
                        : "Static IPv4");
                DrawKv(canvas, mainX + 12, mainY + 114, "MODE:", dhcpTxt, mainW - 24);
                DrawKv(canvas, mainX + 12, mainY + 134, "BUS/ID:", dev.PciAddress + " [" + dev.VendorDeviceId + "] " + dev.InterfaceKind, mainW - 24);

                string traffic = Network.FormatTrafficCounters(dev.RxPackets, dev.RxBytes, dev.RxErrors, dev.TxPackets, dev.TxBytes, dev.TxErrors);
                DrawKv(canvas, mainX + 12, mainY + 154, "TRAFFIC:", traffic, mainW - 24);
            }

            // Action Bar: Connect / Disconnect / Renew DHCP / Refresh
            int actionY = mainY + 186;
            int btnGap = 8;
            int btnW = (mainW - 3 * btnGap) / 4;
            UiControls.DrawButton(canvas, mainX, actionY, btnW, 28, "CONNECT", true, false, false, false);
            UiControls.DrawButton(canvas, mainX + (btnW + btnGap), actionY, btnW, 28, "DISCONNECT", false, false, false, false);
            UiControls.DrawButton(canvas, mainX + 2 * (btnW + btnGap), actionY, btnW, 28, "RENEW DHCP", false, false, false, false);
            UiControls.DrawButton(canvas, mainX + 3 * (btnW + btnGap), actionY, btnW, 28, "REFRESH (F5)", false, false, false, false);

            // IPv4 Config Card (DHCP / Static Editor + Save)
            int cfgY = mainY + 224;
            UiPainter.RoundedPanel(canvas, mainX, cfgY, mainW, 108, UiMetrics.TileRadius, Panel, Border);
            UiControls.DrawButton(canvas, mainX + 12, cfgY + 8, 170, 24, editUseDhcp ? "MODE: DHCP (AUTO)" : "MODE: STATIC IPv4", true, false, false, false);
            UiControls.DrawButton(canvas, mainX + mainW - 144, cfgY + 8, 132, 24, "SAVE CONFIG", true, false, false, false);

            int colW = (mainW - 36) / 2;
            DrawInputField(canvas, mainX + 12, cfgY + 42, colW, 24, "IP:", editIp, focusedField == FieldIp, editUseDhcp);
            DrawInputField(canvas, mainX + 24 + colW, cfgY + 42, colW, 24, "MASK:", editMask, focusedField == FieldMask, editUseDhcp);
            DrawInputField(canvas, mainX + 12, cfgY + 74, colW, 24, "GW:", editGateway, focusedField == FieldGateway, editUseDhcp);
            DrawInputField(canvas, mainX + 24 + colW, cfgY + 74, colW, 24, "DNS:", editDns, focusedField == FieldDns, editUseDhcp);

            // Diagnostics Card (Ping + DNS Lookup)
            int diagY = cfgY + 116;
            int diagH = Math.Max(78, mainH - (diagY - mainY) - 34);
            UiComponents.DrawDashboardCard(canvas, mainX, diagY, mainW, diagH, "NETWORK DIAGNOSTICS (PING & DNS LOOKUP)", Accent);

            int targetW = Math.Max(140, mainW - 280);
            DrawInputField(canvas, mainX + 12, diagY + 30, targetW, 24, "HOST:", diagTarget, focusedField == FieldDiagTarget, false);
            int dx = mainX + 20 + targetW;
            UiControls.DrawButton(canvas, dx, diagY + 30, 42, 24, "GW", false, false, false, false);
            UiControls.DrawButton(canvas, dx + 48, diagY + 30, 62, 24, "GITHUB", false, false, false, false);
            UiControls.DrawButton(canvas, dx + 116, diagY + 30, 62, 24, "PING", true, false, false, false);
            UiControls.DrawButton(canvas, dx + 184, diagY + 30, 76, 24, "DNS", true, false, false, false);
            ModernFontAtlas.DrawTextClipped(canvas, diagOutput, mainX + 12, diagY + 60, mainW - 24, ModernFontSize.Small, diagColor, Panel);

            // Status Bar
            int statusY = Window.Y + Window.Height - 30;
            UiPainter.RoundedPanel(canvas, mainX, statusY, mainW, 22, UiMetrics.ButtonRadius, Panel, Border);
            UiPainter.RoundedFill(canvas, mainX + 8, statusY + 7, 7, 7, 3, statusColor);
            ModernFontAtlas.DrawTextClipped(canvas, statusLine, mainX + 20, statusY + 4, mainW - 28, ModernFontSize.Small, statusColor, Panel);
        }

        private void GetLayout(out int sideX, out int sideY, out int sideW, out int sideH,
            out int mainX, out int mainY, out int mainW, out int mainH)
        {
            sideX = Window.X + 1;
            sideY = Window.Y + HeaderHeight;
            sideW = Math.Min(230, Math.Max(170, Window.Width / 4));
            sideH = Math.Max(1, Window.Height - HeaderHeight - 1);
            mainX = sideX + sideW + 12;
            mainY = sideY + 10;
            mainW = Math.Max(320, Window.Width - sideW - 26);
            mainH = Math.Max(200, sideH - 14);
        }

        private void DrawKv(Canvas canvas, int x, int y, string label, string val, int maxW)
        {
            SmallTextRenderer.Draw(canvas, label, x, y, Muted);
            SmallTextRenderer.DrawClipped(canvas, val ?? "--", x + 68, y, Math.Max(24, maxW - 70), TextColor);
        }

        private void DrawBtn(Canvas canvas, int x, int y, int w, int h, string label, Color bg)
        {
            UiPainter.RoundedPanel(canvas, x, y, w, h, 4, bg, Border);
            SmallTextRenderer.DrawClipped(canvas, label, x + 8, y + (h - 8) / 2, Math.Max(10, w - 16), TextColor);
        }

        private void DrawInputField(Canvas canvas, int x, int y, int w, int h, string label, string val, bool focused, bool dimmed)
        {
            Color bg = dimmed ? Surface : SystemTheme.ButtonBackground;
            Color edge = focused ? Accent : Border;
            UiPainter.RoundedPanel(canvas, x, y, w, h, 4, bg, edge);
            SmallTextRenderer.Draw(canvas, label, x + 6, y + 8, Muted);
            string display = (val ?? string.Empty) + (focused ? "_" : string.Empty);
            SmallTextRenderer.DrawClipped(canvas, display, x + 48, y + 8, Math.Max(16, w - 54), dimmed ? Muted : TextColor);
        }

        private string GetFieldValue(int field)
        {
            switch (field)
            {
                case FieldIp: return editIp;
                case FieldMask: return editMask;
                case FieldGateway: return editGateway;
                case FieldDns: return editDns;
                case FieldDiagTarget: return diagTarget;
                default: return string.Empty;
            }
        }

        private void SetFieldValue(int field, string value)
        {
            switch (field)
            {
                case FieldIp: editIp = value; break;
                case FieldMask: editMask = value; break;
                case FieldGateway: editGateway = value; break;
                case FieldDns: editDns = value; break;
                case FieldDiagTarget: diagTarget = value; break;
            }
        }

        private static string TrimLastChar(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            return s.Substring(0, s.Length - 1);
        }

        private void SetStatus(string msg, Color color)
        {
            statusLine = string.IsNullOrEmpty(msg) ? "Ready" : msg;
            statusColor = color;
        }

        private static bool Hit(int mx, int my, int x, int y, int w, int h)
        {
            return mx >= x && mx < x + w && my >= y && my < y + h;
        }
    }
}
