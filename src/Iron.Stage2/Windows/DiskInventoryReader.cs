using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using IronPoc;
using Microsoft.Win32.SafeHandles;

namespace Iron.Stage2.Windows;

/// <summary>
/// The Windows physical disk list the HWiNFO drive mapping needs to tell an NVMe drive from a SATA one (HWiNFO's REST names a
/// drive group "S.M.A.R.T.: &lt;model&gt; [C:]" and says nothing about the bus): for each disk its number, model, Plug and Play
/// name, serial number, STORAGE_BUS_TYPE and drive letters.
/// <para>
/// Read only and without administrator rights: every disk and volume is opened with no access rights (query only) and asked
/// only the standard storage queries (device number, device descriptor, volume extents); nothing is read from or written to a
/// medium. It takes milliseconds and is cached by <see cref="HwInfo.DiskInventoryCache"/>, never repeated per HWiNFO read.
/// </para>
/// Never throws: a failure, or a disk that could not be asked its number or bus, comes back as <see cref="DiskInventory.Error"/>
/// (the mapping then counts no drive as NVMe).
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class DiskInventoryReader
{
    private static readonly Guid DiskInterface = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b"); // GUID_DEVINTERFACE_DISK
    private const uint DigcfPresent = 0x2;
    private const uint DigcfDeviceInterface = 0x10;
    private const uint SpdrpFriendlyName = 0x0C;
    private const uint FileShareReadWrite = 0x1 | 0x2;
    private const uint OpenExisting = 3;
    private const uint IoctlStorageGetDeviceNumber = 0x002D1080;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;

    public static DiskInventory Read()
    {
        try
        {
            var letters = LettersByDisk();
            var disks = new List<DiskInfo>();
            var interfaces = DiskInterfaces();
            var missed = 0;
            foreach (var (path, friendly) in interfaces)
            {
                using var h = CreateFileW(path, 0, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                if (h.IsInvalid)
                {
                    missed++;
                    continue;
                }

                var number = DeviceNumber(h);
                var (product, serial, bus) = Descriptor(h);
                if (number is null || bus is null)
                {
                    missed++;
                    continue;
                }

                disks.Add(new DiskInfo(number, product, friendly, serial, bus, letters.TryGetValue(number.Value, out var l) ? l : []));
            }

            // an incomplete list could make the one disk left of a model look unique: then no drive counts as NVMe
            return missed > 0
                ? new DiskInventory([], $"디스크 목록 불완전: 디스크 장치 {interfaces.Count}개 중 {missed}개를 질의하지 못함")
                : new DiskInventory(disks.OrderBy(d => d.Number ?? int.MaxValue).ToList());
        }
        catch (Exception e)
        {
            return new DiskInventory([], e.GetType().Name + ": " + e.Message);
        }
    }

    private sealed record CachedNvmeDevice(string Path, int? DiskNumber, string? Model);
    private sealed record CachedNvmeDiscovery(List<CachedNvmeDevice> Devices, string? Note, long DiscoveredAt);

    private static readonly TimeSpan NvmeDiscoveryTtl = TimeSpan.FromSeconds(60);
    private static readonly Lock NvmeCacheLock = new();
    private static CachedNvmeDiscovery? _nvmeCache;

    /// <summary>Invalidates cached NVMe disk paths (called on WM_DEVICECHANGE or resume from sleep).</summary>
    public static void InvalidateNvmeCache()
    {
        lock (NvmeCacheLock)
        {
            _nvmeCache = null;
        }
    }

    /// <summary>
    /// Every NVMe disk's composite temperature from Windows' storage driver (IOCTL_STORAGE_QUERY_PROPERTY with
    /// StorageDeviceTemperatureProperty, see <see cref="StorageTemperature"/>). Same handles as <see cref="Read"/>: each disk is
    /// opened with no access rights and only queried (no administrator rights, nothing read from or written to a medium, no
    /// SMART pass-through). Disks whose bus is not NVMe (17) are not asked. Never throws.
    /// [A] Whether the driver answers this query on a handle without access rights is not verified on the user's PC.
    /// </summary>
    public static NvmeTemperatureReading ReadNvmeTemperatures()
    {
        try
        {
            CachedNvmeDiscovery? cached;
            lock (NvmeCacheLock)
            {
                cached = _nvmeCache is { } c && System.Diagnostics.Stopwatch.GetElapsedTime(c.DiscoveredAt) < NvmeDiscoveryTtl ? c : null;
            }

            if (cached is not null)
            {
                var fastDisks = new List<NvmeDiskTemperature>(cached.Devices.Count);
                var reopened = true;
                for (var i = 0; i < cached.Devices.Count; i++)
                {
                    var dev = cached.Devices[i];
                    using var h = CreateFileW(dev.Path, 0, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                    if (h.IsInvalid)
                    {
                        reopened = false;
                        break;
                    }

                    var (c, reason, count) = Temperature(h);
                    fastDisks.Add(new NvmeDiskTemperature(dev.DiskNumber, dev.Model, c, reason, count));
                }

                if (reopened)
                {
                    return new NvmeTemperatureReading(fastDisks, Note: cached.Note);
                }

                InvalidateNvmeCache();
            }

            var discovered = new List<CachedNvmeDevice>();
            var disks = new List<NvmeDiskTemperature>();
            var interfaces = DiskInterfaces();
            var missed = 0;
            foreach (var (path, friendly) in interfaces)
            {
                using var h = CreateFileW(path, 0, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                if (h.IsInvalid)
                {
                    missed++;
                    continue;
                }

                var (product, _, bus) = Descriptor(h); // the serial number is not kept
                if (bus is null)
                {
                    missed++;
                    continue;
                }

                if (bus != StorageTemperature.BusTypeNvme)
                {
                    continue;
                }

                var diskNumber = DeviceNumber(h);
                var model = product ?? friendly;
                var (c, reason, count) = Temperature(h);
                discovered.Add(new CachedNvmeDevice(path, diskNumber, model));
                disks.Add(new NvmeDiskTemperature(diskNumber, model, c, reason, count));
            }

            // a disk that could not be asked its bus may be an NVMe drive: the highest value may then be missing one drive
            var note = missed > 0 ? $"디스크 장치 {interfaces.Count}개 중 {missed}개는 질의하지 못함(NVMe 여부 모름)" : null;
            discovered.Sort(static (a, b) => (a.DiskNumber ?? int.MaxValue).CompareTo(b.DiskNumber ?? int.MaxValue));
            disks.Sort(static (a, b) => (a.DiskNumber ?? int.MaxValue).CompareTo(b.DiskNumber ?? int.MaxValue));
            if (missed == 0)
            {
                lock (NvmeCacheLock)
                {
                    _nvmeCache = new CachedNvmeDiscovery(discovered, note, System.Diagnostics.Stopwatch.GetTimestamp());
                }
            }

            return new NvmeTemperatureReading(disks, Note: note);
        }
        catch (Exception e)
        {
            return new NvmeTemperatureReading([], e.GetType().Name + ": " + e.Message);
        }
    }

    private static unsafe (double? C, string? Reason, int Count) Temperature(SafeFileHandle h)
    {
        var query = stackalloc uint[3]; // STORAGE_PROPERTY_QUERY: StorageDeviceTemperatureProperty, PropertyStandardQuery
        query[0] = StorageTemperature.StorageDeviceTemperatureProperty;
        query[1] = 0;
        query[2] = 0;
        const int size = 512; // header 24 + up to 30 sensor entries (NVMe has at most 9: composite + 8)
        var buf = stackalloc byte[size];
        if (!DeviceIoControl(h, IoctlStorageQueryProperty, query, 12, buf, size, out var got, IntPtr.Zero))
        {
            return (null, StorageTemperature.Win32Reason(Marshal.GetLastWin32Error()), 0);
        }

        return StorageTemperature.Parse(new ReadOnlySpan<byte>(buf, (int)Math.Min(got, (uint)size)));
    }

    /// <summary>Drive letters (fixed and removable volumes) by the disk numbers their extents are on (a spanned volume lists every disk).</summary>
    private static unsafe Dictionary<int, List<string>> LettersByDisk()
    {
        var map = new Dictionary<int, List<string>>();
        var mask = GetLogicalDrives();
        var buf = stackalloc byte[1024];
        for (var i = 0; i < 26; i++)
        {
            if ((mask & (1u << i)) == 0)
            {
                continue;
            }

            var letter = ((char)('A' + i)).ToString();
            var type = GetDriveTypeW(letter + @":\");
            if (type is not (2 or 3)) // DRIVE_REMOVABLE, DRIVE_FIXED (not network, CD, RAM disk)
            {
                continue;
            }

            using var h = CreateFileW(@"\\.\" + letter + ":", 0, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (h.IsInvalid || !DeviceIoControl(h, IoctlVolumeGetVolumeDiskExtents, null, 0, buf, 1024, out var got, IntPtr.Zero) || got < 8)
            {
                continue;
            }

            var count = Math.Min(*(uint*)buf, (got - 8) / 24); // VOLUME_DISK_EXTENTS: count, padding, DISK_EXTENT[24 bytes]
            for (var k = 0; k < count; k++)
            {
                var disk = (int)*(uint*)(buf + 8 + (k * 24));
                if (!map.TryGetValue(disk, out var list))
                {
                    map[disk] = list = [];
                }

                if (!list.Contains(letter))
                {
                    list.Add(letter);
                }
            }
        }

        return map;
    }

    private static unsafe int? DeviceNumber(SafeFileHandle h)
    {
        var sdn = stackalloc uint[3]; // STORAGE_DEVICE_NUMBER: DeviceType, DeviceNumber, PartitionNumber
        return DeviceIoControl(h, IoctlStorageGetDeviceNumber, null, 0, sdn, 12, out var got, IntPtr.Zero) && got >= 8 ? (int)sdn[1] : null;
    }

    /// <summary>STORAGE_DEVICE_DESCRIPTOR: product id (vendor dropped when it is only "ATA"/"NVMe"), serial number, bus type.</summary>
    private static unsafe (string? Product, string? Serial, int? Bus) Descriptor(SafeFileHandle h)
    {
        var query = stackalloc uint[3]; // STORAGE_PROPERTY_QUERY: StorageDeviceProperty, PropertyStandardQuery
        query[0] = 0;
        query[1] = 0;
        query[2] = 0;
        const int size = 1024;
        var buf = stackalloc byte[size];
        if (!DeviceIoControl(h, IoctlStorageQueryProperty, query, 12, buf, size, out var got, IntPtr.Zero) || got < 32)
        {
            return (null, null, null);
        }

        var vendor = At(buf, got, 12);
        var product = At(buf, got, 16);
        var serial = At(buf, got, 24);
        var bus = *(int*)(buf + 28);
        var model = vendor is null || vendor.Equals("ATA", StringComparison.OrdinalIgnoreCase) || vendor.Equals("NVMe", StringComparison.OrdinalIgnoreCase)
            ? product
            : product is null ? vendor : vendor + " " + product;
        return (model, serial, bus);
    }

    /// <summary>The NUL-terminated ASCII string at the offset stored in a descriptor field (null when absent or empty).</summary>
    private static unsafe string? At(byte* buf, uint got, int offsetField)
    {
        var off = *(uint*)(buf + offsetField);
        if (off == 0 || off >= got)
        {
            return null;
        }

        var end = off;
        while (end < got && buf[end] != 0)
        {
            end++;
        }

        var s = Encoding.ASCII.GetString(buf + off, (int)(end - off)).Trim();
        return s.Length == 0 ? null : s;
    }

    /// <summary>Device paths and Plug and Play names of the present disks.</summary>
    private static unsafe List<(string Path, string? Friendly)> DiskInterfaces()
    {
        var list = new List<(string, string?)>();
        var guid = DiskInterface;
        var set = SetupDiGetClassDevsW(ref guid, IntPtr.Zero, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == IntPtr.Zero || set == new IntPtr(-1))
        {
            throw new InvalidOperationException("디스크 장치 목록을 열 수 없습니다 (SetupAPI 오류 " + Marshal.GetLastWin32Error() + ")");
        }

        try
        {
            var iface = new SpDeviceInterfaceData { CbSize = (uint)sizeof(SpDeviceInterfaceData) };
            const int size = 2048;
            var detail = stackalloc byte[size];
            var name = stackalloc byte[512];
            for (uint i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref iface); i++)
            {
                var info = new SpDevinfoData { CbSize = (uint)sizeof(SpDevinfoData) };
                *(uint*)detail = IntPtr.Size == 8 ? 8u : 6u; // SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize
                if (!SetupDiGetDeviceInterfaceDetailW(set, ref iface, detail, size, out _, ref info))
                {
                    continue;
                }

                var path = new string((char*)(detail + 4));
                string? friendly = null;
                if (SetupDiGetDeviceRegistryPropertyW(set, ref info, SpdrpFriendlyName, out _, name, 510, out var needed) && needed >= 2)
                {
                    friendly = new string((char*)name, 0, (int)Math.Min(needed, 510u) / 2).TrimEnd('\0').Trim();
                }

                list.Add((path, string.IsNullOrEmpty(friendly) ? null : friendly));
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }

        return list;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public uint CbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevinfoData
    {
        public uint CbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [LibraryImport("setupapi.dll", SetLastError = true)]
    private static partial IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr parent, uint flags);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid guid, uint index, ref SpDeviceInterfaceData data);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref SpDeviceInterfaceData data, byte* detail, int size, out int needed, ref SpDevinfoData info);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref SpDevinfoData info, uint property, out uint regType, byte* buffer, uint size, out uint needed);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(SafeFileHandle h, uint code, void* input, uint inputSize, void* output, uint outputSize, out uint returned, IntPtr overlapped);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetLogicalDrives();

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetDriveTypeW(string root);
}
