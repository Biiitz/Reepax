using System;
using System.Diagnostics;
using System.Threading;

namespace Reepax.Services.Extractor;

internal sealed class ExtractionThrottle
{
    // Concurrent extractions share one budget. Idle time must not buy a burst on resume.
    private static readonly Budget Shared = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private readonly double _bytesPerMillisecond;
    private readonly double _fileMilliseconds;

    internal ExtractionThrottle(string target)
    {
        var (mibPerSecond, filesPerSecond) = DriveHardwareDetector.DetectDriveType(target) switch
        {
            DriveStorageType.NvmeM2Ssd => (96, 200),
            DriveStorageType.SataSsd => (48, 80),
            _ => (16, 32)
        };
        _bytesPerMillisecond = mibPerSecond * 1024 * 1024 / 1000.0;
        _fileMilliseconds = 1000.0 / filesPerSecond;
    }

    internal void StartFile(CancellationToken token) => Spend(_fileMilliseconds, token);
    internal void Write(int bytes, CancellationToken token) => Spend(bytes / _bytesPerMillisecond, token);
    internal void ReadBack(int bytes, CancellationToken token) => Spend(bytes / (_bytesPerMillisecond * 4), token);

    private static void Spend(double milliseconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int delay = Shared.Reserve(Clock.Elapsed.TotalMilliseconds, milliseconds);
        if (delay > 0 && token.WaitHandle.WaitOne(delay)) token.ThrowIfCancellationRequested();
    }

    internal sealed class Budget
    {
        private double _next;

        internal int Reserve(double now, double milliseconds)
        {
            lock (this)
            {
                _next = Math.Max(now, _next) + milliseconds;
                // Batch small writes to avoid a timer wait per decoder callback.
                double delay = _next - now;
                return delay >= 16 ? (int)Math.Ceiling(delay) : 0;
            }
        }
    }

    // Only hold this scope within synchronous worker code.
    internal sealed class BackgroundPriority : IDisposable
    {
        private readonly ThreadPriority? _previous;

        internal BackgroundPriority()
        {
            try
            {
                var previous = Thread.CurrentThread.Priority;
                if (previous <= ThreadPriority.BelowNormal) return;
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                _previous = previous;
            }
            catch (ThreadStateException) { }
        }

        public void Dispose()
        {
            if (_previous is { } previous) Thread.CurrentThread.Priority = previous;
        }
    }
}
