using ReTweak.Core;

/// <summary><c>--replay</c>: a logged session through the current alert engine.</summary>
static class Replay
{
    /// <summary>Feeds a logged CSV (from --alerts --log) through the current alert engine.</summary>
    public static int Run(string path)
    {
        var engine = new AlertEngine();
        int raised = 0;
        DateTime t = default;
        engine.Raised += a => { raised++; Console.WriteLine($"  {t:HH:mm:ss.f}  {a.Severity,-8} {a.Title}: {a.Detail}"); };
        engine.Cleared += k => Console.WriteLine($"  {t:HH:mm:ss.f}  cleared  {k}");

        var lines = File.ReadAllLines(path).Skip(1).Where(l => l.Length > 0).ToList();
        DateTime? first = null;
        foreach (var line in lines)
        {
            // Pins with a bad read (the bad_pins column) are skipped as the live alert engine did; older logs have none.
            (t, var r) = CsvLogger.Parse(line);
            first ??= t;
            engine.Connector.Process(new ConnectorFrame(t, t - first.Value, r, r));
        }
        Console.WriteLine($"Replayed {lines.Count} frames over {(t - first.GetValueOrDefault()).TotalMinutes:F1} min: {raised} alert(s).");
        return raised;
    }
}
