<#
  IRON standalone kit for the user's PC: the portable Iron.App.exe, the guide, the read-only verification scripts
  (probe, 12 h run, analysis, collection) and the runbook. No HWiNFO RC3 tools, no bench, nothing that installs.

    ./tools/ci/New-StandaloneKit.ps1 -Package dist/Iron.App-win-x64 -Out dist/kit/IRON-Standalone
#>
param(
    [Parameter(Mandatory)] [string]$Package,
    [Parameter(Mandatory)] [string]$Out
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (Test-Path -LiteralPath $Out) { Remove-Item -LiteralPath $Out -Recurse -Force }
foreach ($d in 'IRON', 'scripts', 'results') { New-Item -ItemType Directory -Force -Path (Join-Path $Out $d) | Out-Null }

foreach ($f in Get-ChildItem -LiteralPath $Package -File) { Copy-Item -LiteralPath $f.FullName (Join-Path $Out 'IRON') }
foreach ($s in 'Run-IronProbe.ps1', 'Start-IronSoak.ps1', 'Analyze-SoakLog.ps1', 'Collect-Results.ps1') {
    Copy-Item -LiteralPath (Join-Path $root "stage2-verify/$s") (Join-Path $Out 'scripts')
}
foreach ($s in 'Check-Stage2Probe.ps1', 'Get-WindowsDiskList.ps1') {
    Copy-Item -LiteralPath (Join-Path $root "tools/ci/$s") (Join-Path $Out 'scripts')
}
Copy-Item -LiteralPath (Join-Path $root 'docs/IRON_STANDALONE_RUNBOOK.md') (Join-Path $Out 'README_실사용_검증.md')
if (-not (Test-Path -LiteralPath (Join-Path $Out 'IRON/Iron.App.exe'))) { throw 'Iron.App.exe missing from the package' }

$base = (Resolve-Path -LiteralPath $Out).Path
Get-ChildItem -LiteralPath $Out -Recurse -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object FullName | ForEach-Object {
    '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.FullName.Substring($base.Length + 1).Replace('\', '/')
} | Set-Content -LiteralPath (Join-Path $Out 'SHA256SUMS.txt') -Encoding utf8
'kit: {0:N1} MB' -f ((Get-ChildItem -LiteralPath $Out -Recurse -File | Measure-Object Length -Sum).Sum / 1MB)
Get-Content -LiteralPath (Join-Path $Out 'SHA256SUMS.txt')
