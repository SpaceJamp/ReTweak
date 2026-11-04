using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Win32;

namespace ReTweak.Core;

/// <summary>
/// The diagnostics bundle and the environment summary, shared by the app ("Save diagnostics to Desktop") and the CLI
/// (--diagnostics-bundle, which is how the Linux service makes one).
/// </summary>
public static class DiagnosticsBundle
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Everything about the machine and ReTweak's setup that helps explain a log.</summary>
    public static object Describe(GpuMonitor? monitor, AppSettings settings) => new
    {
        retweak = BuildInfo.Full,
        exe = Environment.ProcessPath,
        args = Environment.GetCommandLineArgs().Skip(1),
        os = Environment.OSVersion.VersionString,
        dotnet = Environment.Version.ToString(),
        is64Bit = Environment.Is64BitProcess,
        admin = TrustedPaths.IsElevated,
        cpuCount = Environment.ProcessorCount,
        culture = System.Globalization.CultureInfo.CurrentCulture.Name,
        nvidiaDriver = monitor?.DriverVersion,
        pawnIo = PawnIoVersion(),
        gpus = monitor?.Gpus.Select(g => new
        {
            g.Index, g.Name, g.PciBus, deviceId = $"{g.DeviceId:X4}", subsystem = $"{g.SubVendorId:X4}:{g.SubDeviceId:X4}",
            connectorSensor = monitor.HasConnectorSensor(g.Index),
            memoryTemp = monitor.HasMemoryTemperature(g.Index),
            hotspot = monitor.HotspotState(g.Index).ToString(),
            hotspotNote = monitor.HotspotNote(g.Index),
            fans = monitor.FanCount(g.Index),
            fanRange = monitor.FanSpeedRange(g.Index) is var (min, max) ? $"{min}-{max}%" : null,
            details = monitor.Details(g.Index),
        }),
        otherFanTools = Process.GetProcesses().Select(p => p.ProcessName)
            .Where(n => n.Contains("GPU Tweak", StringComparison.OrdinalIgnoreCase) || n.Contains("ASUSGPUFan", StringComparison.OrdinalIgnoreCase)
                     || n.Contains("Afterburner", StringComparison.OrdinalIgnoreCase) || n.Contains("FanControl", StringComparison.OrdinalIgnoreCase)
                     || n.Contains("HWiNFO", StringComparison.OrdinalIgnoreCase) || n.Contains("HWMonitor", StringComparison.OrdinalIgnoreCase)
                     || n.Contains("lact", StringComparison.OrdinalIgnoreCase))
            .Distinct(),
        settings,
    };

    private static string? PawnIoVersion()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            return key?.GetValue("DisplayVersion") as string ?? (key is null ? "not installed" : "installed");
        }
        catch (Exception) { return null; }
    }

    /// <summary>The security self-audit with ReTweak's folders filled in. Windows only (it reads the registry): null elsewhere.</summary>
    public static IReadOnlyList<SecurityFinding>? SecurityFindings(AppSettings settings) =>
        OperatingSystem.IsWindows()
            ? SecurityCheck.Run(dataFolder: AppSettings.Folder, diagnosticsFolder: Diag.DefaultFolder,
                                logFolder: settings.LogConnector ? settings.LogFolder : null)
            : null;

    /// <summary>
    /// Zips the diagnostic logs, settings, the latest connector CSVs, an environment summary and (Windows) the security
    /// check into <paramref name="folder"/>, and returns the zip's path.
    /// </summary>
    public static string Save(string folder, GpuMonitor? monitor, AppSettings settings)
    {
        Diag.Info(DiagCategory.App, "saving diagnostics bundle", new { folder });
        Diag.FlushTiming();
        Thread.Sleep(300); // let the writer catch up
        // The folder is the user's choice (the Desktop, or the CLI's argument): an elevated ReTweak only writes there if
        // it's a plain folder in the user's profile. The zip itself is created new (never through an existing file or link).
        if (!TrustedPaths.IsAllowedUserFolder(folder))
            throw new UnauthorizedAccessException($"{folder} isn't a plain folder in your profile; not writing there as administrator.");
        string zipPath = Path.Combine(folder, $"ReTweak-diagnostics-b{BuildInfo.Build}-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        ZipArchive zip;
        // CreateNew: refused if the name exists (a planted file or link), never written through; ZipFile.Open(Create)
        // truncated and followed one (audit, 2026-11-01).
        using (TrustedPaths.HoldPlainFolder(folder))
            zip = new ZipArchive(new FileStream(zipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None), ZipArchiveMode.Create);
        using var _ = zip;

        var summary = zip.CreateEntry("environment.json");
        using (var w = new StreamWriter(summary.Open()))
            w.Write(JsonSerializer.Serialize(Describe(monitor, settings), Indented));
        if (SecurityFindings(settings) is { } findings)
        {
            var security = zip.CreateEntry("security-check.txt");
            using var w = new StreamWriter(security.Open());
            w.Write(SecurityCheck.Format(findings));
        }

        foreach (var file in Diag.LogFiles(Diag.DefaultFolder)) AddShared(zip, file, "diagnostics/" + Path.GetFileName(file));
        // Both folders are the user's to change: elevated, only copy from plain folders in their profile, so a
        // junction or a planted log folder can't make ReTweak copy files only administrators can read into a
        // zip the user can open.
        string settingsFile = Path.Combine(AppSettings.Folder, "settings.json");
        if (File.Exists(settingsFile) && TrustedPaths.IsAllowedUserFolder(AppSettings.Folder))
            using (TrustedPaths.HoldPlainFolder(AppSettings.Folder)) AddShared(zip, settingsFile, "settings.json");
        if (Directory.Exists(settings.LogFolder) && TrustedPaths.IsAllowedUserFolder(settings.LogFolder))
            using (TrustedPaths.HoldPlainFolder(settings.LogFolder))
                foreach (var csv in Directory.GetFiles(settings.LogFolder, "retweak-*.csv").OrderByDescending(File.GetLastWriteTime).Take(2))
                    AddShared(zip, csv, "connector-logs/" + Path.GetFileName(csv));
        return zipPath;
    }

    /// <summary>Copies a file that may still be open for writing (the current log).</summary>
    private static void AddShared(ZipArchive zip, string path, string name)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return; // a link: could point anywhere
            using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // On the open handle: a hard link (or a file swapped for a link after the check above) to a file only
            // administrators may read isn't copied into a zip you can open (review, 2026-11-03).
            if (TrustedPaths.IsElevated && !TrustedPaths.OpenedAsNamed(src.SafeFileHandle, path)) return;
            using var dst = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
            src.CopyTo(dst);
        }
        catch (IOException) { /* skip a file that vanished */ }
    }
}
