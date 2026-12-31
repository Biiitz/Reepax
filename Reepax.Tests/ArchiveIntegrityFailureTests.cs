using System;
using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using SharpCompress.Archives;
using SharpCompress.Readers;
using Xunit;

namespace Reepax.Tests;

public sealed class ArchiveIntegrityFailureTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ArchiveIntegrity_").FullName;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SolidRar_RepeatsAcrossWindowBoundariesAndRejectsBadFileCrc(bool lowResource, bool wrongCrc)
    {
        // Four files sharing a 1 MiB RAR5 dictionary, with repeat distances 1, 4, 251 and 3.
        using var sample = typeof(ArchiveIntegrityFailureTests).Assembly
            .GetManifestResourceStream("Reepax.Tests.Fixtures.DecoderArchives.boundary.rar")!;
        byte[] archive = new byte[sample.Length];
        sample.ReadExactly(archive);
        if (wrongCrc)
        {
            // Change c.bin's data CRC and keep the header CRC valid.
            archive[225] ^= 1;
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(206), 0x4041A99F);
        }

        string path = Path.Combine(_root, "sample.rar");
        File.WriteAllBytes(path, archive);
        string target = Directory.CreateDirectory(Path.Combine(_root, "result")).FullName;
        string first = Path.Combine(target, "a.bin");
        byte[] previous = [2, 4, 6];
        File.WriteAllBytes(first, previous);
        var progress = new List<double>();
        bool result = await ArchiveExtractionService.Instance.ExtractArchiveAsync(path, target,
            lowResourceMode: lowResource, progressCallback: progress.Add);
        Assert.Equal(!wrongCrc, result);
        Assert.Equal(archive, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetDirectories(target, ".archive-work-*"));
        if (wrongCrc)
        {
            Assert.DoesNotContain(100.0, progress);
            Assert.Equal(previous, File.ReadAllBytes(first));
            Assert.Single(Directory.GetFileSystemEntries(target));
            return;
        }
        Assert.Equal(100.0, progress.Last());
        Assert.Equal(4, Directory.GetFiles(target).Length);
        CheckPattern("a.bin", "K"u8, 82011);
        CheckPattern("b.bin", "ABCD"u8, 450003);
        CheckPattern("c.bin", Enumerable.Range(0, 251).Select(i => (byte)i).ToArray(), 13739);
        CheckPattern("d.bin", "123"u8, 10031);

        void CheckPattern(string name, ReadOnlySpan<byte> pattern, int repetitions)
        {
            byte[] expected = new byte[pattern.Length * repetitions];
            for (int i = 0; i < expected.Length; i += pattern.Length) pattern.CopyTo(expected.AsSpan(i));
            Assert.Equal(expected, File.ReadAllBytes(Path.Combine(target, name)));
        }
    }

    [Fact]
    public async Task SolidSevenZip_StreamlessFileDoesNotRequirePasswordOrDisableSequentialReading()
    {
        // A 7z with three LZMA files, a streamless empty file and two directories.
        byte[] archive = Convert.FromBase64String(
            "N3q8ryccAAPgFRJz1AAAAAAAAAAiAAAAAAAAAAoK03oANBlJ7o3emxzzbOfz1X8fVBmFyv//+4VQAAAAgTMHrg/PpC64D+vq" +
            "ngENYgON00xCPw531WVH0JZyNC/WUkneBNqyY61a6xpkPRSFdBXgDqpEzOQiN5C8iByuZekARQbtkqa4/gZrcEHl2yyAqcuH" +
            "Til+UFGBcDjdnJC5SDdP8TgZfF2bxHdqIut254q4wRL8U6xSP2Tu0R2iU1qO8AaLs3N5JYuDhK8U45SIaTKGDPjt9txu4PF" +
            "VJ/VqC+PTuQBKppYAmP+oUGguyKOSL///w+DAABcGGgEJgLoABwsBAAEjAwEBBV0AAIAADIGoCgFz158IAAA=");
        string path = Path.Combine(_root, "layout.7z");
        File.WriteAllBytes(path, archive);
        Assert.True(ArchiveExtractionService.TryTestArchivePassword(path, null, out bool encrypted));
        Assert.False(encrypted);
        using (var source = ArchiveFactory.OpenArchive(path, new ReaderOptions()))
        {
            var empty = Assert.Single(source.Entries, entry => !entry.IsDirectory && entry.Size == 0);
            Assert.False(empty.IsEncrypted);
            Assert.Equal(SharpCompress.Common.CompressionType.None, empty.CompressionType);
            using var reader = ArchiveEntryDecoder.OpenSolidReader(source, source.Entries.Where(e => !e.IsDirectory).ToList());
            Assert.NotNull(reader);
        }
        string target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        Assert.True(await ArchiveExtractionService.Instance.ExtractArchiveAsync(path, target));
        Assert.Equal("hello\r\n"u8.ToArray(), File.ReadAllBytes(Path.Combine(target, "layout", "file.txt")));
        Assert.Equal("One\r\n"u8.ToArray(), File.ReadAllBytes(Path.Combine(target, "layout", "sub", "one.txt")));
        Assert.Equal("Two\r\n"u8.ToArray(), File.ReadAllBytes(Path.Combine(target, "layout", "sub", "two.txt")));
        Assert.Empty(File.ReadAllBytes(Path.Combine(target, "layout", "empty.bin")));
    }

    // One LZMA2 block with three repeated-byte files and an empty entry between them.
    private static byte[] SolidSample() => Convert.FromBase64String(
            "N3q8ryccAAT+kP8DVgAAAAAAAADLAAAAAAAAANXZRVzgu38ATl0AIO/7v/6jsV7l+D+yqiZV+GhwQXAVD439HkwbikK3GfRp" +
            "GHGuZiOGvTlCFaeYUfkq34Tnab+8efilpZgncc8SZytW7zxyZNDTFieYImUAAAEEBgABCVYABwsBAAEhIQEQDMCAuwAIDQQJ" +
            "pxAAwCBOCgHtyEM8AAAAAMynlGSS0stIAAAFBBFZAG8AbgBlAC4AYgBpAG4AAABzAHUAYgAvAGUAbQBwAHQAeQAuAGIAaQBu" +
            "AAAAcwB1AGIALwB0AHcAbwAuAGIAaQBuAAAAdABoAHIAZQBlAC4AYgBpAG4AAAAUIgEAEM4y06KY3QEQ9TLTopjdARD1MtOi" +
            "mN0BMBwz06KY3QEVEgEAIICAgSCAgIEggICBIICAgQAA");

    [Fact]
    public async Task CorruptStoredZip_StatusOnlyCallerDoesNotReceivePrematureCompletion()
    {
        string path = Path.Combine(_root, "stored.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var entry = zip.CreateEntry("data.bin", CompressionLevel.NoCompression).Open())
            entry.Write("sample content"u8);
        byte[] archive = File.ReadAllBytes(path);
        int data = archive.AsSpan().IndexOf("sample content"u8);
        Assert.True(data > 0);
        archive[data] ^= 1;
        File.WriteAllBytes(path, archive);
        var messages = new List<string>();
        Assert.False(await ArchiveExtractionService.Instance.ExtractArchiveAsync(path, _root, messages.Add));
        Assert.Contains(Loc.Format("Status_ExtractingProgress", 0.0.ToString("0.00")), messages);
        Assert.DoesNotContain(Loc.Format("Status_ExtractingProgress", 100.0.ToString("0.00")), messages);
        Assert.DoesNotContain(Loc.Get("Status_ExtractionCompleted"), messages);
        Assert.False(File.Exists(Path.Combine(_root, "data.bin")));
    }

    [Fact]
    public void SolidSevenZip_StopsTheSharedReaderOnCancellation()
    {
        using var source = new MemoryStream(SolidSample());
        using var archive = ArchiveFactory.OpenArchive(source, new ReaderOptions());
        var files = archive.Entries.ToList();
        using var reader = ArchiveEntryDecoder.OpenSolidReader(archive, files);
        Assert.NotNull(reader);
        using var output = new ArchiveEntryOutputStream(Stream.Null, _ => throw new OperationCanceledException());
        var first = ArchiveEntryDecoder.ReadSolidFiles(reader, files).First();
        Assert.Throws<OperationCanceledException>(() => ArchiveEntryDecoder.WriteWithCrc(first, output, reader));
        Assert.True(reader.Cancelled);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SolidSevenZip_PreservesEntryBoundariesAndRejectsBadMiddleCrc(bool lowResource, bool wrongCrc)
    {
        byte[] archive = SolidSample();
        if (wrongCrc)
        {
            // Change only two.bin's CRC and keep both 7z header checksums valid.
            archive[160] ^= 1;
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(28), 0xFCAC6F96);
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(8), 0x12E70EC2);
        }
        string path = Path.Combine(_root, "sample.7z");
        File.WriteAllBytes(path, archive);
        string target = Directory.CreateDirectory(Path.Combine(_root, "result")).FullName;
        string first = Path.Combine(target, "one.bin");
        byte[] original = [9, 8, 7];
        File.WriteAllBytes(first, original);
        var progress = new List<double>();
        bool result = await ArchiveExtractionService.Instance.ExtractArchiveAsync(path, target,
            lowResourceMode: lowResource, progressCallback: progress.Add);
        Assert.Equal(!wrongCrc, result);
        Assert.Equal(archive, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetDirectories(target, ".archive-work-*"));
        if (wrongCrc)
        {
            Assert.DoesNotContain(100.0, progress);
            Assert.Equal(original, File.ReadAllBytes(first));
            Assert.Single(Directory.GetFileSystemEntries(target));
            return;
        }
        Assert.Equal(100.0, progress.Last());
        Assert.Equal(Enumerable.Repeat((byte)'A', 10000).ToArray(), File.ReadAllBytes(first));
        Assert.Empty(File.ReadAllBytes(Path.Combine(target, "sub", "empty.bin")));
        Assert.Equal(Enumerable.Repeat((byte)'B', 20000).ToArray(), File.ReadAllBytes(Path.Combine(target, "sub", "two.bin")));
        Assert.Equal(Enumerable.Repeat((byte)'C', 18000).ToArray(), File.ReadAllBytes(Path.Combine(target, "three.bin")));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("wrong-crc")]
    [InlineData("zero-crc")]
    [InlineData("short-size")]
    public async Task Deflate_ValidatesDecodedBytesBeforePublication(string variant)
    {
        byte[] payload = new byte[1024 * 1024 + 15];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 239);
        string path = Path.Combine(_root, "sample.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var stream = zip.CreateEntry("assets.bin", CompressionLevel.SmallestSize).Open())
            stream.Write(payload);
        var archive = File.ReadAllBytes(path);
        Assert.True(archive.Length < payload.Length / 100);
        int directory = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(archive.Length - 6)));
        if (variant == "short-size")
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(directory + 24), (uint)payload.Length - 1);
        if (variant.EndsWith("-crc", StringComparison.Ordinal))
        {
            uint crc = variant == "zero-crc" ? 0u : 42u;
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(14), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(directory + 16), crc);
        }
        File.WriteAllBytes(path, archive);
        string target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        string output = Path.Combine(target, "assets.bin");
        byte[] original = [4, 5, 6];
        File.WriteAllBytes(output, original);
        var progress = new List<double>();
        bool result = await ArchiveExtractionService.Instance.ExtractArchiveAsync(path, target,
            lowResourceMode: false, progressCallback: progress.Add);
        Assert.Equal(variant == "valid", result);
        Assert.Equal(result, progress.Contains(100.0));
        Assert.Equal(result ? payload : original, File.ReadAllBytes(output));
        Assert.Empty(Directory.GetDirectories(target, ".archive-work-*"));
    }

    [Theory]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.NoCompression)]
    public void Zip_CombinesShortReadsAndPreservesFinalPartialBlock(CompressionLevel compression)
    {
        int block = ArchiveEntryDecoder.BufferSize;
        var data = new byte[2 * block + 37];
        new Random(41).NextBytes(data);
        Array.Clear(data, block / 2, block);
        using var source = new MemoryStream();
        using (var zip = new ZipArchive(source, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry("assets.bin", compression).Open())
            entry.Write(data);
        source.Position = 0;
        using var archive = ArchiveFactory.OpenArchive(source, new ReaderOptions { Providers = ArchiveEntryDecoder.ZipProviders });
        var file = Assert.Single(archive.Entries);
        Assert.True(ArchiveEntryDecoder.CanDecodeWithCrc(file));
        var writes = new List<int>();
        using var destination = new MemoryStream();
        using var output = new ArchiveEntryOutputStream(destination, writes.Add);
        ArchiveEntryDecoder.WriteWithCrc(file, output, null);
        Assert.Equal(new[] { block, block, 37 }, writes);
        Assert.Equal(data, destination.ToArray());
    }

    [Theory]
    [InlineData("changed-byte")]
    [InlineData("truncated")]
    [InlineData("wrong-length")]
    [InlineData("duplicate")]
    [InlineData("case-collision")]
    [InlineData("traversal")]
    public async Task InvalidArchive_NeverPublishesOrReportsComplete(string fault)
    {
        string archivePath = Path.Combine(_root, "archive.zip");
        string target = Path.Combine(_root, "output");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "payload.txt"), "original");
        byte[] payload = Encoding.UTF8.GetBytes("sample bytes for exact archive verification");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            using (var output = archive.CreateEntry("payload.txt", CompressionLevel.NoCompression).Open()) output.Write(payload);
            if (fault is "duplicate" or "case-collision" or "traversal")
            {
                string name = fault == "duplicate" ? "payload.txt" : fault == "case-collision" ? "PAYLOAD.txt" : "../outside.txt";
                using var output = archive.CreateEntry(name).Open();
                output.Write(payload);
            }
        }
        byte[] bytes = File.ReadAllBytes(archivePath);
        if (fault == "changed-byte") bytes[Array.IndexOf(bytes, payload[0], 40)] ^= 1;
        if (fault == "truncated") Array.Resize(ref bytes, bytes.Length - 12);
        if (fault == "wrong-length")
        {
            int central = Enumerable.Range(0, bytes.Length - 4).First(index => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index, 4)) == 0x02014b50);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + 24, 4), (uint)payload.Length + 1);
        }
        File.WriteAllBytes(archivePath, bytes);
        double progress = 0;
        bool result = await ArchiveExtractionService.Instance.ExtractArchiveAsync(archivePath, target, progressCallback: value => progress = value);
        Assert.False(result);
        Assert.True(progress < 100);
        Assert.Equal("original", File.ReadAllText(Path.Combine(target, "payload.txt")));
        Assert.False(File.Exists(Path.Combine(_root, "outside.txt")));
        Assert.True(File.Exists(archivePath));
        Assert.Empty(Directory.GetDirectories(target, ".archive-work-*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("zip")]
    [InlineData("tar")]
    public async Task ValidArchive_PreservesEmptyFilesAndDirectories(string format)
    {
        string archivePath = Path.Combine(_root, "archive." + format);
        string target = Path.Combine(_root, "output");
        if (format == "zip")
        {
            using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
            archive.CreateEntry("empty/directory/");
            archive.CreateEntry("empty-file.txt");
            using var writer = new StreamWriter(archive.CreateEntry("payload.txt").Open());
            writer.Write("exact content");
        }
        else
        {
            using var archive = new TarWriter(File.Create(archivePath));
            archive.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "."));
            archive.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./empty/directory/"));
            archive.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./empty-file.txt") { DataStream = new MemoryStream() });
            archive.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./payload.txt") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes("exact content")) });
        }
        Assert.True(await ArchiveExtractionService.Instance.ExtractArchiveAsync(archivePath, target));
        Assert.True(Directory.Exists(Path.Combine(target, "empty", "directory")));
        Assert.Equal(0, new FileInfo(Path.Combine(target, "empty-file.txt")).Length);
        Assert.Equal("exact content", File.ReadAllText(Path.Combine(target, "payload.txt")));
        Assert.Empty(Directory.GetDirectories(target, ".archive-work-*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("bytes")]
    [InlineData("short")]
    [InlineData("extra")]
    [InlineData("cancel")]
    public void ExtractedFileReadBack_DetectsWriteDamageOrCancellation(string fault)
    {
        string path = Path.Combine(_root, "written.bin");
        using var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var output = new ArchiveEntryOutputStream(file, _ => { });
        output.Write(new byte[] { 1, 2, 3, 4 });
        if (fault == "bytes") { file.Position = 1; file.WriteByte(9); }
        if (fault == "short") file.SetLength(3);
        if (fault == "extra") file.WriteByte(9);
        file.Flush(flushToDisk: true);
        using var cancellation = new CancellationTokenSource();
        if (fault == "cancel") cancellation.Cancel();
        if (fault == "cancel")
            Assert.ThrowsAny<OperationCanceledException>(() => output.VerifyWrittenBytes(file.SafeFileHandle, cancellation.Token));
        else
            Assert.Throws<InvalidDataException>(() => output.VerifyWrittenBytes(file.SafeFileHandle, cancellation.Token));
    }

    [Fact]
    public void ArchiveDestination_SupportsAVolumeRootWithoutWritingToIt()
    {
        string volume = Path.GetPathRoot(_root)!;
        Assert.Equal(Path.Combine(volume, "payload.bin"), ArchiveExtractionService.GetSafeArchiveDestination(volume, "payload.bin"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
