using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ReTweak.Core;

/// <summary>User settings, stored as JSON in %LocalAppData%\ReTweak\settings.json (~/.local/share/ReTweak on Linux).</summary>
public sealed record AppSettings
{
    // Create: without it .NET returns "" when ~/.local/share doesn't exist yet (a fresh Linux account), and settings and
    // logs landed in "ReTweak" under whatever folder ReTweak was started from (seen in Arch WSL, 2026-10-27).
    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "ReTweak");
    public static string FilePath =>Path.Combine(Folder, "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public AlertOptions Alerts { get; init; } = new();
    public FanOptions Fans { get; init; } = new();
    /// <summary>Closing the window keeps ReTweak monitoring in the tray.</summary>
    public bool CloseToTray { get; init; } = true;
    public bool Toasts { get; init; } = true;
    public bool LogConnector { get; init; }
    /// <summary>Diagnostic log level (Off by default); files go to %LocalAppData%\ReTweak\diagnostics.</summary>
    public DiagLevel DiagnosticsLevel { get; init; } = DiagLevel.Off;
    public string LogFolder { get; init; } = Path.Combine(Folder, "logs");
    /// <summary>
    /// Power limit in % of the card's default (100 = leave it at the default). Less power means less heat for the
    /// fans to move, for a few % of performance. Applied when ReTweak runs as administrator; clamped to what the
    /// driver allows. The driver resets it at reboot and ReTweak applies it again when it starts.
    /// </summary>
    public int PowerLimitPercent { get; init; } = 100;
    /// <summary>
    /// While a critical connector alert is active (a pin over its current, current imbalance, pin voltages diverging or
    /// a pin's voltage too low), cut the power limit to the driver's minimum; give it back 60 s after the pins are normal.
    /// Like MSI's GPU Safeguard+, but from the card's own pin readings (ASUS Power Detector+). Off by default.
    /// </summary>
    public bool ConnectorPowerCut { get; init; }
    /// <summary>The range accepted on load and in the Settings dialog (the driver's own range applies on top).</summary>
    // Never above the card's default: more power is overclocking, and more current through the 12V-2x6 connector ReTweak
    // watches. The user's rule (2026-11-03); 150 was the driver's range.
    public const int PowerLimitMinPercent = 50, PowerLimitMaxPercent = 100;

    /// <summary>
    /// Core and memory clock offsets at full performance (MHz; 0 = leave the card alone). They shift the clocks'
    /// voltage-frequency curves, so the same voltage runs a higher (or lower) clock; ReTweak never sets voltages. The
    /// memory clock ReTweak shows is the effective rate (twice NVML's), so it moves by the memory offset: +200 took an RTX 5080
    /// from 30002 to 30202 MHz at P0 (NVML: 15001 to 15101).
    /// Applied as administrator, clamped to the driver's range, each time ReTweak starts. They stay set after it exits.
    /// ReTweak doesn't overclock: both are 0 or below, except a positive core offset while the undervolt caps the clock.
    /// </summary>
    public int CoreClockOffsetMhz { get; init; }
    public int MemoryClockOffsetMhz { get; init; }

    /// <summary>
    /// Undervolt, off until you turn it on: caps the core clock at <see cref="CoreClockCapMhz"/> (never above the card's
    /// own top clock), which then allows a positive core offset. The offset lifts the voltage-frequency curve, so the card
    /// reaches the cap at a lower voltage; the cap stops it going any faster. ReTweak never sets a voltage: the driver
    /// picks it. Like the offsets, the cap stays set after ReTweak exits, until it's turned off or the PC restarts.
    /// </summary>
    public bool UndervoltEnabled { get; init; }

    /// <summary>
    /// The core clock never above the card's rated boost (2,760 MHz on an RTX 5080 Astral OC), through the same clock cap the
    /// undervolt uses: GPU Boost otherwise runs past it when there's headroom (~2,900 MHz in games, log 2026-11-03). On by
    /// default; with the undervolt on, the lower of the two caps holds. Needs the driver to report the rated boost (Windows).
    /// </summary>
    public bool CapAtRatedBoost { get; init; } = true;
    public int CoreClockCapMhz { get; init; } = 2700;
    public const int CoreClockCapMinMhz = 500, CoreClockCapMaxMhz = 4000;

    /// <summary>
    /// The version of the window's disclaimer (warranty, liability) that was accepted, 0 for none. Until the current one
    /// is accepted ReTweak does nothing; changing its terms raises the version, so they're asked again.
    /// </summary>
    public int DisclaimerVersion { get; init; }

    /// <summary>Linux: the window has asked once whether to turn on the systemd service (it asks only while it's installed but off).</summary>
    public bool ServicePromptShown { get; init; }

    /// <summary>
    /// Settings this build doesn't know, kept and written back unchanged: an older build saving used to drop them (a test
    /// build from before the disclaimer lost its accepted version, 2026-10-30). Here and in Fans and Alerts.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; init; }
    /// <summary>The ranges accepted on load and in Settings: what an RTX 5080 reports (driver 621.01). The driver's own range applies on top.</summary>
    /// A positive core offset only with the undervolt (it's capped there); no positive memory offset (an overclock).
    public const int CoreOffsetMinMhz = -1000, CoreOffsetMaxMhz = 1000, MemoryOffsetMinMhz = -2000, MemoryOffsetMaxMhz = 0;

    /// <summary>
    /// The first thing wrong with these settings, in the Settings dialog's words, or null: the one check behind the dialog
    /// and --set, so they can't disagree. (Loading repairs instead: Checked resets just the section that's wrong.)
    /// </summary>
    public string? Problem()
    {
        try
        {
            return PowerLimitPercent is < PowerLimitMinPercent or > PowerLimitMaxPercent
                ? $"Power limit must be {PowerLimitMinPercent}-{PowerLimitMaxPercent} %: ReTweak doesn't raise it above the card's default."
                : ClockOffsetProblem() ?? Fans?.Validate() ?? (Alerts is null ? null : Validate(Alerts));
        }
        catch (Exception ex) { return ex.Message; } // a section in a shape Validate didn't expect
    }

    /// <summary>Why the clock offsets are out of range, in the dialog's words, or null.</summary>
    public string? ClockOffsetProblem() =>
        CoreClockOffsetMhz < CoreOffsetMinMhz || CoreClockOffsetMhz > (UndervoltEnabled ? CoreOffsetMaxMhz : 0)
            ? UndervoltEnabled ? $"Core clock offset must be {CoreOffsetMinMhz} to +{CoreOffsetMaxMhz} MHz."
              : $"Core clock offset must be {CoreOffsetMinMhz} to 0 MHz: ReTweak doesn't overclock (a positive offset needs the undervolt on)."
        : MemoryClockOffsetMhz is < MemoryOffsetMinMhz or > MemoryOffsetMaxMhz
            ? $"Memory clock offset must be {MemoryOffsetMinMhz} to 0 MHz: ReTweak doesn't overclock."
        : UndervoltEnabled && CoreClockCapMhz is < CoreClockCapMinMhz or > CoreClockCapMaxMhz
            ? $"Undervolt clock cap must be {CoreClockCapMinMhz} to {CoreClockCapMaxMhz} MHz."
        : null;

    /// <summary>What <see cref="Load"/> had to replace with defaults, for the diagnostic log (it runs before logging starts).</summary>
    /// Per thread: the Linux service reads on a background thread, and a slow read still running wrote over the problems
    /// of the next one, so a broken file read as clean (review, 2026-11-01).
    public static IReadOnlyList<string> LoadProblems { get => _loadProblems ?? []; private set => _loadProblems = value; }
    [ThreadStatic] private static IReadOnlyList<string>? _loadProblems;

    private const int MaxFrames = 10_000;

    /// <summary>
    /// The file as it was, beside it as .bad: written once per different content (every start rewrote it, so a second bad
    /// version replaced the first, the only copy of it), the one before kept as .bad.1 (review, 2026-11-03).
    /// </summary>
    private static void KeepBad(string path, string text)
    {
        try
        {
            string bad = path + ".bad";
            if (File.Exists(bad))
            {
                string before = ReadChecked(bad); // a planted link there must not be copied to .bad.1 by an elevated ReTweak
                if (before == text) return;
                TrustedPaths.WriteFileSafely(bad + ".1", before);
            }
            TrustedPaths.WriteFileSafely(bad, text);
        }
        catch (Exception) { /* best effort */ }
    }
    private const int MaxFileBytes = 1024 * 1024;

    /// <summary>
    /// A copy of a broken file is kept beside it, unless elevated where the read can't be tied to the file checked (Linux,
    /// for now): swapped for a link, a protected file's text would land in the user's folder.
    /// </summary>
    public static bool KeepsBadCopy => !TrustedPaths.IsElevated || OperatingSystem.IsWindows();

    private static string ReadChecked(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        // On the open file, not the name: root reads the window's, which its user controls (a 2 GB one, every 5 s).
        if (file.Length > MaxFileBytes) throw new IOException($"over {MaxFileBytes / 1024} kB");
        if (TrustedPaths.IsElevated && !TrustedPaths.OpenedAsNamed(file.SafeFileHandle, path))
            throw new IOException($"{path} is a link; not reading it as administrator.");
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    /// <param name="path">Another settings file (the Linux service following the window's); this user's by default.</param>
    public static AppSettings Load(string? path = null)
    {
        path ??= FilePath;
        LoadProblems = [];
        // Elevated (or root), never through a junction or symlink in your folder: it could point at a file you can't read.
        if (TrustedPaths.IsElevated && !TrustedPaths.IsPlainPath(path))
        {
            LoadProblems = [$"settings.json unreadable, using defaults: {path} is (or is inside) a junction or symlink"];
            return new();
        }
        string? text = null;
        try
        {
            if (!File.Exists(path)) return new();
            text = ReadChecked(path);
            var loaded = Checked(JsonSerializer.Deserialize<AppSettings>(text, Json) ?? new());
            // A section reset for one bad value (the fan curve, the alerts, the offsets) is written over the file at the next
            // save: the file as it was is kept beside it, as an unreadable one is (review, 2026-11-03).
            if (LoadProblems.Count > 0 && KeepsBadCopy) KeepBad(path, text);
            return loaded;
        }
        catch (Exception ex)
        {
            LoadProblems = [$"settings.json unreadable, using defaults: {ex.Message}"]; // rather than refuse to monitor
            // Kept, so the first save of the defaults doesn't erase a file with one typo in it (audit, 2026-11-01).
            if (text is not null && KeepsBadCopy) KeepBad(path, text);
        }
        return new();
    }

    /// <summary>
    /// The same checks the Settings dialog applies, on what was read from disk. settings.json can be edited
    /// (or damaged) outside ReTweak, and the elevated app drives the fans from it: a failsafe at 1000 °C or
    /// an empty curve must not be trusted. A section that fails falls back to its defaults.
    /// </summary>
    internal static AppSettings Checked(AppSettings s)
    {
        var problems = new List<string>();
        var fans = s.Fans;
        // "Gaming": null in a hand-edited file threw below, and the catch in Load put the whole file to defaults (power
        // 100 %, offsets 0): that activity goes back to its default instead, or is dropped if it has none (review, 2026-11-09).
        if (fans?.Activities is { } withNulls && withNulls.Any(a => a.Value is null))
        {
            problems.Add("an empty activity was reset to its defaults");
            fans = fans with
            {
                Activities = withNulls.Select(a => (a.Key, Value: a.Value ?? FanOptions.DefaultActivities.GetValueOrDefault(a.Key)))
                                      .Where(a => a.Value is not null).ToDictionary(a => a.Key, a => a.Value!),
            };
        }
        // An activity power limit or cap out of range drops just that value (yours applies), not the whole fan section.
        if (fans?.Activities is { } acts && acts.Any(a => a.Value.PowerLimitPercent is < PowerLimitMinPercent or > PowerLimitMaxPercent))
        {
            problems.Add("an activity power limit outside " + $"{PowerLimitMinPercent}-{PowerLimitMaxPercent} % was dropped");
            fans = fans with { Activities = acts.ToDictionary(a => a.Key, a => a.Value.PowerLimitPercent is < PowerLimitMinPercent or > PowerLimitMaxPercent
                                                                     ? a.Value with { PowerLimitPercent = null } : a.Value) };
        }
        if (fans?.Activities is { } acts2 && acts2.Any(a => a.Value.CoreClockCapMhz is < CoreClockCapMinMhz or > CoreClockCapMaxMhz))
        {
            problems.Add("an activity undervolt cap outside " + $"{CoreClockCapMinMhz}-{CoreClockCapMaxMhz} MHz was dropped");
            fans = fans with { Activities = acts2.ToDictionary(a => a.Key, a => a.Value.CoreClockCapMhz is < CoreClockCapMinMhz or > CoreClockCapMaxMhz
                                                                      ? a.Value with { CoreClockCapMhz = null } : a.Value) };
        }
        // The 0 RPM gap is brought into range: out of it, Validate reset the whole fan section (curve, failsafes) over a value
        // that does nothing with 0 RPM off (review, 2026-11-09).
        if (fans is not null && fans.SmartIdleStopGapC is < 1 or > 15 or double.NaN)
        {
            problems.Add("Auto's 0 RPM gap was brought into 1-15 °C");
            fans = fans with { SmartIdleStopGapC = double.IsNaN(fans.SmartIdleStopGapC) ? 5 : Math.Clamp(fans.SmartIdleStopGapC, 1, 15) };
        }
        // The curve's top point too, for the same reason (2026-11-12).
        if (fans is not null && (fans.SmartCurveTopC is < 60 or > 90 || double.IsNaN(fans.SmartCurveTopC) || fans.SmartCurveTopPercent is < 20 or > 100))
        {
            problems.Add("Auto's curve top was brought into 60-90 °C and 20-100 %");
            fans = fans with
            {
                SmartCurveTopC = double.IsNaN(fans.SmartCurveTopC) ? new FanOptions().SmartCurveTopC : Math.Clamp(fans.SmartCurveTopC, 60, 90),
                SmartCurveTopPercent = Math.Clamp(fans.SmartCurveTopPercent, 20, 100),
            };
        }
        // The stop temperature too: one value out of 25-70 lost the mode, the curve and every target (review, 2026-11-10).
        if (fans is not null && fans.SmartIdleStopBelowC is < 25 or > 70 or double.NaN)
        {
            problems.Add("Auto's 0 RPM temperature was brought into 25-70 °C");
            fans = fans with { SmartIdleStopBelowC = double.IsNaN(fans.SmartIdleStopBelowC) ? new FanOptions().SmartIdleStopBelowC : Math.Clamp(fans.SmartIdleStopBelowC, 25, 70) };
        }
        string? fanProblem;
        try { fanProblem = fans is null || fans.Curve is null || fans.Activities is null ? "missing" : fans.Validate(); }
        catch (Exception ex) { fanProblem = ex.Message; }
        if (fanProblem is not null)
        {
            problems.Add($"fan settings reset to defaults: {fanProblem}");
            var reset = new FanOptions { Unknown = fans?.Unknown }; // a newer build's fields survive a reset section too
            // So do your games and game folders, when they weren't the bad value: one bad curve point shouldn't lose them.
            if (fans?.Games is { } games && (reset with { Games = games }).Validate() is null) reset = reset with { Games = games };
            if (fans?.GameFolders is { } folders && (reset with { GameFolders = folders }).Validate() is null) reset = reset with { GameFolders = folders };
            fans = reset;
        }
        var alerts = s.Alerts;
        string? alertProblem = alerts is null ? "missing" : Validate(alerts);
        if (alertProblem is not null)
        {
            problems.Add($"alert thresholds reset to defaults: {alertProblem}");
            alerts = new AlertOptions { Unknown = alerts?.Unknown };
        }
        string logFolder = string.IsNullOrWhiteSpace(s.LogFolder) ? new AppSettings().LogFolder : s.LogFolder;
        int powerLimit = s.PowerLimitPercent;
        if (powerLimit < PowerLimitMinPercent || powerLimit > PowerLimitMaxPercent)
        {
            // The nearest allowed, not 100 %: a limit set low for the connector shouldn't come back as full power.
            int allowed = Math.Clamp(powerLimit, PowerLimitMinPercent, PowerLimitMaxPercent);
            problems.Add($"power limit {powerLimit}% reset to {allowed}%");
            powerLimit = allowed;
        }
        var (coreOffset, memoryOffset) = (s.CoreClockOffsetMhz, s.MemoryClockOffsetMhz);
        if (s.ClockOffsetProblem() is { } offsetProblem)
        {
            problems.Add($"clock offsets reset to 0 and undervolt off: {offsetProblem}");
            (coreOffset, memoryOffset) = (0, 0);
        }
        bool undervolt = s.UndervoltEnabled && s.ClockOffsetProblem() is null;
        LoadProblems = problems;
        return s with { Fans = fans ?? new(), Alerts = alerts ?? new(), LogFolder = logFolder, PowerLimitPercent = powerLimit,
                        CoreClockOffsetMhz = coreOffset, MemoryClockOffsetMhz = memoryOffset, UndervoltEnabled = undervolt };
    }

    /// <summary>
    /// A copy with one setting changed, by its path as in settings.json ("PowerLimitPercent", "Fans.Mode",
    /// "Fans.Activities.Gaming.TargetHotspotC"); names ignore case, enums take their names, lists and objects take JSON.
    /// For the CLI's --set, where there's no Settings dialog. Throws ArgumentException for an unknown name, a bad value,
    /// or a result the load checks would reset.
    /// </summary>
    public AppSettings With(string path, string value)
    {
        // Answers only the window or --disclaimer gives, after showing the terms: --set accepted them unread (review).
        if (path.Split('.')[0] is var top && (top.Equals(nameof(DisclaimerVersion), StringComparison.OrdinalIgnoreCase)
                                              || top.Equals(nameof(ServicePromptShown), StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"{top} is set by answering, not with --set (ReTweak.Cli --disclaimer, or the window)");
        var root = JsonSerializer.SerializeToNode(this, Json)!.AsObject();
        JsonObject parent = root;
        Type type = typeof(AppSettings);
        string[] parts = path.Split('.');
        for (int i = 0; ; i++)
        {
            string name;
            Type next;
            if (DictionaryValueType(type) is { } valueType)
            {
                // A keyed list (Fans.Activities): the next part is one of its keys, e.g. Gaming.
                var keys = parent.Select(kv => kv.Key).ToList();
                name = keys.FirstOrDefault(k => k.Equals(parts[i], StringComparison.OrdinalIgnoreCase))
                       ?? throw new ArgumentException($"'{parts[i]}' isn't one of: {string.Join(", ", keys)}.");
                next = valueType;
            }
            else
            {
                string where = i == 0 ? "the settings" : string.Join('.', parts[..i]);
                var prop = type.GetProperty(parts[i], BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
                           ?? throw new ArgumentException($"There's no setting '{parts[i]}' in {where}. See --settings.");
                (name, next) = (prop.Name, prop.PropertyType);
            }
            if (i == parts.Length - 1) { parent[name] = ParseValue(next, value); break; }
            parent = parent[name] as JsonObject ?? throw new ArgumentException($"{name} has no settings inside it.");
            type = next;
        }
        AppSettings changed;
        try { changed = root.Deserialize<AppSettings>(Json)!; }
        catch (JsonException) { throw new ArgumentException($"'{value}' isn't a valid value for {path}."); }
        // Refuse rather than let Checked quietly reset a whole section to defaults; say why in the dialog's words.
        if (changed.Problem() is { } problem) throw new ArgumentException(problem);
        var result = Checked(changed); // still catches what the above can't word (a section set to null)
        if (LoadProblems.Count > 0) throw new ArgumentException(string.Join("; ", LoadProblems));
        return result;
    }

    private static Type? DictionaryValueType(Type t) =>
        t.IsGenericType && t.GetGenericTypeDefinition() is var d
        && (d == typeof(IReadOnlyDictionary<,>) || d == typeof(IDictionary<,>) || d == typeof(Dictionary<,>))
            ? t.GetGenericArguments()[1] : null;

    private static JsonNode? ParseValue(Type type, string value)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        if (t.IsEnum)
            return Enum.TryParse(t, value, ignoreCase: true, out var e) && Enum.IsDefined(t, e!)
                ? JsonValue.Create(Convert.ToInt32(e))
                : throw new ArgumentException($"'{value}' isn't one of: {string.Join(", ", Enum.GetNames(t))}.");
        if (t == typeof(string)) return JsonValue.Create(value);
        // JSON stores a TimeSpan as a string ("00:00:20"); take it bare instead of making people quote it.
        if (t == typeof(TimeSpan))
            // Colon required: a bare 5 parses as 5 days.
            return value.Contains(':') && TimeSpan.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var span)
                ? JsonValue.Create(span.ToString("c"))
                : throw new ArgumentException($"'{value}' isn't a time; use hours:minutes:seconds, e.g. 00:00:20.");
        try { return JsonNode.Parse(value); }
        catch (JsonException) { throw new ArgumentException($"'{value}' isn't a valid {t.Name}."); }
    }

    /// <summary>The settings as indented JSON with enum names, for people to read (the file stores enums as numbers).</summary>
    public string Describe() =>
        JsonSerializer.Serialize(this, new JsonSerializerOptions(Json) { Converters = { new JsonStringEnumConverter() } });

    public void Save(string? path = null)
    {
        // Atomic replace (a crash mid-save can't corrupt settings), and safe when elevated: no following links.
        TrustedPaths.WriteFileSafely(path ?? FilePath, JsonSerializer.Serialize(this, Json));
    }

    /// <summary>
    /// The one way the app saves: reloads this user's settings from disk, applies <paramref name="change"/> and saves, so
    /// a change made elsewhere meanwhile (the tray, the CLI, the Settings window, another build) isn't undone by a stale
    /// copy, which happened three ways on 2026-11-01. Returns the settings to use; <paramref name="error"/> says why
    /// nothing was saved:
    /// - the result breaks a rule (<see cref="Problem"/>): nothing changes, the settings as they were are returned;
    /// - settings.json can't be read: the change goes onto <paramref name="current"/> (the settings in force), never onto
    ///   the defaults Load falls back to, which would have put the power limit to 100 %, the offsets to 0 and the cap off;
    ///   it's in force but not saved, and the file is left for you to fix;
    /// - the save itself failed: the change is in force for this session.
    /// </summary>
    /// <param name="path">This user's settings.json by default; the simulation passes its own.</param>
    public static AppSettings Update(Func<AppSettings, AppSettings> change, AppSettings current, out string? error, string? path = null) =>
        Update(change, current, out error, out _, path);

    /// <param name="inForce">False only when the change broke a rule and nothing changed; true when it's in force, saved or
    /// not (the Settings window applied nothing over an unreadable file while the dashboard's quick settings did, review).</param>
    public static AppSettings Update(Func<AppSettings, AppSettings> change, AppSettings current, out string? error, out bool inForce, string? path = null)
    {
        inForce = false;
        bool existed = File.Exists(path ?? FilePath); // before Load: a file created in between must not count as read
        var disk = Load(path);
        bool unreadable = LoadProblems.Any(p => p.StartsWith("settings.json unreadable", StringComparison.Ordinal));
        // A file deleted while running loads as defaults too: build on the settings in force, not on those.
        var basis = unreadable || !existed ? current : disk;
        var updated = change(basis);
        if (updated.Problem() is { } problem) { error = problem; return basis; }
        inForce = true;
        if (unreadable)
        {
            error = $"settings.json can't be read, so this change isn't saved: {string.Join("; ", LoadProblems)}";
            Diag.Warn(DiagCategory.Settings, "settings not saved: the file can't be read", new { problems = LoadProblems });
            return updated;
        }
        error = null;
        try { updated.Save(path); }
        catch (Exception ex) { error = ex.Message; Diag.Warn(DiagCategory.Settings, "couldn't save settings", new { ex.Message }); }
        return updated;
    }

    public static AppSettings Update(Func<AppSettings, AppSettings> change, AppSettings current) => Update(change, current, out _);

    /// <summary>
    /// Writes these settings to <paramref name="path"/> (a backup, or for another PC). The error, or null. Through a temp
    /// file, never through a link someone left at that name (elevated), and a failed write keeps the old file.
    /// </summary>
    public string? Export(string path)
    {
        try { TrustedPaths.WriteFileSafely(path, JsonSerializer.Serialize(this, Json)); return null; }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>
    /// Exports what's saved in <paramref name="from"/> (this user's file by default): refused when it can't be read, as
    /// defaults exported as yours would wipe your settings when restored.
    /// </summary>
    public static string? ExportSaved(string path, string? from = null)
    {
        var saved = Load(from);
        return LoadProblems.FirstOrDefault(p => p.StartsWith("settings.json unreadable", StringComparison.Ordinal)) is { } unreadable
            ? unreadable : saved.Export(path);
    }

    /// <summary>
    /// Settings from an exported file, or null with why: refused whole unless every section passes (Load would repair
    /// one quietly). This PC's own are kept: the accepted disclaimer, the Linux service prompt, the log folder, the
    /// diagnostics level and the game folders (paths of this PC; a Linux one fails a Windows check).
    /// </summary>
    public static AppSettings? Import(string path, AppSettings current, out string? error)
    {
        if (TrustedPaths.IsElevated && !TrustedPaths.IsPlainPath(path))
        {
            error = $"{path} is (or is inside) a junction or symlink"; // as Load refuses: it could point at a file you can't read
            return null;
        }
        AppSettings read;
        try
        {
            read = Checked(JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json)
                           ?? throw new JsonException("the file is empty"));
        }
        catch (Exception ex) { error = $"can't read it: {ex.Message}"; return null; }
        if (LoadProblems.Count > 0) { error = string.Join("; ", LoadProblems); return null; }
        var imported = read with
        {
            DisclaimerVersion = current.DisclaimerVersion, ServicePromptShown = current.ServicePromptShown, LogFolder = current.LogFolder,
            DiagnosticsLevel = current.DiagnosticsLevel, Fans = read.Fans with { GameFolders = current.Fans.GameFolders },
        };
        error = imported.Problem();
        return error is null ? imported : null;
    }

    /// <summary>
    /// The fields <paramref name="edited"/> changed from <paramref name="original"/>, put onto <paramref name="latest"/>:
    /// a window open for a while saves only what was changed in it. Nested sections (Fans, Alerts, per-activity
    /// targets) merge field by field; lists (the fan curve) are replaced whole. Not repaired: a merge that breaks a rule
    /// (the CLI lowered a failsafe under a target set in the window) is for <see cref="Update"/> to refuse and say, where
    /// Checked would have reset the whole section without a word.
    /// </summary>
    public static AppSettings Merge(AppSettings latest, AppSettings original, AppSettings edited)
    {
        var into = JsonSerializer.SerializeToNode(latest, Json)!.AsObject();
        MergeInto(into, JsonSerializer.SerializeToNode(original, Json)!.AsObject(), JsonSerializer.SerializeToNode(edited, Json)!.AsObject());
        return into.Deserialize<AppSettings>(Json) ?? new();
    }

    private static void MergeInto(JsonObject latest, JsonObject original, JsonObject edited)
    {
        foreach (var (name, value) in edited)
        {
            var was = original[name];
            if (JsonNode.DeepEquals(was, value)) continue;
            if (value is JsonObject e && was is JsonObject o && latest[name] is JsonObject l) MergeInto(l, o, e);
            else latest[name] = value?.DeepClone();
        }
    }

    /// <summary>Validation for user-entered thresholds; null when valid.</summary>
    public static string? Validate(AlertOptions o)
    {
        if (o.PinWarnAmps <= 0 || o.PinCriticalAmps <= o.PinWarnAmps) return "Pin current: warning must be above 0 and below critical.";
        if (o.CriticalLowVolts <= 0 || o.WarnLowVolts <= o.CriticalLowVolts) return "Low voltage: warning must be above critical.";
        if (o.WarnHighVolts <= o.WarnLowVolts) return "High-voltage warning must be above the low-voltage warning.";
        if (o.WarnSpreadVolts <= 0 || o.CriticalSpreadVolts <= o.WarnSpreadVolts) return "Voltage spread: warning must be above 0 and below critical.";
        if (o.WarnImbalance <= 1 || o.CriticalImbalance <= o.WarnImbalance) return "Imbalance: warning must be above x1.00 and below critical.";
        foreach (var (name, w, c) in new[] { ("Core", o.WarnCoreTempC, o.CriticalCoreTempC), ("Memory", o.WarnMemoryTempC, o.CriticalMemoryTempC),
                                         ("Hotspot", o.WarnHotspotTempC, o.CriticalHotspotTempC) })
            if (w < 30 || c <= w || c > 125) return $"{name} temperature: warning must be at least 30 °C and below critical (max 125 °C).";
        // Debounce: a target of 0 counts as reached on every reading, so every alert would fire as Critical at once.
        // And at most MaxFrames: 2 x 1073741824 frames overflowed to a negative target, so every alert went Critical at once.
        int[] frames = [o.CriticalFrames, o.WarningFrames, o.ClearFrames, o.ReadFailuresForAlert, o.TrendMinFrames, o.TrendRecentFrames, o.TrendFrames];
        if (o.CriticalFrames < 1 || o.WarningFrames < 1 || o.ClearFrames < 1 || o.ReadFailuresForAlert < 1 || o.TrendMinFrames < 2
            || o.TrendRecentFrames < 2 || o.TrendFrames < 1 || frames.Any(f => f > MaxFrames)
            || o.StaleAfter <= TimeSpan.Zero || o.TrendWindow <= TimeSpan.Zero || o.TrendHorizon < TimeSpan.Zero)
            return $"Alert timing: frame counts must be 1-{MaxFrames} (trend frames at least 2) and times above 0.";
        if (o.WarnDieSpreadC < 10 || o.CriticalDieSpreadC <= o.WarnDieSpreadC || o.CriticalDieSpreadC > 100)
            return "Die spread: warning must be at least 10 °C and below critical (max 100 °C).";
        return null;
    }
}
