using System.Text.Json;

namespace ReTweak.Core;

/// <summary>
/// The guided undervolt scan. With the undervolt's clock cap on, it raises the core offset <see cref="StepMhz"/> at a time,
/// after each <see cref="StepAfter"/> of heavy load (a game or a stress test you run), and stops at the first sign of
/// instability: an NVIDIA driver error, or you saying it crashed. Then it backs off <see cref="BackOffSteps"/> steps and
/// keeps that. Finding the limit means meeting it once, so a game or the driver may crash during the scan; the cap holds
/// the clock and ReTweak never sets a voltage, so the card itself is safe. Time without load doesn't count; a failsafe
/// pauses it. Its progress is saved before each step, so a scan the PC or ReTweak didn't survive backs off at the next start.
/// </summary>
public sealed class UndervoltScan
{
    public const int StepMhz = 15, BackOffSteps = 2;
    public const uint HeavyLoadPercent = 90;
    public static readonly TimeSpan StepAfter = TimeSpan.FromMinutes(3);
    public enum Phase { Running, Done, Cancelled }

    public int StartOffset { get; }
    public int Offset { get; private set; }
    public Phase Is { get; private set; } = Phase.Running;
    /// <summary>Heavy-load time at this step so far.</summary>
    public TimeSpan LoadSoFar { get; private set; }
    public bool Paused { get; private set; }
    /// <summary>Why it finished, once it has.</summary>
    public string? Why { get; private set; }
    // Average core clock and board power under heavy load at each offset: an undervolt holds a higher clock under the
    // power limit (an RTX 5080 in FurMark sat at the 400 W limit around 2,366 MHz), and this shows by how much.
    private readonly Dictionary<int, (double Mhz, double Watts, int N)> _underLoad = [];
    private readonly string? _file;

    /// <param name="file">Where its progress is saved (<see cref="DefaultFile"/>); the simulation passes its own.</param>
    public UndervoltScan(int startOffset, string? file = null)
    {
        StartOffset = Offset = startOffset; // may be negative: Cancel puts it back as it was
        _file = file ?? DefaultFile;
        Save();
    }

    public static string DefaultFile => Path.Combine(AppSettings.Folder, "undervolt-scan.json");

    /// <summary>One control tick. Returns the offset to set now, or null for no change.</summary>
    public int? Tick(TimeSpan dt, uint? gpuLoad, bool failsafe, bool driverError, uint? coreMhz = null, double? watts = null)
    {
        if (Is != Phase.Running) return null;
        if (driverError) return Finish(backOff: true, "the NVIDIA driver reported an error");
        Paused = failsafe;
        if (failsafe) return null;
        if (gpuLoad >= HeavyLoadPercent)
        {
            LoadSoFar += dt;
            if (coreMhz is uint mhz && watts is double w)
            {
                var (m, p, n) = _underLoad.GetValueOrDefault(Offset);
                _underLoad[Offset] = (m + mhz, p + w, n + 1);
            }
        }
        if (LoadSoFar < StepAfter) return null;
        LoadSoFar = TimeSpan.Zero;
        if (Offset + StepMhz > AppSettings.CoreOffsetMaxMhz) return Finish(backOff: false, $"it reached {Offset:+0;-0;0} MHz, the most ReTweak sets");
        Offset += StepMhz;
        Save(); // before it's applied: a crash at this step is backed off at the next start
        return Offset;
    }

    /// <summary>You saw a crash the driver didn't report: back off and keep.</summary>
    public int Crashed() => Finish(backOff: true, "you said it crashed");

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

    /// <summary>Stop and put the offset back to where it started.</summary>
    public int Cancel()
    {
        Is = Phase.Cancelled;
        Why = "cancelled";
        Offset = StartOffset;
        Clear();
        return Offset;
    }

    private int Finish(bool backOff, string why)
    {
        Is = Phase.Done;
        Why = why;
        if (backOff) Offset = BackedOff(Offset);
        Clear();
        return Offset;
    }

    private static int BackedOff(int offset) => Math.Max(AppSettings.CoreOffsetMinMhz, offset - BackOffSteps * StepMhz);

    /// <summary>
    /// A scan an earlier run didn't finish: the offset it had reached and the one to keep instead, backed off when the PC
    /// crashed or ReTweak was ended (that step may be unstable), the starting one when ReTweak closed normally
    /// (<paramref name="file"/>'s Stopped). The record is removed. Null when there's none.
    /// </summary>
    public static (int Reached, int Keep, bool Stopped)? Unfinished(string? file = null)
    {
        file ??= DefaultFile;
        try
        {
            if (!File.Exists(file)) return null;
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(file));
            File.Delete(file);
            return saved is null ? null : (saved.Offset, saved.Stopped ? saved.StartOffset : BackedOff(saved.Offset), saved.Stopped);
        }
        catch (Exception ex)
        {
            Diag.Warn(DiagCategory.Settings, "couldn't read an unfinished undervolt scan", new { ex.Message });
            return null;
        }
    }

    private sealed record Saved(int StartOffset, int Offset, bool Stopped = false);

    private void Save(bool stopped = false)
    {
        try { TrustedPaths.WriteFileSafely(_file!, JsonSerializer.Serialize(new Saved(StartOffset, Offset, stopped))); }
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
        Phase.Running when Paused => $"Undervolt scan at {Offset:+0;-0;0} MHz: paused, the card is at a failsafe temperature",
        Phase.Running => $"Undervolt scan at {Offset:+0;-0;0} MHz: {(StepAfter - LoadSoFar).TotalMinutes:0.0} min of heavy load to the next step",
        Phase.Done => $"Undervolt scan done: kept {Offset:+0;-0;0} MHz ({Why})" + (Gain is { } g ? $"; {g}" : ""),
        _ => $"Undervolt scan stopped ({Why}): the core offset is {Offset:+0;-0;0} MHz",
    };
}
