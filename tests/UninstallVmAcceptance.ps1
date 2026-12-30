param([string]$EvidenceDirectory = '\\vmware-host\Shared Folders\U77Evidence')

$ErrorActionPreference = 'Stop'
$inputs = $PSScriptRoot
$computer = Get-CimInstance Win32_ComputerSystem
if ($computer.Manufacturer -notmatch '^VMware') { throw 'This suite must run in the U77 acceptance guest.' }
$tools = Join-Path $env:ProgramFiles 'VMware\VMware Tools\vmtoolsd.exe'
$expected = (Get-Content -LiteralPath (Join-Path $inputs 'guest-token.txt') -Raw).Trim()
$actual = (& $tools --cmd 'info-get guestinfo.u77InstallerAcceptance' | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $expected -notmatch '^[a-f0-9]{32}$' -or $actual -cne $expected) { throw 'Guest authorization mismatch.' }
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Use an elevated guest session to install the owned fixtures.' }
if (!(Test-Path -LiteralPath $EvidenceDirectory -PathType Container)) { throw 'The guest evidence share is unavailable.' }
$identities = Get-Content -LiteralPath (Join-Path $inputs 'fixture-hashes.json') -Raw | ConvertFrom-Json
foreach ($entry in $identities.PSObject.Properties) {
    if ((Get-FileHash -LiteralPath (Join-Path $inputs $entry.Name)).Hash -ne $entry.Value) { throw "Fixture hash mismatch: $($entry.Name)" }
}
$runId = [Guid]::NewGuid().ToString('N')
$local = Join-Path $env:LOCALAPPDATA ('U77EngineAcceptance\' + $runId)
$results = Join-Path $EvidenceDirectory $runId
New-Item -ItemType Directory -Path $local,$results | Out-Null
Start-Transcript -LiteralPath (Join-Path $results 'guest-transcript.txt') | Out-Null

$roots = @('HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall','HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall','HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall')
$fixtureKey = $roots[0] + '\U77EngineWaitFixture_is1'
$fixtureDirectory = Join-Path $env:LOCALAPPDATA 'U77EngineWaitFixture'
$engine = Join-Path $inputs 'runner\Uninstaller77.EngineTests.exe'
$summary = [Collections.Generic.List[object]]::new()
function Find-7Zip { @(foreach ($root in $roots) { Get-ItemProperty -Path ($root + '\*') -ErrorAction SilentlyContinue | Where-Object DisplayName -Match '^7-Zip\b' }) }
function Test-Case([string]$Name, [scriptblock]$Test) {
    try { & $Test; $summary.Add([pscustomobject]@{name=$Name; status='PASS'}); Write-Host "PASS $Name" }
    catch { $summary.Add([pscustomobject]@{name=$Name; status='FAIL'; reason=$_.Exception.Message}); Write-Host "FAIL $Name $($_.Exception.Message)" }
}
function Invoke-Engine([string]$Kind, [string]$Identity, [string]$Scenario, [string]$CaseName = '') {
    if (!$CaseName) { $CaseName = "$Kind-$Scenario" }
    $json = Join-Path $results "$CaseName.json"
    & $engine --uninstall-guest $Kind $Identity $Scenario $expected $json 2>&1 | Out-File -LiteralPath (Join-Path $results "$CaseName-engine.log")
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $json)) { throw "Engine check failed: $Kind/$Scenario" }
}
try {
    Test-Case 'MSI installation, removal, and native product verification' {
        if ((Find-7Zip).Count -ne 0 -or (Test-Path -LiteralPath (Join-Path $env:ProgramFiles '7-Zip'))) { throw 'An existing 7-Zip installation must remain untouched.' }
        $msi = Join-Path $local 'fixture.msi'
        Copy-Item -LiteralPath (Join-Path $inputs '7z2606-x64.msi') -Destination $msi
        $run = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\msiexec.exe') -ArgumentList @('/i', ('"' + $msi + '"'), '/qn', '/norestart', '/L*v', ('"' + (Join-Path $results 'MSI-install.log') + '"')) -WindowStyle Hidden -Wait -PassThru
        if ($run.ExitCode -ne 0) { throw "Fixture MSI install exit $($run.ExitCode)" }
        $found = @(Find-7Zip)
        if ($found.Count -ne 1 -or $found[0].DisplayName -notmatch '^7-Zip 26\.06') { throw 'The MSI did not create the expected unique registration.' }
        $full = $found[0].PSPath.Replace('Microsoft.PowerShell.Core\Registry::HKEY_LOCAL_MACHINE','HKLM').Replace('Microsoft.PowerShell.Core\Registry::HKEY_CURRENT_USER','HKCU')
        Invoke-Engine MSI $full Success
        if (Test-Path -LiteralPath (Join-Path $env:ProgramFiles '7-Zip\7z.exe')) { throw 'MSI executable still exists.' }
    }
    $fixture = Join-Path $local 'U77-EXE-Fixture.exe'
    Copy-Item -LiteralPath (Join-Path $inputs 'U77-EXE-Fixture.exe') -Destination $fixture
    foreach ($scenario in 'Success','Stop','Failure','Timeout','Cancel') {
        Test-Case "EXE $scenario" {
            if ((Test-Path -LiteralPath $fixtureKey) -or (Test-Path -LiteralPath $fixtureDirectory)) { throw 'A previous EXE fixture still occupies the test identity.' }
            $setup = Start-Process -FilePath $fixture -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -WindowStyle Hidden -Wait -PassThru
            if ($setup.ExitCode -ne 0) { throw "Fixture EXE install exit $($setup.ExitCode)" }
            if ($scenario -in 'Timeout','Cancel') { New-Item -ItemType File -Path (Join-Path $fixtureDirectory 'hang.flag') | Out-Null }
            if ($scenario -eq 'Failure') { New-Item -ItemType File -Path (Join-Path $fixtureDirectory 'failure.flag') | Out-Null }
            Invoke-Engine EXE ($fixtureKey.Replace('HKCU:', 'HKCU')) $scenario
            if ($scenario -in 'Timeout','Cancel','Failure') {
                if ($scenario -ne 'Failure') { Start-Sleep -Seconds 15 }
                foreach ($flag in 'hang.flag','failure.flag') {
                    $path = Join-Path $fixtureDirectory $flag
                    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
                }
                Invoke-Engine EXE ($fixtureKey.Replace('HKCU:', 'HKCU')) Success "EXE-$scenario-followup"
            }
        }
    }
    Test-Case 'MSIX installation, removal, and exact current-user verification' {
        if (Get-AppxPackage -Name 'U77.UninstallFixture') { throw 'A previous MSIX fixture must remain untouched.' }
        $package = Join-Path $local 'U77.msix'
        Copy-Item -LiteralPath (Join-Path $inputs 'U77.msix') -Destination $package
        $certificate = Import-Certificate -FilePath (Join-Path $inputs 'U77-MSIX.cer') -CertStoreLocation 'Cert:\LocalMachine\TrustedPeople'
        try {
            Add-AppxPackage -Path $package
            $app = Get-AppxPackage -Name 'U77.UninstallFixture'
            if ($null -eq $app) { throw 'The signed test package was not registered.' }
            Invoke-Engine MSIX $app.PackageFullName Success
            if (Get-AppxPackage -Name 'U77.UninstallFixture') { throw 'The owned AppX package still appears in the guest.' }
        }
        finally { Remove-Item -LiteralPath (Join-Path 'Cert:\LocalMachine\TrustedPeople' $certificate.Thumbprint) }
    }
}
finally {
    $summary.ToArray() | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $results 'results.json') -Encoding UTF8
    $logRoot = Join-Path $env:LOCALAPPDATA 'WinUninstaller\Logs'
    foreach ($log in 'uninstall-operations.jsonl','msix-deployment.jsonl') {
        $path = Join-Path $logRoot $log
        if (Test-Path -LiteralPath $path) { Copy-Item -LiteralPath $path -Destination $results }
    }
    Stop-Transcript | Out-Null
}
if (@($summary | Where-Object status -eq 'FAIL').Count) { exit 1 }
