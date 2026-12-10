using System.Text.Json;

namespace ReTweak.Core;

/// <summary>
/// Everything Auto learned about one card, loaded and saved whole: the airflow table, the thermal model, the correction
/// learned on top of it (<see cref="FanController.Residual"/>), the curves per activity and per recognised game, and the input
/// they were learned on.
/// A part that's null wasn't saved (or couldn't be read), and isn't written.
/// </summary>
public sealed record LearnedState(IReadOnlyList<double>? Airflow, ThermalModelState? Thermal, IReadOnlyList<double>? Residual,
                                  IReadOnlyDictionary<ActivityKind, double[]>? Curves, SmartInput? CurvesInput,
                                  IReadOnlyDictionary<string, double[]>? GameCurves = null);

/// <summary>
/// Keeps what Auto learned about each card between sessions, keyed by GPU name: the airflow table
/// (<see cref="AirflowModel"/>) in %LocalAppData%\ReTweak\airflow.json, the thermal model (<see cref="ThermalModel"/>) in
/// thermal.json, its correction in airflow-residual.json and the curves in fan-curves.json. Losing any only means relearning.
/// </summary>
public static class AirflowStore
{
    /// <summary>What was saved for <paramref name="gpu"/>. <paramref name="folder"/>: the simulation's own.</summary>
    public static LearnedState Load(string gpu, string? folder = null)
    {
        var airflow = Load<double[]>("airflow.json", gpu, "learned airflow", folder);
        var thermal = Load<ThermalModelState>("thermal.json", gpu, "thermal model", folder);
        var residual = Load<double[]>("airflow-residual.json", gpu, "learned model correction", folder);
        // Activities by name as text: a name a build doesn't know (newer or older) is skipped, where a typed key failed the
        // whole file and the next save then dropped every other GPU's curves (review, 2026-11-09).
        var named = Load<Dictionary<string, double[]?>>("fan-curves.json", gpu, "learned fan curves", folder);
        return new(airflow, thermal, residual, named is null ? null : Named(named), named is null ? null : CurvesInput(named),
                   named is null ? null : Games(named));
    }

    /// <param name="level">Info at exit; the 10-minute saves pass Debug, or they'd fill the Info log with the whole table.</param>
    /// <returns>Why a part wasn't saved (the first), or null. Every part is tried.</returns>
    public static string? Save(string gpu, LearnedState state, DiagLevel level = DiagLevel.Info, string? folder = null)
    {
        // All of it, empty too: skipping an empty one left the old file to come back at the next start, after a reset whose
        // save failed, or a correction learned against a model that was dropped (review, 2026-11-05).
        string?[] errors =
        [
            state.Airflow is { } airflow ? Save("airflow.json", gpu, airflow.Select(c => Math.Round(c, 3)).ToArray(), "learned airflow", level, folder) : null,
            state.Thermal is { } thermal ? Save("thermal.json", gpu, thermal, "thermal model", level, folder) : null,
            state.Residual is { } residual ? Save("airflow-residual.json", gpu, residual.Select(c => Math.Round(c, 3)).ToArray(), "learned model correction", level, folder) : null,
            state.Curves is { } curves ? SaveCurves(gpu, curves, state.GameCurves, state.CurvesInput, level, folder) : null,
        ];
        return errors.FirstOrDefault(e => e is not null);
    }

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
    private static SmartInput? CurvesInput(Dictionary<string, double[]?> named) =>
        named.TryGetValue(InputKey, out var v) && v is [var n] && Enum.IsDefined((SmartInput)(int)n) && n == (int)n ? (SmartInput)(int)n : null;

    private const string InputKey = "SmartInput";

    /// <summary>The games' own curves, saved as "game:name": an older build skips them as names that aren't activities.</summary>
    private static Dictionary<string, double[]> Games(Dictionary<string, double[]?> named)
    {
        var games = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, points) in named)
            if (points is not null && key.StartsWith(CurveName.GamePrefix, StringComparison.Ordinal) && key.Length > CurveName.GamePrefix.Length)
                games.TryAdd(key[CurveName.GamePrefix.Length..], points);
        return games;
    }

    private static string? SaveCurves(string gpu, IReadOnlyDictionary<ActivityKind, double[]> curves, IReadOnlyDictionary<string, double[]>? games,
                                      SmartInput? input, DiagLevel level, string? folder)
    {
        var named = curves.ToDictionary(c => c.Key.ToString(), c => c.Value.Select(p => Math.Round(p, 3)).ToArray());
        foreach (var (game, points) in games ?? new Dictionary<string, double[]>())
            named[CurveName.Of(ActivityKind.Gaming, game)] = points.Select(p => Math.Round(p, 3)).ToArray();
        if (input is SmartInput i) named[InputKey] = [(int)i];
        return Save("fan-curves.json", gpu, named, "learned fan curves", level, folder);
    }

    /// <summary>Also the connector wear history's (<see cref="ConnectorWear"/>), under its own log category.</summary>
    internal static T? Load<T>(string file, string gpu, string what, string? folder = null, DiagCategory cat = DiagCategory.Fan) where T : class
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
            Diag.Warn(cat, $"couldn't read {what}; starting fresh", new { ex.Message });
            return null;
        }
    }

    /// <returns>Why it wasn't saved, or null.</returns>
    internal static string? Save<T>(string file, string gpu, T value, string what, DiagLevel level, string? folder = null, DiagCategory cat = DiagCategory.Fan)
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
                    Diag.Warn(cat, $"{what}: the saved file was damaged; starting a new one", new { ex.Message });
                }
            }
            all[gpu] = value;
            TrustedPaths.WriteFileSafely(path, JsonSerializer.Serialize(all));
            Diag.Write(level, cat, $"saved {what}", new { gpu, value });
            return null;
        }
        catch (Exception ex)
        {
            Diag.Warn(cat, $"couldn't save {what}", new { ex.Message });
            return $"{what}: {ex.Message}";
        }
    }
}

/// <summary>
/// What Auto learned about one card, kept on disk for the ReTweak driving its fans: loaded at start, saved every
/// <see cref="SaveEvery"/> and at exit, and forgotten on request. <paramref name="folder"/>: the simulation's own.
/// </summary>
public sealed class LearnedKeeper(string gpu, FanController fan, Func<long> ticks, string? folder = null)
{
    public static readonly TimeSpan SaveEvery = TimeSpan.FromMinutes(10);
    private long _nextSave = ticks() + (long)SaveEvery.TotalMilliseconds;

    /// <summary>What Auto learned about this card last time.</summary>
    public static LearnedState Load(string gpu, string? folder = null)
    {
        var learned = AirflowStore.Load(gpu, folder);
        // Once at Info: none for this GPU (a first start, a new card, a file that couldn't be read) starts every activity
        // from the default curve (review, 2026-11-09).
        if (learned.Curves is null) Diag.Info(DiagCategory.Fan, "no learned fan curves loaded; every activity starts from the default curve", new { gpu });
        return learned;
    }

    /// <summary>
    /// Saved every 10 minutes as well as at exit: a reboot or shutdown ends ReTweak without that, and the thermal model
    /// lost two sessions' learning so (6,159 readings back to 507, 2026-10-29).
    /// </summary>
    public void Tick()
    {
        if (ticks() < _nextSave) return;
        _nextSave = ticks() + (long)SaveEvery.TotalMilliseconds;
        Save(DiagLevel.Debug);
    }

    /// <summary>
    /// The airflow table, thermal model, its correction and the curves, to airflow.json, thermal.json, airflow-residual.json
    /// and fan-curves.json. Copies under the controller's lock: the exit save can run on another thread while a tick is
    /// mid-lesson. Why a part wasn't saved, or null.
    /// </summary>
    public string? Save(DiagLevel level = DiagLevel.Info) => AirflowStore.Save(gpu, fan.LearnedCopy(), level, folder);

    /// <summary>Forgets it here and in the files. Why the files weren't written, or null.</summary>
    public string? Reset()
    {
        fan.ResetLearning();
        string? error = Save();
        Diag.Info(DiagCategory.Fan, "learning reset", new { gpu, error });
        return error;
    }
}
