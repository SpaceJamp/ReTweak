using System.Globalization;

namespace ReTweak.Core;

/// <summary>The temperature drawn in the tray icon (asked for 2026-11-20): Auto's input, else the hotspot, else the core.</summary>
public static class TrayNumber
{
    /// <summary>Whole degrees, or null (no reading, or not a plausible one): the tray then shows the logo.</summary>
    public static string? Of(double? tempC) =>
        tempC is double c && double.IsFinite(c) && c is >= 0 and < 150 ? Math.Round(c).ToString("0", CultureInfo.InvariantCulture) : null;
}
