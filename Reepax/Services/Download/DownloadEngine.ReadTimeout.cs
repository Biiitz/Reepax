using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Reepax.Models;
using Reepax.Services.Localization;

namespace Reepax.Services.Download;

public partial class DownloadEngine
{
    private TimeSpan _networkReadTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Maximum wait for response headers or a network read, excluding local bandwidth and disk waits.</summary>
    public TimeSpan NetworkReadTimeout
    {
        get => _networkReadTimeout;
        set
        {
            if (value <= TimeSpan.Zero || value > TimeSpan.FromDays(1))
                throw new ArgumentOutOfRangeException(nameof(value));
            _networkReadTimeout = value;
        }
    }

    internal sealed class DownloadReadTimeoutException(Exception inner)
        : IOException(Loc.Get("Error_DownloadReadTimeout"), inner);

    private async Task<HttpResponseMessage> SendForHeadersAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(NetworkReadTimeout);
        try
        {
            return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            // Both the header deadline and a shorter client timeout are network failures.
            throw new DownloadReadTimeoutException(ex);
        }
    }

    private async Task ExecuteSingleConnectionWithRetriesAsync(DownloadItem item, string tempFilePath,
        CancellationToken cancellationToken, byte[]? buffer, SegmentFileState? checkpoint, bool restart = false,
        HttpResponseMessage? initialResponse = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (attempt == 0 && initialResponse != null)
                {
                    using (initialResponse)
                        await ProcessResponseStreamAsync(item, initialResponse, tempFilePath, item.SaveFilePath!, cancellationToken);
                }
                else
                    await ExecuteSingleConnectionCoreAsync(item, tempFilePath, cancellationToken, buffer, checkpoint, restart);
                return;
            }
            catch (RepresentationChangedException) when (!restart)
            {
                tempFilePath = item.SaveFilePath + ".part";
                checkpoint = null;
                restart = true;
            }
            catch (DownloadReadTimeoutException) when (attempt < 2 && !cancellationToken.IsCancellationRequested)
            {
                tempFilePath = item.SaveFilePath + ".part";
                checkpoint = NeedsNewPartial(item, tempFilePath, cancellationToken) ? null : LoadSegmentState(tempFilePath + ".segments");
                if (checkpoint is { IsSequential: false }) checkpoint = null;
                restart = checkpoint == null;
                await Task.Delay(Random.Shared.Next(400, 1200), cancellationToken);
            }
        }
    }

    private sealed class NetworkReadTimeoutStream : Stream
    {
        private readonly Stream _inner;
        private readonly TimeSpan _timeout;
        private readonly CancellationToken _downloadToken;
        private readonly CancellationTokenSource _readCancellation;
        private readonly CancellationTokenRegistration _abortRegistration;
        private readonly BrowserPauseState? _browserPause;
        private readonly object _timerGate = new();
        private bool _readPending;
        private bool _disposed;

        internal NetworkReadTimeoutStream(Stream inner, TimeSpan timeout, CancellationToken downloadToken, BrowserPauseState? browserPause = null)
        {
            _inner = inner;
            _timeout = timeout;
            _downloadToken = downloadToken;
            _readCancellation = CancellationTokenSource.CreateLinkedTokenSource(downloadToken);
            _browserPause = browserPause;
            if (_browserPause != null) _browserPause.Changed += UpdateReadTimer;
            // Closing the response also aborts reads that ignore cancellation tokens.
            _abortRegistration = _readCancellation.Token.Register(() =>
            {
                try { _inner.Dispose(); } catch { }
            });
        }

        private void SetReadPending(bool pending)
        {
            lock (_timerGate)
            {
                _readPending = pending;
                ApplyReadTimer();
            }
        }

        private void UpdateReadTimer()
        {
            lock (_timerGate) ApplyReadTimer();
        }

        private void ApplyReadTimer()
        {
            if (!_disposed)
                _readCancellation.CancelAfter(_readPending && _browserPause?.IsPaused != true ? _timeout : Timeout.InfiniteTimeSpan);
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var extraCancellation = cancellationToken != _downloadToken && cancellationToken.CanBeCanceled
                ? cancellationToken.Register(() => _readCancellation.Cancel()) : default;
            try
            {
                _readCancellation.Token.ThrowIfCancellationRequested();
                var read = _inner.ReadAsync(buffer, _readCancellation.Token);
                // Arm one reusable timer only while an actual network read is pending.
                if (read.IsCompletedSuccessfully)
                {
                    int received = read.Result;
                    _readCancellation.Token.ThrowIfCancellationRequested();
                    return received;
                }
                SetReadPending(true);
                // Finish the cancelled read before its pooled buffer can be reused.
                int count = await read.ConfigureAwait(false);
                _readCancellation.Token.ThrowIfCancellationRequested();
                return count;
            }
            catch (Exception ex) when (_readCancellation.IsCancellationRequested)
            {
                _downloadToken.ThrowIfCancellationRequested();
                cancellationToken.ThrowIfCancellationRequested();
                throw new DownloadReadTimeoutException(ex);
            }
            finally
            {
                if (_readPending) SetReadPending(false);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_browserPause != null) _browserPause.Changed -= UpdateReadTimer;
                lock (_timerGate) _disposed = true;
                _abortRegistration.Dispose();
                _readCancellation.Dispose();
                _inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
