using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Reepax.Services.Download;

/// <summary>Shares a single schedule across all readers using this limit.</summary>
public class BandwidthThrottler
{
    internal Func<long> Timestamp { get; init; } = Stopwatch.GetTimestamp;
    internal Func<int, CancellationToken, Task> DelayAsync { get; init; } = Task.Delay;

    // Keep at most one 50 ms slice of elapsed budget. A stall starts a fresh schedule.
    private static readonly long MaxDriftTicks = Stopwatch.Frequency / 20;
    private static readonly long ResetAfterTicks = Stopwatch.Frequency / 10;
    private long _maxBytesPerSecond;
    private long? _nextAvailableTimestamp;
    private CancellationTokenSource _limitChangeCts = new();
    private readonly object _lock = new();

    public long MaxBytesPerSecond
    {
        get => Interlocked.Read(ref _maxBytesPerSecond);
        set
        {
            CancellationTokenSource previous;
            lock (_lock)
            {
                Interlocked.Exchange(ref _maxBytesPerSecond, Math.Max(0, value));
                _nextAvailableTimestamp = null;
                previous = _limitChangeCts;
                _limitChangeCts = new();
            }
            using (previous) previous.Cancel();
        }
    }

    public int GetOptimalReadChunkSize(int desiredMax, long additionalLimit = 0, int activeStreams = 1)
    {
        long limit = MaxBytesPerSecond;
        if (additionalLimit > 0 && (limit <= 0 || additionalLimit < limit))
            limit = additionalLimit;
        if (limit <= 0) return desiredMax;

        // Target 50 ms slices at low rates, bounded by the available buffer.
        long targetSlice = limit / Math.Max(1, activeStreams) / 20;
        int minClamp = activeStreams > 1 ? 2 * 1024 : 4 * 1024;
        return Math.Min(desiredMax, (int)Math.Clamp(targetSlice, minClamp, 64 * 1024));
    }

    public Task AcquireReadQuotaAsync(int bytes, CancellationToken cancellationToken) =>
        ReserveAsync(bytes, cancellationToken).AsTask();

    // Return the limit generation so an old read cannot refund a newer reservation.
    internal async ValueTask<CancellationToken> ReserveAsync(int bytes, CancellationToken cancellationToken)
    {
        if (MaxBytesPerSecond <= 0 || bytes <= 0) return default;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long waitTicks;
            CancellationToken generation;
            CancellationTokenSource linked;
            lock (_lock)
            {
                long limit = _maxBytesPerSecond;
                if (limit <= 0) return default;
                long now = Timestamp();
                long start = _nextAvailableTimestamp ?? now;
                if (now - start >= ResetAfterTicks) start = now;
                else if (now - start > MaxDriftTicks) start = now - MaxDriftTicks;
                _nextAvailableTimestamp = start + Math.Max(1, DurationTicks(bytes, limit));
                waitTicks = start - now;
                generation = _limitChangeCts.Token;
                if (waitTicks <= 0) return generation;
                linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, generation);
            }

            try
            {
                using (linked)
                {
                    int waitMs = (int)Math.Min(int.MaxValue, Math.Ceiling(waitTicks * 1000.0 / Stopwatch.Frequency));
                    await DelayAsync(waitMs, linked.Token).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!generation.IsCancellationRequested) return generation;
                }
            }
            catch (OperationCanceledException) when (generation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // Rejoin the schedule at the new rate.
            }
            catch (OperationCanceledException)
            {
                RefundUnusedQuota(bytes, generation);
                throw;
            }
        }
    }

    private static long DurationTicks(int bytes, long limit) => (long)((double)bytes * Stopwatch.Frequency / limit);

    public void RefundUnusedQuota(int unusedBytes)
    {
        lock (_lock) RefundUnusedQuota(unusedBytes, _limitChangeCts.Token);
    }

    internal void RefundUnusedQuota(int unusedBytes, CancellationToken generation)
    {
        if (unusedBytes <= 0 || !generation.CanBeCanceled) return;
        lock (_lock)
        {
            if (_maxBytesPerSecond <= 0 || generation != _limitChangeCts.Token) return;
            // Keep the virtual start time even if a partial read finished after its slot.
            _nextAvailableTimestamp -= DurationTicks(unusedBytes, _maxBytesPerSecond);
        }
    }

    public Task ThrottleAsync(int bytes, CancellationToken cancellationToken) =>
        AcquireReadQuotaAsync(bytes, cancellationToken);
}
