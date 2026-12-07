<#
  CI runner only: attaches (or detaches) a 64 MB VHDX with a drive letter, a disk whose bus is "File Backed Virtual" (15) —
  certainly not NVMe — so the real-probe drive test (Test-RealSensorMapping.ps1, runner_disks) always has a non-NVMe disk
  beside whatever the runner VM has (some runners have only NVMe disks, some only SAS). 3847c29 counts it (65 °C) as NVMe;
  this branch must not. Refuses to run outside GitHub Actions: it changes the machine's disks.

    ./tools/ci/Mount-TestDisk.ps1 -Attach
    ./tools/ci/Mount-TestDisk.ps1 -Detach
#>
param([switch]$Attach, [switch]$Detach)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'Mount-TestDisk.ps1 runs only on a CI runner (it attaches a virtual disk)' }
$vhd = Join-Path $env:RUNNER_TEMP 'iron-not-nvme-test.vhdx'
$dp = Join-Path $env:RUNNER_TEMP 'iron-test-disk.txt'
function Invoke-DiskPart([string[]]$Lines) {
    [System.IO.File]::WriteAllLines($dp, $Lines, (New-Object System.Text.ASCIIEncoding))
    $out = diskpart /s $dp 2>&1
    $code = $LASTEXITCODE
    $out | ForEach-Object { "    diskpart: $_" }
    if ($code -ne 0) { throw "diskpart exit $code" }
}
if ($Attach) {
    if (Test-Path -LiteralPath $vhd) { throw "$vhd already exists (detach first)" }
    $used = @([System.IO.DriveInfo]::GetDrives() | ForEach-Object { $_.Name.Substring(0, 1).ToUpperInvariant() })
    $letter = @([char[]](86..90 + 72..85) | ForEach-Object { [string]$_ } | Where-Object { $used -notcontains $_ })[0]
    if (-not $letter) { throw 'no free drive letter' }
    Invoke-DiskPart @("create vdisk file=""$vhd"" maximum=64 type=fixed", "select vdisk file=""$vhd""", 'attach vdisk',
        'create partition primary', 'format fs=ntfs quick label=IRONTEST', "assign letter=$letter")
    try { Update-HostStorageCache -ErrorAction Stop } catch { "    (Update-HostStorageCache: $($_.Exception.Message))" }
    $d = Get-CimInstance -Namespace root/Microsoft/Windows/Storage -ClassName MSFT_Partition | Where-Object { [string][char]$_.DriveLetter -eq $letter }
    "test disk attached: $letter`: on disk $($d.DiskNumber) ($vhd)"
}
if ($Detach) {
    if (-not (Test-Path -LiteralPath $vhd)) { 'no test disk attached'; return }
    Invoke-DiskPart @("select vdisk file=""$vhd""", 'detach vdisk')
    Remove-Item -LiteralPath $vhd, $dp -ErrorAction SilentlyContinue
    try { Update-HostStorageCache -ErrorAction Stop } catch { }
    'test disk detached'
}
