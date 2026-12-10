namespace ReTweak.Core;

/// <summary>One day's steady minutes at one fan speed: how many, and each fan's RPM summed over them.</summary>
public sealed record FanWearDay(DateOnly Day, int Percent, int Minutes, double[] RpmSums);

/// <summary>
/// Each fan's RPM at the same speed setting, over weeks: a bearing wearing or dust building up slows a fan long before it
/// stops or falls to half its sibling (the live fan alerts). Only steady minutes count: the speed set the whole minute,
/// ReTweak driving the fans, no failsafe, every fan turning. Per speed, the first <see cref="BaselineMinutes"/> are the
/// baseline and the newest <see cref="RecentMinutes"/> (from the last <see cref="RecentDaysMax"/> days) are compared.
/// An RTX 5080 Astral held each fan within about 1 % of its RPM at a speed over 17 days (logs, 2026-11-23 to 12-10); it
/// holds a target RPM from 34 % up, so there a drop means a fan that can't keep up, and at 30 % (each fan its own RPM)
/// it shows friction. Kept per GPU in fan-wear.json. Not thread-safe: the control tick's.
/// </summary>
public sealed class FanWear
{
    public const int BaselineMinutes = 30, RecentMinutes = 30, RecentDaysMax = 30;
    /// <summary>A fan this much under its own baseline warns; it clears at half that.</summary>
    public const double Drop = 0.08;
    private const string File = "fan-wear.json";
    private const int SaveEveryMinutes = 10;

    private readonly List<FanWearDay> _days;
    private readonly string _gpu;
    private readonly string? _folder;
    private int _unsaved;
    private bool _warned;

    /// <param name="folder">The simulation's own; null for the settings folder.</param>
    public FanWear(string gpu, string? folder = null)
    {
        _gpu = gpu;
        _folder = folder;
        // A file anyone could edit: days that make no sense are dropped, one per date and speed, in order.
        _days = (AirflowStore.Load<FanWearDay[]>(File, gpu, "fan wear history", folder) ?? [])
            .Where(d => d is { RpmSums.Length: > 0 } && d.Minutes > 0 && d.Percent is > 0 and <= 100
                        && d.RpmSums.All(r => double.IsFinite(r) && r > 0))
            .GroupBy(d => (d.Day, d.Percent)).Select(g => g.First()).OrderBy(d => d.Day).ToList();
    }

    public IReadOnlyList<FanWearDay> Days => _days;

    /// <summary>Adds a minute if it was steady (true); saved every <see cref="SaveEveryMinutes"/> of them.</summary>
    public bool Add(FanMinuteSummary m, DateOnly today)
    {
        if (m.FanMin is not int percent || m.FanMax != percent || percent <= 0 || m.DriverTicks > 0 || m.FailsafeTicks > 0
            || m.FanRpmAvg is not { Count: > 0 } rpm || rpm.Any(r => r <= 0)) return false;
        if (_days.Count > 0 && _days[^1].Day > today) return false; // the clock went back past the newest day
        int i = _days.FindLastIndex(d => d.Day == today && d.Percent == percent);
        if (i >= 0 && _days[i].RpmSums.Length != rpm.Count) return false; // a fan's reading missing: the list shifted
        if (i < 0) _days.Add(new(today, percent, 1, rpm.Select(r => (double)r).ToArray()));
        else _days[i] = _days[i] with { Minutes = _days[i].Minutes + 1, RpmSums = _days[i].RpmSums.Zip(rpm, (s, r) => s + r).ToArray() };
        if (++_unsaved >= SaveEveryMinutes) Save();
        return true;
    }

    /// <summary>The fan furthest under its own baseline, as the alert's detail, or null: fine, or not enough of either yet.</summary>
    public string? Check(DateOnly today)
    {
        double limit = _warned ? Drop / 2 : Drop; // clears at half the drop: a mean at the line would flap
        (double Ratio, string Text)? worst = null;
        foreach (var speed in _days.GroupBy(d => d.Percent))
        {
            var days = speed.ToList();
            int fans = days[0].RpmSums.Length;
            if (days.Any(d => d.RpmSums.Length != fans)) days = days.Where(d => d.RpmSums.Length == fans).ToList();
            var (baseEnd, baseMinutes, baseRpm) = Sum(days, 0, BaselineMinutes, fromEnd: false, today);
            if (baseMinutes < BaselineMinutes) continue;
            var (_, minutes, rpm) = Sum(days, baseEnd, RecentMinutes, fromEnd: true, today);
            if (minutes < RecentMinutes) continue;
            for (int f = 0; f < fans; f++)
            {
                double was = baseRpm[f] / baseMinutes, now = rpm[f] / minutes, ratio = now / was;
                if (ratio <= 1 - limit && (worst is null || ratio < worst.Value.Ratio))
                    worst = (ratio, $"Fan {f + 1} now turns at {now:F0} RPM at {speed.Key} % against {was:F0} RPM at first ({(ratio - 1) * 100:F0} %): " +
                                    "a bearing wearing, or dust. Clean the fans; if it keeps falling, the fan needs replacing.");
            }
        }
        _warned = worst is not null;
        return worst?.Text;
    }

    /// <summary>Minutes and RPM sums of days from the start (the baseline) or the end (the recent, within the last month),
    /// never past <paramref name="stop"/> from the other side. Returns where the baseline ended.</summary>
    private static (int End, int Minutes, double[] Rpm) Sum(List<FanWearDay> days, int stop, int want, bool fromEnd, DateOnly today)
    {
        var rpm = new double[days[0].RpmSums.Length];
        int minutes = 0, i = fromEnd ? days.Count - 1 : 0;
        while (minutes < want && (fromEnd ? i >= stop && days[i].Day > today.AddDays(-RecentDaysMax) : i < days.Count))
        {
            minutes += days[i].Minutes;
            for (int f = 0; f < rpm.Length; f++) rpm[f] += days[i].RpmSums[f];
            i += fromEnd ? -1 : 1;
        }
        return (i, minutes, rpm);
    }

    /// <param name="level">Debug: the save's log line holds every day kept.</param>
    public string? Save(DiagLevel level = DiagLevel.Debug)
    {
        _unsaved = 0;
        return AirflowStore.Save(File, _gpu, _days.ToArray(), "fan wear history", level, _folder);
    }
}
