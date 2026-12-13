using System;

namespace ZonderqOS.SystemCore.Networking
{
    /// <summary>Test stub for HttpCancellation - mirrors the real one in HttpStreamClient.cs</summary>
    public sealed class HttpCancellation
    {
        public const string CancelledError = "Cancelled.";
        private volatile bool _cancelled;
        public bool IsCancelled => _cancelled;
        public void Cancel() => _cancelled = true;

        internal void ThrowIfCancelled()
        {
            if (_cancelled)
                throw new HttpCancelledException();
        }
    }

    internal sealed class HttpCancelledException : Exception
    {
        public HttpCancelledException() : base(HttpCancellation.CancelledError) { }
    }
}
