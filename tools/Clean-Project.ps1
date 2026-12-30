[CmdletBinding()]
param(
    [ValidateSet('Plan', 'Execute')][string]$Mode = 'Plan',
    [string[]]$TargetPath = @(),
    [switch]$IncludeArchives,
    [string]$ApprovalManifest = '',
    [string]$PlanOutput = '',
    [switch]$SessionsOnly,
    [switch]$LibraryOnly
)

$ErrorActionPreference = 'Stop'
$script:Workspace = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot)).TrimEnd('\')
$script:WorkspacePrefix = $script:Workspace + '\'
. (Join-Path $script:Workspace 'installer\BuildRelease.Manifest.ps1')
$script:DefaultTargetPaths = @(
    'app\WinUninstaller\bin', 'app\WinUninstaller\obj',
    'app\WinUninstaller\WebUI\dist',
    'app\WinUninstaller\WebUI\node_modules\.vite',
    'app\WinUninstaller\WebUI\node_modules\.vite-temp',
    'app\WinUninstaller\WebUI\node_modules\.tmp',
    'tests\Engine.Tests\bin', 'tests\Engine.Tests\obj',
    'tests\ProductIntegrity.Tests\bin', 'tests\ProductIntegrity.Tests\obj',
    'tests\ControlCenter.Tests\bin', 'tests\ControlCenter.Tests\obj',
    'tests\RegistryResidual.PolicyTests\bin', 'tests\RegistryResidual.PolicyTests\obj'
)
$script:ArchiveLeafPattern = '^(payload-before-\d+\.\d+\.\d+-(?:[a-f0-9]{32}|\d{8}T\d{9}Z-[a-f0-9]{32})|setup-before-[A-Za-z0-9._-]+)$'

function Test-PathWithin([string]$Path, [string]$Parent) {
    $fullPath = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $fullParent = [IO.Path]::GetFullPath($Parent).TrimEnd('\')
    return $fullPath.Equals($fullParent, [StringComparison]::OrdinalIgnoreCase) -or
        $fullPath.StartsWith($fullParent + '\', [StringComparison]::OrdinalIgnoreCase)
}

function Resolve-WorkspacePath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'A target path is required.' }
    if ([WildcardPattern]::ContainsWildcardCharacters($Path)) { throw "Wildcards are not accepted in target paths: $Path" }
    $fullPath = [IO.Path]::GetFullPath($Path)
    if (-not (Test-PathWithin $fullPath $script:Workspace) -or
        $fullPath.Equals($script:Workspace, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Target must be a specific path below the project root: $fullPath"
    }
    return $fullPath
}

function Assert-NoReparseComponents([string]$Path) {
    $fullPath = Resolve-WorkspacePath $Path
    $relative = $fullPath.Substring($script:WorkspacePrefix.Length)
    $cursor = $script:Workspace
    foreach ($segment in ($relative -split '\\')) {
        $cursor = Join-Path $cursor $segment
        if (Test-Path -LiteralPath $cursor) {
            $entry = Get-Item -LiteralPath $cursor -Force
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Reparse point (junction/symlink) is not allowed in a cleanup path: $cursor"
            }
        }
    }
    return $fullPath
}

function Get-DefaultCandidateRelativePaths {
    return @($script:DefaultTargetPaths)
}

function Test-IsArchiveTarget([string]$Path) {
    $fullPath = [IO.Path]::GetFullPath($Path)
    $archiveRoot = Join-Path $script:Workspace '_build\archive'
    if (-not (Test-PathWithin $fullPath $archiveRoot)) { return $false }
    $relative = $fullPath.Substring(($archiveRoot.TrimEnd('\') + '\').Length)
    if ($relative.Contains('\')) { return $false }
    return $relative -cmatch $script:ArchiveLeafPattern
}

function Test-IsAllowedExplicitTarget([string]$Path, [bool]$ArchivesEnabled) {
    $fullPath = Resolve-WorkspacePath $Path
    $relative = $fullPath.Substring($script:WorkspacePrefix.Length)
    if ($relative -in $script:DefaultTargetPaths) { return $true }
    if ($relative.Equals('_build\Uninstaller77-Setup.exe', [StringComparison]::OrdinalIgnoreCase)) { return $true }
    if ($relative -match '^_build\\release-stage-[a-f0-9]{32}$') { return $true }
    if (Test-IsArchiveTarget $fullPath) {
        if (-not $ArchivesEnabled) { throw 'Archive targets require -IncludeArchives and an exact -TargetPath.' }
        if (-not (Test-Path -LiteralPath $fullPath -PathType Container)) { throw 'An archive target must be a complete existing directory, never an individual archive file.' }
        return $true
    }
    if ($relative -match '^(reports|dist|outputs|docs|app|tests|installer|tools|licenses)(\\|$)') {
        throw "Protected source, release or evidence path cannot be selected: $relative"
    }
    throw "Target is not an approved generated-output root: $relative"
}

function Get-WorkspaceGitChanges {
    $lines = @(& git -C $script:Workspace -c core.quotepath=false status --porcelain=v1 --untracked-files=all 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Could not verify Git state; refusing to produce an executable cleanup plan.' }
    $paths = [Collections.Generic.List[string]]::new()
    foreach ($line in $lines) {
        if ($line.Length -lt 4) { continue }
        $path = $line.Substring(3).Trim('"')
        # A rename/copy porcelain path may contain "old -> new"; protect both sides conservatively.
        foreach ($name in ($path -split ' -> ')) {
            if (-not [string]::IsNullOrWhiteSpace($name)) {
                $paths.Add([IO.Path]::GetFullPath((Join-Path $script:Workspace $name)))
            }
        }
    }
    return @($paths.ToArray())
}

function Test-TargetOverlapsDirtyPath([string]$Target, [string[]]$DirtyPaths) {
    foreach ($dirty in $DirtyPaths) {
        if ((Test-PathWithin $dirty $Target) -or (Test-PathWithin $Target $dirty)) { return $true }
    }
    return $false
}

function Test-BuildProcessActive([object[]]$Processes, [string]$WorkspacePath, [int]$CurrentProcessId = -1) {
    $names = @('dotnet.exe', 'msbuild.exe', 'vstest.console.exe', 'node.exe', 'npm.exe', 'vite.exe', 'iscc.exe', 'uninstaller77.enginetests.exe', 'pwsh.exe', 'powershell.exe')
    foreach ($process in $Processes) {
        if ($CurrentProcessId -gt 0 -and [int]$process.ProcessId -eq $CurrentProcessId) { continue }
        if ($process.Name -notin $names) { continue }
        $commandLine = [string]$process.CommandLine
        if ([string]::IsNullOrWhiteSpace($commandLine) -or $commandLine.IndexOf($WorkspacePath, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            return $true
        }
    }
    return $false
}

function Get-WorkspaceBuildProcesses {
    try {
        $processes = @(Get-CimInstance -ClassName Win32_Process -ErrorAction Stop | Select-Object Name, ProcessId, CommandLine)
        $relevant = [Collections.Generic.List[object]]::new()
        $buildNames = @('dotnet.exe', 'msbuild.exe', 'vstest.console.exe', 'node.exe', 'npm.exe', 'vite.exe', 'iscc.exe', 'uninstaller77.enginetests.exe')
        foreach ($process in $processes) {
            if ([int]$process.ProcessId -eq $PID) { continue }
            $name = ([string]$process.Name).ToLowerInvariant()
            $commandLine = [string]$process.CommandLine
            $inWorkspace = [string]::IsNullOrWhiteSpace($commandLine) -or $commandLine.IndexOf($script:Workspace, [StringComparison]::OrdinalIgnoreCase) -ge 0
            if ($name -in $buildNames -and $inWorkspace) { $relevant.Add($process); continue }
            if ($name -in @('pwsh.exe', 'powershell.exe')) {
                $looksLikeBuild = $commandLine -match '(?i)(Build-Release|Build\.ps1|npm\s+(ci|run)|dotnet\s+(build|publish|test)|ISCC\.exe)'
                if ($inWorkspace -and ($looksLikeBuild -or [string]::IsNullOrWhiteSpace($commandLine))) { $relevant.Add($process) }
            }
        }
        return [pscustomobject]@{ Available=$true; Processes=@($relevant.ToArray()); Error=$null }
    } catch {
        return [pscustomobject]@{ Available=$false; Processes=@(); Error=$_.Exception.Message }
    }
}

function Get-HashIndex([string]$IndexPath) {
    $index = @{}
    if ([string]::IsNullOrWhiteSpace($IndexPath) -or -not (Test-Path -LiteralPath $IndexPath -PathType Leaf)) { return $index }
    foreach ($row in (Import-Csv -LiteralPath $IndexPath)) {
        if ($row.status -eq 'OK' -and $row.sha256 -match '^[A-Fa-f0-9]{64}$') {
            $index[[IO.Path]::GetFullPath($row.absolute_path).ToLowerInvariant()] = [pscustomobject]@{ Bytes=[long]$row.bytes; SHA256=$row.sha256.ToUpperInvariant() }
        }
    }
    return $index
}

function Get-TargetFileSnapshot([string]$Target, [hashtable]$HashIndex) {
    $fullPath = Assert-NoReparseComponents $Target
    if (-not (Test-Path -LiteralPath $fullPath)) { throw "Target no longer exists: $fullPath" }
    $rootItem = Get-Item -LiteralPath $fullPath -Force
    if ($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Target is a reparse point: $fullPath" }
    $files = [Collections.Generic.List[IO.FileInfo]]::new()
    if (-not $rootItem.PSIsContainer) {
        $files.Add([IO.FileInfo]$rootItem)
    } else {
        $pending = [Collections.Generic.Stack[string]]::new()
        $pending.Push($fullPath)
        while ($pending.Count) {
            $directory = $pending.Pop()
            foreach ($entry in (Get-ChildItem -LiteralPath $directory -Force -ErrorAction Stop)) {
                if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                    throw "Cleanup refuses to recurse through or delete a reparse point: $($entry.FullName)"
                }
                if ($entry.PSIsContainer) { $pending.Push($entry.FullName) } else { $files.Add([IO.FileInfo]$entry) }
            }
        }
    }
    $snapshot = foreach ($file in ($files | Sort-Object FullName)) {
        $currentHash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToUpperInvariant()
        $key = $file.FullName.ToLowerInvariant()
        $cached = $HashIndex[$key]
        [pscustomobject]@{
            path=$file.FullName
            relativePath=$file.FullName.Substring($script:WorkspacePrefix.Length)
            bytes=[long]$file.Length
            sha256=$currentHash
            priorIndexMatch=[bool]($cached -and $cached.Bytes -eq $file.Length -and $cached.SHA256 -eq $currentHash)
        }
    }
    return @($snapshot)
}

function Get-ReleaseSessionReview([hashtable]$HashIndex) {
    $buildRoot = Join-Path $script:Workspace '_build'
    $roots = [Collections.Generic.List[IO.DirectoryInfo]]::new()
    if (Test-Path -LiteralPath $buildRoot -PathType Container) {
        foreach ($entry in (Get-ChildItem -LiteralPath $buildRoot -Directory -Force -ErrorAction Stop)) {
            if ($entry.Name -match '^release-stage-[a-f0-9]{32}$') { $roots.Add($entry) }
        }
        $newSessions = Join-Path $buildRoot 'release-sessions'
        if (Test-Path -LiteralPath $newSessions -PathType Container) {
            $sessionContainer = Get-Item -LiteralPath $newSessions -Force
            if ($sessionContainer.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point found at release session root: $newSessions" }
            foreach ($entry in (Get-ChildItem -LiteralPath $newSessions -Directory -Force -ErrorAction Stop)) { $roots.Add($entry) }
        }
    }
    $summaries = [Collections.Generic.List[object]]::new()
    $signatureGroups = @{}
    foreach ($root in $roots) {
        $fullRoot = Assert-NoReparseComponents $root.FullName
        $allFiles = [Collections.Generic.List[IO.FileInfo]]::new()
        $reparseFound = $false
        $pending = [Collections.Generic.Stack[string]]::new()
        $pending.Push($fullRoot)
        while ($pending.Count) {
            $directory = $pending.Pop()
            foreach ($entry in (Get-ChildItem -LiteralPath $directory -Force -ErrorAction Stop)) {
                if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { $reparseFound=$true; continue }
                if ($entry.PSIsContainer) { $pending.Push($entry.FullName) } else { $allFiles.Add([IO.FileInfo]$entry) }
            }
        }
        $bytes = [long](($allFiles | Measure-Object Length -Sum).Sum)
        $hasRollback = @($allFiles | Where-Object { $_.FullName -match '\\(previous|rollback)\\' -or [IO.Path]::GetExtension($_.Name) -in @('.exe','.dll','.msi') }).Count -gt 0
        $sessionManifestPath = Join-Path $fullRoot 'session-manifest.json'
        $hasSessionManifest = Test-Path -LiteralPath $sessionManifestPath -PathType Leaf
        $classification = if ($reparseFound) { 'protected-reparse-point' } elseif ($hasRollback) { 'protected-rollback-or-package' } elseif ($hasSessionManifest) { 'release-session-manifest-retained' } else { 'legacy-build-session-review' }
        $relativeRoot = $fullRoot.Substring($script:WorkspacePrefix.Length)
        $summaries.Add([pscustomobject]@{ path=$fullRoot; relativePath=$relativeRoot; fileCount=$allFiles.Count; bytes=$bytes; lastWriteTimeUtc=$root.LastWriteTimeUtc.ToString('O'); classification=$classification; candidateBytes=0; duplicateReference=$null; shaIndexComplete=$false })
        if ($reparseFound -or $hasRollback -or $hasSessionManifest -or !$allFiles.Count) { continue }
        $indexed = [Collections.Generic.List[object]]::new()
        $indexComplete = $true
        foreach ($file in $allFiles) {
            $key=$file.FullName.ToLowerInvariant(); $cached=$HashIndex[$key]
            if (!$cached -or [long]$cached.Bytes -ne [long]$file.Length) { $indexComplete=$false; break }
            $indexed.Add([pscustomobject]@{ relativePath=$file.FullName.Substring($fullRoot.TrimEnd('\').Length + 1); bytes=[long]$file.Length; sha256=$cached.SHA256 })
        }
        if (!$indexComplete) { continue }
        $signatureText = [string]::Join("`n", @($indexed | Sort-Object relativePath | ForEach-Object { $_.relativePath + '|' + $_.bytes + '|' + $_.sha256 }))
        $signature = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($signatureText)))
        if (!$signatureGroups.ContainsKey($signature)) { $signatureGroups[$signature]=[Collections.Generic.List[object]]::new() }
        $signatureGroups[$signature].Add([pscustomobject]@{ path=$fullRoot; bytes=$bytes; lastWriteTimeUtc=$root.LastWriteTimeUtc; indexedFiles=@($indexed.ToArray()) })
        ($summaries | Where-Object path -eq $fullRoot | Select-Object -First 1).shaIndexComplete=$true
    }
    $verifiedDuplicateGroups = [Collections.Generic.List[object]]::new()
    foreach ($group in $signatureGroups.Values) {
        if ($group.Count -lt 2) { continue }
        $currentSets = [Collections.Generic.List[object]]::new()
        foreach ($session in $group) {
            $snapshot = @(Get-TargetFileSnapshot $session.path $HashIndex)
            $records = @($snapshot | ForEach-Object { [pscustomobject]@{ relativePath=$_.path.Substring($session.path.TrimEnd('\').Length + 1); bytes=$_.bytes; sha256=$_.sha256 } } | Sort-Object relativePath)
            $currentSets.Add([pscustomobject]@{ path=$session.path; bytes=[long](($records | Measure-Object bytes -Sum).Sum); lastWriteTimeUtc=$session.lastWriteTimeUtc; records=$records })
        }
        $reference = @($currentSets | Sort-Object lastWriteTimeUtc -Descending | Select-Object -First 1)[0]
        $matches = @($currentSets | Where-Object {
            $_.records.Count -eq $reference.records.Count -and
            -not (Compare-Object ($_.records | ForEach-Object { $_.relativePath + '|' + $_.bytes + '|' + $_.sha256 }) ($reference.records | ForEach-Object { $_.relativePath + '|' + $_.bytes + '|' + $_.sha256 }))
        })
        if ($matches.Count -lt 2) { continue }
        $candidates = @($matches | Where-Object path -ne $reference.path)
        foreach ($candidate in $candidates) {
            $summary = $summaries | Where-Object path -eq $candidate.path | Select-Object -First 1
            $summary.candidateBytes=$candidate.bytes
            $summary.duplicateReference=$reference.path
            $summary.classification='verified-identical-generated-session; explicit approval required'
        }
        $verifiedDuplicateGroups.Add([pscustomobject]@{ referencePath=$reference.path; referenceBytes=$reference.bytes; candidatePaths=@($candidates.path); candidateBytes=[long](($candidates | Measure-Object bytes -Sum).Sum); fileCount=$reference.records.Count; files=$reference.records; verification='Current SHA-256 rechecked for duplicate session candidates only.' })
    }
    return [pscustomobject]@{ sessions=@($summaries.ToArray() | Sort-Object path); verifiedDuplicateGroups=@($verifiedDuplicateGroups.ToArray()); conditionalRecoverableBytes=[long](($summaries | Measure-Object candidateBytes -Sum).Sum) }
}

function Get-ExternalBuildSessionReview([string]$Root = '') {
    $managedRoot=if([string]::IsNullOrWhiteSpace($Root)){Join-Path ([IO.Path]::GetTempPath()) 'Uninstaller77\build-sessions'}else{[IO.Path]::GetFullPath($Root)}
    if (!(Test-Path -LiteralPath $managedRoot -PathType Container)) { return [pscustomobject]@{ root=$managedRoot; sessions=@(); totalBytes=0L; note='No managed temporary build-session root exists.' } }
    Assert-NoReparsePath $managedRoot | Out-Null
    $sessions=[Collections.Generic.List[object]]::new()
    foreach($run in (Get-ChildItem -LiteralPath $managedRoot -Directory -Force -ErrorAction Stop)) {
        Assert-NoReparsePath $run.FullName | Out-Null
        $pending=[Collections.Generic.Stack[string]]::new();$pending.Push($run.FullName)
        $files=[Collections.Generic.List[IO.FileInfo]]::new();$hasReparse=$false
        while($pending.Count){foreach($entry in (Get-ChildItem -LiteralPath $pending.Pop() -Force -ErrorAction Stop)){
            if($entry.Attributes -band [IO.FileAttributes]::ReparsePoint){$hasReparse=$true;continue}
            if($entry.PSIsContainer){$pending.Push($entry.FullName)}else{$files.Add([IO.FileInfo]$entry)}
        }}
        $manifestRoot=Join-Path $run.FullName 'session'
        if(!(Test-Path -LiteralPath $manifestRoot -PathType Container)){$manifestRoot=$run.FullName}
        $state=if($hasReparse){[pscustomobject]@{state='reparse-point-review';status=$null;checksumValid=$false;cleanable=$false}}else{Get-ReleaseSessionState $manifestRoot}
        $bytes=[long](($files|Measure-Object Length -Sum).Sum)
        $age=[Math]::Max(0,[int][Math]::Floor(([DateTimeOffset]::UtcNow-$run.LastWriteTimeUtc).TotalDays))
        $sessions.Add([pscustomobject]@{runId=$run.Name;path=$run.FullName;lastWriteTimeUtc=$run.LastWriteTimeUtc.ToString('O');ageDays=$age;status=$state.status;state=$state.state;checksumValid=[bool]$state.checksumValid;fileCount=$files.Count;bytes=$bytes;cleanable=$false;classification=if($state.state -eq 'promoted-retained'){'completed-session-review-only'}elseif($state.state -eq 'failed-review'){'failed-session-manual-review'}elseif($state.state -match 'building|interrupted'){'interrupted-or-active-manual-review'}else{'unclassified-manual-review'}})
    }
    return [pscustomobject]@{root=$managedRoot;sessions=@($sessions.ToArray()|Sort-Object ageDays -Descending);totalBytes=[long](($sessions|Measure-Object bytes -Sum).Sum);note='Preview only. All external temporary sessions remain non-cleanable, including old, failed, building and promoted sessions.'}
}

function Assert-TargetContentPolicy([string]$Target, [object[]]$Snapshot) {
    $relative = $Target.Substring($script:WorkspacePrefix.Length)
    if (Test-IsArchiveTarget $Target) {
        # An archive may only be considered as a complete, exact directory manifest.
        # Partial deletion of a payload (including WebView2/DLL files) is never allowed.
        if (@($Snapshot | Where-Object { $_.relativePath -match '\\WebView2Fixed\\' }).Count) {
            throw 'This archive contains WebView2Fixed; individual runtime/package contents are protected. Do not clean this archive with this tool.'
        }
        if (@($Snapshot | Where-Object { [IO.Path]::GetExtension($_.relativePath) -ieq '.dll' }).Count) {
            throw 'This archive contains DLL payload files; package payload archives are retained and are not cleanup targets.'
        }
    }
    if ($relative -match '^_build\\release-stage-[a-f0-9]{32}$') {
        if (@($Snapshot | Where-Object { $_.relativePath -match '\\previous\\' -or [IO.Path]::GetExtension($_.relativePath) -in @('.exe', '.dll', '.msi') }).Count) {
            throw 'Release stage contains a prior installer or binary payload; it is protected as rollback/package content.'
        }
    }
    if ($relative.Equals('_build\Uninstaller77-Setup.exe', [StringComparison]::OrdinalIgnoreCase) -and $Snapshot.Count -ne 1) {
        throw 'The single-file setup duplicate target must resolve to exactly one file.'
    }
}

function Get-CleanupPlan([string[]]$RequestedPaths, [bool]$ArchivesEnabled, [string]$HashIndexPath, [bool]$SessionsOnly = $false) {
    if ($ArchivesEnabled -and $RequestedPaths.Count -eq 0) { throw '-IncludeArchives requires one or more exact -TargetPath values; archives are never discovered by wildcard.' }
    if ($SessionsOnly -and $RequestedPaths.Count) { throw '-SessionsOnly cannot be combined with deletion target paths.' }
    $dirtyPaths = @(Get-WorkspaceGitChanges)
    $targets = [Collections.Generic.List[object]]::new()
    if ($RequestedPaths.Count) {
        foreach ($requested in $RequestedPaths) {
            $path = Resolve-WorkspacePath $requested
            if (-not (Test-IsAllowedExplicitTarget $path $ArchivesEnabled)) { throw "Target rejected: $path" }
            Assert-NoReparseComponents $path | Out-Null
            if (Test-TargetOverlapsDirtyPath $path $dirtyPaths) { throw "Target contains a modified or untracked Git path: $path" }
            $targets.Add([pscustomobject]@{ Path=$path; Reason='Exact user-selected path; requires full file/hash approval.' })
        }
    } elseif (-not $SessionsOnly) {
        foreach ($relative in (Get-DefaultCandidateRelativePaths)) {
            $path = Join-Path $script:Workspace $relative
            if (-not (Test-Path -LiteralPath $path)) { continue }
            Assert-NoReparseComponents $path | Out-Null
            if (Test-TargetOverlapsDirtyPath $path $dirtyPaths) { throw "Default output root overlaps a modified or untracked Git path: $path" }
            $targets.Add([pscustomobject]@{ Path=$path; Reason='Fixed compiler/build cache root; no archive or release package discovery.' })
        }
    }
    $index = Get-HashIndex $HashIndexPath
    $sessionReview = if (-not $RequestedPaths.Count) { Get-ReleaseSessionReview $index } else { [pscustomobject]@{ sessions=@(); verifiedDuplicateGroups=@(); conditionalRecoverableBytes=0L } }
    $externalSessionReview = if (-not $RequestedPaths.Count) { Get-ExternalBuildSessionReview } else { [pscustomobject]@{root='';sessions=@();totalBytes=0L;note='not scanned for explicit target plans'} }
    $entries = foreach ($target in $targets) {
        $snapshot = @(Get-TargetFileSnapshot $target.Path $index)
        Assert-TargetContentPolicy $target.Path $snapshot
        [pscustomobject]@{ targetPath=$target.Path; reason=$target.Reason; fileCount=$snapshot.Count; bytes=[long](($snapshot | Measure-Object bytes -Sum).Sum); files=$snapshot }
    }
    $processCheck = Get-WorkspaceBuildProcesses
    return [pscustomobject]@{
        schemaVersion=1
        mode='CleanupPlan'
        workspace=$script:Workspace
        generatedAtUtc=[DateTimeOffset]::UtcNow.ToString('O')
        approved=$false
        hashIndexPath=$HashIndexPath
        hashIndexUsed=[bool]$index.Count
        activeBuildProcessCheckAvailable=$processCheck.Available
        activeBuildProcesses=@($processCheck.Processes)
        activeBuildProcessCheckError=$processCheck.Error
        candidateFileCount=[long](($entries | Measure-Object fileCount -Sum).Sum)
        candidateBytes=[long](($entries | Measure-Object bytes -Sum).Sum)
        historicalSessions=$sessionReview.sessions
        externalTemporarySessions=$externalSessionReview.sessions
        externalTemporarySessionRoot=$externalSessionReview.root
        externalTemporarySessionBytes=$externalSessionReview.totalBytes
        verifiedDuplicateSessionGroups=$sessionReview.verifiedDuplicateGroups
        conditionalRecoverableSessionBytes=$sessionReview.conditionalRecoverableBytes
        targets=@($entries)
        notes=@('This is a read-only plan. Historical session candidates are informational only and are not executable targets.', 'To execute later, explicitly set approved=true in an approval manifest and pass exact target paths, -Execute, and -ApprovalManifest.', 'Archive roots require -IncludeArchives plus explicit exact paths; payload archives containing DLL/WebView2 files are rejected.', 'Current SHA-256 is rechecked only for indexed candidate session groups; all explicitly selected files are rehashed again at planning and execution time.')
    }
}

function Assert-ApprovalMatchesPlan([object]$Approval, [object]$CurrentPlan, [string[]]$RequestedPaths) {
    if (-not $Approval.approved) { throw 'Approval manifest is not explicitly approved=true.' }
    if ($Approval.schemaVersion -ne 1 -or $Approval.mode -ne 'CleanupPlan') { throw 'Unsupported approval manifest schema.' }
    if (-not ([string]$Approval.workspace).Equals($script:Workspace, [StringComparison]::OrdinalIgnoreCase)) { throw 'Approval manifest workspace does not match this checkout.' }
    $approvedTargets = @($Approval.targets | ForEach-Object { [IO.Path]::GetFullPath($_.targetPath) } | Sort-Object -Unique)
    $requestedTargets = @($RequestedPaths | ForEach-Object { Resolve-WorkspacePath $_ } | Sort-Object -Unique)
    if ($approvedTargets.Count -ne $requestedTargets.Count -or (Compare-Object $approvedTargets $requestedTargets)) {
        throw 'Command target paths must exactly equal the approved manifest target paths.'
    }
    if ($CurrentPlan.targets.Count -ne $Approval.targets.Count) { throw 'Approved target count changed.' }
    foreach ($current in $CurrentPlan.targets) {
        $approved = @($Approval.targets | Where-Object { [IO.Path]::GetFullPath($_.targetPath).Equals($current.targetPath, [StringComparison]::OrdinalIgnoreCase) }) | Select-Object -First 1
        if (-not $approved) { throw "Target is absent from approval manifest: $($current.targetPath)" }
        $approvedFiles = @($approved.files | ForEach-Object { [pscustomobject]@{ Key=([IO.Path]::GetFullPath((Join-Path $script:Workspace $_.relativePath))).ToLowerInvariant(); Bytes=[long]$_.bytes; Hash=([string]$_.sha256).ToUpperInvariant() } } | Sort-Object Key)
        $currentFiles = @($current.files | ForEach-Object { [pscustomobject]@{ Key=([IO.Path]::GetFullPath($_.path)).ToLowerInvariant(); Bytes=[long]$_.bytes; Hash=([string]$_.sha256).ToUpperInvariant() } } | Sort-Object Key)
        if ($approvedFiles.Count -ne $currentFiles.Count) { throw "File set changed since approval: $($current.targetPath)" }
        for ($i=0; $i -lt $approvedFiles.Count; $i++) {
            if ($approvedFiles[$i].Key -ne $currentFiles[$i].Key -or $approvedFiles[$i].Bytes -ne $currentFiles[$i].Bytes -or $approvedFiles[$i].Hash -ne $currentFiles[$i].Hash) {
                throw "File path, size or SHA-256 changed since approval: $($currentFiles[$i].Key)"
            }
        }
    }
}

function Test-ApprovalFileEntry([object]$Approved, [string]$Path, [long]$Bytes, [string]$SHA256) {
    return ([IO.Path]::GetFullPath([string]$Approved.path).Equals([IO.Path]::GetFullPath($Path), [StringComparison]::OrdinalIgnoreCase) -and
        [long]$Approved.bytes -eq $Bytes -and ([string]$Approved.sha256).Equals($SHA256, [StringComparison]::OrdinalIgnoreCase))
}

function Test-ArchiveSelection([string]$Path, [bool]$ArchivesEnabled) {
    if (-not (Test-IsArchiveTarget $Path)) { return $false }
    return $ArchivesEnabled
}

function Write-PlanOutput([object]$Plan, [string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return }
    $full = Resolve-WorkspacePath $Path
    $approvedDir = Join-Path $script:Workspace 'reports\project-health-audit'
    if (-not (Test-PathWithin $full $approvedDir)) { throw 'Plan files may only be written under reports\project-health-audit.' }
    Assert-NoReparseComponents $full | Out-Null
    $json = ConvertTo-Json -InputObject $Plan -Depth 10
    $stream = [IO.File]::Open($full, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $writer=[IO.StreamWriter]::new($stream,[Text.UTF8Encoding]::new($false));$writer.WriteLine($json);$writer.Flush() } finally { if($writer){$writer.Dispose()}else{$stream.Dispose()} }
}

if (-not $LibraryOnly) {
$ErrorActionPreference = 'Stop'
if ($Mode -eq 'Execute' -and $SessionsOnly) { throw '-SessionsOnly is a preview-only option and cannot be combined with -Execute.' }
    $defaultIndex = Join-Path $script:Workspace 'reports\project-health-audit\Artifact-SHA256-Inventory.csv'
    $hashIndexPath = if (Test-Path -LiteralPath $defaultIndex -PathType Leaf) { $defaultIndex } else { '' }
    if ($Mode -eq 'Plan') {
        $plan = Get-CleanupPlan $TargetPath ([bool]$IncludeArchives) $hashIndexPath ([bool]$SessionsOnly)
        Write-PlanOutput $plan $PlanOutput
        ConvertTo-Json -InputObject $plan -Depth 10
    } else {
        if (-not $TargetPath.Count) { throw '-Execute requires exact -TargetPath values from the approved manifest.' }
        if ([string]::IsNullOrWhiteSpace($ApprovalManifest)) { throw '-Execute requires -ApprovalManifest.' }
        $approvalPath = Resolve-WorkspacePath $ApprovalManifest
        Assert-NoReparseComponents $approvalPath | Out-Null
        if (-not (Test-Path -LiteralPath $approvalPath -PathType Leaf)) { throw 'Approval manifest file does not exist.' }
        $active = Get-WorkspaceBuildProcesses
        if (-not $active.Available) { throw "Could not verify active build processes; refusing execution: $($active.Error)" }
        if (@($active.Processes).Count) { throw 'A build/test/release process is active in this workspace; refusing execution.' }
        $plan = Get-CleanupPlan $TargetPath ([bool]$IncludeArchives) $hashIndexPath
        $approval = Get-Content -LiteralPath $approvalPath -Raw | ConvertFrom-Json
        Assert-ApprovalMatchesPlan $approval $plan $TargetPath
        # Re-snapshot after approval validation, then check process state again immediately
        # before deletion so changes during the approval check invalidate the operation.
        $active = Get-WorkspaceBuildProcesses
        if (-not $active.Available) { throw "Could not verify active build processes; refusing execution: $($active.Error)" }
        if (@($active.Processes).Count) { throw 'A build/test/release process became active; refusing execution.' }
        $plan = Get-CleanupPlan $TargetPath ([bool]$IncludeArchives) $hashIndexPath
        Assert-ApprovalMatchesPlan $approval $plan $TargetPath
        $active = Get-WorkspaceBuildProcesses
        if (-not $active.Available) { throw "Could not verify active build processes; refusing execution: $($active.Error)" }
        if (@($active.Processes).Count) { throw 'A build/test/release process became active; refusing execution.' }
        # Execution is implemented for later, explicitly approved use. This call path was not used in this task.
        foreach ($target in $plan.targets) {
            Assert-NoReparseComponents $target.targetPath | Out-Null
            Remove-Item -LiteralPath $target.targetPath -Recurse -Force
        }
        $plan.mode='Executed'
        ConvertTo-Json -InputObject $plan -Depth 10
    }
}
