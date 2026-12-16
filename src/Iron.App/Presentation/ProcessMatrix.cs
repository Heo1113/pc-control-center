using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Iron.App.Presentation;

public enum ProcessField { Dedicated, Shared, Name, Pid, Gpu, Load, Engine }

internal static class ProcessViewport
{
    public static bool IsMisaligned(double headerRight, double cellRight, double viewportRight)
        => Math.Abs(headerRight - cellRight) > 1 || cellRight > viewportRight + 1;

    public static bool IsPartial(double top, double bottom, double viewTop, double viewBottom)
    {
        const double rounding = .75;
        var visible = Math.Min(bottom, viewBottom) - Math.Max(top, viewTop);
        return visible > rounding && (top < viewTop - rounding || bottom > viewBottom + rounding);
    }
}

public readonly record struct ProcessSort(ProcessField Field, int Gpu = -1, bool Ascending = false);

/// <summary>Reused presentation values for one cell of the matrix or the selected process's inspector.</summary>
public sealed partial class ProcessAllocation : ObservableObject
{
    [ObservableProperty] public partial string Label { get; private set; } = "";
    [ObservableProperty] public partial string Dedicated { get; private set; } = "";
    [ObservableProperty] public partial string Shared { get; private set; } = "";
    [ObservableProperty] public partial string Load { get; private set; } = "";
    [ObservableProperty] public partial string Tip { get; private set; } = "";
    [ObservableProperty] public partial bool Primary { get; private set; }
    [ObservableProperty] public partial double? Fraction { get; private set; }
    public string? Device { get; private set; }

    internal void Update(AdapterUsage? usage, string label, int index, double? fraction, bool primary)
    {
        Device = index >= 0 ? usage?.Adapter : null;
        Label = label;
        Primary = primary;
        Fraction = fraction;
        Dedicated = usage is null ? Fmt.Missing : usage.DedicatedGb is >= 0 and < double.PositiveInfinity ? Fmt.Two(usage.DedicatedGb) : Fmt.Unknown;
        Shared = usage is null ? Fmt.Missing : usage.SharedGb is >= 0 and < double.PositiveInfinity ? Fmt.Two(usage.SharedGb) : Fmt.Unknown;
        Load = usage?.UtilizationPercent is >= 0 and <= 100 ? ProcessRowViewModel.Percent(usage.UtilizationPercent) : Fmt.Unknown;
        Tip = usage is null ? "이 장치의 할당 기록이 없습니다."
            : $"{usage.Adapter} · {usage.Engine} · {Load}\n전용 {Dedicated} GB · 공유 {Shared} GB"
              + (index < 0 ? $"\n{usage.Id} · NVML 장치 대응 미확인" : "")
              + "\nWDDM 공유량은 물리 RAM 점유와 다릅니다.";
    }
}

public sealed partial class ProcessRowViewModel
{
    [ObservableProperty] public partial ProcessAllocation[] Cells { get; internal set; } = [];
    [ObservableProperty] public partial ProcessAllocation[] Details { get; internal set; } = [];
    [ObservableProperty] public partial string DeviceIds { get; internal set; } = "";
    [ObservableProperty] public partial string Peak { get; internal set; } = "";
    [ObservableProperty] public partial string EngineDevice { get; internal set; } = "";
    [ObservableProperty] public partial string Accessibility { get; internal set; } = "";
}

/// <summary>WDDM projection over the current snapshot. Refiltering does not query any sensors.</summary>
public sealed partial class ProcessListViewModel
{
    private long _projectionVersion;
    private readonly Dictionary<string, string?> _prevIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _prevUnmapped = new(StringComparer.Ordinal);
    private bool _syncing;
    private bool _resettingFilter;
    private ((int Pid, long StartTicks) Instance, string Device, string AdapterId)? _jump;
    private readonly Dictionary<string, string?> _ids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _gpuIndices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProcessReading> _leaders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _unmapped = new(StringComparer.Ordinal);
    private readonly List<string> _unmappedScratch = [];
    private static readonly ProcessSort DefaultOrder = new(ProcessField.Dedicated);

    [ObservableProperty] public partial bool DetailOpen { get; set; } = true;
    [ObservableProperty] public partial string JumpMessage { get; private set; } = "";
    [ObservableProperty] public partial string ListMessage { get; private set; } = "";
    [ObservableProperty] public partial ProcessSort Sort { get; private set; } = DefaultOrder;
    [ObservableProperty] public partial int[] Columns { get; private set; } = [-1];

    // Names can bridge WDDM to NVML only if unique in both sets. Never split equal models by order.
    public bool CanMap(string gpuName) => _gpuIndices.GetValueOrDefault(gpuName, -1) >= 0
        && (!_ids.TryGetValue(gpuName, out var id) || id is not null);

    private int IndexOf(AdapterUsage usage) => !usage.IsSoftwareAdapter && CanMap(usage.Adapter)
        && _ids.GetValueOrDefault(usage.Adapter) == usage.Id ? _gpuIndices[usage.Adapter] : -1;

    private int IndexOf(string adapter, string id, bool isSoftware) => !isSoftware && CanMap(adapter)
        && _ids.GetValueOrDefault(adapter) == id ? _gpuIndices[adapter] : -1;

    private double? Ratio(int index, double? amount) => index >= 0 && index < _gpuVram.Count
        && _gpuVram[index] is > 0 and < double.PositiveInfinity and double capacity
        && amount is >= 0 and double value && value <= capacity ? value / capacity : null;

    private void RebuildMap()
    {
        _mapStale = false;
        _gpuIndices.Clear();
        _leaders.Clear();
        _ids.Clear();
        _unmapped.Clear();
        for (var i = 0; i < _gpuNames.Count; i++)
        {
            var name = _gpuNames[i];
            if (string.IsNullOrWhiteSpace(name) || !_gpuIndices.TryAdd(name, i))
            {
                _gpuIndices[name] = -1;
            }
        }

        void VisitUsage(ProcessReading p, string adapter, string id, double? dedicatedGb, bool isSoftware, AdapterUsage? explicitUsage)
        {
            if (isSoftware)
            {
                return;
            }

            if (_ids.TryGetValue(adapter, out var existingId) && existingId != id)
            {
                _ids[adapter] = null;
                _leaders.Remove(adapter);
            }
            else
            {
                _ids[adapter] = id;
            }

            if (!CanMap(adapter) || dedicatedGb is not (>= 0 and < double.PositiveInfinity))
            {
                return;
            }

            if (!_leaders.TryGetValue(adapter, out var last) || dedicatedGb > last.DedicatedGb
                || (dedicatedGb == last.DedicatedGb && p.Pid < last.Pid))
            {
                _leaders[adapter] = explicitUsage is null ? p : p.On(explicitUsage);
            }
        }

        for (var i = 0; i < _latest.Count; i++)
        {
            var p = _latest[i];
            VisitUsage(p, p.Adapter, p.ShownId, p.DedicatedGb, p.IsSoftwareAdapter, null);
            if (p.OtherAdapters is { Count: > 0 } others)
            {
                for (var j = 0; j < others.Count; j++)
                {
                    var u = others[j];
                    VisitUsage(p, u.Adapter, u.Id, u.DedicatedGb, u.IsSoftwareAdapter, u);
                }
            }
        }

        _unmappedScratch.Clear();
        for (var i = 0; i < _latest.Count; i++)
        {
            var p = _latest[i];
            if (!p.IsSoftwareAdapter && IndexOf(p.Adapter, p.ShownId, false) < 0)
            {
                _unmappedScratch.Add(p.ShownId);
            }

            if (p.OtherAdapters is { Count: > 0 } others)
            {
                for (var j = 0; j < others.Count; j++)
                {
                    var u = others[j];
                    if (!u.IsSoftwareAdapter && IndexOf(u.Adapter, u.Id, false) < 0)
                    {
                        _unmappedScratch.Add(u.Id);
                    }
                }
            }
        }

        if (_unmappedScratch.Count > 1)
        {
            _unmappedScratch.Sort(StringComparer.Ordinal);
        }

        for (var i = 0; i < _unmappedScratch.Count; i++)
        {
            _unmapped.TryAdd(_unmappedScratch[i], _unmapped.Count);
        }

        if (!DictEquals(_ids, _prevIds) || !DictEquals(_unmapped, _prevUnmapped))
        {
            _prevIds.Clear();
            foreach (var kv in _ids) _prevIds[kv.Key] = kv.Value;
            _prevUnmapped.Clear();
            foreach (var kv in _unmapped) _prevUnmapped[kv.Key] = kv.Value;
            _projectionVersion++;
        }
    }

    private static bool DictEquals<TVal>(Dictionary<string, TVal> a, Dictionary<string, TVal> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        var eq = EqualityComparer<TVal>.Default;
        foreach (var (k, v) in a)
        {
            if (!b.TryGetValue(k, out var bv) || !eq.Equals(v, bv))
            {
                return false;
            }
        }

        return true;
    }

    public ProcessReading? LeaderOn(string gpuName) => _leaders.GetValueOrDefault(gpuName);

    public AdapterUsage? SelectedOn(string gpuName)
    {
        if (Selected is not { } row || !CanMap(gpuName))
        {
            return null;
        }

        var targetId = _ids.GetValueOrDefault(gpuName);
        var r = row.Reading;
        if (!r.IsSoftwareAdapter && r.ShownId == targetId)
        {
            return r.Shown;
        }

        if (r.OtherAdapters is { Count: > 0 } others)
        {
            for (var i = 0; i < others.Count; i++)
            {
                var u = others[i];
                if (!u.IsSoftwareAdapter && u.Id == targetId)
                {
                    return u;
                }
            }
        }

        return null;
    }

    public bool RejectJump(string message)
    {
        _jump = null;
        DetailOpen = true;
        JumpMessage = message;
        Selected = null;
        return false;
    }

    public bool TryJump(string gpuName, (int Pid, long StartTicks)? instance)
    {
        _jump = null;
        if (!CanMap(gpuName) || (_gpuNames.Count > 1 && !ShowGpuFilters))
        {
            return RejectJump("GPU를 확인할 수 없습니다. 장치 목록을 확인하세요.");
        }

        if (instance is { } key && !_latest.Any(p => p.Instance == key
            && p.Usages.Any(u => IndexOf(u) == _gpuIndices[gpuName])))
        {
            return RejectJump($"PID {key.Pid}의 현재 GPU 할당을 확인할 수 없습니다.");
        }

        JumpMessage = "";
        Search = "";
        ResetSort();
        Filter = ShowGpuFilters ? gpuName : All;
        Refresh();
        if (instance is { } target)
        {
            var row = Rows.FirstOrDefault(r => r.Instance == target);
            if (row is null)
            {
                return RejectJump($"PID {target.Pid}의 현재 할당 기록이 없습니다.");
            }

            Selected = row;
            _jump = (target, gpuName, row.Reading.Usages.First(u => IndexOf(u) == _gpuIndices[gpuName]).Id);
        }

        DetailOpen = true;
        return true;
    }

    // A tray link targets the lifetime of a process on one LUID, not the row number or PID.
    // A subsequent counter update may arrive before the user sees the restored window.
    private void ValidateJump()
    {
        if (_jump is { } target && (!CanMap(target.Device)
            || !_latest.Any(p => p.Instance == target.Instance && p.Usages.Any(u =>
                !u.IsSoftwareAdapter && u.Adapter == target.Device && u.Id == target.AdapterId))))
        {
            RejectJump($"PID {target.Instance.Pid}의 GPU 할당을 확인할 수 없습니다. 다시 선택하세요.");
        }
    }

    // Keep WDDM-only devices in their own columns, outside the NVML index range.
    private const int WddmColumn = 4;
    private const int SoftwareColumn = 8;
    private string[] _columnIds = [];

    public static string ColumnLabel(int index) => index switch
    {
        SoftwareColumn => "SW",
        >= WddmColumn => $"W{index - WddmColumn}",
        _ => $"GPU {index}",
    };

    private bool InColumn(AdapterUsage usage, int column) => column switch
    {
        SoftwareColumn => usage.IsSoftwareAdapter,
        >= WddmColumn => !usage.IsSoftwareAdapter && _unmapped.TryGetValue(usage.Id, out var i) && i == column - WddmColumn,
        _ => IndexOf(usage) == column,
    };

    private void PrepareColumns()
    {
        string[] software;
        if (!ShowSoftwareAdapter)
        {
            software = [];
        }
        else
        {
            string? firstSw = null;
            string? secondSw = null;
            for (var i = 0; i < _latest.Count && secondSw is null; i++)
            {
                var p = _latest[i];
                if (p.IsSoftwareAdapter)
                {
                    var id = p.ShownId;
                    if (firstSw is null) firstSw = id;
                    else if (!string.Equals(firstSw, id, StringComparison.Ordinal)) secondSw = id;
                }

                if (p.OtherAdapters is { Count: > 0 } others)
                {
                    for (var j = 0; j < others.Count && secondSw is null; j++)
                    {
                        var u = others[j];
                        if (u.IsSoftwareAdapter)
                        {
                            var id = u.Id;
                            if (firstSw is null) firstSw = id;
                            else if (!string.Equals(firstSw, id, StringComparison.Ordinal)) secondSw = id;
                        }
                    }
                }
            }

            software = secondSw is not null ? [firstSw!, secondSw] : firstSw is not null ? [firstSw] : [];
        }

        var total = _gpuNames.Count + _unmapped.Count + software.Length;
        var compare = Filter == All && total is >= 2 and <= 4 && software.Length <= 1
            && (_gpuNames.Count == 1 || ShowGpuFilters) && _gpuNames.All(CanMap);
        int[] columns;
        if (!compare)
        {
            columns = [-1];
        }
        else
        {
            var len = _gpuNames.Count + _unmapped.Count + (software.Length == 1 ? 1 : 0);
            columns = new int[len];
            var k = 0;
            for (var i = 0; i < _gpuNames.Count; i++) columns[k++] = i;
            for (var i = 0; i < _unmapped.Count; i++) columns[k++] = WddmColumn + i;
            if (software.Length == 1) columns[k] = SoftwareColumn;
        }

        // Losing or replacing an adapter must not transfer a sort to an unrelated LUID.
        if (compare && (_unmapped.Count != 0 || software.Length != 0))
        {
            var ids = _unmapped.OrderBy(k => k.Value).Select(k => k.Key).Concat(software).ToArray();
            if (!_columnIds.AsSpan().SequenceEqual(ids) && Sort.Gpu >= WddmColumn) ResetSort();
            _columnIds = ids;
        }
        else _columnIds = [];
        if (!Columns.AsSpan().SequenceEqual(columns))
        {
            ResetSort();
            Columns = columns;
            _projectionVersion++;
        }
    }

    private void Project(ProcessRowViewModel row)
    {
        var reading = row.Reading;
        var shown = reading.Shown;
        AdapterUsage[] uses;
        if (reading.OtherAdapters is not { Count: > 0 })
        {
            uses = ShowSoftwareAdapter || !shown.IsSoftwareAdapter ? [shown] : [];
        }
        else
        {
            var list = new List<AdapterUsage>(1 + reading.OtherAdapters.Count);
            if (ShowSoftwareAdapter || !shown.IsSoftwareAdapter) list.Add(shown);
            for (var i = 0; i < reading.OtherAdapters.Count; i++)
            {
                var u = reading.OtherAdapters[i];
                if (ShowSoftwareAdapter || !u.IsSoftwareAdapter) list.Add(u);
            }

            if (list.Count > 1)
            {
                list.Sort((a, b) =>
                {
                    var ia = IndexOf(a);
                    var ib = IndexOf(b);
                    var ca = ia < 0 ? int.MaxValue : ia;
                    var cb = ib < 0 ? int.MaxValue : ib;
                    var cmp = ca.CompareTo(cb);
                    return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Id, b.Id);
                });
            }

            uses = [.. list];
        }

        static ProcessAllocation[] Cells(int count)
        {
            var arr = new ProcessAllocation[count];
            for (var i = 0; i < count; i++) arr[i] = new ProcessAllocation();
            return arr;
        }

        if (row.Cells.Length != Columns.Length)
        {
            row.Cells = Cells(Columns.Length);
        }
        if (row.Details.Length != uses.Length)
        {
            row.Details = Cells(uses.Length);
        }

        string Label(AdapterUsage u) => u.IsSoftwareAdapter ? "SW" : IndexOf(u) is >= 0 and var index
            ? index.ToString("00", CultureInfo.InvariantCulture) : "W" + _unmapped.GetValueOrDefault(u.Id);
        var shownId = shown.Id;
        for (var i = 0; i < uses.Length; i++)
        {
            var u = uses[i];
            var index = IndexOf(u);
            row.Details[i].Update(u, Label(u), index, Ratio(index, u.DedicatedGb), u.Id == shownId);
        }

        for (var i = 0; i < Columns.Length; i++)
        {
            var column = Columns[i];
            AdapterUsage? u = null;
            if (column < 0)
            {
                u = shown;
            }
            else
            {
                for (var j = 0; j < uses.Length; j++)
                {
                    if (InColumn(uses[j], column))
                    {
                        u = uses[j];
                        break;
                    }
                }
            }

            var index = u is null ? -1 : IndexOf(u);
            row.Cells[i].Update(u, u is null ? "" : Label(u), index, Ratio(index, u?.DedicatedGb), false);
        }

        if (uses.Length == 1)
        {
            var u = uses[0];
            var idx = IndexOf(u);
            row.DeviceIds = idx >= 0 ? idx.ToString(CultureInfo.InvariantCulture) : Label(u);
            var d = row.Details[0];
            row.Accessibility = $"{row.Identity?.Name ?? row.Name} · PID {row.Pid} · GPU {d.Label}, 전용 {d.Dedicated} GB, 공유 {d.Shared} GB, {d.Load}";
        }
        else
        {
            row.DeviceIds = string.Join('·', uses.Select(u => IndexOf(u) >= 0 ? IndexOf(u).ToString(CultureInfo.InvariantCulture) : Label(u)));
            row.Accessibility = $"{row.Identity?.Name ?? row.Name} · PID {row.Pid} · " +
                string.Join(" · ", row.Details.Select(x => $"GPU {x.Label}, 전용 {x.Dedicated} GB, 공유 {x.Shared} GB, {x.Load}"));
        }

        row.EngineDevice = "GPU " + Label(shown);
        row.Peak = LoadOf(reading) is { } percent ? ProcessRowViewModel.Percent(percent) : Fmt.Unknown;
    }

    private double? LoadOf(ProcessReading p)
    {
        if (Filter != All)
        {
            return p.UtilizationPercent is >= 0 and <= 100 ? p.UtilizationPercent : null;
        }

        double? max = null;
        if ((ShowSoftwareAdapter || !p.IsSoftwareAdapter) && p.UtilizationPercent is >= 0 and <= 100 and double v0)
        {
            max = v0;
        }

        if (p.OtherAdapters is { Count: > 0 } others)
        {
            for (var i = 0; i < others.Count; i++)
            {
                var u = others[i];
                if ((ShowSoftwareAdapter || !u.IsSoftwareAdapter) && u.UtilizationPercent is >= 0 and <= 100 and double v && (max is null || v > max))
                {
                    max = v;
                }
            }
        }

        return max;
    }

    private void ResetSort() => Sort = DefaultOrder;

    public void SortBy(ProcessField field, int gpu = -1)
    {
        var asc = Sort.Field == field && Sort.Gpu == gpu ? !Sort.Ascending
            : field is ProcessField.Name or ProcessField.Pid or ProcessField.Gpu or ProcessField.Engine;
        Sort = new(field, gpu, asc);
        Refresh();
    }

    private List<ProcessReading> Sorted(List<ProcessReading> rows)
    {
        double? Value(ProcessReading p)
        {
            if (Sort.Field == ProcessField.Load)
            {
                return LoadOf(p);
            }

            var u = Sort.Gpu < 0 ? p.Shown : p.Usages.FirstOrDefault(x => InColumn(x, Sort.Gpu));
            var value = Sort.Field == ProcessField.Dedicated ? u?.DedicatedGb : u?.SharedGb;
            return value is >= 0 and < double.PositiveInfinity ? value : null;
        }

        IOrderedEnumerable<ProcessReading> By<T>(Func<ProcessReading, T> key, IComparer<T>? comparer = null) =>
            Sort.Ascending ? rows.OrderBy(key, comparer) : rows.OrderByDescending(key, comparer);

        var sorted = Sort.Field switch
        {
            ProcessField.Name => By(p => IdentityProvider.Identify(p).Name, StringComparer.CurrentCultureIgnoreCase),
            ProcessField.Pid => By(p => p.Pid),
            ProcessField.Engine => By(p => p.Engine, StringComparer.OrdinalIgnoreCase),
            ProcessField.Gpu => By(p => IndexOf(p.Shown)),
            _ => By(p => Value(p) ?? (Sort.Ascending ? double.PositiveInfinity : double.NegativeInfinity)),
        };
        return [.. sorted.ThenBy(p => p.Pid)];
    }
}
