<p align="center">
  <img src=".github/assets/cover.gif" width="100%" alt="Reepax" />
</p>

<p align="center">
  Reepax keeps related downloads in one package.<br />
  Paste your links, choose a folder, and let Reepax check and unpack the files.
</p>

<p align="center">
  <a href="https://github.com/Biiitz/Reepax/releases/latest/download/setup.exe"><img src=".github/assets/download.png" width="272" alt="Download Reepax for x64 — latest installer (setup.exe)" /></a>
  <a href="https://reepax.pages.dev/"><img src=".github/assets/website.png" width="136" alt="Visit the Reepax website" /></a>
  <a href="https://github.com/Biiitz/Reepax/releases"><img src=".github/assets/releases.png" width="136" alt="Browse all releases and release notes" /></a>
</p>

<p align="center">
  <sub>Windows 10/11 x64 &nbsp;·&nbsp; English / German &nbsp;·&nbsp; <a href="LICENSE">MIT</a></sub>
</p>

> **Reepax is still in early development.** Much of the app is unfinished. Features, defaults, and the interface may change significantly between releases.

## Four links, one package

A **package** groups files that belong together. In the example below, two parts of the North Ridge archive are complete, one is downloading, and one is queued. Collapse the package to track all four in a single row.

<p align="center">
  <a href=".github/assets/workspace.png"><img src=".github/assets/workspace.png" width="100%" alt="Example queue in Reepax. The North Ridge package is 66% complete, with two of four archive parts finished." /></a>
</p>

### Start your first download

1. Press <kbd>Ctrl</kbd> + <kbd>N</kbd> or select **Add new links**. Paste the links for all parts of the archive.
2. Name the package, choose a folder, and enable **Automatic extraction** if you want Reepax to unpack it.
3. Select **Add Package**. If a link opens a download page, use the built-in browser to start the transfer.

<p align="center">
  <img src=".github/assets/flow.png" width="100%" alt="Download, verify, and unpack." />
</p>

### While the files arrive

Pause one file or a whole package while the rest of the queue keeps moving. In **Download & Connections**, you can limit the speed, choose how many files download at once, and set the number of connections per file. Some servers allow only one.

### If a part is damaged

Reepax can use a checksum from the source to tell whether a file arrived intact. If the source also provides **PAR2 recovery files**, enable **Automatic PAR2 Archive Repair** before creating the package. Add the recovery files alongside the archive parts. With enough matching recovery data, Reepax can repair the archive before unpacking it.

### When the archive is ready

Unpack archives automatically or start extraction yourself. For a locked archive, Reepax can try your saved passwords. After a successful extraction, you can keep the original parts, move them to the Recycle Bin, or delete them.

**Resource-saving extraction** lowers processing priority and limits disk activity so you can keep working. Unpacking may take longer.

## Setup and preferences

<details>
<summary><strong>Install Reepax</strong></summary>

Download <a href="https://github.com/Biiitz/Reepax/releases/latest/download/setup.exe">setup.exe</a> and run the installer. The release includes the application runtime. The built-in browser also requires the WebView2 Runtime.

</details>

<details>
<summary><strong>Make the workspace yours</strong></summary>

Choose a light or dark theme and set an accent color for each. You can also rearrange the queue columns and change keyboard shortcuts.

<p align="center">
  <a href=".github/assets/appearance.png"><img src=".github/assets/appearance.png" width="100%" alt="Reepax appearance settings split diagonally between the light theme on the left and the dark theme on the right, with the accent color picker open." /></a>
</p>

</details>

<details>
<summary><strong>Work with download pages and copied links</strong></summary>

If a site asks you to choose a file or confirm a download, complete that step in the built-in browser. Reepax can block pop-ups and trackers while you navigate. Once the transfer starts, follow it in the queue.

To open the link dialog whenever you copy a download link, enable <strong>Clipboard Link Grabber</strong> in settings.

</details>

<details>
<summary><strong>What stays on your PC?</strong></summary>

Reepax stores settings, download state, and saved archive passwords locally with protection tied to your user account. You can turn diagnostic logging on or off under <strong>Create Logs &amp; Error Reports</strong>. Before sharing a report, remove private links, file paths, and account details.

</details>

## Feedback and development

Found a problem? Include your app version, what you did, and what happened. If you have a fix in mind, read the [contribution guide](CONTRIBUTING.md).

<p align="center">
  <a href="https://github.com/Biiitz/Reepax/issues"><img src=".github/assets/feedback.png" width="188" alt="Share feedback or report a problem" /></a>
</p>

<details>
<summary><strong>Build, run, and test from source</strong></summary>

Use the .NET 10 SDK and the WebView2 Runtime on a supported system. Run these commands from the repository root.

```powershell
dotnet build Reepax/Reepax.csproj -c Release
dotnet run --project Reepax/Reepax.csproj
dotnet test Reepax.Tests/Reepax.Tests.csproj
```

The [release workflow](https://github.com/Biiitz/Reepax/actions/workflows/release.yml) runs the full test suite and checks the installer before publication.

</details>

---

<p align="center">
  The original Reepax code is available under the <a href="LICENSE">MIT License</a>. Biiitz created the Reepax logo.<br />
  The MIT License excludes the <a href="legal/THIRD_PARTY_LICENSES.md#audio-files">audio files</a>. Third-party components retain their own licenses.
</p>

<p align="center">
  <a href="legal/THIRD_PARTY_LICENSES.md">Third-party licenses and notices</a> &nbsp;·&nbsp; <a href="legal/DISCLAIMER.md">Disclaimer</a>
</p>
