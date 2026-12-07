<#
  HWiNFO 8.61-6135 Korean real response (de-identified fixture, stage2-rc3/tools/make_real_fixtures.py) through the real
  Iron.App.exe --probe-real: the mock HWiNFO server (run as HWiNFO64.exe so the port owner check passes) serves the fixture,
  and the probe must show CPU Tctl 42.9 °C and CPU package power 30.0 W, each mapped (hwinfoMapping state OK). a103abb showed
  them empty with REST live (real 30 s comparison, 2026-12-05).

  NVMe (3847c29 counted every S.M.A.R.T. group, so a SATA drive at 65 °C beside an NVMe drive at 43 °C gave 65): the probe reads
  this PC's real Windows disk list (Iron.Stage2 DiskInventoryReader) and counts a drive group only when it matches one disk
  whose bus is NVMe. The expected values come from the JS reference model (stage2-rc3/tools/eval_frame.js) fed with the disk
  list of the Windows Storage CIM provider (tools/ci/Get-WindowsDiskList.ps1), a second source independent of IRON's own:
    - real_ko / real_ko_enhanced_first: the user's drives "SSD A 4TB [C:]" / "SSD B 1TB [G:]" are not on this PC, so NVMe is
      empty (BUS_UNCONFIRMED) unless the PC really has them;
    - runner_disks (stage2-rc3/tools/make_runner_fixture.py): one drive group per disk of this PC, NVMe disks 43, 41 …, other
      disks 65, 66 …, secondary sensors 75 / 74 — NVMe is 43 when this PC has an NVMe disk, otherwise empty (NOT_NVME or
      BUS_UNCONFIRMED); never 65 or more.
  The probe's own disk list (diskList) must agree with CIM on each disk's bus type and drive letters, and each drive group's
  class (hwinfoDrives) with the JS reference.

  Without -ReportOnly a failed check throws. -ReportOnly runs the same on an older build (only its final frame is compared).

    ./tools/ci/Test-RealSensorMapping.ps1 -Exe dist/Iron.App-win-x64/Iron.App.exe -Out dist/reaudit/real-after
#>
param(
    [Parameter(Mandatory)] [string]$Exe,
    [Parameter(Mandatory)] [string]$Out,
    [string]$Python = (Get-Command python).Source,
    [string]$Node = (Get-Command node).Source,
    [string]$Repo = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)),
    [string[]]$Fixtures = @('real_ko', 'real_ko_enhanced_first', 'runner_disks'),
    [int]$Seconds = 10,
    [switch]$ExpectNotNvmeDisk, # a disk that is certainly not NVMe is attached (tools/ci/Mount-TestDisk.ps1): runner_disks must have it
    [switch]$ReportOnly
)
$ErrorActionPreference = 'Stop'
[void][System.IO.Directory]::CreateDirectory($Out)
$Out = (Resolve-Path -LiteralPath $Out).Path
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$hw = Join-Path (Split-Path $Python) 'HWiNFO64.exe'
if (-not (Test-Path -LiteralPath $hw)) { Copy-Item -LiteralPath $Python -Destination $hw }
$mockPy = Join-Path $Repo 'stage2-rc3/tests/mock_hwinfo_server.py'
$repoFixtures = Join-Path $Repo 'stage2-rc3/tests/fixtures'
$evalJs = Join-Path $Repo 'stage2-rc3/tools/eval_frame.js'

# this PC's disks from CIM (independent of IRON's reader), and the fixture made from them
$diskFile = Join-Path $Out 'disks-cim.json'
& (Join-Path $Repo 'tools/ci/Get-WindowsDiskList.ps1') -Out $diskFile | Out-Null
$cim = Get-Content -LiteralPath $diskFile -Raw -Encoding utf8 | ConvertFrom-Json
"Windows disks (CIM): $(if ($cim.error) { 'ERROR ' + $cim.error } else { (@($cim.disks) | ForEach-Object { "#$($_.number) $($_.friendlyName) bus $($_.busType) [$(@($_.letters) -join ',')]" }) -join ' · ' })"
$runnerDir = Join-Path $Out 'fixtures'
$made = & $Python -I (Join-Path $Repo 'stage2-rc3/tools/make_runner_fixture.py') --disks $diskFile --base (Join-Path $repoFixtures 'real_ko') --out $runnerDir --name runner_disks
if ($LASTEXITCODE -ne 0) { throw 'make_runner_fixture.py failed' }
"runner_disks drive groups: $made"

function Join-ProcessArguments([string[]]$Items) {
    ($Items | ForEach-Object {
        if ($_ -eq '' -or $_ -match '[\s"]') { '"' + (($_ -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"' } else { $_ }
    }) -join ' '
}
function Same($a, $b) { if ($null -eq $a -or $null -eq $b) { return ($null -eq $a -and $null -eq $b) }; [math]::Abs([double]$a - [double]$b) -lt 0.051 }
function Show($v) { if ($null -eq $v) { 'N/A' } else { "$v" } }

$failures = @()
$rows = @()
foreach ($fx in $Fixtures) {
    $fxDir = if ($fx -eq 'runner_disks') { $runnerDir } else { $repoFixtures }
    $exp = & $Node $evalJs --read (Join-Path $fxDir "${fx}_read_v1.json") --sdb (Join-Path $fxDir "${fx}_sdb_v1.json") --drives $diskFile | Out-String | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $null -eq $exp) { throw "${fx}: eval_frame.js failed" }
    $dir = Join-Path $Out $fx
    [void][System.IO.Directory]::CreateDirectory($dir)
    $mockArgs = @('-I', $mockPy, '--port', '8764', '--fixtures', $fxDir, '--fixture-name', $fx, '--log', (Join-Path $dir 'mock.log'))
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
    $want = [ordered]@{ tctlC = $exp.tctlC; packageW = $exp.packagePowerW; nvmeC = $exp.nvmeMaxC }
    $S = @($j.samples | Where-Object { $_.hwState -in 'Live', 'Synthetic' })
    $perSecond = $null -ne $j.samples[0].PSObject.Properties['packageW']
    $hasMap = $j.PSObject.Properties['hwinfoMapping'] -and $j.hwinfoMapping
    $hasDrives = $null -ne $j.PSObject.Properties['hwinfoDrives']
    "### $fx — HWiNFO REST $($src.State) · requests $($j.stats.HwInfo.Requests) ok $($j.stats.HwInfo.Ok) failed $($j.stats.HwInfo.Failed)"
    "    final frame: Tctl $(Show $final.tctlC) °C · package $(Show $final.packageW) W · NVMe $(Show $final.nvmeC) °C (expected $(Show $want.tctlC) / $(Show $want.packageW) / $(Show $want.nvmeC), JS reference + CIM disks)"
    if ($hasMap) {
        foreach ($m in $j.hwinfoMapping) { "    mapping: $($m.Item) = $($m.State)$(if ($m.Join) { ' (' + $m.Join + ')' }) — $($m.Reason)" }
    } else { '    mapping: (this build records no per-sensor mapping)' }
    if ($hasDrives) {
        foreach ($d in @($j.hwinfoDrives)) { "    drive: $($d.Sensor) = $($d.Class)$(if ($null -ne $d.Disk) { ' · disk ' + $d.Disk + ' ' + $d.Bus })" }
        "    disk list read by IRON ($($j.stats.HwInfo.DiskListReads) read(s)): $(if ($j.diskListError) { 'ERROR ' + $j.diskListError } else { (@($j.diskList) | ForEach-Object { "#$($_.Number) $($_.FriendlyName) bus $($_.BusType) [$(@($_.Letters) -join ',')]" }) -join ' · ' })"
    } else { '    drives: (this build reads no Windows disk list: every S.M.A.R.T. group counts as NVMe)' }
    $checks = [ordered]@{}
    # the expected values are only as good as the independent disk list: an unreadable one must fail, not skip (run 19)
    $checks["this PC's disk list from CIM ($(@($cim.disks).Count) disk(s)$(if ($cim.error) { ', ERROR ' + $cim.error }))"] = (-not $cim.error) -and @($cim.disks).Count -ge 1
    if ($fx -eq 'runner_disks') {
        $named = @($cim.disks | Where-Object { $_.friendlyName -or $_.model }).Count
        $checks["runner_disks: a drive group for each of the $named disk(s)"] = $named -ge 1 -and @($exp.drives).Count -eq $named
        if ($ExpectNotNvmeDisk) { $checks['runner_disks: at least one disk that is certainly not NVMe (NOT_NVME)'] = @($exp.drives | Where-Object class -eq 'NOT_NVME').Count -ge 1 }
    }
    $checks['REST connected (live or synthetic)'] = $src.State -in 'Live', 'Synthetic'
    foreach ($k in $want.Keys) { $checks["final $k = $(Show $want[$k])"] = Same $final[$k] $want[$k] }
    if ($perSecond) {
        $bad = @($S | Where-Object { -not (Same $_.tctlC $want.tctlC) -or -not (Same $_.packageW $want.packageW) -or -not (Same $_.nvmeC $want.nvmeC) })
        $checks["every live sample $(Show $want.tctlC) / $(Show $want.packageW) / $(Show $want.nvmeC) ($($S.Count) samples)"] = ($S.Count -ge 3 -and $bad.Count -eq 0)
    }
    if ($fx -eq 'runner_disks') {
        # every disk that is not NVMe has a base temperature of 65 or more, every secondary sensor 74 / 75
        $checks['NVMe never takes a non-NVMe disk or a secondary sensor (< 65 or N/A)'] = ($null -eq $final.nvmeC -or [double]$final.nvmeC -lt 65)
    }
    $states = if ($hasMap) { @{ tctl = ($j.hwinfoMapping | Where-Object Item -eq 'CPU Tctl').State; packagePower = ($j.hwinfoMapping | Where-Object Item -eq 'CPU 패키지 전력').State; nvme = ($j.hwinfoMapping | Where-Object Item -eq 'NVMe 최대 기본 온도').State } } else { @{} }
    foreach ($k in 'tctl', 'packagePower', 'nvme') { $checks["mapping $k = $($exp.states.$k)"] = $hasMap -and $states[$k] -eq $exp.states.$k }
    $got = if ($hasDrives) { (@($j.hwinfoDrives) | ForEach-Object { "$($_.Sensor)=$($_.Class)" }) -join ' | ' } else { '' }
    $wantDrives = (@($exp.drives) | ForEach-Object { "$($_.sensor)=$($_.class)" }) -join ' | '
    $checks["drive classes = JS reference ($wantDrives)"] = $hasDrives -and $got -eq $wantDrives
    if ($hasDrives -and -not $cim.error) {
        $mine = @{}; foreach ($d in @($j.diskList)) { $mine[[int]$d.Number] = $d }
        $diff = @(foreach ($c in @($cim.disks)) {
            $m = $mine[[int]$c.number]
            if ($null -eq $m) { "#$($c.number) missing" }
            elseif ([int]$m.BusType -ne [int]$c.busType) { "#$($c.number) bus $($m.BusType) vs CIM $($c.busType)" }
            elseif (((@($m.Letters) | Sort-Object) -join ',') -ne ((@($c.letters) | Sort-Object) -join ',')) { "#$($c.number) letters $(@($m.Letters) -join ',') vs CIM $(@($c.letters) -join ',')" }
        })
        $checks["IRON's disk list = CIM (number, bus type, letters of $(@($cim.disks).Count) disk(s))$(if ($diff) { ': ' + ($diff -join '; ') })"] = (-not $j.diskListError) -and @($j.diskList).Count -eq @($cim.disks).Count -and $diff.Count -eq 0
    } else { $checks["IRON's disk list = CIM"] = $false }
    foreach ($c in $checks.GetEnumerator()) {
        "    [$(if ($c.Value) { 'PASS' } else { 'FAIL' })] $($c.Key)"
        $rows += [pscustomobject]@{ Fixture = $fx; Check = $c.Key; Result = $(if ($c.Value) { 'PASS' } else { 'FAIL' }) }
        if (-not $c.Value) { $failures += "$fx / $($c.Key)" }
    }
    $rows += [pscustomobject]@{ Fixture = $fx; Check = 'final values'; Result = "$(Show $final.tctlC) / $(Show $final.packageW) / $(Show $final.nvmeC)" }
}
$rows | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $Out 'real-mapping.json') -Encoding utf8
"real sensor mapping checks: $(@($rows | Where-Object Result -eq 'PASS').Count) pass, $($failures.Count) fail"
if ($failures.Count -gt 0 -and -not $ReportOnly) { throw ("real sensor mapping checks failed:`n  " + ($failures -join "`n  ")) }
