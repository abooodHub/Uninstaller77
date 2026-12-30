<p align="center"><img src="docs/site/assets/logo.png" width="112" height="112" alt="Uninstaller 77"></p>
<h1 align="center">Uninstaller 77</h1>
<p align="center">Windows application management, with a clear record of every uninstall attempt.</p>
<p align="center"><b>Version 1.1.2 · Windows 10 / 11 x64 · Arabic &amp; English · MIT</b></p>
<p align="center"><a href="https://abooodhub.github.io/Uninstaller77/">Product website</a> · <a href="README.ar.md">العربية</a> · <a href="https://github.com/abooodHub/Uninstaller77/releases/tag/v1.1.2">Download</a></p>

## Features

- **Application inventory:** search and sort Registry programs and current-user MSIX/AppX packages, with available publisher, version, size and uninstall-command information.
- **Sequential queues:** process the applications you selected one at a time, with elapsed time, current stage and separate successful, failed and skipped counts.
- **Per-app results:** retain observed exit codes and failure diagnostics on the correct application, including after a later item completes.
- **Reviewed cleanup:** inspect leftovers after verified removal. Eligible selected items can be cleaned, with recoverable backups for supported Registry entries.
- **Browser extensions:** inspect extensions by browser and profile, and open supported browsers’ own management pages to make changes.
- **Startup and installation monitoring:** review supported startup entries and enable or disable eligible ones. Record installation changes in a chosen folder and optional Registry key, then export the report.
- **Desktop workflow:** Arabic RTL / English LTR, CSV export, local history, and an Explorer context-menu action for application shortcuts.
- **Inventory tools:** compare baselines, save groups, inspect reported storage, and review portable executable candidates in a chosen folder.
- **WinGet and health:** review available updates, export WinGet lists, explicitly install selected packages, and inspect software health findings.
- **Removal evidence:** review expected impact and publisher guidance before removal, with actionable diagnostics and independent verification.

[▶ Watch the product video](https://youtu.be/bUDDOJ_9fTo)

## Screenshots

[Explore the full-size screenshot gallery](https://abooodhub.github.io/Uninstaller77/#gallery)

<table>
<tr>
<td width="50%"><a href="docs/site/assets/release-1-programs-ar.webp"><img src="docs/site/assets/release-1-programs-ar.webp" width="480" alt="Programs in Arabic"></a><br>Programs in Arabic</td>
<td width="50%"><a href="docs/site/assets/release-1-windows-apps.webp"><img src="docs/site/assets/release-1-windows-apps.webp" width="480" alt="Windows apps"></a><br>Windows apps</td>
</tr>
<tr>
<td width="50%"><a href="docs/site/assets/release-1-monitor.webp"><img src="docs/site/assets/release-1-monitor.webp" width="480" alt="Install Monitor"></a><br>Install Monitor</td>
<td width="50%"><a href="docs/site/assets/release-1-queue.webp"><img src="docs/site/assets/release-1-queue.webp" width="480" alt="Uninstall queue"></a><br>Uninstall queue</td>
</tr>
<tr>
<td width="50%"><a href="docs/site/assets/release-1-leftovers.webp"><img src="docs/site/assets/release-1-leftovers.webp" width="480" alt="Leftover review"></a><br>Leftover review</td>
<td width="50%"><a href="docs/site/assets/release-1-startup.webp"><img src="docs/site/assets/release-1-startup.webp" width="480" alt="Startup apps"></a><br>Startup apps</td>
</tr>
</table>

*Historical product screenshots from Release 1 (1.0.3), with demonstration data.*

## Version 1.1.2

The Windows x64 offline installer bundles .NET and the standalone WebView2 installer. Setup is unsigned unless a signing certificate is explicitly supplied. Review the release notes and SHA-256 before installation.

The generated candidate directory contains the Setup, SHA-256 file, build manifest, and payload inventory. Compare the hash with the adjacent `.sha256` file before testing.

```powershell
Get-FileHash .\Uninstaller77-Setup-1.1.2-x64-Offline.exe -Algorithm SHA256
```

## How uninstall results work

The app launches the registered vendor uninstaller and checks identity-specific removal evidence. A successful process launch or exit code `0` alone is not proof that removal finished. If a launcher is asynchronous or the registration still identifies the product, the operation remains unresolved for a later read-only check. A queue reaching **100%** means its items have been processed; it does not mean every application was removed. A stop request does not force-kill the vendor uninstaller.

The engine preserves registered EXE uninstall commands even under GUID-shaped keys. Third-party uninstallers may reject an operation or require user input. Windows protection can prevent removal of some packages.

## Build and verify

Run from the clean workspace root on Windows x64 with .NET 10 SDK, Node.js 24, and Inno Setup 6.7.3 or newer. The isolated release command runs locked `npm ci`, tests, TypeScript/Vite build, locked NuGet restore, self-contained .NET publish, manifest/SBOM creation, and Setup compilation without using the old payload as a publish input:

```powershell
./installer/Build-Release.ps1 -Isolated -WebView2Installer ./_build/installer-prerequisites/MicrosoftEdgeWebView2RuntimeInstallerX64.exe -OutputName Uninstaller77-Setup-1.1.2-x64-Offline
```

The normal application test and build instructions are in [docs/TESTING.md](docs/TESTING.md) and [docs/BUILDING.md](docs/BUILDING.md). No test performs removal against an installed third-party program.

See [BUILDING.md](docs/BUILDING.md) for build instructions and [TESTING.md](docs/TESTING.md) for validation scope.

```powershell
.\Build.ps1

dotnet run --project .\tests\Engine.Tests\Engine.Tests.csproj -c Release -- --report-dir .\_build\engine-tests
```

The application uses WPF, WebView2 and a bundled React/CSS interface. The static product page is in `docs/site/`. Local logs, databases, installers, dependency caches and historical evidence are excluded from Git.

## License and contributions

[MIT](LICENSE). Third-party components and browser marks retain their own terms; see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). Contributions should follow [CONTRIBUTING.md](CONTRIBUTING.md). Please redact personal paths and logs before opening an issue.
