using Iron.App.Presentation;
using Iron.Stage2;

namespace Iron.App.Hosting;

/// <summary>Fixed IRON 1.0 comparison readings for the PNG renderer only. Never wired to the live collectors.</summary>
internal sealed class ReferenceFrames(int count, string scenario) : ITelemetrySource
{
    private int _step;
    public bool IsMock => true;
    public string Describe() => "모의 데이터 · 화면 검증";
    public IReadOnlyList<SourceStatus> Sources { get; private set; } = [];
    private readonly double[] _vram = [14.6, 9.4, 6.2, 3.2];
    private readonly double[] _temp = [65, 53, 49, 43];
    private readonly double[] _busy = [96, 68, 43, 22];
    private readonly double[] _power = [287, 104, 96, 42];

    public TelemetryFrame Next(DateTimeOffset now)
    {
        var step = Math.Min(60, _step++);
        var nvml = (scenario is "nvml-stale" or "tray-nvml-stale") && step > 51 ? SourceState.Stale : SourceState.Live;
        var wddm = step <= 51 ? SourceState.Live : scenario switch
        {
            "wddm-failure" => SourceState.Offline,
            "wddm-stale" => SourceState.Stale,
            _ => SourceState.Live,
        };
        var partial = scenario == "optional-off";
        Sources = [
            new("NVML (GPU)", nvml, nvml == SourceState.Stale ? "마지막 값 9초 전 — 표시하지 않음" : null),
            new("WDDM 프로세스 GPU 메모리", wddm, wddm == SourceState.Offline ? "읽기 오류" : null),
            new("HWiNFO REST", partial ? SourceState.Off : SourceState.Live),
            new("Windows 저장장치", partial ? SourceState.Unavailable : SourceState.Live, partial ? "온도 센서 미지원" : null)
        ];
        double StepValue(int i)
        {
            // The history and current reading come from the same deterministic, stepped workload.
            if (step == 60) return _vram[i];
            double share = step < 12 ? .28 : step < 23 ? .44 : step < 37 ? .72 : step < 48 ? .82 : .98;
            return Math.Round(_vram[i] * share + Math.Sin(step * .7 + i) * .12, 2);
        }
        var devices = Enumerable.Range(0, Math.Clamp(count, 1, _vram.Length)).Select(i => new GpuReading
        {
            Index = i, Name = MockTelemetryProvider.Cards[i].Name,
            VramTotalGb = i < 2 ? 15.9 : 12, VramUsedGb = StepValue(i), UtilizationPercent = _busy[i],
            TemperatureC = _temp[i], PowerW = _power[i],
        }).ToArray();
        AdapterUsage Use(int id, double dedicated, double shared, double load, string engine = "Compute_0") =>
            new(devices[id].Name, id + 1, dedicated, shared, load, engine);
        var processes = new List<ProcessReading>();
        void Add(int pid, string name, AdapterUsage usage, params AdapterUsage[] others) =>
            processes.Add(new(pid, name, usage.Adapter, usage.DedicatedGb, usage.SharedGb, usage.UtilizationPercent,
                usage.Engine, name, AdapterLuid: usage.Luid, StartTicks: pid, OtherAdapters: others));
        var current = step == 60 ? 89 : 34 + step * .84 + Math.Sin(step * .9) * 6;
        Add(18420, "basalt-server.exe", Use(0, 11.86, .18, current), count > 1 ? [Use(1, 1.26, .06, 11)] : []);
        if (count > 1) Add(18421, "basalt-worker-1.exe", Use(1, 6.84, .09, 51));
        if (count > 2) Add(22560, "python.exe", Use(2, 3.16, .21, 35), Use(0, 1.12, .14, 4));
        else Add(22560, "python.exe", Use(0, 1.12, .14, 4));
        Add(2028, "dwm.exe", Use(0, .62, .04, 2, "3D"));
        if (count > 3) Add(14720, "obs64.exe", Use(3, 1.96, .11, 21), Use(1, .46, .08, 4, "VideoEncode"));
        else if (count > 1) Add(14720, "obs64.exe", Use(1, .46, .08, 4, "VideoEncode"));
        Add(14196, "chrome.exe", Use(0, .31, .06, 1, "VideoDecode"), count > 1 ? [Use(1, .08, .03, 0, "3D")] : []);
        Add(6120, "Code.exe", Use(0, .18, .05, 0, "3D"));
        Add(11422, "explorer.exe", Use(0, .09, .01, 0, "3D"));
        if (count > 1) Add(8956, "msedgewebview2.exe", Use(1, .08, .02, 0, "3D"));
        if (count > 2) Add(5992, "render.exe", Use(2, 1.84, .05, 8));
        if (count > 3) Add(5168, "video.exe", Use(3, .64, .03, 1, "VideoDecode"));
        if (scenario == "mixed-adapters")
        {
            Add(8524, "desktop.exe", new AdapterUsage("Integrated Graphics", 77, .16, .74, 9, "3D"));
        }
        return new TelemetryFrame
        {
            Timestamp = now, Phase = nvml == SourceState.Live ? SensorPhase.Ready : SensorPhase.NoDevice,
            Gpus = nvml == SourceState.Live ? devices : [], Cpu = new(24, partial ? null : 57, null, null),
            Ssd = new(partial ? null : 46, 120), Ram = new(42.6, 128), HardwareFresh = true,
            Processes = wddm == SourceState.Live ? processes : [], ProcessCountersFresh = wddm == SourceState.Live,
            ProcessesUnavailableReason = wddm switch
            {
                SourceState.Offline => "WDDM 읽기 실패 · 프로세스별 할당을 표시할 수 없습니다.",
                SourceState.Stale => "WDDM 수집 지연 · 새 표본을 기다리고 있습니다.",
                _ => null,
            },
        };
    }
}
