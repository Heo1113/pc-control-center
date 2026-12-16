namespace Iron.App.Presentation;

public enum IronTab
{
    Overview,
    Processes,
    Power,
    Devices,
    Settings,
}

public enum WindowLayout
{
    /// <summary>The whole work area of the window's monitor (4K 175 %: 2194×1186 DIP).</summary>
    Full,

    /// <summary>The left or right half of that work area (4K 175 %: 1097×1186 DIP).</summary>
    Half,

    /// <summary>Centered, resizable monitoring window on the current display.</summary>
    Viewer,
}

/// <summary>Command line of Iron.App.exe.</summary>
public sealed record AppOptions
{
    public IronTab Tab { get; init; } = IronTab.Overview;

    /// <summary>--tab was given: it wins over the tab remembered in the settings file.</summary>
    public bool TabGiven { get; init; }

    public WindowLayout Layout { get; init; } = WindowLayout.Viewer;

    /// <summary>--layout was given: it wins over the width remembered in the settings file.</summary>
    public bool LayoutGiven { get; init; }

    /// <summary>--mock-gpus: how many GPUs the simulated PC has (1–4); null = the mock's default (2).</summary>
    public int? MockGpus { get; init; }

    /// <summary>--external-devices on|off for this run; null = the saved setting (default off).</summary>
    public bool? ExternalDevices { get; init; }

    /// <summary>--render-gpus: the GPU counts --render-screens renders (default 1 and 2).</summary>
    public IReadOnlyList<int> RenderGpus { get; init; } = [1, 2];

    /// <summary>--settings-dir: where settings.json lives (default %LOCALAPPDATA%\IRON).</summary>
    public string? SettingsDir { get; init; }

    /// <summary>
    /// External devices for this run, over the saved setting (never saved): --external-devices, or on for --tab power|devices
    /// (those tabs exist only with them). Null = the saved setting.
    /// </summary>
    public bool? ExternalDevicesOverride => ExternalDevices ?? (TabGiven && Tab is IronTab.Power or IronTab.Devices ? true : null);

    public MockPreset Preset { get; init; } = MockPreset.Normal;
    public bool UsbReleased { get; init; }
    public bool StartInTray { get; init; }
    public bool NoJitter { get; init; }

    /// <summary>Renders every screen offscreen at the given scale into this folder with a layout report, then exits.</summary>
    public string? RenderScreensTo { get; init; }

    /// <summary>Window size (DIP) list for --render-screens; default: the 4K 175 % full and half work areas of the design.</summary>
    public IReadOnlyList<(double Width, double Height)> RenderSizes { get; init; } = [(2194, 1186), (1097, 1186)];

    public double RenderScale { get; init; } = 1.75;

    /// <summary>Opens the real window, walks the tabs and states, writes a report into this folder, then exits.</summary>
    public string? SmokeTestTo { get; init; }

    /// <summary>
    /// Real readings (NVML, Windows counters, HWiNFO REST): the default. The mock is a developer mode: --source mock, or implied
    /// by --smoke-test, --render-screens, --mock-state, --usb-released and --mock-gpus unless --source real is given.
    /// </summary>
    public bool RealData { get; init; } = true;
    public bool CpuPawnIo { get; init; }
    public int RamDimms { get; init; }

    /// <summary>HWiNFO REST address for the real source (loopback only); "off" = not used.</summary>
    public string HwInfoUrl { get; init; } = "http://127.0.0.1:8764/";

    /// <summary>Starts the real readers without a window, writes what they read (redacted) into this folder, then exits.</summary>
    public string? ProbeRealTo { get; init; }

    public int ProbeSeconds { get; init; } = 12;

    /// <summary>Long runs (12 h on the user's PC): every minute one line with IRON's own memory, handles, GDI/USER and source states.</summary>
    public string? SoakLog { get; init; }

    public IReadOnlyList<string> Errors { get; init; } = [];

    public const string Usage = """
        Iron.App.exe [옵션]
          --tab overview|processes|settings|power|devices   시작 화면 (power·devices는 이번 실행에서 외부 장치 표시를 켬)
          --layout viewer|half|full                          기본 크기 / 반폭 / 최대화
          --tray                                             트레이에서 시작
          --external-devices on|off                          외부 장치(FLUX PRO·WireView) 표시 (이번 실행만, 기본: 저장된 설정 = 꺼짐)
          --settings-dir DIR                                 설정 파일(settings.json) 위치 (기본 %LOCALAPPDATA%\IRON)
          --source real|mock                                 데이터 출처 (기본 real = NVML·Windows 카운터·HWiNFO REST, mock = 개발용 모의 데이터)
          --hwinfo-url URL|off                               HWiNFO REST 주소 (루프백만, 기본 http://127.0.0.1:8764/)
          --cpu-pawnio                                       Ryzen CPU 온도·패키지 전력 (관리자 권한 필요, HWiNFO·외부 장치 검색 끔)
          --ram-pawnio 1..4                                  CPU 수집과 함께 DIMM 온도 표시 (장착 개수)
          --probe-real DIR [--probe-seconds 12]               창 없이 실제 읽기 결과(민감정보 제거)를 DIR에 기록하고 종료
          --soak-log FILE                                    1분마다 IRON 자신의 메모리·핸들·GDI·소스 상태를 FILE(CSV)에 추가
        개발용 (모의 데이터를 씀, --source real과 함께 쓰면 오류):
          --mock-state normal|alert|disconnected|loading|real-like   시작 모의 상태
          --mock-gpus 1|2|3|4                                모의 GPU 개수 (기본 2)
          --usb-released                                     WireView USB 해제 상태로 시작
          --no-jitter                                        모의 값 흔들림 없음 (설계 값 그대로)
          --render-screens DIR [--render-size 2194x1186,1097x1186] [--render-scale 1.75] [--render-gpus 1,2]
          --smoke-test DIR
        """;

    public static AppOptions Parse(IReadOnlyList<string> args)
    {
        var options = new AppOptions();
        var errors = new List<string>();
        var mockStateGiven = false;
        var mockGpusGiven = false;
        bool? sourceReal = null;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            string? Next()
            {
                if (i + 1 < args.Count)
                {
                    return args[++i];
                }

                errors.Add($"{arg} 다음에 값이 필요합니다.");
                return null;
            }

            switch (arg.ToLowerInvariant())
            {
                case "--tab":
                    options = Next() is { } tab && TryTab(tab, out var t) ? options with { Tab = t, TabGiven = true } : Fail(options, errors, arg);
                    break;
                case "--layout":
                    options = Next()?.ToLowerInvariant() switch
                    {
                        "viewer" => options with { Layout = WindowLayout.Viewer, LayoutGiven = true },
                        "full" => options with { Layout = WindowLayout.Full, LayoutGiven = true },
                        "half" => options with { Layout = WindowLayout.Half, LayoutGiven = true },
                        _ => Fail(options, errors, arg),
                    };
                    break;
                case "--mock-gpus":
                    mockGpusGiven = true;
                    options = Next() is { } gpus && int.TryParse(gpus, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var g)
                                                 && g is >= 1 and <= MockTelemetryProvider.MaxGpus
                        ? options with { MockGpus = g }
                        : Fail(options, errors, arg);
                    break;
                case "--render-gpus":
                    options = Next() is { } list && TryCounts(list, out var counts) ? options with { RenderGpus = counts } : Fail(options, errors, arg);
                    break;
                case "--external-devices":
                    options = Next()?.ToLowerInvariant() switch
                    {
                        "on" => options with { ExternalDevices = true },
                        "off" => options with { ExternalDevices = false },
                        _ => Fail(options, errors, arg),
                    };
                    break;
                case "--settings-dir":
                    options = Next() is { Length: > 0 } settingsDir ? options with { SettingsDir = settingsDir } : Fail(options, errors, arg);
                    break;
                case "--mock-state":
                    mockStateGiven = true;
                    options = Next()?.ToLowerInvariant() switch
                    {
                        "normal" => options with { Preset = MockPreset.Normal },
                        "alert" or "error" => options with { Preset = MockPreset.Alert },
                        "disconnected" => options with { Preset = MockPreset.Disconnected },
                        "loading" => options with { Preset = MockPreset.Loading },
                        "real-like" or "reallike" => options with { Preset = MockPreset.RealLike },
                        _ => Fail(options, errors, arg),
                    };
                    break;
                case "--usb-released":
                    options = options with { UsbReleased = true };
                    break;
                case "--tray":
                case "--minimized":
                    options = options with { StartInTray = true };
                    break;
                case "--no-jitter":
                    options = options with { NoJitter = true };
                    break;
                case "--render-screens":
                    options = Next() is { } dir ? options with { RenderScreensTo = dir, NoJitter = true } : options;
                    break;
                case "--render-size":
                    options = Next() is { } sizes && TrySizes(sizes, out var parsed) ? options with { RenderSizes = parsed } : Fail(options, errors, arg);
                    break;
                case "--render-scale":
                    options = Next() is { } scale && double.TryParse(scale, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s)
                              && s is >= 1 and <= 4
                        ? options with { RenderScale = s }
                        : Fail(options, errors, arg);
                    break;
                case "--smoke-test":
                    options = Next() is { } smoke ? options with { SmokeTestTo = smoke } : options;
                    break;
                case "--source":
                    switch (Next()?.ToLowerInvariant())
                    {
                        case "real":
                            sourceReal = true;
                            break;
                        case "mock":
                            sourceReal = false;
                            break;
                        default:
                            options = Fail(options, errors, arg);
                            break;
                    }

                    break;
                case "--ram-pawnio":
                    options = Next() is { } count && int.TryParse(count, out int modules) && modules is >= 1 and <= 4
                        ? options with { CpuPawnIo = true, RamDimms = modules } : Fail(options, errors, arg);
                    break;
                case "--cpu-pawnio":
                    options = options with { CpuPawnIo = true };
                    break;
                case "--hwinfo-url":
                    options = Next() is { } url && (url.Equals("off", StringComparison.OrdinalIgnoreCase)
                                                    || (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsLoopback && u.Port != 8080))
                        ? options with { HwInfoUrl = url }
                        : Fail(options, errors, arg);
                    break;
                case "--probe-real":
                    options = Next() is { } probe ? options with { ProbeRealTo = probe } : options;
                    break;
                case "--soak-log":
                    options = Next() is { } soak ? options with { SoakLog = soak } : options;
                    break;
                case "--probe-seconds":
                    options = Next() is { } secs && int.TryParse(secs, out var n) && n is >= 3 and <= 600 ? options with { ProbeSeconds = n } : Fail(options, errors, arg);
                    break;
                default:
                    errors.Add($"알 수 없는 옵션: {arg}");
                    break;
            }
        }

        // real data is the default; the developer runs (screens, smoke test, a mock state) imply the mock unless real is asked for
        var explicitReal = sourceReal == true || options.ProbeRealTo is not null;
        var mockImplied = options.SmokeTestTo is not null || options.RenderScreensTo is not null || mockStateGiven || options.UsbReleased || mockGpusGiven;
        options = options with { RealData = explicitReal || (sourceReal is null && !mockImplied) };
        if (explicitReal)
        {
            // IRON-05 re-audit: device states that only the mock can simulate are refused, never shown as facts of real data
            if (options.UsbReleased)
            {
                errors.Add(MockOnlyInRealMode("--usb-released", "실측 모드에서 IRON은 WireView USB 포트를 열지 않으므로 해제 상태가 없습니다."));
            }

            if (mockStateGiven)
            {
                errors.Add(MockOnlyInRealMode("--mock-state", "실측 모드의 장치 상태는 실제 읽기 결과로만 정해집니다."));
            }

            if (mockGpusGiven)
            {
                errors.Add(MockOnlyInRealMode("--mock-gpus", "실측 모드의 GPU 개수는 NVML이 보고한 개수입니다."));
            }
        }

        if (options.CpuPawnIo)
        {
            if (!options.RealData || mockImplied || options.ProbeRealTo is not null || options.ExternalDevicesOverride == true)
            {
                errors.Add("--cpu-pawnio는 외부 장치 검색을 끈 실측 창에서만 사용할 수 있습니다.");
            }
            options = options with { HwInfoUrl = "off", ExternalDevices = false };
        }
        return options with { Errors = errors };
    }

    public static string MockOnlyInRealMode(string option, string why) =>
        $"{option}는 모의 전용 옵션이라 --source real / --probe-real과 함께 쓸 수 없습니다. {why}";

    public static bool TryTab(string text, out IronTab tab)
    {
        tab = text.ToLowerInvariant() switch
        {
            "overview" => IronTab.Overview,
            "processes" => IronTab.Processes,
            "power" => IronTab.Power,
            "devices" => IronTab.Devices,
            "settings" => IronTab.Settings,
            _ => (IronTab)(-1),
        };
        return Enum.IsDefined(tab);
    }

    private static bool TrySizes(string text, out IReadOnlyList<(double, double)> sizes)
    {
        var list = new List<(double, double)>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var wh = part.Split('x', 'X');
            if (wh.Length != 2 || !double.TryParse(wh[0], System.Globalization.CultureInfo.InvariantCulture, out var w)
                || !double.TryParse(wh[1], System.Globalization.CultureInfo.InvariantCulture, out var h) || w is < 320 or > 10000 || h is < 240 or > 10000)
            {
                sizes = [];
                return false;
            }

            list.Add((w, h));
        }

        sizes = list;
        return list.Count > 0;
    }

    private static bool TryCounts(string text, out IReadOnlyList<int> counts)
    {
        var list = new List<int>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
                || n is < 1 or > MockTelemetryProvider.MaxGpus)
            {
                counts = [];
                return false;
            }

            if (!list.Contains(n))
            {
                list.Add(n);
            }
        }

        counts = list;
        return list.Count > 0;
    }

    private static AppOptions Fail(AppOptions options, List<string> errors, string arg)
    {
        errors.Add($"{arg} 값이 올바르지 않습니다.");
        return options;
    }
}

/// <summary>Delayed actions on the UI thread (a dispatcher timer in the app, a manual clock in tests).</summary>
public interface IUiScheduler
{
    DateTimeOffset Now { get; }

    IDisposable Schedule(TimeSpan delay, Action action);
}
