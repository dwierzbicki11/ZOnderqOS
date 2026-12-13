using System;
using System.IO;
using System.Text;
using System.Threading;
using ZonderqOS.SystemCore;

namespace ZonderqOS
{
    public enum SystemLogLevel
    {
        Debug = 0,
        Info = 1,
        Warning = 2,
        Error = 3,
        Critical = 4
    }

    public enum SystemEventCategory
    {
        Kernel, Memory, Storage, Network, Drivers, Security, Applications, Boot
    }

    public enum SystemEventCode
    {
        Message, BootReady, DiagnosticsSelfTest, KernelFailure, MemoryPressure, StorageFailure,
        NetworkFailure, DriverFailure, SecurityFailure, ApplicationFailure, BootFailure
    }

    public struct SystemLogEntry
    {
        public long Sequence;
        public SystemLogLevel Level;
        public SystemEventCategory Category;
        public SystemEventCode Code;
        public long UptimeSeconds;
        public uint RepeatCount;
        public string Source;
        public string Message;
        public string TimeText;
    }

    public static class SystemLogger
    {
        public const string LogPath = "/var/log/system.log";
        private const string BackupLogPath = "/var/log/system.log.1";
        public const int Capacity = 96;
        private const int MaximumMessageChars = 512;
        private const int RepeatLookback = 16;
        private const int RepeatWindowSeconds = 5;
        private const long MaxLogBytes = 512 * 1024;
        private const int StatRefreshInterval = 32;

        private static readonly object Sync = new object();
        private static readonly SystemLogEntry[] Entries = new SystemLogEntry[Capacity];
        private static readonly SystemLogEntry[] PendingDiskEntries = new SystemLogEntry[32];
        private static readonly StringBuilder PendingFlushBuilder = new StringBuilder(1024);
        private static int pendingDiskHead;
        private static int pendingDiskCount;
        private static int writeIndex;
        private static int count;
        private static long nextSequence = 1;
        private static bool initialized;
        private static long revision;
        private static volatile bool debugEnabled;

        public static long Revision => Volatile.Read(ref revision);

        public static bool DebugEnabled
        {
            get => debugEnabled;
            set => debugEnabled = value;
        }

        // Structured producers can submit events without entering the disk persistence path.
        public static void Record(SystemLogLevel level, SystemEventCategory category,
            SystemEventCode code, string message)
        {
            LogCore(level, CategoryName(category), message, flushToDisk: false,
                category: category, code: code, memoryOnly: true);
        }

        private static long approxLogBytes = -1;
        private static int writesSinceStat;

        public static int Count
        {
            get
            {
                lock (Sync)
                    return count;
            }
        }

        public static void Initialize()
        {
            lock (Sync)
            {
                if (initialized)
                    return;

                try
                {
                    if (!Directory.Exists("/var/log"))
                        Directory.CreateDirectory("/var/log");

                    if (File.Exists(LogPath))
                    {
                        try
                        {
                            long existingLength = new FileInfo(LogPath).Length;
                            if (existingLength > MaxLogBytes)
                            {
                                RotateFileLocked("[SYSTEM] Previous system log rotated at boot.\n");
                            }
                            else
                            {
                                approxLogBytes = existingLength;
                                writesSinceStat = 0;
                            }
                        }
                        catch { }
                    }
                    else
                    {
                        File.WriteAllText(LogPath, string.Empty);
                        approxLogBytes = 0;
                        writesSinceStat = 0;
                    }

                    PendingFlushBuilder.Clear();
                    try
                    {
                        int start = count == Capacity ? writeIndex : 0;
                        for (int i = 0; i < count; i++)
                        {
                            int index = (start + i) % Capacity;
                            if (Entries[index].TimeText == null)
                                continue;
                            AppendFormattedToBuilder(PendingFlushBuilder, Entries[index]);
                            PendingFlushBuilder.Append('\n');
                        }

                        if (PendingFlushBuilder.Length > 0)
                        {
                            AppendPersistentBatchLocked(PendingFlushBuilder.ToString());
                        }
                    }
                    finally
                    {
                        PendingFlushBuilder.Clear();
                    }

                    initialized = true;
                }
                catch
                {
                    initialized = false;
                }
            }

            try
            {
                PermissionManager.SetPermission(LogPath, "root", 600);
            }
            catch { }

            Log(SystemLogLevel.Info, "LOGGER", "Central system logger initialized.");
        }

        public static void Log(SystemLogLevel level, string source, string message)
        {
            LogCore(level, source, message, flushToDisk: true);
        }

        /// <summary>
        /// Records a routine diagnostic/session entry in the RAM ring buffer and queues
        /// persistence until Flush() or the next persistent log event, avoiding 32 KiB
        /// FAT32 cluster buffer allocations during repetitive Lock/Unlock cycles.
        /// </summary>
        public static void LogBuffered(SystemLogLevel level, string source, string message)
        {
            LogCore(level, source, message, flushToDisk: level >= SystemLogLevel.Error);
        }

        public static void Flush()
        {
            lock (Sync)
            {
                if (!initialized || pendingDiskCount == 0)
                    return;
                FlushPendingLocked();
            }
        }

        internal static string GetTimestampCached() => GetTimestamp();

        private static void LogCore(SystemLogLevel level, string source, string message, bool flushToDisk,
            SystemEventCategory? category = null, SystemEventCode code = SystemEventCode.Message,
            bool memoryOnly = false)
        {
            if (level == SystemLogLevel.Debug && !debugEnabled)
                return;

            try
            {
                string normalizedSource = memoryOnly ? source : NormalizeSource(source);
                string normalizedMessage = NormalizeMessage(message);
                SystemEventCategory resolvedCategory = category ?? Classify(normalizedSource);
                if (code == SystemEventCode.Message)
                    code = ClassifyIncident(level, resolvedCategory);
                long uptime = (long)BootTelemetry.UptimeSeconds;

                lock (Sync)
                {
                    if (TryCoalesce(level, resolvedCategory, code, normalizedSource, normalizedMessage, uptime))
                        return;

                    SystemLogEntry entry = new SystemLogEntry
                    {
                        Sequence = nextSequence++,
                        Level = level,
                        Category = resolvedCategory,
                        Code = code,
                        UptimeSeconds = uptime,
                        RepeatCount = 1,
                        Source = normalizedSource,
                        Message = normalizedMessage,
                        TimeText = memoryOnly ? null : GetTimestamp()
                    };

                    Entries[writeIndex] = entry;
                    writeIndex = (writeIndex + 1) % Capacity;
                    if (count < Capacity)
                        count++;
                    Volatile.Write(ref revision, revision + 1);

                    if (initialized && !memoryOnly)
                    {
                        if (flushToDisk)
                            FlushPendingBatchLocked(hasExtra: true, extraEntry: entry);
                        else
                            EnqueuePendingLocked(entry);
                    }
                }
            }
            catch
            {
                // Logging is diagnostic infrastructure; failures must stay contained.
            }
        }

        private static bool TryCoalesce(SystemLogLevel level, SystemEventCategory category,
            SystemEventCode code, string source, string message, long uptime)
        {
            // The first event anchors the window so a steady stream still emits periodically.
            for (int offset = 0; offset < Math.Min(count, RepeatLookback); offset++)
            {
                int index = (writeIndex - 1 - offset + Capacity) % Capacity;
                ref SystemLogEntry entry = ref Entries[index];
                if (uptime - entry.UptimeSeconds >= RepeatWindowSeconds)
                    break;
                if (entry.Level != level || entry.Category != category || entry.Code != code ||
                    entry.Source != source || entry.Message != message)
                    continue;

                if (entry.RepeatCount < uint.MaxValue)
                    entry.RepeatCount++;
                Volatile.Write(ref revision, revision + 1);
                return true;
            }
            return false;
        }

        // Copies a coherent newest-first view into storage owned by the caller.
        public static int CopyRecent(SystemLogEntry[] destination, out long version)
        {
            lock (Sync)
            {
                int copied = Math.Min(destination.Length, count);
                for (int i = 0; i < copied; i++)
                    destination[i] = Entries[(writeIndex - 1 - i + Capacity) % Capacity];
                Array.Clear(destination, copied, destination.Length - copied);
                version = revision;
                return copied;
            }
        }

        private static SystemEventCategory Classify(string source)
        {
            if (source.StartsWith("NET", StringComparison.Ordinal) || source == "DHCP" ||
                source == "DNS" || source == "TCP" || source == "HTTP" || source == "TLS" || source == "IP")
                return SystemEventCategory.Network;
            if (source.StartsWith("BOOT", StringComparison.Ordinal))
                return SystemEventCategory.Boot;
            if (source.StartsWith("APP", StringComparison.Ordinal))
                return SystemEventCategory.Applications;

            return source switch
            {
                "RAM" or "MEM" or "MEMORY" or "GUARDIAN" or "GC" => SystemEventCategory.Memory,
                "VFS" or "FS" or "FAT32" or "DISK" or "STORAGE" or "MOUNT" => SystemEventCategory.Storage,
                "SEC" or "ACL" or "AUTH" or "FWALL" or "INTEGRITY" => SystemEventCategory.Security,
                "HW" or "PCI" or "USB" or "INPUT" or "AUDIO" or "DRIVER" or "DRIVERS" => SystemEventCategory.Drivers,
                "CMD" or "SERVICE" or "GUI" or "DIAG" or "CFG" or "CONFIG" => SystemEventCategory.Applications,
                _ => SystemEventCategory.Kernel
            };
        }

        private static SystemEventCode ClassifyIncident(SystemLogLevel level, SystemEventCategory category)
        {
            if (category == SystemEventCategory.Memory && level >= SystemLogLevel.Warning)
                return SystemEventCode.MemoryPressure;
            if (level < SystemLogLevel.Error)
                return SystemEventCode.Message;

            return category switch
            {
                SystemEventCategory.Storage => SystemEventCode.StorageFailure,
                SystemEventCategory.Network => SystemEventCode.NetworkFailure,
                SystemEventCategory.Drivers => SystemEventCode.DriverFailure,
                SystemEventCategory.Security => SystemEventCode.SecurityFailure,
                SystemEventCategory.Applications => SystemEventCode.ApplicationFailure,
                SystemEventCategory.Boot => SystemEventCode.BootFailure,
                _ => SystemEventCode.KernelFailure
            };
        }

        public static string CategoryName(SystemEventCategory category) => category switch
        {
            SystemEventCategory.Memory => "Memory",
            SystemEventCategory.Storage => "Storage",
            SystemEventCategory.Network => "Network",
            SystemEventCategory.Drivers => "Drivers",
            SystemEventCategory.Security => "Security",
            SystemEventCategory.Applications => "Applications",
            SystemEventCategory.Boot => "Boot",
            _ => "Kernel"
        };

        private static void EnqueuePendingLocked(SystemLogEntry entry)
        {
            int cap = PendingDiskEntries.Length;
            if (pendingDiskCount == cap)
            {
                PendingDiskEntries[pendingDiskHead] = entry;
                pendingDiskHead = (pendingDiskHead + 1) % cap;
            }
            else
            {
                int tail = (pendingDiskHead + pendingDiskCount) % cap;
                PendingDiskEntries[tail] = entry;
                pendingDiskCount++;
            }
        }

        private static void FlushPendingLocked()
        {
            FlushPendingBatchLocked(hasExtra: false, extraEntry: default(SystemLogEntry));
        }

        private static void FlushPendingBatchLocked(bool hasExtra, SystemLogEntry extraEntry)
        {
            int cap = PendingDiskEntries.Length;
            if (pendingDiskCount == 0 && !hasExtra)
                return;

            PendingFlushBuilder.Clear();
            try
            {
                for (int i = 0; i < pendingDiskCount; i++)
                {
                    int index = (pendingDiskHead + i) % cap;
                    AppendFormattedToBuilder(PendingFlushBuilder, PendingDiskEntries[index]);
                    PendingFlushBuilder.Append('\n');
                    PendingDiskEntries[index] = default(SystemLogEntry);
                }
                pendingDiskHead = 0;
                pendingDiskCount = 0;

                if (hasExtra)
                {
                    AppendFormattedToBuilder(PendingFlushBuilder, extraEntry);
                    PendingFlushBuilder.Append('\n');
                }

                if (PendingFlushBuilder.Length == 0)
                    return;

                AppendPersistentBatchLocked(PendingFlushBuilder.ToString());
            }
            finally
            {
                PendingFlushBuilder.Clear();
            }
        }

        private static void AppendFormattedToBuilder(StringBuilder sb, SystemLogEntry entry)
        {
            sb.Append('[');
            sb.Append(entry.TimeText ?? "TIME_ERROR");
            sb.Append("] [");
            sb.Append(LevelName(entry.Level));
            sb.Append("] [");
            sb.Append(entry.Source ?? "SYS");
            sb.Append("] ");
            sb.Append(entry.Message ?? string.Empty);
        }

        public static bool TryGetRecent(int newestOffset, out SystemLogEntry entry)
        {
            lock (Sync)
            {
                if (newestOffset < 0 || newestOffset >= count)
                {
                    entry = default(SystemLogEntry);
                    return false;
                }

                int index = writeIndex - 1 - newestOffset;
                while (index < 0)
                    index += Capacity;
                entry = Entries[index % Capacity];
                return true;
            }
        }

        public static string Format(SystemLogEntry entry)
        {
            return FormatMetadata(entry) + " [" + (entry.Source ?? "SYS") + "] " + (entry.Message ?? string.Empty);
        }

        // Only fixed enums and numbers are emitted, even for legacy free-form events.
        public static string FormatMetadata(SystemLogEntry entry)
        {
            return "#" + entry.Sequence + " +" + entry.UptimeSeconds + "s [" +
                   LevelName(entry.Level) + "] [" + CategoryName(entry.Category) + "] " +
                   CodeName(entry.Code) + (entry.RepeatCount > 1 ? " x" + entry.RepeatCount : string.Empty);
        }

        public static bool Clear()
        {
            bool success = true;
            lock (Sync)
            {
                for (int i = 0; i < Entries.Length; i++)
                    Entries[i] = default(SystemLogEntry);

                writeIndex = 0;
                count = 0;
                Volatile.Write(ref revision, revision + 1);
                pendingDiskHead = 0;
                pendingDiskCount = 0;
                for (int i = 0; i < PendingDiskEntries.Length; i++)
                    PendingDiskEntries[i] = default(SystemLogEntry);

                if (initialized)
                {
                    try
                    {
                        File.WriteAllText(LogPath, string.Empty);
                        approxLogBytes = 0;
                        writesSinceStat = 0;
                    }
                    catch
                    {
                        success = false;
                    }
                }
            }

            Log(SystemLogLevel.Warning, "LOGGER", "System log cleared by administrator.");
            return success;
        }

        private static void RotateIfNeededLocked(int nextBytes)
        {
            try
            {
                if (approxLogBytes < 0 || writesSinceStat >= StatRefreshInterval)
                {
                    if (!File.Exists(LogPath))
                    {
                        approxLogBytes = 0;
                        writesSinceStat = 0;
                        return;
                    }
                    approxLogBytes = new FileInfo(LogPath).Length;
                    writesSinceStat = 0;
                }

                if (approxLogBytes + nextBytes > MaxLogBytes)
                {
                    RotateFileLocked("[SYSTEM] Log rotated after reaching size limit.\n");
                }
            }
            catch { }
        }

        private static void RotateFileLocked(string rotatedHeader)
        {
            try
            {
                if (File.Exists(LogPath))
                {
                    if (File.Exists(BackupLogPath))
                        File.Delete(BackupLogPath);
                    File.Move(LogPath, BackupLogPath);
                }
            }
            catch { }

            File.WriteAllText(LogPath, rotatedHeader);
            approxLogBytes = rotatedHeader.Length;
            writesSinceStat = 0;
        }

        private static void AppendPersistentBatchLocked(string batchText)
        {
            try
            {
                if (string.IsNullOrEmpty(batchText))
                    return;
                int bytes = Encoding.UTF8.GetByteCount(batchText);
                RotateIfNeededLocked(bytes);
                File.AppendAllText(LogPath, batchText);
                if (approxLogBytes < 0)
                    approxLogBytes = 0;
                approxLogBytes += bytes;
                writesSinceStat++;
            }
            catch { }
        }

        private static readonly char[] TimestampChars = new char[19];
        private static int lastTimestampYear = -1;
        private static int lastTimestampMonth = -1;
        private static int lastTimestampDay = -1;
        private static int lastTimestampHour = -1;
        private static int lastTimestampMinute = -1;
        private static int lastTimestampSecond = -1;
        private static string cachedTimestamp = "1970-01-01 00:00:00";

        private static string NormalizeSource(string source)
        {
            if (string.IsNullOrWhiteSpace(source))
                return "SYS";

            bool alreadyClean = source.Length <= 16 && source[0] > ' ' && source[source.Length - 1] > ' ';
            for (int i = 0; alreadyClean && i < source.Length; i++)
            {
                char c = source[i];
                alreadyClean = !char.IsControl(c) && !(c >= 'a' && c <= 'z');
            }
            if (alreadyClean)
                return source;

            ReadOnlySpan<char> trimmed = source.AsSpan().Trim();
            Span<char> buffer = stackalloc char[16];
            int length = Math.Min(trimmed.Length, buffer.Length);
            for (int i = 0; i < length; i++)
                buffer[i] = char.IsControl(trimmed[i]) ? ' ' : char.ToUpperInvariant(trimmed[i]);
            return new string(buffer.Slice(0, length));
        }

        private static string NormalizeMessage(string message)
        {
            if (string.IsNullOrEmpty(message))
                return string.Empty;

            if (message.Length > MaximumMessageChars)
                message = message.Substring(0, MaximumMessageChars);
            if (message.IndexOf('\r') < 0 && message.IndexOf('\n') < 0)
                return message;

            return message.Replace('\r', ' ').Replace('\n', ' ');
        }

        public static string CodeName(SystemEventCode code) => code switch
        {
            SystemEventCode.BootReady => "BootReady",
            SystemEventCode.DiagnosticsSelfTest => "DiagnosticsSelfTest",
            SystemEventCode.KernelFailure => "KernelFailure",
            SystemEventCode.MemoryPressure => "MemoryPressure",
            SystemEventCode.StorageFailure => "StorageFailure",
            SystemEventCode.NetworkFailure => "NetworkFailure",
            SystemEventCode.DriverFailure => "DriverFailure",
            SystemEventCode.SecurityFailure => "SecurityFailure",
            SystemEventCode.ApplicationFailure => "ApplicationFailure",
            SystemEventCode.BootFailure => "BootFailure",
            _ => "Message"
        };

        public static string LevelName(SystemLogLevel level)
        {
            switch (level)
            {
                case SystemLogLevel.Debug: return "DEBUG";
                case SystemLogLevel.Warning: return "WARN";
                case SystemLogLevel.Error: return "ERROR";
                case SystemLogLevel.Critical: return "CRITICAL";
                default: return "INFO";
            }
        }

        private static void WriteTwoDigits(char[] buf, int offset, int value)
        {
            buf[offset] = (char)('0' + (value / 10) % 10);
            buf[offset + 1] = (char)('0' + (value % 10));
        }

        private static readonly object TimestampSync = new object();

        private static string GetTimestamp()
        {
            try
            {
                DateTime now = DateTime.Now;
                int year = now.Year;
                int month = now.Month;
                int day = now.Day;
                int hour = now.Hour;
                int minute = now.Minute;
                int second = now.Second;

                lock (TimestampSync)
                {
                    if (year == lastTimestampYear &&
                        month == lastTimestampMonth &&
                        day == lastTimestampDay &&
                        hour == lastTimestampHour &&
                        minute == lastTimestampMinute &&
                        second == lastTimestampSecond)
                    {
                        return cachedTimestamp;
                    }

                    lastTimestampYear = year;
                    lastTimestampMonth = month;
                    lastTimestampDay = day;
                    lastTimestampHour = hour;
                    lastTimestampMinute = minute;
                    lastTimestampSecond = second;

                    TimestampChars[0] = (char)('0' + (year / 1000) % 10);
                    TimestampChars[1] = (char)('0' + (year / 100) % 10);
                    TimestampChars[2] = (char)('0' + (year / 10) % 10);
                    TimestampChars[3] = (char)('0' + (year % 10));
                    TimestampChars[4] = '-';
                    WriteTwoDigits(TimestampChars, 5, month);
                    TimestampChars[7] = '-';
                    WriteTwoDigits(TimestampChars, 8, day);
                    TimestampChars[10] = ' ';
                    WriteTwoDigits(TimestampChars, 11, hour);
                    TimestampChars[13] = ':';
                    WriteTwoDigits(TimestampChars, 14, minute);
                    TimestampChars[16] = ':';
                    WriteTwoDigits(TimestampChars, 17, second);

                    cachedTimestamp = new string(TimestampChars);
                    return cachedTimestamp;
                }
            }
            catch
            {
                return "TIME_ERROR";
            }
        }
    }
}
