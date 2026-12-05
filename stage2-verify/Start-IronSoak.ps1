<#
  IRON Stage 2 실기 검증 — 12시간 연속 실행 (실제 데이터 창)

  IRON 창을 실제 데이터 모드로 띄우고 1분마다 IRON 자신의 메모리·핸들·GDI·소스 상태를 CSV에 남깁니다.
  창은 평소처럼 쓰고(트레이로 내려도 됨) 12시간 뒤 Analyze-SoakLog.ps1로 분석합니다.
  주의: HWiNFO 무료판은 REST가 12시간 뒤 멈춘다는 2차 보도가 있습니다. 그 시점의 IRON 상태(OFFLINE 전환)도 기록됩니다.

    .\Start-IronSoak.ps1
#>
param([string]$Out = (Join-Path $PSScriptRoot '..\results'))
$ErrorActionPreference = 'Stop'
# Start-Process joins -ArgumentList items with plain spaces, so a path with a space becomes two arguments (re-audit: kit
# paths). Each item is quoted by the Windows command-line rules (CommandLineToArgvW / .NET) and passed as one string.
function Join-ProcessArguments([string[]]$Items) {
    ($Items | ForEach-Object {
        if ($_ -eq '' -or $_ -match '[\s"]') { '"' + (($_ -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"' } else { $_ }
    }) -join ' '
}
# Start-Process resolves -FilePath and the PowerShell path cmdlets read -Path as a wildcard pattern, so a kit folder named
# "검증 키트 [15]" made Test-Path miss Iron.App.exe. Every path here is taken literally: -LiteralPath for the cmdlets, .NET for
# folders and for starting IRON.
function Get-FullPath([string]$Path) { [System.IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)) }
function Start-Iron([string]$Exe, [string]$Arguments) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo $Exe, $Arguments
    $psi.UseShellExecute = $false
    $psi.WorkingDirectory = (Get-Location -PSProvider FileSystem).ProviderPath
    [System.Diagnostics.Process]::Start($psi)
}
$exe = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\IRON\Iron.App.exe'))
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Iron.App.exe 없음: $exe" }
$Out = Get-FullPath $Out
[void][System.IO.Directory]::CreateDirectory($Out)
$csv = Join-Path $Out ('soak_' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '.csv')
$p = Start-Iron $exe (Join-ProcessArguments '--source', 'real', '--soak-log', $csv)
Write-Host "IRON(실제 데이터) 시작 (PID $($p.Id)). 기록: $csv"
Write-Host "12시간 뒤:  .\Analyze-SoakLog.ps1 -Csv `"$csv`""
