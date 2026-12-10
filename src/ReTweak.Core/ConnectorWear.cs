namespace ReTweak.Core;

/// <summary>One day's loaded connector minutes: how many, and the sums of each minute's worst imbalance and pin voltage spread.</summary>
public sealed record WearDay(DateOnly Day, int Minutes, double ImbalanceSum, double SpreadSumMv);

/// <summary>
/// The connector's contact over weeks: a pin whose contact wears carries less of the current and drops more voltage, so the
/// worst pin's share (imbalance) and the spread between pins creep up long before the live alerts' limits. Each loaded minute
/// (<see cref="MinWatts"/>) is added to its day; the first <see cref="BaselineMinutes"/> are the baseline, the newest
/// <see cref="RecentMinutes"/> are compared with it. On an RTX 5080 the weekly averages stayed within 0.015 (imbalance)
/// and 1 mV (spread) of the baseline over 17 days (logs, 2026-11-23 to 12-10): the rises below are about 5x that.
/// Kept per GPU in connector-wear.json beside the learned fan data. Not thread-safe: the sampler thread's.
/// </summary>
public sealed class ConnectorWear
{
    /// <summary>Spread grows with current: only minutes near a game's load are compared (idle ones were 16 mV against 24).</summary>
    public const double MinWatts = 150;
    public const int BaselineMinutes = 120, RecentMinutes = 60;
    /// <summary>How far back the recent minutes may reach, for a card that's loaded once a week.</summary>
    public const int RecentDaysMax = 30;
    public const double ImbalanceRise = 0.08, SpreadRiseMv = 8;
    private const string File = "connector-wear.json";
    private const int SaveEveryMinutes = 10;

    private readonly List<WearDay> _days;
    private readonly string _gpu;
    private readonly string? _folder;
    private int _unsaved;
    private bool _warned;

    /// <param name="folder">The simulation's own; null for the settings folder.</param>
    public ConnectorWear(string gpu, string? folder = null)
    {
        _gpu = gpu;
        _folder = folder;
        // A file anyone could edit: days that make no sense are dropped, one per date, in order.
        _days = (AirflowStore.Load<WearDay[]>(File, gpu, "connector wear history", folder, DiagCategory.Connector) ?? [])
            .Where(d => d is not null && d.Minutes > 0 && double.IsFinite(d.ImbalanceSum) && double.IsFinite(d.SpreadSumMv)
                        && d.ImbalanceSum >= d.Minutes && d.SpreadSumMv >= 0)
            .GroupBy(d => d.Day).Select(g => g.First()).OrderBy(d => d.Day).ToList();
    }

    public IReadOnlyList<WearDay> Days => _days;

    /// <summary>Adds a minute if it was loaded (true); saved every <see cref="SaveEveryMinutes"/> of them.</summary>
    public bool Add(ConnectorMinuteSummary m, DateOnly today)
    {
        if (m.MaxImbalance is not double imbalance || m.MaxSpreadMv is not double spread || m.AvgWatts < MinWatts) return false;
        if (_days.Count > 0 && _days[^1].Day == today)
        {
            var d = _days[^1];
            _days[^1] = d with { Minutes = d.Minutes + 1, ImbalanceSum = d.ImbalanceSum + imbalance, SpreadSumMv = d.SpreadSumMv + spread };
        }
        else if (_days.Count == 0 || _days[^1].Day < today) _days.Add(new(today, 1, imbalance, spread));
        else return false; // the clock went back past the newest day: not added to the wrong one
        if (++_unsaved >= SaveEveryMinutes) Save();
        return true;
    }

    /// <summary>What's worse than the baseline, as the alert's detail, or null: fine, or not enough of either yet.</summary>
    public string? Check(DateOnly today)
    {
        int baseEnd = 0, baseMinutes = 0;
        double baseImb = 0, baseSpread = 0;
        while (baseEnd < _days.Count && baseMinutes < BaselineMinutes)
        {
            var d = _days[baseEnd++];
            (baseMinutes, baseImb, baseSpread) = (baseMinutes + d.Minutes, baseImb + d.ImbalanceSum, baseSpread + d.SpreadSumMv);
        }
        if (baseMinutes < BaselineMinutes) return null;

        int minutes = 0;
        double imb = 0, spread = 0;
        for (int i = _days.Count - 1; i >= baseEnd && minutes < RecentMinutes && _days[i].Day > today.AddDays(-RecentDaysMax); i--)
            (minutes, imb, spread) = (minutes + _days[i].Minutes, imb + _days[i].ImbalanceSum, spread + _days[i].SpreadSumMv);
        if (minutes < RecentMinutes) { _warned = false; return null; }

        double was = baseImb / baseMinutes, now = imb / minutes, wasMv = baseSpread / baseMinutes, nowMv = spread / minutes;
        // Clears only at half the rise: a mean hovering at the line raised and cleared it, a notification a minute.
        double margin = _warned ? 0.5 : 1;
        _warned = now - was >= ImbalanceRise * margin || nowMv - wasMv >= SpreadRiseMv * margin;
        if (!_warned) return null;
        return $"Under load the worst pin now carries x{now:F2} the average (x{was:F2} at first) and the pins differ by {nowMv:F0} mV " +
               $"({wasMv:F0} mV at first). A connector or cable losing contact: reseat it, or replace the cable.";
    }

    /// <summary>To connector-wear.json. Why it wasn't saved, or null.</summary>
    /// <param name="level">Debug: the save's log line holds every day kept.</param>
    public string? Save(DiagLevel level = DiagLevel.Debug)
    {
        _unsaved = 0;
        return AirflowStore.Save(File, _gpu, _days.ToArray(), "connector wear history", level, _folder, DiagCategory.Connector);
    }
}
