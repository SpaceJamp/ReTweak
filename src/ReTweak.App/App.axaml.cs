using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using ReTweak.Core;
using TrayIcon = ReTweak.App.Native.TrayIcon; // ours (Win32), not Avalonia's

namespace ReTweak.App;

public partial class App : Application
{
    private Window? _window;
    // Held for the process lifetime: only one ReTweak should poll the sensor and own the tray icon.
    private static Mutex? _singleInstance;
    // Held only by an elevated copy, so a second elevated launch can tell it isn't taking over a normal one.
    private static Mutex? _elevatedInstance;
    private const string InstanceName = @"Local\ReTweak.SingleInstance", ElevatedName = @"Local\ReTweak.ElevatedInstance";

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;

        var cmdArgs = Environment.GetCommandLineArgs();
        bool first;
        try { _singleInstance = new Mutex(initiallyOwned: true, InstanceName, out first); }
        catch (UnauthorizedAccessException) { first = false; } // an elevated copy created it
        // "Restart as administrator": the normal copy started this one and is exiting.
        if (!first && _singleInstance is not null && cmdArgs.Contains(Elevation.RestartArg))
            first = WaitForPreviousInstance(_singleInstance, TimeSpan.FromSeconds(10));

        if (Elevation.IsAdmin && OperatingSystem.IsWindows())
        {
            _elevatedInstance = new Mutex(initiallyOwned: true, ElevatedName, out bool firstElevated);
            // Run as administrator while a normal copy runs: that copy can't read the hotspot or set fans, so take over.
            if (!first && firstElevated && _singleInstance is not null && TrayIcon.AskRunningInstanceToExit())
                first = WaitForPreviousInstance(_singleInstance, TimeSpan.FromSeconds(30))
                        || true; // it was told to exit: carry on rather than leave nothing running
        }

        if (!first)
        {
            if (OperatingSystem.IsWindows()) TrayIcon.SignalRunningInstance(); // bring the running copy to the front instead
            else AskToShow();
            desktop.Shutdown();
            return;
        }

        // --minimized: started at logon; stay in the tray until the user opens the window. On Linux the window shows
        // anyway when the desktop has no tray (MainWindow.AddLinuxTrayAsync).
        bool minimized = cmdArgs.Contains("--minimized", StringComparer.OrdinalIgnoreCase) && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux());
        var settings = AppSettings.Load();
        Diagnostics.Apply(settings.DiagnosticsLevel); // before anything else, so startup problems are logged
        Diagnostics.HookCrashes();
        foreach (var problem in AppSettings.LoadProblems) Diag.Warn(DiagCategory.Settings, problem);
        // Said, not only logged: it ran on defaults (fan mode, cut, thresholds) with nothing on screen (review, 2026-11-03).
        if (AppSettings.LoadProblems.FirstOrDefault(p => p.StartsWith("settings.json unreadable", StringComparison.Ordinal)) is { } unreadable)
            Avalonia.Threading.DispatcherTimer.RunOnce(() => Notifications.ShowInfo("ReTweak: settings couldn't be read",
                $"{unreadable}. Changes aren't saved until the file is fixed or removed" +
                (AppSettings.KeepsBadCopy && !unreadable.Contains("junction") ? " (a copy is kept as settings.json.bad)." : ".")),
                TimeSpan.FromSeconds(3));
        if (DisclaimerTerms.Accepted(settings)) { Start(desktop, settings, minimized); return; }
        // Nothing starts (no monitoring, no fan or power writes) until "use at your own risk" is accepted, once.
        Disclaimer.Create(accepted =>
        {
            DisclaimerTerms.Record(accepted);
            Diag.Info(DiagCategory.App, accepted ? "disclaimer accepted" : "disclaimer declined: exiting", new { version = DisclaimerTerms.Version });
            if (!accepted) { Diag.Shutdown(); desktop.Shutdown(); return; }
            settings = AppSettings.Update(s => s with { DisclaimerVersion = DisclaimerTerms.Version }, settings);
            Start(desktop, settings, minimized: false); // before the disclaimer closes: the app ends with its last window
        }).Show();
    }

    private void Start(IClassicDesktopStyleApplicationLifetime desktop, AppSettings settings, bool minimized)
    {
        GpuMonitor? monitor = null;
        MainViewModel? vm = null;
        try
        {
            monitor = new GpuMonitor();
            Diag.Info(DiagCategory.App, "started", DiagnosticsBundle.Describe(monitor, settings));
            vm = new MainViewModel(monitor, settings);
            _window = new MainWindow(vm);
            // Elevated, ReTweak may hold the fans at a manual speed: if it's killed, the watchdog hands them back.
            if (Elevation.IsAdmin && OperatingSystem.IsWindows() && monitor.Gpus.Any(g => monitor.FanCount(g.Index) > 0))
                Diag.Info(DiagCategory.Fan, FanWatchdog.Start() ? "fan watchdog started" : "fan watchdog couldn't start");
        }
        catch (Exception ex)
        {
            Diag.Error(DiagCategory.App, "couldn't start monitoring", ex, DiagnosticsBundle.Describe(monitor, settings));
            vm?.Dispose();      // its timer would keep polling the disposed monitor (audit, 2026-11-01)
            monitor?.Dispose(); // stop NVML and the hotspot sampler if the view model couldn't start
            _window = MainWindow.ForError(ex.Message);
            minimized = false; // an error with no visible window would be invisible
        }
        _window.Closed += (_, _) =>
        {
            Diag.Info(DiagCategory.App, "exiting");
            Diag.Shutdown();
            desktop.Shutdown();
        };
        _ = Task.Run(() =>
        {
            Autostart.MigrateIfElevated(); // build-folder task -> installed copy
            if (!Diag.IsOn(DiagLevel.Info) || !OperatingSystem.IsWindows()) return;
            // After the migration, so the check sees the task as it now is.
            var findings = DiagnosticsBundle.SecurityFindings(settings) ?? [];
            Diag.Write(findings.Any(x => x.Status >= CheckStatus.Warn) ? DiagLevel.Warn : DiagLevel.Info, DiagCategory.App, "security check",
                       findings.Where(x => x.Status != CheckStatus.Pass).Select(x => new { x.Area, x.Title, status = x.Status.ToString(), x.Detail }));
        });
        if (!minimized) _window.Show();
        if (!OperatingSystem.IsWindows() && _window is MainWindow main) ListenToShow(main);
    }

    // Linux: a second start asks the running copy to show itself, as Windows' window message does; it only shut down, so
    // the menu entry did nothing while ReTweak sat in the tray (review, 2026-11-11). A pipe in this user's name.
    private static string ShowPipe => $"ReTweak-show-{Environment.UserName}";

    private static void AskToShow()
    {
        try
        {
            using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", ShowPipe, System.IO.Pipes.PipeDirection.Out);
            pipe.Connect(1000);
        }
        catch (Exception ex) { Diag.Info(DiagCategory.App, "couldn't ask the running copy to show itself", new { ex.Message }); }
    }

    private static void ListenToShow(MainWindow window) => Task.Run(async () =>
    {
        while (true)
        {
            try
            {
                using var pipe = new System.IO.Pipes.NamedPipeServerStream(ShowPipe, System.IO.Pipes.PipeDirection.In, 1);
                await pipe.WaitForConnectionAsync();
                Avalonia.Threading.Dispatcher.UIThread.Post(window.ShowFromTray);
            }
            catch (Exception ex)
            {
                Diag.Info(DiagCategory.App, "show-window pipe failed; trying again in 30 s", new { ex.Message });
                await Task.Delay(TimeSpan.FromSeconds(30));
            }
        }
    });

    /// <summary>A normal copy is exiting (asked to, or after starting this one); take its place once it has.</summary>
    private static bool WaitForPreviousInstance(Mutex mutex, TimeSpan timeout)
    {
        try { return mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; } // it exited without releasing: ours now
    }
}
