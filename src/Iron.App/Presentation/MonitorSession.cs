using CommunityToolkit.Mvvm.ComponentModel;
using Iron.Stage2;

namespace Iron.App.Presentation;

/// <summary>View-only state. Neither the history cursor nor a tray jump changes reader settings.</summary>
public sealed partial class ShellViewModel
{
    public event Action? FrameUpdated;
    public string WindowCaption => "IRON   /   " + (IsTrend ? "추세 분석" : Tab switch
    {
        IronTab.Overview => "하드웨어 모니터",
        IronTab.Processes => "프로세스",
        IronTab.Settings => "설정",
        IronTab.Power => "전력",
        _ => "외부 장치",
    }) + (IsMockSource ? "    ·    모의 데이터" : "");

    partial void OnIsTrendChanged(bool value) => OnPropertyChanged(nameof(WindowCaption));
    public event Action? SelectionRequested;

    [ObservableProperty] public partial double ClientHeight { get; set; }
    [ObservableProperty] public partial bool IsTrend { get; set; }
    [ObservableProperty] public partial string SignalText { get; private set; } = "연결 중";
    [ObservableProperty] public partial SourceState SignalState { get; private set; } = SourceState.Connecting;
    [ObservableProperty] public partial SourceState NvmlState { get; private set; } = SourceState.Connecting;
    [ObservableProperty] public partial SourceState WddmState { get; private set; } = SourceState.Connecting;
    [ObservableProperty] public partial string NvmlLabel { get; private set; } = "NVML 연결 중";
    [ObservableProperty] public partial string WddmLabel { get; private set; } = "WDDM 연결 중";

    public static string SignalName(SourceState state) => state switch
    {
        SourceState.Live => "정상",
        SourceState.Stale => "수집 지연",
        SourceState.Off => "비활성",
        SourceState.Offline => "읽기 실패",
        SourceState.Unavailable => "미지원·사용 불가",
        SourceState.Partial => "일부 N/A",
        SourceState.Synthetic => "모의",
        _ => "연결 중",
    };

    public StatusKind TrayStatus => Status == StatusKind.Alert ? StatusKind.Alert : SignalState switch
    {
        SourceState.Offline or SourceState.Unavailable or SourceState.Off => StatusKind.Disconnected,
        SourceState.Stale or SourceState.Partial or SourceState.Connecting => StatusKind.Loading,
        _ => Status,
    };

    private string StatusSummary => Status == StatusKind.Alert ? StatusText : SignalText;

    // Only the presentation copy is filtered. Preserve the independent adapter identity, WDDM stream and system tiles.
    private TelemetryFrame CurrentValues(TelemetryFrame frame)
    {
        var sources = _source.Sources;
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            if (source.State is SourceState.Live or SourceState.Partial or SourceState.Synthetic) continue;
            if (source.Name.StartsWith("NVML", StringComparison.OrdinalIgnoreCase) && frame.Gpus.Count != 0)
            {
                var cleared = new GpuReading[frame.Gpus.Count];
                for (var j = 0; j < frame.Gpus.Count; j++)
                {
                    var g = frame.Gpus[j];
                    cleared[j] = new GpuReading { Index = g.Index, Name = g.Name };
                }

                frame = frame with { Gpus = cleared };
            }
            else if (source.Name.StartsWith("WDDM", StringComparison.OrdinalIgnoreCase))
            {
                frame = frame with
                {
                    Processes = [], ProcessCountersFresh = false,
                    ProcessesUnavailableReason = frame.ProcessesUnavailableReason ?? "WDDM · " + SignalName(source.State),
                };
            }
        }
        return frame;
    }

    internal bool CanOpenAdapter(string gpuName)
    {
        if (NvmlState is not (SourceState.Live or SourceState.Synthetic or SourceState.Partial)
            || Latest?.Phase != SensorPhase.Ready
            || (Gpus.Count != 1 && !Processes.ShowGpuFilters)
            || !Processes.CanMap(gpuName))
        {
            return false;
        }

        var count = 0;
        var gpus = Latest.Gpus;
        for (var i = 0; i < gpus.Count; i++)
        {
            if (string.Equals(gpus[i].Name, gpuName, StringComparison.OrdinalIgnoreCase))
            {
                if (++count > 1)
                {
                    return false;
                }
            }
        }

        return count == 1;
    }

    private static SourceState ResolveSourceState(IReadOnlyList<SourceStatus> sources, string prefix, SourceState fallback)
    {
        for (var i = 0; i < sources.Count; i++)
        {
            if (sources[i].Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return sources[i].State;
            }
        }

        return fallback;
    }

    private void UpdateSignal(TelemetryFrame frame)
    {
        var sources = _source.Sources;
        var phase = frame.Phase switch
        {
            SensorPhase.Ready => SourceState.Live,
            SensorPhase.NoDevice => SourceState.Offline,
            _ => SourceState.Connecting,
        };
        NvmlState = ResolveSourceState(sources, "NVML", phase);
        WddmState = ResolveSourceState(sources, "WDDM", frame.ProcessCountersFresh switch
        {
            true => SourceState.Live,
            false => SourceState.Offline,
            _ => phase,
        });
        if (WddmState == SourceState.Live && frame.ProcessCountersFresh is false)
        {
            WddmState = frame.ProcessesUnavailableReason is null ? SourceState.Connecting : SourceState.Offline;
        }

        // The collector supplies a state, not the age of an ordinary live measurement.
        // The frame timestamp must never be passed off as a sensor timestamp.
        NvmlLabel = "NVML " + SignalName(NvmlState);
        WddmLabel = "WDDM " + SignalName(WddmState);
        var state = Rank(NvmlState) >= Rank(WddmState) ? NvmlState : WddmState;
        var showExternal = ShowExternalDevices;
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            if ((showExternal || !IsExternalSource(source.Name)) && Rank(source.State) > Rank(state))
            {
                state = source.State;
            }
        }

        if (HasMissingValues && Rank(state) < Rank(SourceState.Partial))
        {
            state = SourceState.Partial;
        }
        SignalState = state;
        SignalText = Status == StatusKind.Alert ? _statusShort : SignalName(state);
    }

    private static int Rank(SourceState state) => state switch
    {
        SourceState.Offline => 6,
        SourceState.Stale => 5,
        SourceState.Unavailable => 4,
        SourceState.Partial => 3,
        SourceState.Connecting => 2,
        SourceState.Live => 1,
        _ => 0,
    };

    public void JumpToProcess(string gpuName, (int Pid, long StartTicks)? instance, string? adapterId = null)
    {
        IsTrend = false;
        Tab = IronTab.Processes;
        var candidate = instance is { } key ? Latest?.Processes.FirstOrDefault(p => p.Instance == key) : null;
        var gpuPresent = CanOpenAdapter(gpuName);
        var match = instance is null || (candidate is not null &&
            (IsMockSource || candidate.StartTicks > 0) &&
            candidate.Usages.Any(u => string.Equals(u.Adapter, gpuName, StringComparison.OrdinalIgnoreCase)
                && (adapterId is null || u.Id == adapterId)));
        if (!gpuPresent || !match)
        {
            Processes.RejectJump(!gpuPresent ? "GPU 연결 또는 식별 정보를 확인하세요."
                : instance is { } pid ? $"PID {pid.Pid} 종료 또는 식별 정보 변경 · 다시 선택하세요."
                : "이 GPU에 연결된 WDDM 장치를 구분할 수 없습니다.");
            return;
        }
        if (Processes.TryJump(gpuName, instance)) SelectionRequested?.Invoke();
    }
}
