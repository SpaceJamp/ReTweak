namespace ReTweak.Core;

/// <summary>A saved <see cref="ThermalModel"/>: a, g0, g1; the fit's 3×3 covariance, row by row; the room; the readings so far; the fan curve it was fitted with.</summary>
public sealed record ThermalModelState(double[] Parameters, double[] Covariance, double RoomC, int Samples, double FanExponent = 1);

/// <summary>
/// How far the model's steady temperature (at the minute's power and fan) sits from the real minute average, over the
/// last <see cref="Minutes"/> steady minutes. A minute whose temperature climbed or fell isn't steady, and the model
/// predicts where it settles, not where it passes through, so those are left out.
/// </summary>
public sealed class ModelAccuracy
{
    public const int Minutes = 30;
    public const double SteadySpreadC = 2; // a minute whose peak sits within this of its average counts as steady
    private readonly Queue<double> _errors = new();

    /// <summary>Forgets every minute (the model they judged was reset).</summary>
    public void Clear() => _errors.Clear();

    /// <summary>One model minute. Ignored when it wasn't steady or something is missing.</summary>
    public void Add(double? predictedC, double? averageC, double? maxC)
    {
        if (predictedC is not double p || averageC is not double avg || maxC is not double max || max - avg > SteadySpreadC) return;
        _errors.Enqueue(p - avg);
        if (_errors.Count > Minutes) _errors.Dequeue();
    }

    public int Count => _errors.Count;
    /// <summary>The average gap regardless of side (°C), null with fewer than 5 minutes.</summary>
    public double? MeanAbsC => _errors.Count < 5 ? null : _errors.Average(Math.Abs);
    /// <summary>Above 0: the model reads warmer than the card; below 0: cooler.</summary>
    public double? BiasC => _errors.Count < 5 ? null : _errors.Average();
}

/// <summary>
/// A small physical model of this card in its case, learned while Auto runs. One heat store; power heats it and the air
/// takes heat away in proportion to how far it sits above the room, more with more fan:
///   dT/dt = a·P − (g0 + g1·f^FanExponent)·(T − Ta)
/// with P the power fraction, T the temperature, f the fan fraction and Ta the room (the air the card breathes). For a
/// known Ta and a fixed exponent that's linear in a, g0, g1, so recursive least squares fits them one reading at a time; old readings fade
/// (Forget), so it follows dust and case changes. Ta is learned alongside, slowly, from what the fit can't explain.
/// Solving dT/dt = 0 gives the fan that holds any target at any power, which the airflow table (one curve, learned at
/// whatever target was running) can't.
/// Five free coefficients (the same physics, multiplied out) didn't work: Auto holds the temperature nearly constant, so
/// "fan" and "fan × temperature" moved together and the fit gave the fan the wrong sign (simulation, 2026-10-29).
/// </summary>
public sealed class ThermalModel
{
    private const int N = 3;
    private const double Forget = 0.998;   // a reading's weight halves in ~6 minutes
    private const double MaxTrace = 1e6;   // forgetting with steady readings inflates P; cap it instead of letting it blow up
    private const double RoomStep = 0.002; // share of the room error moved per reading: a time constant of ~8 minutes
    public const int MinSamples = 180;     // three minutes before the model may steer
    // Fans cool less than in proportion at the low end. Fixed, not learned: 7.8 h of an RTX 5080's logs (2026-11-05) gave
    // 1.36-1.52 in 7 of 8 held-out fits, but 88 % of it sat at 30 % fan, too little for the live fit to find it.
    public const double FanExponent = 1.5;

    private readonly double[] _theta = [1, 0.01, 0.05]; // a, g0, g1: a mild start, replaced by the data within minutes
    private readonly double[,] _p = new double[N, N];

    public int Samples { get; private set; }
    /// <summary>The room temperature the model has settled on (°C).</summary>
    public double RoomC { get; private set; } = 25;
    /// <summary>a (°C/s at full power), g0 and g1 (1/s): heating, passive cooling, cooling per unit of fan.</summary>
    public IReadOnlyList<double> Parameters => _theta;

    public ThermalModel() => Reset();

    /// <summary>Back to the start: nothing learned, not trusted until <see cref="MinSamples"/> new readings.</summary>
    public void Reset()
    {
        (_theta[0], _theta[1], _theta[2]) = (1, 0.01, 0.05);
        Array.Clear(_p);
        for (int i = 0; i < N; i++) _p[i, i] = 100;
        (RoomC, Samples) = (25, 0);
    }

    private static double Curve(double fan) => Math.Pow(Math.Max(fan, 0), FanExponent);

    private double[] X(double power, double tempC, double fan) => [power, -(tempC - RoomC), -Curve(fan) * (tempC - RoomC)];

    /// <summary>One reading: power fraction, temperature, fan fraction (0-1) and how fast the temperature moved (°C/s).</summary>
    public void Update(double power, double tempC, double fan, double degreesPerSecond)
    {
        if (!double.IsFinite(power) || !double.IsFinite(tempC) || !double.IsFinite(fan) || !double.IsFinite(degreesPerSecond)) return;
        var x = X(power, tempC, fan);
        var px = new double[N];
        for (int i = 0; i < N; i++)
            for (int j = 0; j < N; j++) px[i] += _p[i, j] * x[j];
        double denom = Forget;
        for (int i = 0; i < N; i++) denom += x[i] * px[i];
        double err = degreesPerSecond;
        for (int i = 0; i < N; i++) err -= _theta[i] * x[i];
        double trace = 0;
        for (int i = 0; i < N; i++)
        {
            _theta[i] += px[i] / denom * err;
            for (int j = 0; j < N; j++) _p[i, j] = (_p[i, j] - px[i] * px[j] / denom) / Forget;
            trace += _p[i, i];
        }
        if (trace > MaxTrace)
            for (int i = 0; i < N; i++)
                for (int j = 0; j < N; j++) _p[i, j] *= MaxTrace / trace;
        // Warming the fit can't explain means the room is warmer than assumed (cooling is overestimated), and the other
        // way round: err/cooling is the room error that would explain it, taken a small step at a time so the
        // temperature's noise averages out. Kept within a sane indoor range.
        double cooling = _theta[1] + _theta[2] * Curve(fan);
        if (cooling > 0.001) RoomC = Math.Clamp(RoomC + RoomStep * err / cooling, 10, 45);
        Samples++;
    }

    /// <summary>Everything the model learned, for saving between sessions (AirflowStore.SaveThermal).</summary>
    public ThermalModelState State =>
        new([.. _theta], [.. Enumerable.Range(0, N * N).Select(k => _p[k / N, k % N])], RoomC, Samples, FanExponent);

    /// <summary>
    /// Picks up where a saved session left off. A damaged state (wrong sizes, NaN, ∞, a non-positive diagonal) is ignored
    /// and the model starts fresh: a bad fit must not steer the fans. So is one fitted with another fan curve: its g1 means
    /// something else.
    /// </summary>
    public void Load(ThermalModelState? s)
    {
        if (s?.Parameters is not { Length: N } theta || s.Covariance is not { Length: N * N } p || s.Samples < 0 || s.FanExponent != FanExponent
            || !theta.Concat(p).Append(s.RoomC).All(double.IsFinite) || Enumerable.Range(0, N).Any(i => p[i * N + i] <= 0)) return;
        theta.CopyTo(_theta, 0);
        for (int k = 0; k < N * N; k++) _p[k / N, k % N] = p[k];
        RoomC = Math.Clamp(s.RoomC, 10, 45);
        Samples = s.Samples;
    }

    /// <summary>The model has enough readings and a fit that obeys physics: power heats, fans cool.</summary>
    public bool Trusted => Samples >= MinSamples && _theta[0] > 0 && _theta[1] >= 0 && _theta[2] > 0;

    /// <summary>
    /// Fan % that holds <paramref name="targetC"/> at this power, or null while the model isn't trustworthy: too few
    /// readings, or a fit that breaks physics (power not heating, fans not cooling).
    /// </summary>
    public double? FanFor(double power, double targetC)
    {
        if (!Trusted || targetC <= RoomC + 1) return null;
        double curve = (_theta[0] * power / (targetC - RoomC) - _theta[1]) / _theta[2];
        if (curve <= 0) return 0; // passive cooling alone holds it: no root to take
        double fan = Math.Pow(curve, 1 / FanExponent);
        return double.IsFinite(fan) ? fan * 100 : null;
    }

    /// <summary>Where the temperature settles at this power and fan % (null under the same conditions as FanFor). For the log and checks.</summary>
    public double? SteadyC(double power, double fanPercent)
    {
        if (!Trusted) return null;
        double cooling = _theta[1] + _theta[2] * Curve(fanPercent / 100);
        return cooling > 0 ? RoomC + _theta[0] * power / cooling : null;
    }
}
