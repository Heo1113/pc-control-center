<#
  HWiNFO 8.61-6135 Korean real response (de-identified fixture, stage2-rc3/tools/make_real_fixtures.py) through the real
  Iron.App.exe --probe-real: the mock HWiNFO server (run as HWiNFO64.exe so the port owner check passes) serves the fixture,
  and the probe must show CPU Tctl 42.9 °C, CPU package power 30.0 W and the highest base NVMe temperature 43 °C, each
  mapped (hwinfoMapping state OK). a103abb showed all three empty with REST live (real 30 s comparison, 2026-12-05).

  Without -ReportOnly a failed check throws. -ReportOnly runs the same on an older build (only its final frame is compared).

    ./tools/ci/Test-RealSensorMapping.ps1 -Exe dist/Iron.App-win-x64/Iron.App.exe -Out dist/reaudit/real-after
#>
param(
    [Parameter(Mandatory)] [string]$Exe,
    [Parameter(Mandatory)] [string]$Out,
    [string]$Python = (Get-Command python).Source,
    [string]$Repo = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)),
    [string[]]$Fixtures = @('real_ko', 'real_ko_enhanced_first'),
    [int]$Seconds = 10,
    [switch]$ReportOnly
)
$ErrorActionPreference = 'Stop'
[void][System.IO.Directory]::CreateDirectory($Out)
$Out = (Resolve-Path -LiteralPath $Out).Path
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$hw = Join-Path (Split-Path $Python) 'HWiNFO64.exe'
if (-not (Test-Path -LiteralPath $hw)) { Copy-Item -LiteralPath $Python -Destination $hw }
$mockPy = Join-Path $Repo 'stage2-rc3/tests/mock_hwinfo_server.py'
$fixtureDir = Join-Path $Repo 'stage2-rc3/tests/fixtures'
$expected = [ordered]@{ tctlC = 42.9; packageW = 30.0; nvmeC = 43.0 }

function Join-ProcessArguments([string[]]$Items) {
    ($Items | ForEach-Object {
        if ($_ -eq '' -or $_ -match '[\s"]') { '"' + (($_ -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"' } else { $_ }
    }) -join ' '
}

$failures = @()
$rows = @()
foreach ($fx in $Fixtures) {
    $dir = Join-Path $Out $fx
    [void][System.IO.Directory]::CreateDirectory($dir)
    $mockArgs = @('-I', $mockPy, '--port', '8764', '--fixtures', $fixtureDir, '--fixture-name', $fx, '--log', (Join-Path $dir 'mock.log'))
    $hidden = if ($PSVersionTable.PSEdition -eq 'Desktop' -or $IsWindows) { @{ WindowStyle = 'Hidden' } } else { @{} }
    $mock = Start-Process $hw -ArgumentList (Join-ProcessArguments $mockArgs) -PassThru @hidden
    try {
        Start-Sleep 2
        $p = Start-Process $Exe -ArgumentList (Join-ProcessArguments '--probe-real', $dir, '--probe-seconds', $Seconds) -Wait -PassThru
        if ($p.ExitCode -ne 0) { throw "${fx}: probe exit $($p.ExitCode)" }
    } finally {
        Stop-Process -Id $mock.Id -ErrorAction SilentlyContinue
        Start-Sleep 1
    }
    $j = Get-Content -LiteralPath (Join-Path $dir 'probe.json') -Raw -Encoding utf8 | ConvertFrom-Json
    $src = $j.sources | Where-Object Name -eq 'HWiNFO REST'
    $final = [ordered]@{ tctlC = $j.frame.cpu.TctlC; packageW = $j.frame.cpu.PackagePowerW; nvmeC = $j.frame.ssd.TemperatureC }
    $S = @($j.samples | Where-Object { $_.hwState -in 'Live', 'Synthetic' })
    $perSecond = $null -ne $j.samples[0].PSObject.Properties['packageW']
    "### $fx — HWiNFO REST $($src.State) · requests $($j.stats.HwInfo.Requests) ok $($j.stats.HwInfo.Ok) failed $($j.stats.HwInfo.Failed)"
    "    final frame: Tctl $($final.tctlC) °C · package $($final.packageW) W · NVMe $($final.nvmeC) °C (expected 42.9 / 30 / 43)"
    if ($j.PSObject.Properties['hwinfoMapping'] -and $j.hwinfoMapping) {
        foreach ($m in $j.hwinfoMapping) { "    mapping: $($m.Item) = $($m.State)$(if ($m.Join) { ' (' + $m.Join + ')' }) — $($m.Reason)" }
    } else { '    mapping: (this build records no per-sensor mapping)' }
    $checks = [ordered]@{}
    $checks['REST connected (live or synthetic)'] = $src.State -in 'Live', 'Synthetic'
    foreach ($k in $expected.Keys) { $checks["final $k = $($expected[$k])"] = ($null -ne $final[$k] -and [math]::Abs([double]$final[$k] - $expected[$k]) -lt 0.051) }
    if ($perSecond) {
        $bad = @($S | Where-Object { $_.tctlC -ne 42.9 -or $_.packageW -ne 30 -or $_.nvmeC -ne 43 })
        $checks["every live sample 42.9 / 30 / 43 ($($S.Count) samples)"] = ($S.Count -ge 3 -and $bad.Count -eq 0)
    }
    if ($j.PSObject.Properties['hwinfoMapping'] -and $j.hwinfoMapping) {
        $checks['each sensor mapped (state OK)'] = @($j.hwinfoMapping | Where-Object State -ne 'OK').Count -eq 0
    } else { $checks['each sensor mapped (state OK)'] = $false }
    foreach ($c in $checks.GetEnumerator()) {
        "    [$(if ($c.Value) { 'PASS' } else { 'FAIL' })] $($c.Key)"
        $rows += [pscustomobject]@{ Fixture = $fx; Check = $c.Key; Result = $(if ($c.Value) { 'PASS' } else { 'FAIL' }) }
        if (-not $c.Value) { $failures += "$fx / $($c.Key)" }
    }
    $rows += [pscustomobject]@{ Fixture = $fx; Check = 'final values'; Result = "$($final.tctlC) / $($final.packageW) / $($final.nvmeC)" }
}
$rows | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $Out 'real-mapping.json') -Encoding utf8
"real sensor mapping checks: $(@($rows | Where-Object Result -eq 'PASS').Count) pass, $($failures.Count) fail"
if ($failures.Count -gt 0 -and -not $ReportOnly) { throw ("real sensor mapping checks failed:`n  " + ($failures -join "`n  ")) }
