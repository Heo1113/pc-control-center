<#
  Re-audit (e761afe) combination scenarios for the HWiNFO REST source, run against the real Iron.App.exe --probe-real and the
  mock HWiNFO server (stage2-rc3/tests/mock_hwinfo_server.py, run as HWiNFO64.exe so the port owner check passes).
  Each scenario mixes a frozen measurement time, a restart or a step back with intermittent 503, cut-off JSON, dropped
  connections and disordered frames, and is judged on what the probe saw every second (HWiNFO state, Tctl shown or not,
  HWiNFO's measurement time, generation and number, the provider's pin run).

  Without -ReportOnly any failed check throws (the CI step fails): a fix is not declared from the single-feature tests alone.
  -ReportOnly runs the same scenarios on an older build (no per-second clock fields: only what it has is reported).

    ./tools/ci/Test-HwInfoCombinations.ps1 -Exe dist/Iron.App-win-x64/Iron.App.exe -Out dist/reaudit/after
#>
param(
    [Parameter(Mandatory)] [string]$Exe,
    [Parameter(Mandatory)] [string]$Out,
    [string]$Python = (Get-Command python).Source,
    [string]$Repo = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)),
    [string[]]$Only = @(),
    [switch]$ReportOnly
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force -Path $Out | Out-Null
$Out = (Resolve-Path $Out).Path
$Exe = (Resolve-Path $Exe).Path
$hw = Join-Path (Split-Path $Python) 'HWiNFO64.exe'
if (-not (Test-Path $hw)) { Copy-Item $Python $hw }
$mockPy = Join-Path $Repo 'stage2-rc3/tests/mock_hwinfo_server.py'
$fixtures = Join-Path $Repo 'stage2-rc3/tests/fixtures'

function Join-ProcessArguments([string[]]$Items) {
    ($Items | ForEach-Object {
        if ($_ -eq '' -or $_ -match '[\s"]') { '"' + (($_ -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"' } else { $_ }
    }) -join ' '
}

# name, seconds, mock options, checks (script blocks over $S = samples, $St = HWiNFO stats; return $null when fine, else the reason)
$scenarios = @(
    @{ Name = 'frozen-503'; Seconds = 20; Mock = @('--freeze-after-s', '3', '--fail-every', '4')
       Why = 'Re-audit case: the measurement time stops at 3 s and every 4th read is a 503. The errors must not refresh the freshness clock nor reload the sensor list.'
       Checks = @(
           @{ Name = 'stale and hidden from 12 s'; Test = { $bad = @($S | Where-Object { $_.t -ge 12 -and ($_.hwState -ne 'Stale' -or $null -ne $_.tctlC) }); if ($bad) { "t=$($bad[0].t): $($bad[0].hwState) Tctl $($bad[0].tctlC)" } } },
           @{ Name = 'measurement number frozen from 7 s'; Test = { $n = @($S | Where-Object { $_.t -ge 7 } | ForEach-Object hwSequence | Sort-Object -Unique); if ($n.Count -ne 1) { "numbers $($n -join ',')" } } },
           @{ Name = 'one sensor-list load (503 is not a lost connection)'; Test = { if ($St.SdbLoads -ne 1) { "SdbLoads $($St.SdbLoads)" } } }) },
    @{ Name = 'frozen-mixed'; Seconds = 20; Mock = @('--freeze-after-s', '3', '--fail-every', '4', '--bad-json-every', '3', '--drop-every', '5', '--disorder-every', '7')
       Why = 'Frozen time with 503, cut-off JSON, dropped connections and disordered frames together.'
       Checks = @(
           @{ Name = 'stale and hidden from 12 s'; Test = { $bad = @($S | Where-Object { $_.t -ge 12 -and ($_.hwState -ne 'Stale' -or $null -ne $_.tctlC) }); if ($bad) { "t=$($bad[0].t): $($bad[0].hwState) Tctl $($bad[0].tctlC)" } } },
           @{ Name = 'measurement number frozen from 7 s'; Test = { $n = @($S | Where-Object { $_.t -ge 7 } | ForEach-Object hwSequence | Sort-Object -Unique); if ($n.Count -ne 1) { "numbers $($n -join ',')" } } },
           @{ Name = 'no restart from disorder or reconnects'; Test = { $g = @($S | Where-Object { $_.hwGeneration -ne 0 }); if ($g) { "generation $($g[0].hwGeneration) at t=$($g[0].t)" } } }) },
    @{ Name = 'restart'; Seconds = 24; Mock = @('--restart-at-s', '6')
       Why = 'HWiNFO restarted at 6 s: its clock starts an hour behind and advances again. Three increasing times of the new series confirm a new generation.'
       Checks = @(
           @{ Name = 'new generation confirmed'; Test = { if ($S[-1].hwGeneration -ne 1) { "generation $($S[-1].hwGeneration)" } } },
           @{ Name = 'live again at the end'; Test = { if ($S[-1].hwState -notin 'Live', 'Synthetic' -or $null -eq $S[-1].tctlC) { "$($S[-1].hwState) Tctl $($S[-1].tctlC)" } } }) },
    @{ Name = 'back-once'; Seconds = 16; Mock = @('--back-once-at-s', '5')
       Why = 'One response 4 s in the past (a glitch, not a restart).'
       Checks = @(
           @{ Name = 'no new generation'; Test = { $g = @($S | Where-Object { $_.hwGeneration -ne 0 }); if ($g) { "generation $($g[0].hwGeneration) at t=$($g[0].t)" } } },
           @{ Name = 'the step back was dropped'; Test = { if ($St.Invalid -lt 1) { "Invalid $($St.Invalid)" } } },
           @{ Name = 'live at the end'; Test = { if ($S[-1].hwState -notin 'Live', 'Synthetic') { $S[-1].hwState } } }) },
    @{ Name = 'restart-then-freeze'; Seconds = 20; Mock = @('--restart-at-s', '6', '--freeze-after-s', '7')
       Why = 'A restarted series that freezes after one value is never confirmed and never shown.'
       Checks = @(
           @{ Name = 'never confirmed'; Test = { $g = @($S | Where-Object { $_.hwGeneration -ne 0 }); if ($g) { "generation $($g[0].hwGeneration) at t=$($g[0].t)" } } },
           @{ Name = 'stale and hidden from 14 s'; Test = { $bad = @($S | Where-Object { $_.t -ge 14 -and ($_.hwState -ne 'Stale' -or $null -ne $_.tctlC) }); if ($bad) { "t=$($bad[0].t): $($bad[0].hwState) Tctl $($bad[0].tctlC)" } } }) },
    @{ Name = 'pin-gap'; Seconds = 20; Mock = @('--fail-every', '2')
       Why = 'Every second read fails: no two measurements are known to be consecutive, so the pin warning can never count three.'
       Checks = @(
           @{ Name = 'pin run never above 1'; Test = { $m = ($S | Measure-Object pinRun -Maximum).Maximum; if ($m -gt 1) { "max pin run $m" } } }) },
    @{ Name = 'pin-disorder'; Seconds = 20; Mock = @('--disorder-every', '2')
       Why = 'IRON-02 residual (independent check of a103abb): every second read has its timestamps out of order and is dropped. A dropped response ends the pin run like a failed request, so the run never reaches 2 (a103abb: it reached 3 and could latch the warning).'
       Checks = @(
           @{ Name = 'pin run never above 1'; Test = { $m = ($S | Measure-Object pinRun -Maximum).Maximum; if ($m -gt 1) { "max pin run $m" } } },
           @{ Name = 'responses were dropped, the clock kept going'; Test = { if ($St.Invalid -lt 3 -or $S[-1].hwState -notin 'Live', 'Synthetic' -or $S[-1].hwGeneration -ne 0) { "Invalid $($St.Invalid), end $($S[-1].hwState) gen $($S[-1].hwGeneration)" } } }) },
    @{ Name = 'clean'; Seconds = 16; Mock = @()
       Why = 'Reference: without faults the run reaches three consecutive measurements (the check above is not trivially true).'
       Checks = @(
           @{ Name = 'pin run reaches 3'; Test = { $m = ($S | Measure-Object pinRun -Maximum).Maximum; if ($m -ne 3) { "max pin run $m" } } },
           @{ Name = 'live, one generation'; Test = { if ($S[-1].hwState -notin 'Live', 'Synthetic' -or $S[-1].hwGeneration -ne 0) { "$($S[-1].hwState) gen $($S[-1].hwGeneration)" } } }) }
)
# every scenario: values shown <=> live state, and the measurement number never goes back
$always = @(
    @{ Name = 'Tctl shown <=> live state (every second)'; Test = { $bad = @($S | Where-Object { ($_.hwState -in 'Live', 'Synthetic') -ne ($null -ne $_.tctlC) }); if ($bad) { "t=$($bad[0].t): $($bad[0].hwState) Tctl $($bad[0].tctlC)" } } },
    @{ Name = 'measurement number never goes back'; Test = { for ($i = 1; $i -lt $S.Count; $i++) { if ($S[$i].hwSequence -lt $S[$i - 1].hwSequence) { return "t=$($S[$i].t): $($S[$i - 1].hwSequence) -> $($S[$i].hwSequence)" } } } }
)

$failures = @()
$rows = @()
foreach ($sc in $scenarios) {
    if ($Only.Count -gt 0 -and $sc.Name -notin $Only) { continue }
    $dir = Join-Path $Out $sc.Name
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $mockArgs = @('-I', $mockPy, '--port', '8764', '--fixtures', $fixtures, '--log', (Join-Path $dir 'mock.log')) + $sc.Mock
    $hidden = if ($PSVersionTable.PSEdition -eq 'Desktop' -or $IsWindows) { @{ WindowStyle = 'Hidden' } } else { @{} } # Linux dry run: no window styles
    $mock = Start-Process $hw -ArgumentList (Join-ProcessArguments $mockArgs) -PassThru @hidden
    try {
        Start-Sleep 2
        $p = Start-Process $Exe -ArgumentList (Join-ProcessArguments '--probe-real', $dir, '--probe-seconds', $sc.Seconds) -Wait -PassThru
        if ($p.ExitCode -ne 0) { throw "$($sc.Name): probe exit $($p.ExitCode)" }
    } finally {
        Stop-Process -Id $mock.Id -ErrorAction SilentlyContinue
        Start-Sleep 1
    }
    $j = Get-Content (Join-Path $dir 'probe.json') -Raw -Encoding utf8 | ConvertFrom-Json
    $S = @($j.samples)
    $St = $j.stats.HwInfo
    $src = $j.sources | Where-Object Name -eq 'HWiNFO REST'
    $hasClock = $null -ne $S[0].PSObject.Properties['hwState']
    "### $($sc.Name) — mock $($sc.Mock -join ' ')"
    "    $($sc.Why)"
    "    end: HWiNFO REST = $($src.State) — $($src.Detail)"
    "    stats: requests $($St.Requests) · ok $($St.Ok) · failed $($St.Failed) · SDB loads $($St.SdbLoads) · dropped $($St.Invalid) · frozen $($St.Frozen) · measurements $($St.Measurements)"
    if ($hasClock) {
        "    per second (t state Tctl gen #number run): " + (($S | ForEach-Object { "$($_.t) $($_.hwState) $($_.tctlC) g$($_.hwGeneration) #$($_.hwSequence) r$($_.pinRun)" }) -join ' | ')
    } else {
        "    per second (t Tctl wireView): " + (($S | ForEach-Object { "$($_.t) $($_.tctlC) $($_.wireView)" }) -join ' | ')
    }
    foreach ($c in @($sc.Checks) + $always) {
        $reason = if ($hasClock) { & $c.Test } else { 'not measurable (this build records no HWiNFO clock per second)' }
        $ok = $null -eq $reason -or $reason -eq ''
        $rows += [pscustomobject]@{ Scenario = $sc.Name; Check = $c.Name; Result = $(if ($ok) { 'PASS' } else { 'FAIL' }); Detail = "$reason" }
        "    [$(if ($ok) { 'PASS' } else { 'FAIL' })] $($c.Name)$(if (-not $ok) { ': ' + $reason })"
        if (-not $ok) { $failures += "$($sc.Name) / $($c.Name): $reason" }
    }
}
$rows | ConvertTo-Json -Depth 3 | Set-Content (Join-Path $Out 'combinations.json') -Encoding utf8
"combination checks: $(@($rows | Where-Object Result -eq 'PASS').Count) pass, $($failures.Count) fail"
if ($failures.Count -gt 0 -and -not $ReportOnly) { throw ("re-audit combination checks failed:`n  " + ($failures -join "`n  ")) }
