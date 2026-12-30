# One inventory drives both [Files] and the preflight. Unrelated files already
# in the destination (including a copied, running Setup) are never probed.
function New-InstallerPayloadInventory([string]$PayloadDirectory, [string]$GeneratedDirectory) {
    $root = [IO.Path]::GetFullPath($PayloadDirectory).TrimEnd('\')
    $prefix = $root + '\'
    if (!(Test-Path -LiteralPath $root -PathType Container)) { throw 'Missing installer payload directory.' }
    $rootItem=Get-Item -LiteralPath $root -Force
    if ($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Installer inventory refuses a reparse-point root.' }
    $payloadFiles=@(Get-ReleaseTreeFiles $root)
    $paths = [System.Collections.Generic.List[string]]::new()
    $fileHashes = @{}
    $artifactRecords = [System.Collections.Generic.List[object]]::new()
    foreach ($file in $payloadFiles | Sort-Object FullName) {
        $relative = $file.FullName.Substring($prefix.Length)
        # These values are emitted into Pascal string literals and Inno entries.
        if ($relative -match '[\r\n"{}]' -or [IO.Path]::IsPathRooted($relative) -or $relative -match '(^|\\)\.\.?(\\|$)') { throw "Unsupported payload path: $relative" }
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToUpperInvariant()
        $fileHashes[$relative] = $hash
        $artifactRecords.Add([pscustomobject]@{ relativePath=$relative; bytes=[long]$file.Length; sha256=$hash })
        if ($relative -match '(^|\\)WebView2\\' -or $file.Name -match '(?i)\.(pdb|log|db|db-shm|db-wal)$') { continue }
        $paths.Add($relative)
    }
    if (!$paths.Count -or $paths -notcontains 'Uninstaller77.exe') { throw 'Installer inventory must include the application EXE.' }
    New-Item -ItemType Directory -Path $GeneratedDirectory -Force | Out-Null
    $installLines = foreach ($relative in $paths.ToArray()) {
        $parent = Split-Path -Parent $relative
        $destination = if ($parent) { '{app}\' + $parent } else { '{app}' }
        'Source: "{#PayloadDir}\' + $relative + '"; DestDir: "' + $destination + '"; Flags: ignoreversion'
    }
    $preflightLines = foreach ($relative in $paths.ToArray()) { "  Files.Add('" + $relative.Replace("'", "''") + "');" }
    $verificationLines = @('procedure VerifyGeneratedPayload;', 'begin')
    foreach ($relative in $paths.ToArray()) {
        $hash = $fileHashes[$relative]
        $safeRelative = $relative.Replace("'", "''")
        $verificationLines += "  if (not FileExists(ExpandConstant('{app}\$safeRelative'))) or (CompareText(GetSHA256OfFile(ExpandConstant('{app}\$safeRelative')), '$hash') <> 0) then RaiseException('Installed payload verification failed: $safeRelative');"
    }
    $verificationLines += 'end;'
    $install = Join-Path $GeneratedDirectory 'payload-install-files.iss'
    $preflight = Join-Path $GeneratedDirectory 'payload-preflight-files.iss'
    $verification = Join-Path $GeneratedDirectory 'payload-verification.iss'
    $installLines | Set-Content -LiteralPath $install -Encoding UTF8
    $preflightLines | Set-Content -LiteralPath $preflight -Encoding UTF8
    $verificationLines | Set-Content -LiteralPath $verification -Encoding UTF8
    return [pscustomobject]@{ Paths=$paths.ToArray(); Artifacts=$artifactRecords.ToArray(); InstallInclude=$install; PreflightInclude=$preflight; VerificationInclude=$verification }
}
