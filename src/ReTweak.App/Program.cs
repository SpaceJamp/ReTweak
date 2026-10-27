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
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont();
}
