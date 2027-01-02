using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Reepax.Services.Storage;

namespace Reepax.Services.Download;

internal sealed class LocalDownloadIntegrity : IDisposable
{
    internal const int BlockSize = 4 * 1024 * 1024;
    private static readonly SemaphoreSlim ParallelVerification = new(1, 1);
    private readonly object _sync = new();
    private readonly List<string> _completeBlocks = new();
    private readonly IncrementalHash _partial = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private int _partialLength;
    private long _length;

    internal long Length { get { lock (_sync) return _length; } }

    internal void Append(ReadOnlySpan<byte> bytes)
    {
        lock (_sync)
        {
            while (!bytes.IsEmpty)
            {
                int count = Math.Min(bytes.Length, BlockSize - _partialLength);
                _partial.AppendData(bytes[..count]);
                _partialLength += count;
                _length += count;
                bytes = bytes[count..];
                if (_partialLength == BlockSize)
                {
                    _completeBlocks.Add(Convert.ToHexString(_partial.GetHashAndReset()));
                    _partialLength = 0;
                }
            }
        }
    }

    internal (long Length, List<string> Hashes) Snapshot()
    {
        lock (_sync)
        {
            var hashes = new List<string>(_completeBlocks);
            if (_partialLength > 0) hashes.Add(Convert.ToHexString(_partial.GetCurrentHash()));
            return (_length, hashes);
        }
    }

    internal static LocalDownloadIntegrity ReadVerifiedPrefix(SafeFileHandle handle, long start, long length,
        IReadOnlyList<string>? expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = new LocalDownloadIntegrity();
        if (length == 0) return result;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        try
        {
            long offset = 0;
            while (offset < length)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(BlockSize, length - offset);
                if (!TryReadBlock(handle, start + offset, buffer.AsSpan(0, count), token)) return result;
                if (expected != null)
                {
                    string hash = Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, count)));
                    if (offset / BlockSize >= expected.Count || !string.Equals(hash, expected[(int)(offset / BlockSize)], StringComparison.OrdinalIgnoreCase))
                        return result;
                    if (count == BlockSize)
                    {
                        result._completeBlocks.Add(hash);
                        result._length += count;
                    }
                    else result.Append(buffer.AsSpan(0, count));
                }
                else result.Append(buffer.AsSpan(0, count));
                offset += count;
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool TryReadBlock(SafeFileHandle handle, long offset, Span<byte> remaining, CancellationToken token)
    {
        while (!remaining.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int received = RandomAccess.Read(handle, remaining, offset);
            if (received == 0) return false;
            remaining = remaining[received..];
            offset += received;
        }
        return true;
    }

    internal async Task FlushAndVerifyAsync(FileStream file, long length, CancellationToken token)
    {
        await file.FlushAsync(token).ConfigureAwait(false);
        var handle = file.SafeFileHandle;
        if (length < 1024 * 1024)
        {
            file.Flush(flushToDisk: true);
            VerifyFile(handle, 0, token);
        }
        else
        {
            // All writes have finished and the open handle excludes other writers.
            // Both the durable flush and the full readback must finish before publication or close.
            var flush = Task.Run(() => RandomAccess.FlushToDisk(handle));
            try { VerifyFile(handle, 0, token); }
            finally { await flush.ConfigureAwait(false); }
        }
        if (file.Length != length) throw new InvalidDataException("Downloaded file length changed.");
    }

    internal void VerifyFile(SafeFileHandle handle, long start, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        VerificationFileIo.LowerPriority(handle);
        var snapshot = Snapshot();
        void CheckBlock(int index)
        {
            long offset = (long)index * BlockSize;
            int count = (int)Math.Min(BlockSize, snapshot.Length - offset);
            var buffer = ArrayPool<byte>.Shared.Rent(count);
            try
            {
                var bytes = buffer.AsSpan(0, count);
                if (!TryReadBlock(handle, start + offset, bytes, token) ||
                    Convert.ToHexString(SHA256.HashData(bytes)) != snapshot.Hashes[index])
                    throw new InvalidDataException("Downloaded bytes changed after being written.");
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        int blocks = snapshot.Hashes.Count;
        int workers = Math.Clamp(Environment.ProcessorCount / 4, 1, 3);
        // Concurrent downloads already verify in parallel. Give extra workers to at most one file.
        if (blocks < 4 || workers == 1 || !ParallelVerification.Wait(0))
        {
            for (int i = 0; i < blocks; i++) CheckBlock(i);
            return;
        }

        // Only final verification can run out of order. Resume still requires a contiguous prefix.
        try
        {
            Parallel.For(0, blocks, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = workers }, CheckBlock);
        }
        catch (AggregateException ex)
        {
            token.ThrowIfCancellationRequested();
            ExceptionDispatchInfo.Throw(ex.Flatten().InnerExceptions[0]);
        }
        finally { ParallelVerification.Release(); }
    }

    public void Dispose() => _partial.Dispose();
}
