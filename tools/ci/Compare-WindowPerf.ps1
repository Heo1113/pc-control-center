<#
  Before/after resource use of the IRON window on real data (--source real --soak-log), the builds interleaved
  (A B A B …) so a slow phase of the runner hits both. Per run: CPU % of the whole machine (cpuSeconds per minute after the
  first minute ÷ elapsed ÷ logical processors), mean Private / Working Set, last handles, GDI, USER. Report only.
#>
param(
    [Parameter(Mandatory)] [string[]]$Labels,
    [Parameter(Mandatory)] [string[]]$Exes,
    [double]$Minutes = 4,
    [int]$Rounds = 2,
    [string]$Out = 'dist/perf',
    [string[]]$Extra = @()   # more arguments for every run, e.g. --start-hidden
)
$ErrorActionPreference = 'Stop'
# Start-Process joins -ArgumentList items with plain spaces, so a path with a space becomes two arguments (re-audit: kit
# paths). Each item is quoted by the Windows command-line rules (CommandLineToArgvW / .NET) and passed as one string.
function Join-ProcessArguments([string[]]$Items) {
    ($Items | ForEach-Object {
        if ($_ -eq '' -or $_ -match '[\s"]') { '"' + (($_ -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"' } else { $_ }
    }) -join ' '
}
New-Item -ItemType Directory -Force -Path $Out | Out-Null
$results = @()
for ($r = 1; $r -le $Rounds; $r++) {
    for ($i = 0; $i -lt $Labels.Count; $i++) {
        $csv = Join-Path (Resolve-Path $Out) ("perf-{0}-r{1}.csv" -f ($Labels[$i] -replace '[^\w.-]', '_'), $r)
        $p = Start-Process $Exes[$i] -ArgumentList (Join-ProcessArguments (@('--source', 'real', '--soak-log', $csv) + $Extra)) -PassThru
        if ($p.WaitForExit([int]($Minutes * 60 * 1000 + 20000))) { throw "$($Labels[$i]) exited during the run (exit $($p.ExitCode))" }
        Stop-Process -Id $p.Id
        Start-Sleep 2
        $rows = @(Import-Csv $csv)
        if ($rows.Count -lt 3) { throw "$($Labels[$i]): too few soak lines ($($rows.Count))" }
        $after = @($rows | Select-Object -Skip 1)
        $t0 = [DateTimeOffset]::Parse($after[0].time); $t1 = [DateTimeOffset]::Parse($after[-1].time)
        $cpu = ([double]$after[-1].cpuSeconds - [double]$after[0].cpuSeconds) / ($t1 - $t0).TotalSeconds / [Environment]::ProcessorCount * 100
        $results += [pscustomobject]@{
            Build = $Labels[$i]; Round = $r; Minutes = [Math]::Round(($t1 - $t0).TotalMinutes, 1)
            CpuPct = [Math]::Round($cpu, 3)
            PrivateMb = [Math]::Round((($after | ForEach-Object { [double]$_.privateMb }) | Measure-Object -Average).Average, 1)
            WorkingSetMb = [Math]::Round((($after | ForEach-Object { [double]$_.workingSetMb }) | Measure-Object -Average).Average, 1)
            Handles = [int]$after[-1].handles; Gdi = [int]$after[-1].gdi; User = [int]$after[-1].user; Threads = [int]$after[-1].threads
        }
    }
}
$results | Format-Table -AutoSize | Out-String -Width 200
$summary = foreach ($l in $Labels) {
    $s = @($results | Where-Object Build -eq $l)
    [pscustomobject]@{
        Build = $l; Runs = $s.Count
        CpuPctMean = [Math]::Round(($s | Measure-Object CpuPct -Average).Average, 3)
        CpuPctMin = ($s | Measure-Object CpuPct -Minimum).Minimum; CpuPctMax = ($s | Measure-Object CpuPct -Maximum).Maximum
        PrivateMbMean = [Math]::Round(($s | Measure-Object PrivateMb -Average).Average, 1)
        HandlesMean = [Math]::Round(($s | Measure-Object Handles -Average).Average, 0)
        Gdi = ($s | Measure-Object Gdi -Maximum).Maximum
    }
}
"== summary (machine CPU %, {0} logical processors; IRON window on real data, mock HWiNFO)" -f [Environment]::ProcessorCount
$summary | Format-Table -AutoSize | Out-String -Width 200
@{ runs = $results; summary = $summary } | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $Out 'perf.json') -Encoding utf8
if ($env:GITHUB_STEP_SUMMARY) {
    "## 창 성능 비교 (수정 전후, 실측 데이터)`n`n| 빌드 | 실행 | CPU % 평균 (최소–최대) | Private MB | 핸들 | GDI |`n|---|---|---|---|---|---|" | Out-File -Append -Encoding utf8 $env:GITHUB_STEP_SUMMARY
    foreach ($s in $summary) { "| $($s.Build) | $($s.Runs) | $($s.CpuPctMean) ($($s.CpuPctMin)–$($s.CpuPctMax)) | $($s.PrivateMbMean) | $($s.HandlesMean) | $($s.Gdi) |" | Out-File -Append -Encoding utf8 $env:GITHUB_STEP_SUMMARY }
}
