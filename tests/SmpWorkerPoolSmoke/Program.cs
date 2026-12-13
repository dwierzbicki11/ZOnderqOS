using System;
using System.Reflection;
using System.Threading;
using ZonderqOS.SystemCore;

int cpus = args.Length > 0 ? int.Parse(args[0]) : Math.Clamp(Environment.ProcessorCount, 1, 16);
SmpTelemetry.CpuCount = (uint)cpus;
int submitter = Environment.CurrentManagedThreadId;
int ranOn = 0;
Action recordThread = () => Volatile.Write(ref ranOn, Environment.CurrentManagedThreadId);
Require(!SmpWorkerPool.TryEnqueueNonBlocking(recordThread) && ranOn == 0, "Uninitialized admission");
Require(SmpWorkerPool.TryEnqueue(recordThread) && ranOn == submitter, "Uninitialized legacy fallback");
Require(!SmpWorkerPool.TryEnqueueNonBlocking(null!), "Null admission");

SmpWorkerPool.Initialize();
int workers = Math.Clamp(cpus, 1, 16);
Require(SmpWorkerPool.WorkerCount == workers, "Worker count");

using var releaseWorkers = new ManualResetEventSlim();
using var workersStarted = new CountdownEvent(workers - 1);
using var nestedFinished = new ManualResetEventSlim();
int nestedCount = 0;
int nestedQueued = 0;
for (int i = 0; i < workers - 1; i++)
{
    SmpWorkerPool.TryEnqueue(() =>
    {
        workersStarted.Signal();
        releaseWorkers.Wait();
    });
}
try
{
    Require(workersStarted.Wait(5000), "Other workers are occupied");
    SmpWorkerPool.TryEnqueue(() =>
    {
        SmpWorkerPool.ParallelFor(64, _ => Interlocked.Increment(ref nestedCount));
        nestedQueued = SmpWorkerPool.PendingCount;
        nestedFinished.Set();
        releaseWorkers.Wait();
    });
    Require(nestedFinished.Wait(5000) && nestedCount == 64 && nestedQueued == 0, "Nested loop stays inside its worker");

    var queueLock = typeof(SmpWorkerPool).GetField("s_queueLock", BindingFlags.NonPublic | BindingFlags.Static)!;
    queueLock.SetValue(null, 1);
    try
    {
        ranOn = 0;
        var contender = new Thread(() => Require(!SmpWorkerPool.TryEnqueueNonBlocking(recordThread), "Busy lock admission"));
        contender.Start();
        Require(contender.Join(1000) && ranOn == 0, "Admission returns while lock is held");
    }
    finally
    {
        queueLock.SetValue(null, 0);
    }

    for (int i = 0; i < 256; i++)
        Require(SmpWorkerPool.TryEnqueueNonBlocking(recordThread), "Available queue slot");
    Require(!SmpWorkerPool.TryEnqueueNonBlocking(recordThread) && ranOn == 0, "Full queue admission");
    Require(SmpWorkerPool.TryEnqueue(recordThread) && ranOn == submitter, "Full queue legacy fallback");
}
finally
{
    releaseWorkers.Set();
}

long expectedCompletedCount = workers + 256 + 2;
Require(SpinWait.SpinUntil(() => SmpWorkerPool.CompletedCount == expectedCompletedCount, 5000), "Accepted work completed");
Require(ranOn != 0 && ranOn != submitter, "Accepted work runs on a worker");

// Initialization must remain idempotent.
SmpWorkerPool.Initialize();
Require(SmpWorkerPool.IsInitialized &&
        SmpWorkerPool.WorkerCount == workers,
        "Repeated initialization");

// Concurrent producers: every accepted action runs exactly once.
const int taskCount = 300;
int[] executions = new int[taskCount];
Thread[] producers = new Thread[4];
long before = SmpWorkerPool.CompletedCount;

for (int p = 0; p < producers.Length; p++)
{
    int producer = p;
    producers[p] = new Thread(() =>
    {
        for (int i = producer; i < taskCount; i += producers.Length)
        {
            int index = i;
            SmpWorkerPool.TryEnqueue(
                () => Interlocked.Increment(ref executions[index]));
        }
    });
    producers[p].IsBackground = true;
    producers[p].Start();
}

foreach (Thread producer in producers)
    Require(producer.Join(10000), "Producer timeout");

Require(SpinWait.SpinUntil(
    () => SmpWorkerPool.CompletedCount >= before + taskCount,
    10000), "Concurrent work completion");

Require(SmpWorkerPool.CompletedCount == before + taskCount,
        "Concurrent completion count");

foreach (int count in executions)
    Require(count == 1, "Exactly-once task execution");

// Validate every ParallelFor iteration, not just the total.
for (int round = 0; round < 40; round++)
{
    int[] hits = new int[10 + round * 3];

    SmpWorkerPool.ParallelFor(hits.Length,
        i => Interlocked.Increment(ref hits[i]));

    foreach (int hit in hits)
        Require(hit == 1, "ParallelFor exactly-once execution");
}

Console.WriteLine($"Worker pool smoke passed with {cpus} reported CPUs and {workers} workers.");

static void Require(bool condition, string name)
{
    if (!condition)
        throw new InvalidOperationException(name);
}

namespace ZonderqOS.SystemCore
{
    internal static class SmpTelemetry
    {
        internal static uint CpuCount;
        internal static uint ActiveCpuCount => CpuCount;
        internal static void SyncTopologyToScheduler() { }
    }
}
