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

    public static void Save(string gpu, IReadOnlyList<double> corrections) =>
        Save("airflow.json", gpu, corrections.Select(c => Math.Round(c, 3)).ToArray(), "learned airflow");

    public static ThermalModelState? LoadThermal(string gpu) => Load<ThermalModelState>("thermal.json", gpu, "thermal model");

    public static void SaveThermal(string gpu, ThermalModelState state) => Save("thermal.json", gpu, state, "thermal model");

    private static T? Load<T>(string file, string gpu, string what) where T : class
    {
        string path = Path.Combine(AppSettings.Folder, file);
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

    private static void Save<T>(string file, string gpu, T value, string what)
    {
        string path = Path.Combine(AppSettings.Folder, file);
        try
        {
            Dictionary<string, T> all = [];
            if (File.Exists(path)) all = JsonSerializer.Deserialize<Dictionary<string, T>>(File.ReadAllText(path)) ?? [];
            all[gpu] = value;
            TrustedPaths.WriteFileSafely(path, JsonSerializer.Serialize(all));
            Diag.Info(DiagCategory.Fan, $"saved {what}", new { gpu, value });
        }
        catch (Exception ex) { Diag.Warn(DiagCategory.Fan, $"couldn't save {what}", new { ex.Message }); }
    }
}
