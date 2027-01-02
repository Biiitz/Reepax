using System.Diagnostics;
using System.IO;
using Microsoft.Win32.SafeHandles;
using Reepax.Models;

namespace Reepax.Services.Download;

public partial class DownloadEngine
{
    internal TimeSpan CheckpointInterval { get; init; } = TimeSpan.FromSeconds(2);
    internal Action<SafeFileHandle> FlushDataToDisk { get; init; } = RandomAccess.FlushToDisk;

    // One flush at a time per open file, shared by all ranges. Only a checkpoint advances recovery.
    private sealed class TransferWriteback(DownloadEngine engine, DownloadItem item, SafeFileHandle handle, long remaining)
    {
        private const int FlushBytes = 2 * 1024 * 1024;
        private const int SmallTransferBytes = 32 * 1024 * 1024;
        private readonly object _gate = new();
        private readonly long _started = Stopwatch.GetTimestamp();
        private long _dirty;
        private Task _pending = Task.CompletedTask;
        private bool _saving;

        internal Task Pending { get { lock (_gate) return _pending; } }
        internal bool CheckpointPending { get { lock (_gate) return _saving && !_pending.IsCompleted; } }

        internal async Task FinishAsync(string path, FileStream file,
            SegmentFileState? state, bool checkOwnership = false, bool verified = false)
        {
            try
            {
                await Pending;
                if (state == null) return;
                if (checkOwnership && !RejectedDownloadFiles.MatchesOpenFile(path, handle))
                    throw new IOException("The partial download no longer belongs to this transfer.");
                if (!verified) engine.SaveSegmentState(item, path + ".segments", state, dataFile: file);
            }
            catch (DownloadDestinationExistsException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Only a published snapshot is recoverable after a failed data flush.
                var saved = LoadSegmentState(path + ".segments");
                long committed = 0;
                if (saved != null && state != null && saved.SourceKey == state.SourceKey &&
                    saved.Segments.Count == state.Segments.Count)
                {
                    for (int i = 0; i < state.Segments.Count; i++)
                    {
                        var segment = state.Segments[i];
                        if (segment.Start == saved.Segments[i].Start)
                            committed += Math.Min(segment.Done, saved.Segments[i].Done);
                    }
                }
                item.DownloadedBytes = committed;
                item.ProgressPercentage = item.TotalBytes > 0 ? Math.Clamp(100d * committed / item.TotalBytes, 0, 100) : 0;
                throw;
            }
        }

        internal void Written(int bytes)
        {
            // Short transfers normally finish before the first checkpoint.
            if (remaining is > 0 and <= SmallTransferBytes &&
                Stopwatch.GetElapsedTime(_started) < TimeSpan.FromMilliseconds(250)) return;

            lock (_gate)
            {
                _dirty += bytes;
                if (!_pending.IsCompleted) return;
                if (!_pending.IsCompletedSuccessfully) _pending.GetAwaiter().GetResult();
                if (_dirty < FlushBytes) return;

                _dirty = 0;
                _saving = false;
                _pending = Task.Run(() => engine.FlushDataToDisk(handle));
            }
        }

        // The sequential caller drains its stream buffer first. Range writes already use the handle.
        internal bool TryCheckpoint(string path, SegmentFileState state)
        {
            lock (_gate)
            {
                if (_saving && !_pending.IsCompleted) return false;
                if (_pending.IsFaulted) _pending.GetAwaiter().GetResult();
                var snapshot = SnapshotState(state);
                _dirty = 0;
                _saving = true;
                _pending = SaveAfterAsync(_pending, path, snapshot);
                return true;
            }
        }

        private async Task SaveAfterAsync(Task previous, string path, SegmentFileState snapshot)
        {
            await previous.ConfigureAwait(false);
            await Task.Run(() =>
            {
                // Data errors are fatal. A failed sidecar replacement can keep the older snapshot.
                engine.FlushDataToDisk(handle);
                engine.WriteCheckpoint(item, path, snapshot, required: false);
            }).ConfigureAwait(false);
        }
    }
}
