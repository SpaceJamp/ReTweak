using System.ComponentModel;
using System.Diagnostics;

namespace ReTweak.App;

/// <summary>Fan control needs administrator rights; monitoring doesn't, so ReTweak only asks when needed.</summary>
public static class Elevation
{
    /// <summary>Passed to the elevated copy so it waits for this one to exit instead of deferring to it.</summary>
    public const string RestartArg = "--elevated-restart";

    /// <summary>Elevated on Windows, root on Linux.</summary>
    public static bool IsAdmin { get; } = Environment.IsPrivilegedProcess;

    /// <summary>Starts an elevated copy (UAC prompt; Windows only). False if the user declined.</summary>
    public static bool StartElevatedCopy()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, RestartArg) { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch (Win32Exception) { return false; } // UAC prompt cancelled
    }
}
