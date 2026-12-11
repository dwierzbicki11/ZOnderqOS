using System;
using System.Diagnostics;
using System.Text;
using ZonderqOS;
using ZonderqOS.SystemCore;

BootTelemetry.Initialize();
var entries = new SystemLogEntry[SystemLogger.Capacity];
var prompts = new string[32];
for (int i = 0; i < prompts.Length; i++)
    prompts[i] = "Diagnostic event " + i;

SystemLogger.Record(SystemLogLevel.Debug, SystemEventCategory.Drivers, SystemEventCode.Message, "disabled");
Require(SystemLogger.Count == 0, "Debug off at startup");
SystemLogger.DebugEnabled = true;
SystemLogger.Record(SystemLogLevel.Debug, SystemEventCategory.Drivers, SystemEventCode.Message, "enabled");
Require(SystemLogger.Count == 1, "Debug enabled");
SystemLogger.DebugEnabled = false;

for (int i = 0; i < 2048; i++)
    Record(prompts[i % prompts.Length]);
long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
long start = Stopwatch.GetTimestamp();
for (int i = 0; i < 100000; i++)
    Record(prompts[i % prompts.Length]);
long elapsed = Stopwatch.GetTimestamp() - start;
long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
int copied = SystemLogger.CopyRecent(entries, out long version);
Require(copied == SystemLogger.Capacity, "Fixed-size ring");
Require(allocated == 0, "No per-event allocations with preexisting message strings");
for (int i = 1; i < copied; i++)
    Require(entries[i].Sequence == entries[i - 1].Sequence - 1, "Snapshot sequence");

const string secret = "Authorization: Bearer test-secret cookie=session-value";
long nextId = entries[0].Sequence + 1;
SystemLogger.Record(SystemLogLevel.Error, SystemEventCategory.Security, SystemEventCode.Message, secret);
Record("interleaved event");
for (int i = 0; i < 99; i++)
    SystemLogger.Record(SystemLogLevel.Error, SystemEventCategory.Security, SystemEventCode.Message, secret);
copied = SystemLogger.CopyRecent(entries, out long newVersion);
Require(copied == SystemLogger.Capacity && newVersion > version, "Snapshot revision on repetition");
Require(entries[1].Sequence == nextId && entries[1].RepeatCount == 100, "Coalesce across interleaved event");
Require(!SystemLogger.FormatMetadata(entries[1]).Contains(secret), "Allowlisted event serialization");

Record(new string('x', 5000) + "\n");
Require(SystemLogger.TryGetRecent(0, out SystemLogEntry longEntry) && longEntry.Message.Length == 512,
    "Bounded stored message");

CrashReportStore.SampleMemory(123, 45);
var failure = new InvalidOperationException(secret);
CrashReportStore.Capture(failure, CrashPhase.Runtime);
long captureBefore = GC.GetAllocatedBytesForCurrentThread();
CrashReportStore.Capture(failure, CrashPhase.Runtime);
Require(GC.GetAllocatedBytesForCurrentThread() == captureBefore, "No allocation in warmed panic capture");
Require(CrashReportStore.TryGetSnapshot(out CrashSnapshot snapshot) &&
    snapshot.Kind == CrashKind.InvalidOperation && snapshot.TotalPages == 123 && snapshot.FreePages == 45,
    "Crash snapshot scalars");
var report = new StringBuilder();
CrashReportStore.AppendSnapshot(report, snapshot);
Require(!report.ToString().Contains(secret), "Allowlisted panic serialization");

Console.WriteLine($"PASS: 100000 events, capacity={copied}, allocated={allocated} B, elapsed={elapsed * 1000d / Stopwatch.Frequency:F2} ms");

static void Record(string message) =>
    SystemLogger.Record(SystemLogLevel.Info, SystemEventCategory.Memory, SystemEventCode.Message, message);

static void Require(bool condition, string name)
{
    if (!condition)
        throw new InvalidOperationException(name);
}

namespace ZonderqOS
{
    internal static class SecurityContext
    {
        public static bool IsAuthenticated => false;
        public static uint CurrentUid => 1;
    }

    internal static class PermissionManager
    {
        public static void SetPermission(string path, string user, int permission) { }
        public static void RemovePermission(string path) { }
    }
}
