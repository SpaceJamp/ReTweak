namespace ReTweak.Core;

/// <summary>
/// One activity's fan curve for Auto (Curve style): fan % on 10 temperatures of Auto's input, learned from steady
/// stretches (docs/superpowers/specs/2026-11-09-learned-fan-curve-design.md). No I/O, no clock: the caller decides when a
/// stretch was steady enough to learn from.
/// </summary>
public sealed class LearnedCurve
{
    public static IReadOnlyList<double> TempsC { get; } = [45, 48, 51, 54, 57, 60, 63, 66, 69, 72];
    /// <summary>Rising steadily, no flat run at the bottom and no jump at the top (the user's pick, 2026-11-09).</summary>
    public static IReadOnlyList<double> StartPercents { get; } = [30, 33, 37, 42, 48, 55, 63, 72, 86, 100];

    /// <summary>Under target by more than this, the curve goes down; over by more than <see cref="OverC"/>, up.</summary>
    public const double UnderC = 2, OverC = 1;
    public const double StepDownPercent = 2, StepUpPercent = 3;

    private readonly double[] _p = new double[10];
    private readonly int _min, _max;

    public LearnedCurve(int minPercent, int maxPercent)
    {
        (_min, _max) = (minPercent, maxPercent);
        Reset();
    }

    public IReadOnlyList<double> Percents => _p;

    public void Reset()
    {
        for (int i = 0; i < _p.Length; i++) _p[i] = StartPercents[i];
        Tidy(up: true);
    }

    public double PercentAt(double tempC) => PercentAt(_p, tempC);

    /// <summary>Fan % on these 10 points at <paramref name="tempC"/>: linear between them, flat beyond the ends. The dashboard
    /// uses it on the status's copy of the curve, so its dot sits where the controller's curve is.</summary>
    public static double PercentAt(IReadOnlyList<double> points, double tempC)
    {
        if (tempC <= TempsC[0]) return points[0];
        if (tempC >= TempsC[^1]) return points[^1];
        int i = 0;
        while (TempsC[i + 1] < tempC) i++;
        double f = (tempC - TempsC[i]) / (TempsC[i + 1] - TempsC[i]);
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
        while (lo + 1 < TempsC.Count && TempsC[lo + 1] <= avgTempC) lo++;
        // Below 45 °C the first point is the nearest; from 69 °C the 69 °C point (72 °C is pinned).
        int hi = avgTempC < TempsC[0] ? 0 : Math.Min(lo + 1, last - 1);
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

/// <summary>One Curve-style tick, for the curve minute and the debug log. <see cref="Blocked"/>: why it couldn't learn.</summary>
public readonly record struct CurveTick(ActivityKind Activity, double TargetC, double InputC, double DemandPercent, bool Held,
                                        string? Limit, double? LimitPercent, int WindowSeconds, string? Blocked);

/// <summary>The end of a full tuning window: <see cref="Step"/> null when the average was in the band (kept).</summary>
public readonly record struct CurveDecision(ActivityKind Activity, double AvgC, double TargetC, double? Step, double[] Before, double[] After);
