namespace ReTweak.Core;

/// <summary>
/// One minute of fan control, summed up for the Info-level log (see <see cref="FanMinute"/>). FanChanges and FanTravel
/// (the % moved, all changes added up) show hunting: 84 changes against 18 in Hellraiser at the same temperature
/// (2026-10-27), which average and maximum alone don't.
/// </summary>
public sealed record FanMinuteSummary(
    string Activity, double? TargetC, int Ticks,
    double? FanAvg, int? FanMax, int? FanMin, int FanChanges, int FanTravel, int DriverTicks, int FailsafeTicks,
    double? CoreAvgC, double? CoreMaxC, double? HotspotAvgC, double? HotspotMaxC, double? AverageAvgC, double? AverageMaxC,
    double? PowerAvgW, double? PowerMaxW,
    IReadOnlyDictionary<string, int>? ClockLimitsPct = null, // share of the minute each reason held the clocks back (%)
    IReadOnlyList<int>? FanRpmAvg = null,                    // each fan's average RPM: one far below the others is failing or blocked
    uint? PcieReplays = null, uint PcieReplaysAdded = 0,     // the card's PCIe retry counter, and how much it rose this minute
    double? EnergyWh = null,                                 // energy the card used this minute (its own counter)
    IReadOnlyList<ProgramShare>? TopPrograms = null,         // the programs using the GPU most this minute
    double? SlotAvgA = null, double? SlotMaxA = null);       // PCIe slot 12 V current (NVIDIA's power monitor), rated 5.5 A

/// <summary>A program's average GPU share (SM %) over a minute. Name null when the process has exited or can't be read.</summary>
public sealed record ProgramShare(string? Name, int Pid, double SmAvg);

/// <summary>
/// Collects the once-a-second fan ticks and hands back a summary once a minute, so a tuning can be checked from the
/// Info log. The Debug log has every tick, but at about 4 MB an hour. Maxima, not samples, so a short surge to 100 %
/// still shows. "Average" is (core + hotspot) / 2, what Auto steers on by default.
/// </summary>
public sealed class FanMinute
{
    public static readonly TimeSpan Length = TimeSpan.FromMinutes(1);

    private TimeSpan? _start;
    private readonly Dictionary<ActivityKind, int> _activities = [];
    private readonly List<int> _fans = [];
    private readonly List<double> _core = [], _hotspot = [], _average = [], _power = [], _slot = [];
    private int _ticks, _driver, _failsafe, _limitTicks;
    private double? _target;
    private readonly Dictionary<string, int> _limits = [];
    private readonly List<long> _rpmSums = [];
    private int _rpmTicks;
    private uint? _replays, _replaysAtStart; // _replays carries over, so a rise across the minute boundary still counts
    private ulong? _energy, _energyAtStart;  // the same for the energy counter
    private readonly Dictionary<int, double> _programs = [];
    private int _programTicks;
    /// <summary>Looks up a program's name by process id (null if gone). Replaceable for the simulation.</summary>
    public Func<int, string?> ProgramName { get; init; } = Interop.Foreground.NameOf;

    /// <summary>Adds one tick; returns the summary when a minute has passed since the first tick of this one.</summary>
    public FanMinuteSummary? Add(TimeSpan now, GpuSnapshot s, FanStatus st, bool failsafe, double? targetC)
    {
        _start ??= now;
        _ticks++;
        _activities[st.Activity] = _activities.GetValueOrDefault(st.Activity) + 1;
        if (st.Percent is int p) _fans.Add(p); else _driver++; // null: the driver has the fans (Driver mode, 0 RPM)
        if (failsafe) _failsafe++;
        if (s.CoreTempC is double c) _core.Add(c);
        if (s.HotspotC is double h) _hotspot.Add(h);
        if (s.CoreTempC is double c2 && s.HotspotC is double h2) _average.Add((c2 + h2) / 2);
        if (s.PowerWatts is double w) _power.Add(w);
        if (s.SlotAmps is double slot) _slot.Add(slot);
        _target = targetC ?? _target;
        if (s.ClockLimitReasons is ulong reasons)
        {
            _limitTicks++;
            foreach (var name in ClockLimits.Names(reasons)) _limits[name] = _limits.GetValueOrDefault(name) + 1;
        }
        if (s.FanRpms is { } rpms)
        {
            while (_rpmSums.Count < rpms.Count) _rpmSums.Add(0);
            for (int i = 0; i < rpms.Count; i++) _rpmSums[i] += rpms[i];
            _rpmTicks++;
        }
        if (s.PcieReplays is uint r)
        {
            _replaysAtStart ??= _replays ?? r;
            _replays = r;
        }
        if (s.EnergyMillijoules is ulong e)
        {
            _energyAtStart ??= _energy ?? e;
            _energy = e;
        }
        if (s.ProgramLoads is { } loads)
        {
            _programTicks++;
            foreach (var (pid, sm) in loads) _programs[pid] = _programs.GetValueOrDefault(pid) + sm;
        }
        if (now - _start < Length) return null;

        static double? Avg(List<double> v) => v.Count > 0 ? Math.Round(v.Average(), 1) : null;
        static double? Max(List<double> v) => v.Count > 0 ? Math.Round(v.Max(), 1) : null;
        var steps = _fans.Zip(_fans.Skip(1), (a, b) => Math.Abs(b - a)).Where(d => d > 0).ToList(); // between written speeds
        var summary = new FanMinuteSummary(
            _activities.MaxBy(a => a.Value).Key.ToString(), _target, _ticks,
            _fans.Count > 0 ? Math.Round(_fans.Average(), 1) : null, _fans.Count > 0 ? _fans.Max() : null, _fans.Count > 0 ? _fans.Min() : null,
            steps.Count, steps.Sum(), _driver, _failsafe,
            Avg(_core), Max(_core), Avg(_hotspot), Max(_hotspot), Avg(_average), Max(_average), Avg(_power), Max(_power),
            _limitTicks > 0 ? _limits.ToDictionary(l => l.Key, l => (int)Math.Round(100.0 * l.Value / _limitTicks)) : null,
            _rpmTicks > 0 ? _rpmSums.Select(sum => (int)Math.Round((double)sum / _rpmTicks)).ToList() : null,
            _replays, _replays is uint end && _replaysAtStart is uint begin && end >= begin ? end - begin : 0,
            // The counter restarts with the driver: a drop means no figure this minute, not a negative one.
            _energy is ulong eEnd && _energyAtStart is ulong eBegin && eEnd >= eBegin ? Math.Round((eEnd - eBegin) / 3.6e6, 2) : null,
            _programTicks > 0
                ? _programs.Select(kv => (Pid: kv.Key, Avg: kv.Value / _programTicks)).Where(x => x.Avg >= 1).OrderByDescending(x => x.Avg).Take(3)
                           .Select(x => new ProgramShare(ProgramName(x.Pid), x.Pid, Math.Round(x.Avg, 1))).ToList()
                : null,
            _slot.Count > 0 ? Math.Round(_slot.Average(), 2) : null, _slot.Count > 0 ? Math.Round(_slot.Max(), 2) : null);
        _start = null;
        _activities.Clear(); _fans.Clear(); _core.Clear(); _hotspot.Clear(); _average.Clear(); _power.Clear(); _slot.Clear();
        _limits.Clear(); _rpmSums.Clear();
        _ticks = _driver = _failsafe = _limitTicks = _rpmTicks = 0;
        _replaysAtStart = null;
        _energyAtStart = null;
        _programs.Clear();
        _programTicks = 0;
        _target = null;
        return summary;
    }
}

/// <summary>
/// Energy the card used since ReTweak started, from its own counter. A driver restart starts the counter again: what was
/// used before it is kept (a reset 2 h into 3 h showed 1 h, review 2026-11-02).
/// </summary>
public sealed class SessionEnergy
{
    private ulong? _first; // the card's energy counter at this session's first reading (mJ)
    private ulong _last;
    private ulong _before; // used before the driver last restarted its counter (mJ)
    private long _startedAt;

    /// <summary>One reading of the counter (mJ; null without one) at <paramref name="nowMs"/> (monotonic, ms).</summary>
    public void Add(ulong? millijoules, long nowMs)
    {
        if (millijoules is not ulong mj) return;
        if (_first is null) (_first, _startedAt) = (mj, nowMs);
        else if (mj < _last)
        {
            _before += _last - _first.Value;
            _first = mj;
        }
        _last = mj;
    }

    /// <summary>Energy used since the first reading (Wh); null when the card has no counter.</summary>
    public double? Wh => _first is ulong first ? (_before + _last - first) / 3.6e6 : null;

    /// <summary>Minutes since the first reading.</summary>
    public double Minutes(long nowMs) => (nowMs - _startedAt) / 60000.0;
}
