using IronPoc;

namespace Iron.Stage2.HwInfo;

/// <summary>
/// The Windows physical disk list for the HWiNFO drive mapping, read once and reused: the HWiNFO client asks for it on every
/// read (about once a second), but the list is read again only when the drive groups HWiNFO reports have changed (a drive
/// plugged in or removed) or the last read failed — and then at most once every <see cref="MinReload"/>. No drive group in
/// the response: nothing is read at all.
/// </summary>
public sealed class DiskInventoryCache(Func<DiskInventory> load, TimeProvider? time = null)
{
    public static readonly TimeSpan MinReload = TimeSpan.FromSeconds(60);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private DiskInventory? _inv;
    private string? _groups;
    private long _loadedAt;
    private int _loads;

    /// <summary>How many times the list has been read (diagnostics: a steady number means it is not read per HWiNFO read).</summary>
    public int Loads => Volatile.Read(ref _loads);

    /// <summary>The list last read (null before the first read).</summary>
    public DiskInventory? Last => Volatile.Read(ref _inv);

    /// <summary>The list for a read whose drive groups are <paramref name="driveGroups"/> (null when there are none).</summary>
    public DiskInventory? For(IEnumerable<string> driveGroups)
    {
        var key = string.Join("\n", driveGroups.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal));
        if (key.Length == 0)
        {
            return null;
        }

        var inv = _inv;
        var due = inv is null || ((key != _groups || inv.Error is not null) && _time.GetElapsedTime(_loadedAt) >= MinReload);
        if (due)
        {
            DiskInventory next;
            try
            {
                next = load();
            }
            catch (Exception e)
            {
                next = new DiskInventory([], e.GetType().Name + ": " + e.Message);
            }

            _groups = key;
            _loadedAt = _time.GetTimestamp();
            Interlocked.Increment(ref _loads);
            Volatile.Write(ref _inv, next);
            inv = next;
        }

        return inv;
    }
}
