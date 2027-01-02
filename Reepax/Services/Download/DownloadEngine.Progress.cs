using System.Diagnostics;
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Reepax.Models;

namespace Reepax.Services.Download;

public partial class DownloadEngine
{
    internal Func<CancellationToken, Task> WaitForSegmentProgressTickAsync { get; init; } =
        static token => Task.Delay(300, token);

    private readonly ConditionalWeakTable<DownloadItem, DownloadUiState> _downloadUiStates = new();
    private DownloadUiState UiState(DownloadItem item) => _downloadUiStates.GetValue(item,
        key => new DownloadUiState(key, () => DownloadProgressUpdated?.Invoke(key)));

    private void EndPayload(DownloadItem item, CancellationToken token)
    {
        // Drop queued rate updates before waiting for storage and integrity checks.
        UiState(item).Clear(token);
        PublishDownloadState(item, token, () =>
        {
            item.SpeedBytesPerSecond = 0;
            item.RemainingSeconds = 0;
        });
    }

    private sealed class ActiveDownload(CancellationTokenSource cts, TaskCompletionSource<bool> tcs)
    {
        internal CancellationTokenSource Cts { get; } = cts;
        internal TaskCompletionSource<bool> Tcs { get; } = tcs;
        internal CancellationToken Token { get; } = cts.Token;
        internal BrowserPauseState? BrowserPause { get; init; }
        internal bool NeedsNewPartial { get; set; }
    }

    private void PublishDownloadState(DownloadItem item, CancellationToken token, Action action, bool allowEnded = false)
    {
        var state = UiState(item);
        var publishedStatus = item.Status;
        void Apply()
        {
            try
            {
                if (state.IsCurrent(token, requireRunning: !allowEnded) &&
                    (!allowEnded || item.Status == publishedStatus)) action();
            }
            catch (Exception) { }
        }
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) { Apply(); return; }
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
        if (dispatcher.CheckAccess()) Apply();
        else
        {
            try { dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(Apply)); }
            catch (InvalidOperationException) { }
        }
    }

    private sealed class DownloadUiState(DownloadItem item, Action notify)
    {
        private readonly object _gate = new();
        private CancellationToken _token;
        private bool _running = true;
        private bool _scheduled;
        private ProgressSnapshot? _latest;
        private readonly record struct ProgressSnapshot(CancellationToken Token, long Downloaded, long Total, double Speed);

        internal void Begin(CancellationToken token)
        {
            lock (_gate) { _token = token; _running = true; _latest = null; }
        }

        internal bool IsCurrent(CancellationToken token, bool requireRunning)
        {
            lock (_gate) return _token == token && (!requireRunning || (_running && !token.IsCancellationRequested));
        }

        internal void Clear(CancellationToken token)
        {
            lock (_gate) { if (_token == token) _latest = null; }
        }

        internal void Stop(CancellationToken token)
        {
            lock (_gate)
            {
                if (_token != token) return;
                _running = false;
                _latest = null;
            }
        }

        internal void Report(CancellationToken token, long downloaded, long total, double speed)
        {
            lock (_gate)
            {
                if (_token != token || !_running || token.IsCancellationRequested) return;
                _latest = new ProgressSnapshot(token, downloaded, total, speed);
                if (_scheduled) return;
                _scheduled = true;
            }
            Schedule();
        }

        private void Schedule()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) { Drain(); return; }
            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                try
                {
                    var operation = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Drain));
                    if (operation.Status != DispatcherOperationStatus.Aborted) return;
                }
                catch (InvalidOperationException) { }
            }
            lock (_gate) { _scheduled = false; _latest = null; }
        }

        private void Drain()
        {
            try
            {
                ProgressSnapshot? snapshot;
                lock (_gate) { snapshot = _latest; _latest = null; }
                if (snapshot is { } progress && IsCurrent(progress.Token, requireRunning: true) &&
                    !item.IsUnavailableForProcessing && (item.Status == DownloadStatus.Downloading || item.IsTrickling))
                {
                    item.UpdateProgress(progress.Downloaded, progress.Total, progress.Speed);
                    if (IsCurrent(progress.Token, requireRunning: true)) notify();
                }
            }
            catch (Exception) { }
            finally
            {
                bool repeat;
                lock (_gate)
                {
                    repeat = _running && _latest.HasValue && !_token.IsCancellationRequested;
                    if (!repeat) { _scheduled = false; _latest = null; }
                }
                // Keep the slot reserved during publication, including reentrant progress reports.
                if (repeat) Schedule();
            }
        }
    }

    // Reads publish the current count before requesting the next block. The timer only fills idle gaps.
    private sealed class SequentialProgress
    {
        private readonly DownloadUiState _ui;
        private readonly CancellationToken _token;
        private readonly long _total;
        private readonly TimeSpan _interval;
        private readonly PeriodicTimer? _timer;
        private readonly Task _watcher;
        private readonly object _gate = new();
        private RollingSpeedTracker _tracker;
        private long _lastReadReport;
        private long _lastRead;
        private long _latest;
        private long _published;
        private double _speed;
        private bool _hasPayload;

        internal SequentialProgress(DownloadUiState ui, CancellationToken token, long initial, long total, TimeSpan interval)
        {
            _ui = ui;
            _token = token;
            _total = total;
            _interval = interval;
            _latest = _published = initial;
            _lastRead = _lastReadReport = Stopwatch.GetTimestamp();
            _tracker = new RollingSpeedTracker(initial, _lastReadReport);
            _timer = interval > TimeSpan.Zero ? new PeriodicTimer(interval) : null;
            _watcher = _timer == null ? Task.CompletedTask : WatchIdleAsync(_timer);
        }

        internal void Advance(long bytes, long now)
        {
            if (!_hasPayload)
            {
                _tracker.ObserveFirstBlock(bytes - _latest, now);
                _hasPayload = true;
            }
            Volatile.Write(ref _lastRead, now);
            Volatile.Write(ref _latest, bytes);
            if (Stopwatch.GetElapsedTime(_lastReadReport, now) < _interval) return;
            lock (_gate)
            {
                _lastReadReport = now;
                Publish(bytes);
            }
        }

        internal void Reset(long bytes)
        {
            lock (_gate)
            {
                _latest = _published = bytes;
                _speed = 0;
                _hasPayload = false;
                _lastRead = _lastReadReport = Stopwatch.GetTimestamp();
                _tracker = new RollingSpeedTracker(bytes, _lastReadReport);
            }
        }

        private async Task WatchIdleAsync(PeriodicTimer timer)
        {
            while (await timer.WaitForNextTickAsync())
            {
                lock (_gate)
                {
                    if (Stopwatch.GetElapsedTime(Volatile.Read(ref _lastRead)) < _interval) continue;
                    long bytes = Volatile.Read(ref _latest);
                    if (bytes != _published || _speed > 0) Publish(bytes);
                }
            }
        }

        private void Publish(long bytes)
        {
            _published = bytes;
            _speed = _tracker.CalculateSpeed(bytes);
            _ui.Report(_token, bytes, _total, _speed);
        }

        internal Task StopAsync()
        {
            _timer?.Dispose();
            return _watcher;
        }
    }

    internal sealed class RollingSpeedTracker
    {
        private const double WindowSeconds = 4.0;
        private const double LiveWindowSeconds = 0.9;
        private const double EmaAlpha = 0.28;
        private readonly Queue<(long Timestamp, long CumulativeBytes)> _samples = new();
        private readonly object _lock = new();
        private double _smoothedSpeed;
        private long _lastBytes;
        private long _lastMovement;
        private (long Timestamp, long CumulativeBytes)? _firstBlock;
        private bool _started;

        public RollingSpeedTracker(long initialCumulativeBytes = 0, long? initialTimestamp = null)
        {
            _lastBytes = initialCumulativeBytes;
            _samples.Enqueue((initialTimestamp ?? Stopwatch.GetTimestamp(), initialCumulativeBytes));
        }

        public double CalculateSpeed(long currentCumulativeBytes)
            => CalculateSpeed(currentCumulativeBytes, Stopwatch.GetTimestamp());

        internal void ObserveFirstBlock(long count, long timestamp)
        {
            lock (_lock)
                if (!_started) _firstBlock ??= (timestamp, _lastBytes + count);
        }

        internal double CalculateSpeed(long currentCumulativeBytes, long nowTimestamp)
        {
            lock (_lock)
            {
                bool moving = currentCumulativeBytes > _lastBytes;
                // Exclude the wait for the first block and the block itself from the same interval.
                // A lone block can already have been reported. Keep its baseline for the next update.
                if (_firstBlock is { } first && moving && currentCumulativeBytes > first.CumulativeBytes &&
                    Stopwatch.GetElapsedTime(first.Timestamp, nowTimestamp).TotalSeconds > 0.05)
                {
                    _samples.Clear();
                    _samples.Enqueue(first);
                    _firstBlock = null;
                }
                _started |= moving;
                if (moving) _lastMovement = nowTimestamp;
                // A short dip may be smoothed, but stale history must not mask a sustained stall.
                if (currentCumulativeBytes < _lastBytes || (!moving && (_smoothedSpeed == 0 ||
                    Stopwatch.GetElapsedTime(_lastMovement, nowTimestamp) > TimeSpan.FromSeconds(1))))
                {
                    // Idle time before the first payload or after a stall is not a speed sample.
                    _samples.Clear();
                    if (_started) _firstBlock = null;
                    _smoothedSpeed = 0;
                }
                _lastBytes = currentCumulativeBytes;
                _samples.Enqueue((nowTimestamp, currentCumulativeBytes));
                PruneOldSamples(nowTimestamp);

                if (_samples.Count < 2)
                    return _smoothedSpeed;

                var earliest = _samples.Peek();
                if (moving)
                {
                    // Use recent byte deltas directly. Keep the longer history only for short stalls.
                    foreach (var sample in _samples)
                    {
                        if (Stopwatch.GetElapsedTime(sample.Timestamp, nowTimestamp).TotalSeconds < LiveWindowSeconds)
                            break;
                        earliest = sample;
                    }
                }
                var duration = (double)(nowTimestamp - earliest.Timestamp) / Stopwatch.Frequency;

                if (duration <= 0.05)
                    return _smoothedSpeed;

                long bytesDiff = currentCumulativeBytes - earliest.CumulativeBytes;
                if (bytesDiff <= 0)
                {
                    _firstBlock = null;
                    _samples.Clear();
                    _samples.Enqueue((nowTimestamp, currentCumulativeBytes));
                    _smoothedSpeed = 0;
                    return 0;
                }

                double windowSpeed = bytesDiff / duration;
                _smoothedSpeed = moving || _smoothedSpeed <= 0
                    ? windowSpeed
                    : Math.Min(_smoothedSpeed, (EmaAlpha * windowSpeed) + ((1.0 - EmaAlpha) * _smoothedSpeed));

                return _smoothedSpeed;
            }
        }

        private void PruneOldSamples(long now)
        {
            // Keep a 4-second sliding window while always retaining at least one prior sample
            while (_samples.Count > 2 && (((double)(now - _samples.Peek().Timestamp) / Stopwatch.Frequency) > WindowSeconds))
            {
                _samples.Dequeue();
            }
        }
    }
}
