using ReTweak.Core;
using System.Text.Json;

/// <summary>
/// <c>--curve-report</c>: Auto's learned curve from the diagnostic logs' Info lines ("curve minute", "curve learned",
/// "curve kept"), per activity, to fine-tune it from. Read-only.
/// </summary>
public static class CurveReport
{
    public sealed record ActivityReport(string Activity, double Minutes, double FanChangesPerMinute, double? FanAvg, double InputAvgC,
                                        double TargetC, double LimitMinutes, int StepsDown, int StepsUp, int Kept,
                                        IReadOnlyList<(string Reason, int Ticks)> TopBlocked, double[] LatestCurve, double TopC = 72);

    private sealed class Acc
    {
        public int Down, Up, Kept;
        public double LimitTicks, InputTicks;
        public double Ticks, FanTicks, Changes, Fan, Input, Target; // weighted by ticks: a minute closed early counts for less
        public double[] Curve = [];
        public double TopC = 72;
        public Dictionary<string, int> Blocked = [];
    }

    /// <summary>A longer line isn't one of ours (and isn't held to find out).</summary>
    public const int MaxLineChars = 1024 * 1024;

    public static IReadOnlyList<ActivityReport> Read(IEnumerable<string> jsonlLines)
    {
        var by = new Dictionary<string, Acc>();
        Acc For(string a) => by.TryGetValue(a, out var x) ? x : by[a] = new Acc();
        foreach (var line in jsonlLines)
        {
            if (line.Length > MaxLineChars || !line.Contains("\"msg\":\"curve ", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string msg = root.GetProperty("msg").GetString() ?? "";
                if (!root.TryGetProperty("data", out var d)) continue;
                if (msg == "curve minute")
                {
                    var m = d.Deserialize<CurveMinuteSummary>();
                    if (m is null) continue;
                    var a = For(m.Activity);
                    int ticks = Math.Max(1, m.Ticks);
                    a.Ticks += ticks;
                    a.Changes += m.FanChanges;
                    if (m.FanAvg is double f) (a.FanTicks, a.Fan) = (a.FanTicks + ticks, a.Fan + f * ticks);
                    if (m.InputAvgC is double inC) (a.InputTicks, a.Input) = (a.InputTicks + ticks, a.Input + inC * ticks);
                    a.Target = m.TargetC;
                    a.LimitTicks += m.LimitTicks;
                    a.Curve = m.Curve ?? a.Curve; // a damaged line
                    a.TopC = m.TopC;
                    foreach (var (reason, n) in m.Blocked) a.Blocked[reason] = a.Blocked.GetValueOrDefault(reason) + n;
                }
                else if (msg == CurveKept.Message && d.Deserialize<CurveKept>() is { } kept) For(kept.Activity ?? "?").Kept++;
                else if (msg == CurveLearned.Message && d.Deserialize<CurveLearned>() is { } learned)
                {
                    var a = For(learned.Activity ?? "?");
                    if (learned.Step < 0) a.Down++;
                    else a.Up++;
                    a.Curve = learned.After ?? a.Curve;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { } // not ours, or cut short
        }
        return by.Select(kv => new ActivityReport(kv.Key, Math.Round(kv.Value.Ticks / 60, 1),
                Math.Round(kv.Value.Ticks > 0 ? kv.Value.Changes / (kv.Value.Ticks / 60) : 0, 2),
                kv.Value.FanTicks > 0 ? Math.Round(kv.Value.Fan / kv.Value.FanTicks, 1) : null,
                Math.Round(kv.Value.InputTicks > 0 ? kv.Value.Input / kv.Value.InputTicks : 0, 1), kv.Value.Target, Math.Round(kv.Value.LimitTicks / 60, 1),
                kv.Value.Down, kv.Value.Up, kv.Value.Kept,
                kv.Value.Blocked.OrderByDescending(b => b.Value).Take(3).Select(b => (b.Key, b.Value)).ToList(), kv.Value.Curve, kv.Value.TopC))
            .OrderByDescending(r => r.Minutes).ToList();
    }

    /// <summary>
    /// The lines of <paramref name="r"/>, skipping any longer than <paramref name="maxChars"/> without holding it: ReadLine
    /// built a whole newline-less file in memory before the length check could skip it (review, 2026-11-09).
    /// </summary>
    public static IEnumerable<string> ReadLines(TextReader r, int maxChars)
    {
        var sb = new System.Text.StringBuilder();
        bool tooLong = false;
        int c;
        while ((c = r.Read()) != -1)
        {
            if (c == '\r') continue; // not part of the line, and not counted toward the cap (CRLF logs)
            if (c == '\n')
            {
                if (!tooLong) yield return sb.ToString();
                sb.Clear();
                tooLong = false;
            }
            else if (!tooLong && (sb.Append((char)c).Length > maxChars)) { tooLong = true; sb.Clear(); }
        }
        if (!tooLong && sb.Length > 0) yield return sb.ToString();
    }

    public static void Print(IReadOnlyList<ActivityReport> report, TextWriter w)
    {
        if (report.Count == 0) { w.WriteLine("No Curve-style minutes in these logs yet (Auto with Auto style: Curve, diagnostics at Events or more)."); return; }
        w.WriteLine($"Starting curve, {string.Join(" ", LearnedCurve.Spread(report[0].TopC).Select(t => $"{t:0}°"))}:");
        w.WriteLine($"  {string.Join(" ", LearnedCurve.StartPercents.Select(p => $"{p,3:0}"))}");
        foreach (var r in report)
        {
            w.WriteLine();
            w.WriteLine($"{r.Activity}: {r.Minutes:0.#} min, input {r.InputAvgC:F1} °C against {r.TargetC:0} °C, fan {r.FanAvg?.ToString("F0") ?? "-"} %, " +
                        $"{r.FanChangesPerMinute:F1} fan changes a minute, a limit over its target for {r.LimitMinutes:0.#} min");
            w.WriteLine($"  tuning: {r.StepsDown} down, {r.StepsUp} up, {r.Kept} kept in the band");
            if (r.TopBlocked.Count > 0) w.WriteLine($"  blocked most by: {string.Join(", ", r.TopBlocked.Select(b => $"{b.Reason} ({b.Ticks} s)"))}");
            if (r.LatestCurve.Length > 0) w.WriteLine($"  curve now: {string.Join(" ", r.LatestCurve.Select(p => $"{p,3:0}"))}" +
                                                      (r.TopC != report[0].TopC ? $" (45-{r.TopC:0} °C)" : ""));
        }
    }
}
