using System;
using System.Threading;

namespace ZonderqOS.SystemCore
{
    /// <summary>
    /// Bounded, allocation-free-on-enqueue reusable worker thread pool for ZonderqOS.
    /// Avoids spawning a new Thread per operation while distributing work across all online CPUs.
    /// </summary>
    public static class SmpWorkerPool
    {
        private const int QueueCapacity = 256;
        private const int MaxWorkers = 16;
        private const int SpinWaitIterations = 8;
        private const int SpinWaitCount = 16;
        private const int MediumSleepIterations = 4;
        private const int MediumSleepMs = 1;
        private const int DeepIdleSleepMs = 10;
        private const int Initializing = 1;
        private const int Initialized = 2;

        private static readonly Action[] s_queue = new Action[QueueCapacity];
        private static int s_head;
        private static int s_tail;
        private static int s_count;
        private static int s_queueLock;

        private static Thread[] s_workers = Array.Empty<Thread>();
        private static int s_initialized;
        private static long s_completedCount;
        private static int s_activeWorkers;
        [ThreadStatic]
        private static bool t_isWorker;

        public static bool IsInitialized => Volatile.Read(ref s_initialized) == Initialized;
        public static int WorkerCount => s_workers.Length;
        public static int PendingCount => Volatile.Read(ref s_count);
        public static long CompletedCount => Interlocked.Read(ref s_completedCount);
        public static int ActiveWorkerCount => Volatile.Read(ref s_activeWorkers);

        public static void Initialize()
        {
            if (Interlocked.CompareExchange(ref s_initialized, Initializing, 0) != 0)
            {
                return;
            }

            SmpTelemetry.SyncTopologyToScheduler();

            uint cpuCount = SmpTelemetry.CpuCount;
            int workerCount = (int)cpuCount;
            if (workerCount < 1) workerCount = 1;
            if (workerCount > MaxWorkers) workerCount = MaxWorkers;

            // Keep 1 worker even on single-core for background tasks; on SMP spawn 1 per logical CPU.
            s_workers = new Thread[workerCount];
            for (int i = 0; i < workerCount; i++)
            {
                Thread t = new Thread(WorkerLoop);
                t.IsBackground = true;
                s_workers[i] = t;
                t.Start();
            }
            Volatile.Write(ref s_initialized, Initialized);
        }

        public static bool TryEnqueue(Action work)
        {
            if (work == null)
                return false;

            if (Volatile.Read(ref s_initialized) == 0)
            {
                work();
                Interlocked.Increment(ref s_completedCount);
                return true;
            }

            while (Interlocked.CompareExchange(ref s_queueLock, 1, 0) != 0)
            {
                Thread.SpinWait(1);
            }

            bool queued = TryAddUnderLock(work);
            Volatile.Write(ref s_queueLock, 0);

            if (!queued)
            {
                // Backpressure fallback: execute inline so work is never dropped.
                work();
                Interlocked.Increment(ref s_completedCount);
            }
            return true;
        }

        /// <summary>
        /// Attempts to hand off work to a worker. Returns false if the pool is unavailable,
        /// the queue lock is busy, or the queue is full. The caller retains rejected work.
        /// This method never waits for the queue lock or invokes the work itself.
        /// </summary>
        public static bool TryEnqueueNonBlocking(Action work)
        {
            if (work == null || !IsInitialized || Interlocked.CompareExchange(ref s_queueLock, 1, 0) != 0)
                return false;

            bool queued = TryAddUnderLock(work);
            Volatile.Write(ref s_queueLock, 0);
            return queued;
        }

        private static bool TryAddUnderLock(Action work)
        {
            if (s_count == QueueCapacity)
                return false;

            s_queue[s_tail] = work;
            s_tail = (s_tail + 1) % QueueCapacity;
            Volatile.Write(ref s_count, s_count + 1);
            return true;
        }

        /// <summary>
        /// Executes [0, count) across the worker pool and waits until all items finish.
        /// The calling thread participates. Calls from pool workers run serially.
        /// </summary>
        public static void ParallelFor(int count, Action<int> body)
        {
            if (count <= 0 || body == null)
                return;

            if (!IsInitialized || t_isWorker || count == 1 || SmpTelemetry.ActiveCpuCount <= 1)
            {
                for (int i = 0; i < count; i++)
                {
                    body(i);
                }
                return;
            }

            int nextIndex = 0;
            int remaining = count;
            int workersToUse = Math.Min(count - 1, Math.Max(1, s_workers.Length - 1));

            Action workerStep = () =>
            {
                while (true)
                {
                    int idx = Interlocked.Increment(ref nextIndex) - 1;
                    if (idx >= count)
                        break;
                    try
                    {
                        body(idx);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref remaining);
                    }
                }
            };

            for (int w = 0; w < workersToUse; w++)
            {
                TryEnqueue(workerStep);
            }

            // Calling thread also participates
            workerStep();

            while (Volatile.Read(ref remaining) > 0)
            {
                Thread.SpinWait(8);
            }
        }

        private static void WorkerLoop()
        {
            t_isWorker = true;
            int idleStage = 0;
            while (true)
            {
                Action? task = null;
                if (Volatile.Read(ref s_count) > 0)
                {
                    while (Interlocked.CompareExchange(ref s_queueLock, 1, 0) != 0)
                    {
                        Thread.SpinWait(1);
                    }
                    if (s_count > 0)
                    {
                        task = s_queue[s_head];
                        s_queue[s_head] = null!;
                        s_head = (s_head + 1) % QueueCapacity;
                        Volatile.Write(ref s_count, s_count - 1);
                    }
                    Volatile.Write(ref s_queueLock, 0);
                }

                if (task != null)
                {
                    idleStage = 0;
                    Interlocked.Increment(ref s_activeWorkers);
                    try
                    {
                        task();
                    }
                    catch
                    {
                    }
                    finally
                    {
                        Interlocked.Decrement(ref s_activeWorkers);
                        Interlocked.Increment(ref s_completedCount);
                    }
                }
                else
                {
                    WaitWakeup(ref idleStage);
                }
            }
        }

        private static void WaitWakeup(ref int idleStage)
        {
            if (idleStage == 0)
            {
                for (int i = 0; i < SpinWaitIterations; i++)
                {
                    if (Volatile.Read(ref s_count) > 0)
                    {
                        return;
                    }
                    Thread.SpinWait(SpinWaitCount);
                }

                idleStage = 1;
            }

            if (idleStage <= MediumSleepIterations)
            {
                idleStage++;
                Thread.Sleep(MediumSleepMs);
                return;
            }

            Thread.Sleep(DeepIdleSleepMs);
        }
    }
}
