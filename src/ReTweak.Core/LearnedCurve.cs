namespace ReTweak.Core;

/// <summary>
/// One activity's fan curve for Auto (Curve style): fan % on 10 temperatures of Auto's input, learned from steady
/// stretches (docs/superpowers/specs/2026-11-09-learned-fan-curve-design.md). No I/O, no clock: the caller decides when a
/// stretch was steady enough to learn from.
/// </summary>
public sealed class LearnedCurve
{
    /// <summary>10 points evenly from 45 °C to <paramref name="topC"/> (72 gives 45, 48 ... 72).</summary>
    public static double[] Spread(double topC) => [.. Enumerable.Range(0, 10).Select(i => Math.Round(45 + i * (topC - 45) / 9, 3))];
    /// <summary>Rising steadily, no flat run at the bottom and no jump at the top (the user's pick, 2026-11-09).</summary>
    public static IReadOnlyList<double> StartPercents { get; } = [30, 33, 37, 42, 48, 55, 63, 72, 86, 100];

    /// <summary>Under target by more than this, the curve goes down; over by more than <see cref="OverC"/>, up.</summary>
    public const double UnderC = 2, OverC = 1;
    public const double StepDownPercent = 2, StepUpPercent = 3;

    private readonly double[] _p = new double[10];
    private int _min, _max;
    private double[] _temps;

    /// <param name="maxPercent">The last point's speed, and the cap under it (the top point's fan %, within the fans' range).</param>
    public LearnedCurve(int minPercent, int maxPercent, double topC = 72)
    {
        (_min, _max, _temps) = (minPercent, maxPercent, Spread(topC));
        Reset();
    }

    public IReadOnlyList<double> Temps => _temps;

    /// <summary>A new top point: the 10 values keep their shape on the new spacing, pulled under a lower top speed.</summary>
    public void Reshape(int maxPercent, double topC)
    {
        (_max, _temps) = (Math.Max(_min, maxPercent), Spread(topC));
        Tidy(up: true);
    }

    public IReadOnlyList<double> Percents => _p;

    public void Reset()
    {
        for (int i = 0; i < _p.Length; i++) _p[i] = StartPercents[i];
        Tidy(up: true);
    }

    public double PercentAt(double tempC) => PercentAt(_p, tempC, _temps);

    /// <summary>Fan % on these 10 points at <paramref name="tempC"/>: linear between them, flat beyond the ends. The dashboard
    /// uses it on the status's copy of the curve, so its dot sits where the controller's curve is.</summary>
    public static double PercentAt(IReadOnlyList<double> points, double tempC, IReadOnlyList<double> temps)
    {
        var t = temps; // the curve's own: a 72 °C fallback gave the wrong fan % for any other top
        if (tempC <= t[0]) return points[0];
        if (tempC >= t[^1]) return points[^1];
        int i = 0;
        while (t[i + 1] < tempC) i++;
        double f = (tempC - t[i]) / (t[i + 1] - t[i]);
        return points[i] + f * (points[i + 1] - points[i]);
    }

    /// <summary>
    /// One tuning step from a steady stretch averaging <paramref name="avgTempC"/>: the two points around it move the full
    /// step and each further one half its inner neighbour's; the last point (100 %) never moves. The step, or null when
    /// the average was inside the band and nothing moved.
    /// </summary>
    public double? Learn(double avgTempC, double targetC)
    {
        double step = avgTempC < targetC - UnderC ? -StepDownPercent : avgTempC > targetC + OverC ? StepUpPercent : 0;
        if (step == 0) return null;
        int last = _p.Length - 1;
        int lo = 0;
        while (lo + 1 < _temps.Length && _temps[lo + 1] <= avgTempC) lo++;
        // Below 45 °C the first point is the nearest; past the last-but-one, that one (the top is pinned).
        int hi = avgTempC < _temps[0] ? 0 : Math.Min(lo + 1, last - 1);
        lo = Math.Min(lo, last - 1);
        for (int i = 0; i < last; i++)
        {
            int distance = i < lo ? lo - i : i > hi ? i - hi : 0;
            _p[i] += step * Math.Pow(0.5, distance);
        }
        Tidy(up: step > 0);
        return step;
    }

    /// <summary>
    /// Takes a saved curve, brought into this card's range and order: one saved with another floor or ceiling was refused
    /// whole and the next save wrote the start over it (review, 2026-11-09). False (points kept) only for a wrong count
    /// or a non-number.
    /// </summary>
    public bool Load(IReadOnlyList<double>? saved)
    {
        if (saved is not { Count: 10 } || saved.Any(p => !double.IsFinite(p))) return false;
        for (int i = 0; i < _p.Length; i++) _p[i] = saved[i];
        Tidy(up: true);
        return true;
    }

    /// <summary>In range, never falling, the last at the maximum. Repaired in the direction of the step just taken.</summary>
    private void Tidy(bool up)
    {
        for (int i = 0; i < _p.Length; i++) _p[i] = Math.Clamp(_p[i], _min, _max);
        _p[^1] = _max;
        if (up) for (int i = 1; i < _p.Length; i++) _p[i] = Math.Max(_p[i], _p[i - 1]);
        else for (int i = _p.Length - 2; i >= 0; i--) _p[i] = Math.Min(_p[i], _p[i + 1]);
    }
}

/// <summary>
/// Curve style's tuning window, beside the curve it teaches: Auto's input smoothed over <see cref="SmoothSeconds"/>, and
/// the steady stretch so far. A full <see cref="WindowSeconds"/> with nothing blocking it moves the curve one step.
/// </summary>
public sealed class CurveTuner
{
    /// <summary>Curve style: Auto's input smoothed over this long, so steady load gives steady fans (spec, 2026-11-09).</summary>
    public const double SmoothSeconds = 15;
    public const double WindowSeconds = 180;
    private double? _inputC;
    private ActivityKind? _activity;
    private string? _game;
    private int _ticks;
    private double _seconds, _tempSum, _powerSum;
    private double? _powerSmooth; // power over 15 s: per second, a game's swings reset nearly every window (1 in 5 h, log 2026-11-09)

    /// <summary>How long the window has run so far (whole seconds).</summary>
    public int Seconds => (int)_seconds;

    /// <summary>The curve's input and window start again: after a gap, a reset, a new scale or another mode.</summary>
    public void Restart() { (_inputC, _powerSmooth, _riseSeconds) = (null, null, 0); ResetWindow(null); }

    private void ResetWindow(ActivityKind? activity, string? game = null) =>
        (_activity, _game, _ticks, _seconds, _tempSum, _powerSum) = (activity, game, 0, 0, 0, 0);

    /// <summary>
    /// A rise this far above the average, lasting <see cref="SnapAfterSeconds"/>, jumps it to the reading: FurMark took the
    /// hotspot 42 -> 67 °C in a second while the average read 47, and the fans took 20 s to reach 59 % with the card over its
    /// target (log, 2026-11-25 21:03). Roblox's bursts move it ~6 °C and stay smoothed; a fall always does.
    /// </summary>
    public const double SnapUpC = 8;
    /// <summary>
    /// How long a <see cref="SnapUpC"/> rise must last: snapping at once, local AI's few-second 45-300 W bursts (llama-server)
    /// jumped the fans up and let them ramp down, 9 changes a minute and up to 42 (log, 2026-11-26).
    /// </summary>
    public const double SnapAfterSeconds = 5;
    private double _riseSeconds;

    /// <summary>This tick's input averaged over <see cref="SmoothSeconds"/> (or the reading, on a lasting rise of
    /// <see cref="SnapUpC"/>); a non-number drops the average (null).</summary>
    public double? Smooth(double rawC, double dt)
    {
        if (!double.IsFinite(rawC)) { _riseSeconds = 0; return _inputC = null; }
        _riseSeconds = _inputC is double avg && rawC - avg >= SnapUpC ? _riseSeconds + dt : 0;
        if (_riseSeconds >= SnapAfterSeconds) { _riseSeconds = 0; return _inputC = rawC; }
        return _inputC = Ema.Next(_inputC, rawC, dt, SmoothSeconds);
    }

    /// <summary>
    /// One tick of <paramref name="activity"/>'s window. <paramref name="why"/>: what keeps this tick from counting (null: it
    /// counts). Returns that reason, or "activity changed" / "unsteady power" found here, and the decision once a full window
    /// taught <paramref name="curve"/> (null otherwise).
    /// </summary>
    public (string? Why, CurveDecision? Decision) Step(LearnedCurve curve, ActivityKind activity, double inputC, double targetC,
                                                        string? why, double power, double dt, string? game = null)
    {
        double powerSmooth = Ema.Next(_powerSmooth, power, dt, SmoothSeconds);
        _powerSmooth = powerSmooth;
        bool changed = _activity != activity || !string.Equals(_game, game, StringComparison.OrdinalIgnoreCase);
        if (changed && _activity is not null) why ??= "activity changed";
        // Steady: the 15 s power within 5 % of the window's mean, and at least 1 % of the limit (4 W) at idle.
        else if (!changed && why is null && _ticks > 0
                 && Math.Abs(powerSmooth - _powerSum / _ticks) > Math.Max(0.05 * (_powerSum / _ticks), 0.01))
            why = "unsteady power";
        if (changed || why is not null) ResetWindow(activity, game);
        if (why is not null) return (why, null);
        (_ticks, _seconds, _tempSum, _powerSum) = (_ticks + 1, _seconds + dt, _tempSum + inputC, _powerSum + powerSmooth);
        if (_seconds < WindowSeconds) return (null, null);
        double avg = _tempSum / _ticks;
        double[] before = [.. curve.Percents];
        double? step = curve.Learn(avg, targetC);
        ResetWindow(activity, game);
        return (null, new CurveDecision(activity, avg, targetC, step, before, [.. curve.Percents], game));
    }
}

/// <summary>One Curve-style tick, for the curve minute and the debug log. <see cref="Blocked"/>: why it couldn't learn.</summary>
public readonly record struct CurveTick(ActivityKind Activity, double TargetC, double InputC, double DemandPercent, bool Held,
                                        string? Limit, double? LimitPercent, int WindowSeconds, string? Blocked, string? Game = null);

/// <summary>The end of a full tuning window: <see cref="Step"/> null when the average was in the band (kept).</summary>
public readonly record struct CurveDecision(ActivityKind Activity, double AvgC, double TargetC, double? Step, double[] Before, double[] After,
                                            string? Game = null);

/// <summary>A curve's name in the logs and fan-curves.json: the activity, or "game:" and the program for a game's own.</summary>
public static class CurveName
{
    public const string GamePrefix = "game:";
    public static string Of(ActivityKind activity, string? game) => game is null ? activity.ToString() : GamePrefix + game;
}
