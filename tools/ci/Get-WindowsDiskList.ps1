<#
  This PC's physical disks from the Windows Storage CIM provider (root/Microsoft/Windows/Storage MSFT_Disk / MSFT_Partition), as the
  disk list the HWiNFO drive mapping takes ({ error, disks: [{ number, model, friendlyName, busType, letters }] }, no serial numbers).
  A second, independent source for the list IRON reads itself (Iron.Stage2 DiskInventoryReader: SetupAPI + storage IOCTLs): CI
  compares the two and feeds this one to the JS reference model for the expected values. Read only.

    ./tools/ci/Get-WindowsDiskList.ps1 -Out disks.json
#>
param([string]$Out)
$ErrorActionPreference = 'Stop'
# the raw CIM values: once the Storage module is loaded in the session (Get-Disk, Update-HostStorageCache …) its type data
# turns MSFT_Disk.BusType into a name ("NVMe") — run 19 failed on that
function Raw($o, [string]$n) { if ($null -ne $o.CimInstanceProperties) { $p = $o.CimInstanceProperties[$n]; if ($null -ne $p) { $p.Value } } else { $o.$n } }
try {
    $ns = 'root/Microsoft/Windows/Storage'
    $parts = @(Get-CimInstance -Namespace $ns -ClassName MSFT_Partition | ForEach-Object {
        $l = Raw $_ 'DriveLetter'
        [pscustomobject]@{ Disk = [int](Raw $_ 'DiskNumber'); Letter = $(if ($null -ne $l -and [int][char]$l -ne 0) { ([string][char]$l).ToUpperInvariant() } else { $null }) } })
    $disks = foreach ($d in @(Get-CimInstance -Namespace $ns -ClassName MSFT_Disk | Sort-Object { [int](Raw $_ 'Number') })) {
        $n = [int](Raw $d 'Number')
        $letters = @($parts | Where-Object { $_.Disk -eq $n -and $_.Letter } | ForEach-Object Letter | Sort-Object -Unique)
        [ordered]@{ number = $n; model = "$(Raw $d 'Model')".Trim(); friendlyName = "$(Raw $d 'FriendlyName')".Trim(); busType = [int](Raw $d 'BusType'); letters = @($letters) }
    }
    $r = [ordered]@{ error = $null; disks = @($disks) }
} catch {
    $r = [ordered]@{ error = "$($_.Exception.GetType().Name): $($_.Exception.Message)"; disks = @() }
}
$json = $r | ConvertTo-Json -Depth 5
if ($Out) { [System.IO.File]::WriteAllText($Out, $json, (New-Object System.Text.UTF8Encoding $false)) }
$json
