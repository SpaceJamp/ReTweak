using ReTweak.Core;
using Tmds.DBus.Protocol;

namespace ReTweak.App;

/// <summary>
/// The Linux desktop over D-Bus (the library comes with Avalonia): notifications (org.freedesktop.Notifications, which
/// KDE, GNOME and most others provide) and whether there's a tray host (a StatusNotifierWatcher: KDE out of the box,
/// GNOME with the AppIndicator extension). Best effort: without a session bus, neither.
/// </summary>
internal static class LinuxDesktop
{
    /// <summary>Shows a notification; critical alerts are marked urgent (they stay until dismissed on most desktops).</summary>
    public static async Task NotifyAsync(string title, string body, AlertSeverity severity)
    {
        try
        {
            var bus = DBusConnection.Session;
            await bus.ConnectAsync();
            await bus.CallMethodAsync(Message(bus, title, body, severity));
        }
        catch (Exception ex) { Diag.Debug(DiagCategory.App, "desktop notification failed", new { ex.Message }); }
    }

    // A MessageWriter is a ref struct: it can't live across an await, so the message is built here.
    private static MessageBuffer Message(DBusConnection bus, string title, string body, AlertSeverity severity)
    {
        using var w = bus.GetMessageWriter();
        w.WriteMethodCallHeader("org.freedesktop.Notifications", "/org/freedesktop/Notifications", "org.freedesktop.Notifications",
                                "Notify", "susssasa{sv}i", MessageFlags.None);
        w.WriteString("ReTweak");   // app name
        w.WriteUInt32(0);           // replaces no earlier one
        w.WriteString("retweak");   // icon: the package's hicolor icon
        w.WriteString(title);
        w.WriteString(body);
        w.WriteArray(Array.Empty<string>()); // no actions
        var hints = w.WriteDictionaryStart();
        w.WriteDictionaryEntryStart();
        w.WriteString("urgency");   // 0 low, 1 normal, 2 critical
        w.WriteVariantByte(severity == AlertSeverity.Critical ? (byte)2 : (byte)1);
        w.WriteDictionaryEnd(hints);
        w.WriteInt32(-1);           // the desktop's own timeout
        return w.CreateMessage();
    }

    /// <summary>A tray host is running, so a tray icon would show (and closing the window to it is safe).</summary>
    public static async Task<bool> HasTrayHostAsync()
    {
        try
        {
            var bus = DBusConnection.Session;
            await bus.ConnectAsync();
            return (await bus.ListServicesAsync()).Contains("org.kde.StatusNotifierWatcher");
        }
        catch (Exception) { return false; }
    }
}
