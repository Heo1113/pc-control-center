using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Iron.App.Presentation;

public sealed partial class ProcessRowViewModel(ProcessReading reading) : ObservableObject
{
    public int Pid { get; } = reading.Pid;

    /// <summary>The process instance this row stands for (PID + creation time): a reused PID gets a new row.</summary>
    public (int Pid, long StartTicks) Instance { get; } = reading.Instance;
    public string PidText { get; } = reading.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [ObservableProperty] public partial string Name { get; private set; } = reading.Name;
    [ObservableProperty] public partial string Adapter { get; private set; } = reading.Adapter;
    [ObservableProperty] public partial string AdapterShort { get; private set; } = Short(reading.Adapter);
    [ObservableProperty] public partial string DedicatedText { get; private set; } = Fmt.Gb(reading.DedicatedGb);
    [ObservableProperty] public partial string SharedText { get; private set; } = Fmt.Gb(reading.SharedGb);
    [ObservableProperty] public partial string UtilizationText { get; private set; } = Percent(reading.UtilizationPercent);
    [ObservableProperty] public partial string Engine { get; private set; } = reading.Engine;

    /// <summary>More than 3 GB dedicated: the number is drawn in orange (prototype rule).</summary>
    [ObservableProperty] public partial bool IsHeavy { get; private set; } = reading.DedicatedGb is > 3;

    [ObservableProperty] public partial bool IsSelected { get; set; }

    /// <summary>Shown in the existing name tooltip (identity text and icon). Stage 1: from mock data only.</summary>
    [ObservableProperty] public partial ProcessIdentityView? Identity { get; set; }

    /// <summary>
    /// Null for a process on one GPU. For a process on several: says that the row is one GPU's use (not a total) and lists the
    /// other GPUs' dedicated/shared memory and engine load (shown as a tooltip on the GPU and memory cells; no new element).
    /// </summary>
    [ObservableProperty] public partial string? UsageNote { get; private set; } = Note(reading);

    /// <summary>The GPU cell's tooltip: the adapter name, plus <see cref="UsageNote"/> for a process on several GPUs.</summary>
    [ObservableProperty] public partial string AdapterToolTip { get; private set; } = AdapterTip(reading);

    public bool IsSoftwareAdapter { get; private set; } = reading.IsSoftwareAdapter;
    public ProcessReading Reading { get; private set; } = reading;

    /// <summary>Series color of the row's GPU chip (the GPU's position); -1 = grey (two cards of one model, the software adapter).</summary>
    [ObservableProperty] public partial int GpuSeriesIndex { get; set; } = -1;

    /// <summary>Dedicated memory against the GPU's reported VRAM (the 3 DIP bar under the value); null = no bar.</summary>
    [ObservableProperty] public partial double? DedicatedRatio { get; set; }

    /// <summary>The GPU column is shown only on a PC with two or more GPUs (UI_SPEC §4.4).</summary>
    [ObservableProperty] public partial bool ShowGpuColumn { get; set; }

    /// <summary>Key of the load history this row shows: the process instance on the GPU whose values the row shows.</summary>
    public ProcessListViewModel.UsageKey HistoryKey => new(Reading.Pid, Reading.StartTicks, Reading.ShownId);

    internal long ProjectedVersion { get; set; } = -1;
    internal ProcessIdentityView? ProjectedIdentity { get; set; }

    public void Update(ProcessReading r)
    {
        Reading = r;
        Name = r.Name;
        Adapter = r.Adapter;
        AdapterShort = Short(r.Adapter);
        DedicatedText = Fmt.Gb(r.DedicatedGb);
        SharedText = Fmt.Gb(r.SharedGb);
        UtilizationText = Percent(r.UtilizationPercent);
        Engine = r.Engine;
        IsHeavy = r.DedicatedGb is > 3;
        IsSoftwareAdapter = r.IsSoftwareAdapter;
        var note = Note(r);
        UsageNote = note;
        AdapterToolTip = note is null ? r.Adapter : r.Adapter + "\n" + note;
        ProjectedVersion = -1;
    }

    internal static string? Note(ProcessReading r)
    {
        if (r.OtherAdapters is not { Count: > 0 } others)
        {
            return null;
        }

        var lines = others.Select(o => $"· {o.Adapter}: 전용 {Fmt.Gb(o.DedicatedGb)} · 공유 {Fmt.Gb(o.SharedGb)}"
                                       + (o.Engine.Length > 0 ? $" · {o.Engine} {Percent(o.UtilizationPercent)}" : ""));
        return $"표시 값은 {r.Adapter} 한 GPU의 사용량입니다 (모든 GPU의 합계가 아님).\n다른 GPU 사용:\n" + string.Join("\n", lines);
    }

    private static string AdapterTip(ProcessReading r) => Note(r) is { } note ? r.Adapter + "\n" + note : r.Adapter;

    /// <summary>Engine load; "—" when the engine counters were not read (IRON-04).</summary>
    public static string Percent(double? value) => value is double v ? Fmt.Int(v) + "%" : Fmt.Missing;

    public static string Short(string adapter) => adapter.StartsWith("RTX ", StringComparison.Ordinal) ? adapter[4..] : adapter.Contains("Basic Render", StringComparison.Ordinal) ? "SW" : adapter;
}

/// <summary>
/// GPU memory per process from the Windows WDDM counters (PDH). The overview shows the top rows; the 프로세스 tab the whole
/// list with search, the software adapter (Basic Render Driver) hidden by default, and an inspector with the last 60 s.
/// </summary>
public sealed partial class ProcessListViewModel : ObservableObject
{
    public const string All = "전체";

    /// <summary>
    /// One chip per identifiable NVML adapter when multiple adapters are present. On hybrid laptops
    /// the chip filters to the discrete GPU, while All also includes the WDDM-only integrated device.
    /// </summary>
    public ObservableCollection<GpuFilterSlot> GpuFilters { get; } = [];

    /// <summary>The filters that can be chosen now: 전체 and the GPU chips that are shown.</summary>
    public IReadOnlyList<string> Filters => ShowGpuFilters ? [All, .. GpuFilters.Select(f => f.Value)] : [All];

    /// <summary>Multiple adapters and an unambiguous NVML filter.</summary>
    [ObservableProperty] public partial bool ShowGpuFilters { get; private set; }

    /// <summary>Two or more GPUs (the GPU column and the row chips).</summary>
    [ObservableProperty] public partial bool ShowGpuColumn { get; private set; }

    private IReadOnlyList<string> _gpuNames = [];
    private IReadOnlyList<double?> _gpuVram = [];

    /// <summary>The GPUs of the reading (NVML order) with their reported VRAM (null = not known: no bar under the value).</summary>
    public void SetGpus(IReadOnlyList<string> gpuNames, IReadOnlyList<double?>? vramTotalsGb = null)
    {
        var vramCount = vramTotalsGb?.Count ?? 0;
        if (gpuNames.Count == _gpuNames.Count && vramCount == _gpuVram.Count)
        {
            var same = true;
            for (var i = 0; i < gpuNames.Count; i++)
            {
                if (!string.Equals(gpuNames[i], _gpuNames[i], StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                for (var i = 0; i < vramCount; i++)
                {
                    if (_gpuVram[i] != vramTotalsGb![i])
                    {
                        same = false;
                        break;
                    }
                }
            }

            if (same)
            {
                return;
            }
        }

        _gpuNames = [.. gpuNames];
        _gpuVram = vramTotalsGb is null ? [] : [.. vramTotalsGb];
        _projectionVersion++;
        RebuildMap();
        UpdateFilterSlots();
    }

    internal void SetGpus(IReadOnlyList<GpuCardViewModel> gpus)
    {
        if (gpus.Count == _gpuNames.Count && gpus.Count == _gpuVram.Count)
        {
            var same = true;
            for (var i = 0; i < gpus.Count; i++)
            {
                if (!string.Equals(gpus[i].Name, _gpuNames[i], StringComparison.Ordinal) || gpus[i].VramTotalGb != _gpuVram[i])
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                return;
            }
        }

        var names = new string[gpus.Count];
        var vram = new double?[gpus.Count];
        for (var i = 0; i < gpus.Count; i++)
        {
            names[i] = gpus[i].Name;
            vram[i] = gpus[i].VramTotalGb;
        }

        _gpuNames = names;
        _gpuVram = vram;
        _projectionVersion++;
        RebuildMap();
        UpdateFilterSlots();
    }

    private bool HybridFilter => _gpuNames.Count == 1 && _unmapped.Count > 0 && CanMap(_gpuNames[0]);

    private bool ContainsFilter(string filter)
    {
        if (filter == All)
        {
            return true;
        }

        if (!ShowGpuFilters)
        {
            return false;
        }

        for (var i = 0; i < GpuFilters.Count; i++)
        {
            if (GpuFilters[i].Value == filter)
            {
                return true;
            }
        }

        return false;
    }

    private void UpdateFilterSlots()
    {
        var names = _gpuNames;
        var distinct = HybridFilter;
        if (!distinct && names.Count >= 2)
        {
            distinct = true;
            for (var i = 0; i < names.Count && distinct; i++)
            {
                if (names[i].Length == 0)
                {
                    distinct = false;
                    break;
                }

                for (var j = i + 1; j < names.Count; j++)
                {
                    if (string.Equals(names[i], names[j], StringComparison.Ordinal))
                    {
                        distinct = false;
                        break;
                    }
                }
            }
        }

        var showGpuColumn = names.Count >= 2 || HybridFilter;
        if (showGpuColumn != ShowGpuColumn)
        {
            ShowGpuColumn = showGpuColumn;
            _projectionVersion++;
        }

        while (GpuFilters.Count > (distinct ? names.Count : 0))
        {
            GpuFilters.RemoveAt(GpuFilters.Count - 1);
        }

        if (distinct)
        {
            for (var i = 0; i < names.Count; i++)
            {
                if (i < GpuFilters.Count)
                {
                    GpuFilters[i].Set(names[i]);
                }
                else
                {
                    GpuFilters.Add(new GpuFilterSlot(this, names[i], i));
                }
            }
        }

        ShowGpuFilters = distinct;
        OnPropertyChanged(nameof(Filters));
        if (Filter != All && !ContainsFilter(Filter))
        {
            _resettingFilter = true;
            try
            {
                Filter = All;
            }
            finally
            {
                _resettingFilter = false;
            }
        }
        else
        {
            Refresh();
        }
    }

    /// <summary>The GPU (position) a row's adapter is, by its NVML name; -1 when it is not one GPU (same-model cards, software adapter).</summary>
    private void Decorate(ProcessRowViewModel row)
    {
        if (row.ProjectedVersion == _projectionVersion && ReferenceEquals(row.ProjectedIdentity, row.Identity))
        {
            return;
        }

        var index = IndexOf(row.Reading.Shown);
        row.GpuSeriesIndex = index;
        row.ShowGpuColumn = ShowGpuColumn;
        row.DedicatedRatio = Ratio(index, row.Reading.DedicatedGb);
        Project(row);
        row.ProjectedVersion = _projectionVersion;
        row.ProjectedIdentity = row.Identity;
    }

    /// <summary>One load history per process instance and GPU: a reused PID, or the same process on another GPU, never shares one.</summary>
    public readonly record struct UsageKey(int Pid, long StartTicks, string AdapterId);

    private readonly Dictionary<UsageKey, History> _histories = [];
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
    private readonly Dictionary<(int Pid, long StartTicks), ProcessRowViewModel> _rows = [];
    private readonly HashSet<UsageKey> _alive = [];
    private readonly HashSet<(int, long)> _instances = [];
    private readonly List<UsageKey> _goneHistories = [];
    private readonly List<(int, long)> _goneRows = [];
    private readonly List<ProcessReading> _byAdapter = [];
    private readonly List<ProcessReading> _overviewScratch = [];
    private readonly List<ProcessReading> _fullScratch = [];
    private readonly HashSet<string> _filterIds = new(StringComparer.Ordinal);
    private bool _mapStale;
    private IReadOnlyList<ProcessReading> _latest = [];

    private static readonly Comparison<ProcessReading> DefaultReadingComparison = static (a, b) =>
    {
        var cmp = (b.DedicatedGb ?? -1).CompareTo(a.DedicatedGb ?? -1);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        return cmp != 0 ? cmp : a.Pid.CompareTo(b.Pid);
    };

    /// <summary>Identity for the name tooltip. Stage 1 uses mock data only (no real process lookup).</summary>
    public IProcessIdentityProvider IdentityProvider { get; init; } = new MockProcessIdentityProvider();

    public ObservableCollection<ProcessRowViewModel> OverviewRows { get; } = [];
    public ObservableCollection<ProcessRowViewModel> Rows { get; } = [];

    [ObservableProperty] public partial string Filter { get; set; } = All;
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial bool ShowSoftwareAdapter { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(ListSelection))]
    public partial ProcessRowViewModel? Selected { get; set; }

    /// <summary>
    /// What the two lists (overview top rows, full table) bind their selection to. A list that does not contain the
    /// selected process reports "nothing selected"; that is ignored, so one list never clears the other's selection.
    /// </summary>
    public ProcessRowViewModel? ListSelection
    {
        get => Selected;
        set
        {
            if (value is not null && !_syncing)
            {
                Selected = value;
            }
        }
    }

    [ObservableProperty] public partial double?[] SelectedHistory { get; private set; } = [];
    [ObservableProperty] public partial string EmptyText { get; private set; } = "";
    [ObservableProperty] public partial string CountText { get; private set; } = "";

    /// <summary>Processes (of the filter, software adapter not counted) that the overview's panel has no room for.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MoreText))]
    public partial int HiddenCount { get; private set; }

    /// <summary>The overview footer: "외 18개 프로세스"; empty when every process is shown.</summary>
    public string MoreText => HiddenCount > 0 ? $"외 {HiddenCount}개 프로세스" : "";

    /// <summary>The process with the most dedicated memory (tray popup); null without rows.</summary>
    [ObservableProperty] public partial ProcessRowViewModel? TopProcess { get; private set; }

    /// <summary>Text while the process GPU memory counters are opened (no "WDDM" in the UI).</summary>
    public const string OpeningText = "프로세스 GPU 메모리 카운터를 여는 중...";

    /// <summary>The counters are current and no process holds GPU memory.</summary>
    public const string NoProcessText = "GPU 메모리를 쓰는 프로세스가 없습니다.";

    public bool HasSelection => Selected is not null;

    /// <summary>How many rows the overview shows: as many as its panel can hold (set by the view), at least one.</summary>
    public int OverviewLimit { get; private set; } = 4;

    public void SetOverviewLimit(int rows)
    {
        rows = Math.Clamp(rows, 1, 50);
        if (rows != OverviewLimit)
        {
            OverviewLimit = rows;
            Refresh();
        }
    }

    private void RecordUsageHistory(int pid, long startTicks, string adapterId, double? utilizationPercent)
    {
        var key = new UsageKey(pid, startTicks, adapterId);
        if (_alive.Add(key))
        {
            if (!_histories.TryGetValue(key, out var history))
            {
                _histories[key] = history = new History();
            }

            history.Add(_now, utilizationPercent);
        }
    }

    /// <param name="unavailable">Stage 2: why there is no current list (WDDM failed or stale); shown instead of "no process".</param>
    /// <param name="countersFresh">Stage 2: the process counters have a current reading; null = not reported (then the phase decides).</param>
    /// <param name="background">True when neither the window nor tray popup is visible: keep histories current and defer visual projection.</param>
    public void Apply(IReadOnlyList<ProcessReading> processes, SensorPhase phase, string? unavailable = null, DateTimeOffset? at = null, bool? countersFresh = null, bool background = false)
    {
        // histories are kept by time (IRON-07); callers without a time (tests) get one second per reading
        _now = at ?? _now.AddSeconds(1);
        // Expired counters must never feed the table, selected PID rail, ranking or history.
        if (countersFresh == false)
        {
            processes = [];
        }

        _latest = processes;
        _alive.Clear();
        _instances.Clear();
        for (var i = 0; i < processes.Count; i++)
        {
            var p = processes[i];
            _instances.Add(p.Instance);
            // every GPU of the process keeps its own history, whichever GPU the row shows now
            RecordUsageHistory(p.Pid, p.StartTicks, p.ShownId, p.UtilizationPercent);
            if (p.OtherAdapters is { Count: > 0 } others)
            {
                for (var j = 0; j < others.Count; j++)
                {
                    var u = others[j];
                    RecordUsageHistory(p.Pid, p.StartTicks, u.Id, u.UtilizationPercent);
                }
            }
        }

        // a process (instance) gone, a GPU it stopped using, or no current reading at all: that history ends
        _goneHistories.Clear();
        foreach (var k in _histories.Keys)
        {
            if (!_alive.Contains(k))
            {
                _goneHistories.Add(k);
            }
        }

        for (var i = 0; i < _goneHistories.Count; i++)
        {
            _histories.Remove(_goneHistories[i]);
        }

        _goneRows.Clear();
        foreach (var k in _rows.Keys)
        {
            if (!_instances.Contains(k))
            {
                _goneRows.Add(k);
            }
        }

        for (var i = 0; i < _goneRows.Count; i++)
        {
            _rows.Remove(_goneRows[i]);
        }

        // audit P1: the list's state is the process counters' own, not the GPU sensor phase: rows are shown whenever there are
        // rows (NVML missing does not hide them), the reason when the counters gave nothing current, "opening" only before that
        EmptyText = processes.Count > 0 ? ""
            : unavailable is not null ? unavailable
            : !(countersFresh ?? phase != SensorPhase.Initializing) ? OpeningText
            : NoProcessText;

        if (background)
        {
            _mapStale = true;
            return;
        }

        RebuildMap();
        // The integrated adapter may appear or disappear without any change in NVML names or capacity.
        if (_gpuNames.Count == 1 && ShowGpuFilters != HybridFilter) UpdateFilterSlots();
        else Refresh();
    }

    partial void OnFilterChanged(string value)
    {
        _projectionVersion++;
        ResetSort();
        if (!_resettingFilter)
        {
            _jump = null;
            JumpMessage = "";
        }
        foreach (var slot in GpuFilters)
        {
            slot.Changed();
        }

        Refresh();
    }
    partial void OnSearchChanged(string value)
    {
        _jump = null;
        JumpMessage = "";
        Refresh();
    }

    partial void OnShowSoftwareAdapterChanged(bool value)
    {
        _projectionVersion++;
        Refresh();
    }

    partial void OnSelectedChanged(ProcessRowViewModel? oldValue, ProcessRowViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
            _jump = null;
            JumpMessage = "";
        }

        SelectedHistory = newValue is not null && _histories.TryGetValue(newValue.HistoryKey, out var h) ? h.Snapshot(_now) : [];
    }

    [RelayCommand]
    private void SetFilter(string? filter) => Filter = filter is not null && ContainsFilter(filter) ? filter : All;

    [RelayCommand]
    private void Select(ProcessRowViewModel? row) => Selected = row;

    private void Refresh()
    {
        if (_mapStale)
        {
            RebuildMap();
        }

        ValidateJump();
        PrepareColumns();
        FillFiltered(_latest, Filter, _byAdapter, _filterIds);
        if (_byAdapter.Count > 1)
        {
            _byAdapter.Sort(DefaultReadingComparison);
        }

        var search = Search.Trim();
        _overviewScratch.Clear();
        _fullScratch.Clear();
        var nonSoftwareCount = 0;
        var hiddenSoftwareCount = 0;
        for (var i = 0; i < _byAdapter.Count; i++)
        {
            var p = _byAdapter[i];
            if (!p.IsSoftwareAdapter)
            {
                nonSoftwareCount++;
                if (_overviewScratch.Count < OverviewLimit)
                {
                    _overviewScratch.Add(p);
                }
            }
            else if (!ShowSoftwareAdapter)
            {
                hiddenSoftwareCount++;
                continue;
            }

            if (search.Length == 0
                || p.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                || (_rows.TryGetValue(p.Instance, out var existing) ? existing.PidText : p.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture)).Contains(search, StringComparison.Ordinal)
                || IdentityProvider.Identify(p).Matches(search))
            {
                _fullScratch.Add(p);
            }
        }

        var full = Sort != DefaultOrder ? Sorted(_fullScratch) : _fullScratch;
        var selectedInstance = Selected?.Instance;
        var resetList = Rows.Count > 0 && Math.Abs(Rows.Count - full.Count) > 64;
        _syncing = true;
        try
        {
            Sync(OverviewRows, _overviewScratch, _rows, IdentityProvider);
            Sync(Rows, full, _rows, IdentityProvider);
        }
        finally
        {
            _syncing = false;
        }

        for (var i = 0; i < Rows.Count; i++)
        {
            Decorate(Rows[i]);
        }

        for (var i = 0; i < OverviewRows.Count; i++)
        {
            Decorate(OverviewRows[i]);
        }

        // A hidden row never drives the visible inspector or the WDDM rails.
        ProcessRowViewModel? selected = null;
        if (selectedInstance is { } wantedInstance)
        {
            for (var i = 0; i < Rows.Count; i++)
            {
                if (Rows[i].Instance == wantedInstance)
                {
                    selected = Rows[i];
                    break;
                }
            }
        }

        selected ??= JumpMessage.Length == 0 && Rows.Count > 0 ? Rows[0] : null;
        if (resetList && selected is not null && ReferenceEquals(selected, Selected))
        {
            // The WPF selector lost its reference on Reset, even if the process instance survived.
            OnPropertyChanged(nameof(ListSelection));
        }
        Selected = selected;
        if (selected is not null && _histories.TryGetValue(selected.HistoryKey, out var history))
        {
            SelectedHistory = history.Snapshot(_now);
        }

        ListMessage = full.Count > 0 ? "" : EmptyText.Length > 0 ? EmptyText
            : search.Length > 0 ? "일치하는 프로세스가 없습니다." : "이 조건에 맞는 프로세스가 없습니다.";
        HiddenCount = Math.Max(0, nonSoftwareCount - OverviewRows.Count);
        TopProcess = OverviewRows.Count > 0 ? OverviewRows[0] : null;
        CountText = $"{full.Count}개 프로세스" + (hiddenSoftwareCount > 0 ? $" · 소프트웨어 어댑터 {hiddenSoftwareCount}개 숨김" : "");
    }

    private static void FillFiltered(IReadOnlyList<ProcessReading> processes, string filter, List<ProcessReading> output, HashSet<string> ids)
    {
        output.Clear();
        if (filter == All)
        {
            for (var i = 0; i < processes.Count; i++)
            {
                output.Add(processes[i]);
            }

            return;
        }

        ids.Clear();
        for (var i = 0; i < processes.Count; i++)
        {
            var p = processes[i];
            if (p.Adapter == filter)
            {
                ids.Add(p.ShownId);
            }

            if (p.OtherAdapters is { Count: > 0 } others)
            {
                for (var j = 0; j < others.Count; j++)
                {
                    var u = others[j];
                    if (u.Adapter == filter)
                    {
                        ids.Add(u.Id);
                    }
                }
            }
        }

        if (ids.Count == 0)
        {
            return;
        }

        for (var i = 0; i < processes.Count; i++)
        {
            var p = processes[i];
            var shownMatches = ids.Contains(p.ShownId);
            var bestDedicated = shownMatches ? (p.DedicatedGb ?? -1) : double.NegativeInfinity;
            AdapterUsage? bestOther = null;

            if (p.OtherAdapters is { Count: > 0 } others)
            {
                for (var j = 0; j < others.Count; j++)
                {
                    var u = others[j];
                    if (ids.Contains(u.Id))
                    {
                        var dedicated = u.DedicatedGb ?? -1;
                        if ((!shownMatches && bestOther is null) || dedicated > bestDedicated)
                        {
                            bestDedicated = dedicated;
                            bestOther = u;
                            shownMatches = false;
                        }
                    }
                }
            }

            if (bestOther is not null)
            {
                output.Add(p.On(bestOther));
            }
            else if (shownMatches)
            {
                output.Add(p);
            }
        }
    }

    /// <summary>
    /// The rows of a view. "전체": one row per process with its representative GPU's values (as before). A GPU filter: every
    /// process that holds memory on that GPU, with that GPU's dedicated/shared memory and engine load. The filter label is a
    /// model name (the buttons); it is resolved to the GPUs' identities (LUIDs) seen in this reading, and rows are matched by
    /// identity. With two cards of one model (separate labels deferred) a process shows the larger of its uses on them.
    /// </summary>
    internal static IEnumerable<ProcessReading> OnFilter(IReadOnlyList<ProcessReading> processes, string filter)
    {
        if (filter == All)
        {
            return processes;
        }

        var result = new List<ProcessReading>(processes.Count);
        FillFiltered(processes, filter, result, new HashSet<string>(StringComparer.Ordinal));
        return result;
    }

    /// <summary>Keeps row objects (and so selection and scroll position) when the same processes stay in the same order.</summary>
    private static void Sync(ObservableCollection<ProcessRowViewModel> rows, List<ProcessReading> wanted, Dictionary<(int, long), ProcessRowViewModel> shared,
        IProcessIdentityProvider identities)
    {
        // Preserve containers, keyboard focus and scroll offset when readings change order.
        if (rows.Count > 0 && (wanted.Count == 0 || Math.Abs(rows.Count - wanted.Count) > 64))
        {
            rows.Clear();
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            var p = wanted[i];
            if (shared.TryGetValue(p.Instance, out var row))
            {
                if (!row.Reading.SameValues(p))
                {
                    row.Update(p);
                }
            }
            else
            {
                shared[p.Instance] = row = new ProcessRowViewModel(p);
            }

            row.Identity = identities.Identify(p);
            if (i == rows.Count)
            {
                rows.Add(row);
            }
            else if (!ReferenceEquals(rows[i], row))
            {
                var from = rows.IndexOf(row);
                if (from >= 0)
                {
                    rows.Move(from, i);
                }
                else
                {
                    rows.Insert(i, row);
                }
            }
        }

        while (rows.Count > wanted.Count)
        {
            rows.RemoveAt(rows.Count - 1);
        }
    }
}

/// <summary>One GPU filter chip: its GPU (full name for the 프로세스 tab, short for the overview) and whether it is the filter.</summary>
public sealed partial class GpuFilterSlot(ProcessListViewModel owner, string value, int seriesIndex = 0) : ObservableObject
{
    /// <summary>The GPU's position (chip color).</summary>
    public int SeriesIndex { get; } = seriesIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Short), nameof(IsSelected))]
    public partial string Value { get; private set; } = value;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSelected))]
    public partial bool IsAvailable { get; private set; } = true;

    /// <summary>The overview's label ("5080").</summary>
    public string Short => ProcessRowViewModel.Short(Value);

    /// <summary>Two-way: checking the button sets the filter to this GPU.</summary>
    public bool IsSelected
    {
        get => IsAvailable && owner.Filter == Value;
        set
        {
            if (value && IsAvailable)
            {
                owner.Filter = Value;
            }
        }
    }

    internal void Set(string? gpu)
    {
        IsAvailable = gpu is not null;
        if (gpu is not null)
        {
            Value = gpu;
        }
    }

    internal void Changed() => OnPropertyChanged(nameof(IsSelected));
}
