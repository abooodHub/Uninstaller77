$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $root 'tools\Clean-Project.ps1') -LibraryOnly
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

# Cleanup policy checks never invoke the execution path.
$workspace = $root
$inside = Join-Path $workspace '_build\release-stage-003418b31a2746bf9cf219795a2e15dd'
Check ((Resolve-WorkspacePath $inside).StartsWith($workspace + '\', [StringComparison]::OrdinalIgnoreCase)) 'Specific in-project stage path resolves inside the checkout'
Expect-Rejection { Resolve-WorkspacePath (Join-Path $workspace '..\Windows\Temp') } 'Path traversal outside the project is rejected'
Expect-Rejection { Resolve-WorkspacePath (Join-Path $workspace '_build\release-*') } 'Wildcard target is rejected'
Check (-not (Test-ArchiveSelection (Join-Path $workspace '_build\archive\payload-before-1.0.8-38a2d2223dcf453495de7cc87f680323') $false)) 'Archive is not selectable without the separate switch'
Check ((Test-ArchiveSelection (Join-Path $workspace '_build\archive\payload-before-1.0.8-38a2d2223dcf453495de7cc87f680323') $true)) 'Exact archive path is recognized only when explicitly enabled'
Check (Test-IsArchiveTarget (Join-Path $workspace '_build\archive\payload-before-1.0.9-20261204T082500000Z-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa')) 'Archive parser accepts Run ID names while preserving legacy archive names'
Expect-Rejection { Test-IsAllowedExplicitTarget (Join-Path $workspace '_build\archive\payload-before-*') $true } 'Archive wildcard remains rejected even with the archive switch'
$archiveRoot = Join-Path $workspace '_build\archive'
$realArchive = if (Test-Path -LiteralPath $archiveRoot -PathType Container) {
    Get-ChildItem -LiteralPath $archiveRoot -Directory -Force | Select-Object -First 1
}
if ($realArchive) {
    Expect-Rejection { Test-IsAllowedExplicitTarget $realArchive.FullName $false } 'An existing exact payload-before archive is rejected without the separate switch'
    Check (Test-IsAllowedExplicitTarget $realArchive.FullName $true) 'An existing exact payload-before archive requires and accepts the separate switch'
}
Expect-Rejection { Assert-TargetContentPolicy (Join-Path $workspace '_build\archive\payload-before-1.0.8-38a2d2223dcf453495de7cc87f680323') @([pscustomobject]@{relativePath='_build\archive\payload-before-1.0.8-38a2d2223dcf453495de7cc87f680323\WebView2Fixed\msedge.dll'}) } 'Whole payload archive containing WebView2/DLL content is protected'
$junction = Join-Path $workspace 'reports\iobit-ghidra-analysis\iobit-target'
if (Test-Path -LiteralPath $junction) {
    Expect-Rejection { Assert-NoReparseComponents $junction } 'Existing external junction is rejected without traversing its target'
}
Check (Test-TargetOverlapsDirtyPath (Join-Path $workspace 'app\WinUninstaller\obj') @((Join-Path $workspace 'app\WinUninstaller\obj\local-state.txt'))) 'A target overlapping a modified/untracked Git path is protected'
Check (-not (Test-TargetOverlapsDirtyPath (Join-Path $workspace '_build\cache') @((Join-Path $workspace 'outputs\note.md')))) 'Unrelated local changes do not broaden a target'
$null = git -C $workspace rev-parse --is-inside-work-tree 2>$null
$actualDirtyPaths = if ($LASTEXITCODE -eq 0) { @(Get-WorkspaceGitChanges) } else {
    Expect-Rejection { Get-WorkspaceGitChanges } 'A clean source export must fail closed when Git state cannot be verified' | Out-Host
    @()
}
$knownDirtyFile=Join-Path $workspace 'installer\Build-Release.ps1'
if ($actualDirtyPaths -contains $knownDirtyFile) {
    Check (Test-TargetOverlapsDirtyPath $knownDirtyFile $actualDirtyPaths) 'A real modified Git file in this checkout is protected by the current status snapshot'
}
$approved=[pscustomobject]@{path=(Join-Path $workspace '_build\cache\owned.bin');bytes=4;sha256='AABB'}
Check (Test-ApprovalFileEntry $approved (Join-Path $workspace '_build\cache\owned.bin') 4 'aabb') 'Exact path, size and SHA-256 approval matches'
Check (-not (Test-ApprovalFileEntry $approved (Join-Path $workspace '_build\cache\other.bin') 4 'aabb')) 'A different path cannot reuse approval'
Check (-not (Test-ApprovalFileEntry $approved (Join-Path $workspace '_build\cache\owned.bin') 5 'aabb')) 'A changed file size invalidates approval'
Check (-not (Test-ApprovalFileEntry $approved (Join-Path $workspace '_build\cache\owned.bin') 4 'ccdd')) 'A changed SHA-256 invalidates approval'
$approvalPlan=[pscustomobject]@{targets=@([pscustomobject]@{targetPath=(Join-Path $workspace '_build\cache');files=@([pscustomobject]@{path=(Join-Path $workspace '_build\cache\owned.bin');bytes=4;sha256='AABB'})})}
$approvalDocument=[pscustomobject]@{approved=$true;schemaVersion=1;mode='CleanupPlan';workspace=$workspace;targets=@([pscustomobject]@{targetPath=(Join-Path $workspace '_build\cache');files=@([pscustomobject]@{relativePath='_build\cache\owned.bin';bytes=4;sha256='aabb'})})}
$approvalAccepted=$true
try { Assert-ApprovalMatchesPlan $approvalDocument $approvalPlan @('_build\cache') } catch { $approvalAccepted=$false }
Check $approvalAccepted 'An exact path/size/SHA approval manifest is accepted'
$approvalDocument.targets[0].files[0].sha256='CCDD'
Expect-Rejection { Assert-ApprovalMatchesPlan $approvalDocument $approvalPlan @('_build\cache') } 'Approval manifest with a changed SHA-256 is rejected'
$approvalDocument.targets[0].files[0].sha256='AABB'
$approvalDocument.targets[0].files[0].bytes=5
Expect-Rejection { Assert-ApprovalMatchesPlan $approvalDocument $approvalPlan @('_build\cache') } 'Approval manifest with a changed size is rejected'
$approvalDocument.targets[0].files[0].bytes=4
$approvalDocument.targets[0].files[0].relativePath='_build\cache\different.bin'
Expect-Rejection { Assert-ApprovalMatchesPlan $approvalDocument $approvalPlan @('_build\cache') } 'Approval manifest with a changed path is rejected'
Check (Test-BuildProcessActive @([pscustomobject]@{Name='dotnet.exe';CommandLine="dotnet build $workspace\app\App.csproj"}) $workspace) 'An active workspace build is detected'
Check (-not (Test-BuildProcessActive @([pscustomobject]@{Name='dotnet.exe';CommandLine='dotnet build D:\Other\App.csproj'}) $workspace)) 'An unrelated build is not treated as a workspace build'
Check (@(Get-DefaultCandidateRelativePaths | Where-Object { $_ -match 'archive|release-stage|dist\\' }).Count -eq 0) 'Automatic discovery excludes archives, release stages and dist packages'
Expect-Rejection { Get-CleanupPlan @('_build\release-stage-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa') $false '' } 'A stale/invented stage GUID without an existing exact directory and file manifest is rejected'
# Build two disposable generated stages. Source exports and new CI checkouts have no historical archives.
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('u77-stage-review-' + [guid]::NewGuid().ToString('N'))
$script:Workspace = Join-Path $fixture 'checkout'
$script:WorkspacePrefix = $script:Workspace + '\'
$olderStage = Join-Path $script:Workspace ('_build\release-stage-' + [guid]::NewGuid().ToString('N'))
$newerStage = Join-Path $script:Workspace ('_build\release-stage-' + [guid]::NewGuid().ToString('N'))
$stageFiles = foreach ($stage in $olderStage, $newerStage) {
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    $path = Join-Path $stage 'synthetic.txt'
    [IO.File]::WriteAllText($path, 'Owned stage fixture')
    [pscustomobject]@{absolute_path=$path; bytes=(Get-Item -LiteralPath $path).Length; sha256=(Get-FileHash -LiteralPath $path).Hash; status='OK'}
}
[IO.Directory]::SetLastWriteTimeUtc($olderStage, [DateTime]::UtcNow.AddDays(-1))
git -C $script:Workspace init --quiet
if ($LASTEXITCODE) { throw 'Could not initialize disposable Git fixture.' }
$indexFile = Join-Path $fixture 'fixture.csv'
$stageFiles | Export-Csv -NoTypeInformation -LiteralPath $indexFile
$sessionReview = Get-ReleaseSessionReview (Get-HashIndex $indexFile)
$verifiedStagePair=@($sessionReview.verifiedDuplicateGroups | Where-Object { $_.referencePath -eq $newerStage -and $_.candidatePaths -contains $olderStage })
Check ($verifiedStagePair.Count -eq 1 -and $verifiedStagePair[0].candidateBytes -eq $stageFiles[0].bytes) 'Session preview rehashes and reports the complete matching stage pair with conditional bytes'
$olderSummary=$sessionReview.sessions | Where-Object path -eq $olderStage | Select-Object -First 1
Check ($olderSummary.classification -match 'verified-identical-generated-session' -and $olderSummary.duplicateReference -eq $newerStage) 'Session preview selects the newer complete stage as reference and marks the older one review-only'
$sessionsPlan=Get-CleanupPlan @() $false $indexFile $true
Check ($sessionsPlan.targets.Count -eq 0 -and $sessionsPlan.conditionalRecoverableSessionBytes -eq $stageFiles[0].bytes) 'Sessions-only plan reports recovery space without constructing executable cleanup targets'
Write-Output "RESULT: $passed passed; 0 failed; synthetic stage review only"
