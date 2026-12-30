param(
    [switch]$SkipBuild,
    [string]$Version = '',
    [string]$PayloadDir = '',
    [string]$OutputName = '',
    [string]$OutputDir = '',
    [string]$WebView2Installer = '',
    [string]$WebView2FixedCab = '',
    [string]$SignerScript = '',
    [string]$SigningPublisher = '',
    [switch]$KeepPreviousPayload,
    [switch]$Isolated
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'BuildRelease.Manifest.ps1')
if($Isolated -and $SkipBuild){throw 'Isolated Release validation requires the real React build and .NET publish; -SkipBuild is not allowed.'}
$releaseRetentionPolicyPath=Join-Path $PSScriptRoot 'ReleaseRetention.Policy.json'
if(!(Test-Path -LiteralPath $releaseRetentionPolicyPath -PathType Leaf)){throw 'Release retention policy is required; release build stopped.'}
$releaseRetentionPolicy=Get-Content -LiteralPath $releaseRetentionPolicyPath -Raw | ConvertFrom-Json
if($releaseRetentionPolicy.schemaVersion -ne 1 -or [int]$releaseRetentionPolicy.releaseRetention.trustedRollbackVersions -ne 2 -or $releaseRetentionPolicy.buildSessions.automaticCleanup -ne $false){throw 'Release retention policy is invalid or enables automatic cleanup.'}
$script:AllowedGeneratedRoot=''
$signedBuild = ![string]::IsNullOrWhiteSpace($SignerScript) -or ![string]::IsNullOrWhiteSpace($SigningPublisher)
if ($signedBuild) {
    if ([string]::IsNullOrWhiteSpace($SignerScript) -or [string]::IsNullOrWhiteSpace($SigningPublisher)) {
        throw 'Provide both -SignerScript and -SigningPublisher to produce a signed build.'
    }
    $signer = Get-Item -LiteralPath $SignerScript
    if ($signer.PSIsContainer -or $signer.Extension -ne '.ps1') { throw 'The signing provider must be a PowerShell script.' }
    $SignerScript = $signer.FullName
}
function Assert-WorkspacePath([string]$Path) {
    $resolved = [IO.Path]::GetFullPath($Path)
    $root = [IO.Path]::GetFullPath($projectRoot).TrimEnd('\')
    $insideProject=$resolved.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)
    $insideIsolated=(!$script:AllowedGeneratedRoot.Equals('') -and $resolved.StartsWith($script:AllowedGeneratedRoot.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase))
    if (!$insideProject -and !$insideIsolated) { throw 'Generated payload paths must stay inside the project or the exact isolated Run ID root.' }
    if($insideIsolated){Assert-NoReparsePath $resolved|Out-Null;return}
    $cursor = $resolved
    while ($cursor -ne $root) {
        if ((Test-Path -LiteralPath $cursor) -and ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Generated payload path contains a reparse point: $cursor"
        }
        $cursor = Split-Path -Parent $cursor
    }
}
function Assert-GeneratedDestination([string]$Path, [switch]$AllowDistRoot) {
    Assert-WorkspacePath $Path
    if(!$script:AllowedGeneratedRoot.Equals('') -and $Path.StartsWith($script:AllowedGeneratedRoot.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)){return}
    $dist = Join-Path $projectRoot 'dist'
    $build = Join-Path $projectRoot '_build'
    if (($AllowDistRoot -and $Path.Equals($dist, [StringComparison]::OrdinalIgnoreCase)) -or
        $Path.StartsWith($dist + '\', [StringComparison]::OrdinalIgnoreCase) -or
        $Path.StartsWith($build + '\', [StringComparison]::OrdinalIgnoreCase)) { return }
    throw 'Release destinations must be inside dist or _build. The dist root is reserved for installer files.'
}
function Assert-ExistingPayload([string]$Directory) {
    if (!(Test-Path -LiteralPath $Directory)) { return }
    $manifestPath = Join-Path $Directory 'release-manifest.json'
    Assert-WorkspacePath $manifestPath
    if (!(Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw 'Existing payload has no Uninstaller 77 release manifest.' }
    $previous = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    if ($previous.product -ne 'Uninstaller 77' -or $previous.version -notmatch '^\d+\.\d+\.\d+$') {
        throw 'Existing payload has an invalid Uninstaller 77 release manifest.'
    }
    $verifiedFiles = @{ 'Uninstaller77.exe' = $previous.exeSHA256; 'Uninstaller77.dll' = $previous.dllSHA256; 'wwwroot\index.html' = $previous.indexSHA256 }
    if ($previous.sbomSHA256) { $verifiedFiles['bom.cdx.json'] = $previous.sbomSHA256 }
    foreach ($entry in $verifiedFiles.GetEnumerator()) {
        $file = Join-Path $Directory $entry.Key
        Assert-WorkspacePath $file
        if ($entry.Value -notmatch '^[a-fA-F0-9]{64}$' -or !(Test-Path -LiteralPath $file -PathType Leaf) -or
            (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.Value) {
            throw "Existing payload does not match its release manifest: $($entry.Key)."
        }
    }
}
function Assert-BundledDesktopRuntime([string]$Directory, [string]$RuntimeVersion) {
    $config = Get-Content -LiteralPath (Join-Path $Directory 'Uninstaller77.runtimeconfig.json') -Raw | ConvertFrom-Json
    foreach ($framework in @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App')) {
        if (!($config.runtimeOptions.includedFrameworks | Where-Object { $_.name -eq $framework -and $_.version -eq $RuntimeVersion })) {
            throw "The payload must include $framework $RuntimeVersion."
        }
    }
    foreach ($file in @('coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'PresentationFramework.dll')) {
        if (!(Test-Path -LiteralPath (Join-Path $Directory $file) -PathType Leaf)) {
            throw "The self-contained payload is missing $file."
        }
    }
}
$projectFile = Join-Path $projectRoot 'app\WinUninstaller\WinUninstaller.csproj'
if (!$Version) {
    [xml]$projectDefinition = Get-Content -LiteralPath $projectFile -Raw
    $Version = [string]($projectDefinition.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
    if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'The project must declare a valid three-part release version.' }
}
if($Isolated -and (!([string]::IsNullOrWhiteSpace($PayloadDir)) -or !([string]::IsNullOrWhiteSpace($OutputDir)))){throw 'Isolated mode chooses exact Run ID-scoped output paths; do not supply PayloadDir or OutputDir.'}
if (!$PayloadDir) { $PayloadDir = Join-Path $projectRoot 'dist\app' }
$PayloadDir = [IO.Path]::GetFullPath($PayloadDir).TrimEnd('\')
if (!$OutputName) { $OutputName = 'Uninstaller77-Setup' }
if (!$OutputDir) { $OutputDir = Join-Path $projectRoot 'dist' }
$OutputDir = [IO.Path]::GetFullPath($OutputDir).TrimEnd('\')
if ($OutputName -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]*$') { throw 'Invalid installer output name.' }
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid release version.' }
$runStartedAt = [DateTimeOffset]::UtcNow
$runId = New-ReleaseRunId $runStartedAt
if ([string]::IsNullOrWhiteSpace($env:TEMP)) { throw 'TEMP must identify an external build-temporary directory.' }
$runPaths = New-ReleaseRunPaths $projectRoot $env:TEMP $runId
$workRoot = $runPaths.temporaryRoot
$sessionRoot = $runPaths.sessionRoot
if($Isolated){
    $script:AllowedGeneratedRoot=$workRoot
    $isolatedReleaseRoot=Join-Path $workRoot 'release'
    $PayloadDir=Join-Path $isolatedReleaseRoot 'app'
    $OutputDir=$isolatedReleaseRoot
    $sessionRoot=Join-Path $workRoot 'session'
    Write-Output "Isolated mode: payload and Setup outputs are confined to $isolatedReleaseRoot"
}
$buildingManifestPath = Join-Path $sessionRoot 'session-manifest.building.json'
$terminalManifestName=if($Isolated){'session-manifest.candidate.json'}else{'session-manifest.promoted.json'}
$promotedManifestPath = Join-Path $sessionRoot $terminalManifestName
$failedManifestPath = Join-Path $sessionRoot 'session-manifest.failed.json'
$archiveRoot=if($Isolated){Join-Path $workRoot 'rollback'}else{Join-Path $projectRoot '_build\archive'}
$archive=Join-Path $archiveRoot ('payload-before-' + $Version + '-' + $runId)
$promotionLockPath=if($Isolated){Join-Path $sessionRoot 'release-promotion.lock'}else{Join-Path $projectRoot '_build\release-promotion.lock'}
Assert-GeneratedDestination $PayloadDir
Assert-GeneratedDestination $OutputDir -AllowDistRoot
if ($OutputDir.Equals($PayloadDir, [StringComparison]::OrdinalIgnoreCase) -or
    $OutputDir.StartsWith($PayloadDir + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Setup output must not be inside the application payload.'
}
Assert-ExistingPayload $PayloadDir
if ($Isolated -and (Test-Path -LiteralPath $PayloadDir)) {
    throw 'An isolated release payload must start at a new path. Existing payloads are never publish inputs.'
}
if (!$WebView2FixedCab -and !$WebView2Installer) {
    $prerequisites = Join-Path $projectRoot '_build\installer-prerequisites'
    if (Test-Path -LiteralPath $prerequisites -PathType Container) {
        $localRuntime = Get-ChildItem -LiteralPath $prerequisites -File -Filter 'Microsoft.WebView2.FixedVersionRuntime.*.x64.cab' |
            Where-Object { $_.Name -match '^Microsoft\.WebView2\.FixedVersionRuntime\.\d+\.\d+\.\d+\.\d+\.x64\.cab$' } |
            Sort-Object { [Version]($_.Name -replace '^Microsoft\.WebView2\.FixedVersionRuntime\.|\.x64\.cab$','') } -Descending |
            Select-Object -First 1
        if ($localRuntime) { $WebView2FixedCab = $localRuntime.FullName }
    }
}
if ($WebView2FixedCab -and $WebView2Installer) {
    throw 'Specify either -WebView2FixedCab or -WebView2Installer.'
}
if ($WebView2FixedCab) {
    $webViewPackage = Get-Item -LiteralPath $WebView2FixedCab
    if ($webViewPackage.Name -notmatch '^Microsoft\.WebView2\.FixedVersionRuntime\.(\d+\.\d+\.\d+\.\d+)\.x64\.cab$') {
        throw 'Supply the official Microsoft WebView2 Fixed Version x64 CAB.'
    }
    $webViewRuntimeVersion = $Matches[1]
    if ([Version]$webViewRuntimeVersion -lt [Version]'156.0.4314.42') { throw 'The WebView2 Fixed Version package is older than the supported minimum.' }
} else {
    if (!$WebView2Installer) {
        $WebView2Installer = Join-Path $projectRoot '_build\installer-prerequisites\MicrosoftEdgeWebView2RuntimeInstallerX64.exe'
    }
    if (!(Test-Path -LiteralPath $WebView2Installer -PathType Leaf)) {
        throw 'WebView2 is required to build Setup. See docs/BUILDING.md or supply -WebView2FixedCab or -WebView2Installer.'
    }
    $webViewPackage = Get-Item -LiteralPath $WebView2Installer
    if ($webViewPackage.Name -ne 'MicrosoftEdgeWebView2RuntimeInstallerX64.exe') {
        throw 'Supply the official Microsoft WebView2 Evergreen Standalone x64 installer.'
    }
    $webViewRuntimeVersion = [string]$webViewPackage.VersionInfo.ProductVersion
}
$webViewSignature = Get-AuthenticodeSignature -LiteralPath $webViewPackage.FullName
if ($webViewSignature.Status -ne 'Valid' -or
    $webViewSignature.SignerCertificate.GetNameInfo([Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false) -ne 'Microsoft Corporation' -or
    $webViewPackage.Length -lt 50MB) {
    throw 'Supply the official Microsoft-signed WebView2 x64 package.'
}
$webViewHash = (Get-FileHash -LiteralPath $webViewPackage.FullName -Algorithm SHA256).Hash
$desktopRuntimeVersion = '10.0.14'
$gitIdentity = Get-ReleaseGitIdentity $projectRoot
$stagedPayload = Join-Path $workRoot 'app'
Assert-WorkspacePath $PayloadDir
Assert-WorkspacePath $OutputDir
Assert-WorkspacePath $sessionRoot
Assert-NoReparsePath $workRoot | Out-Null
if (Test-Path -LiteralPath $workRoot) { throw "Run ID collision in temporary output: $workRoot" }
if (Test-Path -LiteralPath $sessionRoot) { throw "Run ID collision in session manifests: $sessionRoot" }
if (Test-Path -LiteralPath $stagedPayload) { throw "Publish output must be a new directory: $stagedPayload" }
try {
New-Item -ItemType Directory -Path $workRoot, $sessionRoot -Force | Out-Null
$initialSessionManifest = [ordered]@{
    schemaVersion=1; product='Uninstaller 77'; sessionType='release-build'; runId=$runId
    version=$Version; status='building'; startedAtUtc=$runStartedAt.ToString('O')
    sessionManifestPath=$buildingManifestPath; sessionManifestChecksumPath=($buildingManifestPath + '.sha256')
    gitCommit=$gitIdentity.commit; gitDirty=[bool]$gitIdentity.dirty
    gitModifiedPathCount=[int]$gitIdentity.modifiedPathCount; gitUntrackedPathCount=[int]$gitIdentity.untrackedPathCount
    temporaryRoot=$workRoot; projectVolume=$runPaths.projectVolume; temporaryVolume=$runPaths.temporaryVolume; artifacts=@(); rollbackArtifacts=@()
}
Write-ReleaseSessionManifest $buildingManifestPath $initialSessionManifest
if (Test-Path -LiteralPath $PayloadDir) {
    Get-ReleaseTreeFiles $PayloadDir | Out-Null
}
if ($SkipBuild) {
    Copy-Item -LiteralPath $PayloadDir -Destination $stagedPayload -Recurse
} else {
    $stagedWebUi=if($Isolated){Join-Path $workRoot 'webui'}else{''}
    $webUiSource=Join-Path $projectRoot 'app\WinUninstaller\WebUI'
    if ($Isolated) {
        $stageSource = Join-Path $workRoot 'source'
        $inputs = @('app\WinUninstaller\WinUninstaller.csproj','app\WinUninstaller\Services\WebUiProtocol.cs',
            'app\WinUninstaller\Views\ProductTheme.Colors.cs','installer\Theme.iss','tools\Sync-Theme.mjs','tests\retired\WebUI')
        foreach ($name in @('src','tests','index.html','vite.config.ts','tsconfig.json','tsconfig.app.json','tsconfig.node.json','package.json','package-lock.json')) {
            $inputs += "app\WinUninstaller\WebUI\$name"
        }
        foreach ($relative in $inputs) {
            $destination = Join-Path $stageSource $relative
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
            Copy-Item -LiteralPath (Join-Path $projectRoot $relative) -Destination $destination -Recurse
        }
        $webUiSource = Join-Path $stageSource 'app\WinUninstaller\WebUI'
    }
    Push-Location $webUiSource
    try {
        & npm ci --cache (Join-Path $env:LOCALAPPDATA 'npm-cache') --no-audit --no-fund
        Assert-ReleaseCommandSucceeded $LASTEXITCODE 'locked WebUI dependency install'
        & npm test
        Assert-ReleaseCommandSucceeded $LASTEXITCODE 'React tests'
        if($Isolated){& npm run build -- --outDir $stagedWebUi}else{& npm run build}
        Assert-ReleaseCommandSucceeded $LASTEXITCODE 'React/TypeScript build'
        if ($Isolated) { & node tests/bundle-budget.mjs $stagedWebUi } else { & npm run budget }
        Assert-ReleaseCommandSucceeded $LASTEXITCODE 'WebUI bundle budget'
    } finally { Pop-Location }
    $msbuildOutputPaths=Get-ReleaseBuildOutputPaths $workRoot
    $localWebUiDirectory=if($Isolated){$stagedWebUi}else{Join-Path $projectRoot 'app\WinUninstaller\WebUI\dist'}
    $nugetPackageRoot=Join-Path $workRoot 'nuget-packages'
    & dotnet publish $projectFile -c Release -r win-x64 --self-contained true -o $stagedPayload `
        "-p:BaseIntermediateOutputPath=$($msbuildOutputPaths.baseIntermediateOutputPath)" `
        "-p:MSBuildProjectExtensionsPath=$($msbuildOutputPaths.projectExtensionsPath)" `
        "-p:BaseOutputPath=$($msbuildOutputPaths.baseOutputPath)" `
        "-p:RestorePackagesPath=$nugetPackageRoot" -p:RestoreLockedMode=true `
        "-p:LocalWebUiDirectory=$localWebUiDirectory" "-p:RuntimeFrameworkVersion=$desktopRuntimeVersion" -p:SkipLocalWebUiBuild=true -p:NuGetAudit=false
    Assert-ReleaseCommandSucceeded $LASTEXITCODE '.NET Release publish'
}
$fixedRuntimePath = Join-Path $stagedPayload 'WebView2Fixed'
if (Test-Path -LiteralPath $fixedRuntimePath) {
    Move-Item -LiteralPath $fixedRuntimePath -Destination (Join-Path $workRoot 'previous-fixed-webview2')
}
$webViewMode = 'Evergreen'
if ($WebView2FixedCab) {
    $webViewMode = 'FixedVersion'
    $cabOutput = Join-Path $workRoot 'webview2-cab'
    New-Item -ItemType Directory -Path $cabOutput | Out-Null
    & (Join-Path ([Environment]::SystemDirectory) 'expand.exe') '-F:*' $webViewPackage.FullName $cabOutput | Out-Null
    Assert-ReleaseCommandSucceeded $LASTEXITCODE 'WebView2 CAB extraction'
    $expandedRuntime = Join-Path $cabOutput $webViewPackage.BaseName
    $runtimeExe = Get-Item -LiteralPath (Join-Path $expandedRuntime 'msedgewebview2.exe')
    $runtimeSignature = Get-AuthenticodeSignature -LiteralPath $runtimeExe.FullName
    if ($runtimeExe.VersionInfo.ProductVersion -ne $webViewRuntimeVersion -or $runtimeSignature.Status -ne 'Valid' -or
        $runtimeSignature.SignerCertificate.GetNameInfo([Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false) -ne 'Microsoft Corporation') {
        throw 'The extracted WebView2 executable does not match the signed package.'
    }
    $runtimeStream = [IO.File]::OpenRead($runtimeExe.FullName)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($runtimeStream)
        try {
            if ($pe.PEHeaders.CoffHeader.Machine -ne [Reflection.PortableExecutable.Machine]::Amd64) {
                throw 'The extracted WebView2 executable is not x64.'
            }
        } finally { $pe.Dispose() }
    } finally { $runtimeStream.Dispose() }
    $fixedExeHash = (Get-FileHash -LiteralPath $runtimeExe.FullName -Algorithm SHA256).Hash
    $webViewDefines = @("/DExpectedFixedWebView2ExeSha=$fixedExeHash")
    Move-Item -LiteralPath $expandedRuntime -Destination $fixedRuntimePath
} else {
    $webViewDefines = @("/DWebView2Installer=$($webViewPackage.FullName)", "/DExpectedWebView2Sha=$webViewHash")
}
$exe = Join-Path $stagedPayload 'Uninstaller77.exe'
$dll = Join-Path $stagedPayload 'Uninstaller77.dll'
$index = Join-Path $stagedPayload 'wwwroot\index.html'
Assert-BundledDesktopRuntime $stagedPayload $desktopRuntimeVersion
if ((Get-Item -LiteralPath $exe).VersionInfo.FileVersion -ne "$Version.0") { throw 'Payload version does not match installer version.' }
$innoSigning = @()
if ($signedBuild) {
    $signingHost = (Get-Process -Id $PID).Path
    $signingVerifier = Join-Path $PSScriptRoot 'Sign-ReleaseFile.ps1'
    $signingConfig = Join-Path $workRoot 'signing.json'
    @{ signerScript = $SignerScript; publisher = $SigningPublisher } |
        ConvertTo-Json | Set-Content -LiteralPath $signingConfig -Encoding UTF8
    foreach ($file in @($exe, $dll)) {
        & $signingHost -NoProfile -NonInteractive -File $signingVerifier -ConfigPath $signingConfig -Path $file
        Assert-ReleaseCommandSucceeded $LASTEXITCODE 'Application signing'
    }
    # Inno expands $q to quotes and $f to the exact temporary file being signed.
    $innoCommand = '$q{0}$q -NoProfile -NonInteractive -File $q{1}$q -ConfigPath $q{2}$q -Path $f' -f
        $signingHost.Replace('$', '$$'), $signingVerifier.Replace('$', '$$'), $signingConfig.Replace('$', '$$')
    $signingToolName = 'Uninstaller77Release_' + [Guid]::NewGuid().ToString('N')
    $innoSigning = @("/DU77SignToolName=$signingToolName", "/S$signingToolName=$innoCommand")
}
$exeHash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
$dllHash = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash
$uiHash = (Get-FileHash -LiteralPath $index -Algorithm SHA256).Hash
$sbomPath = Join-Path $stagedPayload 'bom.cdx.json'
& (Join-Path $projectRoot 'tools\New-ReleaseSbom.ps1') -Version $Version -OutputPath $sbomPath `
    -NuGetLock (Join-Path $projectRoot 'app\WinUninstaller\packages.lock.json') `
    -NpmLock (Join-Path $projectRoot 'app\WinUninstaller\WebUI\package-lock.json') `
    -DesktopRuntimeVersion $desktopRuntimeVersion -WebView2RuntimeVersion $webViewRuntimeVersion -WebView2SHA256 $webViewHash | Out-Null
$sbomHash = (Get-FileHash -LiteralPath $sbomPath -Algorithm SHA256).Hash
$manifest = [ordered]@{ product='Uninstaller 77'; version=$Version; fileVersion="$Version.0"; builtAt=[DateTimeOffset]::Now.ToString('O'); exeSHA256=$exeHash; dllSHA256=$dllHash; indexSHA256=$uiHash; sbomSHA256=$sbomHash; desktopRuntimeVersion=$desktopRuntimeVersion; webView2Mode=$webViewMode; webView2RuntimeVersion=$webViewRuntimeVersion; signed=$signedBuild }
if ($WebView2FixedCab) {
    $manifest['webView2FixedCabSHA256'] = $webViewHash
    $manifest['webView2FixedExeSHA256'] = $fixedExeHash
} else { $manifest['webView2InstallerSHA256'] = $webViewHash }
if ($signedBuild) { $manifest['signingPublisher'] = $SigningPublisher }
$manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stagedPayload 'release-manifest.json') -Encoding UTF8
. (Join-Path $PSScriptRoot 'PayloadInventory.ps1')
$inventoryDirectory = Join-Path $workRoot 'inventory'
Assert-WorkspacePath $inventoryDirectory
$inventory = New-InstallerPayloadInventory $stagedPayload $inventoryDirectory
$compiler = $env:INNO_SETUP_COMPILER
if (!$compiler) { $compiler = Join-Path $projectRoot 'tools\InnoSetup\ISCC.exe' }
if (!(Test-Path -LiteralPath $compiler)) {
    $installedCompiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($installedCompiler) { $compiler = $installedCompiler.Source }
}
if (!(Test-Path -LiteralPath $compiler)) {
    throw 'Inno Setup 6.7.3 or newer is required. Install it separately and set INNO_SETUP_COMPILER to the full ISCC.exe path. The compiler is not redistributed with this source repository.'
}
& $compiler /Q @innoSigning @webViewDefines "/DAppVersion=$Version" "/DPayloadDir=$stagedPayload" "/DOutputName=$OutputName" "/DSetupOutputDir=$workRoot" "/DExpectedExeSha=$exeHash" "/DExpectedDllSha=$dllHash" "/DExpectedUiSha=$uiHash" "/DPayloadInstallList=$($inventory.InstallInclude)" "/DPayloadPreflightList=$($inventory.PreflightInclude)" "/DPayloadVerificationList=$($inventory.VerificationInclude)" (Join-Path $PSScriptRoot 'Uninstaller77.iss')
Assert-ReleaseCommandSucceeded $LASTEXITCODE 'Installer compilation'
$stagedSetup = Join-Path $workRoot "$OutputName.exe"
if ($signedBuild) {
    & $signingHost -NoProfile -NonInteractive -File $signingVerifier -ConfigPath $signingConfig -Path $stagedSetup -VerifyOnly
    Assert-ReleaseCommandSucceeded $LASTEXITCODE 'Final Setup signature verification'
}
$setupHash = (Get-FileHash -LiteralPath $stagedSetup -Algorithm SHA256).Hash
$stagedHash = Join-Path $workRoot "$OutputName.sha256"
"$setupHash  $OutputName.exe" | Set-Content -LiteralPath $stagedHash -Encoding ASCII
$setup = Join-Path $OutputDir "$OutputName.exe"
$checksum = Join-Path $OutputDir "$OutputName.sha256"
$previousPayload = $null
Assert-WorkspacePath $archive
$setupBackup = Join-Path $sessionRoot 'rollback'
New-Item -ItemType Directory -Path $OutputDir, (Split-Path -Parent $PayloadDir), (Split-Path -Parent $archive), $setupBackup -Force | Out-Null
$changes = @(
    @{ Staged=$stagedPayload; Destination=$PayloadDir; Backup=$archive },
    @{ Staged=$stagedSetup; Destination=$setup; Backup=(Join-Path $setupBackup 'setup.exe') },
    @{ Staged=$stagedHash; Destination=$checksum; Backup=(Join-Path $setupBackup 'setup.sha256') }
)
$rollbackArtifacts = [System.Collections.Generic.List[object]]::new()
Assert-ExistingPayload $PayloadDir
$verifiedOldSetup = Get-VerifiedInstallerPair $setup $checksum ($OutputName + '.exe')
if (Test-IdenticalVerifiedInstallerPair $verifiedOldSetup $checksum $stagedSetup $stagedHash) {
    Write-Output "Verified Setup is byte-identical to the current trusted installer ($($verifiedOldSetup.bytes) bytes); retaining the existing installer/checksum pair."
    $changes=@($changes | Where-Object { !$_.Destination.Equals($setup,[StringComparison]::OrdinalIgnoreCase) -and !$_.Destination.Equals($checksum,[StringComparison]::OrdinalIgnoreCase) })
}
foreach ($change in $changes) {
    Assert-WorkspacePath $change.Destination
    if (!(Test-Path -LiteralPath $change.Destination)) { continue }
    if ($change.Destination.Equals($PayloadDir, [StringComparison]::OrdinalIgnoreCase)) {
        $oldManifestPath = Join-Path $change.Destination 'release-manifest.json'
        $oldManifest = Get-Content -LiteralPath $oldManifestPath -Raw | ConvertFrom-Json
        $oldItems = @(Get-ReleaseTreeFiles $change.Destination)
        $oldBytes = [long](($oldItems | Measure-Object Length -Sum).Sum)
        $samePayload=Compare-VerifiedReleaseTrees $change.Destination $change.Staged
        if ($samePayload.identical) {
            Write-Output "Verified payload is byte-identical to trusted current reference ($($samePayload.bytes) bytes); retaining existing payload without creating another rollback archive."
            $changes=@($changes | Where-Object { !$_.Destination.Equals($PayloadDir,[StringComparison]::OrdinalIgnoreCase) })
            continue
        }
        $rollbackArtifacts.Add([pscustomobject]@{ path=$change.Backup; version=[string]$oldManifest.version; bytes=$oldBytes; sha256=(Get-FileHash -LiteralPath $oldManifestPath -Algorithm SHA256).Hash.ToUpperInvariant(); sha256Scope='release-manifest.json'; role='rollback-payload'; suggestedRetention='Current release or one of the two latest trusted rollback versions; published builds and unique evidence remain protected.' })
    } elseif ($verifiedOldSetup -and $change.Destination.Equals($setup, [StringComparison]::OrdinalIgnoreCase)) {
        $rollbackArtifacts.Add([pscustomobject]@{ path=$change.Backup; bytes=$verifiedOldSetup.bytes; sha256=$verifiedOldSetup.sha256; role='rollback-installer'; suggestedRetention='Retain as a trusted rollback release, subject to current plus last two versions policy and published-build protection.' })
    } elseif ($verifiedOldSetup -and $change.Destination.Equals($checksum, [StringComparison]::OrdinalIgnoreCase)) {
        $rollbackArtifacts.Add([pscustomobject]@{ path=$change.Backup; bytes=[long](Get-Item -LiteralPath $change.Destination).Length; sha256=$verifiedOldSetup.checksumSHA256; role='rollback-checksum'; suggestedRetention='Keep with its matching installer.' })
    } else {
        $rollbackRole = if ([IO.Path]::GetExtension($change.Destination) -ieq '.exe') { 'rollback-installer' } else { 'rollback-checksum' }
        $rollbackRecord = New-ReleaseArtifactRecord $projectRoot $change.Destination $rollbackRole 'Keep as a trusted rollback artifact until explicit retention review.'
        $rollbackRecord.path = $change.Backup
        $rollbackArtifacts.Add($rollbackRecord)
    }
}
if ($changes.Count) {
    Invoke-ReleasePromotionTransaction $changes $promotionLockPath $sessionRoot $runId $projectRoot $workRoot
}
if (Test-Path -LiteralPath $archive) { $previousPayload = $archive }
Get-FileHash -LiteralPath $setup -Algorithm SHA256 | Format-List
Write-Output "Installer: $setup"
if ($previousPayload) {
    Write-Output "Previous complete payload retained for rollback: $previousPayload"
}
if ($KeepPreviousPayload) { Write-Verbose '-KeepPreviousPayload is retained for compatibility; previous release payloads are now always kept.' }
$releaseArtifacts = [System.Collections.Generic.List[object]]::new()
foreach ($artifact in $inventory.Artifacts) {
    $artifactPath = Join-Path $PayloadDir $artifact.relativePath
    $artifactItem = Get-Item -LiteralPath $artifactPath -Force
    if ([long]$artifactItem.Length -ne [long]$artifact.bytes) {
        throw "Promoted payload size changed after its inventory was generated: $($artifact.relativePath)"
    }
    $releaseArtifacts.Add((New-ReleaseArtifactRecord $projectRoot $artifactPath 'release-payload' 'Retain while this version is current or selected as a rollback; otherwise require explicit retention review.' $artifact.sha256))
}
$releaseArtifacts.Add((New-ReleaseArtifactRecord $projectRoot $setup 'release-installer' 'Retain the current approved distribution installer; replace only through a reviewed release promotion.' $setupHash))
$checksumHash = (Get-FileHash -LiteralPath $checksum -Algorithm SHA256).Hash
$releaseArtifacts.Add((New-ReleaseArtifactRecord $projectRoot $checksum 'release-checksum' 'Retain with its matching installer.' $checksumHash))
$temporaryFiles = @(Get-ReleaseTreeFiles $workRoot)
$temporaryArtifacts = [pscustomobject]@{ path=$workRoot; fileCount=$temporaryFiles.Count; bytes=[long](($temporaryFiles | Measure-Object Length -Sum).Sum); role='build-temporary'; suggestedRetention='Keep outside the checkout; preview after 30 days; no automatic deletion.'; payloadHashesReusedFrom='artifacts' }
$sessionManifest = [ordered]@{
    schemaVersion=1
    product='Uninstaller 77'
    sessionType=if($Isolated){'isolated-release-candidate'}else{'release-build'}
    runId=$runId
    version=$Version
    fileVersion="$Version.0"
    sessionManifestPath=$promotedManifestPath
    sessionManifestChecksumPath=($promotedManifestPath + '.sha256')
    status=if($Isolated){'candidate'}else{'promoted'}
    startedAtUtc=$runStartedAt.ToString('O')
    completedAtUtc=[DateTimeOffset]::UtcNow.ToString('O')
    gitCommit=$gitIdentity.commit
    gitDirty=[bool]$gitIdentity.dirty
    gitModifiedPathCount=[int]$gitIdentity.modifiedPathCount
    gitUntrackedPathCount=[int]$gitIdentity.untrackedPathCount
    projectVolume=$runPaths.projectVolume
    temporaryVolume=$runPaths.temporaryVolume
    temporaryRoot=$workRoot
    temporaryClassification=[pscustomobject]@{ role='build-temporary'; suggestedRetention='Keep outside the checkout; review after 30 days. No automatic deletion is performed.' }
    webView2Mode=$webViewMode
    webView2RuntimeVersion=$webViewRuntimeVersion
    signed=[bool]$signedBuild
    releaseDisposition=if($Isolated -and !$signedBuild){'Unsigned Test Candidate'}elseif($Isolated){'Signed Isolated Test Candidate'}else{'Release promotion'}
    payloadRoot=$PayloadDir
    installerPath=$setup
    rollbackArtifacts=@($rollbackArtifacts.ToArray())
    artifacts=@($releaseArtifacts.ToArray())
    temporaryArtifacts=$temporaryArtifacts
    retentionPolicy=[ordered]@{
        policy=$releaseRetentionPolicy
        currentRelease='Keep current payload, setup and checksums together.'
        rollback='Keep the current release and last two distinct trusted rollback versions. Published installers and unique evidence remain protected.'
        testEvidence='Store under reports/test-evidence/<runId>, with test logs/results only.'
        referenceData='Keep Ghidra/JDK and source/reference material outside per-run reports; reference existing locations without copying.'
        generatedBuild='Keep intermediate output in the external temporary root; preview after 30 days; no automatic cleanup.'
    }
}
Write-ReleaseSessionManifest $promotedManifestPath $sessionManifest
Write-Output "Release Run ID: $runId"
Write-Output "Session manifest: $promotedManifestPath"
if($Isolated){if($signedBuild){Write-Output 'Classification: Signed Isolated Test Candidate'}else{Write-Output 'Classification: Unsigned Test Candidate'}}
} catch {
    $failure = $_
    try {
        if (Test-Path -LiteralPath $sessionRoot -PathType Container) {
            $partialFiles = if (Test-Path -LiteralPath $workRoot -PathType Container) { @(Get-ReleaseTreeFiles $workRoot) } else { @() }
            $partialArtifacts = [pscustomobject]@{ path=$workRoot; fileCount=$partialFiles.Count; bytes=[long](($partialFiles | Measure-Object Length -Sum).Sum); role='failed-build-temporary'; suggestedRetention='Keep outside checkout; manual review after 30 days; no automatic deletion.' }
            $failedManifest = [ordered]@{
                schemaVersion=1; product='Uninstaller 77'; sessionType='release-build'; runId=$runId
                version=$Version; status='failed'; startedAtUtc=$runStartedAt.ToString('O'); completedAtUtc=[DateTimeOffset]::UtcNow.ToString('O')
                sessionManifestPath=$failedManifestPath; sessionManifestChecksumPath=($failedManifestPath + '.sha256')
                gitCommit=$gitIdentity.commit; gitDirty=[bool]$gitIdentity.dirty
                gitModifiedPathCount=[int]$gitIdentity.modifiedPathCount; gitUntrackedPathCount=[int]$gitIdentity.untrackedPathCount
                projectVolume=$runPaths.projectVolume; temporaryVolume=$runPaths.temporaryVolume
                temporaryRoot=$workRoot; failure=$failure.Exception.Message; artifacts=$partialArtifacts
                retentionPolicy=[ordered]@{ failedBuild='Keep the manifest for diagnosis; temporary artifacts remain outside the checkout and are never removed automatically.' }
            }
            Write-ReleaseSessionManifest $failedManifestPath $failedManifest
        }
    } catch { Write-Warning "Could not write failure session manifest: $($_.Exception.Message)" }
    throw $failure
}
