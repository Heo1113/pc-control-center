<#
.SYNOPSIS
  Memory baseline: how much memory each candidate program uses, measured from outside the process the same way for all of
  them (IRON, an empty WPF app, Rust apps). Report only; it changes nothing.

.DESCRIPTION
  Candidates come from a JSON file: [{ "label": "...", "exe": "path", "args": ["..."] }, ...]. A relative exe path is taken
  from the JSON file's folder. The candidates run one at a time, round after round (A B C … A B C …), so a slow phase of the
  machine hits all of them.

  Per run: the first -WarmupSeconds are not counted, then a sample every -SampleSeconds until -Minutes in total:
    - Private MB      the process's private committed memory (PrivateMemorySize64, Task Manager's "Commit size")
    - Working set MB  the physical memory it holds now (shared pages included)
    - GPU dedicated / shared MB   the WDDM counters "GPU Process Memory(pid_N_*)" — on a PC with a GPU only; N/A otherwise.
                      Dedicated also counts surfaces other processes own, so it can overstate a process's own use
    - GPU local MB    "Local Usage" of the same counter set: what IRON shows per process (its own allocations)
    - CPU %           of the whole machine over the counted part
    - handles, threads, GDI and USER objects at the end
  The summary is the median of each candidate's runs. A program that exits early is reported with its exit code, never
  dropped silently.

.EXAMPLE
  pwsh -File Measure-Memory.ps1 -Config candidates.json -Minutes 4 -Rounds 2 -Out results
#>
param(
    [Parameter(Mandatory)] [string]$Config,
    [double]$Minutes = 4,
    [int]$Rounds = 2,
    [int]$WarmupSeconds = 60,
    [int]$SampleSeconds = 5,
    [string]$Out = 'memory-results'
)
$ErrorActionPreference = 'Stop'

Add-Type -Namespace MemoryBaseline -Name Native -MemberDefinition @'
[DllImport("user32.dll")] public static extern uint GetGuiResources(System.IntPtr hProcess, uint uiFlags);
'@

# Start-Process joins -ArgumentList items with plain spaces; quote each item by the Windows command-line rules.
function Join-ProcessArguments([string[]]$Items) {
    ($Items | ForEach-Object {
        if ($_ -eq '' -or $_ -match '[\s"]') { '"' + (($_ -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"' } else { $_ }
    }) -join ' '
}

function Get-GpuMemoryMb([int]$ProcessId) {
    # WDDM per-process counters (instances "pid_<N>_luid_..._phys_<n>"); missing on a machine without a GPU driver
    try {
        $base = "\GPU Process Memory(pid_$($ProcessId)_*)"
        $set = Get-Counter -Counter "$base\Dedicated Usage", "$base\Shared Usage", "$base\Local Usage" -ErrorAction Stop
        $sum = { param($name) ($set.CounterSamples | Where-Object Path -like "*\$name" | Measure-Object CookedValue -Sum).Sum }
        return @([Math]::Round((& $sum 'dedicated usage') / 1MB, 1), [Math]::Round((& $sum 'shared usage') / 1MB, 1), [Math]::Round((& $sum 'local usage') / 1MB, 1))
    } catch {
        return @($null, $null, $null)
    }
}

function Get-Median([object[]]$Values) {
    $v = @($Values | Where-Object { $null -ne $_ } | Sort-Object)
    if ($v.Count -eq 0) { return $null }
    if ($v.Count % 2) { return $v[[int][Math]::Floor($v.Count / 2)] }
    $mid = [int]($v.Count / 2)
    return [Math]::Round(($v[$mid - 1] + $v[$mid]) / 2, 2)
}

$configPath = (Resolve-Path $Config).Path
$configDir = Split-Path $configPath
# the parentheses then the pipe enumerate the array (Windows PowerShell 5.1 returns a JSON array as one object)
$candidates = @((Get-Content $configPath -Raw -Encoding UTF8 | ConvertFrom-Json) | ForEach-Object { $_ })
foreach ($c in $candidates) {
    $exe = if ([IO.Path]::IsPathRooted($c.exe)) { $c.exe } else { Join-Path $configDir $c.exe }
    if (-not (Test-Path $exe)) { throw "$($c.label): $exe not found" }
    $c | Add-Member -NotePropertyName fullExe -NotePropertyValue (Resolve-Path $exe).Path -Force
}

New-Item -ItemType Directory -Force -Path $Out | Out-Null
$logical = [Environment]::ProcessorCount
$runs = [Collections.Generic.List[object]]::new()
$samples = [Collections.Generic.List[object]]::new()

for ($r = 1; $r -le $Rounds; $r++) {
    foreach ($c in $candidates) {
        $argLine = Join-ProcessArguments @($c.args | ForEach-Object { [string]$_ })
        "[round $r] $($c.label): $($c.fullExe) $argLine"
        $start = @{ FilePath = $c.fullExe; PassThru = $true; WorkingDirectory = (Split-Path $c.fullExe) }
        if ($argLine) { $start.ArgumentList = $argLine }
        $p = Start-Process @start
        $handle = $p.Handle  # opened now, so the exit code and the GUI object counts stay readable
        $end = [DateTime]::UtcNow.AddMinutes($Minutes)
        $warmEnd = [DateTime]::UtcNow.AddSeconds($WarmupSeconds)
        $exitCode = $null
        $cpu0 = $null; $t0 = $null; $cpu1 = $null; $t1 = $null
        $private = @(); $working = @(); $gpuDed = @(); $gpuShared = @(); $gpuLocal = @()
        $last = $null
        while ([DateTime]::UtcNow -lt $end) {
            Start-Sleep -Seconds $SampleSeconds
            $p.Refresh()
            if ($p.HasExited) { $exitCode = $p.ExitCode; break }
            if ([DateTime]::UtcNow -lt $warmEnd) { continue }
            $now = [DateTime]::UtcNow
            if ($null -eq $cpu0) { $cpu0 = $p.TotalProcessorTime.TotalSeconds; $t0 = $now }
            $cpu1 = $p.TotalProcessorTime.TotalSeconds; $t1 = $now
            $pm = [Math]::Round($p.PrivateMemorySize64 / 1MB, 1)
            $ws = [Math]::Round($p.WorkingSet64 / 1MB, 1)
            $gpu = Get-GpuMemoryMb $p.Id
            $private += $pm; $working += $ws; $gpuDed += $gpu[0]; $gpuShared += $gpu[1]; $gpuLocal += $gpu[2]
            $gdi = $null; $user = $null
            try { $gdi = [MemoryBaseline.Native]::GetGuiResources($handle, 0); $user = [MemoryBaseline.Native]::GetGuiResources($handle, 1) } catch { }
            $last = [pscustomobject]@{ Handles = $p.HandleCount; Threads = $p.Threads.Count; Gdi = $gdi; User = $user }
            $samples.Add([pscustomobject]@{ Label = $c.label; Round = $r; Time = $now.ToString('o'); PrivateMb = $pm; WorkingSetMb = $ws; GpuDedicatedMb = $gpu[0]; GpuSharedMb = $gpu[1]; GpuLocalMb = $gpu[2] })
        }

        if (-not $p.HasExited) {
            Stop-Process -Id $p.Id -Force
            $p.WaitForExit(10000) | Out-Null
        }

        $span = if ($t0 -and $t1 -and $t1 -gt $t0) { ($t1 - $t0).TotalSeconds } else { 0 }
        $runs.Add([pscustomobject]@{
            Label = $c.label; Round = $r
            Status = if ($null -ne $exitCode) { "exited early ($exitCode)" } elseif ($private.Count -eq 0) { 'no samples' } else { 'ok' }
            Samples = $private.Count
            PrivateMb = Get-Median $private
            WorkingSetMb = Get-Median $working
            GpuDedicatedMb = Get-Median $gpuDed
            GpuSharedMb = Get-Median $gpuShared
            GpuLocalMb = Get-Median $gpuLocal
            CpuPct = if ($span -gt 0) { [Math]::Round(($cpu1 - $cpu0) / $span / $logical * 100, 3) } else { $null }
            Handles = $last.Handles; Threads = $last.Threads; Gdi = $last.Gdi; User = $last.User
        })
        Start-Sleep -Seconds 3
    }
}

$runs | Format-Table -AutoSize | Out-String -Width 220
$summary = foreach ($c in $candidates) {
    $s = @($runs | Where-Object { $_.Label -eq $c.label -and $_.Status -eq 'ok' })
    $failed = @($runs | Where-Object { $_.Label -eq $c.label -and $_.Status -ne 'ok' })
    [pscustomobject]@{
        Label = $c.label
        Runs = "$($s.Count)/$($s.Count + $failed.Count)"
        PrivateMb = Get-Median ($s.PrivateMb)
        WorkingSetMb = Get-Median ($s.WorkingSetMb)
        GpuDedicatedMb = Get-Median ($s.GpuDedicatedMb)
        GpuSharedMb = Get-Median ($s.GpuSharedMb)
        GpuLocalMb = Get-Median ($s.GpuLocalMb)
        CpuPct = Get-Median ($s.CpuPct)
        Handles = Get-Median ($s.Handles)
        Gdi = Get-Median ($s.Gdi)
        Note = ($failed.Status | Select-Object -Unique) -join '; '
    }
}
"== summary (median of runs; CPU % of the whole machine, $logical logical processors)"
$summary | Format-Table -AutoSize | Out-String -Width 220

$machine = [pscustomobject]@{
    Os = [Environment]::OSVersion.VersionString; LogicalProcessors = $logical
    Cpu = $(try { @(Get-CimInstance Win32_Processor -ErrorAction Stop | ForEach-Object Name) -join '; ' } catch { $null })
    RamGb = $(try { [Math]::Round((Get-CimInstance Win32_ComputerSystem -ErrorAction Stop).TotalPhysicalMemory / 1GB, 1) } catch { $null })
    Gpu = $(try { @(Get-CimInstance Win32_VideoController -ErrorAction Stop | ForEach-Object Name) -join '; ' } catch { $null })
    Minutes = $Minutes; Rounds = $Rounds; WarmupSeconds = $WarmupSeconds; SampleSeconds = $SampleSeconds
}
@{ machine = $machine; summary = $summary; runs = $runs } | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $Out 'memory.json') -Encoding utf8
$csv = @{ Path = (Join-Path $Out 'samples.csv'); Encoding = 'utf8' }
if ($PSVersionTable.PSVersion.Major -lt 6) { $csv.NoTypeInformation = $true }  # PowerShell 7 never writes the type line
$samples | Export-Csv @csv

if ($env:GITHUB_STEP_SUMMARY) {
    function Na($v) { if ($null -eq $v) { 'N/A' } else { $v } }
    @(
        "## 메모리 기준선 (중앙값, $Rounds 회 × $Minutes 분, 첫 $WarmupSeconds 초 제외)"
        ''
        "GPU: $(Na $machine.Gpu) · 논리 프로세서 $logical"
        ''
        '| 대상 | 성공 | Private MB | Working set MB | GPU 전용 MB | GPU 공유 MB | GPU Local MB | CPU % | 핸들 | GDI | 비고 |'
        '|---|---|---|---|---|---|---|---|---|---|---|'
    ) + ($summary | ForEach-Object {
        "| $($_.Label) | $($_.Runs) | $(Na $_.PrivateMb) | $(Na $_.WorkingSetMb) | $(Na $_.GpuDedicatedMb) | $(Na $_.GpuSharedMb) | $(Na $_.GpuLocalMb) | $(Na $_.CpuPct) | $(Na $_.Handles) | $(Na $_.Gdi) | $($_.Note) |"
    }) | Out-File -Append -Encoding utf8 $env:GITHUB_STEP_SUMMARY
}
