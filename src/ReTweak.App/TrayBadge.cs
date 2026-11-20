using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ReTweak.Core;

namespace ReTweak.App;

/// <summary>The tray icon's temperature: the number on a dark tile (readable on light and dark taskbars), white, or the
/// worst alert's colour from a warning up.</summary>
internal static class TrayBadge
{
    private static readonly IBrush Tile = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E));

    /// <summary>A <paramref name="size"/>-pixel square icon as PNG bytes.</summary>
    public static byte[] Png(string number, AlertSeverity worst, int size)
    {
        IBrush ink = worst >= AlertSeverity.Warning ? Palette.For(worst) : Brushes.White;
        var text = new FormattedText(number, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                                     new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold), size, ink);
        var glyphs = text.BuildGeometry(new Point());
        using var bitmap = new RenderTargetBitmap(new PixelSize(size, size));
        using (var ctx = bitmap.CreateDrawingContext())
        {
            ctx.DrawRectangle(Tile, null, new Rect(0, 0, size, size), size * 0.2, size * 0.2);
            if (glyphs is { Bounds: { Width: > 0, Height: > 0 } ink0 })
            {
                // The digits' own outline, as large as fits: two fill the tile, three shrink to its width.
                double room = size * 0.9, scale = Math.Min(room / ink0.Width, room / ink0.Height);
                var at = Matrix.CreateTranslation(-ink0.X - ink0.Width / 2, -ink0.Y - ink0.Height / 2)
                       * Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(size / 2.0, size / 2.0);
                using (ctx.PushTransform(at)) ctx.DrawGeometry(ink, null, glyphs);
            }
        }
        using var png = new MemoryStream();
        bitmap.Save(png, new PngBitmapEncoderOptions());
        return png.ToArray();
    }
}
