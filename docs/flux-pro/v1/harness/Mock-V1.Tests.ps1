# MOCK harness for Invoke-IronFluxV1.ps1 (cloud container, no device). Results are simulated, not measurements.
param([string]$Script)
$ErrorActionPreference = 'Stop'
. $Script   # dot-source: loads functions and types, does not run Invoke-Main

class FakeResult { [bool]$Ok; [int]$Bytes; [int]$Error; [string]$Kind; [double]$Ms }
class FakeWriter {
    [int]$Calls; [int]$DisposeCalls; [bool]$Disposed; [bool]$IoStuck; [int]$Attempts
    [scriptblock]$Behave; [System.Collections.ArrayList]$Sent = [System.Collections.ArrayList]::new()
    FakeWriter([scriptblock]$b) { $this.Behave = $b }
    [object] Write([byte[]]$report, [int]$timeout) {
        if ($this.Disposed) { throw 'write after dispose' }
        $this.Calls++; $this.Attempts++
        [void]$this.Sent.Add((($report | ForEach-Object { $_.ToString("X2") }) -join " "))
        $r = [FakeResult]::new(); $r.Ok = $true; $r.Bytes = $report.Length; $r.Kind = 'ok'
        & $this.Behave $this $r $timeout
        return $r
    }
    [void] Dispose() { $this.DisposeCalls++; $this.Disposed = $true }
}

$fails = 0
function Check($name, $cond) { if ($cond) { Write-Host "PASS  $name" } else { Write-Host "FAIL  $name"; $script:fails++ } }

function Run-Case($behave, [hashtable]$over = @{}, [scriptblock]$open = $null) {
    $script:t = 0.0; $script:sleeps = 0; $script:writer = [FakeWriter]::new($behave)
    $hooks = @{
        Now = { $script:t }; Sleep = { param($ms) $script:sleeps++; $script:t += $ms / 1000.0 }
        Stamp = { 'T+{0:0.000}' -f $script:t }; Conflict = { $null }; WriteGuard = { $null }; StepGuard = { $null }
    }
    foreach ($k in $over.Keys) { $hooks[$k] = $over[$k] }
    if (-not $open) { $open = { $script:writer } }
    Invoke-SendPhase -OpenWriter $open -Plan $script:Plan -Hooks $hooks 6>$null
}
$ok = { param($w, $r, $to) $script:t += 0.05 }

# A: normal run
$res = Run-Case $ok
Check 'A completed with 40 writes' ($res.completed -and @($res.writes).Count -eq 40 -and $writer.Calls -eq 40)
Check 'A every report is 65 bytes and passes ValidReport' (@($writer.Sent | Where-Object { ($_ -split ' ').Count -ne 65 }).Count -eq 0)
$expect = @($Plan | ForEach-Object { $e = '00 ' + $_.expect + (' 00' * 52); 1..10 | ForEach-Object { $e } })
Check 'A bytes sent equal the checked packets, in order' ((Compare-Object $expect @($writer.Sent) -SyncWindow 0).Count -eq 0)
Check 'A disposed exactly once' ($writer.DisposeCalls -eq 1 -and $res.handle.disposed)
Check 'A no sleep after the last write' ($sleeps -eq 39)
Check 'A write timeout passed is 1000 ms' ($script:WriteTimeoutMs -eq 1000)

# B: write error at write 5 -> no further write
$res = Run-Case { param($w, $r, $to) if ($w.Calls -eq 5) { $r.Ok = $false; $r.Bytes = 0; $r.Error = 1167; $r.Kind = 'write error' } }
Check 'B stops after failing write 5, no retry' (-not $res.completed -and $writer.Calls -eq 5 -and $res.stopReason -like 'write failed*1167*' -and $writer.DisposeCalls -eq 1)

# C: timeout at write 7
$res = Run-Case { param($w, $r, $to) if ($w.Calls -eq 7) { $r.Ok = $false; $r.Bytes = 0; $r.Error = 1460; $r.Kind = 'timeout, cancelled' } }
Check 'C stops at timed-out write 7' ($writer.Calls -eq 7 -and $res.stopReason -like '*timeout*' -and $writer.DisposeCalls -eq 1)

# D: short write
$res = Run-Case { param($w, $r, $to) if ($w.Calls -eq 3) { $r.Bytes = 64 } }
Check 'D stops at short write 3 (Ok but 64 bytes)' ($writer.Calls -eq 3 -and $res.stopReason -like '*bytes 64*')

# E: iUnity appears before write 12
$res = Run-Case $ok @{ Conflict = { if ($script:writer.Calls -ge 11) { 'process iunity pid 1' } else { $null } } }
Check 'E iUnity before write 12 -> 11 writes' ($writer.Calls -eq 11 -and $res.stopReason -like 'iUnity before write*' -and $writer.DisposeCalls -eq 1)

# F: WireView2 changes
$res = Run-Case $ok @{ WriteGuard = { if ($script:writer.Calls -ge 19) { 'WireView2 process changed' } else { $null } } }
Check 'F WireView2 change -> 19 writes' ($writer.Calls -eq 19 -and $res.stopReason -eq 'WireView2 process changed')

# G: COM change before step 3
$script:stepN = 0
$res = Run-Case $ok @{ StepGuard = { $script:stepN++; if ($script:stepN -eq 3) { 'COM port state changed' } else { $null } } }
Check 'G COM change before step 3 -> 20 writes' ($writer.Calls -eq 20 -and $res.stopReason -like 'before step 3*COM*')

# H: total time limit
$res = Run-Case $ok @{ Now = { if ($script:writer.Calls -ge 15) { 181.0 } else { $script:t } } }
Check 'H total limit -> 15 writes' ($writer.Calls -eq 15 -and $res.stopReason -like 'total time limit*')

# I: send phase limit (first write at t=0, slot > 60 s)
$res = Run-Case $ok @{ Now = { if ($script:writer.Calls -ge 29) { $script:t + 40 } else { $script:t } } }
Check 'I send limit -> 29 writes' ($writer.Calls -eq 29 -and $res.stopReason -like 'send time limit*')

# J: exception inside a write -> disposed, no further write
$res = Run-Case { param($w, $r, $to) if ($w.Calls -eq 4) { throw 'driver blew up' } }
Check 'J exception at write 4 -> stopped, disposed' ($writer.Calls -eq 4 -and $res.stopReason -like 'error:*' -and $writer.DisposeCalls -eq 1 -and -not $res.completed)
Check 'J attempts recorded so the 60 s observation still runs' ($res.handle.attempts -eq 4)

# K: open fails -> nothing written
$res = Run-Case $ok @{} { throw 'open for write failed (5)' }
Check 'K open failure -> 0 writes' ($writer.Calls -eq 0 -and $res.stopReason -like 'open for write failed*' -and -not $res.handle.opened)

# L: target selection
$m = @{ path = 'a'; match = $true }; $n = @{ path = 'b'; match = $false }
Check 'L one match of two -> selected' ((Select-FluxTarget @($m, $n)).path -eq 'a')
Check 'L zero matches -> refused' ($null -eq (Select-FluxTarget @($n)).path)
Check 'L two matches -> refused' ($null -eq (Select-FluxTarget @($m, @{ path = 'c'; match = $true })).path)
Check 'L no candidates -> refused' ($null -eq (Select-FluxTarget @()).path)

# M: identifiers removed
Check 'M HID path instance hidden' ((Hide-Instance '\\?\hid#vid_2022&pid_0522#b&9313b7b&5&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}') -eq '\\?\hid#vid_2022&pid_0522#<instance>#{4d1e55b2-f16f-11cf-88cb-001111000030}')
Check 'M USB serial hidden' ((Hide-Instance 'USB\VID_0483&PID_5740\0123456789AB') -eq 'USB\VID_0483&PID_5740\<instance>')

# M2: FTDI-style serial in the second segment, case-insensitive profile path
Check 'M FTDI serial removed' ((Hide-Instance 'FTDIBUS\VID_0403+PID_6001+A50285BIA\0000') -eq 'FTDIBUS\VID_0403&PID_6001\<instance>')
Check 'M id without VID/PID redacted' ((Hide-Instance 'ROOT\SOMETHING123\0000') -eq 'ROOT\<redacted>\<instance>')
$script:Home_ = 'C:\Users\Someone'
Check 'M profile path replaced regardless of case' ((Clean 'c:\users\SOMEONE\Downloads\x.exe') -eq '%USERPROFILE%\Downloads\x.exe')

# O: clock unavailable -> nothing written
$res = Run-Case $ok @{ Now = { $null } }
Check 'O clock returns null -> 0 writes' ($writer.Calls -eq 0 -and $res.stopReason -eq 'clock unavailable' -and $writer.DisposeCalls -eq 1)

# P: limits are checked after the (slow) guards: a guard that takes the clock past the limit stops the write
$res = Run-Case $ok @{ Conflict = { if ($script:writer.Calls -ge 6) { $script:t = 500.0 }; $null } }
Check 'P limit re-read after guards -> 6 writes' ($writer.Calls -eq 6 -and $res.stopReason -like 'total time limit*')

# N: the C# writer refuses a bad report before any I/O (validation is pure)
Check 'N 13-byte buffer is not a valid report' (-not [IronFluxV1Packet]::ValidReport((New-Object byte[] 13)))

Write-Host "mock failures: $fails"
exit $fails
