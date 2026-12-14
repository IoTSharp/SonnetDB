using System.Threading.RateLimiting;

namespace SonnetDB.Hosting;

internal sealed partial class SqlHttpRequestAdmission
{
    private readonly DrainState? _drain;

    /// <summary>停止新准入并限时等待排队清理和活动租约归还。超时或取消只结束等待。</summary>
    internal Task DrainAsync(CancellationToken cancellationToken)
        => _drain?.StopAsync(cancellationToken) ?? Task.CompletedTask;

    private sealed class DrainState(TimeSpan timeout) : IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        private readonly TaskCompletionSource _empty = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _outstanding;

        internal CancellationToken Token => _stopping.Token;
        internal bool IsStopping => _stopping.IsCancellationRequested;

        internal bool TryEnter()
        {
            if (IsStopping)
                return false;

            // 停机先发出关闭信号再读取计数，准入先计数再复核，避免双方同时错过对方。
            Interlocked.Increment(ref _outstanding);
            if (!IsStopping)
                return true;
            Leave();
            return false;
        }

        internal void Leave()
        {
            if (Interlocked.Decrement(ref _outstanding) == 0 && IsStopping)
                _empty.TrySetResult();
        }

        internal Task StopAsync(CancellationToken cancellationToken)
        {
            Task cancelWaiters = _stopping.CancelAsync();
            if (Volatile.Read(ref _outstanding) == 0)
                _empty.TrySetResult();
            return Task.WhenAll(cancelWaiters, _empty.Task).WaitAsync(timeout, cancellationToken);
        }

        /// <inheritdoc />
        public void Dispose() => _stopping.Dispose();
    }

    private sealed class TrackedLease(RateLimitLease inner, DrainState drain) : RateLimitLease
    {
        private int _disposed;

        /// <inheritdoc />
        public override bool IsAcquired => inner.IsAcquired;

        /// <inheritdoc />
        public override IEnumerable<string> MetadataNames => inner.MetadataNames;

        /// <inheritdoc />
        public override bool TryGetMetadata(string metadataName, out object? metadata)
            => inner.TryGetMetadata(metadataName, out metadata);

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (!disposing || Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try
            {
                inner.Dispose();
            }
            finally
            {
                drain.Leave();
            }
        }
    }
}
