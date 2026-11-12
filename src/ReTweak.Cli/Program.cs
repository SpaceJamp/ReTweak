using ReTweak.Core;

// ReTweak.Cli                 one snapshot of every GPU
// ReTweak.Cli --watch         snapshot every second
// ReTweak.Cli --alerts [--log file.csv] [--duration secs]   live connector monitoring with alerts
//                                         (--log also writes file.gpu.csv with board power/clocks)
// ReTweak.Cli --bench         connector sensor latency / noise
// ReTweak.Cli --simulate      run alert engine against scripted failures (no hardware)
// ReTweak.Cli --replay file.csv   run a logged session through the current alert engine
// ReTweak.Cli --fans          fan count, allowed range, current and target speeds
// ReTweak.Cli --fan <pct>|curve|smart [--duration secs]   drive the fans until Ctrl+C, then hand them back (admin)
// ReTweak.Cli --fan auto      hand the fans back to the driver (e.g. after a crash) (admin)
// ReTweak.Cli --run [--duration secs]   what the app does, headless: your saved settings (Auto, power limit,
//                                         emergency cut, alerts) until Ctrl+C. Windows (admin) or Linux (root)
// ReTweak.Cli --settings      the saved settings and where they live
// ReTweak.Cli --set <setting> <value>   change one, checked like the Settings dialog: --set Fans.Mode Smart
//                                         (under sudo this is root's settings, the ones the service uses)
// add --debug to any of these for a full diagnostic log
// ReTweak.Cli --version          build number and commit
// ReTweak.Cli --security-check   audit ReTweak's files, autostart, PawnIO, data folders and Windows protections
// ReTweak.Cli --diagnostics-bundle [folder]   zip the logs, settings, connector CSVs and an environment summary
//                                         (to the Desktop, or your home folder without one), as the app's "Save diagnostics"
// ReTweak.Cli --hold-test        check the elevated folder holds against renames and junctions (admin)

// --debug: full diagnostic log (JSON lines) to %LocalAppData%\ReTweak\diagnostics, like the app's --debug.
// --run also follows the saved DiagnosticsLevel, like the app (Settings -> Diagnostics, or --set DiagnosticsLevel Info).
var diagLevel = args.Contains("--debug") ? DiagLevel.Trace : args.Contains("--run") ? RunDiagLevel() : DiagLevel.Off;
// The followed file through the follower's timed read: a FIFO there blocked the service here, before any fan, power or
// cut was applied (review, 2026-11-03).
// Exit handlers run in the order added: --run moves this after its own, or systemctl stop closed the log before the
// session's last lines (energy, the learned save, a power-restore warning) were written (review, 2026-11-11).
static void ShutdownLog(object? sender, EventArgs e) => Diag.Shutdown();
static DiagLevel RunDiagLevel() => OperatingSystem.IsLinux() && new SettingsFollower() is { FollowedPath: not null } f
    ? f.Initial()?.DiagnosticsLevel ?? DiagLevel.Off : AppSettings.Load().DiagnosticsLevel;
if (diagLevel != DiagLevel.Off)
{
    // Same rule as the app: elevated, only into the admin-only %ProgramData% folder. Root on Linux: /var/log, root-only already.
    bool windowsAdmin = TrustedPaths.IsElevated && OperatingSystem.IsWindows();
    string diagFolder = Diag.DefaultFolder;
    if (windowsAdmin && !TrustedPaths.EnsureAdminOnlyFolder(diagFolder))
    {
        Console.WriteLine($"Couldn't secure {diagFolder}; running without the diagnostic log.");
        diagFolder = "";
    }
    if (diagFolder.Length > 0) Diag.Configure(diagLevel, diagFolder);
    Diag.Info(DiagCategory.App, "cli started", new { args, admin = Environment.IsPrivilegedProcess });
    AppDomain.CurrentDomain.ProcessExit += ShutdownLog;
    if (diagFolder.Length > 0) Console.WriteLine($"Diagnostic log: {diagFolder}");
}

// The disclaimer, here: the commands that drive the card refuse until it's accepted, as the window does.
if (args.Contains("--disclaimer"))
{
    Console.WriteLine(DisclaimerTerms.Title);
    Console.WriteLine();
    foreach (var (heading, body) in DisclaimerTerms.Sections) Console.WriteLine($"{heading}\n{body}\n");
    var current = AppSettings.Load();
    if (DisclaimerTerms.Accepted(current)) { Console.WriteLine("Already accepted."); return; }
    // Typed, at a terminal: never accepted by a script or a pipe.
    if (Console.IsInputRedirected) { Console.WriteLine("Run this at a terminal to accept."); Environment.ExitCode = 1; return; }
    Console.Write("Type I AGREE to accept, anything else to decline: ");
    bool agreed = string.Equals(Console.ReadLine()?.Trim(), "I AGREE", StringComparison.Ordinal);
    DisclaimerTerms.Record(agreed, via: "ReTweak.Cli");
    if (!agreed) { Console.WriteLine("Declined: nothing changed."); Environment.ExitCode = 1; return; }
    AppSettings.Update(s => s with { DisclaimerVersion = DisclaimerTerms.Version }, current, out string? why);
    Console.WriteLine(why is null ? $"Accepted (saved to {AppSettings.FilePath})." : $"Accepted, but not saved: {why}");
    if (why is not null) Environment.ExitCode = 1;
    return;
}

if (args.Contains("--version"))
{
    Console.WriteLine($"ReTweak {BuildInfo.Display}");
    return;
}

if (args.Contains("--hold-test"))
{
    Environment.ExitCode = HoldTest.Run();
    return;
}

int curveIdx = Array.IndexOf(args, "--curve-report");
if (curveIdx >= 0)
{
    // Auto's learned curve from the diagnostic logs. The elevated app (Windows) and root (Linux) write their own folder.
    string[] folders = curveIdx + 1 < args.Length && !args[curveIdx + 1].StartsWith("--") ? [args[curveIdx + 1]]
        : [Diag.DefaultFolder, OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ReTweak", "diagnostics") : "/var/log/retweak"];
    // Per folder: as a user, root's /var/log/retweak (0700) exists but can't be listed (review, 2026-11-09).
    string[] Listed(string f)
    {
        try { return Directory.GetFiles(f, "diag-*.jsonl"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.WriteLine($"Skipping {f}: {ex.Message}"); return []; }
    }
    var files = folders.Distinct().Where(Directory.Exists).SelectMany(Listed).OrderBy(File.GetLastWriteTimeUtc).ToList();
    if (!folders.Any(Directory.Exists)) { Console.WriteLine($"No diagnostics folder at {string.Join(" or ", folders.Distinct())}."); Environment.ExitCode = 1; return; }
    Console.WriteLine($"{files.Count} log file(s) in {string.Join(", ", folders.Distinct().Where(Directory.Exists))}");
    IEnumerable<string> Lines(string f)
    {
        // Shared read: the app is still writing the newest one. One rotated away meanwhile is skipped, not the report.
        StreamReader r;
        try { r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        using (r) foreach (var line in CurveReport.ReadLines(r, 1024 * 1024)) yield return line;
    }
    try { CurveReport.Print(CurveReport.Read(files.SelectMany(Lines)), Console.Out); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.WriteLine($"Couldn't read the logs: {ex.Message}"); Environment.ExitCode = 1; }
    return;
}

if (args.Contains("--security-check"))
{
    // It audits Windows things (registry, services, ACLs): the same check the app and the diagnostics bundle run.
    if (DiagnosticsBundle.SecurityFindings(AppSettings.Load()) is not { } findings) { Console.WriteLine("--security-check is Windows-only."); Environment.ExitCode = 1; return; }
    Console.WriteLine(SecurityCheck.Format(findings));
    Environment.ExitCode = findings.Any(x => x.Status == CheckStatus.Fail) ? 2 : findings.Any(x => x.Status == CheckStatus.Warn) ? 1 : 0;
    return;
}

int bundleIdx = Array.IndexOf(args, "--diagnostics-bundle");
if (bundleIdx >= 0)
{
    // The app's "Save diagnostics", for the Linux service and anyone without the window. Under sudo it's root's logs
    // (/var/log/retweak) and root's settings, saved in root's home unless a folder is given.
    string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    string folder = bundleIdx + 1 < args.Length && !args[bundleIdx + 1].StartsWith("--") ? Path.GetFullPath(args[bundleIdx + 1])
                  : Directory.Exists(desktop) ? desktop : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    GpuMonitor? gpus = null;
    try { gpus = new GpuMonitor(); } catch (Exception ex) { Console.WriteLine($"No GPU readings for the summary: {ex.Message}"); }
    try { Console.WriteLine($"Saved {DiagnosticsBundle.Save(folder, gpus, AppSettings.Load())}"); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.WriteLine($"Not saved: {ex.Message}"); Environment.ExitCode = 1; }
    finally { gpus?.Dispose(); }
    return;
}

int replayIdx = Array.IndexOf(args, "--replay");
if (replayIdx >= 0 && replayIdx + 1 >= args.Length) { Console.WriteLine("Usage: --replay <connector log.csv>"); Environment.ExitCode = 1; return; }
if (replayIdx >= 0)
{
    try { Environment.ExitCode = Simulate.Replay(args[replayIdx + 1]) > 0 ? 1 : 0; }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException
                                  or ArgumentException or NotSupportedException) // "" or a :stream path
    {
        Console.WriteLine($"Can't replay {args[replayIdx + 1]}: {ex.Message}"); Environment.ExitCode = 1;
    }
    return;
}

if (args.Contains("--simulate"))
{
    Environment.ExitCode = Simulate.Run();
    return;
}

// A GPU Tweak III profile's fan curve into the Curve (core temperature); the mode isn't changed.
int gtIdx = Array.IndexOf(args, "--import-gputweak");
if (gtIdx >= 0)
{
    // Alone: other flags beside it were silently ignored (review, 2026-11-03).
    if (gtIdx != 0 || args.Length != 2 || args[1].StartsWith("--", StringComparison.Ordinal))
    {
        Console.WriteLine("Usage: --import-gputweak <GPU Tweak III profile.xml>, alone");
        Environment.ExitCode = 1;
        return;
    }
    string settingsFile = (OperatingSystem.IsLinux() ? ServiceLink.FollowedSettings(out _) : null) ?? AppSettings.FilePath;
    if (RootIntoUserFile(settingsFile) is { } refuse) { Console.WriteLine($"Not imported: {refuse}"); Environment.ExitCode = 1; return; }
    try
    {
        var gt = GpuTweakProfile.Read(args[gtIdx + 1]);
        AppSettings.Update(x => x with { Fans = x.Fans with { Curve = gt.Curve, Source = FanSource.Core } }, AppSettings.Load(settingsFile), out string? why, settingsFile);
        Console.WriteLine(why is not null ? $"Not imported: {why}"
            : $"Imported \"{gt.Profile}\" into {settingsFile}: {string.Join(", ", gt.Curve.Select(p => $"{p.TempC:0} °C {p.Percent} %"))} (core temperature)." +
              (gt.Note.Length > 0 ? $" Note: {gt.Note}." : "") + " The fan mode is unchanged (--set Fans.Mode Curve to use it).");
        if (why is not null) Environment.ExitCode = 1;
    }
    catch (InvalidDataException ex) { Console.WriteLine($"Not imported: {ex.Message}"); Environment.ExitCode = 1; }
    return;
}

if (args.Contains("--settings"))
{
    // As root on Linux, the service may follow the window's file instead of root's: show the one it uses.
    string file = (OperatingSystem.IsLinux() ? ServiceLink.FollowedSettings(out _) : null) ?? AppSettings.FilePath;
    Console.WriteLine($"{file}{(file != AppSettings.FilePath ? " (the window's, which the service follows)" : "")}{(File.Exists(file) ? "" : " (not saved yet: defaults)")}");
    Console.WriteLine(AppSettings.Load(file).Describe());
    return;
}

// Settings to and from a file (a backup, or another PC): Linux has no Settings window to do it from when headless.
int exportIdx = Array.IndexOf(args, "--export-settings"), importIdx = Array.IndexOf(args, "--import-settings");
if (exportIdx >= 0 || importIdx >= 0)
{
    // One at a time, each with its own file: both together exported over the file meant for import (review, 2026-11-02).
    bool export = exportIdx >= 0;
    int idx = export ? exportIdx : importIdx;
    if ((exportIdx >= 0 && importIdx >= 0) || args.Contains("--set") || idx + 1 >= args.Length || args[idx + 1].StartsWith("--", StringComparison.Ordinal))
    {
        Console.WriteLine("Usage: --export-settings <file> or --import-settings <file>, alone");
        Environment.ExitCode = 1;
        return;
    }
    string file = args[idx + 1];
    // The service follows the window's file once turned on from it (Linux): that's the one in use.
    string settingsFile = (OperatingSystem.IsLinux() ? ServiceLink.FollowedSettings(out _) : null) ?? AppSettings.FilePath;
    string? why = export ? AppSettings.ExportSaved(file, settingsFile) : RootIntoUserFile(settingsFile);
    if (!export && why is null && AppSettings.Import(file, AppSettings.Load(settingsFile), out why) is { } imported)
        AppSettings.Update(_ => imported, imported, out why, settingsFile);
    Console.WriteLine(why is null ? (export ? $"Exported {settingsFile} to {file}."
                                           : $"Imported {file} into {settingsFile}. A running --run or app picks it up when restarted.")
                                  : $"Not {(export ? "exported" : "imported")}: {why}");
    if (why is not null) Environment.ExitCode = 1;
    return;
}

int setIdx = Array.IndexOf(args, "--set");
if (setIdx >= 0)
{
    if (setIdx + 2 >= args.Length) { Console.WriteLine("Usage: --set <setting> <value>, e.g. --set PowerLimitPercent 85 or --set Fans.Mode Smart"); Environment.ExitCode = 1; return; }
    try
    {
        // Through Update: a settings.json that won't parse is left alone, not overwritten with defaults plus this one change.
        var current = AppSettings.Load();
        AppSettings.Update(s => s.With(args[setIdx + 1], args[setIdx + 2]), current, out string? why);
        if (why is not null) { Console.WriteLine($"Not saved: {why}"); Environment.ExitCode = 1; return; }
        Console.WriteLine($"Saved {args[setIdx + 1]} = {args[setIdx + 2]} to {AppSettings.FilePath}. A running --run or app picks it up when restarted " +
                          "(the Linux service following this file: within 5 s).");
        // The service follows the window's file once turned on from it: root's own file doesn't reach it then.
        if (OperatingSystem.IsLinux() && ServiceLink.FollowedSettings(out _) is { } followed)
            Console.WriteLine($"Note: the service follows {followed} (the window's settings), not this file: change it in the window.");
    }
    catch (ArgumentException ex) { Console.WriteLine($"Not saved: {ex.Message}"); Environment.ExitCode = 1; }
    return;
}

using var monitor = new GpuMonitor();

if (args.Contains("--bench"))
{
    Bench.Run(monitor);
    return;
}

if (args.Contains("--fans"))
{
    foreach (var gpu in monitor.Gpus)
    {
        var range = monitor.FanSpeedRange(gpu.Index);
        var s = monitor.Sample(gpu.Index, includeConnector: false);
        Console.WriteLine($"[{gpu.Index}] {gpu.Name}: {monitor.FanCount(gpu.Index)} fan(s), manual range " +
                          (range is var (min, max) ? $"{min}-{max}%" : "unknown"));
        for (int f = 0; f < monitor.FanCount(gpu.Index); f++)
            Console.WriteLine($"    fan {f}: {(f < s.FanPercents.Count ? $"{s.FanPercents[f]}%" : "-")}  target {monitor.FanTarget(gpu.Index, f)?.ToString() ?? "-"}%");
    }
    return;
}

if (args.Contains("--run"))
{
    Environment.ExitCode = RunFan(monitor, "", args, saved: true);
    return;
}

int fanIdx = Array.IndexOf(args, "--fan");
if (fanIdx >= 0)
{
    Environment.ExitCode = RunFan(monitor, fanIdx + 1 < args.Length ? args[fanIdx + 1] : "", args);
    return;
}

if (args.Contains("--alerts"))
{
    RunAlerts(monitor, args);
    return;
}

bool watch = args.Contains("--watch");
Console.WriteLine($"ReTweak {BuildInfo.Display} · driver {monitor.DriverVersion}");
// The hotspot is sampled at 10 Hz and averaged over a second: give the window time to fill.
if (monitor.Gpus.Any(g => monitor.HasHotspot(g.Index))) Thread.Sleep(GpuMonitor.HotspotWindow);
do
{
    foreach (var gpu in monitor.Gpus)
    {
        var s = monitor.Sample(gpu.Index);
        Console.WriteLine($"[{gpu.Index}] {gpu.Name}  (bus {gpu.PciBus}, subsys {gpu.SubVendorId:X4}:{gpu.SubDeviceId:X4})");
        Console.WriteLine($"    core {s.CoreTempC:F2}°C" +
                          (s.HotspotC is double hs ? $"  hotspot {hs:F1}°C (1 s avg, peak {s.HotspotMaxC:F1})" : $"  hotspot - ({monitor.HotspotNote(gpu.Index)}" +
                                                         (monitor.HotspotState(gpu.Index) == HotspotAvailability.PawnIoMissing ? "; optional, see https://pawnio.eu/" : "") + ")") +
                          (s.MemoryTempC is double mt ? $"  memory {mt:F1}°C ({s.MemoryTempSource})" : "") +
                          $"  core clock {s.CoreClockMhz} MHz" + (monitor.RatedCoreClocks(gpu.Index) is var (rb, rboost) ? $" (boost {rboost}, base {rb})" : "") +
                          $"  mem clock {s.MemoryClockMhz * 2} MHz effective  load {s.GpuUtilization}%");
        if (s.ThermalChannels is { } ch)
            Console.WriteLine("    gpu thermal channels: " + string.Join("  ", ch.Select((c, i) => $"#{i + 1} {(c is double v ? $"{v:F1}°C" : "-")}")) + "  (#5 = max of #1-#4 = hotspot, #6 = die average)" +
                              (s.HotspotSpreadC is double sp ? $"  die spread {sp:F1}°C" : ""));
        if (s.BoardTemps is { } board)
            Console.WriteLine("    board: " + string.Join("  ", board.Select(b => $"{b.Name} {(b.Celsius is double c ? $"{c:F1}°C" : "-")}")));
        Console.WriteLine($"    power {s.PowerWatts:F1} / {s.PowerLimitWatts:F0} W  fans {string.Join(", ", s.FanPercents.Select(f => $"{f}%"))}");
        Console.WriteLine($"    clock offset: {monitor.ClockOffsetSummary(gpu.Index) ?? "not supported"}");
        if (s.ClockLimitReasons is ulong r) Console.WriteLine($"    clocks held back by: {(ClockLimits.Describe(r) is { Length: > 0 } why ? why : "nothing")}");
        if (!watch) Console.WriteLine($"    {monitor.Details(gpu.Index)}");
        if (s.FanRpms is { } rpm) Console.WriteLine($"    fan speed {string.Join(", ", rpm.Select(r => $"{r} RPM"))}  PCIe retries {s.PcieReplays?.ToString() ?? "-"}");
        if (!watch && OperatingSystem.IsWindows() && ReTweak.Core.Interop.WindowsEventLog.DriverErrorsSince(DateTime.UtcNow.AddDays(-7)) is { Count: > 0 } errors)
            Console.WriteLine($"    NVIDIA driver errors in the last 7 days: {errors.Count}, latest {errors[^1].Time.ToLocalTime():g} ({errors[^1].Source}: {errors[^1].Detail})");
        if (s.VramTotalBytes is ulong total)
            Console.WriteLine($"    vram {s.VramUsedBytes / 1048576} / {total / 1048576} MiB");

        if (s.Connector is { } c)
        {
            foreach (var p in c.Pins)
                Console.WriteLine($"    pin {p.Pin}: {p.Volts,6:F3} V  {p.Amps,5:F2} A  {p.Watts,5:F1} W{(p.Valid ? "" : "  (bad read)")}");
            Console.WriteLine($"    connector: {c.TotalAmps:F2} A  {c.TotalWatts:F1} W  imbalance x{c.Imbalance:F2}");
        }
        else if (monitor.HasConnectorSensor(gpu.Index))
            Console.WriteLine("    connector: read failed");
        else if (gpu.IsAsus)
            Console.WriteLine($"    connector: - ({monitor.ConnectorNote(gpu.Index)})");
    }
    if (watch) { Thread.Sleep(1000); Console.WriteLine(); }
} while (watch);

// Root writing your settings.json under your home: the folder is yours, so it could be swapped for a link between the
// check and the write, and Linux has no folder hold to stop it (review, 2026-11-11). It's your file: write it as you.
static string? RootIntoUserFile(string file) =>
    OperatingSystem.IsLinux() && Environment.IsPrivilegedProcess && file != AppSettings.FilePath
        ? $"run this without sudo: {file} is your own settings file, and root won't write into your folder" : null;

static int RunFan(GpuMonitor monitor, string mode, string[] args, bool saved = false)
{
    var gpu = monitor.Gpus.FirstOrDefault(g => monitor.FanCount(g.Index) > 0);
    if (gpu is null) { Console.WriteLine("No GPU with controllable fans found."); return 1; }

    if (mode.Equals("auto", StringComparison.OrdinalIgnoreCase))
    {
        // Not while another ReTweak controls the fans: the service's ExecStopPost runs this even when its own start was
        // refused for that reason, and handed that ReTweak's fans to the driver every 5 s (Restart=on-failure).
        using var claim = GpuControl.CanWrite ? GpuControl.TryClaim(GpuControl.ClaimName) : null;
        if (GpuControl.CanWrite && claim is null)
        {
            Console.WriteLine("Another ReTweak is controlling the fans: left to it.");
            return 1;
        }
        var err = monitor.RestoreAutoFans(gpu.Index);
        Console.WriteLine(err is null ? "Fans are back on the driver's automatic curve." : $"Couldn't restore automatic fans: {err}");
        return err is null ? 0 : 1;
    }

    // --run: the saved settings, power limit included. --fan <mode>: a quick test with defaults (power left alone).
    AppSettings settings;
    // Linux service: the window's settings file when it was turned on from there (ServiceLink), else root's own.
    var follower = saved && OperatingSystem.IsLinux() ? new SettingsFollower() : null;
    string? follow = follower?.FollowedPath;
    bool usingFollowed = false; // the followed file has been read, so the status can name it
    if (saved)
    {
        if (follower?.Refused is { } refused) Console.WriteLine($"Not following the window's settings: {refused}");
        var initial = follower?.Initial();
        settings = initial ?? AppSettings.Load(); // root's own if the window's won't read
        usingFollowed = initial is not null;
        // Under sudo this is root's home (/root/.local/share/...), not yours: say which file, so defaults aren't a surprise.
        string own = AppSettings.FilePath;
        Console.WriteLine(follow is not null && usingFollowed ? $"Settings: following {follow} (the window's; changes there apply within 5 s)"
                          // Said, not claimed: it said "following" while running on root's own file (review, 2026-11-03).
                          : follow is not null ? $"Settings: following {follow}, but it won't read now: using {(File.Exists(own) ? own : "defaults")} until it does"
                          : File.Exists(own) ? $"Settings: {own}" : $"Settings: {own} not found, using defaults");
        foreach (var problem in AppSettings.LoadProblems) Console.WriteLine($"settings: {problem}");
        if (usingFollowed && follower!.InitialProblems is { } followProblems) Console.WriteLine($"settings: {followProblems}");
    }
    // Your choice about the boost cap stands in a test: the defaults wrote it even with it turned off.
    else if (mode.Equals("curve", StringComparison.OrdinalIgnoreCase)) settings = new() { Fans = new() { Mode = FanMode.Curve }, CapAtRatedBoost = AppSettings.Load().CapAtRatedBoost };
    else if (mode.Equals("smart", StringComparison.OrdinalIgnoreCase)) settings = new() { Fans = new() { Mode = FanMode.Smart, SmartInput = AppSettings.Load().Fans.SmartInput }, CapAtRatedBoost = AppSettings.Load().CapAtRatedBoost };
    else if (int.TryParse(mode, out int pct) && pct is >= 0 and <= 100) settings = new() { Fans = new() { Mode = FanMode.Fixed, FixedPercent = pct }, CapAtRatedBoost = AppSettings.Load().CapAtRatedBoost };
    else { Console.WriteLine("Usage: --fan <0-100> | curve | smart | auto  [--duration secs]"); return 1; }
    var options = settings.Fans;
    // The window's rule here too: nothing is written to the card until the disclaimer is accepted (the CLI drove fans and
    // power without it, review 2026-11-03). --run: the settings it runs on. A service following the window's file was
    // turned on from the window, which has its own gate: not checked against root's file when the window's won't read for
    // a moment, or a bad byte at boot left the service refusing and systemd giving up (review of that, 2026-11-03).
    bool followsWindow = follower?.FollowedPath is not null;
    if (!followsWindow && !DisclaimerTerms.Accepted(saved ? settings : AppSettings.Load()))
    {
        Console.WriteLine("The disclaimer hasn't been accepted: open ReTweak, or run ReTweak.Cli --disclaimer at a terminal. " +
                          "The service then needs: sudo systemctl restart retweak");
        // Its own code: linux/retweak.service won't restart on it (RestartPreventExitStatus=3). With 1, Restart=on-failure
        // tried again every 5 s for good, systemd never gave up (review, 2026-11-09).
        return 3;
    }

    if (Duration(args) is not { } duration) return 1;

    using var control = new GpuControl(monitor, gpu.Index); // the same loop as the app: fans, power limit, emergency cut
    if (GpuControl.CanWrite && !control.InControl)
    {
        Console.WriteLine("Another ReTweak (the app, the service or another --run / --fan) is controlling the fans and power. Stop it first.");
        return 1;
    }
    control.Notice += (title, text) => Console.WriteLine($"*** {title}: {text}");
    control.Apply(settings);

    // The app's alerts, headless: temperatures and die spread every tick, the connector pins when the card has the sensor.
    var alerts = new AlertEngine(settings.Alerts);
    alerts.Raised += a =>
    {
        Console.WriteLine($"{DateTime.Now:HH:mm:ss}  ALERT {a.Severity}: {a.Title} - {a.Detail}");
        Diag.Write(a.Severity == AlertSeverity.Critical ? DiagLevel.Error : DiagLevel.Warn, DiagCategory.Alert, "alert raised",
                   new { a.Key, severity = a.Severity.ToString(), a.Title, a.Detail });
    };
    alerts.Cleared += key =>
    {
        Console.WriteLine($"{DateTime.Now:HH:mm:ss}  alert cleared: {key}");
        Diag.Info(DiagCategory.Alert, "alert cleared", new { key });
    };
    using var connector = monitor.HasConnectorSensor(gpu.Index) ? new ConnectorSampler(monitor, gpu.Index, alerts) : null;
    connector?.Start();
    if (connector is not null) control.Connector = alerts; // ConnectorPowerCut acts on these
    var done = new ManualResetEventSlim();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
    AppDomain.CurrentDomain.ProcessExit -= ShutdownLog;
    AppDomain.CurrentDomain.ProcessExit += (_, _) => control.Dispose(); // console closed: still hand the fans back
    AppDomain.CurrentDomain.ProcessExit += ShutdownLog;

    Console.WriteLine($"Controlling {gpu.Name} fans ({options.Mode}, failsafe {options.FailsafeTempC:F0} °C" +
                      (saved ? $", power limit {settings.PowerLimitPercent} %" : "") + $"){(GpuControl.CanWrite ? "" : " - read-only: run as admin/root to write")}. Ctrl+C to stop.");
    var started = System.Diagnostics.Stopwatch.StartNew();
    int result = 0;
    string? lastText = null;
    var nextFollowCheck = SettingsFollower.Every;
    do
    {
        // The window saved its settings: apply them (SettingsFollower: changed and readable only).
        if (follower is not null && started.Elapsed >= nextFollowCheck)
        {
            nextFollowCheck = started.Elapsed + SettingsFollower.Every;
            var (what, fresh, why) = follower.Check();
            follow = follower.FollowedPath;
            if (what == SettingsFollower.Outcome.Stopped) Console.WriteLine($"Stopped following the window's settings: {why}");
            else if (what == SettingsFollower.Outcome.Kept)
            {
                Console.WriteLine($"{DateTime.Now:HH:mm:ss}  the window's settings changed but can't be used ({why}): keeping the current ones");
                Diag.Warn(DiagCategory.Settings, "followed settings not used: kept the current ones", new { file = follow, why });
            }
            else if (what == SettingsFollower.Outcome.Applied && fresh is not null)
            {
                usingFollowed = true;
                settings = fresh;
                control.Apply(settings);
                alerts.Options = settings.Alerts;
                Console.WriteLine($"{DateTime.Now:HH:mm:ss}  settings changed in the window: applied ({settings.Fans.Mode}, power limit {settings.PowerLimitPercent} %)");
                Diag.Info(DiagCategory.Settings, "settings followed from the window", new { file = follow, problems = why });
            }
        }
        var s = monitor.Sample(gpu.Index, includeConnector: false);
        if (connector is not null) connector.BoardWatts = s.PowerWatts; // idle or not, for a frozen-connector check
        var st = control.Tick(s)!; // a GPU with fans: picked above
        alerts.ProcessGpu(s);
        if (saved && OperatingSystem.IsLinux() && GpuControl.CanWrite && control.InControl)
            ServiceLink.WriteStatus(new(DateTime.UtcNow, BuildInfo.Display, st.Mode, st.Text,
                control.EmergencyActive || control.ConnectorCutActive ? AlertSeverity.Critical : st.Severity,
                settings.PowerLimitPercent, control.EmergencyActive || control.ConnectorCutActive, usingFollowed ? follow : null, alerts.Active, control.CoreClockCap));
        // To a terminal, every second; to a log (the systemd journal), only when the status changes.
        if (!Console.IsOutputRedirected || st.Text != lastText)
            Console.WriteLine($"{DateTime.Now:HH:mm:ss}  core {s.CoreTempC:F1} °C  fans {string.Join("/", s.FanPercents.Select(f => $"{f}%"))}  {st.Text}");
        lastText = st.Text;
        // --fan is a fan test: nothing to do without rights. --run still monitors and alerts.
        if (st.NeedsAdmin && !saved) { result = 1; break; }
    } while (!done.Wait(1000) && (duration == Timeout.InfiniteTimeSpan || started.Elapsed < duration));

    control.Dispose();
    if (control.InControl) Console.WriteLine("Fans handed back to the driver.");
    return result;
}

static void RunAlerts(GpuMonitor monitor, string[] args)
{
    var gpu = monitor.Gpus.FirstOrDefault(g => monitor.HasConnectorSensor(g.Index));
    if (gpu is null) { Console.WriteLine("No connector sensor found."); Environment.ExitCode = 1; return; }

    int logIdx = Array.IndexOf(args, "--log");
    if (logIdx >= 0 && (logIdx + 1 >= args.Length || args[logIdx + 1].StartsWith("--"))) { Console.WriteLine("Usage: --log <file.csv>"); Environment.ExitCode = 1; return; }
    if (Duration(args) is not { } duration) { Environment.ExitCode = 1; return; }
    var log = logIdx >= 0 ? new CsvLogger(args[logIdx + 1]) : null;

    using var sampler = new ConnectorSampler(monitor, gpu.Index, log: log);
    sampler.Alerts.Raised += a =>
    {
        Console.ForegroundColor = a.Severity == AlertSeverity.Critical ? ConsoleColor.Red : ConsoleColor.Yellow;
        Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  {a.Severity}: {a.Title} - {a.Detail}");
        Console.ResetColor();
        // Beep off-thread: alert events run on the sampler thread, and a 300 ms beep there would drop frames.
        if (a.Severity == AlertSeverity.Critical) Task.Run(() => { if (OperatingSystem.IsWindows()) Console.Beep(1200, 300); });
    };
    sampler.Error += ex => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  sampler error (still running): {ex.Message}");
    sampler.Alerts.Cleared += k => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  cleared: {k}");

    var lastPrint = DateTime.MinValue;
    sampler.FrameReceived += f =>
    {
        if (f.Time - lastPrint < TimeSpan.FromSeconds(1)) return;
        lastPrint = f.Time;
        var s = f.Smoothed;
        Console.WriteLine($"{f.Time:HH:mm:ss}  " + string.Join("  ", s.Pins.Select(p => $"{p.Pin}:{p.Volts:F3}V/{p.Amps:F2}A")) +
                          $"  | {s.TotalWatts:F0} W");
    };

    // Alongside the connector log, record the driver's view once a second (board power includes the PCIe slot).
    StreamWriter? gpuLog = null;
    if (logIdx >= 0 && logIdx + 1 < args.Length)
    {
        const string header = "time,board_w,limit_w,temp_c,core_mhz,mem_mhz,load_pct,mem_temp_c,hotspot_c,hotspot_max_c";
        string gpuPath = Path.ChangeExtension(args[logIdx + 1], ".gpu.csv");
        // An older log with different columns: start a new file rather than append rows that don't match its header.
        if (File.Exists(gpuPath) && File.ReadLines(gpuPath).FirstOrDefault() is { } existing && existing != header)
        {
            gpuPath = Path.ChangeExtension(args[logIdx + 1], $".gpu.{DateTime.Now:yyyyMMdd-HHmmss}.csv");
            Console.WriteLine($"{Path.GetFileName(Path.ChangeExtension(args[logIdx + 1], ".gpu.csv"))} has older columns; writing {Path.GetFileName(gpuPath)} instead.");
        }
        bool fresh = !File.Exists(gpuPath) || new FileInfo(gpuPath).Length == 0;
        gpuLog = new StreamWriter(gpuPath, append: true) { AutoFlush = true };
        if (fresh) gpuLog.WriteLine(header);
    }

    Console.WriteLine($"Monitoring {gpu.Name} connector. Ctrl+C to stop." + (log is null ? "" : " Logging to CSV.") +
                      (duration == Timeout.InfiniteTimeSpan ? "" : $" Stopping after {duration.TotalSeconds:F0} s."));
    sampler.Start();
    var done = new ManualResetEventSlim();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };

    var inv = System.Globalization.CultureInfo.InvariantCulture;
    var started = System.Diagnostics.Stopwatch.StartNew();
    while (!done.Wait(1000) && (duration == Timeout.InfiniteTimeSpan || started.Elapsed < duration))
    {
        var s = monitor.Sample(gpu.Index, includeConnector: false);
        sampler.BoardWatts = s.PowerWatts; // idle or not, for a frozen-connector check
        sampler.Alerts.ProcessGpu(s); // core / memory temperature alerts
        gpuLog?.WriteLine(string.Join(",", DateTime.Now.ToString("O"), s.PowerWatts?.ToString("F1", inv), s.PowerLimitWatts?.ToString("F0", inv),
                                      s.CoreTempC?.ToString("F2", inv), s.CoreClockMhz, s.MemoryClockMhz, s.GpuUtilization,
                                      s.MemoryTempC?.ToString("F0", inv), s.HotspotC?.ToString("F2", inv),
                                      s.HotspotMaxC?.ToString("F2", inv)));
    }
    gpuLog?.Dispose();
    Console.WriteLine("Stopped.");
}

// --duration <seconds>: unlimited without it; null (after saying why) when it's there but not a whole number above 0.
static TimeSpan? Duration(string[] args)
{
    int i = Array.IndexOf(args, "--duration");
    if (i < 0) return Timeout.InfiniteTimeSpan;
    if (i + 1 < args.Length && int.TryParse(args[i + 1], out int secs) && secs > 0) return TimeSpan.FromSeconds(secs);
    Console.WriteLine("Usage: --duration <seconds>, a whole number above 0");
    return null;
}
