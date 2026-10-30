using System.Text.Json;

namespace ReTweak.Core;

/// <summary>
/// What the Linux service is doing, for the window (which runs as you and can only read): written every tick. Alerts are
/// its active ones: the connector pins are read as root, so only the service sees those, and the window shows and
/// notifies them.
/// </summary>
public sealed record ServiceStatus(DateTime Utc, string Version, FanMode Mode, string Text, AlertSeverity Severity,
                                   int PowerLimitPercent, bool PowerCut, string? SettingsFrom, IReadOnlyList<Alert>? Alerts = null,
                                   int? ClockCapMhz = null);

/// <summary>
/// Links the Linux service (root, from boot) and the window (you). The service writes its status to
/// /run/retweak/status.json, readable by everyone; the window shows it. And the service follows the window's settings
/// file, so changes there reach it: which file is in root's service-owner, written only when you turned the service
/// on from the window (behind your password), so only an administrator can point root at a settings file.
/// </summary>
public static class ServiceLink
{
    public const string StatusPath = "/run/retweak/status.json";
    /// <summary>A status older than this means the service isn't running (it writes every second).</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(10);
    /// <summary>In the service's (root's) folder: the settings file it follows.</summary>
    public static string OwnerFile => Path.Combine(AppSettings.Folder, "service-owner");

    /// <summary>
    /// The service's alerts the window can't raise itself: not the temperatures (temp:*), which it reads as you and
    /// checks with the same settings, or each would show twice.
    /// </summary>
    public static IEnumerable<Alert> OnlyFromService(IEnumerable<Alert> alerts) => alerts.Where(a => !a.Key.StartsWith("temp:", StringComparison.Ordinal));

    public static void WriteStatus(ServiceStatus status, string path = StatusPath)
    {
        try { TrustedPaths.WriteFileSafely(path, JsonSerializer.Serialize(status)); }
        catch (Exception ex) { Diag.Debug(DiagCategory.App, "couldn't write the service status", new { ex.Message }); }
    }

    /// <summary>The running service's status, or null when there's none (not installed, stopped) or it's stale.</summary>
    public static ServiceStatus? ReadStatus(DateTime nowUtc, string path = StatusPath)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var s = JsonSerializer.Deserialize<ServiceStatus>(File.ReadAllText(path));
            return s is not null && nowUtc - s.Utc < Fresh ? s : null;
        }
        catch (Exception) { return null; } // mid-replace or damaged: next second
    }

    /// <summary>
    /// The settings file the service follows, or null (none set: root's own). Refused, with a reason, when it isn't a
    /// plain absolute path: root must not be led through a symlink to some other file.
    /// </summary>
    public static string? FollowedSettings(out string? refused, string? ownerFile = null)
    {
        refused = null;
        ownerFile ??= OwnerFile;
        try
        {
            if (!File.Exists(ownerFile)) return null;
            string path = File.ReadAllText(ownerFile).Trim();
            if (!Path.IsPathFullyQualified(path) || !TrustedPaths.IsPlainPath(path)) { refused = $"{path} isn't a plain absolute path"; return null; }
            return path;
        }
        catch (Exception ex) { refused = ex.Message; return null; }
    }
}
