using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Iron.Stage2.Windows;

/// <summary>
/// Whether a USB device with a given VID/PID is present, from the Plug and Play list (SetupAPI, read only). No device is
/// opened, no handle to it is held and nothing is sent: this only tells the window whether the FLUX PRO and the WireView are
/// plugged in, so it never claims "USB not found" for a device Windows lists (IRON-05).
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class UsbPresence
{
    public const string FluxPro = "VID_2022&PID_0522";

    /// <summary>The WireView Pro II enumerates as an STM32 virtual COM port (other STM32 devices can share this ID).</summary>
    public const string WireViewVcp = "VID_0483&PID_5740";

    private const uint DigcfPresent = 0x2;
    private const uint DigcfAllClasses = 0x4;

    /// <summary>The instance IDs of present USB devices (USB\VID_xxxx&amp;PID_xxxx\...), or null when the list cannot be read.</summary>
    public static unsafe IReadOnlyList<string>? PresentUsbIds()
    {
        var set = SetupDiGetClassDevsW(IntPtr.Zero, "USB", IntPtr.Zero, DigcfPresent | DigcfAllClasses);
        if (set == IntPtr.Zero || set == new IntPtr(-1))
        {
            return null;
        }

        try
        {
            var ids = new List<string>();
            var info = new SpDevinfoData { CbSize = (uint)Marshal.SizeOf<SpDevinfoData>() };
            const int size = 512;
            var buffer = stackalloc char[size];
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref info); i++)
            {
                if (SetupDiGetDeviceInstanceIdW(set, ref info, buffer, size, out var needed) && needed > 0)
                {
                    ids.Add(new string(buffer, 0, Math.Min(size, Math.Max(0, needed - 1))));
                }
            }

            return ids;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    public static bool? Has(IReadOnlyList<string>? ids, string vidPid) =>
        ids is null ? null : ids.Any(id => id.Contains(vidPid, StringComparison.OrdinalIgnoreCase));

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevinfoData
    {
        public uint CbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [LibraryImport("setupapi.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string enumerator, IntPtr parent, uint flags);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SpDevinfoData info);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SpDevinfoData info, char* id, int size, out int needed);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiDestroyDeviceInfoList(IntPtr set);
}
