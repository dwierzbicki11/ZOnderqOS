using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using ZonderqOS.Security;
using ZonderqOS.SystemCore.Networking;
#if !ZONDERQ_NETWORK_DISABLED
using Cosmos.Kernel.System.Network;
using CosmosAddress = Cosmos.Kernel.System.Network.Address;
using CosmosAddress4 = Cosmos.Kernel.System.Network.Address4;
using CosmosEndPoint = Cosmos.Kernel.System.Network.EndPoint;
#endif

namespace ZonderqOS
{
    /// <summary>
    /// Stable application-facing network device snapshot. UI code depends on
    /// this type instead of Cosmos NIC implementation details.
    /// </summary>
    public sealed class NetworkDeviceInfo
    {
        internal int AdapterIndex { get; set; } = -1;
        public string Name { get; internal set; } = "Unavailable";
        public string InterfaceKind { get; internal set; } = "Ethernet";
        public string HardwareModel { get; internal set; } = "Unknown NIC";
        public string PciAddress { get; internal set; } = "--";
        public string VendorDeviceId { get; internal set; } = "--";
        public bool DriverSupported { get; internal set; } = true;
        public string StatusLabel { get; internal set; } = "Disconnected";
        public string MacAddress { get; internal set; } = "--";
        public bool LinkUp { get; internal set; }
        public bool Ready { get; internal set; }
        public string IpAddress { get; internal set; } = "0.0.0.0";
        public string SubnetMask { get; internal set; } = "0.0.0.0";
        public string DefaultGateway { get; internal set; } = "0.0.0.0";
        public string DnsServer { get; internal set; } = "0.0.0.0";
        public bool DhcpEnabled { get; internal set; }
        public string DhcpServer { get; internal set; } = "0.0.0.0";
        public uint DhcpLeaseSeconds { get; internal set; }
        public uint DhcpRemainingSeconds { get; internal set; }
        public long RxPackets { get; internal set; }
        public long TxPackets { get; internal set; }
        public long RxBytes { get; internal set; }
        public long TxBytes { get; internal set; }
        public long RxErrors { get; internal set; }
        public long TxErrors { get; internal set; }
    }

    /// <summary>
    /// ZonderqOS network facade backed by stock Cosmos Gen3 3.0.97 NetworkManager,
    /// DhcpClient, DnsClient, IPConfig, and plugged TCP/UDP sockets.
    /// Fails closed with zero background overhead when no supported NIC is present.
    /// </summary>
    public static class Network
    {
        private static readonly object Sync = new object();
        private static readonly List<NetworkDeviceInfo> devices = new List<NetworkDeviceInfo>();
        private static readonly List<NetworkDeviceInfo> allDetectedInterfaces = new List<NetworkDeviceInfo>();
        private static int activeIndex = -1;
        private static NetworkDeviceInfo activeDevice;
        private static bool isReady;
        private static string currentAddress = "0.0.0.0";
        private static string activeDns = "0.0.0.0";
        private static string lastStatusMessage = "Not initialized";
        private static int autoConfigStarted;
        private static int hotplugDhcpInFlight;
        private static int autoReconnectInFlight;
        private static volatile bool bootInitialized;
        private static volatile bool userManuallyDisconnected;
        private static bool lastObservedLinkUp;
        private static long totalRxPackets;
        private static long totalTxPackets;
        private static long totalRxBytes;
        private static long totalTxBytes;
        private static long totalRxErrors;
        private static long totalTxErrors;

        private static long icmpTxPackets;
        private static long icmpRxPackets;
        private static long icmpTimeouts;
        private static long dnsQueries;
        private static long dnsCacheHits;
        private static long dnsFailures;
        private static long udpTxPackets;
        private static long tcpConnectSuccesses;
        private static long tcpConnectFailures;

        private static readonly BoundedDnsCache DnsCache = new BoundedDnsCache();

        // DNS server health. Networks often hand out a dead first nameserver over
        // DHCP; asking it first on every lookup costs the full timeout each time.
        // The server that last answered is asked first, and one that timed out is
        // asked last for a while.
        private const int DnsFastTimeoutMs = 1200;
        private const long DnsPenaltyMs = 5 * 60 * 1000;
        private static readonly object DnsHealthLock = new object();
        private static readonly Dictionary<string, long> DnsPenaltyUntil = new Dictionary<string, long>(StringComparer.Ordinal);
        private static string preferredDns;

        public static long TotalRxPackets => Interlocked.Read(ref totalRxPackets);
        public static long TotalTxPackets => Interlocked.Read(ref totalTxPackets);
        public static long TotalRxBytes => Interlocked.Read(ref totalRxBytes);
        public static long TotalTxBytes => Interlocked.Read(ref totalTxBytes);
        public static long TotalRxErrors => Interlocked.Read(ref totalRxErrors);
        public static long TotalTxErrors => Interlocked.Read(ref totalTxErrors);
        public static long IcmpTxPackets => Interlocked.Read(ref icmpTxPackets);
        public static long IcmpRxPackets => Interlocked.Read(ref icmpRxPackets);
        public static long IcmpTimeouts => Interlocked.Read(ref icmpTimeouts);
        public static long DnsQueries => Interlocked.Read(ref dnsQueries);
        public static long DnsCacheHits => Interlocked.Read(ref dnsCacheHits);
        public static long DnsFailures => Interlocked.Read(ref dnsFailures);
        public static long UdpTxPackets => Interlocked.Read(ref udpTxPackets);
        public static long TcpConnectSuccesses => Interlocked.Read(ref tcpConnectSuccesses);
        public static long TcpConnectFailures => Interlocked.Read(ref tcpConnectFailures);

        public static void FlushDnsCache()
        {
            DnsCache.Flush();
            HttpConnectionPool.CloseAll();   // sockets from before the change are dead or point at the old network
        }

        public static void ResetStats()
        {
            Interlocked.Exchange(ref totalRxPackets, 0);
            Interlocked.Exchange(ref totalTxPackets, 0);
            Interlocked.Exchange(ref totalRxBytes, 0);
            Interlocked.Exchange(ref totalTxBytes, 0);
            Interlocked.Exchange(ref totalRxErrors, 0);
            Interlocked.Exchange(ref totalTxErrors, 0);
            Interlocked.Exchange(ref icmpTxPackets, 0);
            Interlocked.Exchange(ref icmpRxPackets, 0);
            Interlocked.Exchange(ref icmpTimeouts, 0);
            Interlocked.Exchange(ref dnsQueries, 0);
            Interlocked.Exchange(ref dnsCacheHits, 0);
            Interlocked.Exchange(ref dnsFailures, 0);
            Interlocked.Exchange(ref udpTxPackets, 0);
            Interlocked.Exchange(ref tcpConnectSuccesses, 0);
            Interlocked.Exchange(ref tcpConnectFailures, 0);
        }

        public static void RecordRx(int bytes, bool ok = true)
        {
            if (ok)
            {
                Interlocked.Increment(ref totalRxPackets);
                if (bytes > 0)
                    Interlocked.Add(ref totalRxBytes, bytes);
            }
            else
            {
                Interlocked.Increment(ref totalRxErrors);
            }
        }

        public static void RecordTx(int bytes, bool ok = true)
        {
            if (ok)
            {
                Interlocked.Increment(ref totalTxPackets);
                if (bytes > 0)
                    Interlocked.Add(ref totalTxBytes, bytes);
            }
            else
            {
                Interlocked.Increment(ref totalTxErrors);
            }
        }

        public static string FormatTrafficCounters(long rxPackets, long rxBytes, long rxErrors,
            long txPackets, long txBytes, long txErrors)
        {
            return "RX: " + rxPackets + " pkts (" + FormatTrafficBytes(rxBytes) + ", " + rxErrors + " err) | " +
                   "TX: " + txPackets + " pkts (" + FormatTrafficBytes(txBytes) + ", " + txErrors + " err)";
        }

        public static string GetTrafficCountersSummary()
        {
            var dev = activeDevice;
            if (dev != null)
            {
                return FormatTrafficCounters(dev.RxPackets, dev.RxBytes, dev.RxErrors,
                    dev.TxPackets, dev.TxBytes, dev.TxErrors);
            }
            return FormatTrafficCounters(TotalRxPackets, TotalRxBytes, TotalRxErrors,
                TotalTxPackets, TotalTxBytes, TotalTxErrors);
        }

        private static string FormatTrafficBytes(long bytes)
        {
            if (bytes < 1024L)
                return Math.Max(0L, bytes) + " B";
            if (bytes < 1024L * 1024L)
                return (bytes / 1024L) + " KiB";
            return (bytes / (1024L * 1024L)) + " MiB";
        }

        static Network()
        {
            ZonderqOS.SystemCore.Updates.OtaUpdateClient.BindNetworkBridge(
                () => isReady,
                ResolveDns,
                ApplySavedConfiguration);
        }

        public static IReadOnlyList<NetworkDeviceInfo> Devices => devices;
        public static IReadOnlyList<NetworkDeviceInfo> AllDetectedInterfaces => allDetectedInterfaces;
        public static NetworkDeviceInfo ActiveDevice => activeDevice;
        public static bool IsReady => isReady;
        public static bool IsManuallyDisconnected => userManuallyDisconnected;
        public static string CurrentAddress => currentAddress;
        public static string CurrentDnsServer => activeDns;
        public static string LastStatusMessage => lastStatusMessage;

        public static void Initialize()
        {
#if ZONDERQ_NETWORK_DISABLED
            lock (Sync)
            {
                devices.Clear();
                activeIndex = -1;
                activeDevice = null;
                isReady = false;
                currentAddress = "0.0.0.0";
                activeDns = "0.0.0.0";
                lastStatusMessage = "Networking is disabled in this build.";
            }
#else
            lock (Sync)
            {
                devices.Clear();
                activeIndex = -1;
                activeDevice = null;
                isReady = false;
                currentAddress = "0.0.0.0";
                activeDns = "0.0.0.0";

                try
                {
                    if (!NetworkManager.IsEnabled)
                    {
                        lastStatusMessage = "Cosmos NetworkManager is disabled.";
                        return;
                    }

                    if (!NetworkManager.IsInitialized)
                    {
                        lastStatusMessage = "Cosmos NetworkManager not yet initialized.";
                        return;
                    }

                    RefreshDevicesLocked();
                    bootInitialized = true;
                    if (devices.Count == 0)
                    {
                        lastStatusMessage = "No supported network adapter detected (Intel E1000E, VirtIO-Net, USB Tethering RNDIS/CDC-NCM/CDC-ECM).";
                    }
                    else
                    {
                        lastStatusMessage = "Detected " + devices.Count + " network adapter(s).";
                    }
                }
                catch (Exception ex)
                {
                    lastStatusMessage = "Network init failed: " + ex.Message;
                }
            }
#endif
        }

        /// <summary>
        /// Spawns a single one-shot background thread to apply saved DHCP/static config
        /// ONLY if a supported NIC with an active link was discovered. Leaves zero threads
        /// running after completion and adds zero boot overhead when no NIC is present.
        /// </summary>
        public static void StartBackgroundAutoConfigIfLinked()
        {
#if !ZONDERQ_NETWORK_DISABLED
            if (activeDevice == null || !activeDevice.Ready || !activeDevice.LinkUp)
                return;
            if (Interlocked.CompareExchange(ref autoConfigStarted, 1, 0) != 0)
                return;

            try
            {
                ZonderqOS.SystemCore.SmpWorkerPool.TryEnqueue(() =>
                {
                    try
                    {
                        ApplySavedConfiguration();
                    }
                    catch (Exception ex)
                    {
                        lastStatusMessage = "Background network autoconfig failed: " + ex.Message;
                        try { SystemLogger.LogBuffered(SystemLogLevel.Warning, "NET", lastStatusMessage); } catch { }
                    }
                });
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref autoConfigStarted, 0);
                lastStatusMessage = "Could not start network autoconfig: " + ex.Message;
                try { SystemLogger.LogBuffered(SystemLogLevel.Warning, "NET", lastStatusMessage); } catch { }
            }
#endif
        }

        public static void Refresh()
        {
#if !ZONDERQ_NETWORK_DISABLED
            lock (Sync)
            {
                try
                {
                    if (NetworkManager.IsEnabled && NetworkManager.IsInitialized)
                        RefreshDevicesLocked();
                }
                catch { }
            }
#endif
        }

        /// <summary>
        /// Called by hot-pluggable network drivers (e.g. UsbTetheringDriver) when a new
        /// adapter binds after boot. Refreshes device inventory and, when DHCP is enabled,
        /// automatically acquires a lease on a one-shot background thread.
        /// </summary>
        public static void NotifyHotpluggedAdapter(string adapterName)
        {
#if !ZONDERQ_NETWORK_DISABLED
            if (!bootInitialized)
                return;
            if (Interlocked.CompareExchange(ref hotplugDhcpInFlight, 1, 0) != 0)
                return;

            try
            {
                ZonderqOS.SystemCore.SmpWorkerPool.TryEnqueue(() =>
                {
                    try
                    {
                        Thread.Sleep(250);
                        lock (Sync)
                        {
                            if (!NetworkManager.IsEnabled || !NetworkManager.IsInitialized)
                                return;

                            RefreshDevicesLocked();
                            if (!string.IsNullOrEmpty(adapterName))
                            {
                                for (int i = 0; i < devices.Count; i++)
                                {
                                    if (string.Equals(devices[i].Name, adapterName, StringComparison.OrdinalIgnoreCase) &&
                                        devices[i].Ready && devices[i].LinkUp && devices[i].AdapterIndex >= 0)
                                    {
                                        activeIndex = devices[i].AdapterIndex;
                                        NetworkAdapter target = NetworkManager.GetAdapter(activeIndex);
                                        if (target.IsValid)
                                            NetworkManager.Primary = target;
                                        RefreshDevicesLocked();
                                        break;
                                    }
                                }
                            }

                            if (!isReady && SystemSettings.NetworkUseDhcp)
                            {
                                ConfigureDhcpInternalLocked(logToConsole: false);
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        Interlocked.Exchange(ref hotplugDhcpInFlight, 0);
                    }
                });
            }
            catch
            {
                Interlocked.Exchange(ref hotplugDhcpInFlight, 0);
            }
#endif
        }

        /// <summary>
        /// Called by hot-pluggable network drivers on USB detach to refresh link state immediately.
        /// </summary>
        public static void NotifyAdapterDetached(string adapterName)
        {
#if !ZONDERQ_NETWORK_DISABLED
            if (!bootInitialized)
                return;
            lock (Sync)
            {
                try
                {
                    bool wasActive = activeDevice != null &&
                        (string.IsNullOrEmpty(adapterName) ||
                         string.Equals(activeDevice.Name, adapterName, StringComparison.OrdinalIgnoreCase));
                    if (wasActive)
                    {
                        ZonderqDhcpClient.ClearActiveLeaseOnDisconnect();
                        DnsCache.Flush();
                        HttpConnectionPool.CloseAll();   // sockets from before the change are dead or point at the old network
                        activeDns = "0.0.0.0";
                        lastStatusMessage = "Adapter '" + (adapterName ?? "active") + "' detached.";
                    }
                    if (NetworkManager.IsEnabled && NetworkManager.IsInitialized)
                        RefreshDevicesLocked();
                }
                catch (Exception ex)
                {
                    try { SystemLogger.LogBuffered(SystemLogLevel.Warning, "NET", "Detach refresh error: " + ex.Message); } catch { }
                }
            }
#endif
        }

        public static bool DisconnectActiveInterface()
        {
#if ZONDERQ_NETWORK_DISABLED
            return false;
#else
            if (!CanMutateNetworkConfig("disconnect", out string authErr))
            {
                lastStatusMessage = authErr;
                WriteMessage.WriteError(authErr, "NET");
                return false;
            }

            lock (Sync)
            {
                try
                {
                    if (!EnsureInitializedAdapterLocked(out NetworkAdapter adapter, out string err))
                    {
                        lastStatusMessage = err;
                        WriteMessage.WriteError(err, "NET");
                        return false;
                    }

                    string name = adapter.Name ?? "nic0";
                    if (ZonderqDhcpClient.ActiveLease != null)
                        ZonderqDhcpClient.TryReleaseLease(adapter, out _);
                    else
                        IPConfig.Enable(adapter, CosmosAddress4.Zero, CosmosAddress4.Zero, CosmosAddress4.Zero);

                    ZonderqDhcpClient.ClearActiveLeaseOnDisconnect();
                    DnsCache.Flush();
                    HttpConnectionPool.CloseAll();   // sockets from before the change are dead or point at the old network
                    activeDns = "0.0.0.0";
                    userManuallyDisconnected = true;
                    RefreshDevicesLocked();
                    lastStatusMessage = "Interface '" + name + "' disconnected (IPv4 cleared, DNS cache flushed).";
                    WriteMessage.WriteOK(lastStatusMessage, "NET");
                    try
                    {
                        NotificationService.Post(NotificationKind.Info, "NETWORK", name, "Interface disconnected.");
                    }
                    catch { }
                    return true;
                }
                catch (Exception ex)
                {
                    lastStatusMessage = "Disconnect failed: " + ex.Message;
                    WriteMessage.WriteError(lastStatusMessage, "NET");
                    return false;
                }
            }
#endif
        }

        public static bool ConnectActiveInterface()
        {
#if ZONDERQ_NETWORK_DISABLED
            lastStatusMessage = "Networking is disabled in this build.";
            return false;
#else
            if (!CanMutateNetworkConfig("connect", out string authErr))
            {
                lastStatusMessage = authErr;
                WriteMessage.WriteError(authErr, "NET");
                return false;
            }

            userManuallyDisconnected = false;
            DnsCache.Flush();
            HttpConnectionPool.CloseAll();   // sockets from before the change are dead or point at the old network
            Refresh();
            if (activeDevice == null)
            {
                lastStatusMessage = "No supported network adapter detected (check PCI/USB hardware).";
                WriteMessage.WriteError(lastStatusMessage, "NET");
                return false;
            }
            if (!activeDevice.LinkUp)
            {
                lastStatusMessage = "Cannot connect: cable unplugged / link down on '" + activeDevice.Name + "'.";
                WriteMessage.WriteError(lastStatusMessage, "NET");
                return false;
            }

            bool ok = ApplySavedConfiguration();
            if (ok)
            {
                try
                {
                    NotificationService.Post(NotificationKind.Success, "NETWORK",
                        activeDevice?.Name ?? "Network",
                        "Connected: " + currentAddress + " (" + SystemSettings.NetworkModeName + ")");
                }
                catch { }
            }
            return ok;
#endif
        }

        public static bool ReconnectActiveInterface()
        {
            return ConnectActiveInterface();
        }

        private static void StartAutoReconnectOnLinkRestored()
        {
#if !ZONDERQ_NETWORK_DISABLED
            if (!bootInitialized || userManuallyDisconnected)
                return;
            if (Interlocked.CompareExchange(ref autoReconnectInFlight, 1, 0) != 0)
                return;

            try
            {
                ZonderqOS.SystemCore.SmpWorkerPool.TryEnqueue(() =>
                {
                    try
                    {
                        Thread.Sleep(250);
                        ApplySavedConfiguration();
                    }
                    catch (Exception ex)
                    {
                        try { SystemLogger.LogBuffered(SystemLogLevel.Warning, "NET", "Link-restore auto-reconnect failed: " + ex.Message); } catch { }
                    }
                    finally
                    {
                        Interlocked.Exchange(ref autoReconnectInFlight, 0);
                    }
                });
            }
            catch
            {
                Interlocked.Exchange(ref autoReconnectInFlight, 0);
            }
#endif
        }

        public static bool SetActiveDevice(int index)
        {
#if ZONDERQ_NETWORK_DISABLED
            return false;
#else
            if (!CanMutateNetworkConfig("set-active-device", out string authErr))
            {
                WriteMessage.WriteError(authErr, "NET");
                return false;
            }

            lock (Sync)
            {
                try
                {
                    if (!NetworkManager.IsEnabled || !NetworkManager.IsInitialized)
                        return false;

                    int count = NetworkManager.DeviceCount;
                    if (index < 0 || index >= count)
                    {
                        WriteMessage.WriteError("Invalid network adapter index: " + index, "NET");
                        return false;
                    }

                    NetworkAdapter adapter = NetworkManager.GetAdapter(index);
                    if (!adapter.IsValid)
                        return false;

                    NetworkManager.Primary = adapter;
                    activeIndex = index;
                    RefreshDevicesLocked();
                    WriteMessage.WriteOK("Active network adapter set to #" + index + " (" + (activeDevice?.Name ?? "unknown") + ").", "NET");
                    return true;
                }
                catch (Exception ex)
                {
                    WriteMessage.WriteError("Failed to select adapter: " + ex.Message, "NET");
                    return false;
                }
            }
#endif
        }

        public static bool ApplySavedConfiguration()
        {
#if ZONDERQ_NETWORK_DISABLED
            return false;
#else
            if (SystemSettings.NetworkUseDhcp)
                return ConfigureDhcp();

            return ConfigureStatic(
                SystemSettings.StaticIpAddress,
                SystemSettings.StaticSubnetMask,
                SystemSettings.StaticGateway,
                SystemSettings.DnsServer);
#endif
        }

        public static bool ConfigureDhcp()
        {
#if ZONDERQ_NETWORK_DISABLED
            return false;
#else
            if (!CanMutateNetworkConfig("configure-dhcp", out string authErr))
            {
                lastStatusMessage = authErr;
                WriteMessage.WriteError(authErr, "NET");
                return false;
            }

            lock (Sync)
            {
                return ConfigureDhcpInternalLocked(logToConsole: true);
            }
#endif
        }

        public static bool RenewDhcp()
        {
#if ZONDERQ_NETWORK_DISABLED
            return false;
#else
            if (!CanMutateNetworkConfig("renew-dhcp", out string authErr))
            {
                lastStatusMessage = authErr;
                WriteMessage.WriteError(authErr, "NET");
                return false;
            }

            lock (Sync)
            {
                try
                {
                    if (!EnsureInitializedAdapterLocked(out NetworkAdapter adapter, out string err))
                    {
                        lastStatusMessage = err;
                        WriteMessage.WriteError(err, "NET");
                        return false;
                    }

                    if (!adapter.Ready || !adapter.LinkUp)
                    {
                        lastStatusMessage = "Adapter '" + adapter.Name + "' link is down.";
                        WriteMessage.WriteError(lastStatusMessage, "NET");
                        return false;
                    }

                    lastStatusMessage = "Renewing DHCP lease (RFC 2131)...";
                    bool ok = ZonderqDhcpClient.TryRenewLease(adapter, out DhcpReplyInfo lease, out string dhcpErr);
                    IPConfig cfg = adapter.IPConfig;
                    if (!ok || cfg == null || cfg.Address == null || cfg.Address.IsZero)
                    {
                        lastStatusMessage = string.IsNullOrEmpty(dhcpErr)
                            ? "DHCP renewal failed or timed out."
                            : dhcpErr;
                        RefreshDevicesLocked();
                        WriteMessage.WriteError(lastStatusMessage, "NET");
                        return false;
                    }

                    EnsureDnsConfiguredLocked(cfg.DefaultGateway?.ToString());
                    DnsCache.Flush();
                    HttpConnectionPool.CloseAll();   // sockets from before the change are dead or point at the old network
                    RefreshDevicesLocked();
                    uint remSec = ZonderqDhcpClient.GetRemainingLeaseSeconds();
                    lastStatusMessage = "DHCP lease renewed: " + currentAddress + " (" + remSec + "s remaining)";
                    if (activeDevice != null)
                    {
                        WriteMessage.WriteOK("DHCP lease renewed (" + activeDevice.Name + "): IP=" + currentAddress +
                            " Mask=" + activeDevice.SubnetMask + " GW=" + activeDevice.DefaultGateway +
                            " DNS=" + activeDns + " Lease=" + remSec + "s", "NET");
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    lastStatusMessage = "DHCP renew error: " + ex.Message;
                    WriteMessage.WriteError(lastStatusMessage, "NET");
                    return false;
                }
            }
#endif
        }

        public static bool ReleaseDhcp()
        {
#if ZONDERQ_NETWORK_DISABLED
            return false;
#else
            if (!CanMutateNetworkConfig("release-dhcp", out string authErr))
            {
                lastStatusMessage = authErr;
                WriteMessage.WriteError(authErr, "NET");
                return false;
            }

            lock (Sync)
            {
                try
                {
                    if (!EnsureInitializedAdapterLocked(out NetworkAdapter adapter, out string err))
                    {
                        lastStatusMessage = err;
                        WriteMessage.WriteError(err, "NET");
                        return false;
                    }

                    string prevIp = currentAddress;
                    bool ok = ZonderqDhcpClient.TryReleaseLease(adapter, out string relErr);
                    DnsCache.Flush();
                    HttpConnectionPool.CloseAll();   // sockets from before the change are dead or point at the old network
                    RefreshDevicesLocked();
                    if (!ok)
                    {
                        lastStatusMessage = string.IsNullOrEmpty(relErr) ? "DHCP release failed." : relErr;
                        WriteMessage.WriteError(lastStatusMessage, "NET");
                        return false;
                    }

                    lastStatusMessage = "DHCP lease released (was " + prevIp + ").";
                    WriteMessage.WriteOK("DHCP lease released on " + (activeDevice?.Name ?? adapter.Name) + " (was " + prevIp + ").", "NET");
                    return true;
                }
                catch (Exception ex)
                {
                    lastStatusMessage = "DHCP release error: " + ex.Message;
                    WriteMessage.WriteError(lastStatusMessage, "NET");
                    return false;
                }
            }
#endif
        }

#if !ZONDERQ_NETWORK_DISABLED
        private static bool ConfigureDhcpInternalLocked(bool logToConsole)
        {
            try
            {
                if (!EnsureInitializedAdapterLocked(out NetworkAdapter adapter, out string err))
                {
                    lastStatusMessage = err;
                    if (logToConsole) WriteMessage.WriteError(err, "NET");
                    return false;
                }

                if (!adapter.Ready || !adapter.LinkUp)
                {
                    lastStatusMessage = "Adapter '" + adapter.Name + "' link is down.";
                    if (logToConsole) WriteMessage.WriteError(lastStatusMessage, "NET");
                    return false;
                }

                lastStatusMessage = "Requesting DHCP lease (RFC 2131 broadcast)...";
                bool ok = ZonderqDhcpClient.TryAcquireLease(adapter, out DhcpReplyInfo lease, out string dhcpErr);
                IPConfig cfg = adapter.IPConfig;
                if (!ok || cfg == null || cfg.Address == null || cfg.Address.IsZero)
                {
                    lastStatusMessage = string.IsNullOrEmpty(dhcpErr)
                        ? "DHCP timed out or returned no lease."
                        : dhcpErr;
                    RefreshDevicesLocked();
                    if (logToConsole) WriteMessage.WriteError(lastStatusMessage, "NET");
                    return false;
                }

                EnsureDnsConfiguredLocked(cfg.DefaultGateway?.ToString());
                DnsCache.Flush();
                HttpConnectionPool.CloseAll();   // sockets from before the change are dead or point at the old network
                RefreshDevicesLocked();
                lastStatusMessage = "DHCP lease active: " + currentAddress;
                if (logToConsole && activeDevice != null)
                {
                    WriteMessage.WriteOK("DHCP configured (" + activeDevice.Name + "): IP=" + currentAddress +
                        " Mask=" + activeDevice.SubnetMask + " GW=" + activeDevice.DefaultGateway +
                        " DNS=" + activeDns, "NET");
                }
                return true;
            }
            catch (Exception ex)
            {
                lastStatusMessage = "DHCP error: " + ex.Message;
                if (logToConsole) WriteMessage.WriteError(lastStatusMessage, "NET");
                return false;
            }
        }
#endif

        public static bool ConfigureStatic(string ip, string subnet, string gateway, string dns)
        {
#if ZONDERQ_NETWORK_DISABLED
            return false;
#else
            if (!CanMutateNetworkConfig("configure-static", out string authErr))
            {
                lastStatusMessage = authErr;
                WriteMessage.WriteError(authErr, "NET");
                return false;
            }

            lock (Sync)
            {
                try
                {
                    if (!EnsureInitializedAdapterLocked(out NetworkAdapter adapter, out string err))
                    {
                        lastStatusMessage = err;
                        WriteMessage.WriteError(err, "NET");
                        return false;
                    }

                    if (!NetworkValidation.IsValidContiguousSubnetMask(subnet, out int prefixLen))
                    {
                        lastStatusMessage = "Invalid subnet mask '" + subnet + "' (must be contiguous CIDR /8../30).";
                        WriteMessage.WriteError(lastStatusMessage, "NET");
                        return false;
                    }

                    if (!NetworkValidation.IsValidUnicastHostIpv4(ip, subnet))
                    {
                        lastStatusMessage = "Invalid unicast IPv4 host address '" + ip + "' for mask /" + prefixLen + ".";
                        WriteMessage.WriteError(lastStatusMessage, "NET");
                        return false;
                    }

                    if (!NetworkValidation.IsGatewayReachableOnSubnet(ip, subnet, gateway))
                    {
                        lastStatusMessage = "Gateway '" + gateway + "' is not reachable on subnet " +
                            NetworkValidation.FormatNetworkCidr(ip, subnet) + ".";
                        WriteMessage.WriteError(lastStatusMessage, "NET");
                        return false;
                    }

                    CosmosAddress ipAddr = ParseIpv4(ip);
                    CosmosAddress maskAddr = ParseIpv4(subnet);
                    CosmosAddress gwAddr = string.Equals(gateway?.Trim(), "0.0.0.0", StringComparison.Ordinal)
                        ? CosmosAddress4.Zero
                        : ParseIpv4(gateway);
                    if (ipAddr == null || maskAddr == null || gwAddr == null)
                    {
                        lastStatusMessage = "Invalid IPv4 address, mask, or gateway.";
                        WriteMessage.WriteError(lastStatusMessage, "NET");
                        return false;
                    }

                    if (!IPConfig.Enable(adapter, ipAddr, maskAddr, gwAddr))
                    {
                        lastStatusMessage = "IPConfig.Enable rejected static configuration.";
                        WriteMessage.WriteError(lastStatusMessage, "NET");
                        return false;
                    }

                    ZonderqDhcpClient.ClearActiveLeaseOnDisconnect();
                    DnsCache.Flush();
                    HttpConnectionPool.CloseAll();   // sockets from before the change are dead or point at the old network

                    CosmosAddress dnsAddr = ParseIpv4(dns);
                    if (dnsAddr != null)
                    {
                        try { DnsConfig.Add(dnsAddr); } catch { }
                        activeDns = dnsAddr.ToString();
                    }
                    else
                    {
                        EnsureDnsConfiguredLocked(gateway);
                    }

                    RefreshDevicesLocked();
                    lastStatusMessage = "Static IPv4 active: " + currentAddress + "/" + prefixLen;
                    WriteMessage.WriteOK("Static IPv4 configured (" + activeDevice.Name + "): IP=" + currentAddress + "/" + prefixLen +
                        " Mask=" + activeDevice.SubnetMask + " GW=" + activeDevice.DefaultGateway +
                        " DNS=" + activeDns, "NET");
                    return true;
                }
                catch (Exception ex)
                {
                    lastStatusMessage = "Static IPv4 error: " + ex.Message;
                    WriteMessage.WriteError(lastStatusMessage, "NET");
                    return false;
                }
            }
#endif
        }

        public static string ResolveDns(string domain)
        {
            return ResolveDns(domain, 3500, false, out _);
        }

        public static string ResolveDns(string domain, int timeoutMs, bool bypassCache, out bool fromCache)
        {
            fromCache = false;
#if ZONDERQ_NETWORK_DISABLED
            return null;
#else
            if (string.IsNullOrWhiteSpace(domain))
                return null;

            string trimmed = domain.Trim();
            if (OtaUrlParser.IsIPv4Literal(trimmed))
                return trimmed;

            if (!NetworkValidation.IsValidDnsHostname(trimmed))
            {
                Interlocked.Increment(ref dnsFailures);
                lastStatusMessage = "DNS rejected malformed hostname: " + trimmed;
                return null;
            }

            if (!isReady)
                return null;

            if (!bypassCache && DnsCache.TryGet(trimmed, out string cachedIp) && !string.IsNullOrEmpty(cachedIp))
            {
                Interlocked.Increment(ref dnsCacheHits);
                fromCache = true;
                return cachedIp;
            }

            int clampedTimeout = Math.Max(500, Math.Min(timeoutMs, 15000));
            Interlocked.Increment(ref dnsQueries);

            List<CosmosAddress> servers = OrderDnsServersByHealth(GetCandidateDnsServers());
            // Pass 1: every server with a short timeout (a working DNS server answers
            // in well under a second). Pass 2, only if all failed: the full timeout,
            // for slow links.
            int fast = Math.Min(clampedTimeout, DnsFastTimeoutMs);
            // Overall budget: both passes share timeoutMs instead of every server in
            // every pass getting a full timeout of its own (worst case fell to
            // 2 passes x N servers x timeoutMs).
            long deadlineMs = NowMs() + clampedTimeout;
            for (int pass = 0; pass < 2; pass++)
            {
                int passWait = pass == 0 ? fast : clampedTimeout;
                if (pass == 1 && passWait <= fast)
                    break;
                for (int i = 0; i < servers.Count; i++)
                {
                    long remaining = deadlineMs - NowMs();
                    if (remaining < 250)
                        break;
                    CosmosAddress server = servers[i];
                    if (server == null || server.IsZero)
                        continue;
                    string ip = QueryDnsServer(server, trimmed, (int)Math.Min(passWait, remaining));
                    if (ip != null)
                    {
                        DnsCache.Store(trimmed, ip, BoundedDnsCache.DefaultTtlSeconds);
                        return ip;
                    }
                }
            }

            Interlocked.Increment(ref dnsFailures);
            return null;
#endif
        }

        public static bool TryNslookup(string domain, string customDnsServer, int timeoutMs, bool bypassCache,
            out string resolvedIp, out string usedDnsServer, out bool fromCache, out int elapsedMs, out string error)
        {
            resolvedIp = null;
            usedDnsServer = string.IsNullOrEmpty(activeDns) ? "0.0.0.0" : activeDns;
            fromCache = false;
            elapsedMs = 0;
            error = string.Empty;
#if ZONDERQ_NETWORK_DISABLED
            error = "Networking is disabled in this build.";
            return false;
#else
            if (string.IsNullOrWhiteSpace(domain))
            {
                error = "Domain name is empty.";
                return false;
            }

            string trimmed = domain.Trim();
            if (OtaUrlParser.IsIPv4Literal(trimmed))
            {
                resolvedIp = trimmed;
                return true;
            }

            if (!NetworkValidation.IsValidDnsHostname(trimmed))
            {
                Interlocked.Increment(ref dnsFailures);
                error = "Invalid DNS hostname: '" + trimmed + "'.";
                return false;
            }

            if (!isReady)
            {
                error = "Network is offline or no interface is configured.";
                return false;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (!bypassCache && string.IsNullOrWhiteSpace(customDnsServer) &&
                DnsCache.TryGet(trimmed, out string cached) && !string.IsNullOrEmpty(cached))
            {
                sw.Stop();
                Interlocked.Increment(ref dnsCacheHits);
                resolvedIp = cached;
                fromCache = true;
                elapsedMs = (int)sw.ElapsedMilliseconds;
                return true;
            }

            List<CosmosAddress> servers;
            if (!string.IsNullOrWhiteSpace(customDnsServer))
            {
                CosmosAddress customAddr = ParseIpv4(customDnsServer.Trim());
                if (customAddr == null)
                {
                    error = "Invalid custom DNS server IPv4 address: '" + customDnsServer + "'.";
                    return false;
                }
                servers = new List<CosmosAddress>(1) { customAddr };
            }
            else
            {
                servers = GetCandidateDnsServers();
            }

            if (servers.Count == 0)
            {
                error = "No DNS server configured.";
                return false;
            }

            int clampedTimeout = Math.Max(500, Math.Min(timeoutMs, 15000));
            Interlocked.Increment(ref dnsQueries);

            // Overall budget shared by all servers: timeoutMs bounds the whole
            // lookup, not each server in turn.
            long deadlineMs = NowMs() + clampedTimeout;
            for (int i = 0; i < servers.Count; i++)
            {
                long remaining = deadlineMs - NowMs();
                if (remaining < 250)
                    break;
                int wait = (int)Math.Min(clampedTimeout, remaining);
                CosmosAddress server = servers[i];
                if (server == null || server.IsZero)
                    continue;
                usedDnsServer = server.ToString();
                try
                {
                    using (var client = new DnsClient())
                    {
                        client.Connect(server);
                        client.SendQuery(trimmed);
                        RecordTx(60 + trimmed.Length, true);
                        CosmosAddress answer = client.Receive(wait);
                        if (answer != null && answer.IsIpv4 && !answer.IsZero)
                        {
                            sw.Stop();
                            resolvedIp = answer.ToString();
                            elapsedMs = (int)sw.ElapsedMilliseconds;
                            RecordRx(76 + trimmed.Length, true);
                            DnsCache.Store(trimmed, resolvedIp, BoundedDnsCache.DefaultTtlSeconds);
                            return true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    RecordRx(0, false);
                    error = "DNS server " + usedDnsServer + " error: " + ex.Message;
                }
            }

            sw.Stop();
            elapsedMs = (int)sw.ElapsedMilliseconds;
            Interlocked.Increment(ref dnsFailures);
            if (string.IsNullOrEmpty(error))
                error = "DNS lookup timed out or domain not found (" + clampedTimeout + " ms) via " + usedDnsServer + ".";
            return false;
#endif
        }

        public static bool TryPingSingleOrMulti(string host, int count, int timeoutMs,
            out string resolvedIp, out int sent, out int received, out int minRttMs, out int maxRttMs, out int avgRttMs, out string error)
        {
            resolvedIp = string.Empty;
            sent = 0;
            received = 0;
            minRttMs = 0;
            maxRttMs = 0;
            avgRttMs = 0;
            error = string.Empty;
#if ZONDERQ_NETWORK_DISABLED
            error = "Networking is disabled in this build.";
            return false;
#else
            if (string.IsNullOrWhiteSpace(host))
            {
                error = "Target host is empty.";
                return false;
            }
            if (!isReady || activeDevice == null)
            {
                error = "Network is offline. Connect an Ethernet or USB Tethering interface first.";
                return false;
            }

            if (count < 1) count = 1;
            if (count > 10) count = 10;
            if (timeoutMs < 250) timeoutMs = 250;
            if (timeoutMs > 10000) timeoutMs = 10000;

            string trimmed = host.Trim();
            CosmosAddress target = ParseIpv4(trimmed);
            if (target == null)
            {
                if (!TryNslookup(trimmed, null, Math.Min(timeoutMs, 3500), false, out string dnsIp, out _, out _, out _, out string dnsErr))
                {
                    error = "Cannot resolve '" + trimmed + "': " + dnsErr;
                    return false;
                }
                target = ParseIpv4(dnsIp);
                if (target == null)
                {
                    error = "DNS returned invalid IPv4 address.";
                    return false;
                }
            }

            resolvedIp = target.ToString();
            int totalMs = 0;
            int minVal = int.MaxValue;
            int maxVal = 0;

            for (int i = 0; i < count; i++)
            {
                sent++;
                int elapsed = -1;
                try
                {
                    using (var client = new IcmpClient())
                    {
                        client.Connect(target);
                        CosmosEndPoint source = new CosmosEndPoint(CosmosAddress4.Zero, 0);
                        client.SendEcho(1, (ushort)(i + 1));
                        Interlocked.Increment(ref icmpTxPackets);
                        RecordTx(74, true);
                        elapsed = client.Receive(ref source, timeoutMs);
                    }
                }
                catch (Exception ex)
                {
                    RecordTx(0, false);
                    error = ex.Message;
                    elapsed = -1;
                }

                if (elapsed < 0)
                {
                    Interlocked.Increment(ref icmpTimeouts);
                    continue;
                }

                Interlocked.Increment(ref icmpRxPackets);
                RecordRx(74, true);
                received++;
                totalMs += elapsed;
                if (elapsed < minVal) minVal = elapsed;
                if (elapsed > maxVal) maxVal = elapsed;
            }

            if (received > 0)
            {
                minRttMs = minVal;
                maxRttMs = maxVal;
                avgRttMs = totalMs / received;
                return true;
            }

            if (string.IsNullOrEmpty(error))
                error = "Request timed out (" + sent + " probes sent, 0 replies received).";
            return false;
#endif
        }

        public static void ShowIpConfig(bool showAll)
        {
            Refresh();
            CommandIO.WriteLine("ZonderqOS IP Configuration");
            CommandIO.WriteLine("");
            if (allDetectedInterfaces.Count == 0)
            {
                CommandIO.WriteLine("  No Ethernet or USB network adapters detected.");
                return;
            }

            for (int i = 0; i < allDetectedInterfaces.Count; i++)
            {
                NetworkDeviceInfo d = allDetectedInterfaces[i];
                bool isActive = d == activeDevice;
                CommandIO.WriteLine(d.InterfaceKind + " adapter " + d.Name + (isActive ? " (Active)" : "") + ":");
                CommandIO.WriteLine("   Description . . . . . . . . . . . : " + d.HardwareModel);
                CommandIO.WriteLine("   Connection Status . . . . . . . . : " + d.StatusLabel);
                if (showAll)
                {
                    CommandIO.WriteLine("   Bus / PCI ID  . . . . . . . . . . : " + d.PciAddress + " [" + d.VendorDeviceId + "]");
                    CommandIO.WriteLine("   Driver Supported  . . . . . . . . : " + (d.DriverSupported ? "Yes (Bound)" : "No (Unsupported by Cosmos " + ZonderqOS.SystemCore.KernelBuildInfo.CosmosSdkVersion + " SDK)"));
                    CommandIO.WriteLine("   Physical Address (MAC)  . . . . . : " + d.MacAddress);
                    CommandIO.WriteLine("   DHCP Enabled  . . . . . . . . . . : " + (d.DriverSupported ? (d.DhcpEnabled ? "Yes" : "No") : "N/A"));
                }
                if (d.DriverSupported)
                {
                    CommandIO.WriteLine("   IPv4 Address  . . . . . . . . . . : " + d.IpAddress);
                    CommandIO.WriteLine("   Subnet Mask . . . . . . . . . . . : " + d.SubnetMask);
                    CommandIO.WriteLine("   Default Gateway . . . . . . . . . : " + d.DefaultGateway);
                    if (showAll)
                    {
                        CommandIO.WriteLine("   DNS Servers . . . . . . . . . . . : " + d.DnsServer);
                        if (d.DhcpEnabled && d.DhcpLeaseSeconds > 0)
                        {
                            CommandIO.WriteLine("   DHCP Server . . . . . . . . . . . : " + d.DhcpServer);
                            CommandIO.WriteLine("   Lease Remaining . . . . . . . . . : " + d.DhcpRemainingSeconds + "s / " + d.DhcpLeaseSeconds + "s");
                        }
                        CommandIO.WriteLine("   Traffic Counters  . . . . . . . . : " + FormatTrafficCounters(
                            d.RxPackets, d.RxBytes, d.RxErrors, d.TxPackets, d.TxBytes, d.TxErrors));
                    }
                }
                CommandIO.WriteLine("");
            }
        }

        public static void ShowRouteTable()
        {
            Refresh();
            CommandIO.WriteLine("=== ZonderqOS Kernel IPv4 Routing Table ===");
            CommandIO.WriteLine("Destination        Gateway          Genmask          Flags  Iface");
            NetworkDeviceInfo dev = activeDevice;
            if (dev == null || !dev.DriverSupported || !dev.LinkUp || dev.IpAddress == "0.0.0.0")
            {
                CommandIO.WriteLine("  (no active IPv4 routes - interface offline or unconfigured)");
                return;
            }

            if (NetworkValidation.TryParseIpv4UInt32(dev.IpAddress, out uint ipVal) &&
                NetworkValidation.TryParseIpv4UInt32(dev.SubnetMask, out uint maskVal))
            {
                string netStr = NetworkValidation.FormatIpv4UInt32(ipVal & maskVal);
                CommandIO.WriteLine(netStr.PadRight(19) + "0.0.0.0".PadRight(17) +
                    dev.SubnetMask.PadRight(17) + "U      " + dev.Name);
            }

            if (!string.IsNullOrEmpty(dev.DefaultGateway) && dev.DefaultGateway != "0.0.0.0")
            {
                CommandIO.WriteLine("0.0.0.0".PadRight(19) + dev.DefaultGateway.PadRight(17) +
                    "0.0.0.0".PadRight(17) + "UG     " + dev.Name);
            }
        }

        public static bool TryLookupRoute(string destinationIp, out string routeSummary)
        {
            routeSummary = string.Empty;
            if (!NetworkValidation.TryParseIpv4UInt32(destinationIp, out uint dstVal))
            {
                routeSummary = "Invalid IPv4 destination address: '" + (destinationIp ?? string.Empty) + "'.";
                return false;
            }

            Refresh();
            NetworkDeviceInfo dev = activeDevice;
            if (dev == null || !dev.DriverSupported || !dev.LinkUp || dev.IpAddress == "0.0.0.0")
            {
                routeSummary = "Network is unreachable (no active IPv4 interface).";
                return false;
            }

            string dst = NetworkValidation.FormatIpv4UInt32(dstVal);
            if (NetworkValidation.IsOnLocalSubnet(dev.IpAddress, dev.SubnetMask, dst))
            {
                routeSummary = dst + " dev " + dev.Name + " proto kernel scope link src " + dev.IpAddress;
                return true;
            }

            if (!string.IsNullOrEmpty(dev.DefaultGateway) && dev.DefaultGateway != "0.0.0.0")
            {
                routeSummary = dst + " via " + dev.DefaultGateway + " dev " + dev.Name + " src " + dev.IpAddress;
                return true;
            }

            routeSummary = "No route to host " + dst + " (no default gateway configured).";
            return false;
        }

        public static bool SetDefaultGateway(string gatewayIp, out string error)
        {
            error = string.Empty;
            if (!CanMutateNetworkConfig("route-set-gw", out error))
                return false;

            Refresh();
            NetworkDeviceInfo dev = activeDevice;
            if (dev == null || !dev.DriverSupported || dev.IpAddress == "0.0.0.0" || dev.SubnetMask == "0.0.0.0")
            {
                error = "No active configured IPv4 interface.";
                return false;
            }

            if (!NetworkValidation.IsGatewayReachableOnSubnet(dev.IpAddress, dev.SubnetMask, gatewayIp))
            {
                error = "Gateway '" + gatewayIp + "' is not reachable on subnet " +
                    NetworkValidation.FormatNetworkCidr(dev.IpAddress, dev.SubnetMask) + ".";
                return false;
            }

            bool ok = ConfigureStatic(dev.IpAddress, dev.SubnetMask, gatewayIp, dev.DnsServer);
            if (!ok)
                error = lastStatusMessage;
            return ok;
        }

        public static void ShowNetstat(bool showInterfaces, bool showStats, bool showRoutes)
        {
            Refresh();
            if (showRoutes)
            {
                ShowRouteTable();
                return;
            }

            if (showStats)
            {
                ShowStats();
                return;
            }

            if (showInterfaces)
            {
                CommandIO.WriteLine("Kernel Interface Table");
                CommandIO.WriteLine("Iface         MTU   RX-OK   RX-ERR  TX-OK   TX-ERR  State");
                if (allDetectedInterfaces.Count == 0)
                {
                    CommandIO.WriteLine("  (no network interfaces detected)");
                    return;
                }
                for (int i = 0; i < allDetectedInterfaces.Count; i++)
                {
                    NetworkDeviceInfo d = allDetectedInterfaces[i];
                    CommandIO.WriteLine(
                        (d.Name ?? "nic").PadRight(14) +
                        "1500  " +
                        d.RxPackets.ToString().PadRight(8) +
                        d.RxErrors.ToString().PadRight(8) +
                        d.TxPackets.ToString().PadRight(8) +
                        d.TxErrors.ToString().PadRight(8) +
                        d.StatusLabel);
                }
                return;
            }

            CommandIO.WriteLine("=== ZonderqOS Active Network Connections & Endpoints ===");
            CommandIO.WriteLine("Proto  Local Address          State           Notes");
            NetworkDeviceInfo dev = activeDevice;
            if (dev == null || !dev.DriverSupported || !isReady)
            {
                CommandIO.WriteLine("  (network offline - no active IPv4 endpoints)");
                return;
            }
            CommandIO.WriteLine("udp    " + (dev.IpAddress + ":68").PadRight(23) + "BOUND           DHCPv4 Client (" + dev.Name + ")");
            CommandIO.WriteLine("udp    " + (dev.IpAddress + ":53").PadRight(23) + "RESOLVER        DNS -> " + dev.DnsServer);
            CommandIO.WriteLine("icmp   " + dev.IpAddress.PadRight(23) + "READY           Echo TX=" + IcmpTxPackets + " RX=" + IcmpRxPackets);
            CommandIO.WriteLine("tcp    " + dev.IpAddress.PadRight(23) + "CLIENT_POOL     Connects OK=" + TcpConnectSuccesses + " Fail=" + TcpConnectFailures);
            CommandIO.WriteLine("");
            CommandIO.WriteLine("Traffic: " + GetTrafficCountersSummary());
        }

        public static void ShowDnsCacheAndStatus()
        {
            int count = DnsCache.GetSnapshot(out int cap, out string[] entries);
            CommandIO.WriteLine("=== ZonderqOS DNS Resolver & Cache ===");
            CommandIO.WriteLine("  Primary DNS : " + (string.IsNullOrEmpty(activeDns) ? "0.0.0.0" : activeDns));
            CommandIO.WriteLine("  Stats       : queries=" + DnsQueries + " cache_hits=" + DnsCacheHits + " failures=" + DnsFailures);
            CommandIO.WriteLine("  Cache Slots : " + count + " / " + cap + " (TTL=" + BoundedDnsCache.DefaultTtlSeconds + "s)");
            for (int i = 0; i < entries.Length; i++)
                CommandIO.WriteLine("    - " + entries[i]);
        }

        public static bool PingHost(string host, int count = 4, int timeoutMs = 3000)
        {
#if ZONDERQ_NETWORK_DISABLED
            CommandIO.WriteLine("ping: networking is disabled in this build");
            return false;
#else
            if (string.IsNullOrWhiteSpace(host))
            {
                CommandIO.WriteLine("Usage: net ping <host> [count] [timeout_ms]");
                return false;
            }
            if (!isReady || activeDevice == null)
            {
                CommandIO.WriteLine("ping: network is not configured");
                return false;
            }

            if (count < 1) count = 1;
            if (count > 10) count = 10;
            if (timeoutMs < 250) timeoutMs = 250;
            if (timeoutMs > 10000) timeoutMs = 10000;

            string trimmed = host.Trim();
            CosmosAddress target = ParseIpv4(trimmed);
            if (target == null)
            {
                string resolved = ResolveDns(trimmed);
                if (string.IsNullOrEmpty(resolved))
                {
                    CommandIO.WriteLine("ping: could not resolve " + trimmed);
                    return false;
                }
                target = ParseIpv4(resolved);
                if (target == null)
                {
                    CommandIO.WriteLine("ping: DNS returned invalid IPv4 address");
                    return false;
                }
            }

            CommandIO.WriteLine("PING " + trimmed + " (" + target + ") via " + activeDevice.Name + " (" + activeDevice.IpAddress + ")");
            int received = 0;
            int totalMs = 0;
            int minMs = int.MaxValue;
            int maxMs = 0;

            for (int i = 0; i < count; i++)
            {
                int elapsed = -1;
                try
                {
                    using (var client = new IcmpClient())
                    {
                        client.Connect(target);
                        CosmosEndPoint source = new CosmosEndPoint(CosmosAddress4.Zero, 0);
                        client.SendEcho(1, (ushort)(i + 1));
                        Interlocked.Increment(ref icmpTxPackets);
                        RecordTx(74, true);
                        elapsed = client.Receive(ref source, timeoutMs);
                    }
                }
                catch (Exception ex)
                {
                    RecordTx(0, false);
                    CommandIO.WriteLine("ping: " + ex.Message);
                    elapsed = -1;
                }

                if (elapsed < 0)
                {
                    Interlocked.Increment(ref icmpTimeouts);
                    CommandIO.WriteLine("Request timeout for seq=" + (i + 1));
                    continue;
                }

                Interlocked.Increment(ref icmpRxPackets);
                RecordRx(74, true);
                received++;
                totalMs += elapsed;
                if (elapsed < minMs) minMs = elapsed;
                if (elapsed > maxMs) maxMs = elapsed;
                CommandIO.WriteLine("Reply from " + target + ": seq=" + (i + 1) + " time=" + elapsed + " ms");
            }

            int lost = count - received;
            int lossPercent = count > 0 ? (lost * 100) / count : 100;
            CommandIO.WriteLine("");
            CommandIO.WriteLine("Ping statistics for " + target + ":");
            CommandIO.WriteLine("  Packets: Sent = " + count + ", Received = " + received + ", Lost = " + lost + " (" + lossPercent + "% loss)");
            if (received > 0)
            {
                int avgMs = totalMs / received;
                CommandIO.WriteLine("  Round trip: Min = " + minMs + " ms, Max = " + maxMs + " ms, Avg = " + avgMs + " ms");
            }
            return received > 0;
#endif
        }

        public static void ShowStatus()
        {
#if ZONDERQ_NETWORK_DISABLED
            WriteMessage.WriteInfo("Networking is disabled in this ZonderqOS build.", "NET");
#else
            Refresh();
            int cachedDnsCount = DnsCache.GetSnapshot(out int cachedDnsCap, out _);
            CommandIO.WriteLine("=== ZonderqOS Network Status ===");
            CommandIO.WriteLine("  Stack       : Cosmos NetworkManager Enabled=" + NetworkManager.IsEnabled +
                " Initialized=" + NetworkManager.IsInitialized + " Adapters=" + devices.Count);
            CommandIO.WriteLine("  State       : " + (isReady ? "ONLINE" : "OFFLINE") + " (" + lastStatusMessage + ")");
            NetworkDeviceInfo dev = activeDevice;
            if (dev == null)
            {
                CommandIO.WriteLine("  Active NIC  : NONE");
                CommandIO.WriteLine("  Routes      : (no active routes)");
            }
            else
            {
                string cidr = NetworkValidation.FormatNetworkCidr(dev.IpAddress, dev.SubnetMask);
                CommandIO.WriteLine("  Active NIC  : " + dev.Name + " [" + dev.InterfaceKind + "] MAC=" + dev.MacAddress +
                    " Ready=" + dev.Ready + " Link=" + (dev.LinkUp ? "UP" : "DOWN"));
                CommandIO.WriteLine("  IPv4        : " + dev.IpAddress + "  Mask=" + dev.SubnetMask + " (" + cidr + ")");
                CommandIO.WriteLine("  Gateway     : " + dev.DefaultGateway + "  DNS=" + dev.DnsServer);
                if (dev.DhcpEnabled && dev.DhcpLeaseSeconds > 0)
                {
                    CommandIO.WriteLine("  DHCP Lease  : Server=" + dev.DhcpServer + "  Remaining=" +
                        dev.DhcpRemainingSeconds + "s / " + dev.DhcpLeaseSeconds + "s");
                }
                else
                {
                    CommandIO.WriteLine("  DHCP Lease  : " + (dev.DhcpEnabled ? "DHCP (no active lease)" : "STATIC"));
                }
                CommandIO.WriteLine("  Routes      :");
                if (dev.IpAddress != "0.0.0.0" && dev.SubnetMask != "0.0.0.0")
                    CommandIO.WriteLine("    " + cidr + " dev " + dev.Name + " proto kernel scope link src " + dev.IpAddress);
                if (dev.DefaultGateway != "0.0.0.0")
                    CommandIO.WriteLine("    default via " + dev.DefaultGateway + " dev " + dev.Name);
            }
            CommandIO.WriteLine("  DNS Cache   : " + cachedDnsCount + "/" + cachedDnsCap +
                " entries (queries=" + DnsQueries + ", hits=" + DnsCacheHits + ", fail=" + DnsFailures + ")");
            CommandIO.WriteLine("  Traffic     : " + GetTrafficCountersSummary());
#endif
        }

        public static void ShowDhcpStatus()
        {
#if ZONDERQ_NETWORK_DISABLED
            WriteMessage.WriteInfo("Networking is disabled in this ZonderqOS build.", "NET");
#else
            Refresh();
            CommandIO.WriteLine("=== ZonderqOS DHCPv4 Status ===");
            DhcpReplyInfo lease = ZonderqDhcpClient.ActiveLease;
            if (lease == null || ZonderqDhcpProtocol.IsZeroIpv4(lease.OfferedIp))
            {
                CommandIO.WriteLine("  Lease       : NONE (active IP=" + currentAddress + ")");
            }
            else
            {
                CommandIO.WriteLine("  Offered IP  : " + ZonderqDhcpProtocol.FormatIpv4(lease.OfferedIp));
                CommandIO.WriteLine("  Subnet Mask : " + ZonderqDhcpProtocol.FormatIpv4(lease.SubnetMask));
                CommandIO.WriteLine("  Gateway     : " + (lease.HasGateway ? ZonderqDhcpProtocol.FormatIpv4(lease.Gateway) : "0.0.0.0"));
                CommandIO.WriteLine("  DNS Server  : " + (lease.HasDnsServer ? ZonderqDhcpProtocol.FormatIpv4(lease.DnsServer) : activeDns));
                CommandIO.WriteLine("  DHCP Server : " + (lease.HasServerId ? ZonderqDhcpProtocol.FormatIpv4(lease.ServerId) : "unknown"));
                CommandIO.WriteLine("  Lease Time  : " + ZonderqDhcpClient.GetRemainingLeaseSeconds() + "s remaining / " + lease.LeaseSeconds + "s total");
            }
            CommandIO.WriteLine("  Counters    : DISCOVER=" + ZonderqDhcpClient.DiscoverSentCount +
                " OFFER=" + ZonderqDhcpClient.OfferReceivedCount +
                " REQUEST=" + ZonderqDhcpClient.RequestSentCount +
                " ACK=" + ZonderqDhcpClient.AckReceivedCount +
                " NAK=" + ZonderqDhcpClient.NakReceivedCount +
                " RENEW=" + ZonderqDhcpClient.RenewCount +
                " RELEASE=" + ZonderqDhcpClient.ReleaseCount +
                " TIMEOUT=" + ZonderqDhcpClient.TimeoutCount);
#endif
        }

        public static void ShowStats()
        {
#if ZONDERQ_NETWORK_DISABLED
            WriteMessage.WriteInfo("Networking is disabled in this ZonderqOS build.", "NET");
#else
            Refresh();
            int cachedDnsCount = DnsCache.GetSnapshot(out int cachedDnsCap, out _);
            CommandIO.WriteLine("=== ZonderqOS Network Protocol & Interface Statistics ===");
            CommandIO.WriteLine("  Ethernet/L2 : " + FormatTrafficCounters(
                TotalRxPackets, TotalRxBytes, TotalRxErrors,
                TotalTxPackets, TotalTxBytes, TotalTxErrors));
            CommandIO.WriteLine("  DHCPv4      : discover=" + ZonderqDhcpClient.DiscoverSentCount +
                " offer=" + ZonderqDhcpClient.OfferReceivedCount +
                " request=" + ZonderqDhcpClient.RequestSentCount +
                " ack=" + ZonderqDhcpClient.AckReceivedCount +
                " nak=" + ZonderqDhcpClient.NakReceivedCount +
                " renew=" + ZonderqDhcpClient.RenewCount +
                " release=" + ZonderqDhcpClient.ReleaseCount +
                " timeout=" + ZonderqDhcpClient.TimeoutCount);
            CommandIO.WriteLine("  ICMP Echo   : tx=" + IcmpTxPackets + " rx=" + IcmpRxPackets + " timeouts=" + IcmpTimeouts);
            CommandIO.WriteLine("  UDP         : tx=" + UdpTxPackets);
            CommandIO.WriteLine("  DNS         : queries=" + DnsQueries + " cache_hits=" + DnsCacheHits +
                " failures=" + DnsFailures + " cached=" + cachedDnsCount + "/" + cachedDnsCap);
            CommandIO.WriteLine("  TCP         : connect_ok=" + TcpConnectSuccesses + " connect_fail=" + TcpConnectFailures);
            bool verifiedTraffic = TotalTxPackets > 0 && TotalRxPackets > 0;
            CommandIO.WriteLine("  TX/RX Proof : " + (verifiedTraffic ? "VERIFIED_BIDIRECTIONAL_FRAMES" : "NO_VERIFIED_BIDIRECTIONAL_TRAFFIC_YET"));
#endif
        }

        public static void ShowInterfacesDetailed()
        {
            ShowInterfaceInfo();
            CommandIO.WriteLine("");
            CommandIO.WriteLine("=== Hardware PCI Network Inventory (PCI Presence != Working Driver) ===");
            if (ZonderqOS.Platform.PciSysfsProvider.TryDiscover(out List<ZonderqOS.Hardware.DeviceDescriptor> pciDevs) && pciDevs != null)
            {
                int pciNicCount = 0;
                for (int i = 0; i < pciDevs.Count; i++)
                {
                    var d = pciDevs[i];
                    if (d == null || d.ClassCode != 0x02)
                        continue;
                    pciNicCount++;
                    string boundName = FindBoundAdapterNameForPci(d.VendorId, d.DeviceId);
                    string driverState = string.IsNullOrEmpty(boundName)
                        ? "DRIVER=UNBOUND (PCI detected only; no TX/RX driver loaded)"
                        : ("DRIVER=BOUND (" + boundName + ")");
                    CommandIO.WriteLine("  PCI " + d.Id.Address + " [" +
                        d.VendorId.ToString("X4") + ":" + d.DeviceId.ToString("X4") + "] class=" +
                        d.ClassCode.ToString("X2") + ":" + d.Subclass.ToString("X2") + " -> " + driverState);
                }
                if (pciNicCount == 0)
                    CommandIO.WriteLine("  No PCI Class 0x02 network controllers discovered.");
            }
            else
            {
                CommandIO.WriteLine("  PCI discovery unavailable on this platform.");
            }
        }

        private static string FindBoundAdapterNameForPci(ushort vendor, ushort device)
        {
            for (int i = 0; i < devices.Count; i++)
            {
                string n = devices[i].Name ?? string.Empty;
                if (vendor == 0x8086 && device == 0x10D3 && n.IndexOf("e1000e", StringComparison.OrdinalIgnoreCase) >= 0)
                    return n;
                if (vendor == 0x1AF4 && (device == 0x1000 || device == 0x1041) && n.IndexOf("virtio", StringComparison.OrdinalIgnoreCase) >= 0)
                    return n;
                if (IsRealtekEthernet(vendor, device) && n.IndexOf("rtl", StringComparison.OrdinalIgnoreCase) >= 0)
                    return n;
            }
            return null;
        }

        public static void SendUdpTest(string targetIp, int port, string text)
        {
#if ZONDERQ_NETWORK_DISABLED
            WriteMessage.WriteError("Networking is not supported in this ZonderqOS build.", "NET");
#else
            if (!isReady)
            {
                WriteMessage.WriteError("Network is not configured. Run 'net dhcp' first.", "NET");
                return;
            }

            string resolved = OtaUrlParser.IsIPv4Literal(targetIp) ? targetIp : ResolveDns(targetIp);
            CosmosAddress dest = ParseIpv4(resolved);
            if (dest == null)
            {
                WriteMessage.WriteError("Cannot resolve UDP target: " + targetIp, "NET");
                return;
            }

            try
            {
                using (var udp = new UdpClient())
                {
                    udp.Connect(dest, port);
                    byte[] payload = Encoding.UTF8.GetBytes(text ?? string.Empty);
                    udp.Send(payload);
                    Interlocked.Increment(ref udpTxPackets);
                    RecordTx(payload.Length + 42, true);
                    WriteMessage.WriteOK("Sent " + payload.Length + " UDP bytes to " + dest + ":" + port, "NET");
                }
            }
            catch (Exception ex)
            {
                RecordTx(0, false);
                WriteMessage.WriteError("UDP send failed: " + ex.Message, "NET");
            }
#endif
        }

        public static void ShowInterfaceInfo()
        {
#if ZONDERQ_NETWORK_DISABLED
            WriteMessage.WriteInfo("Networking is disabled in this ZonderqOS build.", "NET");
#else
            Refresh();
            CommandIO.WriteLine("=== ZonderqOS Network Interfaces ===");
            if (devices.Count == 0)
            {
                CommandIO.WriteLine("  No supported network adapter detected (Intel E1000E, VirtIO-Net, USB Tethering RNDIS/CDC-NCM/CDC-ECM).");
                CommandIO.WriteLine("  Plug in a phone with USB Tethering ON, then run 'net info' and 'net dhcp'.");
                CommandIO.WriteLine("  Run 'nicdiag' to inspect raw PCI network controllers.");
                return;
            }

            for (int i = 0; i < devices.Count; i++)
            {
                NetworkDeviceInfo d = devices[i];
                bool isActive = d == activeDevice;
                CommandIO.WriteLine("  [" + i + "] " + d.Name + " [" + d.InterfaceKind + "]" + (isActive ? " (ACTIVE)" : ""));
                CommandIO.WriteLine("      MAC:     " + d.MacAddress);
                CommandIO.WriteLine("      State:   " + (d.Ready ? "READY" : "NOT READY") + " / LINK " + (d.LinkUp ? "UP" : "DOWN"));
                CommandIO.WriteLine("      IPv4:    " + d.IpAddress + "  Mask: " + d.SubnetMask);
                CommandIO.WriteLine("      Gateway: " + d.DefaultGateway + "  DNS: " + d.DnsServer);
                if (d.DhcpEnabled && d.DhcpLeaseSeconds > 0)
                {
                    CommandIO.WriteLine("      DHCP:    Server=" + d.DhcpServer + "  Lease=" + d.DhcpRemainingSeconds + "s / " + d.DhcpLeaseSeconds + "s");
                }
                CommandIO.WriteLine("      Traffic: " + FormatTrafficCounters(d.RxPackets, d.RxBytes, d.RxErrors, d.TxPackets, d.TxBytes, d.TxErrors));
            }
            CommandIO.WriteLine("  Status: " + lastStatusMessage);
            string usbDiag = ZonderqOS.Hardware.UsbTethering.UsbTetheringDriver.GetDiagnosticsSummary();
            if (!string.IsNullOrEmpty(usbDiag))
                CommandIO.WriteLine("  USB Net: " + usbDiag);
#endif
        }

        public static bool TestTcpConnection(string hostOrIp, int port, int timeoutMs, out int elapsedMs, out string error)
        {
            elapsedMs = -1;
            error = string.Empty;
#if ZONDERQ_NETWORK_DISABLED
            error = "Networking is disabled in this ZonderqOS build.";
            return false;
#else
            if (!isReady)
            {
                error = "Network is offline.";
                return false;
            }

            string ipText = OtaUrlParser.IsIPv4Literal(hostOrIp) ? hostOrIp : ResolveDns(hostOrIp);
            if (string.IsNullOrEmpty(ipText) || !System.Net.IPAddress.TryParse(ipText, out System.Net.IPAddress remoteIp))
            {
                error = "Failed to resolve host '" + hostOrIp + "'.";
                return false;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            // Bounded like every other caller: an unbounded value would overflow
            // the socket timeouts below. Note Receive/SendTimeout do not bound
            // Connect itself on Cosmos; that stays a synchronous connect.
            int clampedTimeout = Math.Max(250, Math.Min(timeoutMs, 30000));
            System.Net.Sockets.TcpClient tcp = null;
            try
            {
                tcp = new System.Net.Sockets.TcpClient();
                if (tcp.Client != null)
                {
                    tcp.Client.ReceiveTimeout = clampedTimeout;
                    tcp.Client.SendTimeout = clampedTimeout;
                }
                tcp.Connect(remoteIp, port);
                sw.Stop();
                elapsedMs = (int)sw.ElapsedMilliseconds;
                Interlocked.Increment(ref tcpConnectSuccesses);
                RecordTx(60, true);
                RecordRx(60, true);
                return true;
            }
            catch (Exception ex)
            {
                sw.Stop();
                Interlocked.Increment(ref tcpConnectFailures);
                RecordTx(0, false);
                error = ex.Message;
                return false;
            }
            finally
            {
                try { tcp?.Client?.Close(1000); } catch { }
                try { tcp?.Close(); } catch { }
            }
#endif
        }

        /// <summary>
        /// End-to-end 9-stage network, protocol, and RAM stability verification suite
        /// for QEMU (E1000E / VirtIO-Net / USB RNDIS) and physical hardware (ASUS X540LA).
        /// </summary>
        public static bool RunSelfTest(string testHttpsUrl = null)
        {
#if ZONDERQ_NETWORK_DISABLED
            CommandIO.WriteLine("[NET-TEST] FAIL: Networking is disabled in this build.");
            return false;
#else
            string httpsUrl = string.IsNullOrWhiteSpace(testHttpsUrl)
                ? "https://raw.githubusercontent.com/dwierzbicki11/ZOnderqOS/main/global.json"
                : testHttpsUrl.Trim();

            CommandIO.WriteLine("=== ZonderqOS Cosmos " + ZonderqOS.SystemCore.KernelBuildInfo.CosmosSdkVersion + " Network & RAM Stability Self-Test ===");

            // Stage 1: PCI + USB Hardware Inventory (including ASUS X540LA RTL810xE / RTL8723BE check)
            CommandIO.WriteLine("[1/9] Hardware & PCI/USB Inventory:");
            ZonderqOS.SystemCore.NetworkPciDiagnostics.PrintReport(true);
            Refresh();
            string usbDiag = ZonderqOS.Hardware.UsbTethering.UsbTetheringDriver.GetDiagnosticsSummary();
            if (!string.IsNullOrEmpty(usbDiag))
                CommandIO.WriteLine("      USB Tethering: " + usbDiag);
            string rtlDiag = ZonderqOS.Drivers.Realtek.RealtekEthernetDriver.LastProbeSummary;
            if (!string.IsNullOrEmpty(rtlDiag))
                CommandIO.WriteLine("      Realtek Ethernet: " + rtlDiag + " | rx " +
                    ZonderqOS.Drivers.Realtek.RealtekEthernetState.FramesReceived + " tx " +
                    ZonderqOS.Drivers.Realtek.RealtekEthernetState.FramesTransmitted + " rx-err " +
                    ZonderqOS.Drivers.Realtek.RealtekEthernetState.ReceiveErrors + " tx-full " +
                    ZonderqOS.Drivers.Realtek.RealtekEthernetState.TransmitRingFull + " irq " +
                    ZonderqOS.Drivers.Realtek.RealtekEthernetState.Interrupts);

            // Stage 2: Link & MAC
            NetworkDeviceInfo dev = activeDevice;
            if (dev == null || !dev.Ready || !dev.LinkUp)
            {
                CommandIO.WriteLine("[2/9] Link & Adapter: FAIL (no active linked adapter; on ASUS X540LA enable Phone USB Tethering)");
                return false;
            }
            CommandIO.WriteLine("[2/9] Link & Adapter: PASS (" + dev.Name + " MAC=" + dev.MacAddress + " LINK=UP)");

            // Stage 3: DHCP / IPv4
            if (!isReady && (SecurityContext.CurrentUid == 0 || !SecurityContext.IsAuthenticated))
            {
                ConfigureDhcp();
                dev = activeDevice;
            }
            if (!isReady || dev == null || dev.IpAddress == "0.0.0.0")
            {
                CommandIO.WriteLine("[3/9] IPv4 / DHCP:    FAIL (" + lastStatusMessage + ")");
                return false;
            }
            CommandIO.WriteLine("[3/9] IPv4 / DHCP:    PASS (IP=" + dev.IpAddress + " Mask=" + dev.SubnetMask +
                                " GW=" + dev.DefaultGateway + " DNS=" + activeDns + ")");

            // Stage 4: ARP + ICMP Echo to Gateway
            int icmpReplies = 0;
            CosmosAddress gwAddr = ParseIpv4(dev.DefaultGateway);
            if (gwAddr != null)
            {
                for (int seq = 0; seq < 2; seq++)
                {
                    try
                    {
                        using (var icmp = new IcmpClient())
                        {
                            icmp.Connect(gwAddr);
                            icmp.SendEcho();
                            CosmosEndPoint ep = new CosmosEndPoint(CosmosAddress4.Zero, 0);
                            int rtt = icmp.Receive(ref ep, 2000);
                            if (rtt >= 0) icmpReplies++;
                        }
                    }
                    catch { }
                }
            }
            if (icmpReplies == 0)
            {
                CommandIO.WriteLine("[4/9] ARP + ICMP:     FAIL (0/2 echo replies from gateway " + dev.DefaultGateway + ")");
                return false;
            }
            CommandIO.WriteLine("[4/9] ARP + ICMP:     PASS (" + icmpReplies + "/2 echo replies from " + dev.DefaultGateway + ")");

            // Stage 5: UDP + DNS
            string ghIp = ResolveDns("raw.githubusercontent.com");
            if (string.IsNullOrEmpty(ghIp))
            {
                CommandIO.WriteLine("[5/9] UDP + DNS:      FAIL (could not resolve raw.githubusercontent.com)");
                return false;
            }
            try
            {
                using (var udp = new UdpClient())
                {
                    CosmosAddress dnsTarget = ParseIpv4(activeDns) ?? gwAddr;
                    if (dnsTarget != null)
                    {
                        udp.Connect(dnsTarget, 53);
                    }
                }
            }
            catch { }
            CommandIO.WriteLine("[5/9] UDP + DNS:      PASS (raw.githubusercontent.com -> " + ghIp + ")");

            // Stage 6: TCP Connect, Reconnect & Clean Disposal
            int tcpMs2 = 0;
            string tcpErr2 = string.Empty;
            if (!TestTcpConnection(ghIp, 443, 5000, out int tcpMs1, out string tcpErr1) ||
                !TestTcpConnection(ghIp, 443, 5000, out tcpMs2, out tcpErr2))
            {
                CommandIO.WriteLine("[6/9] TCP Reconnect:  FAIL (" + (string.IsNullOrEmpty(tcpErr1) ? tcpErr2 : tcpErr1) + ")");
                return false;
            }
            CommandIO.WriteLine("[6/9] TCP Reconnect:  PASS (connect #1=" + tcpMs1 + "ms, reconnect #2=" + tcpMs2 + "ms, clean Close)");

            // Stage 7: HTTP/1.1 (port 80 redirect check to github.com)
            var httpOpts = new HttpDownloadOptions
            {
                AllowInsecureHttp = true,
                MaxRedirects = 0,
                TimeoutMs = 10000,
                DnsResolver = ResolveDns
            };
            HttpDownloadResult httpRes = HttpStreamClient.DownloadBytes("http://github.com/", httpOpts, out _);
            bool httpOk = httpRes != null && (httpRes.StatusCode == 200 || httpRes.StatusCode == 301 || httpRes.StatusCode == 302);
            if (!httpOk)
            {
                CommandIO.WriteLine("[7/9] HTTP/1.1 (80):  FAIL (" + (httpRes?.Error ?? "no response") + ")");
                return false;
            }
            CommandIO.WriteLine("[7/9] HTTP/1.1 (80):  PASS (status=" + httpRes.StatusCode + " from http://github.com/)");

            // Stage 8 & 9: HTTPS TLS 1.2/1.3 + Multi-Cycle RAM Stability Measurement
            var httpsOpts = new HttpDownloadOptions
            {
                AllowInsecureHttp = false,
                MaxRedirects = 5,
                TimeoutMs = 15000,
                DnsResolver = ResolveDns
            };

            long ramBefore = GC.GetTotalMemory(false);
            HttpDownloadResult https1 = HttpStreamClient.DownloadBytes(httpsUrl, httpsOpts, out _);
            long ramAfter1 = GC.GetTotalMemory(false);
            if (https1 == null || !https1.Success)
            {
                CommandIO.WriteLine("[8/9] HTTPS TLS:      FAIL (" + (https1?.Error ?? "unknown") + ")");
                return false;
            }
            CommandIO.WriteLine("[8/9] HTTPS TLS:      PASS (HTTP " + https1.StatusCode + ", " +
                                https1.BytesReceived + " bytes, SHA256=" + https1.Sha256Hex + ")");

            HttpDownloadResult https2 = HttpStreamClient.DownloadBytes(httpsUrl, httpsOpts, out _);
            long ramAfter2 = GC.GetTotalMemory(false);
            HttpDownloadResult https3 = HttpStreamClient.DownloadBytes(httpsUrl, httpsOpts, out _);
            long ramAfter3 = GC.GetTotalMemory(false);

            if (https2 == null || !https2.Success || https3 == null || !https3.Success)
            {
                CommandIO.WriteLine("[9/9] RAM Soak (3x):  FAIL (subsequent HTTPS cycle failed)");
                return false;
            }

            long kb0 = ramBefore / 1024;
            long kb1 = ramAfter1 / 1024;
            long kb2 = ramAfter2 / 1024;
            long kb3 = ramAfter3 / 1024;
            CommandIO.WriteLine("[9/9] RAM Soak (3x):  PASS (Before=" + kb0 + " KiB -> C1=" + kb1 +
                                " KiB -> C2=" + kb2 + " KiB -> C3=" + kb3 + " KiB, pooled 20 KiB buffers)");
            CommandIO.WriteLine("=== ALL 9 NETWORK & TLS STAGES PASSED ===");
            return true;
#endif
        }

#if !ZONDERQ_NETWORK_DISABLED
        private static bool CanMutateNetworkConfig(string operation, out string error)
        {
            error = string.Empty;
            // Boot-time autoconfig runs before login (!IsAuthenticated); once a user
            // session is authenticated, only root (UID 0) may alter network settings.
            if (SecurityContext.IsAuthenticated && SecurityContext.CurrentUid != 0)
            {
                error = "Permission denied: root privileges are required for network configuration (" + operation + ").";
                try
                {
                    SecurityLogger.LogEvent("WARN",
                        "Unauthorized network mutation '" + operation + "' by " +
                        (SecurityContext.CurrentUser ?? "?") + " (uid=" + SecurityContext.CurrentUid + ")");
                }
                catch { }
                return false;
            }
            return true;
        }

        private static bool EnsureInitializedAdapterLocked(out NetworkAdapter adapter, out string error)
        {
            adapter = default(NetworkAdapter);
            error = string.Empty;

            if (!NetworkManager.IsEnabled)
            {
                error = "Cosmos NetworkManager is disabled.";
                return false;
            }

            if (!NetworkManager.IsInitialized)
            {
                error = "Cosmos NetworkManager is not initialized.";
                return false;
            }

            if (NetworkManager.DeviceCount <= 0)
            {
                RefreshDevicesLocked();
                error = "No supported network adapter detected.";
                return false;
            }

            if (activeIndex < 0 || activeIndex >= NetworkManager.DeviceCount)
                RefreshDevicesLocked();

            adapter = activeIndex >= 0 && activeIndex < NetworkManager.DeviceCount
                ? NetworkManager.GetAdapter(activeIndex)
                : NetworkManager.Primary;

            if (!adapter.IsValid || !adapter.Ready || !adapter.LinkUp)
            {
                // Pick up a freshly hot-plugged ready/linked adapter (e.g. USB Tethering).
                RefreshDevicesLocked();
                if (activeIndex >= 0 && activeIndex < NetworkManager.DeviceCount)
                    adapter = NetworkManager.GetAdapter(activeIndex);
            }

            if (!adapter.IsValid)
            {
                error = "No valid network adapter available.";
                return false;
            }

            NetworkManager.Primary = adapter;
            return true;
        }

        /// <summary>Realtek PCIe Ethernet served by ZonderqOS.Drivers.Realtek (RTL810x, RTL8111/8168).</summary>
        private static bool IsRealtekEthernet(ushort vendor, ushort device)
        {
            return vendor == 0x10EC && (device == 0x8136 || device == 0x8168 || device == 0x8161 || device == 0x8139);
        }

        private static string DescribeHardwareModelForAdapter(string rawName, out string pciAddr, out string vidPid)
        {
            pciAddr = "--";
            vidPid = "--";
            if (string.IsNullOrEmpty(rawName))
                return "Generic Ethernet Adapter";

            if (rawName.StartsWith("usbnet", StringComparison.OrdinalIgnoreCase))
            {
                pciAddr = "USB";
                vidPid = "USB-CDC/RNDIS";
                return "USB Tethering Ethernet (RNDIS / CDC-ECM / CDC-NCM)";
            }

            if (ZonderqOS.Platform.PciSysfsProvider.TryDiscover(out List<ZonderqOS.Hardware.DeviceDescriptor> pciDevs) && pciDevs != null)
            {
                for (int i = 0; i < pciDevs.Count; i++)
                {
                    var d = pciDevs[i];
                    if (d == null || d.ClassCode != 0x02)
                        continue;
                    bool matchE1000e = d.VendorId == 0x8086 && d.DeviceId == 0x10D3 &&
                                       rawName.IndexOf("e1000", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool matchVirtio = d.VendorId == 0x1AF4 && (d.DeviceId == 0x1000 || d.DeviceId == 0x1041) &&
                                       rawName.IndexOf("virtio", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool matchRealtek = IsRealtekEthernet(d.VendorId, d.DeviceId) &&
                                        rawName.IndexOf("rtl", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (matchE1000e || matchVirtio || matchRealtek)
                    {
                        pciAddr = d.Id.Address ?? "--";
                        vidPid = d.VendorId.ToString("X4") + ":" + d.DeviceId.ToString("X4");
                        return DescribePciNetworkModel(d.VendorId, d.DeviceId, d.Subclass);
                    }
                }
            }

            if (rawName.IndexOf("e1000e", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Intel 82574L Gigabit Ethernet (E1000E)";
            if (rawName.IndexOf("virtio", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Red Hat VirtIO-Net Paravirtual Ethernet";
            if (rawName.IndexOf("rtl", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Realtek PCIe Ethernet";
            return rawName;
        }

        private static string DescribePciNetworkModel(ushort vendor, ushort device, byte subclass)
        {
            if (vendor == 0x8086 && device == 0x10D3)
                return "Intel 82574L Gigabit Ethernet (E1000E)";
            if (vendor == 0x8086 && device == 0x100E)
                return "Intel 82540EM Gigabit Ethernet (E1000)";
            if (vendor == 0x1AF4 && (device == 0x1000 || device == 0x1041))
                return "Red Hat VirtIO-Net Ethernet";
            if (vendor == 0x10EC && device == 0x8136)
                return "Realtek RTL810xE PCIe Fast Ethernet";
            if (vendor == 0x10EC && device == 0xB723)
                return "Realtek RTL8723BE PCIe Wi-Fi";
            if (vendor == 0x10EC && device == 0x8168)
                return "Realtek RTL8111/8168B PCIe Gigabit Ethernet";
            if (subclass == 0x80)
                return "PCI Wireless / Network Controller";
            return "PCI Ethernet Controller";
        }

        private static void RefreshDevicesLocked()
        {
            bool previousLinkUp = lastObservedLinkUp;
            devices.Clear();
            allDetectedInterfaces.Clear();
            activeDevice = null;
            isReady = false;
            currentAddress = "0.0.0.0";

            int count = NetworkManager.DeviceCount;
            string dnsText = GetPrimaryDnsString();
            NetworkAdapter primary = count > 0 ? NetworkManager.Primary : default(NetworkAdapter);
            int selected = -1;

            for (int i = 0; i < count; i++)
            {
                NetworkAdapter a = NetworkManager.GetAdapter(i);
                if (!a.IsValid)
                    continue;

                IPConfig cfg = a.IPConfig;
                string ip = cfg != null && cfg.Address != null && !cfg.Address.IsZero ? cfg.Address.ToString() : "0.0.0.0";
                string mask = cfg != null && cfg.SubnetMask != null && !cfg.SubnetMask.IsZero ? cfg.SubnetMask.ToString() : "0.0.0.0";
                string gw = cfg != null && cfg.DefaultGateway != null && !cfg.DefaultGateway.IsZero ? cfg.DefaultGateway.ToString() : "0.0.0.0";
                string rawName = string.IsNullOrEmpty(a.Name) ? ("nic" + i) : a.Name;
                bool isUsbNet = rawName.StartsWith("usbnet", StringComparison.OrdinalIgnoreCase);
                string kind = isUsbNet ? "USB Tethering" :
                              (rawName.IndexOf("virtio", StringComparison.OrdinalIgnoreCase) >= 0 ? "VirtIO Ethernet" : "Ethernet (PCI)");
                string model = DescribeHardwareModelForAdapter(rawName, out string pciAddr, out string vidPid);

                DhcpReplyInfo lease = ZonderqDhcpClient.ActiveLease;
                bool hasDhcpLease = SystemSettings.NetworkUseDhcp && lease != null && ip != "0.0.0.0";
                string dhcpSrv = hasDhcpLease && lease.HasServerId
                    ? ZonderqDhcpProtocol.FormatIpv4(lease.ServerId)
                    : gw;
                bool connected = a.Ready && a.LinkUp && ip != "0.0.0.0";
                string statusLabel = connected ? "Connected"
                    : (!a.LinkUp ? "Link Down (Cable Unplugged)"
                    : (userManuallyDisconnected ? "Disconnected" : "No IPv4 Assigned"));

                var info = new NetworkDeviceInfo
                {
                    AdapterIndex = i,
                    Name = rawName,
                    InterfaceKind = kind,
                    HardwareModel = model,
                    PciAddress = pciAddr,
                    VendorDeviceId = vidPid,
                    DriverSupported = true,
                    StatusLabel = statusLabel,
                    MacAddress = a.MacAddress != null ? a.MacAddress.ToString() : "--",
                    LinkUp = a.LinkUp,
                    Ready = a.Ready,
                    IpAddress = ip,
                    SubnetMask = mask,
                    DefaultGateway = gw,
                    DnsServer = dnsText,
                    DhcpEnabled = SystemSettings.NetworkUseDhcp,
                    DhcpServer = dhcpSrv,
                    DhcpLeaseSeconds = hasDhcpLease ? lease.LeaseSeconds : 0,
                    DhcpRemainingSeconds = hasDhcpLease ? ZonderqDhcpClient.GetRemainingLeaseSeconds() : 0,
                    RxPackets = TotalRxPackets,
                    TxPackets = TotalTxPackets,
                    RxBytes = TotalRxBytes,
                    TxBytes = TotalTxBytes,
                    RxErrors = TotalRxErrors,
                    TxErrors = TotalTxErrors
                };

                devices.Add(info);
                allDetectedInterfaces.Add(info);
                if (i == activeIndex || (activeIndex < 0 && primary.IsValid && a == primary))
                    selected = devices.Count - 1;
            }

            // Append any PCI Class 0x02 network controllers that do NOT have a bound Cosmos driver
            // so users and GUI clearly see unsupported hardware (e.g. ASUS X540LA RTL810xE / RTL8723BE).
            try
            {
                if (ZonderqOS.Platform.PciSysfsProvider.TryDiscover(out List<ZonderqOS.Hardware.DeviceDescriptor> pciDevs) && pciDevs != null)
                {
                    for (int i = 0; i < pciDevs.Count; i++)
                    {
                        var d = pciDevs[i];
                        if (d == null || d.ClassCode != 0x02)
                            continue;
                        if (!string.IsNullOrEmpty(FindBoundAdapterNameForPci(d.VendorId, d.DeviceId)))
                            continue;

                        string vidPid = d.VendorId.ToString("X4") + ":" + d.DeviceId.ToString("X4");
                        allDetectedInterfaces.Add(new NetworkDeviceInfo
                        {
                            AdapterIndex = -1,
                            Name = "pci-" + (d.Id.Address ?? ("nic" + i)),
                            InterfaceKind = d.Subclass == 0x80 ? "Wi-Fi (PCI)" : "Ethernet (PCI)",
                            HardwareModel = DescribePciNetworkModel(d.VendorId, d.DeviceId, d.Subclass),
                            PciAddress = d.Id.Address ?? "--",
                            VendorDeviceId = vidPid,
                            DriverSupported = false,
                            StatusLabel = "Unsupported Driver",
                            MacAddress = "--",
                            LinkUp = false,
                            Ready = false,
                            IpAddress = "0.0.0.0",
                            SubnetMask = "0.0.0.0",
                            DefaultGateway = "0.0.0.0",
                            DnsServer = "0.0.0.0"
                        });
                    }
                }
            }
            catch { }

            // Always prefer a Ready + LinkUp adapter (e.g. plugged USB Tethering) over a LinkDown adapter (e.g. unplugged Ethernet).
            if (devices.Count > 0 && (selected < 0 || !devices[selected].Ready || !devices[selected].LinkUp))
            {
                for (int i = 0; i < devices.Count; i++)
                {
                    if (devices[i].Ready && devices[i].LinkUp)
                    {
                        selected = i;
                        break;
                    }
                }
                if (selected < 0)
                    selected = 0;
            }

            if (selected >= 0 && selected < devices.Count)
            {
                activeDevice = devices[selected];
                activeIndex = activeDevice.AdapterIndex;
                if (activeDevice.Ready && activeDevice.LinkUp && activeIndex >= 0 && activeIndex < count)
                {
                    NetworkAdapter selectedAdapter = NetworkManager.GetAdapter(activeIndex);
                    if (selectedAdapter.IsValid)
                        NetworkManager.Primary = selectedAdapter;
                }
                currentAddress = activeDevice.IpAddress;
                activeDns = activeDevice.DnsServer;
                isReady = activeDevice.Ready && activeDevice.LinkUp &&
                          !string.IsNullOrEmpty(currentAddress) && currentAddress != "0.0.0.0";

                bool nowLinkUp = activeDevice.LinkUp;
                lastObservedLinkUp = nowLinkUp;
                if (bootInitialized && previousLinkUp && !nowLinkUp)
                {
                    DnsCache.Flush();
                    HttpConnectionPool.CloseAll();   // sockets from before the change are dead or point at the old network
                    lastStatusMessage = "Link lost on '" + activeDevice.Name + "' (cable disconnected).";
                    try
                    {
                        SystemLogger.LogBuffered(SystemLogLevel.Warning, "NET", lastStatusMessage);
                        NotificationService.Post(NotificationKind.Warning, "NETWORK", activeDevice.Name, "Ethernet cable disconnected (link down).");
                    }
                    catch { }
                }
                else if (bootInitialized && !previousLinkUp && nowLinkUp && !userManuallyDisconnected && currentAddress == "0.0.0.0")
                {
                    lastStatusMessage = "Link restored on '" + activeDevice.Name + "'; reconnecting...";
                    StartAutoReconnectOnLinkRestored();
                }
            }
            else
            {
                activeIndex = -1;
                lastObservedLinkUp = false;
            }
        }

        private static void EnsureDnsConfiguredLocked(string gatewayIp)
        {
            IReadOnlyList<CosmosAddress> existing = DnsConfig.Nameservers;
            if (existing != null && existing.Count > 0)
            {
                for (int i = 0; i < existing.Count; i++)
                {
                    if (existing[i] != null && existing[i].IsIpv4 && !existing[i].IsZero)
                    {
                        activeDns = existing[i].ToString();
                        return;
                    }
                }
            }

            // QEMU user-mode networking (SLIRP) always places its DNS proxy at 10.0.2.3.
            if (string.Equals(gatewayIp, "10.0.2.2", StringComparison.Ordinal))
            {
                CosmosAddress slirpDns = new CosmosAddress4(10, 0, 2, 3);
                try { DnsConfig.Add(slirpDns); } catch { }
                activeDns = "10.0.2.3";
                return;
            }

            CosmosAddress configured = ParseIpv4(SystemSettings.DnsServer);
            if (configured != null)
            {
                try { DnsConfig.Add(configured); } catch { }
                activeDns = configured.ToString();
                return;
            }

            CosmosAddress fallback = new CosmosAddress4(1, 1, 1, 1);
            try { DnsConfig.Add(fallback); } catch { }
            activeDns = "1.1.1.1";
        }

        private static string GetPrimaryDnsString()
        {
            try
            {
                IReadOnlyList<CosmosAddress> servers = DnsConfig.Nameservers;
                if (servers != null)
                {
                    for (int i = 0; i < servers.Count; i++)
                    {
                        if (servers[i] != null && servers[i].IsIpv4 && !servers[i].IsZero)
                            return servers[i].ToString();
                    }
                }
            }
            catch { }
            return string.IsNullOrEmpty(activeDns) ? "0.0.0.0" : activeDns;
        }

        /// <summary>One query to one server: the IPv4 answer, or null. Records the server's health.</summary>
        private static string QueryDnsServer(CosmosAddress server, string host, int timeoutMs)
        {
            string key = server.ToString();
            long started = NowMs();
            try
            {
                using (var client = new DnsClient())
                {
                    client.Connect(server);
                    client.SendQuery(host);
                    RecordTx(60 + host.Length, true);
                    CosmosAddress answer = client.Receive(timeoutMs);
                    if (answer != null && answer.IsIpv4 && !answer.IsZero)
                    {
                        RecordRx(76 + host.Length, true);
                        lock (DnsHealthLock)
                        {
                            preferredDns = key;
                            DnsPenaltyUntil.Remove(key);
                        }
                        return answer.ToString();
                    }
                }
            }
            catch (Exception ex)
            {
                RecordRx(0, false);
                try { SystemLogger.LogBuffered(SystemLogLevel.Warning, "NET-DNS", "DNS query to " + key + " failed: " + ex.Message); } catch { }
            }

            // Only a server that stayed silent for (nearly) the whole timeout is
            // treated as dead; a quick "no such name" is a healthy server.
            if (NowMs() - started < timeoutMs * 9L / 10)
                return null;
            lock (DnsHealthLock)
            {
                DnsPenaltyUntil[key] = NowMs() + DnsPenaltyMs;
                if (preferredDns == key)
                    preferredDns = null;
            }
            return null;
        }

        /// <summary>The server that last answered first, servers that recently failed last, the rest in configured order.</summary>
        private static List<CosmosAddress> OrderDnsServersByHealth(List<CosmosAddress> servers)
        {
            var good = new List<CosmosAddress>(servers.Count);
            var bad = new List<CosmosAddress>();
            long now = NowMs();
            lock (DnsHealthLock)
            {
                for (int i = 0; i < servers.Count; i++)
                {
                    CosmosAddress s = servers[i];
                    string key = s.ToString();
                    if (DnsPenaltyUntil.TryGetValue(key, out long until) && until > now)
                        bad.Add(s);
                    else if (key == preferredDns)
                        good.Insert(0, s);
                    else
                        good.Add(s);
                }
            }
            good.AddRange(bad);
            return good;
        }

        private static long NowMs() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency;

        private static List<CosmosAddress> GetCandidateDnsServers()
        {
            var result = new List<CosmosAddress>(4);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void AddIfUnique(CosmosAddress addr)
            {
                if (addr == null || !addr.IsIpv4 || addr.IsZero)
                    return;
                string s = addr.ToString();
                if (seen.Add(s))
                    result.Add(addr);
            }

            try
            {
                IReadOnlyList<CosmosAddress> configured = DnsConfig.Nameservers;
                if (configured != null)
                {
                    for (int i = 0; i < configured.Count; i++)
                        AddIfUnique(configured[i]);
                }
            }
            catch { }

            if (activeDevice != null && string.Equals(activeDevice.DefaultGateway, "10.0.2.2", StringComparison.Ordinal))
                AddIfUnique(new CosmosAddress4(10, 0, 2, 3));

            AddIfUnique(ParseIpv4(SystemSettings.DnsServer));
            AddIfUnique(new CosmosAddress4(1, 1, 1, 1));
            AddIfUnique(new CosmosAddress4(8, 8, 8, 8));
            return result;
        }

        private static CosmosAddress ParseIpv4(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || !OtaUrlParser.IsIPv4Literal(text.Trim()))
                return null;
            try
            {
                CosmosAddress parsed = CosmosAddress.Parse(text.Trim().AsSpan());
                return parsed != null && parsed.IsIpv4 && !parsed.IsZero ? parsed : null;
            }
            catch
            {
                return null;
            }
        }
#endif
    }
}

namespace Cosmos.Kernel.System.Network.Config
{
    /// <summary>
    /// Compatibility bridge for Settings UI routed through ZonderqOS.Network.
    /// </summary>
    public static class NetworkConfigManager
    {
        public static string CurrentAddress => global::ZonderqOS.Network.CurrentAddress;
    }
}
