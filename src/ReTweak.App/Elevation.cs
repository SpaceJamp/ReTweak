using System.ComponentModel;
using System.Diagnostics;

namespace ReTweak.App;

/// <summary>Fan control needs administrator rights; monitoring doesn't, so ReTweak only asks when needed.</summary>
public static class Elevation
{
    /// <summary>Passed to the elevated copy so it waits for this one to exit instead of deferring to it.</summary>
    public const string RestartArg = "--elevated-restart";

    /// <summary>Starts an elevated copy (UAC prompt unless already elevated; Windows only), or a normal one with
    /// <paramref name="elevated"/> false; <paramref name="minimized"/>: in the tray. False if the user declined.</summary>
    public static bool StartElevatedCopy(bool elevated = true, bool minimized = false)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, RestartArg + (minimized ? " --minimized" : "")) { UseShellExecute = true, Verb = elevated ? "runas" : "" });
            return true;
        }
        catch (Win32Exception) { return false; } // UAC prompt cancelled
    }
}
