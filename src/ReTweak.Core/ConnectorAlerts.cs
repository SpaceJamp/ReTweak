namespace ReTweak.Core;

/// <summary>
/// Evaluates every connector frame. Critical conditions use raw values with a <see cref="AlertOptions.CriticalFrames"/>
/// debounce (2 frames) to reject single glitches; warnings need <see cref="AlertOptions.WarningFrames"/> (3).
/// Trend rules extrapolate the last few seconds to warn before a limit is crossed.
/// Counts in chip frames (~600 ms): call once per new frame, or per read that failed or brought nothing new.
/// </summary>
public sealed class ConnectorAlerts
{
    private readonly AlertEngine _board;
    private readonly Queue<(TimeSpan T, double MinV, double MaxA)> _trend = new();
    private int _readFailures;
    private DateTime _lastFailureUtc = DateTime.MinValue, _firstFailureUtc;
    /// <summary>How long reads must keep failing, as well as how many: 10 at 10 Hz is a second, and the chip goes quiet about
    /// that long going to sleep and again waking, which raised "not responding" twice a sleep (log, 2026-12-04).
    /// Ten seconds: going to sleep took 3.02 s of failures, over the 3 s this was (log, 2026-12-22 11:24).</summary>
    public static readonly TimeSpan FailingFor = TimeSpan.FromSeconds(10);

    internal ConnectorAlerts(AlertEngine board) => _board = board;

    /// <summary>
    /// How long a chip at idle may repeat itself before it counts as frozen. A chip at idle repeats itself for a while: an
    /// RTX 5080 showed gaps of 10-24 s under 120 W (logs, 2026-11-05), and later 60, 65, 66 and 236 s at 13-18 W, each a
    /// false "readings frozen" against the old 60 s allowance (logs, 2026-11-07 to 11-09). Under load the alert's own
    /// StaleAfter (10 s) applies.
    /// </summary>
    public static readonly TimeSpan IdleQuietAllowed = TimeSpan.FromSeconds(300);

    /// <summary>The rail the pins carry, to turn the idle-amps line into board watts.</summary>
    private const double RailVolts = 12;

    /// <summary>
    /// The one staleness rule: the chip published nothing new for <paramref name="quiet"/>. Frozen after
    /// <see cref="AlertOptions.StaleAfter"/> under load, after <see cref="IdleQuietAllowed"/> at idle. The card's own power
    /// says whether it's loaded too (<paramref name="boardWatts"/>): a chip that froze at idle still shows idle amps under a game.
    /// </summary>
    public static bool Frozen(TimeSpan quiet, double lastTotalAmps, double? boardWatts, AlertOptions o)
    {
        bool idle = lastTotalAmps < o.MinLoadAmpsForBalance && !(boardWatts >= o.MinLoadAmpsForBalance * RailVolts);
        return quiet >= o.StaleAfter && (!idle || quiet >= IdleQuietAllowed);
    }

    /// <summary>The board power from the last GPU snapshot (the caller's 1 s loop), for <see cref="Frozen"/>.</summary>
    public double? BoardWatts
    {
        get { double w = Volatile.Read(ref _boardWatts); return double.IsNaN(w) ? null : w; }
        set => Volatile.Write(ref _boardWatts, value ?? double.NaN);
    }
    private double _boardWatts = double.NaN;

    /// <summary>
    /// The pin rule, shared by the alerts and the dashboard's pin bars: each of current, low and high voltage at its level.
    /// </summary>
    public static (AlertSeverity Amps, AlertSeverity Low, AlertSeverity High) PinLevels(PinReading p, AlertOptions o) =>
        (AlertEngine.Level(p.Amps, o.PinWarnAmps, o.PinCriticalAmps),
         p.Volts < o.CriticalLowVolts ? AlertSeverity.Critical : p.Volts < o.WarnLowVolts ? AlertSeverity.Warning : AlertSeverity.None,
         p.Volts > o.WarnHighVolts ? AlertSeverity.Warning : AlertSeverity.None);

    /// <summary>The worst of <see cref="PinLevels"/>: what the pin's alerts would raise if it held.</summary>
    public static AlertSeverity PinLevel(PinReading p, AlertOptions o)
    {
        var (amps, low, high) = PinLevels(p, o);
        return (AlertSeverity)Math.Max((int)amps, Math.Max((int)low, (int)high));
    }

    /// <param name="utcNow">The time of this failure (the wall clock by default, which runs on through sleep).</param>
    public void ReadFailed(DateTime? utcNow = null)
    {
        lock (_board.Lock)
        {
            var o = _board.Options;
            // Failures with sleep between them aren't "in a row": the chip stops answering as the PC goes to sleep and for a
            // read after waking, which raised "not responding" at each wake and cleared it 2 s later (logs, 2026-11-26/28).
            var now = utcNow ?? DateTime.UtcNow;
            if (now - _lastFailureUtc > GpuControl.SleepGap) _readFailures = 0;
            if (_readFailures == 0) _firstFailureUtc = now;
            _lastFailureUtc = now;
            _readFailures++;
            var sev = _readFailures >= o.ReadFailuresForAlert && now - _firstFailureUtc >= FailingFor ? AlertSeverity.Warning : AlertSeverity.None;
            // A connector alert in force can't clear without readings, so a power cut holds: said, not left to guess.
            _board.Update(AlertSource.Sensor, "sensor", sev, "Connector sensor not responding",
                   $"{_readFailures} reads failed in a row; connector alerts and any power cut stay until it reads again", Debounce.Immediate);
        }
    }

    /// <summary>Reads succeed but return the same frame as before, for <paramref name="quiet"/>; the last new one drew <paramref name="lastTotalAmps"/>.</summary>
    public void NoNewData(TimeSpan quiet, double lastTotalAmps)
    {
        lock (_board.Lock)
        {
            var o = _board.Options;
            _readFailures = 0;
            _board.Update(AlertSource.Sensor, "sensor", AlertSeverity.None, "", "", Debounce.Immediate);
            var sev = Frozen(quiet, lastTotalAmps, BoardWatts, o) ? AlertSeverity.Warning : AlertSeverity.None;
            _board.Update(AlertSource.Stale, "stale", sev, "Connector readings frozen",
                   $"No new data from the sensor for {quiet.TotalSeconds:F0} s; values shown may be out of date.", Debounce.Immediate);
        }
    }

    // The second opinion: NVIDIA's own monitor against the chip, over the same seconds. Each reading alone is too noisy (the
    // chip publishes every ~600 ms, NVIDIA's monitor is instant: 2.98 against 2.30 A at idle); 30 s under load averaged
    // 7.31 against 7.28 A on an RTX 5080 (probe, 2026-12-10). The chip also averages over ~4 s, so it follows a jump ~2 s
    // late: a 40 A jump leaves its 60 s average 1.3 A short, under the 2 A margin; over 30 s it was past it (log, 2026-12-21).
    public const int CrossCheckSeconds = 60;
    public const double CrossCheckMinAmps = 10, CrossCheckRatio = 0.15, CrossCheckMinDiffAmps = 2;
    private readonly Queue<(double Chip, double Nvidia)> _cross = new();
    private bool _crossWarned;

    /// <summary>
    /// Once a second with the chip's last frame and NVIDIA's connector current. Under load only (<see cref="CrossCheckMinAmps"/>),
    /// so idle seconds don't clear a warning: raised when <see cref="CrossCheckSeconds"/> loaded seconds in a row
    /// differ by more than 15 % and 2 A; cleared within half of both. A frame with a bad pin is skipped: its total leaves
    /// that pin out, which would look like the sensors disagreeing (the pin has its own "bad read").
    /// </summary>
    public void CrossCheck(ConnectorReading chip, double nvidiaAmps)
    {
        if (!chip.PerPin || chip.Pins.Any(p => !p.Valid)) return;
        double chipAmps = chip.TotalAmps;
        // Both loaded, not either: the chip publishes ~600 ms late, so on a load rising 2 -> 10 A NVIDIA's instant reading
        // let in seconds where the chip still read 4-9 A, and warned 8.7 against 10.8 A, twice in 7 s (log, 2026-12-13 09:54).
        // In a row: python's 5 s bursts pieced together from minutes were all jumps, 11.8 against 13.9 A (log, 2026-12-21 18:04).
        lock (_board.Lock)
        {
            if (Math.Min(chipAmps, nvidiaAmps) < CrossCheckMinAmps) { _cross.Clear(); return; }
            _cross.Enqueue((chipAmps, nvidiaAmps));
            if (_cross.Count > CrossCheckSeconds) _cross.Dequeue();
            if (_cross.Count < CrossCheckSeconds) return;
            double chipAvg = _cross.Average(p => p.Chip), nvidiaAvg = _cross.Average(p => p.Nvidia), diff = Math.Abs(chipAvg - nvidiaAvg);
            double scale = _crossWarned ? 0.5 : 1; // a band, so a gap near the line doesn't raise and clear it every few seconds
            bool apart = diff > CrossCheckMinDiffAmps * scale && diff > CrossCheckRatio * scale * Math.Max(chipAvg, nvidiaAvg);
            _crossWarned = apart;
            _board.Update(AlertSource.Connector, "crosscheck", apart ? AlertSeverity.Warning : AlertSeverity.None,
                          "Connector sensors disagree",
                          $"The ASUS chip reads {chipAvg:F1} A over its six pins, NVIDIA's own sensor {nvidiaAvg:F1} A, over the last " +
                          $"{CrossCheckSeconds} s under load. One of them is misreading: trust neither until they agree again.",
                          Debounce.Immediate);
        }
    }

    /// <summary>The weeks-long trend (<see cref="ConnectorWear.Check"/>): its detail raises a warning, null clears it.</summary>
    public void Wear(string? detail)
    {
        lock (_board.Lock)
            _board.Update(AlertSource.Connector, "wear", detail is null ? AlertSeverity.None : AlertSeverity.Warning,
                          "Connector contact getting worse", detail ?? "", Debounce.Immediate);
    }

    public void Process(ConnectorFrame frame)
    {
        var o = _board.Options;
        var r = frame.Raw;
        var d = new Debounce(o.WarningFrames, o.CriticalFrames, o.ClearFrames);
        lock (_board.Lock)
        {
            _readFailures = 0;
            _board.Update(AlertSource.Sensor, "sensor", AlertSeverity.None, "", "", Debounce.Immediate);
            _board.Update(AlertSource.Stale, "stale", AlertSeverity.None, "", "", Debounce.Immediate);

            if (!r.PerPin) WholeConnector(r, o, d);
            else foreach (var p in r.Pins)
            {
                if (!p.Valid) continue;
                var (amps, low, high) = PinLevels(p, o);
                _board.Update(AlertSource.Connector, $"amps:{p.Pin}", amps, $"Pin {p.Pin} current high",
                       $"{p.Amps:F2} A (rated {ConnectorReading.PinRatedAmps} A)", d, cutsPower: true);
                _board.Update(AlertSource.Connector, $"vlow:{p.Pin}", low, $"Pin {p.Pin} voltage low", $"{p.Volts:F3} V", d, cutsPower: true);
                _board.Update(AlertSource.Connector, $"vhigh:{p.Pin}", high, $"Pin {p.Pin} voltage high", $"{p.Volts:F3} V", d);
            }

            var valid = r.Pins.Where(p => p.Valid).ToList();
            if (valid.Count == 0) return;
            bool loaded = r.PerPin && r.IsLoaded(o.MinLoadAmpsForBalance); // equal shares have no spread or imbalance to judge

            double spread = valid.Max(p => p.Volts) - valid.Min(p => p.Volts);
            var worstV = valid.MinBy(p => p.Volts);
            _board.Update(AlertSource.Connector, "spread", loaded ? AlertEngine.Level(spread, o.WarnSpreadVolts, o.CriticalSpreadVolts) : AlertSeverity.None,
                   "Pin voltages diverging",
                   $"{spread * 1000:F0} mV between pins; pin {worstV.Pin} lowest. Possible poor contact or damaged wire.", d, cutsPower: true);

            var worstA = valid.MaxBy(p => p.Amps);
            _board.Update(AlertSource.Connector, "imbalance", loaded ? AlertEngine.Level(r.Imbalance, o.WarnImbalance, o.CriticalImbalance) : AlertSeverity.None,
                   "Current imbalance between pins",
                   $"Pin {worstA.Pin} carries x{r.Imbalance:F2} the average ({worstA.Amps:F2} A).", d, cutsPower: true);

            EvaluateTrend(frame.Uptime, valid, o);
        }
    }

    /// <summary>
    /// A sensor that reads the whole connector (<see cref="ConnectorReading.WholeConnector"/>): the average pin current
    /// against the pin rating (all six over it), and the voltage. NVIDIA's monitor read 0.16 V under the ASUS chip on the
    /// same connector (RTX 5080, idle; probe 2026-12-10) and isn't calibrated against it elsewhere: its low voltage warns
    /// only past the critical level, and never cuts power.
    /// </summary>
    private void WholeConnector(ConnectorReading r, AlertOptions o, Debounce d)
    {
        var p = r.Pins[0];
        _board.Update(AlertSource.Connector, "amps:all", AlertEngine.Level(p.Amps, o.PinWarnAmps, o.PinCriticalAmps), "Connector current high",
               $"{r.TotalAmps:F1} A in all, {p.Amps:F2} A a pin on average (rated {ConnectorReading.PinRatedAmps} A a pin)", d, cutsPower: true);
        _board.Update(AlertSource.Connector, "vlow:all", p.Volts < o.CriticalLowVolts ? AlertSeverity.Warning : AlertSeverity.None,
               "Connector voltage low", $"{p.Volts:F3} V (NVIDIA's sensor, whole connector)", d);
        _board.Update(AlertSource.Connector, "vhigh:all", p.Volts > o.WarnHighVolts ? AlertSeverity.Warning : AlertSeverity.None,
               "Connector voltage high", $"{p.Volts:F3} V (NVIDIA's sensor, whole connector)", d);
    }

    private void EvaluateTrend(TimeSpan now, List<PinReading> valid, AlertOptions o)
    {
        _trend.Enqueue((now, valid.Min(p => p.Volts), valid.Max(p => p.Amps)));
        while (_trend.Count > 0 && now - _trend.Peek().T > o.TrendWindow) _trend.Dequeue();

        AlertSeverity vSev = AlertSeverity.None, aSev = AlertSeverity.None;
        string vDetail = "", aDetail = "";
        if (_trend.Count >= o.TrendMinFrames)
        {
            var pts = _trend.ToArray();
            double[] x = pts.Select(p => (p.T - pts[0].T).TotalSeconds).ToArray();
            // A trend must still be going in the latest few frames. A normal load step (fast
            // change, then flat) stops moving immediately; a real runaway keeps going.
            int recent = Math.Max(0, x.Length - o.TrendRecentFrames);

            double[] v = pts.Select(p => p.MinV).ToArray();
            double vSlope = Slope(x, v);
            double vRecent = Slope(x[recent..], v[recent..]);
            double vNow = v[^1];
            if (vSlope < -0.02 && vRecent < -0.02 && vNow > o.CriticalLowVolts)
            {
                double rate = -Math.Max(vSlope, vRecent); // the gentler of the two, to avoid over-alarming
                double eta = (vNow - o.CriticalLowVolts) / rate;
                if (eta <= o.TrendHorizon.TotalSeconds)
                {
                    vSev = AlertSeverity.Warning;
                    vDetail = $"Falling {rate * 1000:F0} mV/s; {o.CriticalLowVolts:F2} V in ~{eta:F1} s at this rate.";
                }
            }

            double[] a = pts.Select(p => p.MaxA).ToArray();
            double aSlope = Slope(x, a);
            double aRecent = Slope(x[recent..], a[recent..]);
            double aNow = a[^1];
            if (aSlope > 0.2 && aRecent > 0.2 && aNow < o.PinCriticalAmps)
            {
                double rate = Math.Min(aSlope, aRecent);
                double eta = (o.PinCriticalAmps - aNow) / rate;
                if (eta <= o.TrendHorizon.TotalSeconds)
                {
                    aSev = AlertSeverity.Warning;
                    aDetail = $"Rising {rate:F1} A/s; {o.PinCriticalAmps} A in ~{eta:F1} s at this rate.";
                }
            }
        }
        var d = new Debounce(o.TrendFrames, o.CriticalFrames, o.ClearFrames);
        _board.Update(AlertSource.Connector, "trend:volts", vSev, "Voltage dropping quickly", vDetail, d);
        _board.Update(AlertSource.Connector, "trend:amps", aSev, "Pin current climbing quickly", aDetail, d);
    }

    /// <summary>
    /// Theil-Sen slope: the median of all pairwise slopes. Unlike least squares, a single
    /// glitched frame cannot fake a trend; it takes a sustained change in most frames.
    /// </summary>
    private static double Slope(double[] x, double[] y)
    {
        var slopes = new List<double>(x.Length * (x.Length - 1) / 2);
        for (int i = 0; i < x.Length; i++)
            for (int j = i + 1; j < x.Length; j++)
                if (x[j] - x[i] > 1e-9) slopes.Add((y[j] - y[i]) / (x[j] - x[i]));
        if (slopes.Count == 0) return 0;
        slopes.Sort();
        int m = slopes.Count / 2;
        return slopes.Count % 2 == 1 ? slopes[m] : (slopes[m - 1] + slopes[m]) / 2;
    }
}
