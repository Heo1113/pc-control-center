<#
  IRON FLUX PRO V1 - display read test. Windows PowerShell 5.1 or PowerShell 7. ASCII only.

  STATUS: written and statically checked on 2026-12-09. Running it with -Send on the PC needs a separate approval.

  THE VALUES SENT ARE DISPLAY TEST VALUES. THEY ARE NOT MEASURED TEMPERATURES.

  Modes
    (no switch)  Self-test only. Builds and checks every packet, prints the expected bytes, and exits.
                 It does not touch any device, process, service or registry key. (Add-Type may write its own
                 temporary compile files under %TEMP%.)
    -Send        Self-test, then the read test below. Refuses to run elevated.

  What -Send does
    0. Exit codes: 0 completed, 2 refused before any write, 3 stopped after a write started, 4 self-test failed.
    1. Records WireView2 (pid, start time, path), COM ports (COM3, VID_0483&PID_5740), HWiNFO and iUnity state.
    2. Refuses to send if iUnity runs: processes iunity, iUnityService, AntecHardwareMonitorWindowsService,
       service "Antec iUnity Service" / display name iUnity (or any service whose name, display name or path holds
       iUnity) in any state but Stopped.
    3. Lists HID interfaces with vid_2022&pid_0522 in the path, opens each with access 0 (caps only), and sends only
       when exactly one matches all of: VID 0x2022, PID 0x0522, usage page 0xFF00, usage 0x0001, output report 65 bytes,
       one output value cap with report ID 0 (the V0 measurement of 2026-12-09).
    4. Opens that one interface for write and sends 4 steps x 10 output reports, one per second:
         12.3 / 45.6, 99.9 / 0.0, EE (missing) / 45.6, 00.0 / 45.6   (CPU / GPU, display test values)
       Each report is 65 bytes: 0x00 (no report ID) + 12-byte packet + 52 zero bytes.
       Before every write, in this order: WireView2 pid, iUnity, then the time limits. Before every step: COM ports.
       Every write has a 1 s limit. The first failed, timed-out or short write stops the test; nothing more is sent.
    5. Closes the handle (also on error and Ctrl+C), then waits 60 s so the display can be observed with no sender.
       On Ctrl+C the handle is still closed (finally), but the script stops: observe the display by the clock instead.
    6. Records the same state again, compares it, and writes v1.json + SHA256SUMS.txt to %TEMP%\iron-flux-v1-<time>.
       Device instance ids and serial numbers are replaced by <instance>; the user name by %USERPROFILE%.

  What it never does
    No feature or input report, no ReadFile, no device reset or disable, no driver install, no process stop,
    no service change, no registry write, no COM port access, no HWiNFO start, no reboot. No retry after a failure.
#>
[CmdletBinding()]
param(
    [switch]$Send,
    [string]$OutRoot = $env:TEMP
)
$ErrorActionPreference = 'Stop'

# ---- fixed limits ----
$script:WritesPerStep  = 10
$script:IntervalMs     = 1000
$script:WriteTimeoutMs = 1000   # one write
$script:SendLimitSec   = 60     # first write to last write (40 writes need about 40 s)
$script:TotalLimitSec  = 180    # script start to any write; no write is started after this
$script:ObserveSec     = 60     # after the handle is closed
$script:IUnityProcessNames = @('iunity', 'iUnityService', 'AntecHardwareMonitorWindowsService')
$script:IUnityServiceName  = 'Antec iUnity Service'   # V0: Win32_Service.Name
$script:IUnityServiceDisplay = 'iUnity'                # V0: Win32_Service.DisplayName
$script:Disclaimer = 'DISPLAY TEST VALUES ONLY. THESE ARE NOT MEASURED TEMPERATURES.'

# ---- fixed plan: tenths of a degree, $null = missing (EE EE EE); expect = the 12-byte packet ----
$script:Plan = @(
    [ordered]@{ step = 1; label = 'basic';     cpu = 123;   gpu = 456; expect = '55 AA 01 01 06 01 02 03 04 05 06 1C' },
    [ordered]@{ step = 2; label = 'bounds';    cpu = 999;   gpu = 0;   expect = '55 AA 01 01 06 09 09 09 00 00 00 22' },
    [ordered]@{ step = 3; label = 'missingEE'; cpu = $null; gpu = 456; expect = '55 AA 01 01 06 EE EE EE 04 05 06 E0' },
    [ordered]@{ step = 4; label = 'zero';      cpu = 0;     gpu = 456; expect = '55 AA 01 01 06 00 00 00 04 05 06 16' }
)

if (-not (('IronFluxV1Packet' -as [type]) -and ('IronFluxV1Hid' -as [type]) -and ('IronFluxV1Writer' -as [type]))) {
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

public static class IronFluxV1Packet
{
    public const int PacketLength = 12;
    public const int ReportLength = 65; // V0: report ID byte (0) + 64 data bytes
    public const byte Missing = 0xEE;
    static readonly byte[] Header = { 0x55, 0xAA, 0x01, 0x01, 0x06 };

    /// <summary>Tenths of a degree (0..999) to tens, ones, tenths. Null is the missing value EE EE EE.</summary>
    public static byte[] Digits(int? tenths)
    {
        if (!tenths.HasValue) return new byte[] { Missing, Missing, Missing };
        int t = tenths.Value;
        if (t < 0 || t > 999) throw new ArgumentOutOfRangeException("tenths", "display test value must be 0.0..99.9");
        return new byte[] { (byte)(t / 100), (byte)(t / 10 % 10), (byte)(t % 10) };
    }

    public static byte[] Build(int? cpuTenths, int? gpuTenths)
    {
        var p = new byte[PacketLength];
        Array.Copy(Header, p, Header.Length);
        Array.Copy(Digits(cpuTenths), 0, p, 5, 3);
        Array.Copy(Digits(gpuTenths), 0, p, 8, 3);
        int sum = 0;
        for (int i = 0; i < PacketLength - 1; i++) sum += p[i];
        p[PacketLength - 1] = (byte)(sum & 0xFF);
        return p;
    }

    /// <summary>65-byte output report: 0x00 (no report ID) + packet + zero padding.</summary>
    public static byte[] Report(byte[] packet)
    {
        if (packet == null || packet.Length != PacketLength) throw new ArgumentException("packet must be 12 bytes");
        var r = new byte[ReportLength];
        Array.Copy(packet, 0, r, 1, PacketLength);
        return r;
    }

    public static bool ValidReport(byte[] r)
    {
        if (r == null || r.Length != ReportLength || r[0] != 0) return false;
        for (int i = 0; i < Header.Length; i++) if (r[1 + i] != Header[i]) return false;
        if (!ValidDigits(r, 6) || !ValidDigits(r, 9)) return false;
        int sum = 0;
        for (int i = 1; i <= 11; i++) sum += r[i];
        if (r[12] != (byte)(sum & 0xFF)) return false;
        for (int i = 1 + PacketLength; i < ReportLength; i++) if (r[i] != 0) return false;
        return true;
    }

    static bool ValidDigits(byte[] r, int o)
    {
        if (r[o] == Missing && r[o + 1] == Missing && r[o + 2] == Missing) return true;
        for (int i = 0; i < 3; i++) if (r[o + i] > 9) return false;
        return true;
    }

    public static string Hex(byte[] b, int offset, int count)
    {
        var parts = new string[count];
        for (int i = 0; i < count; i++) parts[i] = b[offset + i].ToString("X2");
        return string.Join(" ", parts);
    }
}

public static class IronFluxV1Hid
{
    [StructLayout(LayoutKind.Sequential)] struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid g; public int Flags; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential)] struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID; public ushort ProductID; public ushort VersionNumber; }
    [StructLayout(LayoutKind.Sequential)] struct HIDP_CAPS
    {
        public ushort Usage; public ushort UsagePage; public ushort InputReportByteLength; public ushort OutputReportByteLength; public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes; public ushort NumberInputButtonCaps; public ushort NumberInputValueCaps; public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps; public ushort NumberOutputValueCaps; public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps; public ushort NumberFeatureValueCaps; public ushort NumberFeatureDataIndices;
    }
    const int CapsSize = 72; // HIDP_VALUE_CAPS; ReportID at offset 2
    const int HIDP_STATUS_SUCCESS = 0x00110000;

    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);
    [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_FreePreparsedData(IntPtr p);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr p, ref HIDP_CAPS c);
    [DllImport("hid.dll")] static extern int HidP_GetValueCaps(int type, IntPtr caps, ref ushort len, IntPtr p);
    [DllImport("setupapi.dll", SetLastError = true)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr w, int f);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, int i, ref SP_DEVICE_INTERFACE_DATA x);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr s, ref SP_DEVICE_INTERFACE_DATA x, IntPtr d, int size, out int req, IntPtr di);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern SafeFileHandle CreateFile(string n, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr t);

    static List<string> Paths()
    {
        var list = new List<string>();
        Guid g; HidD_GetHidGuid(out g);
        IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12); // PRESENT | DEVICEINTERFACE
        if (set == new IntPtr(-1)) return list;
        try
        {
            for (int i = 0; ; i++)
            {
                var d = new SP_DEVICE_INTERFACE_DATA(); d.cbSize = Marshal.SizeOf(d);
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d)) break;
                int req; SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out req, IntPtr.Zero);
                if (req <= 0) continue;
                IntPtr buf = Marshal.AllocHGlobal(req);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(set, ref d, buf, req, out req, IntPtr.Zero))
                    {
                        string path = Marshal.PtrToStringUni(new IntPtr(buf.ToInt64() + 4));
                        if (path != null && path.ToLowerInvariant().Contains("vid_2022&pid_0522")) list.Add(path);
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return list;
    }

    /// <summary>Every FLUX PRO HID interface, opened with access 0 (caps only; nothing is read or written).</summary>
    public static List<Dictionary<string, object>> Find()
    {
        var all = new List<Dictionary<string, object>>();
        foreach (var path in Paths())
        {
            var r = new Dictionary<string, object>();
            r["path"] = path; r["match"] = false;
            using (var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) { r["openError"] = Marshal.GetLastWin32Error(); all.Add(r); continue; }
                var a = new HIDD_ATTRIBUTES(); a.Size = Marshal.SizeOf(a);
                bool attr = HidD_GetAttributes(h, ref a);
                IntPtr p;
                if (!HidD_GetPreparsedData(h, out p)) { r["preparsedError"] = Marshal.GetLastWin32Error(); all.Add(r); continue; }
                try
                {
                    var c = new HIDP_CAPS(); c.Reserved = new ushort[17];
                    int capsStatus = HidP_GetCaps(p, ref c);
                    int valueStatus = 0;
                    var ids = new List<int>();
                    if (capsStatus == HIDP_STATUS_SUCCESS && c.NumberOutputValueCaps > 0)
                    {
                        int size = CapsSize * c.NumberOutputValueCaps;
                        IntPtr buf = Marshal.AllocHGlobal(size);
                        try
                        {
                            Marshal.Copy(new byte[size], 0, buf, size);
                            ushort n = c.NumberOutputValueCaps;
                            valueStatus = HidP_GetValueCaps(1, buf, ref n, p);
                            if (valueStatus == HIDP_STATUS_SUCCESS)
                                for (int i = 0; i < n && i < c.NumberOutputValueCaps; i++) ids.Add(Marshal.ReadByte(new IntPtr(buf.ToInt64() + i * CapsSize), 2));
                        }
                        finally { Marshal.FreeHGlobal(buf); }
                    }
                    r["capsStatus"] = "0x" + capsStatus.ToString("X8");
                    r["valueCapsStatus"] = "0x" + valueStatus.ToString("X8");
                    r["vid"] = attr ? "0x" + a.VendorID.ToString("X4") : null;
                    r["pid"] = attr ? "0x" + a.ProductID.ToString("X4") : null;
                    r["usagePage"] = "0x" + c.UsagePage.ToString("X4");
                    r["usage"] = "0x" + c.Usage.ToString("X4");
                    r["inputReportByteLength"] = (int)c.InputReportByteLength;
                    r["outputReportByteLength"] = (int)c.OutputReportByteLength;
                    r["featureReportByteLength"] = (int)c.FeatureReportByteLength;
                    r["outputReportIds"] = ids.ToArray();
                    r["match"] = capsStatus == HIDP_STATUS_SUCCESS && valueStatus == HIDP_STATUS_SUCCESS && attr && a.VendorID == 0x2022 && a.ProductID == 0x0522 && c.UsagePage == 0xFF00 && c.Usage == 0x0001
                                 && c.OutputReportByteLength == IronFluxV1Packet.ReportLength && ids.Count == 1 && ids[0] == 0;
                }
                finally { HidD_FreePreparsedData(p); }
            }
            all.Add(r);
        }
        return all;
    }
}

public sealed class IronFluxV1WriteResult
{
    public bool Ok; public int Bytes; public int Error; public string Kind; public double Ms;
}

/// <summary>One write handle to the matched interface. Overlapped writes with a time limit; the first failure ends all writing.</summary>
public sealed class IronFluxV1Writer : IDisposable
{
    const uint GENERIC_WRITE = 0x40000000, OPEN_EXISTING = 3, FILE_FLAG_OVERLAPPED = 0x40000000;
    const int ERROR_IO_PENDING = 997, ERROR_TIMEOUT = 1460;
    const uint WAIT_OBJECT_0 = 0, WAIT_TIMEOUT = 0x102;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern SafeFileHandle CreateFile(string n, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr t);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteFile(SafeFileHandle h, IntPtr buf, int len, IntPtr written, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetOverlappedResult(SafeFileHandle h, IntPtr ov, out int n, bool wait);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CancelIoEx(SafeFileHandle h, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateEvent(IntPtr sa, bool manual, bool initial, string name);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ResetEvent(IntPtr e);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
    [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);
    [StructLayout(LayoutKind.Sequential)] struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID; public ushort ProductID; public ushort VersionNumber; }

    SafeFileHandle _h; IntPtr _buf, _ov, _evt;
    bool _faulted, _ioStuck, _disposed; int _attempts;

    public bool Faulted { get { return _faulted; } }
    public bool IoStuck { get { return _ioStuck; } }
    public bool Disposed { get { return _disposed; } }
    public int Attempts { get { return _attempts; } }

    public IronFluxV1Writer(string path)
    {
        _h = CreateFile(path, GENERIC_WRITE, 3, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (_h.IsInvalid) { int e = Marshal.GetLastWin32Error(); _h.Dispose(); _disposed = true; throw new Win32Exception(e, "open for write failed"); }
        try
        {
            _buf = Marshal.AllocHGlobal(IronFluxV1Packet.ReportLength);
            _ov = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
            _evt = CreateEvent(IntPtr.Zero, true, false, null);
            if (_evt == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateEvent failed");
            var a = new HIDD_ATTRIBUTES(); a.Size = Marshal.SizeOf(a);
            if (!HidD_GetAttributes(_h, ref a) || a.VendorID != 0x2022 || a.ProductID != 0x0522)
                throw new InvalidOperationException("write handle is not VID 0x2022 / PID 0x0522; nothing written");
        }
        catch { Dispose(); throw; }
    }

    public IronFluxV1WriteResult Write(byte[] report, int timeoutMs)
    {
        if (_disposed) throw new ObjectDisposedException("IronFluxV1Writer");
        if (_faulted) throw new InvalidOperationException("an earlier write failed; no further writes");
        if (!IronFluxV1Packet.ValidReport(report)) throw new ArgumentException("report failed validation; nothing written");
        if (timeoutMs < 1 || timeoutMs > 5000) throw new ArgumentOutOfRangeException("timeoutMs");
        var r = new IronFluxV1WriteResult();
        var sw = Stopwatch.StartNew();
        Marshal.Copy(report, 0, _buf, report.Length);
        var ov = new NativeOverlapped(); ov.EventHandle = _evt;
        Marshal.StructureToPtr(ov, _ov, false);
        ResetEvent(_evt);
        _attempts++;
        if (!WriteFile(_h, _buf, report.Length, IntPtr.Zero, _ov))
        {
            int e = Marshal.GetLastWin32Error();
            if (e != ERROR_IO_PENDING) return Fail(r, sw, "write error", e, 0);
            uint w = WaitForSingleObject(_evt, (uint)timeoutMs);
            if (w != WAIT_OBJECT_0)
            {
                // Timeout or wait failure: cancel, confirm, and log what really happened. It counts as a failure either way.
                string why = w == WAIT_TIMEOUT ? "timeout" : "wait error " + Marshal.GetLastWin32Error();
                CancelIoEx(_h, _ov);
                if (WaitForSingleObject(_evt, 1000) != WAIT_OBJECT_0) { _ioStuck = true; return Fail(r, sw, why + ", cancel not confirmed", ERROR_TIMEOUT, 0); }
                int done;
                if (GetOverlappedResult(_h, _ov, out done, false)) return Fail(r, sw, why + ", completed late (" + done + " bytes)", ERROR_TIMEOUT, done);
                return Fail(r, sw, why + ", cancelled", Marshal.GetLastWin32Error(), 0);
            }
        }
        int n;
        if (!GetOverlappedResult(_h, _ov, out n, false)) return Fail(r, sw, "write error", Marshal.GetLastWin32Error(), n);
        if (n != report.Length) return Fail(r, sw, "short write", 0, n);
        r.Ok = true; r.Bytes = n; r.Kind = "ok"; r.Ms = sw.Elapsed.TotalMilliseconds;
        return r;
    }

    IronFluxV1WriteResult Fail(IronFluxV1WriteResult r, Stopwatch sw, string kind, int error, int bytes)
    {
        _faulted = true;
        r.Ok = false; r.Kind = kind; r.Error = error; r.Bytes = bytes; r.Ms = sw.Elapsed.TotalMilliseconds;
        return r;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_h != null && !_h.IsInvalid && !_h.IsClosed) { CancelIoEx(_h, IntPtr.Zero); _h.Dispose(); }
        // If a cancel was not confirmed the driver may still use the buffer: leave it to process exit.
        if (_ioStuck) return;
        if (_buf != IntPtr.Zero) { Marshal.FreeHGlobal(_buf); _buf = IntPtr.Zero; }
        if (_ov != IntPtr.Zero) { Marshal.FreeHGlobal(_ov); _ov = IntPtr.Zero; }
        if (_evt != IntPtr.Zero) { CloseHandle(_evt); _evt = IntPtr.Zero; }
    }
}
'@
}

$script:Home_ = [Environment]::GetFolderPath('UserProfile')
function Clean([object]$s) {
    if ($null -eq $s) { return $null }
    if (-not $script:Home_) { return [string]$s }
    [regex]::Replace([string]$s, [regex]::Escape($script:Home_), '%USERPROFILE%', [Text.RegularExpressions.RegexOptions]::IgnoreCase)
}

# Device instance ids and serial numbers never reach the report.
function Hide-Instance([object]$id) {
    if ($null -eq $id) { return $null }
    $s = [string]$id
    if ($s -match '^\\\\\?\\hid#') { $p = $s.Split('#'); if ($p.Count -ge 3) { $p[2] = '<instance>' }; return ($p -join '#') }
    $parts = $s.Split('\')
    if ($parts.Count -lt 2) { return $s }
    # keep the bus and VID/PID only; serials, instance ids and FTDI-style suffixes are removed
    $vid = [regex]::Match($parts[1], 'VID_[0-9A-Fa-f]{4}').Value
    $pidv = [regex]::Match($parts[1], 'PID_[0-9A-Fa-f]{4}').Value
    $mid = '<redacted>'
    if ($vid -and $pidv) { $mid = "$vid&$pidv" }
    "$($parts[0])\$mid\<instance>"
}

function Format-Tenths([object]$t) {
    if ($null -eq $t) { return 'EE (missing)' }
    [string]::Format([Globalization.CultureInfo]::InvariantCulture, '{0:0.0}', ([int]$t) / 10.0)
}

function Invoke-SelfTest {
    $checks = New-Object System.Collections.ArrayList
    $add = { param($name, $ok, $detail) [void]$checks.Add([ordered]@{ name = $name; ok = [bool]$ok; detail = $detail }) }
    foreach ($v in @(@(123, '01 02 03'), @(456, '04 05 06'), @(999, '09 09 09'), @(0, '00 00 00'))) {
        $d = [IronFluxV1Packet]::Hex([IronFluxV1Packet]::Digits([int]$v[0]), 0, 3)
        & $add "digits $(Format-Tenths $v[0])" ($d -eq $v[1]) $d
    }
    $d = [IronFluxV1Packet]::Hex([IronFluxV1Packet]::Digits($null), 0, 3)
    & $add 'digits missing' ($d -eq 'EE EE EE') $d
    foreach ($bad in @(-1, 1000)) {
        $threw = $false; try { [void][IronFluxV1Packet]::Digits([int]$bad) } catch { $threw = $true }
        & $add "digits $bad rejected" $threw ''
    }
    foreach ($s in $script:Plan) {
        $p = [IronFluxV1Packet]::Build($s.cpu, $s.gpu)
        $hex = [IronFluxV1Packet]::Hex($p, 0, $p.Length)
        $sum = 0; for ($i = 0; $i -lt 11; $i++) { $sum += $p[$i] }
        $digitsOk = $true
        foreach ($o in 5, 8) {
            $g = @($p[$o], $p[$o + 1], $p[$o + 2])
            $missing = ($g[0] -eq 0xEE -and $g[1] -eq 0xEE -and $g[2] -eq 0xEE)
            if (-not $missing -and (@($g | Where-Object { $_ -gt 9 }).Count -gt 0)) { $digitsOk = $false }
        }
        $r = [IronFluxV1Packet]::Report($p)
        $pad = @($r[13..64] | Where-Object { $_ -ne 0 }).Count
        $same = ([IronFluxV1Packet]::Hex($r, 1, 12) -eq $hex)
        & $add "step $($s.step) packet" ($hex -eq $s.expect) $hex
        & $add "step $($s.step) length 12" ($p.Length -eq 12) $p.Length
        & $add "step $($s.step) checksum" ((($sum -band 0xFF) -eq $p[11])) ('{0:X2}' -f ($sum -band 0xFF))
        & $add "step $($s.step) digits" $digitsOk ''
        & $add "step $($s.step) report 65 = 00 + packet + 52 zero" (($r.Length -eq 65) -and ($r[0] -eq 0) -and $same -and ($pad -eq 0)) "length $($r.Length), padding non-zero $pad"
        & $add "step $($s.step) report valid" ([IronFluxV1Packet]::ValidReport($r)) ''
    }
    $threw = $false; try { [void][IronFluxV1Packet]::Report((New-Object byte[] 11)) } catch { $threw = $true }
    & $add 'report from 11-byte packet rejected' $threw ''
    & $add 'report of 64 bytes invalid' (-not [IronFluxV1Packet]::ValidReport((New-Object byte[] 64))) ''
    & $add 'report of 66 bytes invalid' (-not [IronFluxV1Packet]::ValidReport((New-Object byte[] 66))) ''
    $bad = [IronFluxV1Packet]::Report([IronFluxV1Packet]::Build(123, 456)); $bad[12] = [byte](($bad[12] + 1) % 256)
    & $add 'report with wrong checksum invalid' (-not [IronFluxV1Packet]::ValidReport($bad)) ''
    $bad = [IronFluxV1Packet]::Report([IronFluxV1Packet]::Build(123, 456)); $bad[64] = 1
    & $add 'report with non-zero padding invalid' (-not [IronFluxV1Packet]::ValidReport($bad)) ''
    $writes = $script:Plan.Count * $script:WritesPerStep
    & $add 'plan fits the send limit' (($writes * $script:IntervalMs / 1000) -lt $script:SendLimitSec) "$writes writes"
    [ordered]@{ passed = (@($checks | Where-Object { -not $_.ok }).Count -eq 0); checks = $checks }
}

function Get-IUnityConflict([switch]$Full) {
    $found = @()
    foreach ($n in $script:IUnityProcessNames) {
        foreach ($p in [Diagnostics.Process]::GetProcessesByName($n)) { $found += "process $($p.ProcessName) pid $($p.Id)" }
    }
    foreach ($svc in @(Get-Service -Name $script:IUnityServiceName -ErrorAction SilentlyContinue) + @(Get-Service -DisplayName $script:IUnityServiceDisplay -ErrorAction SilentlyContinue)) {
        if ($svc -and [string]$svc.Status -ne 'Stopped') { $found += "service $($svc.Name) $($svc.Status)" }
    }
    if ($Full) {
        foreach ($s in @(Get-CimInstance Win32_Service -Filter "Name LIKE '%iUnity%' OR DisplayName LIKE '%iUnity%' OR PathName LIKE '%iUnity%'" -ErrorAction SilentlyContinue)) {
            if ($s.State -ne 'Stopped') { $found += "service $($s.Name) $($s.State)" }
        }
    }
    if ($found.Count -gt 0) { return ($found -join '; ') }
    $null
}

function Get-ComPorts {
    @(Get-CimInstance Win32_PnPEntity -Filter "Name LIKE '%(COM%' OR PNPDeviceID LIKE '%VID_0483&PID_5740%'" -ErrorAction SilentlyContinue | ForEach-Object {
        [ordered]@{ name = $_.Name; pnpDeviceId = $_.PNPDeviceID; status = $_.Status; configManagerErrorCode = $_.ConfigManagerErrorCode; present = $_.Present; service = $_.Service }
    } | Sort-Object { $_.pnpDeviceId })
}

function Get-Snapshot([string]$label) {
    $ww = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -like 'WireView*' } | ForEach-Object {
        $st = $null; $path = $null
        try { $st = $_.StartTime.ToString('o') } catch { $st = 'access denied' }
        try { $path = Clean $_.Path } catch { $path = 'access denied' }
        [ordered]@{ name = $_.ProcessName; pid = $_.Id; startTime = $st; path = $path }
    } | Sort-Object { $_.pid })
    $hw = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -like 'HWiNFO*' } | ForEach-Object { [ordered]@{ name = $_.ProcessName; pid = $_.Id } } | Sort-Object { $_.pid })
    $iu = [ordered]@{
        processes = @(foreach ($n in $script:IUnityProcessNames) { foreach ($p in [Diagnostics.Process]::GetProcessesByName($n)) { [ordered]@{ name = $p.ProcessName; pid = $p.Id } } })
        services  = @(Get-CimInstance Win32_Service -Filter "Name LIKE '%iUnity%' OR DisplayName LIKE '%iUnity%' OR PathName LIKE '%iUnity%'" -ErrorAction SilentlyContinue | ForEach-Object { [ordered]@{ name = $_.Name; state = $_.State; startMode = $_.StartMode } })
    }
    [ordered]@{ label = $label; at = (Get-Date).ToString('o'); wireView = $ww; comPorts = @(Get-ComPorts); hwinfo = $hw; iunity = $iu }
}

function ConvertTo-Key([object]$o) { if ($null -eq $o) { return 'null' }; ($o | ConvertTo-Json -Depth 6 -Compress) }

function Hide-Snapshot($s) {
    [ordered]@{
        label = $s.label; at = $s.at; wireView = $s.wireView; hwinfo = $s.hwinfo; iunity = $s.iunity
        comPorts = @($s.comPorts | ForEach-Object { [ordered]@{ name = $_.name; pnpDeviceId = (Hide-Instance $_.pnpDeviceId); status = $_.status; configManagerErrorCode = $_.configManagerErrorCode; present = $_.present; service = $_.service } })
    }
}

# Exactly one interface must match; otherwise nothing is sent.
function Select-FluxTarget($candidates) {
    $all = @($candidates)
    $hits = @($all | Where-Object { $_['match'] })
    if ($hits.Count -ne 1) { return [ordered]@{ path = $null; reason = "matching interfaces: $($hits.Count) of $($all.Count); exactly 1 required" } }
    [ordered]@{ path = $hits[0]['path']; reason = $null }
}

<#
  The send loop. Writer: Write(byte[], int) -> result with Ok, Bytes, Error, Kind, Ms. Hooks (scriptblocks):
  Now (seconds since start), Sleep (ms), Conflict (reason or $null), WriteGuard (reason or $null),
  StepGuard (reason or $null), Stamp (time text).
#>
function Invoke-SendSteps($Writer, $Plan, $Hooks) {
    $log = New-Object System.Collections.ArrayList
    $stop = $null; $firstAt = $null; $timeline = New-Object System.Collections.ArrayList
    foreach ($s in $Plan) {
        $packet = [IronFluxV1Packet]::Build($s.cpu, $s.gpu)
        $report = [IronFluxV1Packet]::Report($packet)
        if ([IronFluxV1Packet]::Hex($report, 1, 12) -ne $s.expect -or -not [IronFluxV1Packet]::ValidReport($report)) { $stop = "step $($s.step): packet differs from the checked one"; break }
        $g = & $Hooks.StepGuard
        if ($g) { $stop = "before step $($s.step): $g"; break }
        $line = "$(& $Hooks.Stamp)  step $($s.step) start: CPU $(Format-Tenths $s.cpu) / GPU $(Format-Tenths $s.gpu)  (test values, not temperatures)"
        [void]$timeline.Add($line); Write-Host $line
        for ($i = 1; $i -le $script:WritesPerStep; $i++) {
            $w = & $Hooks.WriteGuard
            if ($w) { $stop = $w; break }
            $c = & $Hooks.Conflict
            if ($c) { $stop = "iUnity before write: $c"; break }
            $raw = & $Hooks.Now
            if ($null -eq $raw -or -not ($raw -is [ValueType]) -or [double]$raw -lt 0) { $stop = 'clock unavailable'; break }
            $slot = [double]$raw
            if ($slot -gt $script:TotalLimitSec) { $stop = "total time limit $($script:TotalLimitSec) s"; break }
            if ($null -ne $firstAt -and ($slot - $firstAt) -gt $script:SendLimitSec) { $stop = "send time limit $($script:SendLimitSec) s"; break }
            if ($null -eq $firstAt) { $firstAt = $slot }
            $r = $Writer.Write($report, $script:WriteTimeoutMs)
            [void]$log.Add([ordered]@{ step = $s.step; n = $i; at = (& $Hooks.Stamp); ok = [bool]$r.Ok; bytes = [int]$r.Bytes; error = [int]$r.Error; kind = [string]$r.Kind; ms = [math]::Round([double]$r.Ms, 2) })
            if (-not $r.Ok -or [int]$r.Bytes -ne [IronFluxV1Packet]::ReportLength) { $stop = "write failed: $($r.Kind), error $($r.Error), bytes $($r.Bytes)"; break }
            $wait = $script:IntervalMs - (([double](& $Hooks.Now)) - $slot) * 1000
            if ($wait -gt 0 -and -not ($s -eq $Plan[-1] -and $i -eq $script:WritesPerStep)) { & $Hooks.Sleep ([int]$wait) }
        }
        if ($stop) { break }
    }
    if ($stop) { $line = "$(& $Hooks.Stamp)  STOPPED: $stop"; [void]$timeline.Add($line); Write-Host $line }
    [ordered]@{ completed = ($null -eq $stop); stopReason = $stop; writes = $log; timeline = $timeline }
}

# Opens the writer, runs the steps, and always disposes the writer (normal end, stop, exception, Ctrl+C).
function Invoke-SendPhase($OpenWriter, $Plan, $Hooks) {
    $writer = $null
    $result = [ordered]@{ completed = $false; stopReason = $null; writes = @(); timeline = @(); handle = [ordered]@{ opened = $false; disposed = $false; ioStuck = $false; attempts = 0 } }
    try {
        try { $writer = & $OpenWriter } catch { $result.stopReason = "open for write failed: $($_.Exception.Message)"; return $result }
        $result.handle.opened = $true
        $steps = Invoke-SendSteps -Writer $writer -Plan $Plan -Hooks $Hooks
        $result.completed = $steps.completed; $result.stopReason = $steps.stopReason; $result.writes = $steps.writes; $result.timeline = $steps.timeline
    }
    catch { $result.stopReason = "error: $($_.Exception.Message)" }
    finally {
        if ($null -ne $writer) {
            $writer.Dispose()
            $result.handle.disposed = [bool]$writer.Disposed; $result.handle.ioStuck = [bool]$writer.IoStuck; $result.handle.attempts = [int]$writer.Attempts
        }
    }
    $result
}

function Write-Report($out, $report) {
    $json = $report | ConvertTo-Json -Depth 10
    [IO.File]::WriteAllText((Join-Path $out 'v1.json'), $json, (New-Object Text.UTF8Encoding($false)))
    Copy-Item -LiteralPath $PSCommandPath -Destination (Join-Path $out 'Invoke-IronFluxV1.ps1')
    Get-ChildItem -LiteralPath $out -File | Where-Object { $_.Name -ne 'SHA256SUMS.txt' } | ForEach-Object { "$((Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash.ToLower())  $($_.Name)" } |
        Set-Content -LiteralPath (Join-Path $out 'SHA256SUMS.txt') -Encoding ascii
}

function Invoke-Main {
    $script:Clock = [Diagnostics.Stopwatch]::StartNew()
    Write-Host $script:Disclaimer
    $self = Invoke-SelfTest
    foreach ($s in $script:Plan) { Write-Host ("step {0}  CPU {1,-13} GPU {2,-13} packet {3}" -f $s.step, (Format-Tenths $s.cpu), (Format-Tenths $s.gpu), $s.expect) }
    foreach ($c in $self.checks) { if (-not $c.ok) { Write-Host "SELF-TEST FAIL: $($c.name) $($c.detail)" } }
    Write-Host "self-test: $(@($self.checks).Count) checks, passed = $($self.passed)"
    if (-not $Send) { Write-Host 'Self-test only: no device, process or service was touched.'; if ($self.passed) { return 0 }; return 4 }

    if (-not $self.passed) { Write-Host 'Self-test failed: nothing sent.'; return 4 }
    if ([Environment]::OSVersion.Platform -ne 'Win32NT') { Write-Host 'Windows only: nothing sent.'; return 2 }
    $elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if ($elevated) { Write-Host 'Elevated session: run as a normal user. Nothing sent.'; return 2 }

    $out = Join-Path $OutRoot ("iron-flux-v1-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Path $out | Out-Null
    $report = [ordered]@{
        schema = 'iron-flux-v1/1'; disclaimer = $script:Disclaimer
        machine = [ordered]@{ os = [Environment]::OSVersion.VersionString; ps = $PSVersionTable.PSVersion.ToString(); elevated = $elevated }
        limits = [ordered]@{ writesPerStep = $script:WritesPerStep; intervalMs = $script:IntervalMs; writeTimeoutMs = $script:WriteTimeoutMs; sendLimitSec = $script:SendLimitSec; totalLimitSec = $script:TotalLimitSec; observeSec = $script:ObserveSec }
        selfTest = $self
        plan = @($script:Plan | ForEach-Object { [ordered]@{ step = $_.step; label = $_.label; cpu = (Format-Tenths $_.cpu); gpu = (Format-Tenths $_.gpu); packet = $_.expect; reportBytes = 65; userObservation = $null } })
        start = $null; send = $null; observation = $null; before = $null; after = $null; unchanged = $null; result = 'incomplete'
    }
    $exit = 3
    try {
        $before = Get-Snapshot 'before'
        $report.before = Hide-Snapshot $before
        $conflict = Get-IUnityConflict -Full
        $candidates = @()
        $target = [ordered]@{ path = $null; reason = $null }
        if ($conflict) { $target.reason = "iUnity at start: $conflict" }
        else { $candidates = @([IronFluxV1Hid]::Find()); $target = Select-FluxTarget $candidates }
        $report.start = [ordered]@{
            iUnityConflict = $conflict; target = (Hide-Instance $target.path); refused = $target.reason
            candidates = @($candidates | ForEach-Object { $c = $_; $o = [ordered]@{}; foreach ($k in $c.Keys) { $o[$k] = $c[$k] }; $o['path'] = Hide-Instance $c['path']; $o })
        }
        if (-not $target.path) { Write-Host "Nothing sent: $($target.reason)"; $report.result = 'refused'; return 2 }

        $wwKey = ConvertTo-Key @($before.wireView | ForEach-Object { [ordered]@{ pid = $_.pid; startTime = $_.startTime } })
        $comKey = ConvertTo-Key @($before.comPorts)
        $path = $target.path
        $hooks = @{
            Now        = { $script:Clock.Elapsed.TotalSeconds }
            Sleep      = { param($ms) Start-Sleep -Milliseconds $ms }
            Stamp      = { (Get-Date).ToString('HH:mm:ss.fff') }
            Conflict   = { Get-IUnityConflict }
            WriteGuard = {
                $now = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -like 'WireView*' } | Sort-Object Id | ForEach-Object {
                    $st = $null; try { $st = $_.StartTime.ToString('o') } catch { $st = 'access denied' }; [ordered]@{ pid = $_.Id; startTime = $st } })
                if ((ConvertTo-Key $now) -ne $wwKey) { 'WireView2 process changed' } else { $null }
            }
            StepGuard  = { if ((ConvertTo-Key @(Get-ComPorts)) -ne $comKey) { 'COM port state changed' } else { $null } }
        }
        $send = Invoke-SendPhase -OpenWriter { New-Object IronFluxV1Writer -ArgumentList $path } -Plan $script:Plan -Hooks $hooks
        $report.send = $send

        if (@($send.writes).Count -gt 0 -or [int]$send.handle.attempts -gt 0) {   # also after an exception that lost the write log
            $obs = [ordered]@{ startedAt = (Get-Date).ToString('o'); seconds = $script:ObserveSec; handleClosedBefore = [bool]$send.handle.disposed; note = 'no sender; record what the display shows' }
            Write-Host "$((Get-Date).ToString('HH:mm:ss'))  sending stopped, handle closed. Observe the display for $($script:ObserveSec) s."
            for ($t = 10; $t -le $script:ObserveSec; $t += 10) { Start-Sleep -Seconds 10; Write-Host "$((Get-Date).ToString('HH:mm:ss'))  observe: +$t s" }
            $obs.endedAt = (Get-Date).ToString('o')
            $report.observation = $obs
        }

        $after = Get-Snapshot 'after'
        $report.after = Hide-Snapshot $after
        $report.unchanged = [ordered]@{
            wireView = ((ConvertTo-Key $before.wireView) -eq (ConvertTo-Key $after.wireView))
            comPorts = ((ConvertTo-Key $before.comPorts) -eq (ConvertTo-Key $after.comPorts))
            hwinfo   = ((ConvertTo-Key $before.hwinfo) -eq (ConvertTo-Key $after.hwinfo))
            iunity   = ((ConvertTo-Key $before.iunity) -eq (ConvertTo-Key $after.iunity))
        }
        $report.result = if ($send.completed) { 'completed' } else { 'stopped' }
        if ($send.completed) { $exit = 0 }
        Write-Host "result: $($report.result); writes: $(@($send.writes).Count); unchanged: wireView $($report.unchanged.wireView), COM $($report.unchanged.comPorts), HWiNFO $($report.unchanged.hwinfo), iUnity $($report.unchanged.iunity)"
        return $exit
    }
    finally {
        Write-Report $out $report
        Write-Host "report: $out"
    }
}

if ($MyInvocation.InvocationName -ne '.') { exit (Invoke-Main) }
