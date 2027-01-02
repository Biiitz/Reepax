using System;
using System.IO;
using Microsoft.Win32.SafeHandles;
using Reepax.Models;

namespace Reepax.Services.Download;

// Size and write time change throughout a transfer. File identity survives renames.
internal readonly record struct PartialFileId(uint Volume, ulong Index)
{
    internal static PartialFileId? From(RejectedDownloadFiles.Identity? identity) =>
        identity is { Index: not 0 } ? new(identity.Volume, identity.Index) : null;

    internal static PartialFileId Read(SafeFileHandle handle) =>
        From(RejectedDownloadFiles.ReadIdentity(handle, requireSingleLink: true))
        ?? throw new IOException("Cannot identify the download working file.");

    internal bool Matches(string path) =>
        From(RejectedDownloadFiles.CaptureIdentity(path, requireSingleLink: true)) == this;
}

// Until publication, only working files with a recorded identity belong to the item.
internal sealed record PartialDownloadFiles(Guid ItemId, PartialFileId? Data, PartialFileId? Checkpoint)
{
    internal bool Matches(DownloadItem item, string part) =>
        ItemId == item.Id && Data?.Matches(part) == true && MatchesCheckpoint(part + ".segments");

    internal bool MatchesCheckpoint(string path) =>
        !Path.Exists(path) || Checkpoint?.Matches(path) == true;

    internal PartialDownloadFiles RebindVerifiedCopy(SafeFileHandle source, SafeFileHandle destination, bool checkpoint)
    {
        if (PartialFileId.From(RejectedDownloadFiles.ReadIdentity(source)) is not { } original ||
            original != (checkpoint ? Checkpoint : Data)) return this;
        var replacement = PartialFileId.Read(destination);
        return checkpoint ? this with { Checkpoint = replacement } : this with { Data = replacement };
    }
}
