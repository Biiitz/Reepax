# Drittanbieter-Lizenzen

Der von Reepax stammende Programmcode steht unter der MIT-Lizenz. Für die folgenden Komponenten gelten die jeweiligen Lizenzen und Urheberrechtshinweise der Anbieter. Biiitz hat das Reepax-Logo erstellt.

Die vollständigen Hinweise findest du unter **Lizenztexte** und **SharpCompress** in der Originalsprache.

| Komponente | Version | Lizenz | Quellen und Änderungen |
| --- | --- | --- | --- |
| par2cmdline-turbo | 1.5.0 | GPL-2.0-or-later | [Quellarchiv](https://github.com/animetosho/par2cmdline-turbo/releases/download/v1.5.0/par2cmdline-turbo-1.5.0.tar.xz) |
| adblock-rust | 0.13.3 | MPL-2.0, Abhängigkeiten unter eigenen Lizenzen | [Quellcode](https://github.com/brave/adblock-rust/tree/v0.13.3), [Anbindung und Lockdatei](https://github.com/Biiitz/Reepax/tree/main/native/adblock_bridge) |
| SharpCompress | 0.50.4-reepax.3 | MIT mit zusätzlichen Bedingungen, u. a. Ms-PL, JCraft, Apache-2.0 und UnRAR | [Ausgangsversion](https://github.com/adamhathcock/sharpcompress/tree/c083c6efd843a844b0c8f7878787360e815be781), [Anpassungen und Build-Skript](https://github.com/Biiitz/Reepax/tree/main/vendor/archive-decoder) |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | [Quellcode dieser Version](https://github.com/CommunityToolkit/dotnet/tree/35dfe7b12da0e64384bfaec7ebc0883196a89f9f) |
| Velopack SDK, Updater und Paketwerkzeug | 1.3.39-g8d2844f | MIT, enthaltene Komponenten unter eigenen Lizenzen | [Quellcode und Lizenz](https://github.com/velopack/velopack/tree/1.3.39-g8d2844f), [Hinweise](https://github.com/velopack/velopack/blob/1.3.39-g8d2844f/vendor/THIRD_PARTY_NOTICES.md). Die Paketwerkzeuge dienen dem Build. Der Updater wird mitgeliefert. |
| Microsoft.Web.WebView2 SDK | 1.0.4129.50 | BSD-3-Clause, eigene Bedingungen für die separat installierte Laufzeit | [SDK-Paket](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4129.50) |
| .NET Runtime und Windows Desktop Runtime mit System.Security.Cryptography.ProtectedData | 10.0.x | MIT mit Hinweisen zu Drittanbietern | [Laufzeit](https://github.com/dotnet/runtime/tree/release/10.0), [WPF](https://github.com/dotnet/wpf/tree/release/10.0). Die genauen Versionen stehen in Reepax.deps.json. |

## Audiodateien

Die MIT-Lizenz von Reepax gewährt keine Rechte an den Audiodateien. Als Quellen wurden [Pixabay](https://pixabay.com/sound-effects/search/notification/) und [React Bits Sound Lab](https://reactbits.dev/tools/sound-lab) genannt. Urheber, Originalseite und Lizenz sind noch nicht für jede Datei bestätigt.

- Die Anwendung enthält die 31 Benachrichtigungstöne unter `Assets/sounds`.
- Die Dateien `Assets/etc/toggle.wav` und `Assets/etc/untoggle.wav` sind nur im Quellrepository enthalten.

Die [Pixabay-Lizenz](https://pixabay.com/service/terms/) schränkt die eigenständige Weitergabe ein. Die [React-Bits-Lizenz](https://github.com/DavidHDev/react-bits/blob/main/LICENSE.md) unterscheidet zwischen der Nutzung von Exporten in einem Produkt und der Weitergabe der Töne selbst. Den Hinweis zu React Bits findest du unter **Lizenztexte**.

Prüfe vor der Weitergabe jeder Datei, ob die beabsichtigte Verwendung in der App, im öffentlichen Repository und in Quellarchiven erlaubt ist.
