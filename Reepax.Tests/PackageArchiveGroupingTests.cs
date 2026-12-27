using System.IO;
using System.IO.Compression;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Reepax.Services.Verification;
using Xunit;
using Xunit.Abstractions;

namespace Reepax.Tests;

public sealed class PackageArchiveGroupingTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(100)]
    [InlineData(200)]
    public void StandaloneZips_VisitEachCandidateOnce(int count)
    {
        var candidates = new CountingPaths(Enumerable.Range(0, count).Select(i => $"archive-{i:D3}.zip"));
        var sources = ArchiveExtractionService.Instance.GroupPackageArchiveSources(candidates);
        Assert.Equal(count, sources.Length);
        Assert.All(sources, source => Assert.Equal(source.Path, Assert.Single(source.Files)));
        output.WriteLine($"{count} standalone ZIPs: {candidates.Visits} candidate visits.");
        Assert.Equal(count, candidates.Visits);
    }

    [Fact]
    public void VolumeGroups_PreserveFormatsDirectoriesCaseAndPartOrder()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bundle.z10", "bundle.R02", "bundle.z02", "bundle.r00", "bundle.z01", "bundle.R01",
            "Bundle.zip", "BUNDLE.RAR", "bundle.txt", "bundle-extra.z01", "bundle-extra.r01", "orphan.z01",
            "solo.r03", "solo.R00",
            "voice.part002", "voice.part10.rar", "Voice.PART02.RAR", "voice.part01", "voice.part01.rar",
            "audio.7z.010", "audio.7z.002", "audio.7z.001", "audio.7z",
            "book.zip.002", "book.zip.001", "book.zip",
            "hybrid.part00.rar", "hybrid.part01.rar", "hybrid.part02.rar", "hybrid.part0002.rar",
            Path.Combine("Elsewhere", "Bundle.zip"), Path.Combine("elsewhere", "bundle.z03")
        };
        var service = ArchiveExtractionService.Instance;
        var sources = service.GroupPackageArchiveSources(paths);
        Assert.Equal(new[]
        {
            "Bundle.zip", "BUNDLE.RAR", "solo.R00", "voice.part01", "voice.part01.rar",
            "audio.7z.001", "audio.7z", "book.zip.001", "book.zip", "hybrid.part00.rar", "hybrid.part01.rar",
            Path.Combine("Elsewhere", "Bundle.zip")
        }, sources.Select(source => source.Path));
        AssertFiles("Bundle.zip", "bundle.z01", "bundle.z02", "bundle.z10");
        AssertFiles("BUNDLE.RAR", "bundle.r00", "bundle.R01", "bundle.R02");
        AssertFiles("solo.R00", "solo.r03");
        AssertFiles("voice.part01", "voice.part002");
        AssertFiles("voice.part01.rar", "Voice.PART02.RAR", "voice.part10.rar");
        AssertFiles("audio.7z.001", "audio.7z.002", "audio.7z.010");
        AssertFiles("audio.7z");
        AssertFiles("book.zip.001", "book.zip.002");
        AssertFiles("book.zip");
        AssertFiles("hybrid.part00.rar", "hybrid.part01.rar", "hybrid.part0002.rar", "hybrid.part02.rar");
        AssertFiles("hybrid.part01.rar", "hybrid.part00.rar", "hybrid.part0002.rar", "hybrid.part02.rar");
        AssertFiles(Path.Combine("Elsewhere", "Bundle.zip"), Path.Combine("elsewhere", "bundle.z03"));

        void AssertFiles(string primary, params string[] otherParts)
        {
            var source = Assert.Single(sources, source => source.Path == primary);
            Assert.Equal(new[] { primary }.Concat(otherParts), source.Files);
            var matches = service.CreateArchiveMatcher([primary]);
            foreach (string path in paths)
                Assert.Equal(service.ArePartOfSameArchive(primary, path), matches(path));
            Assert.Equal(paths.Where(candidate => service.ArePartOfSameArchive(primary, candidate))
                .OrderBy(candidate => candidate, StringComparer.OrdinalIgnoreCase),
                source.Files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void LoosePar2_MatchesOnlyExactArchivesAndTheirOwnVolumeFamilies()
    {
        var matches = ArchiveExtractionService.Instance.CreateArchiveMatcher(
            [@"Data\Book.ZIP", @"Data\sound.r00", @"Data\set.part01.rar", @"Data\clip.7z.001", @"Data\solo.tar"]);
        foreach (string path in new[] { @"data\BOOK.zip", @"DATA\book.z02", @"Data\sound.R03", @"data\SET.part2.rar",
                     @"Data\clip.7Z.002", @"DATA\SOLO.TAR" })
            Assert.True(matches(path), path);
        foreach (string path in new[] { @"Other\book.z02", @"Other\book.zip", @"Data\book.r01", @"Data\sound.rar",
                     @"Data\set.part02", @"Data\clip.7z", @"Data\solo.gz", @"Data\book-extra.z01", @"Data\book.txt" })
            Assert.False(matches(path), path);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(200)]
    public async Task LoosePar2_VisitsEachPrimaryOnceForAllIndexTargets(int count)
    {
        string directory = Directory.CreateTempSubdirectory("Par2Targets_").FullName;
        try
        {
            var package = new DownloadPackage { Name = Path.GetFileName(directory), SaveDirectory = directory, IsCustomName = true };
            var paths = Enumerable.Range(0, count).Select(i => Path.Combine(directory, $"archive-{i:D3}.zip")).ToArray();
            for (int i = 0; i < count; i++)
            {
                using var zip = ZipFile.Open(paths[i], ZipArchiveMode.Create);
                using var entry = zip.CreateEntry("sample.bin").Open();
                entry.WriteByte((byte)i);
            }
            package.AddItems(paths.Select(path => new DownloadItem
            {
                FileName = Path.GetFileName(path), SaveFilePath = path, Status = DownloadStatus.Completed
            }));
            var originals = paths.ToDictionary(path => path, File.ReadAllBytes);
            // The native tool accepts at most 128 arguments.
            string index = await Par2RepairServiceTests.CreateParityAsync(directory, "*.zip");
            var repair = new Par2RepairService();
            var targets = new Par2RepairService.LooseIndexCache().ReadTargets(repair, index, directory, CancellationToken.None);
            Assert.NotNull(targets);
            Assert.Equal(count, targets.Count);
            var extractor = ArchiveExtractionService.Instance;
            var candidates = new CountingPaths(extractor.GetPrimaryArchives(package));
            Assert.Equal(count, candidates.Count);
            var matches = extractor.CreateArchiveMatcher(candidates);
            Assert.All(targets.Keys, target => Assert.True(matches(target), target));
            output.WriteLine($"{count} targets, {candidates.Visits} primary path visits.");

            Assert.True(await package.RefreshPar2AvailabilityAsync(force: true));
            Assert.True(package.HasPar2Files());
            var statuses = new List<string>();
            Assert.True(await repair.ProcessPackagePar2Async(package, statuses.Add));
            Assert.Equal(Loc.Get("Status_Par2Intact"), statuses[^1]);
            Assert.All(originals, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));
            Assert.Equal(count, candidates.Visits);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void AddedVolume_ReopensOnlyItsSeriesIncludingTheOldPrimary()
    {
        string directory = Directory.CreateTempSubdirectory("AdditionalVolume_").FullName;
        try
        {
            DownloadItem Item(string name)
            {
                string path = Path.Combine(directory, name);
                File.WriteAllBytes(path, [2, 4]);
                return new DownloadItem { FileName = name, SaveFilePath = path, Status = DownloadStatus.Completed };
            }
            var package = new DownloadPackage { Name = "Example", SaveDirectory = directory, AutoPar2Repair = false,
                AutoExtractArchives = true, HasCompletedNotified = true };
            var primary = Item("bundle.zip");
            var old = Item("other.zip");
            package.AddItems([primary, old]);
            package.SetNextTaskDone("Extract");
            package.StatusMessage = "Completed & Extracted";
            var volume = Item("bundle.z01");
            package.AppendLinks([volume]);
            var service = ArchiveExtractionService.Instance;
            Assert.False(package.IsExtracted);
            Assert.False(package.IsFullyCompleted);
            Assert.False(service.CanExtractPackage(package, archiveItem: old));
            Assert.True(service.CanExtractPackage(package, archiveItem: volume));
            var plan = Assert.IsType<ManualPackageExtractionPlan>(service.PrepareManualPackageExtraction(package));
            Assert.Equal(new[] { primary.SaveFilePath, volume.SaveFilePath }, Assert.Single(plan.Sources).Files);
            Assert.Equal("bundle.zip", Assert.Single(service.GetPackageArchivePasswordTargets(package)).DisplayName);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void PackageSelection_UsesOnlyEligiblePartsForTheMenuPasswordsAndManualPlan()
    {
        string directory = Directory.CreateTempSubdirectory("PackageArchiveGroups_").FullName;
        var package = new DownloadPackage { Name = "Example", SaveDirectory = directory };
        var other = new DownloadPackage { Name = "Other", SaveDirectory = directory };
        var queue = QueueManager.Instance;
        try
        {
            var primary = Add(package, "bundle.zip");
            var companion = Add(package, "bundle.z01");
            var disabled = Add(package, "bundle.z02", enabled: false);
            var foreign = Add(package, "bundle.z03");
            Add(other, "bundle.z03");
            var empty = Add(package, "bundle.z04", hasData: false);
            var loose = Path.Combine(directory, "bundle.z05");
            File.WriteAllBytes(loose, [5]);
            queue.Packages.Add(other);

            var service = ArchiveExtractionService.Instance;
            Assert.True(service.CanExtractPackage(package));
            Assert.True(service.CanExtractPackage(package, archiveItem: companion));
            foreach (var excluded in new[] { disabled, foreign, empty })
                Assert.False(service.CanExtractPackage(package, archiveItem: excluded));
            Assert.Equal(primary.SaveFilePath, Assert.Single(service.GetPrimaryArchives(package)));
            Assert.Equal("bundle.zip", Assert.Single(service.GetPackageArchivePasswordTargets(package)).DisplayName);
            var plan = service.PrepareManualPackageExtraction(package);
            Assert.NotNull(plan);
            Assert.Equal(new[] { primary.SaveFilePath, companion.SaveFilePath }, Assert.Single(plan.Sources).Files);
            Assert.Equal(new byte[] { 5 }, File.ReadAllBytes(loose));
            Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(foreign.SaveFilePath!));
        }
        finally
        {
            queue.Packages.Remove(other);
            Directory.Delete(directory, recursive: true);
        }

        DownloadItem Add(DownloadPackage owner, string name, bool enabled = true, bool hasData = true)
        {
            string path = Path.Combine(directory, name);
            File.WriteAllBytes(path, hasData ? [3] : []);
            var item = new DownloadItem
            {
                FileName = name, SaveFilePath = path, Status = DownloadStatus.Completed, IsEnabled = enabled
            };
            owner.Items.Add(item);
            return item;
        }
    }

    private sealed class CountingPaths(IEnumerable<string> paths)
        : HashSet<string>(paths, StringComparer.OrdinalIgnoreCase), IEnumerable<string>
    {
        public int Visits { get; private set; }

        IEnumerator<string> IEnumerable<string>.GetEnumerator()
        {
            foreach (var path in (HashSet<string>)this)
            {
                Visits++;
                yield return path;
            }
        }
    }
}
