using System.IO;
using Reepax.Models;
using Reepax.Services.Download;

namespace Reepax.Tests;

internal static class PartialDownloadFixture
{
    // Tests that seed an interrupted transfer by hand must identify the files they created.
    internal static void Bind(DownloadItem item)
    {
        string part = item.SaveFilePath + ".part";
        var data = PartialFileId.From(RejectedDownloadFiles.CaptureIdentity(part))
            ?? throw new IOException("Missing test partial.");
        PartialFileId? checkpoint = File.Exists(part + ".segments")
            ? PartialFileId.From(RejectedDownloadFiles.CaptureIdentity(part + ".segments"))
                ?? throw new IOException("Missing test checkpoint.")
            : null;
        item.PartialFiles = new(item.Id, data, checkpoint);
    }
}
