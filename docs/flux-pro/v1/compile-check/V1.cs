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