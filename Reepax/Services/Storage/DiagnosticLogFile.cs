using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Reepax.Services.Download;

namespace Reepax.Services.Storage;

// The log directory can also contain downloads. Keep ownership outside the text format,
// bound to the exact file, path and bytes. A missing or unreadable stream proves nothing.
internal static class DiagnosticLogFile
{
    private const string Marker = ":Reepax.Log.v1";
    private static readonly IncrementalHash Content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private static RejectedDownloadFiles.Identity? _lastWrite;

    internal static bool IsLogName(string name)
    {
        if (name == "crash.log") return true;
        const string daily = "reepax_", fallback = "reepax_fallback_";
        string prefix = name.StartsWith(fallback, StringComparison.Ordinal) ? fallback : daily;
        return name.Length == prefix.Length + 14 && name.StartsWith(prefix, StringComparison.Ordinal) &&
            name.EndsWith(".log", StringComparison.Ordinal) &&
            DateOnly.TryParseExact(name.AsSpan(prefix.Length, 10), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    private static byte[] Tag(string path, RejectedDownloadFiles.Identity file, long length, byte[] digest)
    {
        string owner = FormattableString.Invariant($"{Path.GetFullPath(path).ToUpperInvariant()}|{file.Volume}|{file.Index}|{file.Created}|{length}|{Convert.ToHexString(digest)}");
        return SHA256.HashData(Encoding.UTF8.GetBytes(owner));
    }

    internal static bool Append(string path, string content, bool flushToDisk)
    {
        path = Path.GetFullPath(path);
        var directory = new DirectoryInfo(Path.GetDirectoryName(path)!);
        if (CrashLogService.HasLinkedDirectory(directory)) return false;
        if (!directory.Exists) directory.Create();
        lock (Content)
        {
            if (!AppendCore(path, content, flushToDisk)) return false;
            // Windows publishes the final write time when the handles close.
            _lastWrite = RejectedDownloadFiles.CaptureIdentity(path);
            return true;
        }
    }

    private static bool AppendCore(string path, string content, bool flushToDisk)
    {
        bool exists = File.Exists(path);
        using var stream = exists ? RelocationFileAccess.OpenForUpdate(path)
            : new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        var file = RejectedDownloadFiles.ReadIdentity(stream.SafeFileHandle, requireSingleLink: true);
        if (file == null) return false;
        if (exists && !File.Exists(path + Marker)) return false;
        using var marker = new FileStream(path + Marker, exists ? FileMode.Open : FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None);
        if (exists)
        {
            if (marker.Length != SHA256.HashSizeInBytes) return false;
            Span<byte> expected = stackalloc byte[SHA256.HashSizeInBytes];
            marker.ReadExactly(expected);
            // Reuse the running digest across batches of the same log.
            if (_lastWrite != file || !expected.SequenceEqual(Tag(path, file, stream.Length, Content.GetCurrentHash())))
            {
                Content.GetHashAndReset();
                byte[] buffer = new byte[16384];
                int count;
                while ((count = stream.Read(buffer)) > 0) Content.AppendData(buffer, 0, count);
                if (!expected.SequenceEqual(Tag(path, file, stream.Length, Content.GetCurrentHash()))) return false;
            }
            stream.Seek(0, SeekOrigin.End);
        }
        else
        {
            Content.GetHashAndReset();
            stream.Write(Encoding.UTF8.Preamble);
            Content.AppendData(Encoding.UTF8.Preamble);
        }

        byte[] data = Encoding.UTF8.GetBytes(content);
        stream.Write(data);
        Content.AppendData(data);
        stream.Flush(flushToDisk);
        marker.Position = 0;
        marker.Write(Tag(path, file, stream.Length, Content.GetCurrentHash()));
        marker.Flush(flushToDisk);
        return true;
    }

    internal static bool TryDelete(string path, Func<string, bool> isReserved)
    {
        try
        {
            if (CrashLogService.HasLinkedDirectory(new DirectoryInfo(Path.GetDirectoryName(path)!)) ||
                !File.Exists(path + Marker) || isReserved(path)) return false;
            using var source = RelocationFileAccess.OpenSource(path);
            if (!source.CanDelete) return false;
            var stream = source.Stream;
            var file = RejectedDownloadFiles.ReadIdentity(stream.SafeFileHandle, requireSingleLink: true);
            if (file == null) return false;
            using var marker = new FileStream(path + Marker, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (marker.Length != SHA256.HashSizeInBytes) return false;
            Span<byte> expected = stackalloc byte[SHA256.HashSizeInBytes];
            marker.ReadExactly(expected);
            return expected.SequenceEqual(Tag(path, file, stream.Length, SHA256.HashData(stream))) && source.TryDelete();
        }
        catch { return false; } // Preserve unavailable files for a later retry.
    }
}
