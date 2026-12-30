# Build from source

Use Windows x64, .NET 10 SDK, Node.js 24, npm, and Inno Setup 6.7.3 or newer. Run from the checkout root. The project uses its current WPF, React/Vite, SQLite and WebView2 stack.

## Prerequisites

The release bundle includes the Inno Setup compiler under `tools/InnoSetup/ISCC.exe`. For an offline release, place the official Microsoft-signed x64 Fixed Version WebView2 CAB in _build/installer-prerequisites. With no explicit runtime argument the build prefers the newest local Fixed Version CAB, verifies its signature and packages it alongside the application. To build the Evergreen variant explicitly, download its standalone installer with the following commands.

```powershell
New-Item -ItemType Directory -Force '_build/installer-prerequisites' | Out-Null
curl.exe --fail --location --proto '=https' --proto-redir --proto '=https' 'https://go.microsoft.com/fwlink/?linkid=2124701' --output '_build/installer-prerequisites/MicrosoftEdgeWebView2RuntimeInstallerX64.exe'
if ($LASTEXITCODE) { throw 'WebView2 download failed' }
```

The release script verifies the Microsoft Authenticode signature, package version and hash. Do not use an old `dist/app` as a publish input. An isolated release build always chooses a new Run ID-scoped payload and Setup path under `%TEMP%` and rejects an existing isolated payload.

## Locked source build

`package-lock.json` is authoritative for WebUI dependencies; release builds use `npm ci` and do not copy `node_modules`. Each .NET project has `packages.lock.json`; restore uses NuGet locked mode. Build outputs are staged into a fresh Run ID-scoped folder outside the checkout. The candidate does not modify the existing 1.0.9 installation or run Setup.

```powershell
.\installer\Build-Release.ps1 -Isolated -WebView2FixedCab '.\_build\installer-prerequisites\Microsoft.WebView2.FixedVersionRuntime.158.0.4370.33.x64.cab' -OutputName 'Uninstaller77-Setup-1.0.11-x64-Offline'
```

The build compiles the React interface, publishes a self-contained win-x64 .NET payload, creates a payload inventory and SBOM, then compiles Setup. The isolated session manifest records hashes and paths. The unsigned test candidate and its SHA-256 are left in the session's `release` directory. No existing `dist` content is promoted or used.

For the UI alone:

```powershell
Push-Location app/WinUninstaller/WebUI
npm ci
npm test
npm run build
Pop-Location
```

## Outputs and safety

Release sessions under `%TEMP%/Uninstaller77/build-sessions/<RunId>/` contain fresh `app`, Setup, npm/NuGet caches, and build intermediates. Preserve them for review. No build session is automatically deleted. This candidate build only compiles; do not run the installer or an uninstaller as part of the source build.

A build without explicit signing inputs is unsigned. Signing is a separate distribution process and is not configured in this local test candidate.
