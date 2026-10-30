using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;

namespace ReTweak.App;

/// <summary>
/// The tray icon's right-click menu (Windows): a small window in the dashboard's style instead of the plain Windows menu,
/// with live readings, the fan mode and the connector power cut. Opens by the cursor and closes when it loses the focus.
/// It opens with two light trails in the accent colour racing along its edges (a nod to Tron) and the rows sliding in one
/// after another; it closes with a quick fade. The animations run on the render thread (composition), so the once-a-second
/// GPU poll on the UI thread can't make them stutter. With Windows' animation effects off, it just appears and goes.
/// </summary>
public partial class TrayMenu : Window
{
    private readonly Action _open, _exit;
    private readonly bool _animate = AnimationsOn();
    private bool _closing, _closed;
    // The dashboard fan dot's curve: quick, with a touch of overshoot.
    private static readonly IEasing Settle = new SplineEasing(0.05, 0.9, 0.1, 1.05), Out = new CubicEaseOut(), In = new CubicEaseIn();

    public TrayMenu() : this(null!, () => { }, () => { }) { } // for the XAML previewer

    public TrayMenu(MainViewModel vm, Action open, Action exit)
    {
        (_open, _exit) = (open, exit);
        DataContext = vm;
        InitializeComponent();
        if (vm is null) return;
        PowerCut.IsChecked = vm.Settings.ConnectorPowerCut;
        PowerCut.IsCheckedChanged += (_, _) => vm.SetConnectorPowerCut(PowerCut.IsChecked == true);
        Deactivated += (_, _) => Close();
        KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) Close(); };
        if (_animate) Opened += (_, _) => AnimateIn(); // laid out, and before the first frame: no flash of the end state
    }

    /// <summary>Opens with a corner at the cursor (physical pixels), on the side that keeps it on screen: above a bottom taskbar.</summary>
    public void ShowAt(int x, int y)
    {
        var screen = Screens.ScreenFromPoint(new PixelPoint(x, y)) ?? Screens.Primary;
        double scale = screen?.Scaling ?? 1;
        Measure(Size.Infinity);
        var size = PixelSize.FromSize(DesiredSize, scale);
        int margin = (int)(Stage.Margin.Left * scale); // the card's corner, not the window's, goes to the cursor
        var work = screen?.WorkingArea ?? new PixelRect(x - size.Width, y - size.Height, size.Width, size.Height);
        int left = Math.Clamp(x - size.Width + margin, work.X, Math.Max(work.X, work.Right - size.Width));
        int top = y - size.Height + margin >= work.Y ? y - size.Height + margin : y - margin; // above the cursor, or below it
        Position = new PixelPoint(left, Math.Clamp(top, work.Y, Math.Max(work.Y, work.Bottom - size.Height)));
        Show();
        Activate();
    }

    /// <summary>
    /// The card fades in and rises 12 px into place (0-320 ms); the trails race from opposite corners along the top and
    /// bottom edges (0-280 ms) and fade (300-600 ms); each row slides up 8 px and fades in, 40 ms after the one above.
    /// </summary>
    private void AnimateIn()
    {
        if (ElementComposition.GetElementVisual(Card) is not { } card) return;
        var c = card.Compositor;
        Slide(c, card, 12, 0, 320, Settle);
        Fade(c, card, 0, 1, 0, 160, Out);
        Trail(c, TopTrail, fromRight: false);
        Trail(c, BottomTrail, fromRight: true);
        int i = 0;
        foreach (var row in Rows.Children)
            if (ElementComposition.GetElementVisual(row) is { } v)
            {
                double delay = 90 + 40 * i++;
                Slide(c, v, 8, delay, 260, Out);
                Fade(c, v, 0, 1, delay, 220, Out);
            }
    }

    private static void Trail(Compositor c, Control line, bool fromRight)
    {
        if (ElementComposition.GetElementVisual(line) is not { } v) return;
        line.Opacity = 1;
        v.CenterPoint = new Vector3D(fromRight ? line.Bounds.Width : 0, 0, 0);
        var grow = c.CreateVector3DKeyFrameAnimation();
        grow.Target = "Scale";
        grow.InsertKeyFrame(0, new Vector3D(0, 1, 1));
        grow.InsertKeyFrame(1, new Vector3D(1, 1, 1), new CubicEaseInOut());
        grow.Duration = TimeSpan.FromMilliseconds(280);
        v.StartAnimation("Scale", grow);
        Fade(c, v, 1, 0, 300, 300, In);
    }

    private static void Slide(Compositor c, CompositionVisual v, double dy, double delayMs, double ms, IEasing easing)
    {
        var to = v.Offset;
        var slide = c.CreateVector3DKeyFrameAnimation();
        slide.Target = "Offset";
        slide.InsertKeyFrame(0, to + new Vector3D(0, dy, 0));
        slide.InsertKeyFrame(1, to, easing);
        slide.DelayTime = TimeSpan.FromMilliseconds(delayMs);
        slide.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        slide.Duration = TimeSpan.FromMilliseconds(ms);
        v.StartAnimation("Offset", slide);
    }

    private static void Fade(Compositor c, CompositionVisual v, float from, float to, double delayMs, double ms, IEasing easing)
    {
        var fade = c.CreateScalarKeyFrameAnimation();
        fade.Target = "Opacity";
        fade.InsertKeyFrame(0, from);
        fade.InsertKeyFrame(1, to, easing);
        fade.DelayTime = TimeSpan.FromMilliseconds(delayMs);
        fade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        fade.Duration = TimeSpan.FromMilliseconds(ms);
        v.StartAnimation("Opacity", fade);
    }

    /// <summary>The close: the card fades and drops 6 px (120 ms), then the window goes.</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!_animate || _closed || e.Cancel || ElementComposition.GetElementVisual(Card) is not { } card) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        var c = card.Compositor;
        Fade(c, card, (float)card.Opacity, 0, 0, 120, In);
        var to = card.Offset;
        var drop = c.CreateVector3DKeyFrameAnimation();
        drop.Target = "Offset";
        drop.InsertKeyFrame(0, to);
        drop.InsertKeyFrame(1, to + new Vector3D(0, 6, 0), In);
        drop.Duration = TimeSpan.FromMilliseconds(120);
        card.StartAnimation("Offset", drop);
        Avalonia.Threading.DispatcherTimer.RunOnce(() => { _closed = true; Close(); }, TimeSpan.FromMilliseconds(130));
    }

    /// <summary>Windows' "Animation effects" (Accessibility): off means no animation here either.</summary>
    private static bool AnimationsOn() =>
        !OperatingSystem.IsWindows() || !SystemParametersInfo(SpiGetClientAreaAnimation, 0, out bool on, 0) || on;

    private const uint SpiGetClientAreaAnimation = 0x1042;
    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint action, uint param, out bool value, uint winIni);

    private void Open_Click(object? sender, RoutedEventArgs e) { Close(); _open(); }
    private void Exit_Click(object? sender, RoutedEventArgs e) { Close(); _exit(); }
}
