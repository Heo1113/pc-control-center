<#
  IRON FLUX PRO V0 — read-only survey (approved 2026-12-08). Windows PowerShell 5.1 or PowerShell 7.

  What it does
    - Lists HID interfaces whose device path contains vid_2022&pid_0522 (Antec FLUX PRO) and, for those only, opens the
      interface with access 0 (no read, no write: CreateFile dwDesiredAccess = 0) to ask Windows for HidD_GetAttributes,
      HidP_GetCaps and the Input/Output/Feature button and value caps (report IDs, usage pages). Nothing is sent.
    - Lists iUnity / Antec processes, services, Run entries and the installed-program entry (read only).
    - Records WireView2 (process id, start time, path) and the COM port PnP state (COM3, VID_0483&PID_5740) before and after,
      and compares them. The COM port itself is never opened; HWiNFO is not started.
  What it never does
    - No HID write, no SetFeature/SetOutputReport, no GetFeature/GetInputReport (those talk to the device).
    - No process stop, no service change, no driver install, no registry write, no COM port access.
  Output: a new folder under %TEMP% with v0.json and SHA256SUMS.txt. The user name in paths is replaced by %USERPROFILE%.
#>
[CmdletBinding()]
param([string]$OutRoot = $env:TEMP)
$ErrorActionPreference = 'Stop'

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$out = Join-Path $OutRoot "iron-flux-v0-$stamp"
New-Item -ItemType Directory -Path $out | Out-Null
$home_ = [Environment]::GetFolderPath('UserProfile')
function Clean([object]$s) { if ($null -eq $s) { return $null }; ([string]$s).Replace($home_, '%USERPROFILE%') }

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class IronFluxV0
{
    [StructLayout(LayoutKind.Sequential)] struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid g; public int Flags; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential)] public struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID; public ushort ProductID; public ushort VersionNumber; }
    [StructLayout(LayoutKind.Sequential)] public struct HIDP_CAPS
    {
        public ushort Usage; public ushort UsagePage; public ushort InputReportByteLength; public ushort OutputReportByteLength; public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes; public ushort NumberInputButtonCaps; public ushort NumberInputValueCaps; public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps; public ushort NumberOutputValueCaps; public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps; public ushort NumberFeatureValueCaps; public ushort NumberFeatureDataIndices;
    }
    // HIDP_BUTTON_CAPS and HIDP_VALUE_CAPS are both 72 bytes; the fields read here have the same offsets in both.
    // UsagePage @0 (USHORT), ReportID @2 (UCHAR), IsAlias @3, BitField @4, LinkCollection @6, LinkUsage @8, LinkUsagePage @10,
    // IsRange @12, IsStringRange @13, IsDesignatorRange @14, IsAbsolute @15; VALUE_CAPS: ReportSize @18 (USHORT), ReportCount @20;
    // Range.UsageMin / NotRange.Usage @56.
    const int CapsSize = 72;

    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr p);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr p, ref HIDP_CAPS c);
    [DllImport("hid.dll")] static extern int HidP_GetButtonCaps(int type, IntPtr caps, ref ushort len, IntPtr p);
    [DllImport("hid.dll")] static extern int HidP_GetValueCaps(int type, IntPtr caps, ref ushort len, IntPtr p);
    [DllImport("hid.dll", CharSet = CharSet.Unicode)] static extern bool HidD_GetProductString(SafeFileHandle h, byte[] b, int len);
    [DllImport("hid.dll", CharSet = CharSet.Unicode)] static extern bool HidD_GetManufacturerString(SafeFileHandle h, byte[] b, int len);
    [DllImport("setupapi.dll", SetLastError = true)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr w, int f);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, int i, ref SP_DEVICE_INTERFACE_DATA x);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr s, ref SP_DEVICE_INTERFACE_DATA x, IntPtr d, int size, out int req, IntPtr di);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern SafeFileHandle CreateFile(string n, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr t);

    public static List<string> FluxPaths()
    {
        var list = new List<string>();
        Guid g; HidD_GetHidGuid(out g);
        IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12); // PRESENT | DEVICEINTERFACE
        try
        {
            for (int i = 0; ; i++)
            {
                var d = new SP_DEVICE_INTERFACE_DATA(); d.cbSize = Marshal.SizeOf(d);
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d)) break;
                int req; SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out req, IntPtr.Zero);
                IntPtr buf = Marshal.AllocHGlobal(req);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(set, ref d, buf, req, out req, IntPtr.Zero))
                    {
                        string path = Marshal.PtrToStringUni(new IntPtr(buf.ToInt64() + 4));
                        // only the FLUX PRO: every other HID device (and every COM port) is left alone
                        if (path != null && path.ToLowerInvariant().Contains("vid_2022&pid_0522")) list.Add(path);
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return list;
    }

    static string Str(SafeFileHandle h, bool product)
    {
        var b = new byte[256];
        bool ok = product ? HidD_GetProductString(h, b, b.Length) : HidD_GetManufacturerString(h, b, b.Length);
        if (!ok) return null;
        var s = System.Text.Encoding.Unicode.GetString(b); int z = s.IndexOf('\0'); return z >= 0 ? s.Substring(0, z) : s;
    }

    static List<Dictionary<string, object>> Caps(IntPtr p, int type, ushort count, bool value)
    {
        var list = new List<Dictionary<string, object>>();
        if (count == 0) return list;
        IntPtr buf = Marshal.AllocHGlobal(CapsSize * count);
        try
        {
            ushort n = count;
            int st = value ? HidP_GetValueCaps(type, buf, ref n, p) : HidP_GetButtonCaps(type, buf, ref n, p);
            for (int i = 0; i < n; i++)
            {
                IntPtr c = new IntPtr(buf.ToInt64() + i * CapsSize);
                var o = new Dictionary<string, object>();
                o["usagePage"] = "0x" + ((ushort)Marshal.ReadInt16(c, 0)).ToString("X4");
                o["reportId"] = Marshal.ReadByte(c, 2);
                o["linkUsage"] = "0x" + ((ushort)Marshal.ReadInt16(c, 8)).ToString("X4");
                o["linkUsagePage"] = "0x" + ((ushort)Marshal.ReadInt16(c, 10)).ToString("X4");
                o["isRange"] = Marshal.ReadByte(c, 12) != 0;
                o["usageOrMin"] = "0x" + ((ushort)Marshal.ReadInt16(c, 56)).ToString("X4");
                if (value) { o["reportSizeBits"] = (ushort)Marshal.ReadInt16(c, 18); o["reportCount"] = (ushort)Marshal.ReadInt16(c, 20); }
                o["status"] = "0x" + st.ToString("X8");
                list.Add(o);
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return list;
    }

    /// <summary>Opens the interface with access 0 (attributes and caps only; the device is not read or written).</summary>
    public static Dictionary<string, object> Describe(string path)
    {
        var r = new Dictionary<string, object>();
        r["path"] = path;
        using (var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) // access 0, FILE_SHARE_READ|WRITE, OPEN_EXISTING
        {
            if (h.IsInvalid) { r["openError"] = Marshal.GetLastWin32Error(); return r; }
            var a = new HIDD_ATTRIBUTES(); a.Size = Marshal.SizeOf(a);
            if (HidD_GetAttributes(h, ref a)) { r["vid"] = "0x" + a.VendorID.ToString("X4"); r["pid"] = "0x" + a.ProductID.ToString("X4"); r["version"] = "0x" + a.VersionNumber.ToString("X4"); }
            r["product"] = Str(h, true);
            r["manufacturer"] = Str(h, false);
            IntPtr p;
            if (!HidD_GetPreparsedData(h, out p)) { r["preparsedError"] = Marshal.GetLastWin32Error(); return r; }
            try
            {
                var c = new HIDP_CAPS(); c.Reserved = new ushort[17];
                r["capsStatus"] = "0x" + HidP_GetCaps(p, ref c).ToString("X8");
                r["usagePage"] = "0x" + c.UsagePage.ToString("X4"); r["usage"] = "0x" + c.Usage.ToString("X4");
                r["inputReportByteLength"] = c.InputReportByteLength; r["outputReportByteLength"] = c.OutputReportByteLength; r["featureReportByteLength"] = c.FeatureReportByteLength;
                r["linkCollectionNodes"] = c.NumberLinkCollectionNodes;
                r["counts"] = new Dictionary<string, object> {
                    {"inputButton", c.NumberInputButtonCaps}, {"inputValue", c.NumberInputValueCaps},
                    {"outputButton", c.NumberOutputButtonCaps}, {"outputValue", c.NumberOutputValueCaps},
                    {"featureButton", c.NumberFeatureButtonCaps}, {"featureValue", c.NumberFeatureValueCaps} };
                r["inputButtonCaps"] = Caps(p, 0, c.NumberInputButtonCaps, false);   r["inputValueCaps"] = Caps(p, 0, c.NumberInputValueCaps, true);
                r["outputButtonCaps"] = Caps(p, 1, c.NumberOutputButtonCaps, false); r["outputValueCaps"] = Caps(p, 1, c.NumberOutputValueCaps, true);
                r["featureButtonCaps"] = Caps(p, 2, c.NumberFeatureButtonCaps, false); r["featureValueCaps"] = Caps(p, 2, c.NumberFeatureValueCaps, true);
            }
            finally { HidD_FreePreparsedData(p); }
        }
        return r;
    }
}
'@

function Snapshot([string]$label) {
    $ww = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -like 'WireView*' } | ForEach-Object {
        $p = $_; $st = $null; $path = $null
        try { $st = $p.StartTime.ToString('o') } catch { $st = 'access denied' }
        try { $path = Clean $p.Path } catch { $path = 'access denied' }
        [ordered]@{ name = $p.ProcessName; pid = $p.Id; startTime = $st; path = $path; responding = $p.Responding }
    })
    $com = @(Get-CimInstance Win32_PnPEntity -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '\(COM\d+\)' -or $_.PNPDeviceID -like 'USB\VID_0483&PID_5740*' } | ForEach-Object {
        [ordered]@{ name = $_.Name; pnpDeviceId = $_.PNPDeviceID; status = $_.Status; configManagerErrorCode = $_.ConfigManagerErrorCode; present = $_.Present; service = $_.Service }
    })
    $hw = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -like 'HWiNFO*' } | ForEach-Object { [ordered]@{ name = $_.ProcessName; pid = $_.Id } })
    [ordered]@{ label = $label; at = (Get-Date).ToString('o'); wireView = $ww; comPorts = $com; hwinfo = $hw }
}

$before = Snapshot 'before'

# ---- FLUX PRO: PnP view (no handle) ----
$pnp = @(Get-CimInstance Win32_PnPEntity -ErrorAction SilentlyContinue | Where-Object { $_.PNPDeviceID -match 'VID_2022&PID_0522' } | ForEach-Object {
    [ordered]@{ name = $_.Name; pnpDeviceId = $_.PNPDeviceID; class = $_.PNPClass; service = $_.Service; status = $_.Status; manufacturer = $_.Manufacturer; hardwareIds = @($_.HardwareID) }
})

# ---- FLUX PRO: HID interfaces, access 0 ----
$hid = @()
$hidError = $null
try { $hid = @([IronFluxV0]::FluxPaths() | ForEach-Object { [IronFluxV0]::Describe($_) }) } catch { $hidError = $_.Exception.Message }

# ---- iUnity / Antec (read only) ----
$procs = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -match 'unity|antec' } | ForEach-Object {
    $p = $_; $path = $null; $st = $null; $ver = $null; $company = $null
    try { $path = Clean $p.Path; $ver = $p.MainModule.FileVersionInfo.FileVersion; $company = $p.MainModule.FileVersionInfo.CompanyName } catch { $path = if ($path) { $path } else { 'access denied' } }
    try { $st = $p.StartTime.ToString('o') } catch { $st = 'access denied' }
    [ordered]@{ name = $p.ProcessName; pid = $p.Id; sessionId = $p.SessionId; startTime = $st; path = $path; fileVersion = $ver; company = $company }
})
$svcs = @(Get-CimInstance Win32_Service -ErrorAction SilentlyContinue | Where-Object { $_.Name -match 'unity|antec' -or $_.DisplayName -match 'unity|antec' -or $_.PathName -match 'unity|antec' } | ForEach-Object {
    [ordered]@{ name = $_.Name; displayName = $_.DisplayName; state = $_.State; startMode = $_.StartMode; delayedAutoStart = $_.DelayedAutoStart; processId = $_.ProcessId; account = $_.StartName; pathName = Clean $_.PathName }
})
$run = @()
foreach ($k in 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run', 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run', 'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run') {
    if (Test-Path $k) {
        $item = Get-ItemProperty $k
        foreach ($prop in $item.PSObject.Properties) {
            if ($prop.Name -notlike 'PS*' -and ("$($prop.Name) $($prop.Value)" -match 'unity|antec')) { $run += [ordered]@{ key = $k; name = $prop.Name; value = Clean $prop.Value } }
        }
    }
}
$tasks = @()
try { $tasks = @(Get-ScheduledTask -ErrorAction Stop | Where-Object { "$($_.TaskName) $($_.TaskPath) $(($_.Actions | ForEach-Object { $_.Execute }) -join ' ')" -match 'unity|antec' } | ForEach-Object {
    [ordered]@{ name = $_.TaskName; path = $_.TaskPath; state = [string]$_.State; execute = Clean (($_.Actions | ForEach-Object { $_.Execute }) -join '; ') } }) } catch { $tasks = @([ordered]@{ error = $_.Exception.Message }) }
$installed = @()
foreach ($k in 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*') {
    Get-ItemProperty $k -ErrorAction SilentlyContinue | Where-Object { "$($_.PSObject.Properties['DisplayName'].Value) $($_.PSObject.Properties['Publisher'].Value)" -match 'unity|antec' } | ForEach-Object {
        $installed += [ordered]@{ displayName = $_.DisplayName; version = $_.PSObject.Properties['DisplayVersion'].Value; publisher = $_.PSObject.Properties['Publisher'].Value; installLocation = Clean $_.PSObject.Properties['InstallLocation'].Value }
    }
}

# ---- IRON packet vs the device (computed, nothing sent) ----
$pkt = [byte[]](0x55, 0xAA, 0x01, 0x01, 0x06, 1, 2, 3, 4, 5, 6, 0)
$sum = 0; for ($i = 0; $i -lt 11; $i++) { $sum += $pkt[$i] }; $pkt[11] = [byte]($sum -band 0xFF)
$fit = @($hid | Where-Object { $_.ContainsKey('outputReportByteLength') } | ForEach-Object {
    [ordered]@{ path = $_['path']; outputReportByteLength = $_['outputReportByteLength']; ironBytesWithReportId = 13;
        fits = ([int]$_['outputReportByteLength'] -ge 13); padBytes = [int]$_['outputReportByteLength'] - 13 }
})

$after = Snapshot 'after'
$same = (($before.wireView | ConvertTo-Json -Depth 5 -Compress) -eq ($after.wireView | ConvertTo-Json -Depth 5 -Compress)) -and
        (($before.comPorts | ConvertTo-Json -Depth 5 -Compress) -eq ($after.comPorts | ConvertTo-Json -Depth 5 -Compress)) -and
        (($before.hwinfo | ConvertTo-Json -Depth 5 -Compress) -eq ($after.hwinfo | ConvertTo-Json -Depth 5 -Compress))

$report = [ordered]@{
    schema = 'iron-flux-v0/1'
    machine = [ordered]@{ os = [Environment]::OSVersion.VersionString; ps = $PSVersionTable.PSVersion.ToString(); elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) }
    flux = [ordered]@{ pnp = $pnp; hidInterfaces = $hid; hidError = $hidError; ironPacketSample = (($pkt | ForEach-Object { $_.ToString('X2') }) -join ' '); packetFit = $fit }
    iunity = [ordered]@{ processes = $procs; services = $svcs; runEntries = $run; scheduledTasks = $tasks; installed = $installed }
    before = $before; after = $after; wireViewComHwinfoUnchanged = $same
    note = 'read only: no HID write/feature/input report, no process or service change, no COM port opened, HWiNFO not started'
}
$json = $report | ConvertTo-Json -Depth 8
[IO.File]::WriteAllText((Join-Path $out 'v0.json'), $json, (New-Object Text.UTF8Encoding($false)))
Copy-Item -LiteralPath $PSCommandPath -Destination (Join-Path $out 'Invoke-IronFluxV0.ps1')
Get-ChildItem -LiteralPath $out -File | Where-Object { $_.Name -ne 'SHA256SUMS.txt' } | ForEach-Object { "$((Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash.ToLower())  $($_.Name)" } |
    Set-Content -LiteralPath (Join-Path $out 'SHA256SUMS.txt') -Encoding ascii
"V0 done: $out"
"FLUX HID interfaces: $(@($hid).Count) · iUnity processes: $(@($procs).Count) · services: $(@($svcs).Count) · WireView/COM/HWiNFO unchanged: $same"
