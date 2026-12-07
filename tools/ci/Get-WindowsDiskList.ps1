<#
  This PC's physical disks from the Windows Storage CIM provider (root/Microsoft/Windows/Storage MSFT_Disk / MSFT_Partition), as the
  disk list the HWiNFO drive mapping takes ({ error, disks: [{ number, model, friendlyName, busType, letters }] }, no serial numbers).
  A second, independent source for the list IRON reads itself (Iron.Stage2 DiskInventoryReader: SetupAPI + storage IOCTLs): CI
  compares the two and feeds this one to the JS reference model for the expected values. Read only.

    ./tools/ci/Get-WindowsDiskList.ps1 -Out disks.json
#>
param([string]$Out)
$ErrorActionPreference = 'Stop'
try {
    $ns = 'root/Microsoft/Windows/Storage'
    $parts = @(Get-CimInstance -Namespace $ns -ClassName MSFT_Partition)
    $disks = foreach ($d in @(Get-CimInstance -Namespace $ns -ClassName MSFT_Disk | Sort-Object Number)) {
        $letters = @($parts | Where-Object { $_.DiskNumber -eq $d.Number -and $_.DriveLetter -and [int][char]$_.DriveLetter -ne 0 } |
            ForEach-Object { ([string][char]$_.DriveLetter).ToUpperInvariant() } | Sort-Object -Unique)
        [ordered]@{ number = [int]$d.Number; model = "$($d.Model)".Trim(); friendlyName = "$($d.FriendlyName)".Trim(); busType = [int]$d.BusType; letters = @($letters) }
    }
    $r = [ordered]@{ error = $null; disks = @($disks) }
} catch {
    $r = [ordered]@{ error = "$($_.Exception.GetType().Name): $($_.Exception.Message)"; disks = @() }
}
$json = $r | ConvertTo-Json -Depth 5
if ($Out) { [System.IO.File]::WriteAllText($Out, $json, (New-Object System.Text.UTF8Encoding $false)) }
$json
