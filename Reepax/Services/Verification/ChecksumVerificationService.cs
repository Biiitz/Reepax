using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Common.Rar;
using Reepax.Models;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Reepax.Services.Storage;

namespace Reepax.Services.Verification;

public class ChecksumVerificationResult
{
    public bool IsValid { get; set; }
    public string? ErrorMessage { get; set; }
    public DownloadFailure? FailureDetails { get; set; }
    public string? CalculatedChecksum { get; set; }
    public string? Algorithm { get; set; }

    public static ChecksumVerificationResult Success(string? checksum = null, string? algorithm = null) =>
        new() { IsValid = true, CalculatedChecksum = checksum, Algorithm = algorithm };

    public static ChecksumVerificationResult Failure(string errorMessage) =>
        new() { IsValid = false, ErrorMessage = errorMessage };

    public static ChecksumVerificationResult Failure(DownloadFailure failure) =>
        new() { IsValid = false, ErrorMessage = failure.Message, FailureDetails = failure };
}

public class ChecksumVerificationService
{
    private static readonly Lazy<ChecksumVerificationService> _instance = new(() => new ChecksumVerificationService());
    public static ChecksumVerificationService Instance => _instance.Value;

    private readonly Func<string, Stream> _openHashStream;

    public ChecksumVerificationService()
        : this(static path => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
    {
    }

    internal ChecksumVerificationService(Func<string, Stream> openHashStream)
    {
        _openHashStream = openHashStream ?? throw new ArgumentNullException(nameof(openHashStream));
    }

    public async Task<ChecksumVerificationResult> VerifyFileIntegrityAsync(DownloadItem item, CancellationToken cancellationToken = default)
    {
        if (item == null)
            return ChecksumVerificationResult.Failure(new DownloadFailure());

        var filePath = item.SaveFilePath;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return ChecksumVerificationResult.Failure(new DownloadFailure { Kind = DownloadFailureKind.MissingFile });

        return await Task.Run(async () =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fileInfo = new FileInfo(filePath);

                // 1. Check non-empty file
                if (fileInfo.Length == 0)
                {
                    return ChecksumVerificationResult.Failure(new DownloadFailure { Kind = DownloadFailureKind.EmptyFile });
                }

                // 2. Check total byte size match against server header if known
                if (item.TotalBytes > 0 && fileInfo.Length != item.TotalBytes)
                {
                    return ChecksumVerificationResult.Failure(new DownloadFailure
                        { Kind = DownloadFailureKind.SizeMismatch, ExpectedBytes = item.TotalBytes, ActualBytes = fileInfo.Length });
                }

                // 3. Detect HTML error pages downloaded instead of binary archive parts (e.g. Cloudflare / 404 / 403)
                if (IsHtmlErrorPage(filePath))
                {
                    return ChecksumVerificationResult.Failure(new DownloadFailure { Kind = DownloadFailureKind.HtmlResponse });
                }

                cancellationToken.ThrowIfCancellationRequested();

                // 4. Validate expected checksum if present
                if (!string.IsNullOrWhiteSpace(item.ExpectedChecksum))
                {
                    var check = await CompareExpectedChecksumAsync(filePath, item.ExpectedChecksum, cancellationToken).ConfigureAwait(false);
                    if (!check.Matches)
                    {
                        return ChecksumVerificationResult.Failure(new DownloadFailure { Kind = DownloadFailureKind.ChecksumMismatch });
                    }

                    return ChecksumVerificationResult.Success(check.Actual, check.Algorithm);
                }

                // Inspect available headers; continuation parts may not contain archive headers.
                if (ArchiveExtractionService.Instance.IsArchiveFile(filePath))
                {
                    if (ArchiveExtractionService.Instance.IsPrimaryArchivePart(filePath))
                    {
                        if (!ValidateArchiveStructure(filePath, out var structureError, cancellationToken))
                        {
                            return ChecksumVerificationResult.Failure(new DownloadFailure { Kind = DownloadFailureKind.InvalidArchive });
                        }
                    }
                }

                // A local fingerprint does not prove agreement with an original checksum.
                cancellationToken.ThrowIfCancellationRequested();
                var sha256 = await CalculateHashAsync(filePath, SHA256.Create(), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return ChecksumVerificationResult.Success(sha256, "SHA256");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLogger.Error("[ChecksumVerifier] Unexpected verification failure", ex);
                return ChecksumVerificationResult.Failure(DownloadFailure.FromException(ex));
            }
        }, cancellationToken);
    }

    public bool IsHtmlErrorPage(string filePath, string? intendedFileName = null)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[Math.Min(2048, stream.Length)];
            int bytesRead = stream.Read(buffer, 0, buffer.Length);
            if (bytesRead == 0) return false;

            var text = Encoding.UTF8.GetString(buffer, 0, bytesRead).TrimStart();
            var ext = Path.GetExtension(intendedFileName ?? filePath).ToLowerInvariant();

            bool isLegitHtmlExt = ext is ".html" or ".htm" or ".xhtml";
            bool isLegitXmlExt = ext is ".xml" or ".svg";

            // If it's a valid HTML file intentionally downloaded, only flag if it contains error signatures
            if (isLegitHtmlExt)
            {
                return ContainsHtmlErrorSignature(text);
            }

            // If it's a valid XML/SVG file intentionally downloaded, only flag if it contains explicit error responses
            if (isLegitXmlExt)
            {
                return ContainsXmlErrorSignature(text) || ContainsHtmlErrorSignature(text);
            }

            // For binary/archive/media/executable/other files:
            // Flag if the server returned an HTML page or XML error instead of the requested binary
            bool hasHtmlTagStart = text.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) ||
                                   text.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
                                   text.StartsWith("<head", StringComparison.OrdinalIgnoreCase);

            if (hasHtmlTagStart)
            {
                return true;
            }

            if (ArchiveExtractionService.Instance.IsArchiveFile(filePath) && (ContainsHtmlErrorSignature(text) || ContainsXmlErrorSignature(text)))
            {
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool ContainsHtmlErrorSignature(string text)
    {
        return text.Contains("<title>404 Not Found</title>", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("<title>403 Forbidden</title>", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("<title>Access Denied</title>", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("<title>500 Internal Server Error</title>", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("<title>502 Bad Gateway</title>", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("<title>503 Service Unavailable</title>", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("<title>Just a moment...</title>", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("<title>Attention Required! | Cloudflare</title>", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("cf-error-details", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("ddos-guard", StringComparison.OrdinalIgnoreCase) ||
               (text.Contains("cloudflare", StringComparison.OrdinalIgnoreCase) && text.Contains("error", StringComparison.OrdinalIgnoreCase));
    }

    private static bool ContainsXmlErrorSignature(string text)
    {
        return (text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) || text.StartsWith("<Error", StringComparison.OrdinalIgnoreCase)) &&
               (text.Contains("<Error><Code>", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("<Error><Message>", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("<ErrorCode>", StringComparison.OrdinalIgnoreCase));
    }

    public bool ValidateArchiveStructure(string filePath, out string? error)
        => ValidateArchiveStructure(filePath, out error, CancellationToken.None);

    private bool ValidateArchiveStructure(string filePath, out string? error, CancellationToken cancellationToken)
    {
        error = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ext = Path.GetExtension(filePath).ToLowerInvariant();

            // ZIP archive structure test
            if (ext == ".zip")
            {
                using var zip = ZipFile.OpenRead(filePath);
                // Enumerate the central directory; empty archives may contain comments or a prefix.
                _ = zip.Entries.Count;
                cancellationToken.ThrowIfCancellationRequested();
                return true;
            }

            // RAR, 7Z, TAR, GZ, ISO, CAB structure test via SharpCompress
            using var archive = ArchiveFactory.OpenArchive(filePath);
            if (archive == null)
            {
                error = Loc.Get("Validation_ArchiveFormatUnreadable");
                return false;
            }

            // Inspect headers without decompressing archive contents.
            try
            {
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _ = entry.Key;
                    if (archive.Type == ArchiveType.Rar && !entry.IsComplete &&
                        archive.Volumes.OfType<RarVolume>().Any(volume => volume.IsMultiVolume))
                    {
                        // Size needs the final volume, but later headers still need validation.
                        continue;
                    }
                    _ = entry.Size;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (SharpCompress.Common.CryptographicException) when (
                (archive.Type is ArchiveType.Rar or ArchiveType.SevenZip) && archive.ReaderOptions.Password == null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AppLogger.Info("[ChecksumVerifier] Encrypted archive headers require a password; structure check deferred.");
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            error = Loc.Get("DownloadFailure_Archive");
            return false;
        }
    }

    internal async Task VerifyExpectedChecksumAsync(string path, string expected, CancellationToken token)
    {
        var check = await CompareExpectedChecksumAsync(path, expected, token).ConfigureAwait(false);
        if (!check.Matches)
            throw new InvalidDataException(Loc.Format("Validation_ChecksumMismatch", check.Algorithm, check.Expected, check.Actual));
    }

    internal async Task<bool> MatchesExpectedChecksumAsync(string path, string expected, CancellationToken token) =>
        (await CompareExpectedChecksumAsync(path, expected, token).ConfigureAwait(false)).Matches;

    private async Task<(bool Matches, string Expected, string Actual, string Algorithm)> CompareExpectedChecksumAsync(
        string path, string expected, CancellationToken token)
    {
        string normalized = NormalizeChecksum(expected);
        var (actual, algorithm) = await CalculateChecksumForExpectedAsync(path, normalized, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return (string.Equals(actual, normalized, StringComparison.OrdinalIgnoreCase), normalized, actual, algorithm);
    }

    public static string NormalizeChecksum(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var clean = raw.Trim().Trim('[', ']', '(', ')', '"', '\'');
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"(?i)^(?:sha256|sha1|md5|crc32|sha-256|sha-1|urn:sha256:|0x)\s*[:=]?\s*", "");
        return clean.Trim().ToLowerInvariant();
    }

    public (string Hash, string Algorithm) CalculateChecksumForExpected(string filePath, string expected)
    {
        var cleanExpected = NormalizeChecksum(expected);
        if (cleanExpected.Length == 64)
        {
            return (CalculateSha256(filePath), "SHA256");
        }
        if (cleanExpected.Length == 40)
        {
            return (CalculateSha1(filePath), "SHA1");
        }
        if (cleanExpected.Length == 32)
        {
            return (CalculateMd5(filePath), "MD5");
        }
        if (cleanExpected.Length == 8)
        {
            return (CalculateCrc32Hex(filePath), "CRC32");
        }

        // Default to SHA256
        return (CalculateSha256(filePath), "SHA256");
    }

    private async Task<(string Hash, string Algorithm)> CalculateChecksumForExpectedAsync(string filePath, string expected, CancellationToken cancellationToken)
    {
        var cleanExpected = NormalizeChecksum(expected);
        return cleanExpected.Length switch
        {
            40 => (await CalculateHashAsync(filePath, SHA1.Create(), cancellationToken).ConfigureAwait(false), "SHA1"),
            32 => (await CalculateHashAsync(filePath, MD5.Create(), cancellationToken).ConfigureAwait(false), "MD5"),
            8 => (await CalculateCrc32HexAsync(filePath, cancellationToken).ConfigureAwait(false), "CRC32"),
            _ => (await CalculateHashAsync(filePath, SHA256.Create(), cancellationToken).ConfigureAwait(false), "SHA256")
        };
    }

    private async Task<string> CalculateHashAsync(string filePath, HashAlgorithm algorithm, CancellationToken cancellationToken)
    {
        using (algorithm)
        using (var stream = _openHashStream(filePath))
        {
            VerificationFileIo.LowerPriority(stream);
            if (stream is not FileStream || stream.Length < 1024 * 1024)
                return Convert.ToHexStringLower(await algorithm.ComputeHashAsync(stream, cancellationToken).ConfigureAwait(false));

            // Read large parts in bounded blocks, preserving short reads and cancellation.
            const int blockSize = 256 * 1024;
            var buffer = ArrayPool<byte>.Shared.Rent(blockSize);
            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int count = await stream.ReadAsync(buffer.AsMemory(0, blockSize), cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (count == 0) break;
                    algorithm.TransformBlock(buffer, 0, count, null, 0);
                }
                algorithm.TransformFinalBlock([], 0, 0);
                return Convert.ToHexStringLower(algorithm.Hash!);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
    }

    private async Task<string> CalculateCrc32HexAsync(string filePath, CancellationToken cancellationToken)
    {
        uint crc = 0xFFFFFFFF;
        using var stream = _openHashStream(filePath);
        VerificationFileIo.LowerPriority(stream);
        var buffer = new byte[64 * 1024];
        int bytesRead;
        while ((bytesRead = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            crc = Crc32.Update(crc, buffer.AsSpan(0, bytesRead));
        }
        return (~crc).ToString("x8");
    }

    public string CalculateSha256(string filePath)
    {
        using var sha256 = SHA256.Create();
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        VerificationFileIo.LowerPriority(stream);
        var hashBytes = sha256.ComputeHash(stream);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    public string CalculateSha1(string filePath)
    {
        using var sha1 = SHA1.Create();
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        VerificationFileIo.LowerPriority(stream);
        var hashBytes = sha1.ComputeHash(stream);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    public string CalculateMd5(string filePath)
    {
        using var md5 = MD5.Create();
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        VerificationFileIo.LowerPriority(stream);
        var hashBytes = md5.ComputeHash(stream);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    public string CalculateCrc32Hex(string filePath)
    {
        uint crc = CalculateCrc32(filePath);
        return crc.ToString("x8");
    }

    public uint CalculateCrc32(string filePath)
    {
        uint crc = 0xFFFFFFFF;
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        VerificationFileIo.LowerPriority(stream);
        var buffer = new byte[64 * 1024];
        int bytesRead;
        while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            crc = Crc32.Update(crc, buffer.AsSpan(0, bytesRead));
        }

        return ~crc;
    }
}
