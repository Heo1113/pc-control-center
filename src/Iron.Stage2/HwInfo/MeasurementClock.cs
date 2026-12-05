namespace Iron.Stage2.HwInfo;

/// <summary>What one HWiNFO response's measurement time meant for the clock.</summary>
public enum ClockVerdict
{
    /// <summary>RS ≤ TS ≤ RE broken or no timestamp: dropped, nothing changes.</summary>
    Invalid,

    /// <summary>A measurement newer than the last confirmed one.</summary>
    New,

    /// <summary>The same measurement again (normal: IRON polls faster than HWiNFO updates; frozen if it lasts).</summary>
    Repeat,

    /// <summary>Older than the last confirmed measurement and not (yet) a confirmed restart: dropped.</summary>
    Behind,

    /// <summary>A new HWiNFO sensor generation was confirmed (restart): the clock follows the new series from here.</summary>
    Restarted,
}

/// <summary>
/// HWiNFO's own measurement clock as IRON follows it (IRON-01 re-audit). Pure: no I/O, the caller passes its monotonic time.
/// <list type="bullet">
/// <item>Only a measurement time newer than the last confirmed one is a new measurement; HTTP errors, timeouts, reconnects
/// and SDB reloads never touch this clock, so a frozen time stays frozen across them (the caller simply does not call
/// <see cref="Observe"/> for a failed request).</item>
/// <item>A step back is not a restart by itself: the older series must show <see cref="RestartConfirmations"/> distinct,
/// increasing measurement times in a row (HWiNFO really running again on a new clock), or one step back must coincide with a
/// changed sensor list (<see cref="SensorListChanged"/>, two independent signals). Until then the older frames are dropped
/// and the frozen time keeps counting.</item>
/// </list>
/// </summary>
public sealed class MeasurementClock
{
    /// <summary>Distinct increasing times of an older series needed to accept it as a restarted HWiNFO.</summary>
    public const int RestartConfirmations = 3;

    private readonly List<double> _behind = [];
    private bool _sensorListChanged;

    /// <summary>Last confirmed HWiNFO measurement time ("Timestamp ms"), null before the first.</summary>
    public double? LastMs { get; private set; }

    /// <summary>The caller's monotonic time when <see cref="LastMs"/> last advanced.</summary>
    public double AdvancedAt { get; private set; }

    /// <summary>Counts confirmed HWiNFO sensor generations (starts at 0; +1 on a confirmed restart).</summary>
    public int Generation { get; private set; }

    /// <summary>Counts distinct confirmed measurements over the whole run (never goes back, also across generations).</summary>
    public long Sequence { get; private set; }

    /// <summary>The SDB read after a reconnect differs from the previous one: the next step back is a restart at once.</summary>
    public void SensorListChanged() => _sensorListChanged = true;

    public ClockVerdict Observe(double? measuredMs, bool ordered, double now)
    {
        if (!ordered || measuredMs is not double ts)
        {
            return ClockVerdict.Invalid; // a broken frame neither advances nor confirms anything
        }

        if (LastMs is not double last || ts > last)
        {
            _behind.Clear();
            _sensorListChanged = false;
            LastMs = ts;
            AdvancedAt = now;
            Sequence++;
            return ClockVerdict.New;
        }

        if (ts == last)
        {
            _behind.Clear();
            return ClockVerdict.Repeat;
        }

        // older than the confirmed time: a glitch, a stale cache or a restarted HWiNFO — only the evidence decides
        if (_behind.Count == 0 || ts > _behind[^1])
        {
            _behind.Add(ts);
        }
        else if (ts < _behind[^1])
        {
            _behind.Clear(); // the older series itself went back: start collecting again
            _behind.Add(ts);
        }

        if (_behind.Count >= RestartConfirmations || _sensorListChanged)
        {
            _behind.Clear();
            _sensorListChanged = false;
            Generation++;
            LastMs = ts;
            AdvancedAt = now;
            Sequence++;
            return ClockVerdict.Restarted;
        }

        return ClockVerdict.Behind;
    }
}

/// <summary>
/// The WireView pin readings of consecutive HWiNFO measurements (IRON-02 re-audit), kept by the provider on every measurement
/// it sees, not by the UI timer. A measurement joins the run only if it follows the previous one without a gap: same
/// generation, all six pins, and a measurement-time step no longer than 1.5 × HWiNFO's own update period as observed (the
/// shortest of the recent steps). While the period is not known yet (fewer than two steps seen) continuity cannot be shown,
/// so every measurement starts a new run (conservative: the warning needs proven consecutive readings). A failed request,
/// a frozen or invalid response, a restart and an incomplete pin set end the run.
/// </summary>
public sealed class PinRun
{
    private const int Keep = 3;
    private const int StepsKept = 8;
    private readonly List<IReadOnlyList<double>> _run = [];
    private readonly Queue<double> _steps = new();
    private double? _lastMs;
    private int _generation = -1;

    /// <summary>The run, oldest first (at most three measurements).</summary>
    public IReadOnlyList<IReadOnlyList<double>> Current => [.. _run];

    /// <summary>HWiNFO's update period as observed (shortest recent step), null until two steps were seen.</summary>
    public double? PeriodMs => _steps.Count >= 2 ? _steps.Min() : null;

    /// <summary>A new measurement (call once per <see cref="ClockVerdict.New"/> or <see cref="ClockVerdict.Restarted"/>).</summary>
    public void Add(double measuredMs, int generation, IReadOnlyList<double>? completePins, double maxStepMs)
    {
        var period = PeriodMs; // the period known before this step
        var contiguous = false;
        if (generation == _generation && _lastMs is double prev)
        {
            var step = measuredMs - prev;
            contiguous = period is double p && step <= p * 1.5 && step <= maxStepMs;
            if (step > 0)
            {
                _steps.Enqueue(step);
                if (_steps.Count > StepsKept)
                {
                    _steps.Dequeue();
                }
            }
        }
        else if (generation != _generation)
        {
            _steps.Clear(); // a new HWiNFO may run with another update period
        }

        _generation = generation;
        _lastMs = measuredMs;
        if (completePins is null)
        {
            _run.Clear();
            return;
        }

        if (!contiguous)
        {
            _run.Clear();
        }

        _run.Add(completePins);
        if (_run.Count > Keep)
        {
            _run.RemoveAt(0);
        }
    }

    /// <summary>Something between two measurements is unknown (a failed request, frozen or dropped responses): end the run.</summary>
    public void Break()
    {
        _run.Clear();
        _lastMs = null; // the next measurement cannot be shown to follow the last one
    }
}
