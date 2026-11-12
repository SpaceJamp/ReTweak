using System.Text.Json;

namespace ReTweak.Core;

/// <summary>
/// Keeps what Auto learned about each card between sessions, keyed by GPU name: the airflow table
/// (<see cref="AirflowModel"/>) in %LocalAppData%\ReTweak\airflow.json and the thermal model (<see cref="ThermalModel"/>) in
/// thermal.json. Losing either only means relearning.
/// </summary>
public static class AirflowStore
{
    public static IReadOnlyList<double>? Load(string gpu) => Load<double[]>("airflow.json", gpu, "learned airflow");

    /// <param name="level">Info at exit; the 10-minute saves pass Debug, or they'd fill the Info log with the whole table.</param>
    public static string? Save(string gpu, IReadOnlyList<double> corrections, DiagLevel level = DiagLevel.Info) =>
        Save("airflow.json", gpu, corrections.Select(c => Math.Round(c, 3)).ToArray(), "learned airflow", level);

    /// <summary>The correction learned on top of the thermal model (<see cref="FanController.Residual"/>).</summary>
    public static IReadOnlyList<double>? LoadResidual(string gpu) => Load<double[]>("airflow-residual.json", gpu, "learned model correction");

    public static string? SaveResidual(string gpu, IReadOnlyList<double> corrections, DiagLevel level = DiagLevel.Info) =>
        Save("airflow-residual.json", gpu, corrections.Select(c => Math.Round(c, 3)).ToArray(), "learned model correction", level);

    public static ThermalModelState? LoadThermal(string gpu) => Load<ThermalModelState>("thermal.json", gpu, "thermal model");

    public static string? SaveThermal(string gpu, ThermalModelState state, DiagLevel level = DiagLevel.Info) =>
        Save("thermal.json", gpu, state, "thermal model", level);

    /// <summary>Auto's learned fan curves per activity (fan-curves.json). <paramref name="folder"/>: the simulation's own.</summary>
    /// Activities by name as text: a name a build doesn't know (newer or older) is skipped, where a typed key failed the
    /// whole file and the next save then dropped every other GPU's curves (review, 2026-11-09).
    public static Dictionary<ActivityKind, double[]>? LoadCurves(string gpu, string? folder = null) =>
        Load<Dictionary<string, double[]?>>("fan-curves.json", gpu, "learned fan curves", folder) is { } named
            ? Named(named) : null;

    /// <summary>Exact activity names only: Enum.TryParse also took "1", "Idle,Gaming" and undefined numbers, and two keys for
    /// one activity threw from the constructor (review, 2026-11-09). The first of a duplicate wins.</summary>
    private static Dictionary<ActivityKind, double[]> Named(Dictionary<string, double[]?> named)
    {
        var known = Enum.GetNames<ActivityKind>().ToHashSet(StringComparer.Ordinal);
        var curves = new Dictionary<ActivityKind, double[]>();
        foreach (var (key, points) in named)
            if (points is not null && known.Contains(key)) curves.TryAdd(Enum.Parse<ActivityKind>(key), points);
        return curves;
    }

    /// <summary>Which Auto input the curves were learned on, saved beside them as <c>"SmartInput": [n]</c>: a number list like
    /// the curves, so an older build reading the file skips it as a name that isn't an activity. Null: not saved (older file).</summary>
    public static SmartInput? LoadCurvesInput(string gpu, string? folder = null) =>
        Load<Dictionary<string, double[]?>>("fan-curves.json", gpu, "learned fan curves", folder) is { } named
        && named.TryGetValue(InputKey, out var v) && v is [var n] && Enum.IsDefined((SmartInput)(int)n) && n == (int)n ? (SmartInput)(int)n : null;

    private const string InputKey = "SmartInput";

    public static string? SaveCurves(string gpu, Dictionary<ActivityKind, double[]> curves, DiagLevel level = DiagLevel.Info, string? folder = null,
                                     SmartInput? input = null)
    {
        var named = curves.ToDictionary(c => c.Key.ToString(), c => c.Value.Select(p => Math.Round(p, 3)).ToArray());
        if (input is SmartInput i) named[InputKey] = [(int)i];
        return Save("fan-curves.json", gpu, named, "learned fan curves", level, folder);
    }

    private static T? Load<T>(string file, string gpu, string what, string? folder = null) where T : class
    {
        string path = Path.Combine(folder ?? AppSettings.Folder, file);
        // Elevated, never through a link in your folder, as settings.json is read (review, 2026-11-03).
        if (TrustedPaths.IsElevated && !TrustedPaths.IsPlainPath(path)) return null;
        try
        {
            if (!File.Exists(path)) return null;
            var all = JsonSerializer.Deserialize<Dictionary<string, T>>(File.ReadAllText(path));
            return all is not null && all.TryGetValue(gpu, out var value) ? value : null;
        }
        catch (Exception ex)
        {
            Diag.Warn(DiagCategory.Fan, $"couldn't read {what}; starting fresh", new { ex.Message });
            return null;
        }
    }

    /// <returns>Why it wasn't saved, or null.</returns>
    private static string? Save<T>(string file, string gpu, T value, string what, DiagLevel level, string? folder = null)
    {
        string path = Path.Combine(folder ?? AppSettings.Folder, file);
        try
        {
            Dictionary<string, T> all = [];
            if (File.Exists(path))
            {
                try { all = JsonSerializer.Deserialize<Dictionary<string, T>>(File.ReadAllText(path)) ?? []; }
                catch (JsonException ex)
                {
                    // Damaged: every save failed on it until deleted by hand (audit, 2026-11-01). Start a new file.
                    Diag.Warn(DiagCategory.Fan, $"{what}: the saved file was damaged; starting a new one", new { ex.Message });
                }
            }
            all[gpu] = value;
            TrustedPaths.WriteFileSafely(path, JsonSerializer.Serialize(all));
            Diag.Write(level, DiagCategory.Fan, $"saved {what}", new { gpu, value });
            return null;
        }
        catch (Exception ex)
        {
            Diag.Warn(DiagCategory.Fan, $"couldn't save {what}", new { ex.Message });
            return $"{what}: {ex.Message}";
        }
    }
}
