using Avalonia.Media;
using Avalonia.Media.Immutable;
using ReTweak.Core;

namespace ReTweak.App;

/// <summary>Colours, in code and in XAML (x:Static). Immutable brushes: safe from any thread.</summary>
internal static class Palette
{
    public static IBrush Ok { get; } = Make(0xFF, 0x2E, 0xCC, 0x71);
    public static IBrush Warn { get; } = Make(0xFF, 0xF5, 0xA6, 0x23);
    public static IBrush Critical { get; } = Make(0xFF, 0xE2, 0x26, 0x3C);
    public static IBrush Info { get; } = Make(0xFF, 0x4C, 0x9A, 0xFF);
    public static IBrush Muted { get; } = Make(0xFF, 0x8A, 0x91, 0xA0);
    // WinUI's dark-theme values: secondary / tertiary text, cards, empty bar tracks, chart grid lines.
    public static IBrush Secondary { get; } = Make(0xC5, 0xFF, 0xFF, 0xFF);
    public static IBrush Tertiary { get; } = Make(0x87, 0xFF, 0xFF, 0xFF);
    public static IBrush Window { get; } = Make(0xFF, 0x20, 0x20, 0x20);
    public static IBrush Card { get; } = Make(0x0D, 0xFF, 0xFF, 0xFF);
    public static IBrush CardStroke { get; } = Make(0x1C, 0xFF, 0xFF, 0xFF); // a light edge: a black one vanished on the dark window
    public static IBrush Track { get; } = Make(0x3F, 0xFF, 0xFF, 0xFF);
    public static IBrush GridLine { get; } = Make(0x28, 0xFF, 0xFF, 0xFF);

    public static IBrush For(AlertSeverity s) => s switch
    {
        AlertSeverity.Critical => Critical,
        AlertSeverity.Warning => Warn,
        AlertSeverity.Info => Info,
        _ => Ok,
    };

    private static IBrush Make(byte a, byte r, byte g, byte b) => new ImmutableSolidColorBrush(Color.FromArgb(a, r, g, b));
}
