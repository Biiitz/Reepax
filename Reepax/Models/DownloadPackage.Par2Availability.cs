using Reepax.Services.Extractor;
using Reepax.Services.Storage;
using Reepax.Services.Verification;

namespace Reepax.Models;

public partial class DownloadPackage
{
    private readonly object _par2AvailabilitySync = new();
    private Par2RepairService.LooseIndexCache? _looseIndexCache;
    private Task? _par2Refresh;
    private long _par2InputsRevision;
    private long _par2RefreshRevision;
    private long _nextPar2Refresh;
    private volatile bool _hasLoosePar2;

    public bool HasPar2Files() => Par2RepairService.Instance.HasListedPar2(this) || (_hasLoosePar2 && CanFindLoosePar2());

    internal void RefreshPar2AvailabilityWhenDue()
    {
        if (Environment.TickCount64 >= Interlocked.Read(ref _nextPar2Refresh)) _ = RefreshPar2AvailabilityAsync();
    }

    internal async Task<bool> RefreshPar2AvailabilityAsync(bool force = false)
    {
        var service = Par2RepairService.Instance;
        while (true)
        {
            Task refresh;
            long revision;
            lock (_par2AvailabilitySync)
            {
                if (!force && Environment.TickCount64 < _nextPar2Refresh) return HasPar2Files();
                _nextPar2Refresh = Environment.TickCount64 + 5000;
                if (service.HasListedPar2(this)) return true;
                if (IsExtracting || service.IsPackageRepairing(Id)) return HasPar2Files();
                if (!CanFindLoosePar2()) return false;

                if (_par2Refresh is not { IsCompleted: false })
                {
                    _par2RefreshRevision = _par2InputsRevision;
                    _par2Refresh = RefreshLoosePar2Async(_par2RefreshRevision);
                }
                refresh = _par2Refresh;
                revision = _par2RefreshRevision;
            }
            await refresh;
            lock (_par2AvailabilitySync)
            {
                if (revision == _par2InputsRevision || !force) return HasPar2Files();
            }
        }
    }

    private bool CanFindLoosePar2() => !RequiresRecoveredPathConfirmation && !string.IsNullOrWhiteSpace(SaveDirectory) &&
        ItemsSnapshot.Any(item => item.IsEnabled && !item.IsUnavailableForProcessing && item.IsReadyForPostProcessing &&
            ArchiveExtractionService.Instance.IsArchiveFile(item.SaveFilePath));

    internal void RestorePar2StepAvailability()
    {
        if (AutoExtractArchives && AutoPar2Repair && !HasPar2Files() && CanFindLoosePar2())
            SetPar2StepAvailability(true);
    }

    private async Task RefreshLoosePar2Async(long revision)
    {
        try
        {
            var cache = _looseIndexCache ??= new Par2RepairService.LooseIndexCache();
            bool available = await Par2RepairService.Instance.FindLoosePar2AvailabilityAsync(this, cache).ConfigureAwait(false);
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
                await dispatcher.InvokeAsync(Publish).Task.ConfigureAwait(false);
            else
                Publish();

            void Publish()
            {
                lock (_par2AvailabilitySync)
                {
                    if (revision != _par2InputsRevision) return;
                    _nextPar2Refresh = Environment.TickCount64 + 5000;
                    if (IsExtracting || Par2RepairService.Instance.IsPackageRepairing(Id)) return;
                    if (_hasLoosePar2 == available) return;
                    _hasLoosePar2 = available;
                }
                EnsureNextTaskSteps();
                OnPropertyChanged(nameof(IsFullyCompleted));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Warn("[Par2RepairService] Could not refresh PAR2 availability", ex);
        }
    }

    private void InvalidatePar2Availability(bool clearAvailability = false)
    {
        lock (_par2AvailabilitySync)
        {
            _par2InputsRevision++;
            _nextPar2Refresh = 0;
            // Keep the existing step until a refresh can decide whether its index still applies.
            if (clearAvailability) _hasLoosePar2 = false;
        }
    }

    internal void SetPar2StepAvailability(bool available)
    {
        lock (_par2AvailabilitySync)
        {
            _par2InputsRevision++;
            _hasLoosePar2 = available && !Par2RepairService.Instance.HasListedPar2(this);
        }
        EnsureNextTaskSteps();
    }

    partial void OnSaveDirectoryChanged(string value) => InvalidatePar2Availability(clearAvailability: true);
}
