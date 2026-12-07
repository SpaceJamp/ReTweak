using ReTweak.Core;

namespace ReTweak.App;

public enum AutostartState
{
    Off,
    /// <summary>Logon task registered for this exe.</summary>
    On,
    /// <summary>Logon task points at a different exe (the app was moved or rebuilt elsewhere).</summary>
    Stale,
}

/// <summary>
/// Start with Windows through a per-user logon task with highest privileges, so ReTweak starts
/// elevated (GPU hotspot, fan control) without a UAC prompt at every logon. Creating the task
/// needs administrator rights once. On Linux, an XDG autostart entry (~/.config/autostart) that opens the window in the
/// tray at login; nothing elevated (the service does the controlling).
/// </summary>
public static class Autostart
{
    private const string Arguments = "--minimized";
    // Created on first use: LogonTask is Windows-only, and Linux never gets here.
    private static LogonTask LogonTask => field ??= new(LogonTask.AppTaskName);

    private static string Exe => Environment.ProcessPath!;
    /// <summary>This exe is under Program Files, where only administrators can change it.</summary>
    // Under Program Files and in a folder only administrators can change: a subfolder a careless installer left writable
    // passed the prefix check, and the elevated logon task would have run an exe anyone could replace (review, 2026-11-03).
    public static bool IsInstalledCopy => TrustedPaths.IsUnder(Exe, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles))
                                          && Path.GetDirectoryName(Exe) is { } dir && SecurityCheck.NonAdminCanWrite(dir) is null
                                          && SecurityCheck.NonAdminCanWrite(Exe) is null; // an entry on the exe itself too

    private static string LinuxEntry => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c ? c : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
        "autostart", "retweak.desktop");
    // The Exec line of the desktop entry spec: the path quoted, with its reserved characters escaped.
    // An AppImage runs from a mount that's gone after a reboot: its own path ($APPIMAGE) is the one to start.
    private static string LinuxExec =>
        "Exec=\"" + (Environment.GetEnvironmentVariable("APPIMAGE") ?? Exe).Replace(@"\", @"\\\\").Replace("\"", "\\\\\"").Replace("`", @"\\`").Replace("$", @"\\$").Replace("%", "%%") + "\" " + Arguments;

    /// <summary>
    /// Starts this copy as administrator through Start with Windows' task, when that task runs this exe (no UAC prompt).
    /// True if it was started. Windows only; runs schtasks.exe.
    /// </summary>
    public static bool StartThroughTask() =>
        OperatingSystem.IsWindows() && LogonTask.Query() is { } t && string.Equals(t.Command, Exe, StringComparison.OrdinalIgnoreCase)
        && LogonTask.Start();

    /// <summary>Runs schtasks.exe (Windows), so call it once per use rather than per property read.</summary>
    public static AutostartState State
    {
        get
        {
            if (OperatingSystem.IsLinux())
                return !File.Exists(LinuxEntry) ? AutostartState.Off
                    : File.ReadLines(LinuxEntry).Contains(LinuxExec) ? AutostartState.On : AutostartState.Stale;
            if (OperatingSystem.IsWindows() && LogonTask.Query() is { } t)
                return string.Equals(t.Command, Exe, StringComparison.OrdinalIgnoreCase) && t.Arguments == Arguments
                    ? AutostartState.On : AutostartState.Stale;
            return AutostartState.Off;
        }
    }

    /// <summary>
    /// Registers (pointing at this exe) or removes the logon task.
    /// When unelevated, <paramref name="elevate"/> lets schtasks.exe ask for administrator rights (UAC).
    /// Blocks until done, including while the UAC prompt is up. Returns null on success, else the reason.
    /// </summary>
    public static string? Set(bool enabled, bool elevate)
    {
        // The task starts ReTweak as administrator with no prompt: only for the installed copy, which only administrators
        // can change. A build folder is yours, so any program you run could swap the exe (audit, 2026-11-01).
        if (enabled && OperatingSystem.IsWindows() && !IsInstalledCopy)
            return "only the installed copy (tools\\install.ps1, in Program Files) can start with Windows: this one is in a folder any program you run could change";
        if (OperatingSystem.IsLinux())
        {
            try
            {
                if (!enabled) File.Delete(LinuxEntry);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LinuxEntry)!);
                    File.WriteAllLines(LinuxEntry, ["[Desktop Entry]", "Type=Application", "Name=ReTweak",
                        "Comment=GPU monitoring, connector safety and fan control", LinuxExec, "Icon=retweak", "X-GNOME-Autostart-enabled=true"]);
                }
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }
        string? error;
        bool ok = enabled ? LogonTask.Register(Exe, Arguments, elevate, out error) : LogonTask.Remove(elevate, out error);
        return ok ? null : error;
    }

    /// <summary>
    /// Elevated, from Program Files, with the logon task still starting a copy elsewhere (the build folder):
    /// move the task here. Any other stale task is left for the Settings dialog to fix when the user saves.
    /// </summary>
    public static void MigrateIfElevated()
    {
        if (!TrustedPaths.IsElevated || !OperatingSystem.IsWindows()) return;
        try
        {
            // Only toward a protected copy, never away from one, so running a dev build doesn't undo an install.
            if (LogonTask.Query() is { } task && !string.Equals(task.Command, Exe, StringComparison.OrdinalIgnoreCase) && IsInstalledCopy)
            {
                string? why = Set(true, elevate: false);
                Diag.Info(DiagCategory.App, why is null ? "Start with Windows moved to the installed copy" : "couldn't move Start with Windows to the installed copy",
                          new { from = task.Command, to = Exe, why });
            }
        }
        catch (Exception) { /* best effort: the old task keeps working until the next try */ }
    }
}
