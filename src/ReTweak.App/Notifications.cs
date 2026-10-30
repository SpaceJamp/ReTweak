using ReTweak.Core;
using TrayIcon = ReTweak.App.Native.TrayIcon;

namespace ReTweak.App;

/// <summary>
/// Notifications for alerts: on Windows the tray icon's balloons (Windows 10/11 show them as notifications), on Linux
/// the desktop's own (D-Bus). The in-app alerts show either way.
/// </summary>
internal static class Notifications
{
    /// <summary>Set by the main window once its tray icon exists (Windows only).</summary>
    public static TrayIcon? Tray { get; set; }

    /// <summary>User setting; in-app alerts are shown either way.</summary>
    public static bool Enabled { get; set; } = true;
    private static readonly Dictionary<string, DateTime> _lastShown = [];
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(30);

    /// <summary>A plain informational notification (e.g. "still running in the tray").</summary>
    public static void ShowInfo(string title, string text)
    {
        if (Enabled) Send(title, text, AlertSeverity.Info);
    }

    /// <summary>Shows warnings and criticals, at most once per alert per cooldown.</summary>
    public static void Show(Alert a)
    {
        if (!Enabled || (Tray is null && !OperatingSystem.IsLinux()) || a.Severity < AlertSeverity.Warning) return;
        string key = $"{a.Key}:{a.Severity}";
        if (_lastShown.TryGetValue(key, out var last) && DateTime.Now - last < Cooldown) return;
        _lastShown[key] = DateTime.Now;
        Send(a.Severity == AlertSeverity.Critical ? $"⚠ {a.Title}" : a.Title, a.Detail, a.Severity);
    }

    private static void Send(string title, string text, AlertSeverity severity)
    {
        if (OperatingSystem.IsLinux()) _ = LinuxDesktop.NotifyAsync(title, text, severity);
        else Tray?.ShowBalloon(title, text, severity);
    }
}
