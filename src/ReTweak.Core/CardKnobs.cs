namespace ReTweak.Core;

/// <summary>
/// The one card the knobs write to: the GPU monitor for a real card (<see cref="MonitorCard"/>), a fake in the simulation.
/// Every write needs administrator (Windows) or root (Linux).
/// </summary>
public interface ICard
{
    /// <summary>The card's place in the monitor's list: the marker files are named by it.</summary>
    int Index { get; }
    string Name { get; }
    /// <summary>More than one NVIDIA card here: the Windows event log doesn't say which one an error was on.</summary>
    bool OneOfSeveral { get; }
    PowerLimits? PowerLimits { get; }
    /// <summary>The rated boost clock (MHz), or null where the driver won't say (Linux).</summary>
    int? RatedBoost { get; }
    CardWrite SetPowerLimitPercent(int percent, out double watts);
    (int Offset, int Min, int Max)? ClockOffset(bool memory);
    CardWrite SetClockOffset(bool memory, int mhz);
    (int Min, int Max)? CoreClockRange();
    CardWrite SetCoreClockCap(int minMhz, int? maxMhz);
    /// <summary>The next driver error (Xid) waiting, or null. Linux only (NVML has no events on Windows).</summary>
    ulong? NextXid();
}

/// <summary>A card of the GPU monitor.</summary>
public sealed class MonitorCard(GpuMonitor monitor, int gpu) : ICard
{
    public int Index => gpu;
    public string Name { get; } = monitor.Gpus[gpu].Name;
    public bool OneOfSeveral => monitor.Gpus.Count > 1;
    public PowerLimits? PowerLimits => monitor.PowerLimits(gpu);
    public int? RatedBoost => monitor.RatedCoreClocks(gpu)?.Boost;
    public CardWrite SetPowerLimitPercent(int percent, out double watts) => monitor.SetPowerLimitPercent(gpu, percent, out watts);
    public (int Offset, int Min, int Max)? ClockOffset(bool memory) => monitor.ClockOffset(gpu, memory);
    public CardWrite SetClockOffset(bool memory, int mhz) => monitor.SetClockOffset(gpu, memory, mhz);
    public (int Min, int Max)? CoreClockRange() => monitor.CoreClockRange(gpu);
    public CardWrite SetCoreClockCap(int minMhz, int? maxMhz) => monitor.SetCoreClockCap(gpu, minMhz, maxMhz);
    public ulong? NextXid() => monitor.NextXid(gpu);
}

/// <summary>
/// The power limit ReTweak holds on the card: yours, an activity's, or a cut (0 %, the driver's minimum). Only the ReTweak
/// in control writes (<paramref name="inControl"/>); a limit that isn't yours is recorded in <paramref name="markerFile"/>
/// for the next start.
/// </summary>
public sealed class PowerLimitKnob(ICard card, string markerFile, bool inControl, Func<long> ticks)
{
    /// <summary>What this ReTweak last got onto the card (%): null untouched since start (the card's own, read as 100 %), 0 a cut.</summary>
    public int? Applied { get; private set; }
    /// <summary>A cut is on the card (0 % written and accepted).</summary>
    public bool CutOnCard => Applied == 0;
    /// <summary>What the driver got for the last cut (W): 0 % is clamped to its minimum.</summary>
    public double CutWatts { get; private set; }
    /// <summary>The last cut written was refused.</summary>
    public bool CutFailed { get; private set; }
    private long _nextCutRetry; // every 5 s, not every tick: a refusal that lasts was retried and logged each second (review)
    private int? _refusedPercent;
    private long _nextHoldRetry;

    /// <summary>
    /// At start: a limit an earlier run held that isn't yours (an activity's, a cut), left by a crash or End task: treat it as
    /// ours, so yours goes back even at 100 %, which the start otherwise leaves alone (review, 2026-11-01).
    /// </summary>
    public void AdoptHeld()
    {
        if (inControl && ReadHeld() is int held) Applied = held;
    }

    /// <summary>Sets the power limit when it changes. 100 % at startup leaves the card alone (another tool may own it).</summary>
    /// <param name="yours">Your own limit: any other is recorded as held.</param>
    /// <returns>True when the limit is now as asked (or left alone at the start), false when it couldn't be set.</returns>
    public bool Hold(int percent, int yours)
    {
        percent = Math.Min(percent, AppSettings.PowerLimitMaxPercent); // what the driver write caps it to, so state agrees
        if (!inControl) return false;
        if (percent == (Applied ?? 100)) return true;
        if (card.PowerLimits is null) return false;
        // A refused limit is tried again every 5 s, like the cut: it was rewritten and logged at Warn every second (review,
        // 2026-11-19). Another value is written at once.
        if (percent == _refusedPercent && ticks() < _nextHoldRetry) return false;
        var result = card.SetPowerLimitPercent(percent, out double watts);
        if (result.IsOk) { Applied = percent; RememberHeld(percent == yours ? null : percent); _refusedPercent = null; }
        else (_refusedPercent, _nextHoldRetry) = (percent, ticks() + 5000);
        // watts is what the driver got: a % outside its range is clamped (50 % became 250 W, 62.5 %, on an RTX 5080).
        Diag.Write(result.IsOk ? DiagLevel.Info : DiagLevel.Warn, DiagCategory.Settings,
                   result.IsOk ? "power limit set" : "power limit not set", new { percent, watts = Math.Round(watts), error = result.Text });
        return result.IsOk;
    }

    /// <summary>
    /// Writes the cut (0 %, which clamps to the driver's minimum) when it starts, and again while it's on but the driver
    /// refused it (it was tried once, and a refusal left full power for the whole emergency, review 2026-11-11). Null when
    /// nothing was written this tick.
    /// </summary>
    public CardWrite? Cut(bool starts, bool active)
    {
        // Without control (no admin rights), nothing is written, but the cut that was needed is said to have failed: the
        // dashboard said "power cut to 0 W" over a card still at full power (review, 2026-11-19).
        if (!inControl)
        {
            if (!starts) return null;
            CutFailed = true;
            return CardWrite.Denied("ReTweak isn't running with the rights to change the power limit");
        }
        if (!(starts || active && CutFailed && ticks() >= _nextCutRetry)) return null;
        var result = card.SetPowerLimitPercent(0, out double watts); // 0 % clamps to the driver's minimum
        CutWatts = watts;
        CutFailed = !result.IsOk;
        if (!result.IsOk) _nextCutRetry = ticks() + 5000;
        // Only once it's really cut: a refused cut counted as one, and the restore said the limit "couldn't be put
        // back yet" when it had never moved (review, 2026-11-11). So the restore puts yours back, even 100 %.
        if (result.IsOk) { Applied = 0; RememberHeld(0); }
        return result;
    }

    /// <summary>
    /// After sleep the driver may have put its default back: without a cut, write the limit again at the next hold; a cut
    /// must hold, so back to the minimum now.
    /// </summary>
    public void AfterSleep(bool cut)
    {
        // Still at the minimum (a restore the driver refused) stays known: forgotten, a 100 % limit read as already there and
        // the retry stopped, the card left cut (bug check, 2026-12-07).
        if (!cut && Applied != 0) Applied = null;
        // As a cut that starts: a refusal is recorded and retried. Written straight, a refused write after waking left the
        // card at full power for the rest of the cut (review, 2026-11-17).
        else Cut(starts: true, active: true);
    }

    /// <summary>
    /// At exit, during a cut or with an activity's own limit in force: gives yours back, or it stays until a reboot (a 100 %
    /// setting is left alone at the next start).
    /// </summary>
    public void GiveBack(int yours, bool cut)
    {
        if (inControl && (cut || Applied is int held && held != yours) && card.SetPowerLimitPercent(yours, out _).IsOk)
            RememberHeld(null);
    }

    private void RememberHeld(int? percent)
    {
        if (!inControl) return; // the marker belongs to the ReTweak that set the limit
        try
        {
            if (percent is int p) TrustedPaths.WriteFileSafely(markerFile, p.ToString(System.Globalization.CultureInfo.InvariantCulture));
            else if (File.Exists(markerFile)) File.Delete(markerFile);
        }
        // Warn: without it, a cut left by a crash isn't undone at the next start (review, 2026-11-03).
        catch (Exception ex) { Diag.Warn(DiagCategory.Settings, "couldn't record the held power limit", new { ex.Message }); }
    }

    private int? ReadHeld()
    {
        try { return File.Exists(markerFile) && int.TryParse(File.ReadAllText(markerFile).Trim(), out int p) && p is >= 0 and <= 200 ? p : null; }
        catch (Exception) { return null; }
    }
}

/// <summary>
/// The undervolt's core clock cap (or the rated-boost cap). It outlives the process (not a reboot), so
/// its marker file is there while a cap ReTweak set may still be on the card.
/// </summary>
public sealed class ClockCapKnob
{
    private readonly ICard _card;
    private readonly string _marker;
    private readonly bool _inControl;

    public ClockCapKnob(ICard card, string markerFile, bool inControl)
    {
        (_card, _marker, _inControl) = (card, markerFile, inControl);
        Marked = File.Exists(markerFile); // read once: three reads in one start could each answer differently
    }

    /// <summary>The cap as asked for (MHz); 0 removed, null untouched since start (or since sleep).</summary>
    public int? Applied { get; private set; }
    private int? _set;     // the cap the driver got, after clamping to the card's range (MHz)
    /// <summary>The cap on the card (MHz), or null: NVML can't read the cap back, so this is the one this ReTweak set.</summary>
    public int? OnCard => Applied is > 0 ? _set : null;
    /// <summary>What the cap on the card is for ("undervolt", "rated boost"), recorded at the write that set it.</summary>
    public string? Source { get; private set; }
    /// <summary>Our marker is there: a cap this ReTweak (or an earlier run) set may be on the card.</summary>
    public bool Marked { get; private set; }

    /// <summary>After sleep the driver may have dropped it: written again at the next hold.</summary>
    public void Forget() => Applied = null;

    /// <summary>
    /// Sets the cap (the card's lowest clock up to <paramref name="mhz"/>, never above its own top clock), or removes it
    /// with 0. Off at startup leaves the card alone unless <paramref name="changed"/>, like the offsets. The cap stays on
    /// while <paramref name="coreOffset"/> is positive: without it, the offset would overclock.
    /// </summary>
    public void Hold(int mhz, bool changed, int? coreOffset, string? source, bool undervolt, bool boostCap)
    {
        if (!_inControl || mhz == Applied || (Applied is null && mhz == 0 && !changed)) return;
        if (mhz == 0)
        {
            if (coreOffset > 0)
            {
                Diag.Warn(DiagCategory.Settings, "clock cap kept: a positive core offset is still set", new { offset = coreOffset });
                return;
            }
            var removed = _card.SetCoreClockCap(0, null);
            if (removed.IsOk) { Applied = 0; Remember(false); }
            Diag.Write(removed.IsOk ? DiagLevel.Info : DiagLevel.Warn, DiagCategory.Settings, removed.IsOk ? "clock cap removed" : "clock cap not removed", new { error = removed.Text });
            return;
        }
        // An inverted range (top clock under the lowest) made Math.Clamp throw out of Tick: treated as no range.
        if (_card.CoreClockRange() is not var (min, max) || min > max)
        {
            Diag.Warn(DiagCategory.Settings, "clock cap not set", new { mhz, boostCap, error = "the card doesn't report its clock range" });
            return;
        }
        int cap = Math.Clamp(mhz, min, max);
        var result = _card.SetCoreClockCap(min, cap);
        if (result.IsOk) { (Applied, _set, Source) = (mhz, cap, source); Remember(true); }
        Diag.Write(result.IsOk ? DiagLevel.Info : DiagLevel.Warn, DiagCategory.Settings,
                   result.IsOk ? "clock cap set" : "clock cap not set",
                   new { mhz, cap, range = $"{min}-{max}", undervolt, boostCap, error = result.Text });
    }

    private void Remember(bool set)
    {
        Marked = set;
        try
        {
            if (set) TrustedPaths.WriteFileSafely(_marker, "1");
            else if (File.Exists(_marker)) File.Delete(_marker);
        }
        catch (Exception ex) { Diag.Debug(DiagCategory.Settings, "couldn't record the clock cap", new { ex.Message }); }
    }
}

/// <summary>The core or memory clock offset at P0, clamped to the driver's range.</summary>
public sealed class ClockOffsetKnob(ICard card, bool memory, bool inControl)
{
    /// <summary>The offset as asked for (MHz); null untouched since start (or since sleep).</summary>
    public int? Applied { get; private set; }

    /// <summary>After sleep the driver may have dropped it: written again at the next hold.</summary>
    public void Forget() => Applied = null;

    /// <summary>At start: an offset found on the card counts as applied when it's ours (0, or no reading, is none).</summary>
    public void Adopt(bool ours)
    {
        if (inControl && ours && card.ClockOffset(memory)?.Offset is int o && o != 0) Applied = o;
    }

    /// <summary>Sets the offset when it changes. 0 at startup leaves the card alone unless <paramref name="changed"/>, like the power limit.</summary>
    public void Hold(int mhz, bool changed)
    {
        if (!inControl || mhz == Applied || (Applied is null && mhz == 0 && !changed)) return;
        string clock = memory ? "memory" : "core";
        if (card.ClockOffset(memory) is not var (_, min, max) || min > max) // inverted: Math.Clamp would throw
        {
            Diag.Warn(DiagCategory.Settings, "clock offset not set", new { clock, mhz, error = "not supported on this card" });
            return;
        }
        int set = Math.Clamp(mhz, min, max);
        var result = card.SetClockOffset(memory, set);
        if (result.IsOk) Applied = mhz;
        Diag.Write(result.IsOk ? DiagLevel.Info : DiagLevel.Warn, DiagCategory.Settings,
                   result.IsOk ? "clock offset set" : "clock offset not set", new { clock, mhz, set, error = result.Text });
    }
}

/// <summary>
/// The clock cap and the two offsets, in the one order that never overclocks, not even for a moment: the cap goes on before
/// a positive core offset and comes off after it, and a positive offset is only written under the undervolt's cap.
/// </summary>
public sealed class ClockKnobs
{
    private readonly bool _inControl;
    private readonly Func<long> _ticks;
    private long _nextRetry;
    // Until then a refusal is retried every 10 s, not 5 min: just after a wake the driver doesn't report the clock range yet,
    // and the rated-boost cap stayed off for 5 minutes (log, 2026-11-26 14:03-14:08).
    private long _fastRetryUntil;
    public ClockCapKnob Cap { get; }
    public ClockOffsetKnob Core { get; }
    public ClockOffsetKnob Memory { get; }

    public ClockKnobs(ICard card, string capMarkerFile, bool inControl, Func<long> ticks)
    {
        (_inControl, _ticks) = (inControl, ticks);
        Cap = new ClockCapKnob(card, capMarkerFile, inControl);
        Core = new ClockOffsetKnob(card, memory: false, inControl);
        Memory = new ClockOffsetKnob(card, memory: true, inControl);
    }

    /// <summary>
    /// The core offset that may go on the card: a positive one only under the undervolt's own cap (<paramref name="capOn"/>),
    /// not just any: the rated-boost cap alone doesn't make a positive offset an undervolt. Otherwise 0.
    /// </summary>
    public static int CoreOffsetFor(AppSettings s, bool capOn) =>
        s.CoreClockOffsetMhz > 0 && !(s.UndervoltEnabled && capOn) ? 0 : s.CoreClockOffsetMhz;

    /// <summary>
    /// At start: a core offset our undervolt left on the card (its cap's marker says so) is ours: with 0 set, the start left
    /// +200 there and then took the cap off over it, an overclock (review, 2026-11-11). Known, the 0 is written before the cap
    /// comes off. Without our marker it's another tool's, left alone as before.
    /// </summary>
    public void Adopt() => Core.Adopt(ours: Cap.Marked);

    /// <param name="before">The settings applied last, or null at the start (values at their defaults leave the card alone then).</param>
    /// <param name="wantCap">The cap to hold now (MHz), or null for none.</param>
    public void Apply(AppSettings settings, AppSettings? before, int? wantCap, string? capSource, bool ratedBoostKnown)
    {
        // No overclocking, not even for a moment: the cap goes on before a positive core offset and comes off after it,
        // and a positive offset is only written under a cap that's really set (otherwise it'd raise the top clock).
        bool capChanged = before is not null && (before.UndervoltEnabled != settings.UndervoltEnabled || before.CoreClockCapMhz != settings.CoreClockCapMhz
                                                 || (before.CapAtRatedBoost != settings.CapAtRatedBoost && ratedBoostKnown));
        // A positive offset comes down to where it's going before the cap moves: raised first, turning the undervolt off ran
        // +150 up to the rated boost instead of its 2400 cap until the 0 was written (bug check, 2026-12-07).
        if (wantCap is not null && Core.Applied is > 0 and var onCard && CoreOffsetFor(settings, capOn: true) is var target && target < onCard)
            Core.Hold(target, changed: true);
        if (wantCap is int capMhz) HoldCap(capMhz, capChanged, capSource, settings);
        int core = CoreOffsetFor(settings, capOn: CapIsOn(wantCap));
        if (core != settings.CoreClockOffsetMhz && _inControl)
            Diag.Warn(DiagCategory.Settings, "positive core offset not set: the undervolt's clock cap isn't on", new { mhz = settings.CoreClockOffsetMhz });
        // A positive offset held back for a missing cap is written as 0 even at start: one an earlier run left would run uncapped.
        Core.Hold(core, core != settings.CoreClockOffsetMhz || before is not null && before.CoreClockOffsetMhz != settings.CoreClockOffsetMhz);
        Memory.Hold(Math.Min(0, settings.MemoryClockOffsetMhz), before is not null && before.MemoryClockOffsetMhz != settings.MemoryClockOffsetMhz);
        // A cap an earlier run set stays on the card after exit (until a reboot): with none wanted now (the setting turned off
        // by --set, or in Settings without ReTweak running), remove it at start instead of leaving the card capped.
        if (wantCap is null) HoldCap(0, capChanged || (Cap.Applied is null && Cap.Marked), capSource, settings);
    }

    /// <summary>
    /// Each tick: a cap that changed (an activity's own), or one the driver refused to set or remove, and a core offset held
    /// back for a missing cap or left on the card after it was lowered. At most every 10 s: a cap the card keeps refusing
    /// was written and logged every second (review, 2026-11-02). <paramref name="reapply"/> writes all settings again.
    /// </summary>
    public void Retry(AppSettings settings, int? want, string? capSource)
    {
        if (_ticks() < _nextRetry) return;
        // The offset Apply wants on the card once the cap is on (compared with the setting, a refused write of a 0 was
        // never retried, review 2026-11-03), and the one it may have now.
        int intended = CoreOffsetFor(settings, capOn: true), allowed = CoreOffsetFor(settings, capOn: CapIsOn(want));
        bool offsetHeldBack = intended > 0 && Core.Applied != intended;
        // A positive offset still on the card after it was lowered (the driver refused the write): retried, never left.
        bool offsetLeft = Core.Applied > 0 && Core.Applied != allowed;
        // A cap to remove that the driver refused to: retried too (it stays set after exit, until a reboot).
        bool capLeft = want is null && Cap.Applied > 0;
        if (!((want is int w && w != Cap.Applied) || offsetHeldBack || offsetLeft || capLeft)) return;
        _nextRetry = _ticks() + 10_000;
        if (want is int capNow) HoldCap(capNow, false, capSource, settings);
        else if (capLeft) HoldCap(0, true, capSource, settings);
        // A positive offset held back while the cap was missing (after sleep, a driver reset) goes back on with it. Only the
        // offset: re-applying every setting each 10 s reset the fan controller's retry and override history (bug check, 2026-12-07).
        if ((offsetHeldBack && CapIsOn(want)) || offsetLeft) Core.Hold(CoreOffsetFor(settings, capOn: CapIsOn(want)), changed: true);
        // Refused (no clock range, or the driver says no): every 5 minutes, not 10 s, now that it's on by default; every 10 s
        // for the first minute after a wake.
        if (((want is int asked && Cap.Applied != asked) || (want is null && Cap.Applied > 0)) && _ticks() >= _fastRetryUntil)
            _nextRetry = _ticks() + 300_000;
    }

    /// <summary>The cap asked for is the one on the card: a positive offset is an undervolt only under it, not under whatever
    /// cap a refused write left (the rated boost's, when the undervolt's 2400 was refused).</summary>
    private bool CapIsOn(int? want) => want is int asked && asked > 0 && Cap.Applied == asked;

    /// <summary>After sleep the driver may have put the offsets and the cap back to its defaults: all written again.</summary>
    public void AfterSleep()
    {
        Core.Forget();
        Memory.Forget();
        Cap.Forget();
        (_nextRetry, _fastRetryUntil) = (0, _ticks() + 60_000);
    }

    private void HoldCap(int mhz, bool changed, string? source, AppSettings s) =>
        Cap.Hold(mhz, changed, Core.Applied, source, s.UndervoltEnabled, s.CapAtRatedBoost);
}
