using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using ZonderqOS.SystemCore;
using ZonderqOS.SystemCore.Networking;

namespace ZonderqOS.Web
{
    public sealed class WebImageDownload
    {
        public byte[] Data;
        public string Error;
        public bool Retry;
    }

    /// <summary>
    /// A page-owned pump. Only the GUI calls Pump/Cancel; workers own detached results.
    /// No worker waits for work submitted to its pool. Admission is retried next frame.
    /// </summary>
    public sealed class WebImageLoadSession
    {
        private sealed class Job
        {
            public WebImage Image;
            public int Width, Height;
            public WebImageMemory.Lease Lease;
            public WebImageDecodeResult Result;
            // 0 running, 1 complete, 2 abandoned, 3 consumed (release/acquire publication).
            public int State;
            public void Complete(WebImageDecodeResult result)
            {
                Result = result;
                if (Interlocked.CompareExchange(ref State, 1, 0) != 0)
                {
                    Result = null;
                    Lease.Dispose();
                }
            }
            public void Abandon()
            {
                if (Interlocked.Exchange(ref State, 2) == 1)
                {
                    Result = null;
                    Lease.Dispose();
                }
            }
        }

        private readonly WebImageSet images;
        private readonly uint background;
        private readonly Func<WebImage, HttpCancellation, WebImageDownload> download;
        private readonly HttpCancellation cancellation = new HttpCancellation();
        private readonly List<Job> jobs = new List<Job>();
        private readonly long started = Stopwatch.GetTimestamp();
        private long retryAt;
        private int loaded, failed;
        public bool IsRunning => jobs.Count != 0;
        public int Loaded => loaded;
        public int Failed => failed;
        public string Summary => "images " + loaded + " (+" + failed + " failed), " +
            ((Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency) + " ms";

        public WebImageLoadSession(WebImageSet images, uint background,
            Func<WebImage, HttpCancellation, WebImageDownload> download)
        {
            this.images = images;
            this.background = background;
            this.download = download;
        }

        public void Cancel()
        {
            cancellation.Cancel();
            foreach (Job job in jobs)
            {
                job.Abandon();
                images.ReleaseClaim(job.Image);
            }
            jobs.Clear();
        }

        /// <summary>Returns true if a completed result changed the page. Never waits for workers.</summary>
        public bool Pump()
        {
            if (cancellation.IsCancelled) return false;
            bool changed = false;
            for (int i = jobs.Count - 1; i >= 0; i--)
            {
                Job job = jobs[i];
                if (Interlocked.CompareExchange(ref job.State, 3, 1) != 1) continue;
                try
                {
                    WebImageDecodeResult result = job.Result;
                    if (result != null && result.Retry)
                    {
                        images.ReleaseClaim(job.Image);
                        retryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 5;
                    }
                    else
                    {
                        int version = images.Version;
                        images.Publish(job.Image, result);
                        changed |= images.Version != version;
                        if (job.Image.State == WebImageState.Ready) loaded++;
                        else if (job.Image.State == WebImageState.Failed) failed++;
                    }
                }
                finally
                {
                    job.Result = null;
                    job.Lease.Dispose();
                    jobs.RemoveAt(i);
                }
            }
            if (Stopwatch.GetTimestamp() < retryAt || !SmpWorkerPool.IsInitialized) return changed;
            int limit = Math.Max(1, Math.Min(SmpWorkerPool.WorkerCount, SmpTelemetry.ActiveCpuCount));
            // Each accepted work item fetches/decodes independently and returns; no coordinator worker.
            while (jobs.Count < limit && images.TryClaimNext(out WebImage image))
            {
                if (!WebImageMemory.TryReserve(WebImageMemory.WorkReservationBytes, out WebImageMemory.Lease lease))
                {
                    images.ReleaseClaim(image);
                    break;
                }
                var job = new Job { Image = image, Width = image.TargetWidth, Height = image.TargetHeight, Lease = lease };
                if (!SmpWorkerPool.TryEnqueueNonBlocking(() => Run(job)))
                {
                    lease.Dispose();
                    images.ReleaseClaim(image);
                    break;
                }
                jobs.Add(job);
            }
            return changed;
        }

        private void Run(Job job)
        {
            WebImageDecodeResult result = null;
            try
            {
                if (!cancellation.IsCancelled)
                {
                    WebImageDownload response = download(job.Image, cancellation);
                    if (!cancellation.IsCancelled)
                        result = response.Retry ? new WebImageDecodeResult { Retry = true } :
                            response.Data == null ? new WebImageDecodeResult { Error = response.Error ?? "download failed" } :
                            WebImageLoader.Decode(response.Data, job.Width, job.Height, background, job.Lease);
                }
            }
            catch (Exception ex)
            {
                result = new WebImageDecodeResult { Error = ex.Message };
            }
            finally { job.Complete(result); }
        }
    }
}
