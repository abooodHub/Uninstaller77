# Safe engine regression

The uninstall verification regression links the shipping engine sources and uses only synthetic apps, in-memory Registry providers and in-memory SQLite. It does not read or write the Windows Registry, start an installer/uninstaller, or remove files.

From the checkout root:

```powershell
dotnet restore tests/Engine.Tests/Engine.Tests.csproj --locked-mode -p:NuGetAudit=false
dotnet build tests/Engine.Tests/Engine.Tests.csproj -c Release --no-restore
dotnet run --project tests/Engine.Tests/Engine.Tests.csproj -c Release --no-build -- --removal-verification-regression
```

This behavior-focused mode covers Steam App 208650, identity mismatches and orphan keys, HKCU/HKLM 32-bit and 64-bit mapping, delayed verification, no-relaunch retry, cancellation and timeout state separation, EXE/MSI/MSIX completion evidence, batch classification, and preserving prior SQLite audit history after late confirmation.

Other modes in `Program.cs` may read live inventory, create a Registry fixture, launch processes, install/remove packages, or modify owned temporary files. Review a mode's full call path and obtain separate authorization before using it. Historical report counts do not validate the current shipping behavior.
