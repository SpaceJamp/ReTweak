using System.Text.Json;

namespace ReTweak.Core;

/// <summary>
/// What the diagnostic log says before an undervolt scan: the clock your loads hold uncapped (a cap there keeps it at
/// less voltage), the offset an earlier scan kept under the same cap (start near it instead of from 0), the lowest
/// positive offset the NVIDIA driver crashed at (the scan will likely end below it), and whether your loads run over the
/// scan's temperature limit (it would pause). Read from the Info log's minute summaries and events.
/// </summary>
/// <param name="CapMhz">A cap to use instead of yours, or null.</param>
/// <param name="StartOffsetMhz">An offset to start the scan from instead of yours, or null.</param>
/// <param name="Notes">What was found, one sentence each; empty when the log has nothing to go on.</param>
public sealed record ScanAdvice(int? CapMhz, int? StartOffsetMhz, IReadOnlyList<string> Notes)
{
    public const int MinMinutes = 10, HeavyTicksPerMinute = 30;
    public static readonly TimeSpan LookBack = TimeSpan.FromDays(30);

    /// <summary>From the log files in <paramref name="folders"/> (missing or unreadable ones skipped).</summary>
    public static ScanAdvice FromLogs(AppSettings s, DateTime nowUtc, params string?[] folders)
    {
        var lines = new List<string>();
        foreach (var folder in folders.OfType<string>().Distinct())
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*.jsonl"))
                {
                    if (File.GetLastWriteTimeUtc(file) < nowUtc - LookBack) continue;
                    // Shared read: the current file is open for writing. Only the lines used are kept (the Debug log is large).
                    using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                    while (reader.ReadLine() is { } line)
                        if (line.Contains("\"msg\":\"minute\"") || line.Contains("\"msg\":\"driver error\"") || line.Contains("\"msg\":\"undervolt scan ended\""))
                            lines.Add(line);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* not ours to read, or gone */ }
        }
        return From(lines, s, nowUtc);
    }

    /// <summary>From log lines (JSON, as Diag writes them). Public for the simulation.</summary>
    public static ScanAdvice From(IEnumerable<string> lines, AppSettings s, DateTime nowUtc)
    {
        var clocks = new List<double>();
        var hot = new List<double>();
        int cappedMinutes = 0;
        int? crashAt = null;
        DateTime crashWhen = default;
        (int Offset, DateTime When)? lastScan = null;
        foreach (var line in lines)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var when = root.GetProperty("t").GetDateTimeOffset().UtcDateTime;
                if (when < nowUtc - LookBack || !root.TryGetProperty("data", out var data)) continue;
                switch (root.GetProperty("msg").GetString())
                {
                    case "minute" when Int(data, "HeavyTicks") >= HeavyTicksPerMinute:
                        if (Num(data, "HeavyHotspotMaxC") is double h) hot.Add(h);
                        if (Int(data, "CapMhz") is not null) cappedMinutes++;
                        else if (Num(data, "HeavyClockMhz") is double mhz) clocks.Add(mhz);
                        break;
                    case "driver error" when Int(data, "coreOffsetMhz") is int o && o > 0 && (crashAt is null || o < crashAt):
                        (crashAt, crashWhen) = (o, when);
                        break;
                    // Kept under the cap you have now (older lines don't say: taken as yours).
                    case "undervolt scan ended" when data.TryGetProperty("phase", out var ph) && ph.GetString() == "Done"
                                                     && (Int(data, "Cap") ?? s.CoreClockCapMhz) == s.CoreClockCapMhz
                                                     && Int(data, "Offset") is int kept && (lastScan is null || when > lastScan.Value.When):
                        lastScan = (kept, when);
                        break;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { /* a torn or odd line */ }
        }

        var notes = new List<string>();
        int? cap = null, start = null;
        if (clocks.Count >= MinMinutes)
        {
            double median = Median(clocks);
            int suggested = Math.Clamp((int)(median / 15) * 15, AppSettings.CoreClockCapMinMhz, AppSettings.CoreClockCapMaxMhz);
            notes.Add($"Under heavy load without a cap your card held a median {median:N0} MHz ({clocks.Count} minutes): " +
                      $"a cap of {suggested:N0} MHz keeps that clock at less voltage.");
            if (Math.Abs(suggested - s.CoreClockCapMhz) >= 15) cap = suggested;
        }
        else if (cappedMinutes >= MinMinutes)
            notes.Add("Your logged heavy loads all ran under a cap, so there's no uncapped clock to suggest one from.");
        if (lastScan is { } ls && ls.Offset > s.CoreClockOffsetMhz)
        {
            // A little under it: the coarse pass reaches it in two steps, and the card may have changed since.
            int from = Math.Max(s.CoreClockOffsetMhz, (ls.Offset - 2 * UndervoltScan.CoarseStepMhz) / 15 * 15);
            notes.Add($"Your last scan under this cap kept {ls.Offset:+0;-0;0} MHz ({ls.When.ToLocalTime():d}).");
            if (from > s.CoreClockOffsetMhz) start = from;
        }
        if (crashAt is int c)
        {
            notes.Add($"The NVIDIA driver crashed with the core offset at {c:+0;-0;0} MHz ({crashWhen.ToLocalTime():d}): the scan will likely end below that.");
            if (start >= c)
            {
                // Not at or past a crash: start two coarse steps under it, or not at all.
                int below = (c - 2 * UndervoltScan.CoarseStepMhz) / 15 * 15;
                start = below > s.CoreClockOffsetMhz ? below : null;
            }
        }
        if (hot.Count >= MinMinutes && Percentile90(hot) is var p90 && p90 >= s.ScanHotLimitC)
            notes.Add($"Under heavy load your hotspot reached {p90:0} °C or more in 1 minute in 10, over the scan's {s.ScanHotLimitC} °C limit: it would " +
                      "pause there. Use a lighter load (a game instead of a stress test) or raise the limit in Settings → Clocks.");
        if (start is int st) notes.Add($"Suggested: start the scan at {st:+0;-0;0} MHz instead of {s.CoreClockOffsetMhz:+0;-0;0} MHz.");
        if (notes.Count == 0)
            notes.Add($"The diagnostic log has under {MinMinutes} minutes of heavy load to go on: with diagnostics on (Info or more), " +
                      "ReTweak suggests a cap and a starting point next time.");
        return new(cap, start, notes);
    }

    private static int? Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;
    private static double? Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    private static double Median(List<double> v) { var o = v.Order().ToList(); return o.Count % 2 == 1 ? o[o.Count / 2] : (o[o.Count / 2 - 1] + o[o.Count / 2]) / 2; }
    private static double Percentile90(List<double> v) { var o = v.Order().ToList(); return o[(int)Math.Floor(0.9 * (o.Count - 1))]; }
}
