<#
  Checks one probe.json of "Iron.App.exe --probe-real" (Stage 2 real readers) and prints what was read.
    - the secret planted in a test process's command line appears nowhere in the file (only the redacted form)
    - CPU load and RAM are read; with the mock HWiNFO server: CPU Tctl 64.8 °C, WireView 6 pins (fixture values), and NVMe 48 °C
      only when this PC really has that NVMe disk (the fixture's "Samsung SSD 990 PRO 2TB"): a drive group counts as NVMe only
      once matched to one Windows disk whose bus is NVMe, so on any other PC NVMe stays empty (BUS_UNCONFIRMED)
    - the Windows disk list IRON read (diskList: number, model, bus type, drive letters; no serial numbers) agrees with the
      Windows Storage CIM provider on each disk's bus type and drive letters (skipped with a note where CIM cannot be read)
    - processes are identified (the test script is named, its command line redacted)
  Exit code 1 when a check fails.
#>
param(
    [Parameter(Mandatory)] [string]$Probe,
    [string]$Secret,
    [switch]$ExpectHwInfo,
    [string]$Label = 'probe'
)
$ErrorActionPreference = 'Stop'
$raw = Get-Content -LiteralPath $Probe -Raw -Encoding utf8 # literal: a kit path with [ ] is not a pattern
$j = $raw | ConvertFrom-Json
$fails = @()
function Check([string]$name, [bool]$ok, $detail) {
    "  [{0}] {1}{2}" -f $(if ($ok) { 'OK' } else { 'FAIL' }), $name, $(if ($null -ne $detail -and "$detail" -ne '') { " — $detail" } else { '' })
    if (-not $ok) { $script:fails += $name }
}

"== $Label · elevated=$($j.elevated) · UI $($j.uiCulture) · $($j.os) · $($j.seconds) s"
foreach ($s in $j.sources) { "  source: $($s.Name) = $($s.State)$(if ($s.Detail) { ' — ' + $s.Detail })" }
"  IRON itself: CPU $($j.iron.cpuPercent)% · Private $($j.iron.privateMb) MB · WS $($j.iron.workingSetMb) MB · handles $($j.iron.handles) · threads $($j.iron.threads) · GDI $($j.iron.gdi) · USER $($j.iron.user)"
"  loops: hardware $($j.stats.HardwareReads) reads (skipped $($j.stats.HardwareSkipped), last $([math]::Round($j.stats.HardwareLastMs,1)) ms) · processes $($j.stats.ProcessReads) reads (skipped $($j.stats.ProcessSkipped), last $([math]::Round($j.stats.ProcessLastMs,1)) ms)"
if ($j.stats.HwInfo) { "  HWiNFO: requests $($j.stats.HwInfo.Requests) · ok $($j.stats.HwInfo.Ok) · failed $($j.stats.HwInfo.Failed) · skipped $($j.stats.HwInfo.SkippedLate) · SDB loads $($j.stats.HwInfo.SdbLoads)" }
$f = $j.frame
"  frame: phase $($f.phase) · GPUs $(@($f.gpus).Count) · CPU load $($f.cpu.LoadPercent) · Tctl $($f.cpu.TctlC) · RAM $($f.ram.UsedGb)/$($f.ram.TotalGb) GB · SSD $($f.ssd.TemperatureC) °C, read $($f.ssd.ReadMBps) MB/s · WireView $($f.wireView.Connected) pins $(@($f.wireView.PinCurrentsA).Count) · processes on GPU $(@($f.processes).Count)"

if ($j.PSObject.Properties['nvmeTemperature']) {
    "  NVMe temperature: source $($j.nvmeTemperature.source) · $($j.nvmeTemperature.valueC) °C · $($j.nvmeTemperature.detail)"
    foreach ($d in @($j.nvmeTemperature.disks)) { "    disk $($d.DiskNumber) $($d.Model): $(if ($null -ne $d.TemperatureC) { "$($d.TemperatureC) °C" } else { $d.Reason }) (sensors $($d.SensorCount))" }
}
if ($Secret) { Check 'secret from the test command line is nowhere in probe.json' (-not $raw.Contains($Secret)) $null }
Check 'CPU load read (Windows counters)' ($null -ne $f.cpu.LoadPercent) $f.cpu.LoadPercent
Check 'RAM read' ($null -ne $f.ram.UsedGb) $f.ram.UsedGb
# installed RAM is what Windows reports, never an assumed size (the 128 GB stand-in was removed)
$installedGb = [math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB, 0)
Check "RAM total = installed RAM ($installedGb GB per CIM, not assumed)" ($null -ne $f.ram.TotalGb -and [math]::Abs($f.ram.TotalGb - $installedGb) -le 1) $f.ram.TotalGb
Check 'no GPU without a reading claims a VRAM size' (@($f.gpus | Where-Object { $null -eq $_.VramUsedGb -and $null -ne $_.VramTotalGb }).Count -eq 0) $null
Check 'NVML state reported' (@($j.sources | Where-Object { $_.Name -like 'NVML*' -and $_.State -in 'Live', 'Unavailable' }).Count -eq 1) ($j.sources | Where-Object { $_.Name -like 'NVML*' } | ForEach-Object State)
if ($ExpectHwInfo) {
    # the mock serves the RC3 synthetic fixture: IRON must say so (IRON-01), never "Live" as if it were real sensors
    Check 'HWiNFO REST flowing and marked synthetic (mock server)' (@($j.sources | Where-Object { $_.Name -eq 'HWiNFO REST' -and $_.State -eq 'Synthetic' }).Count -eq 1) (($j.sources | Where-Object { $_.Name -eq 'HWiNFO REST' }).State)
    Check 'CPU Tctl from HWiNFO = 64.8 (fixture)' ($f.cpu.TctlC -eq 64.8) $f.cpu.TctlC
    # the fixture's drive group has no drive letter: it is that disk only when this PC has exactly one disk of that model, on the NVMe bus
    $fxModel = 'Samsung SSD 990 PRO 2TB'
    $same = @($j.diskList | Where-Object { $_.Model -eq $fxModel -or $_.FriendlyName -eq $fxModel })
    $isNvme = $same.Count -eq 1 -and [int]$same[0].BusType -eq 17
    $native = $j.PSObject.Properties['nvmeTemperature'] -and $j.nvmeTemperature.source -eq 'WindowsStorageDriver'
    if ($native) {
        # standalone: the Windows storage driver's own NVMe temperature comes first; HWiNFO S.M.A.R.T. only when no disk answers
        $vals = @($j.nvmeTemperature.disks | Where-Object { $null -ne $_.TemperatureC } | ForEach-Object { [double]$_.TemperatureC })
        $max = if ($vals.Count) { ($vals | Measure-Object -Maximum).Maximum } else { $null }
        Check "NVMe temperature = highest Windows storage driver value ($($vals.Count) disk(s))" ($null -ne $max -and $f.ssd.TemperatureC -eq $max) $f.ssd.TemperatureC
    }
    elseif ($isNvme) { Check "NVMe temperature = 48 (fixture; this PC has the NVMe disk $fxModel)" ($f.ssd.TemperatureC -eq 48) $f.ssd.TemperatureC }
    else { Check "NVMe temperature empty (fixture drive $fxModel is not an NVMe disk of this PC: never counted unconfirmed)" ($null -eq $f.ssd.TemperatureC) $f.ssd.TemperatureC }
    if ($j.PSObject.Properties['hwinfoMapping']) {
        $st = @{}; foreach ($m in @($j.hwinfoMapping)) { $st[$m.Item] = $m.State }
        $nvmeWant = if ($isNvme) { 'OK' } elseif ($same.Count -eq 1) { 'NOT_NVME or BUS_UNCONFIRMED' } else { 'BUS_UNCONFIRMED' }
        Check "HWiNFO sensors mapped (Tctl, package power: OK; NVMe: $nvmeWant)" (@($j.hwinfoMapping).Count -eq 3 -and $st['CPU Tctl'] -eq 'OK' -and $st['CPU 패키지 전력'] -eq 'OK' -and $nvmeWant -like "*$($st['NVMe 최대 기본 온도'])*") ((@($j.hwinfoMapping) | ForEach-Object { "$($_.Item)=$($_.State)" }) -join ', ')
    }
    Check 'WireView 6 pins (fixture)' ($f.wireView.Connected -and @($f.wireView.PinCurrentsA).Count -eq 6) (@($f.wireView.PinCurrentsA) -join ', ')
}
if ($null -ne $j.PSObject.Properties['diskList'] -and ($j.diskList -or $j.diskListError)) {
    # read only when HWiNFO reports a drive group; once per drive set, not per HWiNFO read
    "  Windows disks read by IRON ($($j.stats.HwInfo.DiskListReads) read(s)): $(if ($j.diskListError) { 'ERROR ' + $j.diskListError } else { (@($j.diskList) | ForEach-Object { "#$($_.Number) $($_.FriendlyName) · bus $($_.Bus) [$(@($_.Letters) -join ',')]" }) -join ' · ' })"
    foreach ($d in @($j.hwinfoDrives)) { "  drive group: $($d.Sensor) = $($d.Class)$(if ($d.Reason) { ' — ' + $d.Reason })" }
    Check 'Windows disk list read (no error)' (-not $j.diskListError -and @($j.diskList).Count -ge 1) $(if ($j.diskListError) { $j.diskListError } else { "$(@($j.diskList).Count) disk(s)" })
    # at most once a minute on the same drive groups (TTL 60 s), plus one read per drive set change: never once per HWiNFO read
    $maxReads = 2 + [math]::Floor([double]$j.seconds / 60)
    Check "disk list read at most once a minute (≤ $maxReads in $($j.seconds) s), not per HWiNFO read" ([int]$j.stats.HwInfo.DiskListReads -le $maxReads) $j.stats.HwInfo.DiskListReads
    if ($null -ne $j.PSObject.Properties['diskCache'] -and $j.diskCache) {
        $c = $j.diskCache
        "  disk list cache: age $($c.AgeSeconds) s · last $($c.LastResult) · reads $($c.Loads) (last: $($c.LastReason)) · invalidated $($c.Invalidations) (generation $($c.Generation), results thrown away $($c.Discarded))$(if ($c.Pending) { ' · pending ' + $c.Pending }) · read $($c.LastLoadMs) ms (max $($c.MaxLoadMs) ms)"
        Check 'disk list in use is younger than 60 s' ($null -ne $c.AgeSeconds -and [double]$c.AgeSeconds -lt 60) $c.AgeSeconds
    }
    $cim = $null
    try { $cim = & (Join-Path $PSScriptRoot 'Get-WindowsDiskList.ps1') | ConvertFrom-Json } catch { $cim = $null }
    if ($null -ne $cim -and -not $cim.error -and -not $j.diskListError) {
        $mine = @{}; foreach ($d in @($j.diskList)) { $mine[[int]$d.Number] = $d }
        $diff = @(foreach ($c in @($cim.disks)) {
            $m = $mine[[int]$c.number]
            if ($null -eq $m) { "#$($c.number) missing" }
            elseif ([int]$m.BusType -ne [int]$c.busType) { "#$($c.number) bus $($m.BusType) vs CIM $($c.busType)" }
            elseif (((@($m.Letters) | Sort-Object) -join ',') -ne ((@($c.letters) | Sort-Object) -join ',')) { "#$($c.number) letters $(@($m.Letters) -join ',') vs CIM $(@($c.letters) -join ',')" }
        })
        Check "disk list = Windows Storage CIM (bus type, drive letters of $(@($cim.disks).Count) disk(s))" (@($j.diskList).Count -eq @($cim.disks).Count -and $diff.Count -eq 0) ($diff -join '; ')
    } elseif ($env:GITHUB_ACTIONS -eq 'true') { Check 'disk list compared with Windows Storage CIM (CI: must be possible)' $false $(if ($null -eq $cim) { 'Get-WindowsDiskList.ps1 not next to this script' } elseif ($cim.error) { 'CIM: ' + $cim.error } else { 'IRON could not read it' }) }
    else { "  (disk list not compared with CIM: $(if ($null -eq $cim) { 'Get-WindowsDiskList.ps1 not next to this script' } elseif ($cim.error) { 'CIM: ' + $cim.error } else { 'IRON could not read it' }))" }
} elseif ($ExpectHwInfo) { Check 'Windows disk list recorded in probe.json (diskList)' $false 'this build reads no disk list' }
$ids = @($j.identities)
Check 'processes identified' ($ids.Count -ge 30) $ids.Count
$sleeper = @($ids | Where-Object { $_.executor -like '*sleeper.py*' })
if ($Secret) {
    Check 'test script named in its identity' ($sleeper.Count -ge 1) ($sleeper | Select-Object -First 1 | ForEach-Object { $_.cell + ' | ' + $_.executor })
    Check 'its command line kept only redacted' ($sleeper.Count -ge 1 -and $sleeper[0].commandLine -like '*--api-key=`*`*`**') ($sleeper | Select-Object -First 1 | ForEach-Object commandLine)
}
"  identities (sample):"
foreach ($n in 'svchost.exe', 'dllhost.exe', 'cmd.exe', 'powershell.exe', 'pwsh.exe', 'python.exe', 'conhost.exe', 'dotnet.exe', 'explorer.exe', 'csrss.exe', 'RuntimeBroker.exe', 'msedgewebview2.exe') {
    $i = $ids | Where-Object { $_.image -eq $n } | Select-Object -First 1
    if ($i) { "    $($i.image): $($i.cell)$(if ($i.inferred) { ' ~' }) | $($i.detail) | role: $($i.role) | $(@($i.notes) -join '; ') | icon $($i.icon)" }
}
if ($env:GITHUB_STEP_SUMMARY) { "## Stage 2 탐침 ($Label)`n`n실패: $($fails.Count) · 식별 $($ids.Count)개 · IRON CPU $($j.iron.cpuPercent)% · Private $($j.iron.privateMb) MB · 핸들 $($j.iron.handles) · GDI $($j.iron.gdi)" | Out-File -Append -Encoding utf8 $env:GITHUB_STEP_SUMMARY }
if ($fails.Count -gt 0) { throw "probe checks failed: $($fails -join '; ')" }
