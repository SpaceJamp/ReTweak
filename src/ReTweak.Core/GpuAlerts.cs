namespace ReTweak.Core;

/// <summary>
/// GPU temperature and fan checks. Counts in GPU samples: call once per GPU sample (~1 s), so its debounce is in seconds.
/// Missing readings leave their alert as it is, so an alert can't silently clear just because a source went away.
/// </summary>
public sealed class GpuAlerts
{
    private readonly AlertEngine _board;

    internal GpuAlerts(AlertEngine board) => _board = board;

    /// <summary>Temperatures: a warning after 3 samples (~3 s) above its line, critical after 2 (~2 s), cleared after 15 below.</summary>
    public static readonly Debounce Temperatures = new(Warn: 3, Critical: 2, Clear: ClearSamples);
    /// <summary>Samples (~1 s each) below an alert's level before it clears or steps down (hysteresis).</summary>
    public const int ClearSamples = 15;

    /// <summary>The PCIe slot's 12 V rating (66 W, the PCIe CEM spec), and the level a cut is for.</summary>
    public const double SlotRatedAmps = 5.5, SlotCriticalAmps = 6.6;
    /// <summary>Sustained, not a spike: a warning after 5 s over, critical after 3 s, cleared after 15 below.</summary>
    private static readonly Debounce Slot = new(Warn: 5, Critical: 3, Clear: ClearSamples);

    public void Process(GpuSnapshot s)
    {
        lock (_board.Lock)
        {
            var o = _board.Options;
            if (s.SlotAmps is double slot)
                _board.Update(AlertSource.Connector, "slot", AlertEngine.Level(slot, SlotRatedAmps, SlotCriticalAmps), "PCIe slot current high",
                       $"{slot:F2} A through the motherboard slot (rated {SlotRatedAmps} A, 66 W). Too much there can damage the " +
                       "slot or the motherboard.", Slot, cutsPower: true);
            void Check(string key, double? value, double warn, double crit, string name)
            {
                if (value is not double v) return;
                _board.Update(AlertSource.Temperature, key, AlertEngine.Level(v, warn, crit), $"{name} temperature high",
                              $"{v:F1} °C (warning {warn:F0} °C, critical {crit:F0} °C)", Temperatures);
            }
            Check("temp:core", s.CoreTempC, o.WarnCoreTempC, o.CriticalCoreTempC, "GPU core");
            Check("temp:memory", s.MemoryTempC, o.WarnMemoryTempC, o.CriticalMemoryTempC, "GPU memory");
            Check("temp:hotspot", s.HotspotC, o.WarnHotspotTempC, o.CriticalHotspotTempC, "GPU hotspot");
            if (s.HotspotSpreadC is double spread)
                _board.Update(AlertSource.Temperature, "temp:spread", AlertEngine.Level(spread, o.WarnDieSpreadC, o.CriticalDieSpreadC), "GPU die spread high",
                       $"Hotspot {spread:F1} °C above the coolest die sensor (warning {o.WarnDieSpreadC:F0} °C, critical {o.CriticalDieSpreadC:F0} °C). " +
                       "Part of the die isn't being cooled: check cooler contact and thermal paste.", Temperatures);
            // Only with every fan's setting and RPM: one failed setting read shifts the list, pairing fan 1's RPM with fan
            // 2's setting (review, 2026-11-01). Without them the counts restart, so a gap can't finish an old one.
            if (s.FanRpms is { Count: > 0 } rpm && s.FanPercents.Count == rpm.Count) CheckFans(rpm, s.FanPercents);
            else _fanSeconds.Clear();
        }
    }

    // Fans. From an RTX 5080's logs (18,241 readings, 2026-11-01): set to the same speed, the slower fan ran at 0.91x the
    // faster or more in 99 % of them, 0.60 at the lowest; no fan read 0 RPM while set to 30 % or more. Fans set to
    // different speeds (the driver's own curves at 0 RPM) differ by design, so they aren't compared.
    public const int FanSpinPercent = 40;      // set at least this fast, a fan must turn
    public const int FanStallSeconds = 10;     // reading 0 RPM that long: stopped (spin-ups took under a second in those logs)
    public const int FanSlowSeconds = 30;      // under half its sibling that long: much slower
    public const double FanSlowRatio = 0.5;
    private readonly Dictionary<string, int> _fanSeconds = [];
    /// <summary>The fan alerts' own wait is <see cref="Sustained"/>: raised at once when it's done, cleared like the temperatures.</summary>
    private static readonly Debounce Fans = new(Warn: 1, Critical: 1, Clear: ClearSamples);

    private void CheckFans(IReadOnlyList<uint> rpm, IReadOnlyList<uint> percent)
    {
        int n = Math.Min(rpm.Count, percent.Count);
        for (int i = 0; i < n; i++)
        {
            string key = $"fan:stopped:{i + 1}";
            bool stopped = rpm[i] == 0 && percent[i] >= FanSpinPercent;
            // A warning, not critical: a loose RPM-sensor wire also reads 0 while the fan turns (FanTemps.FansStopped).
            _board.Update(AlertSource.Fan, key, Sustained(key, stopped, FanStallSeconds) ? AlertSeverity.Warning : AlertSeverity.None, $"Fan {i + 1} reads 0 RPM",
                   $"Set to {percent[i]} % but reading 0 RPM: stopped (blocked, unplugged or failing) or its RPM sensor wire is loose. " +
                   "Check it, and watch the temperatures.", Fans);
        }
        if (n < 2) { _fanSeconds.Remove("fan:slow"); return; }
        int slow = Enumerable.Range(0, n).MinBy(i => rpm[i]), fast = Enumerable.Range(0, n).MaxBy(i => rpm[i]);
        bool alike = Math.Abs((int)percent[slow] - (int)percent[fast]) <= 3 && Math.Min(percent[slow], percent[fast]) >= FanSpinPercent;
        bool lagging = alike && rpm[slow] > 0 && rpm[slow] < rpm[fast] * FanSlowRatio; // 0 RPM is the stopped alert's
        _board.Update(AlertSource.Fan, "fan:slow", Sustained("fan:slow", lagging, FanSlowSeconds) ? AlertSeverity.Warning : AlertSeverity.None,
               $"Fan {slow + 1} much slower than fan {fast + 1}",
               $"{rpm[slow]} RPM against {rpm[fast]} RPM, both set to about {percent[slow]} %: dust, a worn bearing or something in the way.", Fans);
    }

    /// <summary>The weeks-long fan trend (<see cref="FanWear.Check"/>): its detail raises a warning, null clears it.</summary>
    public void FanWear(string? detail)
    {
        lock (_board.Lock)
            _board.Update(AlertSource.FanWear, "fan:wear", detail is null ? AlertSeverity.None : AlertSeverity.Warning,
                          "Fan slowing down over time", detail ?? "", Debounce.Immediate);
    }

    /// <summary>Counts the seconds (calls) <paramref name="now"/> has held for this key; true once it held <paramref name="seconds"/>.</summary>
    private bool Sustained(string key, bool now, int seconds)
    {
        int held = now ? _fanSeconds.GetValueOrDefault(key) + 1 : 0;
        _fanSeconds[key] = held;
        return held >= seconds;
    }
}
