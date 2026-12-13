using ReTweak.Core;

const string Usage = """
    ReTweak.Cli                 one snapshot of every GPU
    ReTweak.Cli --watch         snapshot every second
    ReTweak.Cli --alerts [--log file.csv] [--duration secs]   live connector monitoring with alerts
                                            (--log also writes file.gpu.csv with board power/clocks)
    ReTweak.Cli --bench         connector sensor latency / noise
    ReTweak.Cli --simulate      run alert engine against scripted failures (no hardware)
    ReTweak.Cli --replay file.csv   run a logged session through the current alert engine
    ReTweak.Cli --fans          fan count, allowed range, current and target speeds
    ReTweak.Cli --fan <pct>|curve|smart [--duration secs]   drive the fans until Ctrl+C, then hand them back (admin)
    ReTweak.Cli --fan auto      hand the fans back to the driver (e.g. after a crash) (admin)
    ReTweak.Cli --run [--duration secs]   what the app does, headless: your saved settings (Auto, power limit,
                                            emergency cut, alerts) until Ctrl+C. Windows (admin) or Linux (root)
    ReTweak.Cli --disclaimer    the warranty disclaimer; accept it here, at a terminal (the card is left alone until then)
    ReTweak.Cli --settings      the saved settings and where they live
    ReTweak.Cli --set <setting> <value>   change one, checked like the Settings dialog: --set Fans.Mode Smart
                                            (under sudo this is root's settings, the ones the service uses)
    ReTweak.Cli --export-settings <file>   the saved settings to a file (a backup, or for another PC), alone
    ReTweak.Cli --import-settings <file>   settings from such a file (this PC's own are kept), alone
    ReTweak.Cli --import-gputweak <profile.xml>   a GPU Tweak III profile's fan curve into the Curve, alone
    add --debug to any of these for a full diagnostic log
    ReTweak.Cli --version          build number and commit, and the license notice
    ReTweak.Cli --license          the full license (PNC-1.2)
    ReTweak.Cli --security-check   audit ReTweak's files, autostart, PawnIO, data folders and Windows protections
    ReTweak.Cli --diagnostics-bundle [folder]   zip the logs, settings, connector CSVs and an environment summary
                                            (to the Desktop, or your home folder without one), as the app's "Save diagnostics"
    ReTweak.Cli --curve-report [folder]   Auto's learned curve from the diagnostic logs, per activity
    ReTweak.Cli --hold-test        check the elevated folder holds against renames and junctions (admin)
    """;

// A misspelt flag (--fna 50) fell through to the snapshot without a word: refused, with the usage.
if (Args.Unknown(args) is { } unknown)
{
    Console.WriteLine($"Unknown option {unknown}. Usage:\n{Usage}");
    return 1;
}

// --run: its settings, read once before the log starts, so the log level is the one of the settings it runs on (it was
// read twice, and a followed file that wouldn't read gave Off while root's own file was in force).
var run = args.Contains("--run") ? RunStart.Read() : null;
// --debug: full diagnostic log (JSON lines) to %LocalAppData%\ReTweak\diagnostics, like the app's --debug.
// --run also follows the saved DiagnosticsLevel, like the app (Settings -> Diagnostics, or --set DiagnosticsLevel Info).
var diagLevel = args.Contains("--debug") ? DiagLevel.Trace : run?.Settings.DiagnosticsLevel ?? DiagLevel.Off;
// Exit handlers run in the order added: --run moves this after its own, or systemctl stop closed the log before the
// session's last lines (energy, the learned save, a power-restore warning) were written (review, 2026-11-11).
static void ShutdownLog(object? sender, EventArgs e) => Diag.Shutdown();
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
    Diag.Info(DiagCategory.App, "cli started", new { args, admin = TrustedPaths.IsElevated });
    AppDomain.CurrentDomain.ProcessExit += ShutdownLog;
    if (diagFolder.Length > 0) Console.WriteLine($"Diagnostic log: {diagFolder}");
}

// The disclaimer, here: the commands that drive the card refuse until it's accepted, as the window does.
if (args.Contains("--disclaimer"))
{
    Console.WriteLine(DisclaimerTerms.Title);
    Console.WriteLine();
    foreach (var (heading, body) in DisclaimerTerms.Sections) Console.WriteLine($"{heading}\n{body}\n");
    // Accepting here agrees to the license too: say where to read it (the window has a button for it).
    Console.WriteLine($"{License.Notice}\nThe full license: ReTweak.Cli --license (or the LICENSE file).\n");
    var current = AppSettings.Load().Settings;
    if (DisclaimerTerms.Accepted(current)) { Console.WriteLine("Already accepted."); return 0; }
    // Typed, at a terminal: never accepted by a script or a pipe.
    if (Console.IsInputRedirected) { Console.WriteLine("Run this at a terminal to accept."); return 1; }
    Console.Write("Type I AGREE to accept, anything else to decline: ");
    bool agreed = string.Equals(Console.ReadLine()?.Trim(), "I AGREE", StringComparison.Ordinal);
    DisclaimerTerms.Record(agreed, via: "ReTweak.Cli");
    if (!agreed) { Console.WriteLine("Declined: nothing changed."); return 1; }
    AppSettings.Update(s => s with { DisclaimerVersion = DisclaimerTerms.Version }, current, out string? why);
    Console.WriteLine(why is null ? $"Accepted (saved to {AppSettings.FilePath})." : $"Accepted, but not saved: {why}");
    return why is null ? 0 : 1;
}

if (args.Contains("--version"))
{
    Console.WriteLine($"ReTweak {BuildInfo.Display}");
    Console.WriteLine(License.Notice);
    return 0;
}
if (args.Contains("--license"))
{
    Console.WriteLine(License.Text);
    Console.WriteLine(License.Exceptions);
    return 0;
}

if (args.Contains("--hold-test")) return HoldTest.Run();

if (args.Contains("--curve-report"))
{
    // Auto's learned curve from the diagnostic logs. The elevated app (Windows) and root (Linux) write their own folder.
    string[] folders = Args.Value(args, "--curve-report") is { } given ? [given] : [Diag.DefaultFolder, Diag.ElevatedFolder];
    // Per folder: as a user, root's /var/log/retweak (0700) exists but can't be listed (review, 2026-11-09).
    IReadOnlyList<string> Listed(string f)
    {
        try { return Diag.LogFiles(f); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.WriteLine($"Skipping {f}: {ex.Message}"); return []; }
    }
    var files = folders.Distinct().Where(Directory.Exists).SelectMany(Listed).OrderBy(File.GetLastWriteTimeUtc).ToList();
    if (!folders.Any(Directory.Exists)) { Console.WriteLine($"No diagnostics folder at {string.Join(" or ", folders.Distinct())}."); return 1; }
    Console.WriteLine($"{files.Count} log file(s) in {string.Join(", ", folders.Distinct().Where(Directory.Exists))}");
    IEnumerable<string> Lines(string f)
    {
        // Shared read: the app is still writing the newest one. One rotated away meanwhile is skipped, not the report.
        StreamReader r;
        try { r = new StreamReader(TrustedPaths.OpenUserFile(f, long.MaxValue)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        using (r) foreach (var line in CurveReport.ReadLines(r, CurveReport.MaxLineChars)) yield return line;
    }
    try { CurveReport.Print(CurveReport.Read(files.SelectMany(Lines)), Console.Out); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.WriteLine($"Couldn't read the logs: {ex.Message}"); return 1; }
    return 0;
}

if (args.Contains("--security-check"))
{
    // It audits Windows things (registry, services, ACLs): the same check the app and the diagnostics bundle run.
    if (DiagnosticsBundle.SecurityFindings(AppSettings.Load(ServiceLink.SettingsFileInUse()).Settings) is not { } findings)
    {
        Console.WriteLine("--security-check is Windows-only.");
        return 1;
    }
    Console.WriteLine(SecurityCheck.Format(findings));
    return findings.Any(x => x.Status == CheckStatus.Fail) ? 2 : findings.Any(x => x.Status == CheckStatus.Warn) ? 1 : 0;
}

if (args.Contains("--diagnostics-bundle"))
{
    // The app's "Save diagnostics", for the Linux service and anyone without the window. Under sudo it's root's logs
    // (/var/log/retweak) and the settings in use (the window's when the service follows it), saved in root's home unless
    // a folder is given.
    string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    string folder = Args.Value(args, "--diagnostics-bundle") is { } given ? Path.GetFullPath(given)
                  : Directory.Exists(desktop) ? desktop : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    GpuMonitor? gpus = null;
    try { gpus = new GpuMonitor(AppSettings.Load(ServiceLink.SettingsFileInUse()).Settings.UsePawnIo); } catch (Exception ex) { Console.WriteLine($"No GPU readings for the summary: {ex.Message}"); }
    try { Console.WriteLine($"Saved {DiagnosticsBundle.Save(folder, gpus, AppSettings.Load(ServiceLink.SettingsFileInUse()).Settings)}"); return 0; }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.WriteLine($"Not saved: {ex.Message}"); return 1; }
    finally { gpus?.Dispose(); }
}

if (args.Contains("--replay"))
{
    if (Args.Value(args, "--replay") is not { } csv) { Console.WriteLine("Usage: --replay <connector log.csv>"); return 1; }
    try { return Replay.Run(csv) > 0 ? 1 : 0; }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
                                  or ArgumentException or NotSupportedException) // "" or a :stream path
    {
        Console.WriteLine($"Can't replay {csv}: {ex.Message}");
        return 1;
    }
}

// 1 for any failure: the count itself lost its low 8 bits on Linux, so exactly 256 failures exited 0.
if (args.Contains("--simulate")) return Simulate.Run() > 0 ? 1 : 0;

// A GPU Tweak III profile's fan curve into the Curve (core temperature); the mode isn't changed.
if (args.Contains("--import-gputweak"))
{
    // Alone: other flags beside it were silently ignored (review, 2026-11-03).
    if (args.Length != 2 || args[0] != "--import-gputweak" || Args.Value(args, "--import-gputweak") is not { } profile)
    {
        Console.WriteLine("Usage: --import-gputweak <GPU Tweak III profile.xml>, alone");
        return 1;
    }
    string settingsFile = ServiceLink.SettingsFileInUse();
    if (RootIntoUserFile(settingsFile) is { } refuse) { Console.WriteLine($"Not imported: {refuse}"); return 1; }
    try
    {
        var gt = GpuTweakProfile.Read(profile);
        AppSettings.Update(x => x with { Fans = x.Fans with { Curve = gt.Curve, Source = FanSource.Core } }, AppSettings.Load(settingsFile).Settings, out string? why, settingsFile);
        Console.WriteLine(why is not null ? $"Not imported: {why}"
            : $"Imported \"{gt.Profile}\" into {settingsFile}: {string.Join(", ", gt.Curve.Select(p => $"{p.TempC:0} °C {p.Percent} %"))} (core temperature)." +
              (gt.Note.Length > 0 ? $" Note: {gt.Note}." : "") + " The fan mode is unchanged (--set Fans.Mode Curve to use it).");
        return why is null ? 0 : 1;
    }
    catch (InvalidDataException ex) { Console.WriteLine($"Not imported: {ex.Message}"); return 1; }
}

if (args.Contains("--settings"))
{
    // As root on Linux, the service may follow the window's file instead of root's: show the one it uses.
    string file = ServiceLink.SettingsFileInUse();
    Console.WriteLine($"{file}{(file != AppSettings.FilePath ? " (the window's, which the service follows)" : "")}{(File.Exists(file) ? "" : " (not saved yet: defaults)")}");
    Console.WriteLine(AppSettings.Load(file).Settings.Describe());
    return 0;
}

// Settings to and from a file (a backup, or another PC): Linux has no Settings window to do it from when headless.
if (args.Contains("--export-settings") || args.Contains("--import-settings"))
{
    // One at a time, each with its own file: both together exported over the file meant for import (review, 2026-11-02).
    bool export = args.Contains("--export-settings");
    if ((export && args.Contains("--import-settings")) || args.Contains("--set")
        || Args.Value(args, export ? "--export-settings" : "--import-settings") is not { } file)
    {
        Console.WriteLine("Usage: --export-settings <file> or --import-settings <file>, alone");
        return 1;
    }
    // The service follows the window's file once turned on from it (Linux): that's the one in use.
    string settingsFile = ServiceLink.SettingsFileInUse();
    string? why = export ? AppSettings.ExportSaved(file, settingsFile) : RootIntoUserFile(settingsFile);
    if (!export && why is null && AppSettings.Import(file, AppSettings.Load(settingsFile).Settings, out why) is { } imported)
        AppSettings.Update(_ => imported, imported, out why, settingsFile);
    Console.WriteLine(why is null ? (export ? $"Exported {settingsFile} to {file}."
                                           : $"Imported {file} into {settingsFile}. A running --run or app picks it up when restarted.")
                                  : $"Not {(export ? "exported" : "imported")}: {why}");
    return why is null ? 0 : 1;
}

if (args.Contains("--set"))
{
    if (Args.Value(args, "--set") is not { } name || Args.Value(args, "--set", 2) is not { } value)
    {
        Console.WriteLine("Usage: --set <setting> <value>, e.g. --set PowerLimitPercent 85 or --set Fans.Mode Smart");
        return 1;
    }
    try
    {
        // Through Update: a settings.json that won't parse is left alone, not overwritten with defaults plus this one change.
        var current = AppSettings.Load().Settings;
        AppSettings.Update(s => s.With(name, value), current, out string? why);
        if (why is not null) { Console.WriteLine($"Not saved: {why}"); return 1; }
        Console.WriteLine($"Saved {name} = {value} to {AppSettings.FilePath}. A running --run or app picks it up when restarted " +
                          "(the Linux service following this file: within 5 s).");
        // The service follows the window's file once turned on from it: root's own file doesn't reach it then.
        if (ServiceLink.SettingsFileInUse() is var inUse && inUse != AppSettings.FilePath)
            Console.WriteLine($"Note: the service follows {inUse} (the window's settings), not this file: change it in the window.");
        return 0;
    }
    catch (ArgumentException ex) { Console.WriteLine($"Not saved: {ex.Message}"); return 1; }
}

using var monitor = new GpuMonitor(AppSettings.Load(ServiceLink.SettingsFileInUse()).Settings.UsePawnIo);

if (args.Contains("--bench")) return Bench.Run(monitor);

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
    return 0;
}

if (run is not null) return RunFan(monitor, "", args, run);

if (args.Contains("--fan")) return RunFan(monitor, Args.Value(args, "--fan") ?? "", args);

if (args.Contains("--alerts")) return RunAlerts(monitor, args);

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

        if (s.SlotAmps is double slot)
            Console.WriteLine($"    pcie slot: {slot:F2} A" + (s.MonitorConnectorAmps is double nv ? $"  (16-pin by NVIDIA's monitor: {nv:F2} A)" : ""));
        if (s.Connector is { PerPin: false } whole)
            Console.WriteLine($"    connector: {whole.MinVolts:F3} V  {whole.TotalAmps:F2} A  {whole.TotalWatts:F1} W  (whole connector, NVIDIA's power monitor)");
        else if (s.Connector is { } c)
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
return 0;

// Root writing your settings.json under your home: the folder is yours, so it could be swapped for a link between the
// check and the write, and Linux has no folder hold to stop it (review, 2026-11-11). It's your file: write it as you.
static string? RootIntoUserFile(string file) =>
    OperatingSystem.IsLinux() && TrustedPaths.IsElevated && file != AppSettings.FilePath
        ? $"run this without sudo: {file} is your own settings file, and root won't write into your folder" : null;

// --run: the saved settings, power limit included. --fan <mode>: a quick test with defaults (power left alone).
static int RunFan(GpuMonitor monitor, string mode, string[] args, RunStart? run = null)
{
    bool saved = run is not null;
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
        var restore = monitor.RestoreAutoFans(gpu.Index);
        Console.WriteLine(restore.IsOk ? "Fans are back on the driver's automatic curve." : $"Couldn't restore automatic fans: {restore.Text}");
        return restore.IsOk ? 0 : 1;
    }

    AppSettings settings;
    var follower = run?.Follower;
    string? follow = follower?.FollowedPath;
    bool usingFollowed = false; // the followed file has been read, so the status can name it
    AppSettings? mine = null; // --fan: your saved settings, read once, for the boost cap, Auto's input and the disclaimer
    if (run is not null)
    {
        if (follower?.Refused is { } refused) Console.WriteLine($"Not following the window's settings: {refused}");
        settings = run.Settings;
        usingFollowed = run.UsingFollowed;
        // Under sudo this is root's home (/root/.local/share/...), not yours: say which file, so defaults aren't a surprise.
        string own = AppSettings.FilePath;
        Console.WriteLine(follow is not null && usingFollowed ? $"Settings: following {follow} (the window's; changes there apply within 5 s)"
                          // Said, not claimed: it said "following" while running on root's own file (review, 2026-11-03).
                          : follow is not null ? $"Settings: following {follow}, but it won't read now: using {(File.Exists(own) ? own : "defaults")} until it does"
                          : File.Exists(own) ? $"Settings: {own}" : $"Settings: {own} not found, using defaults");
        foreach (var problem in run.Problems) Console.WriteLine($"settings: {problem}");
        if (usingFollowed && follower!.InitialProblems is { } followProblems) Console.WriteLine($"settings: {followProblems}");
    }
    // Your choice about the boost cap stands in a test: the defaults wrote it even with it turned off.
    else if (mode.Equals("curve", StringComparison.OrdinalIgnoreCase))
        settings = new() { Fans = new() { Mode = FanMode.Curve }, CapAtRatedBoost = (mine = AppSettings.Load().Settings).CapAtRatedBoost };
    else if (mode.Equals("smart", StringComparison.OrdinalIgnoreCase))
    {
        mine = AppSettings.Load().Settings;
        settings = new() { Fans = new() { Mode = FanMode.Smart, SmartInput = mine.Fans.SmartInput }, CapAtRatedBoost = mine.CapAtRatedBoost };
    }
    else if (int.TryParse(mode, out int pct) && pct is >= 0 and <= 100)
        settings = new() { Fans = new() { Mode = FanMode.Fixed, FixedPercent = pct }, CapAtRatedBoost = (mine = AppSettings.Load().Settings).CapAtRatedBoost };
    else { Console.WriteLine("Usage: --fan <0-100> | curve | smart | auto  [--duration secs]"); return 1; }
    var options = settings.Fans;
    // The window's rule here too: nothing is written to the card until the disclaimer is accepted (the CLI drove fans and
    // power without it, review 2026-11-03). --run: the settings it runs on. A service following the window's file was
    // turned on from the window, which has its own gate: not checked against root's file when the window's won't read for
    // a moment, or a bad byte at boot left the service refusing and systemd giving up (review of that, 2026-11-03).
    bool followsWindow = follower?.FollowedPath is not null;
    if (!followsWindow && !DisclaimerTerms.Accepted(mine ?? settings))
    {
        // The service runs as root on root's own settings: its acceptance is root's (review, 2026-11-19).
        Console.WriteLine("The disclaimer hasn't been accepted: open ReTweak, or run ReTweak.Cli --disclaimer at a terminal " +
                          "(for the service on its own settings: sudo -H ReTweak.Cli --disclaimer). Then: sudo systemctl restart retweak");
        // Its own code: linux/retweak.service won't restart on it (RestartPreventExitStatus=3). With 1, Restart=on-failure
        // tried again every 5 s for good, systemd never gave up (review, 2026-11-09).
        return 3;
    }

    if (Duration(args) is not { } duration) return 1;

    // The same loop as the app: fans, power limit, emergency cut, and the app's alerts, headless: temperatures and die
    // spread every tick, the connector pins when the card has the sensor.
    using var session = new GpuSession(monitor, gpu.Index, settings.Alerts);
    var control = session.Control!; // a controlling session
    if (GpuControl.CanWrite && !control.InControl)
    {
        Console.WriteLine("Another ReTweak (the app, the service or another --run / --fan) is controlling the fans and power. Stop it first.");
        return 1;
    }
    control.Notice += (title, text) => Console.WriteLine($"*** {title}: {text}");
    session.Apply(settings);
    session.AlertRaised += a => Console.WriteLine($"{DateTime.Now:HH:mm:ss}  ALERT {a.Severity}: {a.Title} - {a.Detail}");
    session.AlertCleared += key => Console.WriteLine($"{DateTime.Now:HH:mm:ss}  alert cleared: {key}");
    session.Start();
    var done = new ManualResetEventSlim();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
    AppDomain.CurrentDomain.ProcessExit -= ShutdownLog;
    session.ReleaseOnExit(); // console closed, or a throw in the loop: still hand the fans back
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
                session.Apply(settings);
                Console.WriteLine($"{DateTime.Now:HH:mm:ss}  settings changed in the window: applied ({settings.Fans.Mode}, power limit {settings.PowerLimitPercent} %)");
                Diag.Info(DiagCategory.Settings, "settings followed from the window", new { file = follow, problems = why });
            }
        }
        var (s, fanStatus) = session.Tick();
        var st = fanStatus!; // a GPU with fans: picked above
        if (saved && OperatingSystem.IsLinux() && GpuControl.CanWrite && control.InControl)
            ServiceLink.WriteStatus(new(DateTime.UtcNow, BuildInfo.Display, st.Mode, st.Text,
                control.EmergencyActive || control.ConnectorCutActive ? AlertSeverity.Critical : st.Severity,
                settings.PowerLimitPercent, control.EmergencyActive || control.ConnectorCutActive, usingFollowed ? follow : null, session.Alerts.Active, control.CoreClockCap));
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

static int RunAlerts(GpuMonitor monitor, string[] args)
{
    var gpu = monitor.Gpus.FirstOrDefault(g => monitor.HasConnectorSensor(g.Index));
    if (gpu is null) { Console.WriteLine("No connector sensor found."); return 1; }

    string? logPath = Args.Value(args, "--log");
    if (args.Contains("--log") && logPath is null) { Console.WriteLine("Usage: --log <file.csv>"); return 1; }
    if (Duration(args) is not { } duration) return 1;
    var log = logPath is not null ? new CsvLogger(logPath) : null;

    // Watching only: the connector's alerts at their defaults, nothing written to the card.
    using var session = new GpuSession(monitor, gpu.Index, alerts: null, control: false, connectorLog: log);
    var sampler = session.Sampler!; // a GPU with the sensor: picked above
    session.AlertRaised += a =>
    {
        Console.ForegroundColor = a.Severity == AlertSeverity.Critical ? ConsoleColor.Red : ConsoleColor.Yellow;
        Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  {a.Severity}: {a.Title} - {a.Detail}");
        Console.ResetColor();
        // Beep off-thread: alert events run on the sampler thread, and a 300 ms beep there would drop frames.
        if (a.Severity == AlertSeverity.Critical) Task.Run(() => { if (OperatingSystem.IsWindows()) Console.Beep(1200, 300); });
    };
    sampler.Error += ex => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  sampler error (still running): {ex.Message}");
    session.AlertCleared += k => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  cleared: {k}");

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
    if (logPath is not null)
    {
        const string header = "time,board_w,limit_w,temp_c,core_mhz,mem_mhz,load_pct,mem_temp_c,hotspot_c,hotspot_max_c";
        string gpuPath = Path.ChangeExtension(logPath, ".gpu.csv");
        // An older log with different columns: start a new file rather than append rows that don't match its header.
        if (File.Exists(gpuPath) && File.ReadLines(gpuPath).FirstOrDefault() is { } existing && existing != header)
        {
            gpuPath = Path.ChangeExtension(logPath, $".gpu.{DateTime.Now:yyyyMMdd-HHmmss}.csv");
            Console.WriteLine($"{Path.GetFileName(Path.ChangeExtension(logPath, ".gpu.csv"))} has older columns; writing {Path.GetFileName(gpuPath)} instead.");
        }
        bool fresh = !File.Exists(gpuPath) || new FileInfo(gpuPath).Length == 0;
        gpuLog = new StreamWriter(gpuPath, append: true) { AutoFlush = true };
        if (fresh) gpuLog.WriteLine(header);
    }

    Console.WriteLine($"Monitoring {gpu.Name} connector. Ctrl+C to stop." + (log is null ? "" : " Logging to CSV.") +
                      (duration == Timeout.InfiniteTimeSpan ? "" : $" Stopping after {duration.TotalSeconds:F0} s."));
    session.Start();
    var done = new ManualResetEventSlim();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };

    var inv = System.Globalization.CultureInfo.InvariantCulture;
    var started = System.Diagnostics.Stopwatch.StartNew();
    while (!done.Wait(1000) && (duration == Timeout.InfiniteTimeSpan || started.Elapsed < duration))
    {
        var (s, _) = session.Tick(); // core / memory temperature alerts too
        gpuLog?.WriteLine(string.Join(",", DateTime.Now.ToString("O"), s.PowerWatts?.ToString("F1", inv), s.PowerLimitWatts?.ToString("F0", inv),
                                      s.CoreTempC?.ToString("F2", inv), s.CoreClockMhz, s.MemoryClockMhz, s.GpuUtilization,
                                      s.MemoryTempC?.ToString("F0", inv), s.HotspotC?.ToString("F2", inv),
                                      s.HotspotMaxC?.ToString("F2", inv)));
    }
    gpuLog?.Dispose();
    Console.WriteLine("Stopped.");
    return 0;
}

// --duration <seconds>: unlimited without it; null (after saying why) when it's there but not a whole number above 0.
static TimeSpan? Duration(string[] args)
{
    if (!args.Contains("--duration")) return Timeout.InfiniteTimeSpan;
    if (int.TryParse(Args.Value(args, "--duration"), out int secs) && secs > 0) return TimeSpan.FromSeconds(secs);
    Console.WriteLine("Usage: --duration <seconds>, a whole number above 0");
    return null;
}

/// <summary>
/// What --run starts on, read once: the followed file (Linux service: the window's, when it was turned on from there,
/// see ServiceLink), else root's (or your) own; and what loading it reported.
/// </summary>
sealed record RunStart(AppSettings Settings, SettingsFollower? Follower, bool UsingFollowed, IReadOnlyList<string> Problems)
{
    // The followed file through the follower's timed read: a FIFO there blocked the service here, before any fan, power or
    // cut was applied (review, 2026-11-03).
    public static RunStart Read()
    {
        var follower = OperatingSystem.IsLinux() ? new SettingsFollower() : null;
        if (follower?.Initial() is { } followed) return new(followed, follower, true, []);
        var own = AppSettings.Load(); // root's own if the window's won't read
        return new(own.Settings, follower, false, own.Problems);
    }
}

/// <summary>The command line's conventions, one place (the simulation checks them).</summary>
static class Args
{
    public static readonly string[] Known =
    [
        "--watch", "--alerts", "--log", "--duration", "--bench", "--simulate", "--replay", "--fans", "--fan", "--run", "--disclaimer",
        "--settings", "--set", "--export-settings", "--import-settings", "--import-gputweak", "--debug", "--version", "--license", "--security-check",
        "--diagnostics-bundle", "--curve-report", "--hold-test",
    ];

    /// <summary>The first --flag that isn't one of <see cref="Known"/>, or null.</summary>
    public static string? Unknown(string[] args) => args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal) && !Known.Contains(a));

    /// <summary>
    /// The value after <paramref name="flag"/> (the nth, for --set's two): null when the flag isn't there, has nothing after
    /// it, or what follows is another flag ("--replay --debug" tried to open a file called "--debug").
    /// </summary>
    public static string? Value(string[] args, string flag, int nth = 1)
    {
        int i = Array.IndexOf(args, flag);
        return i >= 0 && i + nth < args.Length && !args[i + nth].StartsWith("--", StringComparison.Ordinal) ? args[i + nth] : null;
    }
}
