# Shared, side-effect-limited helpers for release-session identity and manifests.

function New-ReleaseRunId([DateTimeOffset]$StartedAtUtc = [DateTimeOffset]::UtcNow) {
    return ($StartedAtUtc.ToUniversalTime().ToString('yyyyMMddTHHmmssfffZ', [Globalization.CultureInfo]::InvariantCulture) + '-' + [Guid]::NewGuid().ToString('N'))
}

function Assert-NoReparsePath([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    $root = [IO.Path]::GetPathRoot($full)
    $cursor = $root
    $relative = $full.Substring($root.Length)
    foreach ($segment in ($relative -split '[\\/]')) {
        if (!$segment) { continue }
        $cursor = Join-Path $cursor $segment
        if (Test-Path -LiteralPath $cursor) {
            $item = Get-Item -LiteralPath $cursor -Force
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Build path contains a junction, symbolic link or other reparse point: $cursor"
            }
        }
    }
    return $full
}

function Get-ReleaseVolumeIdentity([string]$Path) {
    $cursor=[IO.Path]::GetFullPath($Path)
    while(!(Test-Path -LiteralPath $cursor)){
        $parent=Split-Path -Parent $cursor
        if(!$parent -or $parent -eq $cursor){throw "Cannot resolve an existing volume path for: $Path"}
        $cursor=$parent
    }
    if(-not ('Uninstaller77.ReleaseVolumeApi' -as [type])){
        Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
namespace Uninstaller77 {
  public static class ReleaseVolumeApi {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool GetVolumePathName(string fileName, StringBuilder volumePathName, uint bufferLength);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool GetVolumeNameForVolumeMountPoint(string volumeMountPoint, StringBuilder volumeName, uint bufferLength);
  }
}

'@ -ErrorAction Stop
    }
    $mount=[Text.StringBuilder]::new(1024)
    if(-not [Uninstaller77.ReleaseVolumeApi]::GetVolumePathName($cursor,$mount,[uint32]$mount.Capacity)){throw "Windows could not resolve the volume mount point for: $cursor"}
    $volume=[Text.StringBuilder]::new(1024)
    if(-not [Uninstaller77.ReleaseVolumeApi]::GetVolumeNameForVolumeMountPoint($mount.ToString(),$volume,[uint32]$volume.Capacity)){throw "Windows could not identify the volume for: $cursor"}
    return $volume.ToString().TrimEnd('\').ToUpperInvariant()
}

function Get-ReleaseBuildOutputPaths([string]$TemporaryRoot) {
    $root=Assert-NoReparsePath $TemporaryRoot
    $intermediate=Join-Path $root 'msbuild\obj'
    $output=Join-Path $root 'msbuild\bin'
    Assert-NoReparsePath $intermediate | Out-Null
    Assert-NoReparsePath $output | Out-Null
    if(-not $intermediate.StartsWith($root.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase) -or -not $output.StartsWith($root.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'MSBuild outputs must remain below the unique temporary Run ID root.'}
    return [pscustomobject]@{baseIntermediateOutputPath=($intermediate.TrimEnd('\')+'\');projectExtensionsPath=($intermediate.TrimEnd('\')+'\');baseOutputPath=($output.TrimEnd('\')+'\')}
}

function New-ReleaseRunPaths([string]$ProjectRoot, [string]$TemporaryRoot, [string]$RunId) {
    $project = [IO.Path]::GetFullPath($ProjectRoot).TrimEnd('\')
    $tempBase = [IO.Path]::GetFullPath($TemporaryRoot).TrimEnd('\')
    if ($RunId -notmatch '^\d{8}T\d{9}Z-[a-f0-9]{32}$') { throw 'Invalid release Run ID.' }
    if ($tempBase.Equals($project, [StringComparison]::OrdinalIgnoreCase) -or
        $tempBase.StartsWith($project + '\', [StringComparison]::OrdinalIgnoreCase) -or
        $project.StartsWith($tempBase + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Build temporary storage must be outside the project checkout.'
    }
    $projectVolume=Get-ReleaseVolumeIdentity $project
    $temporaryVolume=Get-ReleaseVolumeIdentity $tempBase
    if (-not $temporaryVolume.Equals($projectVolume,[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Build temporary storage must be on the checkout volume so promotion uses same-volume moves.'
    }
    Assert-NoReparsePath $project | Out-Null
    Assert-NoReparsePath $tempBase | Out-Null
    $workRoot = Join-Path $tempBase (Join-Path 'Uninstaller77\build-sessions' $RunId)
    $sessionRoot = Join-Path $project (Join-Path '_build\release-sessions' $RunId)
    Assert-NoReparsePath $workRoot | Out-Null
    Assert-NoReparsePath $sessionRoot | Out-Null
    return [pscustomobject]@{ runId=$RunId; temporaryRoot=$workRoot; sessionRoot=$sessionRoot; projectVolume=$projectVolume; temporaryVolume=$temporaryVolume }
}

function Get-ReleaseGitIdentity([string]$ProjectRoot) {
    $commit = (& git -C $ProjectRoot rev-parse HEAD 2>$null)
    if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[a-fA-F0-9]{40,64}$') {
        throw 'Cannot record the checkout Git commit; release build stopped.'
    }
    $changes = @(& git -C $ProjectRoot -c core.quotepath=false status --porcelain=v1 --untracked-files=all 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot record the checkout Git state; release build stopped.' }
    $untracked = @($changes | Where-Object { $_ -match '^\?\?' }).Count
    $modified = $changes.Count - $untracked
    return [pscustomobject]@{ commit=$commit.Trim().ToLowerInvariant(); dirty=($changes.Count -gt 0); modifiedPathCount=$modified; untrackedPathCount=$untracked }
}

function Get-VerifiedInstallerPair([string]$SetupPath, [string]$ChecksumPath, [string]$ExpectedInstallerName) {
    $setupExists=Test-Path -LiteralPath $SetupPath -PathType Leaf
    $checksumExists=Test-Path -LiteralPath $ChecksumPath -PathType Leaf
    if (-not $setupExists -and -not $checksumExists) { return $null }
    if (-not $setupExists -or -not $checksumExists) { throw 'Existing rollback installer/checksum pair is incomplete; refusing release promotion.' }
    $setup=Assert-NoReparsePath $SetupPath
    $checksum=Assert-NoReparsePath $ChecksumPath
    $line=(Get-Content -LiteralPath $checksum -Raw).Trim()
    if ($line -notmatch '^([a-fA-F0-9]{64})\s+(\S+)\s*$' -or $Matches[2] -cne $ExpectedInstallerName) {
        throw 'Existing rollback checksum file is invalid or names a different installer.'
    }
    $actual=(Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($actual -ne $Matches[1].ToUpperInvariant()) { throw 'Existing rollback installer does not match its checksum.' }
    $item=Get-Item -LiteralPath $setup -Force
    return [pscustomobject]@{ path=$setup; checksumPath=$checksum; bytes=[long]$item.Length; sha256=$actual; checksumSHA256=(Get-FileHash -LiteralPath $checksum -Algorithm SHA256).Hash.ToUpperInvariant() }
}

function New-ReleaseArtifactRecord([string]$ProjectRoot, [string]$Path, [string]$Role, [string]$Retention, [string]$SHA256 = '') {
    $full = Assert-NoReparsePath $Path
    if (!(Test-Path -LiteralPath $full -PathType Leaf)) { throw "Release manifest artifact is missing: $full" }
    $item = Get-Item -LiteralPath $full -Force
    $hash = if ($SHA256) { $SHA256.ToUpperInvariant() } else { (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToUpperInvariant() }
    if ($hash -notmatch '^[A-F0-9]{64}$') { throw "Release manifest artifact has an invalid SHA-256: $full" }
    return [pscustomobject]@{
        path=$full
        projectRelativePath=if ($full.StartsWith(([IO.Path]::GetFullPath($ProjectRoot).TrimEnd('\') + '\'), [StringComparison]::OrdinalIgnoreCase)) { $full.Substring(([IO.Path]::GetFullPath($ProjectRoot).TrimEnd('\') + '\').Length) } else { $null }
        bytes=[long]$item.Length
        sha256=$hash
        role=$Role
        suggestedRetention=$Retention
    }
}

function Get-ReleaseArtifactTree([string]$ProjectRoot, [string]$Root, [string]$Role, [string]$Retention) {
    $files = @(Get-ReleaseTreeFiles $Root)
    return @($files | Sort-Object FullName | ForEach-Object {
        New-ReleaseArtifactRecord $ProjectRoot $_.FullName $Role $Retention
    })
}

function Get-ReleaseTreeFiles([string]$Root) {
    $fullRoot = Assert-NoReparsePath $Root
    if (!(Test-Path -LiteralPath $fullRoot -PathType Container)) { return @() }
    $files = [Collections.Generic.List[IO.FileInfo]]::new()
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($fullRoot)
    while ($pending.Count) {
        foreach ($entry in (Get-ChildItem -LiteralPath $pending.Pop() -Force -ErrorAction Stop)) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Artifact inventory refuses reparse points: $($entry.FullName)" }
            if ($entry.PSIsContainer) { $pending.Push($entry.FullName) } else { $files.Add([IO.FileInfo]$entry) }
        }
    }
    return @($files.ToArray())
}

function Write-DurableNewFile([string]$Path, [byte[]]$Bytes) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.Write($Bytes, 0, $Bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
}

function Write-ReleaseSessionManifest([string]$ManifestPath, [object]$Manifest, [scriptblock]$BeforePublish = $null) {
    $full = [IO.Path]::GetFullPath($ManifestPath)
    Assert-NoReparsePath $full | Out-Null
    $sidecar = $full + '.sha256'
    Assert-NoReparsePath $sidecar | Out-Null
    $parent = Split-Path -Parent $full
    if (!(Test-Path -LiteralPath $parent -PathType Container)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
    if ((Test-Path -LiteralPath $full) -or (Test-Path -LiteralPath $sidecar)) { throw "Session manifest generation already exists; manifests are immutable: $full" }
    $nonce = [Guid]::NewGuid().ToString('N')
    $pendingManifest = $full + '.pending-' + $nonce
    $pendingSidecar = $sidecar + '.pending-' + $nonce
    $jsonBytes = [Text.UTF8Encoding]::new($false).GetBytes((ConvertTo-Json -InputObject $Manifest -Depth 14) + [Environment]::NewLine)
    Write-DurableNewFile $pendingManifest $jsonBytes
    $manifestHash = (Get-FileHash -LiteralPath $pendingManifest -Algorithm SHA256).Hash.ToUpperInvariant()
    $sidecarBytes = [Text.ASCIIEncoding]::new().GetBytes("$manifestHash  $([IO.Path]::GetFileName($full))`n")
    Write-DurableNewFile $pendingSidecar $sidecarBytes
    if ($BeforePublish) { & $BeforePublish $pendingManifest $pendingSidecar }
    # Publish the checksum first. A crash between these two same-volume moves is
    # deliberately classified as incomplete; it can never look like success.
    [IO.File]::Move($pendingSidecar, $sidecar)
    [IO.File]::Move($pendingManifest, $full)
    return [pscustomobject]@{ path=$full; checksumPath=$sidecar; sha256=$manifestHash; authenticity='Integrity checksum only; not a digital signature or publisher identity.' }
}

function Test-ReleaseManifestIntegrity([string]$ManifestPath) {
    try {
        $full = Assert-NoReparsePath $ManifestPath
        $sidecar = $full + '.sha256'
        Assert-NoReparsePath $sidecar | Out-Null
        if (!(Test-Path -LiteralPath $full -PathType Leaf) -or !(Test-Path -LiteralPath $sidecar -PathType Leaf)) {
            return [pscustomobject]@{ valid=$false; reason='manifest-or-checksum-missing'; sha256=$null }
        }
        $line = (Get-Content -LiteralPath $sidecar -Raw).Trim()
        if ($line -notmatch '^([A-Fa-f0-9]{64})\s+(\S+)$' -or $Matches[2] -cne [IO.Path]::GetFileName($full)) {
            return [pscustomobject]@{ valid=$false; reason='checksum-format-or-name-invalid'; sha256=$null }
        }
        $actual = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToUpperInvariant()
        if ($actual -ne $Matches[1].ToUpperInvariant()) { return [pscustomobject]@{ valid=$false; reason='checksum-mismatch'; sha256=$actual } }
        return [pscustomobject]@{ valid=$true; reason='integrity-match-only'; sha256=$actual }
    } catch { return [pscustomobject]@{ valid=$false; reason=('read-error: ' + $_.Exception.Message); sha256=$null } }
}

function Get-ReleaseSessionState([string]$SessionRoot) {
    $root = Assert-NoReparsePath $SessionRoot
    if (!(Test-Path -LiteralPath $root -PathType Container)) {
        return [pscustomobject]@{ state='manifest-missing-review'; manifestPath=$null; status=$null; checksumValid=$false; authenticity='not-verified'; cleanable=$false; reason='session directory has no manifest root' }
    }
    $manifests = @(Get-ChildItem -LiteralPath $root -File -Force -ErrorAction Stop | Where-Object { $_.Name -match '^session-manifest\.(building|promoted|failed|candidate)\.json$' })
    $pending = @(Get-ChildItem -LiteralPath $root -File -Force -ErrorAction Stop | Where-Object { $_.Name -match '^session-manifest\..*\.pending-' })
    if (!$manifests.Count) {
        $state = if ($pending.Count) { 'interrupted-manifest-write-review' } else { 'manifest-missing-review' }
        return [pscustomobject]@{ state=$state; manifestPath=$null; status=$null; checksumValid=$false; authenticity='not-verified'; cleanable=$false; reason='no complete recognized manifest exists' }
    }
    $parsed = [Collections.Generic.List[object]]::new()
    $bad = [Collections.Generic.List[object]]::new()
    foreach ($file in $manifests) {
        $integrity = Test-ReleaseManifestIntegrity $file.FullName
        if (!$integrity.valid) { $bad.Add([pscustomobject]@{ path=$file.FullName; reason=$integrity.reason }); continue }
        try {
            $manifest = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
            if ($manifest.status -notin @('building','promoted','failed','candidate')) { throw 'unrecognized lifecycle status' }
            $parsed.Add([pscustomobject]@{ path=$file.FullName; status=[string]$manifest.status; manifest=$manifest; integrity=$integrity })
        } catch { $bad.Add([pscustomobject]@{ path=$file.FullName; reason=('invalid-json-or-status: ' + $_.Exception.Message) }) }
    }
    if ($bad.Count) {
        return [pscustomobject]@{ state='manifest-checksum-or-schema-review'; manifestPath=$null; status=$null; checksumValid=$false; authenticity='integrity-only; no publisher identity'; cleanable=$false; reason=@($bad.ToArray()) }
    }
    if ($pending.Count) {
        return [pscustomobject]@{ state='interrupted-manifest-write-review'; manifestPath=$null; status=$null; checksumValid=$false; authenticity='integrity-only; no publisher identity'; cleanable=$false; reason='pending manifest publication exists; manual review required even if an older terminal manifest is present' }
    }
    $statuses = @($parsed.status | Sort-Object -Unique)
    if (($statuses -contains 'promoted') -and ($statuses -contains 'failed')) {
        return [pscustomobject]@{ state='conflicting-terminal-manifests-review'; manifestPath=$null; status=$null; checksumValid=$true; authenticity='integrity-only; no publisher identity'; cleanable=$false; reason='both promoted and failed terminal manifests exist' }
    }
    $priority = @{ promoted=4; failed=3; candidate=2; building=1 }
    $selected = @($parsed | Sort-Object { $priority[$_.status] } -Descending | Select-Object -First 1)[0]
    $state = switch ($selected.status) {
        'promoted' { 'promoted-retained' }
        'failed' { 'failed-review' }
        'candidate' { 'candidate-retained' }
        default { if ($pending.Count) { 'interrupted-manifest-write-review' } else { 'building-review' } }
    }
    return [pscustomobject]@{ state=$state; manifestPath=$selected.path; status=$selected.status; checksumValid=$true; authenticity='Integrity checksum only; not a digital signature or publisher identity.'; cleanable=$false; reason=if($pending.Count){'pending manifest write exists; manual review required'}else{'session outputs are never cleanup candidates automatically'} }
}

function Write-ReleasePromotionJournal([string]$JournalPath, [object]$Entry) {
    $result = Write-ReleaseSessionManifest $JournalPath $Entry
    return $result
}

function Compare-VerifiedReleaseTrees([string]$ReferenceRoot, [string]$CandidateRoot) {
    $referenceManifest=Join-Path $ReferenceRoot 'release-manifest.json'
    $candidateManifest=Join-Path $CandidateRoot 'release-manifest.json'
    if (!(Test-Path -LiteralPath $referenceManifest -PathType Leaf) -or !(Test-Path -LiteralPath $candidateManifest -PathType Leaf)) { return [pscustomobject]@{ identical=$false; reason='release-manifest-missing'; bytes=0L; fileCount=0 } }
    try {
        $referenceInfo=Get-Content -LiteralPath $referenceManifest -Raw | ConvertFrom-Json
        $candidateInfo=Get-Content -LiteralPath $candidateManifest -Raw | ConvertFrom-Json
        if (!$referenceInfo.version -or !$candidateInfo.version) { return [pscustomobject]@{ identical=$false; reason='release-manifest-version-missing'; bytes=0L; fileCount=0 } }
        $left=Get-ReleaseTreeFiles $ReferenceRoot
        $right=Get-ReleaseTreeFiles $CandidateRoot
        if ($left.Count -ne $right.Count) { return [pscustomobject]@{ identical=$false; reason='file-count-differs'; bytes=0L; fileCount=$right.Count } }
        $records=[Collections.Generic.List[string]]::new()
        foreach($file in $left){$rel=$file.FullName.Substring(([IO.Path]::GetFullPath($ReferenceRoot).TrimEnd('\')+'\').Length);$records.Add($rel.ToLowerInvariant()+'|'+$file.Length+'|'+(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToUpperInvariant())}
        $other=[Collections.Generic.List[string]]::new()
        foreach($file in $right){$rel=$file.FullName.Substring(([IO.Path]::GetFullPath($CandidateRoot).TrimEnd('\')+'\').Length);$other.Add($rel.ToLowerInvariant()+'|'+$file.Length+'|'+(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToUpperInvariant())}
        $same=-not (Compare-Object @($records | Sort-Object) @($other | Sort-Object))
        return [pscustomobject]@{ identical=[bool]$same; reason=if($same){'full-relative-path-size-and-sha256-match'}else{'content-or-path-differs'}; bytes=[long](($right | Measure-Object Length -Sum).Sum); fileCount=$right.Count; referenceVersion=[string]$referenceInfo.version; candidateVersion=[string]$candidateInfo.version }
    } catch { return [pscustomobject]@{ identical=$false; reason=('verification-error: '+$_.Exception.Message); bytes=0L; fileCount=0 } }
}

function Test-IdenticalVerifiedInstallerPair([object]$VerifiedCurrent, [string]$CurrentChecksumPath, [string]$StagedSetupPath, [string]$StagedChecksumPath) {
    if (!$VerifiedCurrent) { return $false }
    try {
        $stagedHash=(Get-FileHash -LiteralPath $StagedSetupPath -Algorithm SHA256).Hash.ToUpperInvariant()
        if($stagedHash -ne [string]$VerifiedCurrent.sha256){return $false}
        $oldLine=(Get-Content -LiteralPath $CurrentChecksumPath -Raw).Trim()
        $newLine=(Get-Content -LiteralPath $StagedChecksumPath -Raw).Trim()
        return $oldLine -ceq $newLine
    } catch { return $false }
}

function Assert-ReleaseCommandSucceeded([int]$ExitCode, [string]$Operation) {
    if($ExitCode -ne 0){throw "$Operation failed with exit code $ExitCode. No release output was promoted."}
}

function Invoke-ReleasePromotionTransaction([object[]]$Changes, [string]$LockPath, [string]$JournalRoot, [string]$RunId, [string]$ProjectRoot, [string]$TemporaryRoot, [int]$FaultAfterOperation = 0) {
    $project = [IO.Path]::GetFullPath($ProjectRoot).TrimEnd('\') + '\'
    $temporary = [IO.Path]::GetFullPath($TemporaryRoot).TrimEnd('\') + '\'
    if (-not [IO.Path]::GetPathRoot($project).Equals([IO.Path]::GetPathRoot($temporary), [StringComparison]::OrdinalIgnoreCase)) { throw 'Promotion transaction requires same-volume project and temporary roots.' }
    $allowedRoots = @($project, $temporary)
    foreach ($path in @($LockPath,$JournalRoot) + @($Changes | ForEach-Object { @($_.Staged,$_.Destination,$_.Backup) })) {
        $fullPath=[IO.Path]::GetFullPath([string]$path)
        if (-not (@($allowedRoots | Where-Object { $fullPath.StartsWith($_,[StringComparison]::OrdinalIgnoreCase) }).Count)) { throw "Promotion path is outside project and temporary roots: $fullPath" }
        Assert-NoReparsePath $fullPath | Out-Null
    }
    $lockFull = Assert-NoReparsePath $LockPath
    $journalSequence=0
    $operations=0
    $promoted=[Collections.Generic.List[object]]::new()
    $backedUp=[Collections.Generic.List[object]]::new()
    $lock=[IO.File]::Open($lockFull,[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    $sequenceRef=[ref]$journalSequence
    $writeJournal = {
        param([ref]$Sequence,[string]$State,[string]$Action,[string]$Source,[string]$Destination)
        $Sequence.Value++
        $snapshot=[ordered]@{schemaVersion=1;runId=$RunId;status=$State;sequence=$Sequence.Value;action=$Action;source=$Source;destination=$Destination;recordedAtUtc=[DateTimeOffset]::UtcNow.ToString('O');automaticRecovery='transaction attempts rollback on caught failures; a power loss requires manual review'}
        $snapshotPath=Join-Path $JournalRoot ('promotion-journal.' + $RunId + '.' + $Sequence.Value.ToString('D4') + '.json')
        Write-ReleasePromotionJournal $snapshotPath $snapshot | Out-Null
    }
    try {
        & $writeJournal $sequenceRef 'promotion-prepared' 'prepared' '' ''
        foreach($change in $Changes) {
            foreach($path in @($change.Staged,$change.Destination,$change.Backup)) { Assert-NoReparsePath $path | Out-Null }
            if (Test-Path -LiteralPath $change.Destination) {
                & $writeJournal $sequenceRef 'backup-intent' 'move-existing-to-backup' $change.Destination $change.Backup
                $backupParent=Split-Path -Parent $change.Backup
                if(!(Test-Path -LiteralPath $backupParent -PathType Container)){New-Item -ItemType Directory -Path $backupParent -Force|Out-Null}
                Move-Item -LiteralPath $change.Destination -Destination $change.Backup
                $backedUp.Add($change)
                & $writeJournal $sequenceRef 'backup-complete' 'existing-moved-to-backup' $change.Destination $change.Backup
                $operations++
                if($FaultAfterOperation -gt 0 -and $operations -eq $FaultAfterOperation) { throw 'Injected promotion fault after backup move.' }
            }
            & $writeJournal $sequenceRef 'promotion-intent' 'move-staged-to-destination' $change.Staged $change.Destination
            Move-Item -LiteralPath $change.Staged -Destination $change.Destination
            $promoted.Add($change)
            & $writeJournal $sequenceRef 'promotion-complete' 'staged-moved-to-destination' $change.Staged $change.Destination
            $operations++
            if($FaultAfterOperation -gt 0 -and $operations -eq $FaultAfterOperation) { throw 'Injected promotion fault after staged move.' }
        }
        & $writeJournal $sequenceRef 'promotion-committed' 'commit' '' ''
    } catch {
        $originalError=$_.Exception.Message
        $recoveryErrors=[Collections.Generic.List[string]]::new()
        try { & $writeJournal $sequenceRef 'rollback-started' 'rollback-started' '' '' } catch { $recoveryErrors.Add('journal: '+$_.Exception.Message) }
        for($i=$promoted.Count-1;$i -ge 0;$i--) {
            $change=$promoted[$i]
            try { if(Test-Path -LiteralPath $change.Destination){Move-Item -LiteralPath $change.Destination -Destination $change.Staged} } catch { $recoveryErrors.Add($_.Exception.Message) }
        }
        for($i=$backedUp.Count-1;$i -ge 0;$i--) {
            $change=$backedUp[$i]
            try { if((Test-Path -LiteralPath $change.Backup) -and !(Test-Path -LiteralPath $change.Destination)){Move-Item -LiteralPath $change.Backup -Destination $change.Destination} } catch { $recoveryErrors.Add($_.Exception.Message) }
        }
        $rollbackState=if($recoveryErrors.Count){'rollback-needs-review'}else{'rolled-back'}
        try { & $writeJournal $sequenceRef $rollbackState 'rollback-finished' '' '' } catch { $recoveryErrors.Add('final-journal: '+$_.Exception.Message) }
        if($recoveryErrors.Count){throw "Promotion failed and requires recovery review: $originalError; $([string]::Join('; ',$recoveryErrors))"}
        throw "Promotion failed; previous destinations were restored: $originalError"
    } finally { $lock.Dispose() }
}
