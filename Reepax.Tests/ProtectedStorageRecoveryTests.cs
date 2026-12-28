using System.IO;
using System.Reflection;
using System.Text.Json;
using Reepax.Models;
using Reepax.Services.Storage;
using Xunit;

namespace Reepax.Tests;

public sealed class ProtectedStorageRecoveryTests : IDisposable
{
    private const string PrivateValue = "example-private-value";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ProtectedStorage_");
    private readonly string? _previousAppData = SettingsService.AppDataDirectoryOverride;
    private readonly string? _previousLogs = (string?)typeof(AppLogger)
        .GetField("_customLogsDirectory", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
    private readonly bool _previousLogging = AppLogger.IsLoggingEnabled;

    public ProtectedStorageRecoveryTests()
    {
        SettingsService.AppDataDirectoryOverride = _directory.FullName;
        AppLogger.LogsDirectory = Path.Combine(_directory.FullName, "logs");
        AppLogger.IsLoggingEnabled = false;
    }

    [Theory]
    [InlineData("settings")]
    [InlineData("downloads")]
    public void LockedPrimary_TwoSavesAfterUnlockPreserveBothGenerationsUntilReload(string kind)
    {
        string path = StoragePath(kind);
        string current = SampleJson(kind);
        File.WriteAllText(path, SecureAppDataStorage.EncryptString(current));
        File.WriteAllText(path + ".bak", SecureAppDataStorage.EncryptString(current.Replace(PrivateValue, "previous")));
        byte[] primary = File.ReadAllBytes(path);
        byte[] backup = File.ReadAllBytes(path + ".bak");
        string neighbor = StoragePath("unrelated");
        File.WriteAllBytes(neighbor, [17, 91]);

        using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        using var store = new Store(kind, path);
        Assert.False(store.LoadFailed);
        Assert.Equal("previous", store.PrivateData);
        locked.Dispose();
        store.Save();
        store.Save();

        using var restarted = new Store(kind, path);
        Assert.Equal(PrivateValue, restarted.PrivateData);
        Assert.Equal(primary, File.ReadAllBytes(path));
        Assert.Equal(backup, File.ReadAllBytes(path + ".bak"));
        store.Reload();
        Assert.Equal(PrivateValue, store.PrivateData);
        store.SetLabel("en");
        store.Save();
        using var reopened = new Store(kind, path);
        Assert.Equal("en", reopened.Label);
        Assert.Equal(PrivateValue, reopened.PrivateData);
        Assert.Equal(primary, File.ReadAllBytes(path + ".bak"));
        Assert.Equal(new byte[] { 17, 91 }, File.ReadAllBytes(neighbor));
    }

    [Theory]
    [InlineData("settings", false)]
    [InlineData("downloads", false)]
    [InlineData("settings", true)]
    [InlineData("downloads", true)]
    public void LockedStorage_EditsStayInASeparateProtectedCopy(string kind, bool onlyBackup)
    {
        string path = StoragePath(kind);
        string lockedPath = onlyBackup ? path + ".bak" : path;
        string current = SampleJson(kind);
        File.WriteAllText(lockedPath, SecureAppDataStorage.EncryptString(current));
        if (!onlyBackup)
            File.WriteAllText(path + ".bak", SecureAppDataStorage.EncryptString(current.Replace(PrivateValue, "previous")));
        byte[] original = File.ReadAllBytes(lockedPath);
        byte[] backup = File.ReadAllBytes(path + ".bak");

        using var locked = File.Open(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None);
        using var store = new Store(kind, path);
        Assert.Equal(onlyBackup, store.LoadFailed);
        store.SetLabel("de");
        store.Save();
        string copy = Assert.Single(Directory.GetFiles(_directory.FullName, kind + ".json.conflict_*.bak"));
        byte[] first = File.ReadAllBytes(copy);
        locked.Dispose();
        store.SetLabel("en");
        using (File.Open(copy, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            store.Save();
            Assert.Equal(first, File.ReadAllBytes(copy));
        }
        store.Save();

        Assert.Equal(copy, Assert.Single(Directory.GetFiles(_directory.FullName, kind + ".json.conflict_*.bak")));
        Assert.True(SecureAppDataStorage.IsEncrypted(File.ReadAllText(copy)));
        Assert.False(File.Exists(copy + ".tmp"));
        string json = SecureAppDataStorage.DecryptString(File.ReadAllText(copy));
        using var data = JsonDocument.Parse(json);
        var root = data.RootElement;
        Assert.Equal("en", kind == "settings" ? root.GetProperty("Language").GetString() : root[0].GetProperty("Name").GetString());
        if (!onlyBackup) Assert.Contains("previous", json);
        Assert.Equal(original, File.ReadAllBytes(lockedPath));
        Assert.Equal(backup, File.ReadAllBytes(path + ".bak"));
        Assert.Equal(!onlyBackup, File.Exists(path));
        using var reopened = new Store(kind, path);
        Assert.Equal(PrivateValue, reopened.PrivateData);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LockedStorage_ReleaseDuringPromptRechecksBeforeUsingBackup(bool retry)
    {
        string path = StoragePath("settings");
        string current = SecureAppDataStorage.EncryptString(SampleJson("settings"));
        File.WriteAllText(path, current);
        using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        int prompts = 0;
        var load = new ProtectedStorageLoad(path, (name, copy) =>
        {
            Assert.Equal("settings.json", name);
            Assert.StartsWith(name + ".conflict_", copy);
            Assert.EndsWith(".bak", copy);
            foreach (var map in new[] { Services.Localization.Strings_de.Map, Services.Localization.Strings_en.Map })
            {
                string message = string.Format(map["Dialog_StorageRetryMessage"], name, copy);
                Assert.Contains(copy, message);
                Assert.Contains(name, message.Replace(copy, ""));
            }
            Assert.Equal(1, ++prompts);
            locked.Dispose();
            return retry;
        });
        Assert.Equal(current, load.Read(path, out bool exists));
        Assert.True(exists);
        Assert.Equal(1, prompts);
        Assert.Null(load.ConflictPath);
    }

    [Fact]
    public void LockedSettings_ReloadPreservesPendingEditsAndDoesNotCleanLogsFromAnOlderPreference()
    {
        string path = StoragePath("settings");
        string current = SampleJson("settings");
        var settings = JsonSerializer.Deserialize<AppSettings>(current)!;
        settings.EnableFileLogging = true;
        File.WriteAllText(path, SecureAppDataStorage.EncryptString(JsonSerializer.Serialize(settings)));
        File.WriteAllText(path + ".bak", SecureAppDataStorage.EncryptString(current.Replace(PrivateValue, "previous")));
        byte[] primary = File.ReadAllBytes(path);
        string log = Path.Combine(Directory.CreateDirectory(AppLogger.LogsDirectory).FullName, "sample.log");
        File.WriteAllBytes(log, [5, 6]);

        using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var storage = new SettingsService(path);
        Assert.Equal(new byte[] { 5, 6 }, File.ReadAllBytes(log));
        storage.Settings.CompletionSoundVolume = 42;
        storage.RequestSaveSettings(Timeout.Infinite);
        locked.Dispose();
        storage.LoadSettings();
        Assert.Equal(PrivateValue, Assert.Single(storage.Settings.ExtractionPasswords));
        Assert.Equal(primary, File.ReadAllBytes(path));
        string copy = Assert.Single(Directory.GetFiles(_directory.FullName, "settings.json.conflict_*.bak"));
        var saved = JsonSerializer.Deserialize<AppSettings>(SecureAppDataStorage.DecryptString(File.ReadAllText(copy)))!;
        Assert.Equal(new byte[] { 5, 6 }, File.ReadAllBytes(log));
        Assert.Equal(42, saved.CompletionSoundVolume);
        Assert.Equal("previous", Assert.Single(saved.ExtractionPasswords));
    }

    [Fact]
    public void LockedDownloads_TrackedFallbackCannotOverwriteReloadedPrimary()
    {
        string path = StoragePath("downloads");
        string current = SampleJson("downloads");
        File.WriteAllText(path, SecureAppDataStorage.EncryptString(current));
        File.WriteAllText(path + ".bak", SecureAppDataStorage.EncryptString(current.Replace(PrivateValue, "previous")));
        byte[] primary = File.ReadAllBytes(path);
        using var storage = new DownloadPersistenceService(path);
        using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var packages = new System.Collections.ObjectModel.ObservableCollection<DownloadPackage>(storage.LoadDownloads());
        storage.TrackPackages(packages);
        locked.Dispose();
        Assert.Equal(PrivateValue, Assert.Single(Assert.Single(storage.LoadDownloads()).Items).Cookies);
        packages[0].Name = "edited";
        storage.SaveDownloads(packages, sync: true);
        Assert.Equal(primary, File.ReadAllBytes(path));
        string copy = Assert.Single(Directory.GetFiles(_directory.FullName, "downloads.json.conflict_*.bak"));
        using var saved = new DownloadPersistenceService(copy);
        Assert.Equal("edited", Assert.Single(saved.LoadDownloads()).Name);
    }

    [Fact]
    public void LockedDownloads_LateFallbackSnapshotsCannotReplaceReloadedPrimary()
    {
        string path = StoragePath("downloads");
        string current = SampleJson("downloads");
        File.WriteAllText(path, SecureAppDataStorage.EncryptString(current));
        File.WriteAllText(path + ".bak", SecureAppDataStorage.EncryptString(current.Replace(PrivateValue, "previous")));
        var pending = new Stack<Action>();
        using var storage = new DownloadPersistenceService(path, pending.Push);
        using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var provisional = storage.LoadDownloads();
        Assert.Single(provisional).Name = "first";
        storage.SaveDownloads(provisional);
        provisional[0].Name = "second";
        storage.SaveDownloadsFromDtos(DownloadPersistenceService.SnapshotDtos(provisional));
        Assert.Equal(2, pending.Count);
        locked.Dispose();

        var latest = storage.LoadDownloads();
        Assert.Single(latest).Name = "current";
        storage.SaveDownloads(latest, sync: true);
        byte[] primary = File.ReadAllBytes(path);
        byte[] backup = File.ReadAllBytes(path + ".bak");
        pending.Pop()();
        pending.Pop()();
        Assert.Equal(primary, File.ReadAllBytes(path));
        Assert.Equal(backup, File.ReadAllBytes(path + ".bak"));
        string copy = Assert.Single(Directory.GetFiles(_directory.FullName, "downloads.json.conflict_*.bak"));
        using var saved = new DownloadPersistenceService(copy);
        var package = Assert.Single(saved.LoadDownloads());
        Assert.Equal("second", package.Name);
        Assert.Equal("previous", Assert.Single(package.Items).Cookies);
    }

    [Theory]
    [InlineData("settings", "changed")]
    [InlineData("downloads", "changed")]
    [InlineData("history", "changed")]
    [InlineData("settings", "truncated")]
    [InlineData("downloads", "truncated")]
    [InlineData("history", "truncated")]
    [InlineData("settings", "unknown")]
    [InlineData("downloads", "unknown")]
    [InlineData("history", "unknown")]
    [InlineData("settings", "empty")]
    [InlineData("downloads", "empty")]
    [InlineData("history", "empty")]
    public void InvalidProtectedFile_BlocksDefaultSaveAndCanBeOpenedAgainAfterRecovery(string kind, string damage)
    {
        string path = StoragePath(kind);
        string encrypted = SecureAppDataStorage.EncryptString(SampleJson(kind));
        string invalid = Damage(encrypted, damage);
        File.WriteAllText(path, invalid);
        byte[] before = File.ReadAllBytes(path);
        using var store = new Store(kind, path);
        Assert.True(store.LoadFailed);
        Assert.Null(store.PrivateData);
        store.Save();
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".bak"));
        Assert.False(File.Exists(path + ".tmp"));
        foreach (string retained in Directory.GetFiles(_directory.FullName, "*.corrupt_*.bak"))
            Assert.Equal(before, File.ReadAllBytes(retained));

        File.WriteAllText(path, encrypted);
        store.Reload();
        Assert.False(store.LoadFailed);
        Assert.Equal(PrivateValue, store.PrivateData);
        store.Save();
        AssertProtected(path);
        AssertProtected(path + ".bak");
        using var reopened = new Store(kind, path);
        Assert.False(reopened.LoadFailed);
        Assert.Equal(PrivateValue, reopened.PrivateData);
    }

    [Theory]
    [InlineData("settings", false)]
    [InlineData("downloads", false)]
    [InlineData("history", false)]
    [InlineData("settings", true)]
    [InlineData("downloads", true)]
    [InlineData("history", true)]
    public void BackupRecovery_FailedPublicationPreservesTheLastValidProtectedFile(string kind, bool invalidModel)
    {
        string path = StoragePath(kind);
        string encrypted = SecureAppDataStorage.EncryptString(SampleJson(kind));
        string invalid = invalidModel
            ? SecureAppDataStorage.EncryptString(kind == "settings" ? "{\"MaxConcurrentBackgroundDownloads\":{}}" : "[{\"Name\":{}}]")
            : Damage(encrypted, "changed");
        File.WriteAllText(path, invalid);
        File.WriteAllText(path + ".bak", encrypted);
        byte[] primary = File.ReadAllBytes(path);
        byte[] backup = File.ReadAllBytes(path + ".bak");
        using var store = new Store(kind, path);
        Assert.False(store.LoadFailed);
        Assert.Equal(PrivateValue, store.PrivateData);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            store.Save();
            Assert.Equal(primary, File.ReadAllBytes(path));
            Assert.Equal(backup, File.ReadAllBytes(path + ".bak"));
            Assert.False(File.Exists(path + ".tmp"));
        }
        using (var recovered = new Store(kind, path))
        {
            Assert.False(recovered.LoadFailed);
            Assert.Equal(PrivateValue, recovered.PrivateData);
        }
        store.Save();
        AssertProtected(path);
        AssertProtected(path + ".bak");
        using var reopened = new Store(kind, path);
        Assert.False(reopened.LoadFailed);
        Assert.Equal(PrivateValue, reopened.PrivateData);
    }

    [Theory]
    [InlineData("settings")]
    [InlineData("downloads")]
    [InlineData("history")]
    public void PlaintextMigration_InterruptedSaveCanBeRepeatedWithoutLeavingPlaintextBackups(string kind)
    {
        string path = StoragePath(kind);
        string plain = SampleJson(kind);
        File.WriteAllText(path, plain);
        byte[] original = File.ReadAllBytes(path);
        string encrypted = SecureAppDataStorage.EncryptString(plain);
        File.WriteAllText(path + ".tmp", encrypted[..(encrypted.Length / 2)]);
        using (var store = new Store(kind, path))
        {
            Assert.False(store.LoadFailed);
            Assert.Equal(PrivateValue, store.PrivateData);
            using (File.Open(path + ".tmp", FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                store.Save();
                Assert.Equal(original, File.ReadAllBytes(path));
            }
        }
        using var retry = new Store(kind, path);
        Assert.False(retry.LoadFailed);
        Assert.Equal(PrivateValue, retry.PrivateData);
        retry.Save();
        AssertProtected(path);
        AssertProtected(path + ".bak");
        Assert.False(File.Exists(path + ".tmp"));
        retry.Save();
        AssertProtected(path);
        AssertProtected(path + ".bak");
        using var reopened = new Store(kind, path);
        Assert.False(reopened.LoadFailed);
        Assert.Equal(PrivateValue, reopened.PrivateData);
    }

    private string StoragePath(string kind) => Path.Combine(_directory.FullName, kind + ".json");

    [Theory]
    [InlineData("settings")]
    [InlineData("downloads")]
    [InlineData("history")]
    public void PlaintextBackupWithoutPrimary_IsRecoveredAndProtectedOnTheNextSave(string kind)
    {
        string path = StoragePath(kind);
        File.WriteAllText(path + ".bak", SampleJson(kind));
        using var store = new Store(kind, path);
        Assert.False(store.LoadFailed);
        Assert.Equal(PrivateValue, store.PrivateData);
        Assert.False(File.Exists(path));
        store.Save();
        AssertProtected(path);
        AssertProtected(path + ".bak");
        using var reopened = new Store(kind, path);
        Assert.False(reopened.LoadFailed);
        Assert.Equal(PrivateValue, reopened.PrivateData);
    }

    private string SampleJson(string kind)
    {
        if (kind == "settings")
            return JsonSerializer.Serialize(new AppSettings { Language = "de", ExtractionPasswords = [PrivateValue] });
        var package = new DownloadPackageDto
        {
            Id = Guid.Parse("d149eac5-75f9-4b6c-a1ae-47313780c401"), Name = "Protected sample", IsCustomName = true,
            SaveDirectory = Path.Combine(_directory.FullName, "planned"), AutoPar2Repair = false,
            Items = [new DownloadItemDto
            {
                Id = Guid.Parse("a199d404-caa1-41bf-aa00-a95c80ec97b9"), FileName = "payload.bin",
                OriginalUrl = "https://example.invalid/payload.bin", Cookies = PrivateValue, Status = DownloadStatus.Paused
            }]
        };
        return JsonSerializer.Serialize(new[] { package });
    }

    private static string Damage(string encrypted, string damage)
    {
        byte[] blob = Convert.FromBase64String(encrypted[SecureAppDataStorage.HeaderPrefix.Length..]);
        return damage switch
        {
            "changed" => ChangeByte(blob),
            "truncated" => SecureAppDataStorage.HeaderPrefix + Convert.ToBase64String(blob[..(blob.Length / 2)]),
            "unknown" => "RPX_UNKNOWN_V1:" + Convert.ToBase64String(blob),
            "empty" => "",
            _ => throw new ArgumentOutOfRangeException(nameof(damage))
        };
    }

    private static string ChangeByte(byte[] blob)
    {
        blob[^1] ^= 0x40;
        return SecureAppDataStorage.HeaderPrefix + Convert.ToBase64String(blob);
    }

    private static void AssertProtected(string path)
    {
        string content = File.ReadAllText(path);
        Assert.StartsWith(SecureAppDataStorage.HeaderPrefix, content);
        Assert.DoesNotContain(PrivateValue, content);
        Assert.Contains(PrivateValue, SecureAppDataStorage.DecryptString(content));
    }

    private sealed class Store : IDisposable
    {
        private readonly string _kind;
        private readonly SettingsService? _settings;
        private readonly DownloadPersistenceService? _persistence;
        private List<DownloadPackage> _packages = [];

        internal Store(string kind, string path)
        {
            _kind = kind;
            if (kind == "settings") _settings = new SettingsService(path);
            else
            {
                _persistence = new DownloadPersistenceService(Path.Combine(Path.GetDirectoryName(path)!, "downloads.json"));
                Reload();
            }
        }

        internal bool LoadFailed => _kind switch
        {
            "settings" => _settings!.HasSettingsLoadFailed,
            "downloads" => _persistence!.HasDownloadsLoadFailed,
            _ => _persistence!.HasHistoryLoadFailed
        };

        internal string? PrivateData => _kind == "settings"
            ? _settings!.Settings.ExtractionPasswords.SingleOrDefault()
            : _packages.SingleOrDefault()?.Items.SingleOrDefault()?.Cookies;

        internal string Label => _kind == "settings" ? _settings!.Settings.Language : _packages.Single().Name;

        internal void SetLabel(string value)
        {
            if (_kind == "settings") _settings!.Settings.Language = value;
            else if (_packages.Count == 0) _packages.Add(new DownloadPackage { Name = value, IsCustomName = true });
            else _packages.Single().Name = value;
        }

        internal void Reload()
        {
            if (_kind == "settings") _settings!.LoadSettings();
            else _packages = _kind == "downloads" ? _persistence!.LoadDownloads() : _persistence!.LoadHistory();
        }

        internal void Save()
        {
            if (_kind == "settings") _settings!.SaveSettings();
            else if (_kind == "downloads") _persistence!.SaveDownloads(_packages, sync: true);
            else _persistence!.SaveHistory(_packages, sync: true);
        }

        public void Dispose() => _persistence?.Dispose();
    }

    public void Dispose()
    {
        AppLogger.Flush();
        SettingsService.AppDataDirectoryOverride = _previousAppData;
        // Restore the unset override as well as explicitly configured directories.
        AppLogger.LogsDirectory = _previousLogs!;
        AppLogger.IsLoggingEnabled = _previousLogging;
        string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (!string.Equals(_directory.Parent?.FullName, parent, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected temporary directory.");
        _directory.Delete(recursive: true);
    }
}
