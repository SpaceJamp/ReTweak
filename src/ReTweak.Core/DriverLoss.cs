using System.Diagnostics;

namespace ReTweak.Core;

/// <summary>
/// Notices that the NVIDIA driver was replaced under ReTweak (a driver update): NVML then fails for good in this process
/// (error 17, no core temperature and no fan control until ReTweak restarted; log, 2026-12-19).
/// </summary>
public sealed class DriverLoss
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);
    private TimeSpan? _next; // null until a reading worked: a driver that never did isn't one that was replaced

    /// <summary>True when it's time to check whether a new process can reach the driver: 30 s without a reading, then every 30 s.</summary>
    public bool Update(GpuSnapshot s, TimeSpan now)
    {
        if (s.TemperatureC is not null || s.CoreClockMhz is not null || s.PowerWatts is not null) { _next = now + CheckEvery; return false; }
        if (_next is not TimeSpan next || now < next) return false;
        _next = now + CheckEvery;
        return true;
    }

    /// <summary>Whether a new process reaches the driver, by the driver's own nvidia-smi: restarting mid-install would only
    /// end in the "couldn't start monitoring" window. Blocks for up to 10 s.</summary>
    public static bool DriverIsBack()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(TrustedPaths.SystemExe("nvidia-smi.exe"), "-L") { UseShellExecute = false, CreateNoWindow = true });
            if (p is null) return false;
            if (p.WaitForExit(10_000)) return p.ExitCode == 0;
            p.Kill();
            return false;
        }
        catch (Exception) { return false; } // not there while the driver is being replaced
    }
}
