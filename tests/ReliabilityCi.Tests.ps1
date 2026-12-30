param([string]$Workspace = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$workflow = Get-Content -Raw -LiteralPath (Join-Path $Workspace '.github/workflows/checks.yml')
$runner = Get-Content -Raw -LiteralPath (Join-Path $Workspace 'tests/Engine.Tests/Program.cs')
$loop = [regex]::Match($workflow, '(?ms)foreach \(\$mode in (?<modes>[^\r\n]+)\) \{\s*& \$runner \$mode\s+if \(\$LASTEXITCODE')
foreach ($mode in '--removal-verification-regression', '--residual-discovery', '--reliability-lifecycle') {
    if (!$loop.Success -or !$loop.Groups['modes'].Value.Contains("'$mode'") -or !$runner.Contains(('"{0}"' -f $mode))) {
        throw "Missing tested CI runner mode $mode"
    }
}
if ($workflow -notmatch 'dotnet restore tests/RegistryResidual\.PolicyTests/RegistryResidual\.PolicyTests\.csproj --locked-mode' -or
    $workflow -notmatch 'dotnet run --project tests/RegistryResidual\.PolicyTests -c Release --no-restore') {
    throw 'Registry residual policies must run against the locked restore in CI.'
}
'PASS CI invokes the three shipping engine regressions and locked registry residual policies.'
