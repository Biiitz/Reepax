using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Reepax.Models;
using Reepax.Services.Localization;
using Reepax.Services.Storage;

namespace Reepax.Services.Verification;

public enum Par2VerificationStatus
{
    AllFilesIntact,
    RepairPossible,
    RepairNotPossible,
    NoPar2FilesFound,
    Failed
}

public class Par2VerifyResult
{
    public Par2VerificationStatus Status { get; set; } = Par2VerificationStatus.Failed;
    public int DamagedFilesCount { get; set; }
    public int MissingFilesCount { get; set; }
    public int OkFilesCount { get; set; }
    public int TotalDataBlocks { get; set; }
    public int AvailableDataBlocks { get; set; }
    public int AvailableRecoveryBlocks { get; set; }
    public int NeededRecoveryBlocks { get; set; }
    public string? RawOutput { get; set; }
    public string? ErrorMessage { get; set; }

    public bool IsRepairedOrIntact => Status == Par2VerificationStatus.AllFilesIntact;
}

public class Par2RepairResult
{
    public bool Success { get; set; }
    internal bool UnconfirmedLooseSet { get; init; }
    public int RepairedFilesCount { get; set; }
    public string? ErrorMessage { get; set; }
    public string? RawOutput { get; set; }
}

public partial class Par2RepairService
{
    private static readonly Lazy<Par2RepairService> _instance = new(() => new Par2RepairService());
    public static Par2RepairService Instance => _instance.Value;

    private static readonly Regex _progressRegex = new(
        @"(?:Scanning|Processing|Repairing|Verifying|Constructing|Solving):\s*([\d\.]+)%",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex _neededBlocksRegex = new(
        @"You need\s+(\d+)\s+more recovery blocks",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex _recoveryBlocksRegex = new(
        @"You have\s+(\d+)\s+recovery blocks available",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex _dataBlocksRegex = new(
        @"You have\s+(\d+)\s+out of\s+(\d+)\s+data blocks available",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex _damagedFilesRegex = new(
        @"(\d+)\s+file\(s\)\s+exist but are damaged",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex _missingFilesRegex = new(
        @"(\d+)\s+file\(s\)\s+are missing",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex _okFilesRegex = new(
        @"(\d+)\s+file\(s\)\s+are ok",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex _volPar2Pattern = new(
        @"\.vol\d+(\+\d+)?\.par2$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private string? _cachedExecutablePath;
    internal Action<Process, bool>? ProcessStarted { get; set; }
    internal Action<string>? RepairWorkspaceVerified { get; set; }

    public string? ResolvePar2ExecutablePath()
    {
        if (!string.IsNullOrEmpty(_cachedExecutablePath) && File.Exists(_cachedExecutablePath))
            return _cachedExecutablePath;

        var baseDir = AppDomain.CurrentDomain.BaseDirectory;

        // 1. Bundled executable: check application directory or native runtime directory
        var bundledPath = Path.Combine(baseDir, "par2.exe");
        if (!File.Exists(bundledPath))
        {
            bundledPath = Path.Combine(baseDir, "runtimes", "win-x64", "native", "par2.exe");
        }

        if (File.Exists(bundledPath))
        {
            _cachedExecutablePath = bundledPath;
            return bundledPath;
        }

        // 2. Existing AppData fallback (if present from previous installs)
        var appDataPar2 = Path.Combine(SettingsService.AppDataDirectory, "par2.exe");
        if (File.Exists(appDataPar2))
        {
            _cachedExecutablePath = appDataPar2;
            return appDataPar2;
        }

        // 3. Current working directory fallback
        var candidate3 = Path.Combine(Environment.CurrentDirectory, "par2.exe");
        if (File.Exists(candidate3))
        {
            _cachedExecutablePath = candidate3;
            return candidate3;
        }

        // 4. System PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var p = Path.Combine(dir.Trim(), "par2.exe");
                    if (File.Exists(p))
                    {
                        _cachedExecutablePath = p;
                        return p;
                    }
                }
                catch { }
            }
        }

        return null;
    }

    public bool IsPar2Available => !string.IsNullOrEmpty(ResolvePar2ExecutablePath());

    public bool IsPar2File(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        return path.EndsWith(".par2", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Finds the primary index par2 file (e.g. 'archive.par2' rather than 'archive.vol01+02.par2').
    /// If no primary index exists, returns the first volume par2 found.
    /// </summary>
    public string? FindPrimaryPar2File(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return null;

        var par2Files = Directory.GetFiles(directory, "*.par2", SearchOption.TopDirectoryOnly);
        if (par2Files.Length == 0)
            return null;

        // Prefer main .par2 file without .volXX+YY pattern
        var mainIndex = par2Files.FirstOrDefault(f => !_volPar2Pattern.IsMatch(f));
        if (!string.IsNullOrEmpty(mainIndex))
            return mainIndex;

        return par2Files[0];
    }

    /// <summary>
    /// Verifies files against a PAR2 set using 'par2 v'.
    /// </summary>
    public Task<Par2VerifyResult> VerifyAsync(
        string par2FilePath,
        Action<string>? statusCallback = null,
        Action<double>? progressCallback = null,
        CancellationToken ct = default)
        => VerifyCoreAsync(par2FilePath, statusCallback, progressCallback, ct, null);

    private static void ConfigureExtractionLimits(ProcessStartInfo info, DownloadPackage? package)
    {
        if (package is not { IsExtracting: true, LowResourceExtraction: true }) return;
        // Other par2 versions found on PATH may not support the bundled worker's thread options.
        string bundled = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", "par2.exe");
        if (!string.Equals(info.FileName, bundled, StringComparison.OrdinalIgnoreCase)) return;
        info.ArgumentList.Add("-t2");
        info.ArgumentList.Add("-T1");
        info.ArgumentList.Add("-m256");
    }

    private async Task<Par2VerifyResult> VerifyCoreAsync(string par2FilePath,
        Action<string>? statusCallback, Action<double>? progressCallback, CancellationToken ct, DownloadPackage? package)
    {
        var exePath = ResolvePar2ExecutablePath();
        if (string.IsNullOrEmpty(exePath))
        {
            return new Par2VerifyResult
            {
                Status = Par2VerificationStatus.Failed,
                ErrorMessage = "par2.exe konnte nicht gefunden werden."
            };
        }

        if (!File.Exists(par2FilePath))
        {
            return new Par2VerifyResult
            {
                Status = Par2VerificationStatus.NoPar2FilesFound,
                ErrorMessage = $"PAR2-Datei '{par2FilePath}' existiert nicht."
            };
        }

        par2FilePath = Path.GetFullPath(par2FilePath);
        var workingDir = Path.GetDirectoryName(par2FilePath)!;

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            ArgumentList = { "v", "-q" },
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        ConfigureExtractionLimits(psi, package);
        psi.ArgumentList.Add(par2FilePath);
        var outputBuilder = new StringBuilder();
        var result = new Par2VerifyResult();

        try
        {
            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (outputBuilder)
                {
                    outputBuilder.AppendLine(e.Data);
                }

                ParseProgressAndStatus(e.Data, statusCallback, progressCallback);
            };

            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (outputBuilder)
                {
                    outputBuilder.AppendLine(e.Data);
                }
            };

            ct.ThrowIfCancellationRequested();
            process.Start();
            try
            {
                using (ct.Register(() =>
                {
                    try { if (!process.HasExited) process.Kill(true); } catch { }
                }))
                {
                    ProcessStarted?.Invoke(process, false);
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    await process.WaitForExitAsync(ct);
                }
                process.WaitForExit();
            }
            catch
            {
                // Do not release package tracking until the native reader has stopped.
                if (!process.HasExited) process.Kill(true);
                await process.WaitForExitAsync(CancellationToken.None);
                process.WaitForExit();
                throw;
            }

            var output = outputBuilder.ToString();
            result.RawOutput = output;

            ParseVerificationOutput(output, process.ExitCode, result);
            return result;
        }
        catch (OperationCanceledException)
        {
            return new Par2VerifyResult
            {
                Status = Par2VerificationStatus.Failed,
                ErrorMessage = "PAR2-Überprüfung abgebrochen."
            };
        }
        catch (Exception ex)
        {
            AppLogger.Error("[Par2RepairService] PAR2 verification failed", ex);
            return new Par2VerifyResult
            {
                Status = Par2VerificationStatus.Failed,
                ErrorMessage = ex.Message,
                RawOutput = outputBuilder.ToString()
            };
        }
    }

    /// <summary>
    /// Repairs damaged files using available recovery packets via 'par2 r'.
    /// </summary>
    public Task<Par2RepairResult> RepairAsync(
        string par2FilePath,
        bool purgeBackups = true,
        Action<string>? statusCallback = null,
        Action<double>? progressCallback = null,
        CancellationToken ct = default)
        => RepairCoreAsync(par2FilePath, purgeBackups, statusCallback, progressCallback, ct);

    private async Task<Par2RepairResult> RepairCoreAsync(
        string par2FilePath, bool purgeBackups, Action<string>? statusCallback, Action<double>? progressCallback,
        CancellationToken ct, DownloadPackage? package = null,
        IReadOnlyDictionary<string, (ulong Length, byte[] Md5)>? looseTargets = null,
        Func<string, IReadOnlyList<string>, bool>? confirmLooseRepair = null)
    {
        var exePath = ResolvePar2ExecutablePath();
        if (string.IsNullOrEmpty(exePath))
        {
            return new Par2RepairResult
            {
                Success = false,
                ErrorMessage = "par2.exe konnte nicht gefunden werden."
            };
        }

        if (!File.Exists(par2FilePath))
        {
            return new Par2RepairResult
            {
                Success = false,
                ErrorMessage = $"PAR2-Datei '{par2FilePath}' existiert nicht."
            };
        }

        par2FilePath = Path.GetFullPath(par2FilePath);
        var workingDir = Path.GetDirectoryName(par2FilePath)!;

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            ArgumentList = { "r", "-q" },
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        ConfigureExtractionLimits(psi, package);
        var outputBuilder = new StringBuilder();
        RepairBackupScope? backups = null;
        NativeRepairProcess? native = null;
        IDisposable? repairLease = null;
        PackageRepairInput? repairInput = null;
        (string Path, string Checksum)[] expectedChecksums = [];
        bool repairStopped = true;

        try
        {
            repairLease = await EnterRepairDirectoryAsync(workingDir, ct);
            using (await PackagePathOperationGate.Instance.EnterAsync(ct))
                RepairBackupScope.RecoverPending(workingDir);
            repairInput = await Task.Run(() => PackageRepairInput.Open(par2FilePath, workingDir, ct), ct);
            if (repairInput == null || (looseTargets != null && !DescribesSameFiles(looseTargets, repairInput.TargetFiles)))
                return UnconfirmedRepairTargets();
            using (package == null ? null : await PackagePathOperationGate.Instance.EnterAsync(ct))
            {
                if (package != null)
                {
                    var affected = await ConfirmRepairTargetsAsync(package, workingDir, repairInput.Targets, ct);
                    if (affected == null) return UnconfirmedRepairTargets();
                    expectedChecksums = GetExpectedChecksums(affected);
                    ct.ThrowIfCancellationRequested();
                    if (looseTargets == null)
                        foreach (var (_, item) in affected)
                            item.CalculatedChecksum = null;
                    else if (expectedChecksums.Length == 0 && confirmLooseRepair == null)
                        return new Par2RepairResult { UnconfirmedLooseSet = true };
                }

                // Verify loose replacements before publishing any change to live files.
                backups = RepairBackupScope.Capture(par2FilePath, repairInput.Targets,
                    useWorkspace: looseTargets != null || expectedChecksums.Length > 0);
                backups.PrepareRecovery(workingDir);
                if (backups.WorkspacePath == null) StartNative();
            }

            if (backups.WorkspacePath != null)
            {
                await backups.StageInputsAsync(ct);
                StartNative();
            }

            var process = native!.Process;
            Task outputRead = Task.CompletedTask;
            Task errorRead = Task.CompletedTask;
            try
            {
                using (ct.Register(native.Stop))
                {
                    ProcessStarted?.Invoke(process, true);
                    outputRead = Task.Run(() => ReadOutputAsync(native.Output, reportProgress: true));
                    errorRead = Task.Run(() => ReadOutputAsync(native.Error, reportProgress: false));
                    await process.WaitForExitAsync(ct);
                    repairStopped = true;
                    await Task.WhenAll(outputRead, errorRead);
                }
            }
            catch
            {
                // Wait for process termination before restoring any renamed files.
                if (!process.HasExited)
                    native.Stop();
                await process.WaitForExitAsync(CancellationToken.None);
                repairStopped = true;
                try { await Task.WhenAll(outputRead, errorRead); } catch { }
                throw;
            }

            var output = outputBuilder.ToString();
            bool success = process.ExitCode == 0;

            if (success && backups.WorkspacePath is { } workspace)
            {
                if (!await backups.VerifyWorkspaceOutputsAsync(repairInput.TargetFiles, expectedChecksums, ct))
                {
                    RecoverAfterFailure();
                    return new Par2RepairResult { ErrorMessage = Loc.Get("Status_Par2RepairChecksumMismatch"), RawOutput = output };
                }
                var looseOutputs = looseTargets == null ? null : backups.GetWorkspaceOutputPaths();
                if (looseOutputs != null)
                {
                    var unconfirmed = looseOutputs.Except(expectedChecksums.Select(target => target.Path),
                        StringComparer.OrdinalIgnoreCase).ToArray();
                    if (unconfirmed.Length > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (confirmLooseRepair == null)
                        {
                            backups.FinishRecovery(success: false, purgeBackups: false);
                            return new Par2RepairResult { UnconfirmedLooseSet = true };
                        }
                        if (!confirmLooseRepair(par2FilePath, unconfirmed))
                        {
                            backups.FinishRecovery(success: false, purgeBackups: false);
                            return new Par2RepairResult { ErrorMessage = Loc.Get("Status_Par2LooseRepairDeclined") };
                        }
                        purgeBackups = false;
                    }
                }
                using var publication = await PackagePathOperationGate.Instance.EnterAsync(ct);
                if (package != null)
                {
                    var affected = await ConfirmRepairTargetsAsync(package, workingDir, repairInput.Targets, ct);
                    if (affected == null || !expectedChecksums.SequenceEqual(GetExpectedChecksums(affected)))
                    {
                        backups.FinishRecovery(success: false, purgeBackups: false);
                        return UnconfirmedRepairTargets();
                    }
                    if (looseOutputs != null)
                        foreach (var (path, item) in affected)
                            if (looseOutputs.Contains(path)) item.CalculatedChecksum = null;
                }
                ct.ThrowIfCancellationRequested();
                RepairWorkspaceVerified?.Invoke(workspace);
                backups.PublishWorkspace(purgeBackups, ct);
            }
            else
            {
                backups.FinishRecovery(success, purgeBackups);
            }

            int repairedCount = 0;
            var matchDamaged = _damagedFilesRegex.Match(output);
            if (matchDamaged.Success && int.TryParse(matchDamaged.Groups[1].Value, out int count))
            {
                repairedCount = count;
            }

            return new Par2RepairResult
            {
                Success = success,
                RepairedFilesCount = repairedCount,
                RawOutput = output,
                ErrorMessage = success ? null : "Reparatur fehlgeschlagen oder unvollständig."
            };
        }
        catch (OperationCanceledException)
        {
            RecoverAfterFailure();
            return new Par2RepairResult
            {
                Success = false,
                ErrorMessage = "PAR2-Reparatur abgebrochen."
            };
        }
        catch (Exception ex) when (package != null && ex is InvalidDataException or DecoderFallbackException)
        {
            RecoverAfterFailure();
            return UnconfirmedRepairTargets();
        }
        catch (Exception ex)
        {
            RecoverAfterFailure();
            AppLogger.Error("[Par2RepairService] PAR2 repair failed", ex);
            return new Par2RepairResult
            {
                Success = false,
                ErrorMessage = ex.Message,
                RawOutput = outputBuilder.ToString()
            };
        }
        finally
        {
            native?.Dispose();
            backups?.Dispose();
            repairInput?.Dispose();
            repairLease?.Dispose();
        }

        void StartNative()
        {
            ct.ThrowIfCancellationRequested();
            string? workspace = backups!.WorkspacePath;
            if (workspace != null) psi.WorkingDirectory = workspace;
            if (workspace != null || repairInput!.RecoveryVolumes.Length > 0)
                psi.ArgumentList.Add("-B" + (workspace ?? workingDir));
            psi.ArgumentList.Add(repairInput!.IndexPath);
            foreach (string volume in repairInput.RecoveryVolumes)
                psi.ArgumentList.Add(volume);

            native = NativeRepairProcess.Create(psi);
            backups.SetRecoveryWriter(native.Process);
            ct.ThrowIfCancellationRequested();
            native.Resume();
            repairStopped = false;
        }

        async Task ReadOutputAsync(Stream stream, bool reportProgress)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            while (await reader.ReadLineAsync() is { } line)
            {
                lock (outputBuilder) outputBuilder.AppendLine(line);
                if (reportProgress) ParseProgressAndStatus(line, statusCallback, progressCallback);
            }
        }

        void RecoverAfterFailure()
        {
            if (!repairStopped) return;
            try { backups?.FinishRecovery(success: false, purgeBackups: false); }
            catch (Exception ex) { AppLogger.Warn("[Par2RepairService] PAR2 recovery is still pending", ex); }
        }
    }

    private enum PackagePar2Outcome { Succeeded, Failed, UnconfirmedLooseSet }

    private async Task<PackagePar2Outcome> ProcessPackagePar2CoreAsync(
        DownloadPackage package,
        PackagePar2Selection selection,
        Par2VerifyResult verifyResult,
        Action<string>? statusCallback,
        Action<double>? progressCallback,
        CancellationToken ct,
        Func<string, IReadOnlyList<string>, bool>? confirmLooseRepair)
    {
        if (verifyResult.Status == Par2VerificationStatus.AllFilesIntact)
        {
            AppLogger.Info("[Par2RepairService] All files are intact; no repair is required.");
            statusCallback?.Invoke(Loc.Get("Status_Par2Intact"));
            return PackagePar2Outcome.Succeeded;
        }

        if (verifyResult.Status == Par2VerificationStatus.RepairPossible)
        {
            AppLogger.Info($"[Par2RepairService] Repairable damage detected; using {verifyResult.AvailableRecoveryBlocks} recovery blocks.");
            statusCallback?.Invoke(Loc.Format("Status_Par2Repairing", "0"));

            var repairResult = await RepairCoreAsync(
                selection.Path,
                purgeBackups: true,
                statusCallback,
                pct => progressCallback?.Invoke(pct),
                ct,
                package,
                selection.LooseTargets,
                confirmLooseRepair);

            if (repairResult.UnconfirmedLooseSet) return PackagePar2Outcome.UnconfirmedLooseSet;
            if (repairResult.Success)
            {
                AppLogger.Info($"[Par2RepairService] Repair completed; {repairResult.RepairedFilesCount} files repaired.");
                statusCallback?.Invoke(Loc.Get("Status_Par2Repaired"));
                return PackagePar2Outcome.Succeeded;
            }
            else
            {
                AppLogger.Error($"[Par2RepairService] Repair failed: {repairResult.ErrorMessage}");
                statusCallback?.Invoke(Loc.Format("Status_Par2RepairFailed", repairResult.ErrorMessage ?? string.Empty));
                return PackagePar2Outcome.Failed;
            }
        }

        if (verifyResult.Status == Par2VerificationStatus.RepairNotPossible)
        {
            var missing = verifyResult.NeededRecoveryBlocks > 0 ? verifyResult.NeededRecoveryBlocks : 1;
            AppLogger.Warn($"[Par2RepairService] Repair unavailable: {missing} recovery blocks are missing.");
            statusCallback?.Invoke(Loc.Format("Status_Par2RepairFailedMissingBlocks", missing));
            return PackagePar2Outcome.Failed;
        }

        // Failed verification
        AppLogger.Warn($"[Par2RepairService] PAR2 verification failed: {verifyResult.ErrorMessage}");
        statusCallback?.Invoke(Loc.Format("Status_Par2VerifyFailed", verifyResult.ErrorMessage ?? string.Empty));
        return PackagePar2Outcome.Failed;
    }

    private static Par2RepairResult UnconfirmedRepairTargets()
        => new() { ErrorMessage = Loc.Get("Status_Par2RepairUnconfirmedTargets") };

    public static void ParseVerificationOutput(string output, int exitCode, Par2VerifyResult result)
    {
        // Exit codes are authoritative; diagnostic output also contains untrusted file names.
        result.Status = exitCode switch
        {
            0 => Par2VerificationStatus.AllFilesIntact,
            1 => Par2VerificationStatus.RepairPossible,
            2 => Par2VerificationStatus.RepairNotPossible,
            _ => Par2VerificationStatus.Failed
        };
        if (string.IsNullOrWhiteSpace(output)) return;

        // Parse missing blocks
        var matchNeeded = _neededBlocksRegex.Match(output);
        if (matchNeeded.Success && int.TryParse(matchNeeded.Groups[1].Value, out int needed))
        {
            result.NeededRecoveryBlocks = needed;
        }

        // Parse available recovery blocks
        var matchRecovery = _recoveryBlocksRegex.Match(output);
        if (matchRecovery.Success && int.TryParse(matchRecovery.Groups[1].Value, out int recovery))
        {
            result.AvailableRecoveryBlocks = recovery;
        }

        // Parse data blocks
        var matchData = _dataBlocksRegex.Match(output);
        if (matchData.Success)
        {
            if (int.TryParse(matchData.Groups[1].Value, out int avail)) result.AvailableDataBlocks = avail;
            if (int.TryParse(matchData.Groups[2].Value, out int total)) result.TotalDataBlocks = total;
        }

        // Parse file counts
        var matchDamaged = _damagedFilesRegex.Match(output);
        if (matchDamaged.Success && int.TryParse(matchDamaged.Groups[1].Value, out int damaged))
        {
            result.DamagedFilesCount = damaged;
        }

        var matchMissing = _missingFilesRegex.Match(output);
        if (matchMissing.Success && int.TryParse(matchMissing.Groups[1].Value, out int missing))
        {
            result.MissingFilesCount = missing;
        }

        var matchOk = _okFilesRegex.Match(output);
        if (matchOk.Success && int.TryParse(matchOk.Groups[1].Value, out int ok))
        {
            result.OkFilesCount = ok;
        }
    }

    private static void ParseProgressAndStatus(string line, Action<string>? statusCallback, Action<double>? progressCallback)
    {
        if (string.IsNullOrWhiteSpace(line)) return;

        var match = _progressRegex.Match(line);
        if (match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
        {
            progressCallback?.Invoke(pct);
            if (line.Contains("Repairing", StringComparison.OrdinalIgnoreCase))
            {
                statusCallback?.Invoke(Loc.Format("Status_Par2Repairing", pct.ToString("0.0")));
            }
            else if (line.Contains("Verifying", StringComparison.OrdinalIgnoreCase) || line.Contains("Scanning", StringComparison.OrdinalIgnoreCase))
            {
                statusCallback?.Invoke(Loc.Format("Status_Par2VerifyingProgress", pct.ToString("0.0")));
            }
        }
    }
}
