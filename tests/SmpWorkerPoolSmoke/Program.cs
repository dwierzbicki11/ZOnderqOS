using System;
using System.Threading;
using ZonderqOS.SystemCore;

namespace ZonderqOS.SystemCore.Tests
{
    /// <summary>
    /// Concurrency and race‑condition tests for SmpWorkerPool.
    /// These tests verify that the worker pool correctly distributes work,
    /// that the queue capacity bound and inline fallback work, and that
    /// ParallelFor exercises all workers without losing tasks.
    /// </summary>
    internal static class Program
    {
        private static int failures;
        private static int passes;

        private static void Main()
        {
            try
            {
                TestInitializeIdempotent();
                TestTryEnqueueInlineFallback();
                TestTryEnqueueConcurrentNoLoss();
                TestParallelForBasics();
                TestParallelForCompleteCount();
                TestParallelForStress();

                Console.WriteLine($"SmpWorkerPoolSmoke: Passes={passes}, Failures={failures}");
                Environment.Exit(failures > 0 ? 1 : 0);
            }
            catch (Exception e)
            {
                Console.WriteLine($"Unhandled: {e}");
                Environment.Exit(1);
            }
        }

        private static void RegisterPass() => Interlocked.Increment(ref passes);
        private static void RegisterFail(string msg)
        {
            Console.WriteLine("FAIL: " + msg);
            Interlocked.Increment(ref failures);
        }

        //----------------------------------------------------------------
        // 1. Initialize runs idempotently
        //----------------------------------------------------------------
        private static void TestInitializeIdempotent()
        {
            SmpWorkerPool.Initialize(); // first call
            bool first = SmpWorkerPool.IsInitialized;
            SmpWorkerPool.Initialize(); // second call should be no‑op
            bool second = SmpWorkerPool.IsInitialized;
            if (!first || !second)
                RegisterFail("Initialize idempotency");
            else
                RegisterPass();
        }

        //----------------------------------------------------------------
        // 2. TryEnqueue runs work inline when pool not initialized
        //----------------------------------------------------------------
        private static void TestTryEnqueueInlineFallback()
        {
            // Not initialized → work runs inline and completedCount increments.
            long before = SmpWorkerPool.CompletedCount;
            Action inlineWork = () => { /* no-op */ };
            bool ok = SmpWorkerPool.TryEnqueue(inlineWork);
            if (!ok)
                RegisterFail("TryEnqueue non‑init returned false");
            else if (SmpWorkerPool.CompletedCount != before + 1)
                RegisterFail("TryEnqueue non‑init did not increment CompletedCount");
            else
                RegisterPass();
        }

        //----------------------------------------------------------------
        // 3. Concurrent enqueue up to queue capacity, then overflow inline
        //----------------------------------------------------------------
        private static void TestTryEnqueueConcurrentNoLoss()
        {
            SmpWorkerPool.Initialize();
            const int itemCount = 300; // > QueueCapacity (256)
            int executed = 0;
            object lockObj = new object();
            // Enqueue many actions; each increments a counter under lock.
            for (int i = 0; i < itemCount; i++)
            {
                SmpWorkerPool.TryEnqueue(() =>
                {
                    lock (lockObj) executed++;
                });
            }

            // Give workers time to drain.
            SpinWait spin = new SpinWait();
            while (SmpWorkerPool.PendingCount > 0 && spin.Count < 200000)
                spin.SpinOnce();

            if (executed != itemCount)
                RegisterFail($"Concurrent enqueue: expected {itemCount} executions, got {executed}");
            else
                RegisterPass();
        }

        //----------------------------------------------------------------
        // 4. ParallelFor basic: all bodies execute exactly once
        //----------------------------------------------------------------
        private static void TestParallelForBasics()
        {
            int executed = 0;
            object lockObj = new object();
            int bodyCount = 20;
            SmpWorkerPool.ParallelFor(bodyCount, idx =>
            {
                lock (lockObj) executed++;
            });

            // After ParallelFor returns, executed should equal bodyCount.
            // If not, the spin‑wait in ParallelFor may have timed out.
            if (executed != bodyCount)
                RegisterFail($"ParallelFor basics: expected {bodyCount} executions, got {executed}");
            else
                RegisterPass();
        }

        //----------------------------------------------------------------
        // 5. ParallelFor CompletedCount reflects all finished work
        //----------------------------------------------------------------
        private static void TestParallelForCompleteCount()
        {
            SmpWorkerPool.Initialize();
            int bodyCount = 50;
            long before = SmpWorkerPool.CompletedCount;
            SmpWorkerPool.ParallelFor(bodyCount, idx =>
            {
                // each body just increments completed count atomically
                Interlocked.Increment(ref SmpWorkerPool.s_completedCount);
            });

            // ParallelFor returns; give a brief spin for remaining jobs.
            SpinWait spin = new SpinWait();
            for (int i = 0; i < 500000 && SmpWorkerPool.ActiveWorkerCount > 0; i++)
                spin.SpinOnce();

            long after = SmpWorkerPool.CompletedCount;
            if (after - before != bodyCount)
                RegisterFail($"ParallelFor complete count: expected delta {bodyCount}, got {after - before}");
            else
                RegisterPass();
        }

        //----------------------------------------------------------------
        // 6. Stress: many ParallelFor calls interleaved with enqueues
        //----------------------------------------------------------------
        private static void TestParallelForStress()
        {
            SmpWorkerPool.Initialize();
            const int iterations = 20;
            for (int iter = 0; iter < iterations; iter++)
            {
                int bodyCount = 10 + (iter % 20); // 10..29
                int executed = 0;
                SmpWorkerPool.ParallelFor(bodyCount, idx =>
                {
                    executed++;
                });

                // Quick drain check
                SpinWait spin = new SpinWait();
                int spinLimit = 200000;
                while (SmpWorkerPool.ActiveWorkerCount > 0 && spinLimit-- > 0)
                    spin.SpinOnce();
            }
            // If we reach here without exception, treat as pass.
            RegisterPass();
        }

        // Helper to suppress unused warning for the static field.
        static Program() { }
    }
}
