namespace Reepax.Models;

public partial class DownloadPackage
{
    private bool _requiresRecoveredPathConfirmation;

    public bool RequiresRecoveredPathConfirmation
    {
        get => _requiresRecoveredPathConfirmation;
        set
        {
            if (SetProperty(ref _requiresRecoveredPathConfirmation, value)) InvalidatePar2Availability(clearAvailability: true);
        }
    }

    private void ApplyRecoveredSaveDirectory(string directory, bool persistChanges)
    {
        RequiresRecoveredPathConfirmation = true;
        SaveDirectory = directory;
        UpdateItemSaveFilePaths();
        if (persistChanges)
            Services.Storage.DownloadPersistenceService.Instance.RequestSave();
    }
}
