#if !ZONDERQ_NETWORK_DISABLED
#pragma warning disable COSMOS0002
using System;
using System.Diagnostics;
using System.Threading;
using Cosmos.Kernel.HAL.Devices.Network;
using Cosmos.Kernel.System.Network;
using Cosmos.Kernel.System.Network.Protocols.Udp;
using CosmosAddress = Cosmos.Kernel.System.Network.Address;
using CosmosAddress4 = Cosmos.Kernel.System.Network.Address4;

namespace ZonderqOS.SystemCore.Networking
{
    /// <summary>
    /// RFC 2131-compliant DHCPv4 client for ZonderqOS over stock Cosmos 3.0.100 NetworkManager.
    /// Fixes real-hardware Android USB Tethering & router timeouts by:
    /// - Sending BOOTP Broadcast flag (0x8000), Option 54 (Server Identifier), Option 61, 300B BOOTP.
    /// - Receiving via BOTH non-blocking UdpClient(68).ReceivePacket(0) AND direct Layer-2 raw frame
    ///   observation from UsbTetheringDriver (capturing even unicast DHCPOFFER/ACK before IPConfig).
    /// - Supporting full Lease Acquisition, T1/T2 Renewal (BuildRenewRequestEthernetFrame), and
    ///   Release (BuildReleaseEthernetFrame, MsgType=7).
    /// - Waiting with Thread.Sleep(25) (0% CPU) instead of TimerManager busy-halts.
    /// </summary>
    public static class ZonderqDhcpClient
    {
        private static readonly object SessionLock = new object();
        private static volatile bool sessionActive;
        private static uint activeXid;
        private static byte[] activeMac;
        private static DhcpReplyInfo pendingOffer;
        private static DhcpReplyInfo pendingAck;
        private static bool receivedNak;
        private static uint nextXid = 0x5A510001U;
        private static DhcpReplyInfo currentLease;
        private static long leaseAcquiredTimestamp;
        private static readonly byte[] ReusableTxFrame = new byte[ZonderqDhcpProtocol.FullEthernetFrameSize];

        private static long discoverSentCount;
        private static long offerReceivedCount;
        private static long requestSentCount;
        private static long ackReceivedCount;
        private static long nakReceivedCount;
        private static long renewCount;
        private static long releaseCount;
        private static long timeoutCount;

        public static long DiscoverSentCount => Interlocked.Read(ref discoverSentCount);
        public static long OfferReceivedCount => Interlocked.Read(ref offerReceivedCount);
        public static long RequestSentCount => Interlocked.Read(ref requestSentCount);
        public static long AckReceivedCount => Interlocked.Read(ref ackReceivedCount);
        public static long NakReceivedCount => Interlocked.Read(ref nakReceivedCount);
        public static long RenewCount => Interlocked.Read(ref renewCount);
        public static long ReleaseCount => Interlocked.Read(ref releaseCount);
        public static long TimeoutCount => Interlocked.Read(ref timeoutCount);

        public static void ClearActiveLeaseOnDisconnect()
        {
            lock (SessionLock)
            {
                currentLease = null;
                leaseAcquiredTimestamp = 0;
            }
        }

        public static DhcpReplyInfo ActiveLease
        {
            get { lock (SessionLock) { return currentLease; } }
        }

        public static uint GetRemainingLeaseSeconds()
        {
            lock (SessionLock)
            {
                if (currentLease == null || currentLease.LeaseSeconds == 0 || leaseAcquiredTimestamp <= 0)
                    return 0;

                long freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000;
                long elapsedSec = Math.Max(0L, (Stopwatch.GetTimestamp() - leaseAcquiredTimestamp) / freq);
                if (elapsedSec >= currentLease.LeaseSeconds)
                    return 0;
                return (uint)(currentLease.LeaseSeconds - elapsedSec);
            }
        }

        /// <summary>
        /// Zero-allocation fast-path raw Ethernet frame tap called by UsbTetheringDriver.
        /// Captures DHCP replies (both broadcast and unicast) directly at Layer 2 during an active handshake.
        /// </summary>
        public static void ObserveRawEthernetFrame(ReadOnlySpan<byte> ethFrame)
        {
            if (!sessionActive)
                return;

            byte[] mac = activeMac;
            uint xid = activeXid;
            if (mac == null || mac.Length < 6)
                return;

            if (!ZonderqDhcpProtocol.TryParseReplyEthernetFrame(ethFrame, mac, xid, out DhcpReplyInfo reply) || reply == null)
                return;

            RecordReply(reply);
        }

        public static bool TryAcquireLease(NetworkAdapter adapter, out DhcpReplyInfo lease, out string error)
        {
            lease = null;
            error = string.Empty;

            if (!adapter.IsValid || !adapter.Ready || !adapter.LinkUp)
            {
                error = "Adapter link is down or not ready.";
                return false;
            }

            byte[] macBytes = ExtractMacBytes(adapter.MacAddress);
            if (macBytes == null)
            {
                error = "Adapter reported invalid MAC address.";
                return false;
            }

            // Ensure Cosmos NetworkStack.HandlePacket is attached for PCI NICs (E1000E / VirtIO-Net).
            // USB Tethering adapters already deliver raw Layer-2 frames directly via ObserveRawEthernetFrame.
            NetworkManager.Primary = adapter;
            bool isUsbNet = !string.IsNullOrEmpty(adapter.Name) &&
                            adapter.Name.StartsWith("usbnet", StringComparison.OrdinalIgnoreCase);
            if (!isUsbNet && adapter.IPConfig == null)
            {
                try { IPConfig.Enable(adapter, CosmosAddress4.Zero, CosmosAddress4.Zero, CosmosAddress4.Zero); }
                catch { }
            }

            uint xid = nextXid++;
            if (xid == 0) xid = 0x5A510001U;

            byte[] txFrame = ReusableTxFrame;
            Array.Clear(txFrame, 0, txFrame.Length);
            UdpClient udpListener = null;

            lock (SessionLock)
            {
                activeXid = xid;
                activeMac = macBytes;
                pendingOffer = null;
                pendingAck = null;
                receivedNak = false;
                sessionActive = true;
            }

            try
            {
                try { udpListener = new UdpClient(ZonderqDhcpProtocol.DhcpClientPort); }
                catch { udpListener = null; }

                // Phase 1: DISCOVER -> OFFER (up to 3 attempts, 2.5s window each)
                DhcpReplyInfo offer = null;
                for (int attempt = 0; attempt < 3 && offer == null; attempt++)
                {
                    if (!adapter.LinkUp)
                    {
                        error = "Adapter link dropped during DHCP discovery.";
                        return false;
                    }

                    int len = ZonderqDhcpProtocol.BuildDiscoverEthernetFrame(
                        macBytes, xid, (ushort)(attempt * 2), txFrame);
                    bool sent = len > 0 && NetworkManager.Send(txFrame, len);
                    ZonderqOS.Network.RecordTx(len > 0 ? len : 0, sent);
                    if (!sent)
                    {
                        error = "Failed to transmit DHCP DISCOVER frame on '" + adapter.Name + "'.";
                        return false;
                    }
                    Interlocked.Increment(ref discoverSentCount);

                    offer = WaitForReply(udpListener, macBytes, xid, wantOffer: true, timeoutMs: 2500);
                }

                if (offer == null || ZonderqDhcpProtocol.IsZeroIpv4(offer.OfferedIp))
                {
                    Interlocked.Increment(ref timeoutCount);
                    error = "DHCP timed out waiting for DHCPOFFER (3 attempts, broadcast flag set).";
                    return false;
                }

                // Phase 2: REQUEST (with Option 54 Server Identifier) -> ACK (up to 2 attempts, 2.5s each)
                DhcpReplyInfo ack = null;
                for (int attempt = 0; attempt < 2 && ack == null; attempt++)
                {
                    if (!adapter.LinkUp)
                    {
                        error = "Adapter link dropped during DHCP request.";
                        return false;
                    }

                    int len = ZonderqDhcpProtocol.BuildRequestEthernetFrame(
                        macBytes, xid, (ushort)(attempt * 2),
                        offer.OfferedIp, offer.ServerId, txFrame);
                    bool sent = len > 0 && NetworkManager.Send(txFrame, len);
                    ZonderqOS.Network.RecordTx(len > 0 ? len : 0, sent);
                    if (!sent)
                    {
                        error = "Failed to transmit DHCP REQUEST frame on '" + adapter.Name + "'.";
                        return false;
                    }
                    Interlocked.Increment(ref requestSentCount);

                    ack = WaitForReply(udpListener, macBytes, xid, wantOffer: false, timeoutMs: 2500);
                    if (receivedNak)
                    {
                        error = "DHCP server declined request (DHCPNAK).";
                        return false;
                    }
                }

                if (ack == null || ZonderqDhcpProtocol.IsZeroIpv4(ack.OfferedIp))
                {
                    Interlocked.Increment(ref timeoutCount);
                    error = "DHCP timed out waiting for DHCPACK (offer was " +
                            ZonderqDhcpProtocol.FormatIpv4(offer.OfferedIp) + ").";
                    return false;
                }

                // Merge subnet/gateway/DNS from OFFER if server omitted them in ACK.
                if (!ack.HasGateway && offer.HasGateway)
                {
                    Buffer.BlockCopy(offer.Gateway, 0, ack.Gateway, 0, 4);
                    ack.HasGateway = true;
                }
                if (!ack.HasDnsServer && offer.HasDnsServer)
                {
                    Buffer.BlockCopy(offer.DnsServer, 0, ack.DnsServer, 0, 4);
                    ack.HasDnsServer = true;
                }

                var ipAddr = new CosmosAddress4(ack.OfferedIp[0], ack.OfferedIp[1], ack.OfferedIp[2], ack.OfferedIp[3]);
                var maskAddr = new CosmosAddress4(ack.SubnetMask[0], ack.SubnetMask[1], ack.SubnetMask[2], ack.SubnetMask[3]);
                CosmosAddress gwAddr = ack.HasGateway
                    ? new CosmosAddress4(ack.Gateway[0], ack.Gateway[1], ack.Gateway[2], ack.Gateway[3])
                    : CosmosAddress4.Zero;

                if (!IPConfig.Enable(adapter, ipAddr, maskAddr, gwAddr))
                {
                    error = "IPConfig.Enable rejected DHCP lease " + ipAddr + ".";
                    return false;
                }

                if (ack.HasDnsServer)
                {
                    var dnsAddr = new CosmosAddress4(ack.DnsServer[0], ack.DnsServer[1], ack.DnsServer[2], ack.DnsServer[3]);
                    try { DnsConfig.Add(dnsAddr); } catch { }
                }
                else if (ack.HasGateway)
                {
                    // Many phone USB tether hotspots act as DNS forwarder at the gateway IP.
                    try { DnsConfig.Add(gwAddr); } catch { }
                }

                if (ack.LeaseSeconds == 0)
                {
                    ack.LeaseSeconds = 3600;
                    ack.RenewalSeconds = 1800;
                    ack.RebindingSeconds = 3150;
                }

                lock (SessionLock)
                {
                    currentLease = ack;
                    leaseAcquiredTimestamp = Stopwatch.GetTimestamp();
                }

                if (CryptoRandom.HasHardwareRngInstruction(out _))
                {
                    try { CryptoRandom.AddEntropy(ack.OfferedIp); }
                    catch (Exception ex)
                    {
                        try { SystemLogger.LogBuffered(SystemLogLevel.Warning, "NET-DHCP", "Optional CSPRNG entropy mix skipped: " + ex.Message); } catch { }
                    }
                }
                lease = ack;
                return true;
            }
            finally
            {
                try { udpListener?.Close(); } catch { }
                Array.Clear(txFrame, 0, txFrame.Length);
                lock (SessionLock)
                {
                    sessionActive = false;
                    activeMac = null;
                }
            }
        }

        public static bool TryRenewLease(NetworkAdapter adapter, out DhcpReplyInfo lease, out string error)
        {
            lease = null;
            error = string.Empty;

            if (!adapter.IsValid || !adapter.Ready || !adapter.LinkUp)
            {
                error = "Adapter link is down or not ready.";
                return false;
            }

            DhcpReplyInfo existing;
            lock (SessionLock)
            {
                existing = currentLease;
            }

            // If no previous lease exists on this session, perform a full DISCOVER -> REQUEST handshake.
            if (existing == null || ZonderqDhcpProtocol.IsZeroIpv4(existing.OfferedIp))
            {
                return TryAcquireLease(adapter, out lease, out error);
            }

            byte[] macBytes = ExtractMacBytes(adapter.MacAddress);
            if (macBytes == null)
            {
                error = "Adapter reported invalid MAC address.";
                return false;
            }

            NetworkManager.Primary = adapter;
            uint xid = nextXid++;
            if (xid == 0) xid = 0x5A510001U;

            byte[] txFrame = ReusableTxFrame;
            Array.Clear(txFrame, 0, txFrame.Length);
            UdpClient udpListener = null;

            lock (SessionLock)
            {
                activeXid = xid;
                activeMac = macBytes;
                pendingOffer = null;
                pendingAck = null;
                receivedNak = false;
                sessionActive = true;
            }

            try
            {
                try { udpListener = new UdpClient(ZonderqDhcpProtocol.DhcpClientPort); }
                catch { udpListener = null; }

                DhcpReplyInfo ack = null;
                for (int attempt = 0; attempt < 2 && ack == null; attempt++)
                {
                    int len = ZonderqDhcpProtocol.BuildRenewRequestEthernetFrame(
                        macBytes, xid, (ushort)(attempt * 2),
                        existing.OfferedIp, existing.ServerId, txFrame);
                    bool sent = len > 0 && NetworkManager.Send(txFrame, len);
                    ZonderqOS.Network.RecordTx(len > 0 ? len : 0, sent);
                    if (!sent)
                        break;

                    Interlocked.Increment(ref requestSentCount);
                    ack = WaitForReply(udpListener, macBytes, xid, wantOffer: false, timeoutMs: 2000);
                    if (receivedNak)
                        break;
                }

                if (ack != null && !ZonderqDhcpProtocol.IsZeroIpv4(ack.OfferedIp))
                {
                    Interlocked.Increment(ref renewCount);
                    if (!ack.HasGateway && existing.HasGateway)
                    {
                        Buffer.BlockCopy(existing.Gateway, 0, ack.Gateway, 0, 4);
                        ack.HasGateway = true;
                    }
                    if (!ack.HasDnsServer && existing.HasDnsServer)
                    {
                        Buffer.BlockCopy(existing.DnsServer, 0, ack.DnsServer, 0, 4);
                        ack.HasDnsServer = true;
                    }
                    if (ack.LeaseSeconds == 0)
                    {
                        ack.LeaseSeconds = existing.LeaseSeconds > 0 ? existing.LeaseSeconds : 3600;
                        ack.RenewalSeconds = ack.LeaseSeconds / 2;
                        ack.RebindingSeconds = (uint)(((ulong)ack.LeaseSeconds * 7UL) / 8UL);
                    }

                    var ipAddr = new CosmosAddress4(ack.OfferedIp[0], ack.OfferedIp[1], ack.OfferedIp[2], ack.OfferedIp[3]);
                    var maskAddr = new CosmosAddress4(ack.SubnetMask[0], ack.SubnetMask[1], ack.SubnetMask[2], ack.SubnetMask[3]);
                    CosmosAddress gwAddr = ack.HasGateway
                        ? new CosmosAddress4(ack.Gateway[0], ack.Gateway[1], ack.Gateway[2], ack.Gateway[3])
                        : CosmosAddress4.Zero;

                    IPConfig.Enable(adapter, ipAddr, maskAddr, gwAddr);
                    lock (SessionLock)
                    {
                        currentLease = ack;
                        leaseAcquiredTimestamp = Stopwatch.GetTimestamp();
                    }
                    lease = ack;
                    return true;
                }
            }
            finally
            {
                try { udpListener?.Close(); } catch { }
                Array.Clear(txFrame, 0, txFrame.Length);
                lock (SessionLock)
                {
                    sessionActive = false;
                    activeMac = null;
                }
            }

            // RFC 2131 fallback: if direct RENEW timed out or received NAK, re-run full DISCOVER -> REQUEST.
            return TryAcquireLease(adapter, out lease, out error);
        }

        public static bool TryReleaseLease(NetworkAdapter adapter, out string error)
        {
            error = string.Empty;
            if (!adapter.IsValid)
            {
                error = "No valid network adapter selected.";
                return false;
            }

            byte[] macBytes = ExtractMacBytes(adapter.MacAddress);
            DhcpReplyInfo existing;
            lock (SessionLock)
            {
                existing = currentLease;
                currentLease = null;
                leaseAcquiredTimestamp = 0;
            }

            byte[] clientIp = existing != null && !ZonderqDhcpProtocol.IsZeroIpv4(existing.OfferedIp)
                ? existing.OfferedIp
                : null;

            if (clientIp == null && adapter.IPConfig != null && adapter.IPConfig.Address != null && !adapter.IPConfig.Address.IsZero)
            {
                try
                {
                    MaskedAddress parts = adapter.IPConfig.Address.Parts;
                    clientIp = new byte[] { parts[0], parts[1], parts[2], parts[3] };
                }
                catch { }
            }

            if (macBytes != null && clientIp != null && adapter.Ready && adapter.LinkUp)
            {
                uint xid = nextXid++;
                if (xid == 0) xid = 0x5A510001U;
                byte[] txFrame = ReusableTxFrame;
                Array.Clear(txFrame, 0, txFrame.Length);
                byte[] srvId = existing != null ? existing.ServerId : Array.Empty<byte>();
                int len = ZonderqDhcpProtocol.BuildReleaseEthernetFrame(macBytes, xid, clientIp, srvId, txFrame);
                if (len > 0)
                {
                    try
                    {
                        NetworkManager.Primary = adapter;
                        bool sent = NetworkManager.Send(txFrame, len);
                        ZonderqOS.Network.RecordTx(len, sent);
                        if (sent)
                            Interlocked.Increment(ref releaseCount);
                    }
                    catch { }
                    finally
                    {
                        Array.Clear(txFrame, 0, txFrame.Length);
                    }
                }
            }

            try
            {
                IPConfig.Enable(adapter, CosmosAddress4.Zero, CosmosAddress4.Zero, CosmosAddress4.Zero);
            }
            catch { }

            return true;
        }

        private static void DrainUdpPackets(UdpClient udpListener, byte[] mac, uint xid)
        {
            if (udpListener == null)
                return;

            // ReceivePacket(0) is strictly non-blocking (skips TimerManager wait loop -> 0% CPU).
            for (int i = 0; i < 8; i++)
            {
                UdpPacket packet = null;
                try { packet = udpListener.ReceivePacket(0); }
                catch { break; }

                if (packet == null)
                    break;

                byte[] payload = packet.GetUdpData();
                if (payload == null || payload.Length < 244)
                    continue;

                Span<byte> srcIp = stackalloc byte[4];
                srcIp.Clear();
                try
                {
                    CosmosAddress src = packet.SourceIP;
                    if (src != null && src.IsIpv4)
                    {
                        MaskedAddress parts = src.Parts;
                        srcIp[0] = parts[0];
                        srcIp[1] = parts[1];
                        srcIp[2] = parts[2];
                        srcIp[3] = parts[3];
                    }
                }
                catch { }

                if (ZonderqDhcpProtocol.TryParseReplyPayload(payload, mac, xid, srcIp, out DhcpReplyInfo reply) && reply != null)
                {
                    ZonderqOS.Network.RecordRx(payload.Length + 42, true);
                    RecordReply(reply);
                }
            }
        }

        private static void RecordReply(DhcpReplyInfo reply)
        {
            lock (SessionLock)
            {
                if (!sessionActive || reply.TransactionId != activeXid)
                    return;

                if (reply.MessageType == ZonderqDhcpProtocol.MsgOffer && pendingOffer == null)
                {
                    pendingOffer = reply;
                    Interlocked.Increment(ref offerReceivedCount);
                }
                else if (reply.MessageType == ZonderqDhcpProtocol.MsgAck && pendingAck == null)
                {
                    pendingAck = reply;
                    Interlocked.Increment(ref ackReceivedCount);
                }
                else if (reply.MessageType == ZonderqDhcpProtocol.MsgNak)
                {
                    receivedNak = true;
                    Interlocked.Increment(ref nakReceivedCount);
                }
            }
        }

        private static DhcpReplyInfo WaitForReply(UdpClient udpListener, byte[] mac, uint xid, bool wantOffer, int timeoutMs)
        {
            int waited = 0;
            while (waited < timeoutMs)
            {
                DrainUdpPackets(udpListener, mac, xid);

                lock (SessionLock)
                {
                    if (wantOffer && pendingOffer != null)
                        return pendingOffer;
                    if (!wantOffer && (pendingAck != null || receivedNak))
                        return pendingAck;
                }

                // True scheduler sleep (parks thread -> 0% CPU).
                Thread.Sleep(25);
                waited += 25;
            }

            return null;
        }

        private static byte[] ExtractMacBytes(MacAddress mac)
        {
            if (mac == null)
                return null;

            string text = mac.ToString();
            if (string.IsNullOrEmpty(text))
                return null;

            string[] parts = text.Split(':');
            if (parts.Length != 6)
                return null;

            byte[] result = new byte[6];
            for (int i = 0; i < 6; i++)
            {
                if (!byte.TryParse(parts[i], System.Globalization.NumberStyles.HexNumber, null, out result[i]))
                    return null;
            }
            return result;
        }
    }
}
#endif
