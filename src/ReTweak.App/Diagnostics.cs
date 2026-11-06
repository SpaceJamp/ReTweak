using ReTweak.Core;

namespace ReTweak.App;

/// <summary>
/// App side of the diagnostic log: where it goes, what the user picked (or --debug), and crash handlers. The startup
/// environment and the "Save diagnostics" bundle are Core's (DiagnosticsBundle), shared with the CLI.
/// </summary>
public static class Diagnostics
{
    public const string DebugArg = "--debug";
    /// <summary>
    /// Elevated, logs go to %ProgramData%\ReTweak\diagnostics, which only administrators can change: the
    /// elevated app creates and deletes files there, and must not do that in a folder the unelevated user
    /// controls. Unelevated, %LocalAppData%\ReTweak\diagnostics (the app has only the user's rights then).
    /// </summary>
    public static string Folder => Diag.DefaultFolder; // the same rule as the CLI's

    /// <summary>Why diagnostics couldn't start, or null.</summary>
    public static string? Problem { get; private set; }

    /// <summary>--debug on the command line: full (Trace) logging for this run, whatever Settings says.</summary>
    public static bool ForcedByArg { get; } =
        Environment.GetCommandLineArgs().Contains(DebugArg, StringComparer.OrdinalIgnoreCase);

    /// <summary>Applies the level from Settings (or --debug).</summary>
    public static void Apply(DiagLevel fromSettings)
    {
        var level = ForcedByArg ? DiagLevel.Trace : fromSettings;
        Problem = null;
        if (level != DiagLevel.Off && TrustedPaths.IsElevated && OperatingSystem.IsWindows() && !TrustedPaths.EnsureAdminOnlyFolder(Folder))
        {
            Problem = $"Couldn't secure {Folder} (a junction or a folder ReTweak can't take over), so diagnostics are off.";
            level = DiagLevel.Off;
        }
        try { Diag.Configure(level, Folder); }
        catch (Exception ex) { Problem = $"Diagnostics couldn't start: {ex.Message}"; }
    }

    /// <summary>Logs every unhandled exception, wherever it comes from, before the process goes down.</summary>
    public static void HookCrashes()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Diag.Error(DiagCategory.Error, "unhandled exception", e.ExceptionObject as Exception, new { e.IsTerminating });
            if (e.IsTerminating) Diag.Shutdown();
        };
        TaskScheduler.UnobservedTaskException += (_, e) => Diag.Error(DiagCategory.Error, "unobserved task exception", e.Exception);
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException +=
            (_, e) => Diag.Error(DiagCategory.Error, "unhandled UI exception", e.Exception, new { e.Exception.Message });
    }

    /// <summary>"Save diagnostics to Desktop": the bundle (DiagnosticsBundle) on the user's Desktop.</summary>
    public static string SaveBundle(GpuMonitor? monitor, AppSettings settings)
    {
        // A Desktop moved out of the profile (D:\Desktop) is refused as administrator: the profile then, not no bundle at all.
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        return DiagnosticsBundle.Save(TrustedPaths.IsAllowedUserFolder(desktop) ? desktop : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                                      monitor, settings);
    }

    /// <summary>Opens Explorer with the file selected (full path to explorer.exe, no ShellExecute). Windows only.</summary>
    public static void Reveal(string path)
    {
        if (OperatingSystem.IsWindows()) TrustedPaths.OpenInExplorer(path, select: true);
    }
}
