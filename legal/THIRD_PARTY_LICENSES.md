<h1 align="center">Third-Party Licenses</h1>

Reepax's original code is covered by the [MIT License](../LICENSE). The components below retain their own licenses and copyright notices; they are not relicensed under Reepax's license.

Biiitz created the Reepax logo. See [Audio files](#audio-files) for the status of the sound assets.

See the [third-party notices](THIRD_PARTY_NOTICES.txt) and the [archive decoder licenses and notices](SHARPCOMPRESS_NOTICES.txt). The source references below identify upstream versions and, where applicable, local modifications.

| Component | Version | License | Source and local changes |
| --- | --- | --- | --- |
| par2cmdline-turbo | 1.5.0 | GPL-2.0-or-later | [Corresponding source archive](https://github.com/animetosho/par2cmdline-turbo/releases/download/v1.5.0/par2cmdline-turbo-1.5.0.tar.xz) |
| adblock-rust | 0.13.3 | MPL-2.0; dependencies retain their respective licenses | [Engine source](https://github.com/brave/adblock-rust/tree/v0.13.3), [bridge source and lockfile](https://github.com/Biiitz/Reepax/tree/main/native/adblock_bridge) |
| SharpCompress | 0.50.4-reepax.3 | MIT upstream, with [additional terms](SHARPCOMPRESS_NOTICES.txt) including Ms-PL, JCraft, Apache-2.0 and UnRAR | [Base source revision](https://github.com/adamhathcock/sharpcompress/tree/c083c6efd843a844b0c8f7878787360e815be781), [local corrections and rebuild script](https://github.com/Biiitz/Reepax/tree/main/vendor/archive-decoder) |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | [Exact source revision](https://github.com/CommunityToolkit/dotnet/tree/35dfe7b12da0e64384bfaec7ebc0883196a89f9f) |
| Velopack SDK, updater and packaging tool | 1.3.39-g8d2844f | MIT; bundled components retain their own licenses | [Versioned source and license](https://github.com/velopack/velopack/tree/1.3.39-g8d2844f), [upstream vendor notices](https://github.com/velopack/velopack/blob/1.3.39-g8d2844f/vendor/THIRD_PARTY_NOTICES.md). Packaging tools are used during builds. The generated updater is distributed with the application. |
| Microsoft.Web.WebView2 SDK | 1.0.4129.50 | BSD-3-Clause; the separately installed runtime has its own terms | [SDK package](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4129.50) |
| .NET Runtime and Windows Desktop Runtime (including System.Security.Cryptography.ProtectedData) | 10.0.x | MIT, with third-party notices | [Runtime source](https://github.com/dotnet/runtime/tree/release/10.0), [WPF source](https://github.com/dotnet/wpf/tree/release/10.0). See Reepax.deps.json for the runtime pack versions. |

## Audio files

Reepax's MIT license does not grant rights to the audio files. The project maintainer identified [Pixabay](https://pixabay.com/sound-effects/search/notification/) and [React Bits Sound Lab](https://reactbits.dev/tools/sound-lab) as sources. The original author, source page and applicable license have not been verified for each file.

- `Assets/sounds/1.wav` through `31.wav` are the notification sounds included in the desktop application.
- `Assets/etc/toggle.wav` and `Assets/etc/untoggle.wav` are present in the source repository and excluded from the desktop build.

The [Pixabay Content License](https://pixabay.com/service/terms/) restricts standalone distribution. The [React Bits license](https://github.com/DavidHDev/react-bits/blob/main/LICENSE.md) distinguishes use of exports in a product from redistribution of the sounds themselves. The React Bits notice is included in [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt).

Before redistributing any of these files, verify permission for the intended use, including distribution in the application, the public repository and source archives.
