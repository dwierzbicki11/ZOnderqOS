using System;
using System.Diagnostics;

namespace ZonderqOS.SystemCore.Networking
{
    /// <summary>
    /// Pure IPv4 subnet/route validation, RFC 1035/1123 hostname validation,
    /// and bounded TTL DNS cache with zero background threads and zero System.Linq.
    /// Compiled into both the ZonderqOS kernel and host unit test suites.
    /// </summary>
    public static class NetworkValidation
    {
        public static bool TryParseIpv4UInt32(string text, out uint ip)
        {
            ip = 0;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string s = text.Trim();
            int len = s.Length;
            if (len < 7 || len > 15)
                return false;

            uint result = 0;
            int octetCount = 0;
            int idx = 0;
            while (idx < len && octetCount < 4)
            {
                int start = idx;
                int value = 0;
                int digits = 0;
                while (idx < len && s[idx] != '.')
                {
                    char c = s[idx];
                    if (c < '0' || c > '9')
                        return false;
                    value = value * 10 + (c - '0');
                    digits++;
                    if (digits > 3 || value > 255)
                        return false;
                    idx++;
                }

                if (digits == 0)
                    return false;
                if (digits > 1 && s[start] == '0')
                    return false; // Reject ambiguous octal-style leading zeros

                result = (result << 8) | (uint)value;
                octetCount++;

                if (idx < len)
                {
                    if (s[idx] != '.' || octetCount >= 4)
                        return false;
                    idx++;
                    if (idx == len)
                        return false; // Trailing dot
                }
            }

            if (octetCount != 4 || idx != len)
                return false;

            ip = result;
            return true;
        }

        public static string FormatIpv4UInt32(uint ip)
        {
            return ((ip >> 24) & 0xFF) + "." +
                   ((ip >> 16) & 0xFF) + "." +
                   ((ip >> 8) & 0xFF) + "." +
                   (ip & 0xFF);
        }

        /// <summary>
        /// Validates that a subnet mask is a contiguous sequence of 1-bits followed by 0-bits
        /// with prefix length in [8..30] (valid host IPv4 subnets).
        /// </summary>
        public static bool IsValidContiguousSubnetMask(string mask, out int prefixLength)
        {
            prefixLength = 0;
            if (!TryParseIpv4UInt32(mask, out uint m) || m == 0 || m == 0xFFFFFFFFU)
                return false;

            uint inv = ~m;
            if ((inv & (inv + 1U)) != 0U)
                return false; // Non-contiguous bit pattern (e.g. 255.0.255.0)

            int bits = 0;
            uint probe = m;
            while ((probe & 0x80000000U) != 0U)
            {
                bits++;
                probe <<= 1;
            }

            if (bits < 8 || bits > 30)
                return false;

            prefixLength = bits;
            return true;
        }

        /// <summary>
        /// Validates that an IPv4 address is a usable unicast host address for the given mask
        /// (rejects 0.0.0.0, loopback 127.0.0.0/8, multicast/reserved >= 224.0.0.0,
        /// subnet network address, and subnet broadcast address).
        /// </summary>
        public static bool IsValidUnicastHostIpv4(string ip, string mask)
        {
            if (!TryParseIpv4UInt32(ip, out uint ipVal) ||
                !IsValidContiguousSubnetMask(mask, out _) ||
                !TryParseIpv4UInt32(mask, out uint maskVal))
                return false;

            byte firstOctet = (byte)((ipVal >> 24) & 0xFF);
            if (ipVal == 0U || firstOctet == 0 || firstOctet == 127 || firstOctet >= 224)
                return false;

            uint network = ipVal & maskVal;
            uint broadcast = network | (~maskVal);
            return ipVal != network && ipVal != broadcast;
        }

        /// <summary>
        /// Validates that gateway is either 0.0.0.0 (no default route) or a valid unicast
        /// host on the exact same local IPv4 subnet as the host IP.
        /// </summary>
        public static bool IsGatewayReachableOnSubnet(string ip, string mask, string gateway)
        {
            if (!TryParseIpv4UInt32(gateway, out uint gwVal))
                return false;
            if (gwVal == 0U)
                return true;

            if (!IsValidUnicastHostIpv4(ip, mask) || !IsValidUnicastHostIpv4(gateway, mask))
                return false;

            TryParseIpv4UInt32(ip, out uint ipVal);
            TryParseIpv4UInt32(mask, out uint maskVal);
            if (gwVal == ipVal)
                return false; // Gateway cannot be identical to host IP
            return (ipVal & maskVal) == (gwVal & maskVal);
        }

        public static bool IsOnLocalSubnet(string localIp, string mask, string targetIp)
        {
            if (!TryParseIpv4UInt32(localIp, out uint lip) ||
                !TryParseIpv4UInt32(mask, out uint m) ||
                !TryParseIpv4UInt32(targetIp, out uint tip) ||
                m == 0U)
                return false;
            return (lip & m) == (tip & m);
        }

        public static string FormatNetworkCidr(string ip, string mask)
        {
            if (!TryParseIpv4UInt32(ip, out uint ipVal) ||
                !TryParseIpv4UInt32(mask, out uint maskVal) ||
                !IsValidContiguousSubnetMask(mask, out int prefix))
                return "0.0.0.0/0";
            return FormatIpv4UInt32(ipVal & maskVal) + "/" + prefix;
        }

        /// <summary>
        /// RFC 1035 / 1123 hostname validation (1..253 chars, labels 1..63 chars,
        /// ASCII letters/digits/hyphens, hyphens never at start/end of a label).
        /// </summary>
        public static bool IsValidDnsHostname(string domain)
        {
            if (string.IsNullOrWhiteSpace(domain))
                return false;

            string s = domain.Trim();
            if (s.Length > 1 && s[s.Length - 1] == '.')
                s = s.Substring(0, s.Length - 1);

            if (s.Length < 1 || s.Length > 253)
                return false;

            int labelLen = 0;
            bool hasAlpha = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '.')
                {
                    if (labelLen == 0 || labelLen > 63 || s[i - 1] == '-')
                        return false;
                    labelLen = 0;
                    continue;
                }

                bool isAlpha = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                bool isDigit = c >= '0' && c <= '9';
                bool isHyphen = c == '-';
                if (!isAlpha && !isDigit && !isHyphen)
                    return false;
                if (isHyphen && labelLen == 0)
                    return false;
                if (isAlpha)
                    hasAlpha = true;
                labelLen++;
                if (labelLen > 63)
                    return false;
            }

            if (labelLen == 0 || labelLen > 63 || s[s.Length - 1] == '-')
                return false;

            return hasAlpha;
        }
    }

    /// <summary>
    /// Bounded, thread-safe, zero-background-thread TTL DNS cache.
    /// Fixed capacity (32 slots) prevents unbounded heap growth.
    /// </summary>
    public sealed class BoundedDnsCache
    {
        public const int MaxEntries = 32;
        public const int DefaultTtlSeconds = 300;

        private struct Entry
        {
            public bool InUse;
            public string HostLower;
            public string IpAddress;
            public long StoredTick;
            public long ExpiryTick;
        }

        private readonly object sync = new object();
        private readonly Entry[] slots = new Entry[MaxEntries];

        public bool TryGet(string host, out string ip)
        {
            return TryGetAtTick(host, Stopwatch.GetTimestamp(), out ip);
        }

        public bool TryGetAtTick(string host, long nowTick, out string ip)
        {
            ip = null;
            if (string.IsNullOrWhiteSpace(host))
                return false;

            string key = host.Trim().ToLowerInvariant();
            lock (sync)
            {
                for (int i = 0; i < MaxEntries; i++)
                {
                    if (!slots[i].InUse)
                        continue;
                    if (nowTick >= slots[i].ExpiryTick)
                    {
                        slots[i] = default;
                        continue;
                    }
                    if (string.Equals(slots[i].HostLower, key, StringComparison.Ordinal))
                    {
                        ip = slots[i].IpAddress;
                        return true;
                    }
                }
            }
            return false;
        }

        public void Store(string host, string ip, int ttlSeconds = DefaultTtlSeconds)
        {
            long freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000L;
            long now = Stopwatch.GetTimestamp();
            int clampedTtl = ttlSeconds < 10 ? 10 : (ttlSeconds > 3600 ? 3600 : ttlSeconds);
            StoreAtTick(host, ip, now, now + clampedTtl * freq);
        }

        public void StoreAtTick(string host, string ip, long nowTick, long expiryTick)
        {
            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(ip))
                return;

            string key = host.Trim().ToLowerInvariant();
            string val = ip.Trim();

            lock (sync)
            {
                int emptySlot = -1;
                int oldestSlot = 0;
                long oldestTick = long.MaxValue;

                for (int i = 0; i < MaxEntries; i++)
                {
                    if (slots[i].InUse && nowTick >= slots[i].ExpiryTick)
                        slots[i] = default;

                    if (slots[i].InUse && string.Equals(slots[i].HostLower, key, StringComparison.Ordinal))
                    {
                        slots[i].IpAddress = val;
                        slots[i].StoredTick = nowTick;
                        slots[i].ExpiryTick = expiryTick;
                        return;
                    }

                    if (!slots[i].InUse && emptySlot < 0)
                    {
                        emptySlot = i;
                    }
                    else if (slots[i].InUse && slots[i].StoredTick < oldestTick)
                    {
                        oldestTick = slots[i].StoredTick;
                        oldestSlot = i;
                    }
                }

                int target = emptySlot >= 0 ? emptySlot : oldestSlot;
                slots[target] = new Entry
                {
                    InUse = true,
                    HostLower = key,
                    IpAddress = val,
                    StoredTick = nowTick,
                    ExpiryTick = expiryTick
                };
            }
        }

        public void Flush()
        {
            lock (sync)
            {
                for (int i = 0; i < MaxEntries; i++)
                    slots[i] = default;
            }
        }

        public int GetSnapshot(out int capacity, out string[] formattedEntries)
        {
            capacity = MaxEntries;
            long now = Stopwatch.GetTimestamp();
            long freq = Stopwatch.Frequency > 0 ? Stopwatch.Frequency : 1000000L;
            lock (sync)
            {
                int count = 0;
                for (int i = 0; i < MaxEntries; i++)
                {
                    if (slots[i].InUse && now < slots[i].ExpiryTick)
                        count++;
                    else if (slots[i].InUse)
                        slots[i] = default;
                }

                formattedEntries = new string[count];
                int idx = 0;
                for (int i = 0; i < MaxEntries && idx < count; i++)
                {
                    if (slots[i].InUse)
                    {
                        long remSec = Math.Max(0L, (slots[i].ExpiryTick - now) / freq);
                        formattedEntries[idx++] = slots[i].HostLower + " -> " + slots[i].IpAddress + " (ttl=" + remSec + "s)";
                    }
                }
                return count;
            }
        }
    }
}
