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
    /// On Linux always root's, where the service (HOME=/root, linux/retweak.service) and the window's pkexec write it: from the
    /// caller's folder, `sudo -E ReTweak.Cli --set` looked in the user's, found none, and the service never saw the change.
    public static string OwnerFile => OperatingSystem.IsLinux() ? RootOwnerFile : Path.Combine(AppSettings.Folder, "service-owner");
    public const string RootOwnerFile = "/root/.local/share/ReTweak/service-owner";

    /// <summary>
    /// The service's alerts the window can't raise itself: not the temperatures, which it reads as you and checks
    /// with the same settings, or each would show twice; nor the fans when it reads their RPM itself.
    /// </summary>
    public static IEnumerable<Alert> OnlyFromService(IEnumerable<Alert> alerts, bool windowReadsFans = false) =>
        alerts.Where(a => a.Source != AlertSource.Temperature && !(windowReadsFans && a.Source == AlertSource.Fan));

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

    /// <summary>
    /// The settings file in use: on Linux the window's when the service follows it (<see cref="FollowedSettings"/>), else
    /// this user's (root's under sudo). The CLI's commands read and write this one; --run reads it through a
    /// <see cref="SettingsFollower"/> instead, whose read is timed.
    /// </summary>
    public static string SettingsFileInUse() => (OperatingSystem.IsLinux() ? FollowedSettings(out _) : null) ?? AppSettings.FilePath;
}

/// <summary>
/// The Linux service following the window's settings file (<see cref="ServiceLink.FollowedSettings"/>), checked every
/// <see cref="Every"/>: new settings only when the file changed and reads cleanly. Moved out of the CLI's --run loop so the
/// simulation can test it: that loop hung on a FIFO, applied defaults from a broken file and lost track of a removed
/// owner (audit, 2026-11-01).
/// </summary>
public sealed class SettingsFollower
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(5);
    public enum Outcome { Unchanged, Applied, Kept, Stopped }

    private readonly string? _ownerFile;
    private readonly Func<string, LoadResult?> _load;
    private readonly TimeSpan _timeout;
    private DateTime? _stamp;

    /// <summary>The settings file followed now, or null: none set, refused, or stopped.</summary>
    public string? FollowedPath { get; private set; }
    /// <summary>Why a set owner file wasn't followed (not a plain absolute path), or null.</summary>
    public string? Refused { get; }

    /// <param name="ownerFile">root's service-owner by default; a test passes its own.</param>
    /// <param name="load">Reads a settings file, null when it's missing; a test passes a slow one. An unreadable one isn't used.</param>
    /// <param name="timeout">How long a read may take: a FIFO in place of the file blocks it until someone writes.</param>
    public SettingsFollower(string? ownerFile = null, Func<string, LoadResult?>? load = null, TimeSpan? timeout = null)
    {
        _ownerFile = ownerFile;
        _load = load ?? LoadClean;
        _timeout = timeout ?? TimeSpan.FromSeconds(2);
        FollowedPath = ServiceLink.FollowedSettings(out string? refused, ownerFile);
        Refused = refused;
        _stamp = Stamp(FollowedPath);
    }

    /// <summary>What <see cref="Initial"/> reported about the file (a section reset for a bad value), or null.</summary>
    public string? InitialProblems { get; private set; }

    /// <summary>The followed settings for the start, or null when nothing is followed or the file won't read.</summary>
    public AppSettings? Initial()
    {
        if (FollowedPath is null) return null;
        (var settings, _, InitialProblems) = Read(FollowedPath);
        if (settings is null) _stamp = null; // try again at the next check, not only after the next save
        return settings;
    }

    /// <summary>
    /// One check. Applied: the file changed and read cleanly (Settings). Kept: it changed but is missing, unreadable or
    /// too slow, so the running settings stay (Load would give defaults: power 100 %, offsets 0, cap off). Stopped: the
    /// owner file is gone or no longer points at a plain path (Why). Unchanged otherwise.
    /// </summary>
    public (Outcome What, AppSettings? Settings, string? Why) Check()
    {
        if (FollowedPath is null) return (Outcome.Unchanged, null, null);
        string? now = ServiceLink.FollowedSettings(out string? why, _ownerFile);
        if (now is null)
        {
            FollowedPath = null;
            return (Outcome.Stopped, null, why ?? "service-owner removed");
        }
        var stamp = Stamp(now);
        bool changed = stamp != _stamp || now != FollowedPath;
        (FollowedPath, _stamp) = (now, stamp);
        if (!changed) return (Outcome.Unchanged, null, null);
        if (stamp is null) return (Outcome.Kept, null, "the file is missing");
        var (fresh, timedOut, problems) = Read(now);
        if (timedOut) _stamp = null; // slow, not broken: read it again next time even if it doesn't change
        // Why carries what Load reported, so the log keeps it (a section Checked reset still applies, and is said).
        return fresh is not null ? (Outcome.Applied, fresh, problems)
             : (Outcome.Kept, null, timedOut ? $"not read within {_timeout.TotalSeconds:0.#} s" : $"unreadable: {problems}");
    }

    // A read that never returns (a FIFO nobody writes) keeps its thread: at most MaxBlocked of them at once. Starting one
    // every check (5 s) while they blocked leaked a thread each time (review, 2026-11-03); one at a time kept a read that
    // was slow once from being retried after it got fast.
    private const int MaxBlocked = 3;
    private readonly List<(Task Read, string Path)> _blocked = [];

    private (AppSettings? Settings, bool TimedOut, string? Problems) Read(string path)
    {
        // Counted per path: once the followed file is fixed (a FIFO replaced by a file), its reads start again even with
        // the FIFO's still stuck (review, 2026-11-03).
        _blocked.RemoveAll(b => b.Read.IsCompleted);
        if (_blocked.Count(b => b.Path == path) >= MaxBlocked) return (null, true, null);
        // Its own thread, not the pool's: on a 2-core machine two or three stuck reads used up the pool, and the next read
        // waited on thread injection past the timeout, so a fixed file was never applied (seen on CI, 2026-11-04).
        var read = Task.Factory.StartNew(() => _load(path), TaskCreationOptions.LongRunning);
        if (!read.Wait(_timeout))
        {
            _blocked.Add((read, path));
            return (null, true, null);
        }
        var loaded = read.Result;
        var problems = loaded is { Problems.Count: > 0 } ? string.Join("; ", loaded.Problems) : null;
        // Unreadable: Load's defaults (power 100 %, offsets 0, cap off) aren't the window's settings.
        return (loaded is { Unreadable: false } ? loaded.Settings : null, false, problems);
    }

    // Missing: Load would give defaults (power 100 %, offsets 0, cap off), not "won't read" (review, 2026-11-01).
    private static LoadResult? LoadClean(string path) => File.Exists(path) ? AppSettings.Load(path) : null;

    private static DateTime? Stamp(string? path) => path is not null && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
}
