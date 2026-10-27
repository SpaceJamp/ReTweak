using Avalonia;
using Avalonia.Controls;
using ReTweak.Core;

// ReTweak uses Windows APIs (tray, registry, Task Scheduler) behind OperatingSystem checks: like Core, say so, so the
// platform analyzer is satisfied.
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

namespace ReTweak.App;

/// <summary>
/// Entry point. ReTweak.exe has one extra mode, the fan watchdog (<see cref="FanWatchdog"/>), which must run
/// without starting the UI; everything else goes to the normal Avalonia startup.
/// </summary>
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is [FanWatchdog.Arg, var pid])
            return FanWatchdog.Run(pid, OperatingSystem.IsWindows() ? Native.TrayIcon.WindowClass : null);
        // Explicit: started with Windows, ReTweak lives in the tray with no window open.
        try { return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown); }
        catch (Avalonia.Wayland.AvaloniaWaylandException e)
        {
            // No session, or a compositor without xdg-shell v3 (WSLg's): say so instead of a stack trace.
            Console.Error.WriteLine($"ReTweak needs a Wayland desktop (GNOME, KDE Plasma, Hyprland, Sway...): {e.Message}");
            Console.Error.WriteLine("Without one, ReTweak.Cli does everything except the window.");
            return 1;
        }
    }

    /// <summary>Windows: Win32. Linux: Wayland only, no X11 (not even XWayland).</summary>
    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>();
        builder = OperatingSystem.IsWindows() ? builder.UseWin32() : builder.UseWayland();
        return builder.UseSkia().UseHarfBuzz().WithInterFont();
    }
}
