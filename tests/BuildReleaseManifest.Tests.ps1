$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $projectRoot 'installer\BuildRelease.Manifest.ps1')
. (Join-Path $projectRoot 'installer\PayloadInventory.ps1')
. (Join-Path $projectRoot 'tools\Clean-Project.ps1') -LibraryOnly
$passed = 0
function Check([bool]$Condition, [string]$Name) {
    if (-not $Condition) { throw "FAIL: $Name" }
    $script:passed++
    Write-Output "PASS: $Name"
}
function Expect-Rejection([scriptblock]$Action, [string]$Name) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    Check $rejected $Name
}

$runId = New-ReleaseRunId
Check ($runId -match '^\d{8}T\d{9}Z-[a-f0-9]{32}$') 'Run ID is UTC timestamp plus unique GUID'
$git = Get-ReleaseGitIdentity $projectRoot
Check ($git.commit -match '^[a-f0-9]{40,64}$' -and $git.modifiedPathCount -ge 0 -and $git.untrackedPathCount -ge 0) 'Git commit and dirty-state counts are read from the active checkout'
$retentionPolicy=Get-Content -LiteralPath (Join-Path $projectRoot 'installer\ReleaseRetention.Policy.json') -Raw | ConvertFrom-Json
Check ($retentionPolicy.releaseRetention.keepCurrentRelease -and $retentionPolicy.releaseRetention.trustedRollbackVersions -eq 2 -and !$retentionPolicy.buildSessions.automaticCleanup) 'Retention policy keeps current plus two trusted rollbacks and never auto-cleans'
$tempBase = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$runPaths = New-ReleaseRunPaths $projectRoot $tempBase $runId
Check ($runPaths.temporaryRoot.StartsWith($tempBase + '\', [StringComparison]::OrdinalIgnoreCase)) 'Build temp root is under the OS temporary directory'
Check ($runPaths.sessionRoot.StartsWith((Join-Path $projectRoot '_build\release-sessions') + '\', [StringComparison]::OrdinalIgnoreCase)) 'Session manifest root is isolated under _build/release-sessions'
Check ($runPaths.projectVolume -eq $runPaths.temporaryVolume -and $runPaths.projectVolume.StartsWith('\\?\Volume{',[StringComparison]::OrdinalIgnoreCase)) 'Project and TEMP physical Windows volume GUIDs match'
Expect-Rejection { New-ReleaseRunPaths $projectRoot $projectRoot $runId } 'Project checkout cannot be used as the temporary root'
$projectDrive=[IO.Path]::GetPathRoot($projectRoot).Substring(0,1)
$otherDrive=([char[]]'ABCDEFGHIJKLMNOPQRSTUVWXYZ' | Where-Object { [string]$_ -ne $projectDrive } | Select-Object -First 1)
$otherVolumeRoot=([string]$otherDrive) + ':\Uninstaller77Temp'
Expect-Rejection { New-ReleaseRunPaths $projectRoot $otherVolumeRoot $runId } 'Cross-volume staging is rejected to prevent copy-based promotion'

$fixtureRoot = Join-Path $tempBase ('Uninstaller77-BuildReleaseManifest.Tests-' + [guid]::NewGuid().ToString('N'))
$marker = Join-Path $fixtureRoot 'OWNED-BY-BuildReleaseManifest.Tests'
$markerToken = [guid]::NewGuid().ToString('N')
if (Test-Path -LiteralPath $fixtureRoot) { throw 'Temporary fixture collision; refusing to touch the pre-existing path.' }
try {
    New-Item -ItemType Directory -Path $fixtureRoot | Out-Null
    [IO.File]::WriteAllText($marker, $markerToken, [Text.UTF8Encoding]::new($false))
    $isolatedPaths=Get-ReleaseBuildOutputPaths $fixtureRoot
    Check ($isolatedPaths.baseIntermediateOutputPath.StartsWith($fixtureRoot+'\',[StringComparison]::OrdinalIgnoreCase) -and $isolatedPaths.baseOutputPath.StartsWith($fixtureRoot+'\',[StringComparison]::OrdinalIgnoreCase) -and -not $isolatedPaths.baseOutputPath.StartsWith($projectRoot+'\',[StringComparison]::OrdinalIgnoreCase)) 'Release MSBuild bin/obj/restore paths are isolated beneath the unique temp Run ID'
    $oldSetupPath=Join-Path $fixtureRoot 'Uninstaller77-Setup.exe'
    $oldChecksumPath=Join-Path $fixtureRoot 'Uninstaller77-Setup.sha256'
    [IO.File]::WriteAllText($oldSetupPath, 'owned rollback installer bytes', [Text.UTF8Encoding]::new($false))
    $oldSetupHash=(Get-FileHash -LiteralPath $oldSetupPath -Algorithm SHA256).Hash.ToUpperInvariant()
    [IO.File]::WriteAllText($oldChecksumPath, "$oldSetupHash  Uninstaller77-Setup.exe`n", [Text.ASCIIEncoding]::new())
    $verifiedPair=Get-VerifiedInstallerPair $oldSetupPath $oldChecksumPath 'Uninstaller77-Setup.exe'
    Check ($verifiedPair.sha256 -eq $oldSetupHash -and $verifiedPair.bytes -eq (Get-Item -LiteralPath $oldSetupPath).Length) 'Previous installer rollback is verified against its checksum before promotion'
    [IO.File]::WriteAllText($oldChecksumPath, (('0' * 64) + '  Uninstaller77-Setup.exe'), [Text.ASCIIEncoding]::new())
    Expect-Rejection { Get-VerifiedInstallerPair $oldSetupPath $oldChecksumPath 'Uninstaller77-Setup.exe' } 'Mismatched rollback checksum blocks promotion'
    $pairDir=Join-Path $fixtureRoot 'installer-pair';New-Item -ItemType Directory -Path $pairDir|Out-Null
    $currentSetup=Join-Path $pairDir 'current.exe';$candidateSetup=Join-Path $pairDir 'candidate.exe';$currentSum=Join-Path $pairDir 'current.sha256';$candidateSum=Join-Path $pairDir 'candidate.sha256'
    [IO.File]::WriteAllText($currentSetup,'same trusted setup');Copy-Item -LiteralPath $currentSetup -Destination $candidateSetup
    $pairHash=(Get-FileHash -LiteralPath $currentSetup -Algorithm SHA256).Hash.ToUpperInvariant()
    [IO.File]::WriteAllText($currentSum,"$pairHash  Uninstaller77-Setup.exe`n",[Text.ASCIIEncoding]::new());Copy-Item -LiteralPath $currentSum -Destination $candidateSum
    $verifiedFixture=[pscustomobject]@{sha256=$pairHash}
    Check (Test-IdenticalVerifiedInstallerPair $verifiedFixture $currentSum $candidateSetup $candidateSum) 'An identical checksum-verified Setup pair can be reused without creating a duplicate rollback copy'
    [IO.File]::AppendAllText($candidateSetup,'changed')
    Check (-not (Test-IdenticalVerifiedInstallerPair $verifiedFixture $currentSum $candidateSetup $candidateSum)) 'A changed Setup payload fails exact SHA-256 reuse verification'
    $payload = Join-Path $fixtureRoot 'payload'
    New-Item -ItemType Directory -Path $payload | Out-Null
    [IO.File]::WriteAllText((Join-Path $payload 'Uninstaller77.exe'), 'owned fixture payload', [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllText((Join-Path $payload 'evidence.log'), 'owned fixture evidence', [Text.UTF8Encoding]::new($false))
    $records = @(Get-ReleaseArtifactTree $projectRoot $payload 'build-temporary' 'review-after-30-days')
    Check ($records.Count -eq 2) 'Artifact inventory scans only the owned temporary fixture'
    $known = Get-FileHash -LiteralPath (Join-Path $payload 'Uninstaller77.exe') -Algorithm SHA256
    Check (($records | Where-Object path -eq (Join-Path $payload 'Uninstaller77.exe')).sha256 -eq $known.Hash.ToUpperInvariant()) 'Manifest SHA-256 comes from the actual file bytes'
    $expectedBytes = (Get-Item -LiteralPath (Join-Path $payload 'Uninstaller77.exe')).Length + (Get-Item -LiteralPath (Join-Path $payload 'evidence.log')).Length
    Check (($records | Measure-Object bytes -Sum).Sum -eq $expectedBytes) 'Manifest records exact file sizes'
    $inventoryDir=Join-Path $fixtureRoot 'inventory'
    $inventory=New-InstallerPayloadInventory $payload $inventoryDir
    Check ($inventory.Paths.Count -eq 1 -and $inventory.Paths[0] -eq 'Uninstaller77.exe') 'Installer file selection stays unchanged while temporary logs remain excluded'
    Check ($inventory.Artifacts.Count -eq 2 -and $inventory.Artifacts.sha256 -contains $known.Hash.ToUpperInvariant()) 'Release inventory returns one-pass SHA-256 records for all payload outputs'
    Check ((Get-Content -LiteralPath $inventory.VerificationInclude -Raw).Contains($known.Hash.ToUpperInvariant())) 'Installer verification include reuses the inventory hash'
    $treeA=Join-Path $fixtureRoot 'tree-a';$treeB=Join-Path $fixtureRoot 'tree-b'
    New-Item -ItemType Directory -Path $treeA,$treeB|Out-Null
    foreach($tree in @($treeA,$treeB)){
        [IO.File]::WriteAllText((Join-Path $tree 'release-manifest.json'),'{"product":"Uninstaller 77","version":"1.0.0"}')
        [IO.File]::WriteAllText((Join-Path $tree 'bin.exe'),'identical binary')
    }
    $treeMatch=Compare-VerifiedReleaseTrees $treeA $treeB
    Check ($treeMatch.identical -and $treeMatch.reason -eq 'full-relative-path-size-and-sha256-match') 'Payload reuse requires complete relative-path, byte-count and SHA-256 tree equality'
    [IO.File]::WriteAllText((Join-Path $treeB 'bin.exe'),'different binary')
    Check (-not (Compare-VerifiedReleaseTrees $treeA $treeB).identical) 'A same-named payload with different bytes is never treated as a duplicate'
    $outputManifestPath = Join-Path $fixtureRoot 'session-manifest.json'
    Write-ReleaseSessionManifest $outputManifestPath ([ordered]@{ schemaVersion=1; runId=$runId; gitCommit=$git.commit; artifacts=$records })
    $written = Get-Content -LiteralPath $outputManifestPath -Raw | ConvertFrom-Json
    Check ($written.runId -eq $runId -and @($written.artifacts).Count -eq 2) 'Session manifest writes and reads back with artifact records'
    $manifestHash=(Get-FileHash -LiteralPath $outputManifestPath -Algorithm SHA256).Hash.ToUpperInvariant()
    Check ((Get-Content -LiteralPath ($outputManifestPath + '.sha256') -Raw).Trim() -eq "$manifestHash  session-manifest.json") 'Detached sidecar records the current session manifest hash'
    Check ((Test-ReleaseManifestIntegrity $outputManifestPath).valid) 'Manifest SHA-256 is verified as integrity metadata'
    Check ((Test-ReleaseManifestIntegrity $outputManifestPath).reason -eq 'integrity-match-only') 'Manifest checksum is explicitly not publisher authentication'
    [IO.File]::AppendAllText($outputManifestPath, 'tamper')
    Check (-not (Test-ReleaseManifestIntegrity $outputManifestPath).valid) 'Manifest content changes are detected by the detached checksum'

    $sessionFixture=Join-Path $fixtureRoot 'lifecycle'
    New-Item -ItemType Directory -Path $sessionFixture | Out-Null
    $buildingManifest=Join-Path $sessionFixture 'session-manifest.building.json'
    Write-ReleaseSessionManifest $buildingManifest ([ordered]@{schemaVersion=1;runId=$runId;status='building'}) | Out-Null
    $buildingState=Get-ReleaseSessionState $sessionFixture
    Check ($buildingState.state -eq 'building-review' -and -not $buildingState.cleanable) 'An interrupted building status is review-only and never cleanable'
    $promotedManifest=Join-Path $sessionFixture 'session-manifest.promoted.json'
    try { Write-ReleaseSessionManifest $promotedManifest ([ordered]@{schemaVersion=1;runId=$runId;status='promoted'}) { throw 'simulated power loss before manifest publish' } | Out-Null } catch { }
    $writeInterrupted=Get-ReleaseSessionState $sessionFixture
    Check ($writeInterrupted.state -eq 'interrupted-manifest-write-review' -and -not $writeInterrupted.cleanable) 'Interrupted immutable manifest publication remains review-only'
    Check ((Test-ReleaseManifestIntegrity $buildingManifest).valid) 'An interrupted terminal-manifest write preserves the earlier building manifest and checksum'

    foreach($terminal in @('failed','promoted')) {
        $terminalPath=Join-Path $fixtureRoot ('state-'+$terminal)
        New-Item -ItemType Directory -Path $terminalPath | Out-Null
        Write-ReleaseSessionManifest (Join-Path $terminalPath ('session-manifest.'+$terminal+'.json')) ([ordered]@{schemaVersion=1;runId=$runId;status=$terminal}) | Out-Null
        $terminalState=Get-ReleaseSessionState $terminalPath
        $expectedState=if($terminal -eq 'failed'){'failed-review'}else{'promoted-retained'}
        Check ($terminalState.state -eq $expectedState -and -not $terminalState.cleanable) "$terminal lifecycle state is classified and never automatically cleanable"
    }

    $tempReviewRoot=Join-Path $fixtureRoot 'managed-temp-sessions'
    $oldRunRoot=Join-Path $tempReviewRoot $runId
    New-Item -ItemType Directory -Path $oldRunRoot -Force | Out-Null
    $tempManifestRoot=Join-Path $oldRunRoot 'session';New-Item -ItemType Directory -Path $tempManifestRoot|Out-Null
    Write-ReleaseSessionManifest (Join-Path $tempManifestRoot 'session-manifest.failed.json') ([ordered]@{schemaVersion=1;runId=$runId;status='failed'}) | Out-Null
    [IO.File]::WriteAllText((Join-Path $oldRunRoot 'failure.log'),'owned diagnostic fixture')
    $tempPreview=Get-ExternalBuildSessionReview $tempReviewRoot
    Check ($tempPreview.sessions.Count -eq 1 -and $tempPreview.sessions[0].status -eq 'failed' -and $tempPreview.sessions[0].fileCount -eq 3 -and -not $tempPreview.sessions[0].cleanable) 'Temporary-session preview reports lifecycle state and size while keeping failed sessions review-only'

    $projectFixture=Join-Path $fixtureRoot 'transaction-project'
    $tempFixture=Join-Path $fixtureRoot 'transaction-temp'
    $destinationRoot=Join-Path $projectFixture 'dist'
    $backupRoot=Join-Path $projectFixture '_build\archive'
    $stageRoot=Join-Path $tempFixture 'stage'
    $journalRoot=Join-Path $projectFixture '_build\release-sessions\'+$runId
    New-Item -ItemType Directory -Path $destinationRoot,$backupRoot,$stageRoot,$journalRoot -Force | Out-Null
    $destination=Join-Path $destinationRoot 'artifact.bin';$staged=Join-Path $stageRoot 'artifact.bin';$backup=Join-Path $backupRoot 'artifact.bin'
    [IO.File]::WriteAllText($destination,'previous trusted release')
    [IO.File]::WriteAllText($staged,'candidate release')
    $oldHash=(Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
    try { Invoke-ReleasePromotionTransaction @(@{Staged=$staged;Destination=$destination;Backup=$backup}) (Join-Path $projectFixture '_build\promotion.lock') $journalRoot $runId $projectFixture $tempFixture 2 } catch { }
    Check ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -eq $oldHash -and (Get-Content -LiteralPath $staged -Raw) -eq 'candidate release' -and -not (Test-Path -LiteralPath $backup)) 'Injected promotion failure restores the previous artifact and staged candidate'
    $journalFiles=@(Get-ChildItem -LiteralPath $journalRoot -Filter 'promotion-journal.*.json' -File)
    $journalStatuses=@($journalFiles | ForEach-Object { (Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json).status })
    Check ($journalStatuses -contains 'rolled-back' -and $journalFiles.Count -ge 6) 'Promotion rollback records immutable intent and recovery journal snapshots'

    $beforeFailure=(Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
    Expect-Rejection { Assert-ReleaseCommandSucceeded 1 'Simulated dotnet publish' } 'A failed build command is rejected before promotion'
    Expect-Rejection { Assert-ReleaseCommandSucceeded 1 'Simulated signing provider' } 'A failed signing provider is rejected before promotion'
    Check ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -eq $beforeFailure) 'Build and signing failure guards leave the previous release untouched'
} finally {
    $tempPrefix = [IO.Path]::GetFullPath($tempBase).TrimEnd('\') + '\'
    $resolvedFixture = [IO.Path]::GetFullPath($fixtureRoot)
    if ($resolvedFixture.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase) -and
        (Test-Path -LiteralPath $marker -PathType Leaf) -and [IO.File]::ReadAllText($marker) -eq $markerToken) {
        Remove-Item -LiteralPath $resolvedFixture -Recurse -Force
    } else {
        throw 'Temporary fixture ownership could not be proven; leaving it untouched.'
    }
}

$junction = Join-Path $projectRoot 'reports\iobit-ghidra-analysis\iobit-target'
if (Test-Path -LiteralPath $junction) {
    Expect-Rejection { Assert-NoReparsePath $junction } 'Existing project junction is rejected without following it'
    Expect-Rejection { Get-ReleaseTreeFiles $junction } 'Artifact tree walk rejects an existing junction before recursion'
}
Write-Output "RESULT: $passed passed; 0 failed; only an owned OS-temp fixture was created and removed"
