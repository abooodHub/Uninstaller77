# Safe validation

The active regression path uses synthetic `InstalledApp` records, in-memory Registry providers and temporary in-memory SQLite. It does not read or write the real Windows Registry and does not launch an installer or uninstaller.

From the repository root:

```powershell
dotnet restore tests/Engine.Tests/Engine.Tests.csproj --locked-mode -p:NuGetAudit=false
dotnet build tests/Engine.Tests/Engine.Tests.csproj -c Release --no-restore
dotnet run --project tests/Engine.Tests/Engine.Tests.csproj -c Release --no-build -- --removal-verification-regression
```

The regression covers Steam Batman: Arkham Knight App 208650 registration identity, physically empty and orphan keys, HKCU/HKLM 32-bit and 64-bit view mapping, delayed removal and read-only recheck, exit-code/verification separation, timeout and cancellation states, batch classification, and SQLite history reconciliation that preserves initial evidence.

WebUI checks use locked dependencies:

```powershell
Push-Location app/WinUninstaller/WebUI
npm ci
npm test
npm run build
Pop-Location
```

The broad historical engine runner and acceptance scripts include live Registry fixtures, process launches, filesystem cleanup, AppX/MSI activity, or installer execution. Do not run those modes for this task. Only run newly reviewed fixture-only modes that use injected providers and memory databases. Do not edit the live Registry or start a real removal operation. Historical reports and pass counts are not evidence for the current source unless rerun against the current implementation.

## Residual discovery

Run `dotnet run --project tests/Engine.Tests -c Release --no-build -- --residual-discovery` after rebuilding the engine runner. It uses an owned temporary directory, a synthetic shell command and an in-memory SQLite database. The checks include capturing the identity before dispatch, restoring it after removal, treating a name-only match as uncertain, counting nested files separately and reporting an incomplete count.

The independent Registry mutation policy suite uses synthetic values and produces backup text in memory. Run `dotnet restore tests/RegistryResidual.PolicyTests --locked-mode` followed by `dotnet run --project tests/RegistryResidual.PolicyTests -c Release --no-restore`.

For an explicitly authorized local investigation, `--inspect-residual-identity <json-file>` takes a previously captured InstalledApp identity and prints the normal scanner's read-only findings and coverage gaps. This mode reads real filesystem and Registry evidence.
## Feature coverage notes

- Window picking resolves a window's process to an installed registration and opens the existing confirmation flow. Ambiguous matches require selection from the catalog.
- WinGet checks the configured `winget` source on demand. An upgrade requires selecting an exact ID from the latest report and confirming the interactive WinGet operation. Recheck afterward to establish the current version.
- Firefox inventory reads each local profile's `extensions.json`. Changes are made in Firefox's add-ons manager. Managed extensions remain read-only.
- Associated components are identified by a same-hive `ParentKeyName` registration. They can be required by the parent and are blocked from direct removal. This does not identify every third-party bundle.
- Older observed use uses the matching icon executable's Explorer UserAssist focus timestamp. Records may be incomplete and do not cover every launch. Missing records are never treated as evidence of non-use.
- Software Health links permission findings to Windows privacy settings and notification findings to Windows notification settings. Broad extension permissions are review indicators.
