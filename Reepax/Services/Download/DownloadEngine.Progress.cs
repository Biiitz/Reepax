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

    private sealed class ActiveDownload(CancellationTokenSource cts, TaskCompletionSource<bool> tcs)
    {
        internal CancellationTokenSource Cts { get; } = cts;
        internal TaskCompletionSource<bool> Tcs { get; } = tcs;
        internal CancellationToken Token { get; } = cts.Token;
        internal BrowserPauseState? BrowserPause { get; init; }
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
        private const double EmaAlpha = 0.28;
        private readonly Queue<(long Timestamp, long CumulativeBytes)> _samples = new();
        private readonly object _lock = new();
        private double _smoothedSpeed;

        public RollingSpeedTracker(long initialCumulativeBytes = 0, long? initialTimestamp = null)
        {
            _samples.Enqueue((initialTimestamp ?? Stopwatch.GetTimestamp(), initialCumulativeBytes));
        }

        public double CalculateSpeed(long currentCumulativeBytes)
            => CalculateSpeed(currentCumulativeBytes, Stopwatch.GetTimestamp());

        internal double CalculateSpeed(long currentCumulativeBytes, long nowTimestamp)
        {
            lock (_lock)
            {
                _samples.Enqueue((nowTimestamp, currentCumulativeBytes));
                PruneOldSamples(nowTimestamp);

                if (_samples.Count < 2)
                    return _smoothedSpeed;

                var earliest = _samples.Peek();
                var duration = (double)(nowTimestamp - earliest.Timestamp) / Stopwatch.Frequency;

                if (duration <= 0.05)
                    return _smoothedSpeed;

                long bytesDiff = currentCumulativeBytes - earliest.CumulativeBytes;
                if (bytesDiff <= 0)
                {
                    _smoothedSpeed = 0;
                    return 0;
                }

                double windowSpeed = bytesDiff / duration;
                _smoothedSpeed = _smoothedSpeed <= 0
                    ? windowSpeed
                    : (EmaAlpha * windowSpeed) + ((1.0 - EmaAlpha) * _smoothedSpeed);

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
