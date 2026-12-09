namespace Iron.App.Presentation;

/// <summary>How a WireView pin is drawn.</summary>
public enum PinLevel
{
    /// <summary>No telemetry (USB released, not connected): neutral, no warning color left behind.</summary>
    Inactive,
    Normal,

    /// <summary>At least 72 % of the UI threshold (amber, approaching).</summary>
    Approaching,

    /// <summary>At or above the UI threshold (red).</summary>
    Over,
}

/// <summary>
/// The two UI warnings of IRON, kept fully apart (independent review): the GPU temperature warning (NVML, per GPU,
/// immediate) and the WireView pin current warning (connector, latched only after three consecutive readings above the
/// threshold — the device protocol has no CRC). Releasing the WireView USB port or losing WireView clears only the pin
/// warning; it never touches the GPU warning. Both thresholds are UI emphasis only, not the device's own protection.
/// </summary>
public sealed class AlertMonitor
{
    /// <summary>Consecutive readings above the threshold before the pin warning latches (1 Hz → 3 s).</summary>
    public const int PinLatchReadings = 3;

    /// <summary>A pin at this share of the threshold is drawn amber (P4 5.1 A at 7.0 A in the design's alert mockup).</summary>
    public const double ApproachingShare = 0.72;

    private readonly List<bool> _gpuHot = [];
    private int _pinOverReadings;

    public IReadOnlyList<bool> GpuHot => _gpuHot;
    public bool AnyGpuHot => _gpuHot.Contains(true);

    /// <summary>Latched pin warning (drives the LED text "핀 불균형 주의").</summary>
    public bool PinAlert { get; private set; }

    /// <summary>Consecutive readings above the threshold so far (0..3), shown while the warning is being confirmed.</summary>
    public int PinOverReadings => _pinOverReadings;

    public static bool IsHot(double? temperatureC, double thresholdC) => temperatureC is double t && t >= thresholdC;

    public static PinLevel LevelOf(double currentA, double thresholdA, bool active)
        => !active ? PinLevel.Inactive
            : currentA >= thresholdA ? PinLevel.Over
            : currentA >= thresholdA * ApproachingShare ? PinLevel.Approaching
            : PinLevel.Normal;

    /// <summary>GPU temperature warning: re-evaluated on every reading and whenever the threshold changes.</summary>
    public void EvaluateGpus(IReadOnlyList<GpuReading> gpus, double thresholdC)
    {
        _gpuHot.Clear();
        foreach (var gpu in gpus)
        {
            _gpuHot.Add(IsHot(gpu.TemperatureC, thresholdC));
        }
    }

    /// <summary>
    /// Stage 2 pin warning from the provider's run of consecutive HWiNFO measurements (oldest first). The count is the number
    /// of trailing measurements in the run that are over the threshold; three latch the warning. The warning stays latched
    /// while telemetry is present and the newest measurement is still over; it clears on a normal measurement or no telemetry.
    /// An empty run (the provider ended it: a lost or dropped response) sets the count to 0 and never latches; a warning that is
    /// already latched stays on only while <paramref name="latestPins"/> — the last confirmed measurement, all six pins — is
    /// still over the threshold, and clears otherwise. Re-evaluating the same run (a threshold change, a faster UI tick) gives
    /// the same answer: nothing is counted per tick.
    /// </summary>
    public void EvaluatePinRun(IReadOnlyList<IReadOnlyList<double>>? run, double thresholdA, IReadOnlyList<double>? latestPins = null)
    {
        if (run is null)
        {
            ResetPins();
            return;
        }

        if (run.Count == 0 || run[^1].Count == 0)
        {
            _pinOverReadings = 0;
            PinAlert = PinAlert && latestPins is { Count: 6 } && latestPins.Any(a => a >= thresholdA);
            return;
        }

        var trailing = 0;
        for (var i = run.Count - 1; i >= 0 && run[i].Count > 0 && run[i].Any(a => a >= thresholdA); i--)
        {
            trailing++;
        }

        if (trailing == 0)
        {
            ResetPins();
            return;
        }

        _pinOverReadings = Math.Min(PinLatchReadings, trailing);
        if (_pinOverReadings >= PinLatchReadings)
        {
            PinAlert = true;
        }
    }

    /// <summary>
    /// One reading without a provider run (simulation, hand-made frames): <paramref name="step"/> says whether it follows the
    /// last counted one. Same = the same measurement again (never advances), Next = the next one (advances), Restart = the
    /// continuity is unknown (the count starts again at this reading).
    /// </summary>
    public void AddPinReading(IReadOnlyList<double>? pins, double thresholdA, PinStep step)
    {
        if (pins is null || pins.Count == 0)
        {
            ResetPins();
            return;
        }

        if (!pins.Any(a => a >= thresholdA))
        {
            _pinOverReadings = 0;
            PinAlert = false;
            return;
        }

        _pinOverReadings = step switch
        {
            PinStep.Next => Math.Min(PinLatchReadings, _pinOverReadings + 1),
            PinStep.Restart => 1,
            _ => _pinOverReadings,
        };
        if (_pinOverReadings >= PinLatchReadings)
        {
            PinAlert = true;
        }
    }

    public void ResetPins()
    {
        _pinOverReadings = 0;
        PinAlert = false;
    }
}

/// <summary>How a reading relates to the last counted one (pin warning without a provider run).</summary>
public enum PinStep
{
    Same,
    Next,
    Restart,
}

public enum StatusKind
{
    Online,
    Alert,
    Disconnected,
    Loading,
}

/// <param name="ShortText">The same state in fewer words, for windows narrower than 960 DIP.</param>
public sealed record StatusInfo(StatusKind Kind, string Text, string ShortText);

public static class StatusRules
{
    public const string OnlineText = "정상";
    public const string PinText = "핀 불균형 주의";
    public const string GpuText = "GPU 온도 주의";
    public const string BothText = "핀 불균형 · GPU 온도 주의";
    public const string DisconnectedText = "GPU 미연결";
    public const string DisconnectedShortText = "미연결";
    public const string LoadingText = "센서 초기화 중...";

    /// <summary>
    /// The LED: loading, then disconnected, then any warning, then online. <paramref name="pinAlert"/> is the WireView pin warning
    /// only while external devices are shown (the shell passes false otherwise).
    /// </summary>
    public static StatusInfo For(SensorPhase phase, bool anyGpuHot, bool pinAlert) => phase switch
    {
        SensorPhase.Initializing => new(StatusKind.Loading, LoadingText, "초기화 중..."),
        SensorPhase.NoDevice => new(StatusKind.Disconnected, DisconnectedText, DisconnectedShortText),
        _ when pinAlert && anyGpuHot => new(StatusKind.Alert, BothText, "핀 · 온도 주의"),
        _ when pinAlert => new(StatusKind.Alert, PinText, "핀 주의"),
        _ when anyGpuHot => new(StatusKind.Alert, GpuText, "온도 주의"),
        _ => new(StatusKind.Online, OnlineText, OnlineText),
    };
}
