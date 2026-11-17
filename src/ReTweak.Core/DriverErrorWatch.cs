using ReTweak.Core.Interop;

namespace ReTweak.Core;

/// <summary>
/// NVIDIA driver errors and resets on one card, logged with the clock offsets and readings at the time: an offset set too
/// high shows up here first. Linux: NVML's Xid events, every tick. Windows: the System event log, once a minute.
/// </summary>
/// <param name="eventLog">The Windows event log query; the simulation's own, or null for the real one.</param>
public sealed class DriverErrorWatch(ICard card, Func<long> ticks, Func<DateTime, List<DriverError>>? eventLog = null)
{
    private DateTime _since = DateTime.UtcNow.AddDays(-1); // the first check also reports the last day's
    private TimeSpan _nextCheck;
    private bool _checked;
    private TimeSpan? _lastNotice;

    /// <summary>
    /// Whether a driver error gets a notification: not one from before this start, only with clock offsets set (the
    /// thing you can change), and at most one per 10 minutes, since a crashing game can repeat the same Xid every second
    /// (all are logged). Public for the simulation.
    /// </summary>
    public static bool NotifyDriverError(bool earlier, int coreOffset, int memoryOffset, TimeSpan now, TimeSpan? lastNotice) =>
        !earlier && (coreOffset != 0 || memoryOffset != 0) && (lastNotice is null || now - lastNotice >= TimeSpan.FromMinutes(10));

    /// <summary>One check. <paramref name="coreSet"/>/<paramref name="memorySet"/>: the offsets ReTweak set (null for none).</summary>
    /// <returns>The notification to show (title, text), or null.</returns>
    public (string Title, string Text)? Check(GpuSnapshot s, int? coreSet, int? memorySet, int powerLimitPercent)
    {
        var errors = new List<DriverError>();
        if (OperatingSystem.IsLinux())
            while (card.NextXid() is ulong xid) errors.Add(new(DateTime.UtcNow, "Xid", $"Xid {xid}"));
        else if (OperatingSystem.IsWindows() && TimeSpan.FromMilliseconds(ticks()) is var now && now >= _nextCheck)
        {
            _nextCheck = now + FanMinute.Length;
            errors = eventLog?.Invoke(_since) ?? WindowsEventLog.DriverErrorsSince(_since);
            if (errors.Count > 0) _since = errors.Max(e => e.Time);
        }
        // Windows' first check looks back a day: those are from before this start, logged but not notified.
        bool earlier = OperatingSystem.IsWindows() && !_checked;
        _checked = true;
        if (errors.Count == 0) return null;
        // What ReTweak set when NVML won't say (it often fails around a driver error): read as 0 hid the offset hint.
        int core = card.ClockOffset(false)?.Offset ?? coreSet ?? 0,
            memory = card.ClockOffset(true)?.Offset ?? memorySet ?? 0;
        foreach (var e in errors)
            Diag.Write(earlier ? DiagLevel.Info : DiagLevel.Error, DiagCategory.Driver, earlier ? "earlier driver error" : "driver error", new
            {
                time = e.Time.ToLocalTime(), e.Source, e.Detail, coreOffsetMhz = core, memoryOffsetMhz = memory,
                powerLimitPercent, coreMhz = s.CoreClockMhz, s.PowerWatts, coreC = s.CoreTempC, s.HotspotC,
            });
        var tick = TimeSpan.FromMilliseconds(ticks());
        if (!NotifyDriverError(earlier, core, memory, tick, _lastNotice)) return null;
        _lastNotice = tick;
        return ("ReTweak: NVIDIA driver error",
            // The event log doesn't say which card: with several, it may be another one's.
            $"The driver reported an error ({errors[^1].Source}{(card.OneOfSeveral ? ", on one of your NVIDIA cards" : "")}) " +
            $"with clock offsets set here (core {core:+0;-0}, memory {memory:+0;-0} MHz). " +
            "If games crash or the screen flickers, lower them in Settings → Clocks.");
    }
}
