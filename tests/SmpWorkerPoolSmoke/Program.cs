using System;
using System.Reflection;
using System.Threading;
using ZonderqOS.SystemCore;

int cpus = int.Parse(args[0]);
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
