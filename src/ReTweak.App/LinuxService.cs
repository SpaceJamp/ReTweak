using System.Diagnostics;

namespace ReTweak.App;

/// <summary>
/// The systemd service (linux/retweak.service) that runs the control loop as root from boot. The window runs as you and
/// only monitors, so on Linux it offers once to turn the service on (<see cref="Core.AppSettings.ServicePromptShown"/>).
/// </summary>
public static class LinuxService
{
    private const string Unit = "retweak.service";
    /// <summary>ServiceLink.OwnerFile as the service sees it: it runs as root, with HOME=/root (linux/retweak.service).</summary>
    private const string OwnerFile = ReTweak.Core.ServiceLink.RootOwnerFile;

    /// <summary>Installed but not enabled: the Arch package installs it, the AppImage doesn't ("not-found" or an error then).</summary>
    public static bool InstalledButOff() => Run("systemctl", "is-enabled", Unit).Output == "disabled";

    /// <summary>
    /// Points the service at your settings file (it follows it from then on), then enables and starts it, through polkit's
    /// password prompt unless already root (whose settings the service reads already). Null when it worked, else why not.
    /// </summary>
    public static string? Enable(string settingsFile)
    {
        // One root command, so one password prompt. Full paths: pkexec runs this as root. The file goes in as "$1", never
        // into the script text.
        // Not following a user's file: the owner file goes, or one an earlier Enable left kept the service on it.
        string[] command = Core.TrustedPaths.IsElevated || !File.Exists(settingsFile)
            ? ["/usr/bin/sh", "-c", $"/usr/bin/rm -f {OwnerFile} && exec /usr/bin/systemctl enable --now {Unit}"]
            : ["/usr/bin/sh", "-c", $"/usr/bin/install -d -m 700 {Path.GetDirectoryName(OwnerFile)} && printf '%s\\n' \"$1\" > {OwnerFile} " +
               $"&& exec /usr/bin/systemctl enable --now {Unit}", "sh", settingsFile];
        var (code, _, error) = Core.TrustedPaths.IsElevated ? Run(command[0], command[1..]) : Run("pkexec", command);
        return code switch
        {
            0 => null,
            126 when !Core.TrustedPaths.IsElevated => "The password prompt was cancelled.",
            _ => error.Length > 0 ? error : $"systemctl ended with code {code}.",
        };
    }

    private static (int Code, string Output, string Error) Run(string file, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var error = p.StandardError.ReadToEndAsync(); // both at once: one full pipe would stall the other
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, output.Trim(), error.Result.Trim());
        }
        catch (Exception ex) { return (-1, "", $"Couldn't run {file}: {ex.Message}"); }
    }
}
