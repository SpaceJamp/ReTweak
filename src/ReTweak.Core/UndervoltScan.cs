using System.Text.Json;

namespace ReTweak.Core;

/// <summary>
/// The guided undervolt scan. With the undervolt's clock cap on, it raises the core offset under heavy load (a game or a
/// stress test you run) in two passes: coarse, <see cref="CoarseStepMhz"/> after each <see cref="CoarseStepAfter"/>, until
/// the first sign of instability (an NVIDIA driver error, or you saying it crashed); then back to the last coarse step that
/// held, and fine, <see cref="StepMhz"/> after each <see cref="StepAfter"/>, until the next one. Then it backs off
/// <see cref="BackOffSteps"/> fine steps and checks that offset for <see cref="CheckFor"/> of heavy load, one fine step lower
/// at each crash, before it keeps it. 15 MHz per 3 min alone took 30 min for +150 (2026-11-01). Finding the limit means
/// meeting it once, so a game or the driver may crash during the scan; the cap holds the clock and ReTweak never sets a
/// voltage, so the card itself is safe. Time without load doesn't count; a failsafe, or the card over your scan limit,
/// pauses it. Its progress is saved before each step, so a scan the PC or ReTweak didn't survive backs off at the next start.
/// </summary>
public sealed class UndervoltScan
{
    public const int StepMhz = 15, BackOffSteps = 2, CoarseStepMhz = 45;
    public const uint HeavyLoadPercent = 90;
    public const double HotResumeBelowC = 3; // paused over the limit until this far under it, so it doesn't flicker at the line
    public static readonly TimeSpan StepAfter = TimeSpan.FromMinutes(3), CoarseStepAfter = TimeSpan.FromSeconds(90),
                                    CheckFor = TimeSpan.FromMinutes(15);
    public enum Phase { Running, Done, Cancelled }

    public int StartOffset { get; }
    public int Offset { get; private set; }
    public Phase Is { get; private set; } = Phase.Running;
    /// <summary>Heavy-load time at this step so far.</summary>
    public TimeSpan LoadSoFar { get; private set; }
    public bool Paused => PausedFailsafe || TooHot;
    public bool PausedFailsafe { get; private set; }
    /// <summary>The card is over your scan limit (<see cref="HotLimitC"/>): paused until it's back under.</summary>
    public bool TooHot { get; private set; }
    public double HotLimitC { get; set; }
    public double? HotC { get; private set; }
    /// <summary>In the coarse pass (big steps, short tests); false once something crashed and it fine-tunes.</summary>
    public bool Coarse { get; private set; }
    /// <summary>Found: checking that offset holds for <see cref="CheckFor"/> of heavy load before keeping it.</summary>
    public bool Checking { get; private set; }
    private int? _coarseCrash; // the coarse step that crashed: the fine pass stops below it instead of crashing it again
    /// <summary>Why it finished, once it has (while checking: why the search ended).</summary>
    public string? Why { get; private set; }
    // Average core clock and board power under heavy load at each offset: an undervolt holds a higher clock under the
    // power limit (an RTX 5080 in FurMark sat at the 400 W limit around 2,366 MHz), and this shows by how much.
    private readonly Dictionary<int, (double Mhz, double Watts, int N)> _underLoad = [];
    private readonly string? _file;

    /// <param name="file">Where its progress is saved (<see cref="DefaultFile"/>); the simulation passes its own.</param>
    /// <param name="coarse">False skips the coarse pass (the simulation tests the fine one alone).</param>
    /// <param name="hotLimitC">Pauses while the hotspot (the core without one) is at or over this.</param>
    public UndervoltScan(int startOffset, string? file = null, bool coarse = true, double hotLimitC = AppSettings.ScanHotLimitDefaultC)
    {
        StartOffset = Offset = startOffset; // may be negative: Cancel puts it back as it was
        Coarse = coarse;
        HotLimitC = hotLimitC;
        _file = file ?? DefaultFile;
        Save();
    }

    public static string DefaultFile => Path.Combine(AppSettings.Folder, "undervolt-scan.json");

    /// <summary>One control tick. Returns the offset to set now (the same one when the check passes), or null for no change.</summary>
    public int? Tick(TimeSpan dt, uint? gpuLoad, bool failsafe, bool driverError, uint? coreMhz = null, double? watts = null, double? hotC = null)
    {
        if (Is != Phase.Running) return null;
        if (driverError) return Unstable("the NVIDIA driver reported an error");
        // No reading this tick: as it was (a missed reading mustn't end a pause).
        if (hotC is not null)
        {
            HotC = hotC;
            TooHot = hotC >= HotLimitC || (TooHot && hotC > HotLimitC - HotResumeBelowC);
        }
        PausedFailsafe = failsafe;
        if (Paused) return null;
        if (gpuLoad >= HeavyLoadPercent)
        {
            LoadSoFar += dt;
            if (coreMhz is uint mhz && watts is double w)
            {
                var (m, p, n) = _underLoad.GetValueOrDefault(Offset);
                _underLoad[Offset] = (m + mhz, p + w, n + 1);
            }
        }
        if (LoadSoFar < StepTime) return null;
        LoadSoFar = TimeSpan.Zero;
        if (Checking)
        {
            Is = Phase.Done;
            Why += $"; held {CheckFor.TotalMinutes:0} min of heavy load";
            Clear();
            return Offset;
        }
        if (Coarse && Offset + CoarseStepMhz > AppSettings.CoreOffsetMaxMhz) Coarse = false; // near the top: fine steps the rest
        int step = Coarse ? CoarseStepMhz : StepMhz;
        if (Offset + step >= _coarseCrash)
        {
            Offset = _coarseCrash.Value;
            return Found(backOff: true, $"the next step, {Offset:+0;-0;0} MHz, crashed in the coarse pass");
        }
        if (Offset + step > AppSettings.CoreOffsetMaxMhz) return Found(backOff: false, $"it reached {Offset:+0;-0;0} MHz, the most ReTweak sets");
        Offset += step;
        Save(); // before it's applied: a crash at this step is backed off at the next start
        return Offset;
    }

    private TimeSpan StepTime => Checking ? CheckFor : Coarse ? CoarseStepAfter : StepAfter;

    /// <summary>You saw a crash the driver didn't report: as a driver error.</summary>
    public int Crashed() => Unstable("you said it crashed");

    /// <summary>
    /// Instability at this step. Coarse: back to the last coarse step that held and fine-tune from there (its own 3 min test
    /// comes first). Fine: back off and check that. Checking: one fine step lower, and check again.
    /// </summary>
    private int Unstable(string why)
    {
        LoadSoFar = TimeSpan.Zero;
        if (Checking)
        {
            Offset = Math.Max(AppSettings.CoreOffsetMinMhz, Offset - StepMhz);
            Why = $"{why} during the check";
            Save();
            return Offset;
        }
        if (!Coarse) return Found(backOff: true, why);
        Coarse = false;
        _coarseCrash = Offset;
        Offset = Math.Max(StartOffset, Offset - CoarseStepMhz);
        Save(); // a crash at the fine start backs off from here at the next start
        return Offset;
    }

    /// <summary>The search ended: back off when the step crashed, then check what's left.</summary>
    private int Found(bool backOff, string why)
    {
        Checking = true;
        Why = why;
        if (backOff) Offset = BackedOff(Offset);
        Save();
        return Offset;
    }

    /// <summary>Ends it where things stand (<paramref name="offset"/> is what's set): the card refused a step, the offset was
    /// changed elsewhere, or the undervolt was turned off.</summary>
    public void Stop(int offset, string why)
    {
        Is = Phase.Cancelled;
        Why = why;
        Offset = offset;
        Clear();
    }

    /// <summary>ReTweak is closing mid-scan (not a crash): the next start puts the starting offset back.</summary>
    public void Suspend() => Save(stopped: true);

    /// <summary>Stop and put the offset back to where it started; while checking, keep the offset found without the check.</summary>
    public int Cancel()
    {
        if (Checking)
        {
            Is = Phase.Done;
            Why += "; check skipped";
        }
        else
        {
            Is = Phase.Cancelled;
            Why = "cancelled";
            Offset = StartOffset;
        }
        Clear();
        return Offset;
    }

    private static int BackedOff(int offset) => Math.Max(AppSettings.CoreOffsetMinMhz, offset - BackOffSteps * StepMhz);

    /// <summary>
    /// A scan an earlier run didn't finish: the offset it had reached and the one to keep instead, backed off when the PC
    /// crashed or ReTweak was ended (that step may be unstable), the starting one when ReTweak closed normally
    /// (<paramref name="file"/>'s Stopped). The record is removed unless <paramref name="remove"/> is false. Null when there's none.
    /// </summary>
    public static (int Reached, int Keep, bool Stopped)? Unfinished(string? file = null, bool remove = true)
    {
        file ??= DefaultFile;
        try
        {
            if (!File.Exists(file)) return null;
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(file));
            if (remove) File.Delete(file);
            if (saved is null) return null;
            // A coarse step the PC didn't survive: the one before it held for its test. During the check: one fine step lower,
            // as a crash in the check does.
            int unstable = saved.Coarse ? Math.Max(saved.StartOffset, saved.Offset - CoarseStepMhz)
                         : saved.Checking ? Math.Max(AppSettings.CoreOffsetMinMhz, saved.Offset - StepMhz)
                         : BackedOff(saved.Offset);
            return (saved.Offset, saved.Stopped ? saved.StartOffset : unstable, saved.Stopped);
        }
        catch (Exception ex)
        {
            Diag.Warn(DiagCategory.Settings, "couldn't read an unfinished undervolt scan", new { ex.Message });
            return null;
        }
    }

    private sealed record Saved(int StartOffset, int Offset, bool Stopped = false, bool Coarse = false, bool Checking = false);

    private void Save(bool stopped = false)
    {
        try { TrustedPaths.WriteFileSafely(_file!, JsonSerializer.Serialize(new Saved(StartOffset, Offset, stopped, Coarse, Checking))); }
        catch (Exception ex) { Diag.Warn(DiagCategory.Settings, "couldn't save the undervolt scan's progress", new { ex.Message }); }
    }

    private void Clear()
    {
        try { if (File.Exists(_file)) File.Delete(_file); } catch (Exception) { /* best effort: the next start backs off from it */ }
    }

    /// <summary>"2,366 MHz at 351 W → 2,450 MHz at 340 W" under heavy load, start against kept; null without both readings.</summary>
    public string? Gain => Average(StartOffset) is var (m0, w0) && Average(Offset) is var (m1, w1) && Offset != StartOffset
        ? $"under load {m0:N0} MHz at {w0:F0} W → {m1:N0} MHz at {w1:F0} W" : null;

    private (double Mhz, double Watts)? Average(int offset) =>
        _underLoad.TryGetValue(offset, out var a) && a.N > 0 ? (a.Mhz / a.N, a.Watts / a.N) : null;

    /// <summary>For the dashboard: where it is, and what to do.</summary>
    public string Status => Is switch
    {
        Phase.Running when PausedFailsafe => $"Undervolt scan at {Offset:+0;-0;0} MHz: paused, the card is at a failsafe temperature",
        Phase.Running when TooHot => $"Undervolt scan at {Offset:+0;-0;0} MHz: paused at {HotC:0} °C (your limit is {HotLimitC:0} °C). " +
                                     "Pausing doesn't cool the card: lighten or stop your load",
        Phase.Running when Checking => $"Undervolt scan found {Offset:+0;-0;0} MHz ({Why}): checking it, " +
                                       $"{(CheckFor - LoadSoFar).TotalMinutes:0.0} min of heavy load to go",
        Phase.Running => $"Undervolt scan at {Offset:+0;-0;0} MHz ({(Coarse ? "coarse" : "fine")}): " +
                         $"{(StepTime - LoadSoFar).TotalMinutes:0.0} min of heavy load to the next step",
        Phase.Done => $"Undervolt scan done: kept {Offset:+0;-0;0} MHz ({Why})" + (Gain is { } g ? $"; {g}" : ""),
        _ => $"Undervolt scan stopped ({Why}): the core offset is {Offset:+0;-0;0} MHz",
    };
}
