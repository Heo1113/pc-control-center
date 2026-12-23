<#
  Starts IRON (Rust) when this user signs in to Windows, with IRON-DIMM.cmd's options and in the notification area.
  IRON-AutoStart.cmd runs it (as administrator). -On or -Off skips the question.

  IRON needs administrator rights for the CPU and DIMM temperatures, so it is a scheduled task ("run with highest
  privileges") and not a startup entry, which would ask for permission every time. A program that starts elevated must not
  lie where a program without those rights could replace it: IRON is copied to Program Files first.
#>
param([switch]$On, [switch]$Off, [string]$To = (Join-Path $env:ProgramFiles 'IRON-Rust'))
$ErrorActionPreference = 'Stop'
$task = 'IRON Rust'
$me = [Security.Principal.WindowsIdentity]::GetCurrent()

function Main {
  if (-not ([Security.Principal.WindowsPrincipal]$me).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'IRON-AutoStart.cmd를 마우스 오른쪽 단추로 눌러 "관리자 권한으로 실행"하세요.'
  }
  if (-not $On -and -not $Off) {
    switch (Read-Host 'IRON을 부팅할 때 켤까요?  1 = 켜기, 2 = 끄기') { '1' { $On = $true } '2' { $Off = $true } default { throw '바꾼 것이 없습니다.' } }
  }
  $old = Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
  if ($Off) {
    if ($old) { Unregister-ScheduledTask -TaskName $task -Confirm:$false; '자동 시작을 껐습니다.' } else { '자동 시작이 등록되어 있지 않습니다.' }
    if (Test-Path $To) { "프로그램과 설정은 그대로 있습니다: $To" }
    return
  }

  $exe = Join-Path $To 'iron.exe'
  $running = @(Get-Process iron -ErrorAction SilentlyContinue | Where-Object Path | Select-Object -ExpandProperty Path)
  if ($PSScriptRoot.TrimEnd('\') -ne $To.TrimEnd('\')) {
    if ($running -contains $exe) { throw '설치된 IRON이 켜져 있습니다. 트레이 아이콘을 우클릭해 "완전 종료"한 뒤 다시 실행하세요.' }
    New-Item -ItemType Directory -Force -Path $To | Out-Null
    foreach ($f in 'iron.exe', 'IRON-DIMM.cmd', 'IRON-AutoStart.cmd', 'autostart.ps1') { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $f) -Destination $To -Force }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'pawnio') -Destination $To -Recurse -Force
    # the settings in use: those of the IRON running now, else those beside this script; settings already there stay
    if (-not (Test-Path (Join-Path $To 'viewer-settings'))) {
      $from = @($running | ForEach-Object { Split-Path $_ }) + $PSScriptRoot | ForEach-Object { Join-Path $_ 'viewer-settings' } | Where-Object { Test-Path $_ } | Select-Object -First 1
      if ($from) { Copy-Item -LiteralPath $from -Destination $To -Recurse; "설정을 가져왔습니다: $from" }
    }
    "복사했습니다: $To"
  }

  $arguments = '--source real --layout viewer --settings-dir "{0}" --cpu-pawnio --ram-pawnio 4 --external-devices off --tray' -f (Join-Path $To 'viewer-settings')
  $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -Priority 5
  $trigger = New-ScheduledTaskTrigger -AtLogOn -User $me.Name
  $trigger.Delay = 'PT5S'
  Register-ScheduledTask -TaskName $task -Force -Trigger $trigger -Settings $settings `
    -Action (New-ScheduledTaskAction -Execute $exe -Argument $arguments -WorkingDirectory $To) `
    -Principal (New-ScheduledTaskPrincipal -UserId $me.Name -LogonType Interactive -RunLevel Highest) `
    -Description 'Windows에 로그인하면 IRON (Rust)을 트레이로 시작합니다. 끄기: IRON-AutoStart.cmd' | Out-Null
  '자동 시작을 등록했습니다. Windows에 로그인하면 약 5초 뒤 트레이에 켜집니다.'
  if ($running) {
    '지금은 다른 폴더의 IRON이 켜져 있습니다. 완전 종료한 뒤 다시 부팅하면 설치된 IRON이 켜집니다.'
  } else {
    Start-ScheduledTask -TaskName $task
    '지금도 트레이로 켰습니다.'
  }
}

try { Main } catch { Write-Host $_.Exception.Message -ForegroundColor Red; exit 1 }
