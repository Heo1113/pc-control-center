<#
  results 폴더를 zip 하나로 묶습니다(전송은 하지 않음). 공유 전에 summary.md의 "민감정보 자체 점검"과
  probe.json의 commandLine 값을 직접 확인하세요. 명령줄은 IRON이 이미 가린 형태(--token=***)만 담습니다.
#>
param([string]$Results = (Join-Path $PSScriptRoot '..\results'))
$ErrorActionPreference = 'Stop'
# A results folder with [ ], spaces or Korean in its path is taken as it is, never as a wildcard pattern: the folder is
# resolved literally and zipped with .NET (Compress-Archive also reads its destination as a path pattern).
$Results = [System.IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Results))
if (-not (Test-Path -LiteralPath $Results -PathType Container)) { throw "결과 폴더 없음: $Results" }
$zip = Join-Path (Split-Path $Results) ('IRON_Stage2_results_' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '.zip')
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($Results, $zip)
Write-Host "묶음: $zip"
