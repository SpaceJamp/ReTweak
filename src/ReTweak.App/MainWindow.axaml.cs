using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using ReTweak.Core;
using TrayIcon = ReTweak.App.Native.TrayIcon; // ours (Win32), not Avalonia's

namespace ReTweak.App;

public sealed partial class MainWindow : Window
{
    private readonly TrayIcon? _tray; // Windows only
    private bool _exiting, _toldAboutTray, _minimizedForNoTray;
    private AlertSeverity _traySeverity = (AlertSeverity)(-1);
    private string _trayText = "";
    private long _trayUpdatedMs; // Environment.TickCount64: the wall clock can go back (DST, a time sync)

    public MainViewModel ViewModel { get; }

    /// <summary>For the XAML previewer only.</summary>
    public MainWindow() : this(null!) { }

    public MainWindow(MainViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        Title = $"ReTweak {VersionText}" + (viewModel is null ? "" : $" · {viewModel.GpuName}");
        Icon = new WindowIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "ReTweak.ico"));
        // Never larger than the screen's usable area (a laptop at 125 % has less than 900 px of height).
        if (Screens.ScreenFromWindow(this) is { } screen)
        {
            var work = screen.WorkingArea.Size.ToSize(screen.Scaling);
            (Width, Height) = (Math.Min(Width, work.Width), Math.Min(Height, work.Height));
            (MinWidth, MinHeight) = (Math.Min(MinWidth, work.Width), Math.Min(MinHeight, work.Height));
        }
        // Windows 11's Mica, as the WinUI version had; where the OS can't do it, keep the gray background.
        TransparencyLevelHint = [WindowTransparencyLevel.Mica];
        Background = Brushes.Transparent;
        Opened += (_, _) =>
        {
            if (ActualTransparencyLevel != WindowTransparencyLevel.Mica) Background = Palette.Window;
        };
        if (viewModel is null) return;

        ViewModel.HistoryChanged += RedrawCharts;
        ViewModel.FanChanged += DrawFanCurve;
        ViewModel.AlertRaised += Notifications.Show;
        FanChart.SizeChanged += (_, _) => DrawFanCurve();
        PowerChart.SizeChanged += (_, _) => RedrawCharts();
        VoltChart.SizeChanged += (_, _) => RedrawCharts();
        FanHistoryChart.SizeChanged += (_, _) => RedrawCharts();

        if (OperatingSystem.IsWindows())
        {
            _tray = new TrayIcon();
            Notifications.Tray = _tray;
            ViewModel.StatusChanged += UpdateTray;
            ViewModel.DriverReplaced += () =>
            {
                Diag.Warn(DiagCategory.Driver, "the NVIDIA driver was replaced: restarting ReTweak");
                if (Elevation.StartElevatedCopy(TrustedPaths.IsElevated, minimized: !IsVisible)) ExitApp();
            };
            // And with each fan tick (once a second while the card has fans): a change throttled away (two within 2 s) waited
            // for the next status change, which may not come (review).
            ViewModel.FanChanged += UpdateTray;
            UpdateTray();
            _tray.OpenRequested += ShowFromTray;
            _tray.ExitRequested += ExitApp;
            _tray.MenuRequested += ShowTrayMenu;
            Closing += OnClosing;
        }
        if (OperatingSystem.IsLinux())
        {
            // Here, not once a tray is found: without a tray host (or while still asking), X closed the app and stopped
            // monitoring, where OnClosing minimizes it (review, 2026-11-09).
            Closing += OnClosing;
            Opened += async (_, _) => await OfferService();
            _ = AddLinuxTrayAsync();
        }
        Closed += (_, _) =>
        {
            Notifications.Tray = null;
            ViewModel.Dispose();
            _tray?.Dispose();
        };
    }

    /// <summary>"build 285" in the title bar ("+" when modified); Settings → About has the commit.</summary>
    public static string VersionText { get; } = $"build {BuildInfo.Build}{(BuildInfo.Dirty ? "+" : "")}";

    /// <summary>Fallback window when no NVIDIA driver/GPU is available.</summary>
    public static Window ForError(string message) => new()
    {
        Title = "ReTweak", Width = 560, Height = 240,
        Content = new TextBlock { Text = $"ReTweak couldn't start monitoring.\n\n{message}", Margin = new Thickness(24), TextWrapping = TextWrapping.Wrap },
    };

    /// <summary>
    /// Linux, the first time the service is installed but off: offer to turn it on. The window runs as you and only
    /// monitors; the service controls the fans and power as root, from boot. Asked once, whatever the answer.
    /// </summary>
    private async Task OfferService()
    {
        if (ViewModel.Settings.ServicePromptShown || !await Task.Run(LinuxService.InstalledButOff)) return;
        ViewModel.QuickChange(s => s with { ServicePromptShown = true });
        const string later = "You can turn it on later with: sudo systemctl enable --now retweak";
        if (!await Dialogs.Ask(this, "Turn on the ReTweak service?",
                "This window runs as you, so it only monitors. The ReTweak service runs as root from boot and applies your fan " +
                "control, power limit, clock offsets and connector power cut, even with this window closed. It hands the fans " +
                "back to the driver when it stops.\n\nIt follows the settings you make here, and this window shows what it's doing. " +
                $"Turning it on asks for your password. {later}.", "Turn on", "Not now"))
        {
            Diag.Info(DiagCategory.App, "service prompt: not now");
            return;
        }
        string? error = await Task.Run(() => LinuxService.Enable(AppSettings.FilePath));
        Diag.Write(error is null ? DiagLevel.Info : DiagLevel.Warn, DiagCategory.App, error is null ? "service turned on" : "service not turned on", new { error });
        await Dialogs.Message(this, error is null ? "Service on" : "Service not turned on",
            error is null
                ? "The ReTweak service is running and starts at boot. It follows the settings you make here (within 5 seconds), " +
                  "and the fan card shows what it's doing."
                : $"{error}\n\n{later}.");
    }

    private TrayMenu? _trayMenu;

    /// <summary>The tray icon's right-click menu, in the app's style (one at a time).</summary>
    private void ShowTrayMenu(int x, int y)
    {
        _trayMenu?.Close();
        var menu = new TrayMenu(ViewModel, ShowFromTray, ExitApp);
        // Only if it's still the current one: a closing menu's animation ends after the next has opened.
        menu.Closed += (_, _) => { if (_trayMenu == menu) _trayMenu = null; };
        _trayMenu = menu;
        menu.ShowAt(x, y);
    }

    private Avalonia.Controls.TrayIcon? _linuxTray;

    /// <summary>
    /// Linux: a tray icon (Avalonia's, over D-Bus) when the desktop has a tray host: KDE, or GNOME with the AppIndicator
    /// extension. Its menu is the desktop's own: Wayland doesn't let a window place itself by the cursor, which the styled
    /// menu needs. Without a host there's no icon and no hiding to it; a window started hidden (at login) shows instead.
    /// </summary>
    private async Task AddLinuxTrayAsync()
    {
        if (!await LinuxDesktop.HasTrayHostAsync())
        {
            if (!IsVisible) Show();
            return;
        }
        var modes = MainViewModel.FanModeLabels.Select((name, i) =>
        {
            var item = new NativeMenuItem($"Fans: {name}") { ToggleType = MenuItemToggleType.Radio };
            item.Click += (_, _) => ViewModel.FanModeIndex = i;
            return item;
        }).ToArray();
        var cut = new NativeMenuItem(MainViewModel.CutLabel) { ToggleType = MenuItemToggleType.CheckBox };
        cut.Click += (_, _) => ViewModel.SetConnectorPowerCut(!ViewModel.Settings.ConnectorPowerCut);
        var open = new NativeMenuItem("Open ReTweak");
        open.Click += (_, _) => ShowFromTray();
        var exit = new NativeMenuItem("Exit (stop monitoring)");
        exit.Click += (_, _) => ExitApp();
        var menu = new NativeMenu { open, new NativeMenuItemSeparator() };
        if (ViewModel.HasFanControl) foreach (var m in modes) menu.Add(m); // as Windows' menu: no fans, no fan modes
        if (ViewModel.HasConnector) menu.Add(cut);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(exit);
        _linuxTray = new Avalonia.Controls.TrayIcon { Icon = Icon, ToolTipText = ViewModel.TrayText, Menu = menu };
        _linuxTray.Clicked += (_, _) => ShowFromTray();
        // Once a second with the fan status; only what changed is set, so the menu isn't sent to the desktop each time.
        void Refresh()
        {
            for (int i = 0; i < modes.Length; i++)
                if (modes[i].IsChecked != (ViewModel.FanModeIndex == i)) modes[i].IsChecked = ViewModel.FanModeIndex == i;
            if (cut.IsChecked != ViewModel.Settings.ConnectorPowerCut) cut.IsChecked = ViewModel.Settings.ConnectorPowerCut;
            if (_linuxTray.ToolTipText != ViewModel.TrayText) _linuxTray.ToolTipText = ViewModel.TrayText;
            // As Windows' menu, and kept current: set once, they went stale when the service started or stopped (review).
            foreach (var m in modes) if (m.IsEnabled != ViewModel.FanControlsEnabled) m.IsEnabled = ViewModel.FanControlsEnabled;
            if (cut.IsEnabled != ViewModel.CanToggleCut) cut.IsEnabled = ViewModel.CanToggleCut;
        }
        Refresh();
        ViewModel.FanChanged += Refresh;
        Closed += (_, _) => _linuxTray.Dispose();
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    private void OnClosing(object? sender, WindowClosingEventArgs args)
    {
        if (!ViewModel.Settings.HidesOnClose(_exiting, args.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)) return;
        // Closing the window shouldn't stop protecting the connector: hide to the tray instead.
        args.Cancel = true;
        // Linux: only while a tray host is there to bring it back (it can go away after the start: a desktop restart, the
        // extension turned off); without one, minimized instead (review, 2026-11-03).
        if (OperatingSystem.IsLinux())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
            {
                // Our icon too: a host that came up after the start has no icon of ours, and hiding left no way back (review).
                bool tray = _linuxTray is not null && await LinuxDesktop.HasTrayHostAsync();
                if (_exiting) return; // Exit chosen from the tray meanwhile: it's closing, don't hide it or ask
                // No tray, so no Exit item: the first close minimizes, the next one exits. Minimizing every time left no
                // way to stop it (review, 2026-11-09).
                if (!tray && _minimizedForNoTray) { ExitApp(); return; }
                await TellOnce(tray ? "It's in the tray. Choose Exit in the icon's menu to stop."
                                    : "It's minimized (there's no tray to put it in). Close it again to stop.");
                if (_exiting) return;
                if (tray) Hide();
                else { WindowState = WindowState.Minimized; _minimizedForNoTray = true; }
            });
        }
        else
            Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
            {
                await TellOnce("It's in the notification area. Right-click the icon and choose Exit to stop.");
                if (!_exiting) Hide();
            });
        // With notifications off the notice went nowhere and the flag said it was told: asked in the window instead, before
        // it hides (review, 2026-11-11).
        async Task TellOnce(string where)
        {
            if (_toldAboutTray) return;
            _toldAboutTray = true;
            if (Notifications.Enabled) Notifications.ShowInfo("ReTweak is still monitoring", where);
            else await Dialogs.Message(this, "ReTweak is still monitoring", where);
        }
    }

    private void UpdateTray()
    {
        // Severity changes go through immediately; tooltip-only changes at most every 2 s.
        var sev = ViewModel.WorstSeverity;
        string text = ViewModel.TrayText;
        if (sev == _traySeverity && (text == _trayText || Environment.TickCount64 - _trayUpdatedMs < 2000)) return;
        _traySeverity = sev;
        _trayText = text;
        _trayUpdatedMs = Environment.TickCount64;
        _tray?.SetStatus(sev, text);
    }

    private async void License_Click(object? sender, RoutedEventArgs e) =>
        await Dialogs.Document(this, "ReTweak license (PNC-1.2)", Core.License.Text);

    // The release page in the browser (through Explorer, unelevated); UpdateCheck only ever gives one of this repo's.
    private void Update_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.UpdateUrl is { } url) TrustedPaths.OpenLink(new Uri(url));
    }

    private async void History_Click(object? sender, RoutedEventArgs e) => await new HistoryWindow(ViewModel.GameSessions, ViewModel.Playing).ShowDialog(this);

    private async void Settings_Click(object? sender, RoutedEventArgs e)
    {
        var saved = await new SettingsWindow(ViewModel.Settings, ViewModel.LogPath, ViewModel.SaveDiagnostics, ViewModel.PowerLimitInfo, ViewModel.ClockOffsetInfo, ViewModel.ResetLearning)
            .ShowDialog<AppSettings?>(this);
        if (saved is null) return;
        bool pawnIoChanged = saved.UsePawnIo != ViewModel.Settings.UsePawnIo;
        ViewModel.Apply(saved);
        // PawnIO loads only at startup: restart with it on or off (asked for 2026-12-13). On needs administrator; off keeps
        // whatever this copy runs as. Exits only once the new copy started (a declined UAC prompt keeps this one running).
        if (pawnIoChanged && Elevation.StartElevatedCopy(elevated: saved.UsePawnIo || TrustedPaths.IsElevated)) ExitApp();
    }

    /// <summary>Opens pawnio.eu through Explorer, not ShellExecute in this (possibly elevated) process.</summary>
    private void GetPawnIo_Click(object? sender, RoutedEventArgs e)
    {
        if (OperatingSystem.IsWindows()) TrustedPaths.OpenLink(new Uri("https://pawnio.eu/"));
    }

    private void RestartElevated_Click(object? sender, RoutedEventArgs e)
    {
        // Only exit once the UAC prompt was accepted; the elevated copy waits for this one to finish.
        if (Elevation.StartElevatedCopy()) ExitApp();
    }

    private const double FanChartMinC = 20, FanChartMaxC = 110, DragGrabRadius = 14;
    // Plot area inside the canvas: room on the left for the fan-speed axis, below for the temperature axis.
    private const double PlotLeft = 58, PlotTop = 8, PlotRight = 10, PlotBottom = 38;
    private List<FanPoint>? _dragCurve; // working copy while a point is being dragged
    private int _dragIndex = -1;

    private async void FanPreset_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is string name && FanOptions.Presets.TryGetValue(name, out var curve)
            && ViewModel.SetFanCurve(curve, switchToCurve: true) is { } problem)
            await Dialogs.Message(this, "Can't use that preset", problem);
    }

    /// <summary>Size of the plot area (the canvas minus the axes).</summary>
    private (double W, double H) FanChartSize =>
        (FanChart.Bounds.Width - PlotLeft - PlotRight, FanChart.Bounds.Height - PlotTop - PlotBottom);
    private double FanX(double c) => PlotLeft + Math.Clamp((c - FanChartMinC) / (FanChartMaxC - FanChartMinC), 0, 1) * FanChartSize.W;
    private double FanY(double pct) => PlotTop + FanChartSize.H - Math.Clamp(pct / 100, 0, 1) * FanChartSize.H;

    private void FanChart_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var o = ViewModel.FanOptions;
        if (o.Mode != FanMode.Curve) return;
        var pos = e.GetPosition(FanChart);
        int nearest = -1;
        double best = DragGrabRadius;
        for (int i = 0; i < o.Curve.Count; i++)
        {
            double d = Math.Sqrt(Math.Pow(FanX(o.Curve[i].TempC) - pos.X, 2) + Math.Pow(FanY(o.Curve[i].Percent) - pos.Y, 2));
            if (d < best) (best, nearest) = (d, i);
        }
        if (nearest < 0) return;
        _dragCurve = [.. o.Curve];
        _dragIndex = nearest;
        e.Pointer.Capture(FanChart);
        e.Handled = true;
        DrawFanCurve();
    }

    private void FanChart_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragCurve is null) return;
        var pos = e.GetPosition(FanChart);
        var (w, h) = FanChartSize;
        if (w <= 0 || h <= 0) return;
        int i = _dragIndex;
        // Stay between the neighbours so the curve keeps rising: temperatures 1 °C apart, speeds never falling.
        double minC = i > 0 ? _dragCurve[i - 1].TempC + 1 : FanChartMinC;
        double maxC = i < _dragCurve.Count - 1 ? _dragCurve[i + 1].TempC - 1 : FanChartMaxC;
        int minPct = i > 0 ? _dragCurve[i - 1].Percent : 0;
        int maxPct = i < _dragCurve.Count - 1 ? _dragCurve[i + 1].Percent : 100;
        // Neighbours under 2 °C apart (40 / 40.5 / 41 is a valid saved curve) leave no room: the temperature stays put.
        double c = minC <= maxC ? Math.Clamp(Math.Round(FanChartMinC + (pos.X - PlotLeft) / w * (FanChartMaxC - FanChartMinC)), minC, maxC)
                 : _dragCurve[i].TempC;
        int pct = Math.Clamp((int)Math.Round((PlotTop + h - pos.Y) / h * 100), minPct, maxPct);
        _dragCurve[i] = new FanPoint(c, pct);
        e.Handled = true;
        DrawFanCurve();
    }

    private async void FanChart_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragCurve is not { } curve) return;
        _dragCurve = null;
        _dragIndex = -1;
        e.Pointer.Capture(null);
        e.Handled = true;
        if (ViewModel.SetFanCurve(curve, switchToCurve: false) is { } problem)
            await Dialogs.Message(this, "Can't save the curve", problem);
        DrawFanCurve();
    }

    private void FanChart_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_dragCurve is null) return;
        _dragCurve = null; // drag cancelled (window lost focus...): keep the saved curve
        _dragIndex = -1;
        DrawFanCurve();
    }

    // The fan chart is rebuilt only when its size, its state or a drag change; the once-a-second
    // update just moves the "now" dot (rebuilding ~60 elements every second cost ~10% of a core).
    private (double W, double H, FanChartState State)? _fanChartKey;
    private Ellipse? _fanNowDot;
    /// <summary>Curve style: the fans' real speed, while the dot sits on the curve where Auto is heading.</summary>
    private Ellipse? _fanRealRing;

    private static Line Rule(double x1, double y1, double x2, double y2, IBrush stroke, double thickness, params double[] dashes) => new()
    {
        StartPoint = new Point(x1, y1), EndPoint = new Point(x2, y2), Stroke = stroke, StrokeThickness = thickness,
        StrokeDashArray = dashes.Length > 0 ? new AvaloniaList<double>(dashes) : null,
    };

    private static void Place(Control c, double x, double y)
    {
        Canvas.SetLeft(c, x);
        Canvas.SetTop(c, y);
    }

    /// <summary>Draws <see cref="MainViewModel.FanChart"/> as it is: what the lines are and where is worked out in Core, from one status.</summary>
    private void DrawFanCurve()
    {
        if (!IsVisible || !ViewModel.HasFanControl || ViewModel.FanChart is not { } chart) return;
        var canvas = FanChart;
        var (w, h) = FanChartSize;
        if (w <= 0 || h <= 0) return;

        var o = chart.Options;
        var key = (w, h, chart);
        if (_dragCurve is null && _fanChartKey == key && _fanNowDot is not null)
        {
            PlaceNowDot(_fanNowDot);
            return;
        }
        _fanChartKey = _dragCurve is null ? key : null; // while dragging, rebuild on every move
        canvas.Children.Clear();
        _fanNowDot = null;
        _fanRealRing = null;
        var curve = _dragCurve ?? o.Curve;

        double left = PlotLeft, top = PlotTop, right = PlotLeft + w, bottom = PlotTop + h;
        TextBlock Label(string text, double size = 11, IBrush? brush = null)
        {
            var t = new TextBlock { Text = text, FontSize = size, Foreground = brush ?? Palette.Secondary };
            t.Measure(Size.Infinity);
            return t;
        }

        // Fan speed axis (y): gridline and label every 25 %.
        for (int pct = 0; pct <= 100; pct += 25)
        {
            canvas.Children.Add(Rule(left, FanY(pct), right, FanY(pct), Palette.GridLine, pct == 0 ? 1.5 : 0.5));
            var t = Label($"{pct}%");
            Place(t, left - 6 - t.DesiredSize.Width, FanY(pct) - t.DesiredSize.Height / 2);
            canvas.Children.Add(t);
        }
        // Temperature axis (x): gridline every 10 °C, label every 20 °C (every 10 °C when there's room).
        double labelStep = w >= 420 ? 10 : 20;
        for (double c = FanChartMinC; c <= FanChartMaxC; c += 10)
        {
            canvas.Children.Add(Rule(FanX(c), top, FanX(c), bottom, Palette.GridLine, c == FanChartMinC ? 1.5 : 0.5));
            if ((c - FanChartMinC) % labelStep != 0) continue;
            var t = Label($"{c:F0}");
            Place(t, FanX(c) - t.DesiredSize.Width / 2, bottom + 3);
            canvas.Children.Add(t);
        }
        var xTitle = Label(chart.AxisTitle, 12, Palette.Tertiary);
        Place(xTitle, left + (w - xTitle.DesiredSize.Width) / 2, bottom + 18);
        canvas.Children.Add(xTitle);
        var yTitle = Label("Fan speed (%)", 12, Palette.Tertiary);
        yTitle.RenderTransform = new RotateTransform(-90);
        Place(yTitle, 8 - yTitle.DesiredSize.Width / 2, top + h / 2 - yTitle.DesiredSize.Height / 2);
        canvas.Children.Add(yTitle);

        // Only Curve and Fixed plot against that input; Auto's axis is its own, with the ceiling as its red line.
        if (chart.FailsafeC is double fs)
            canvas.Children.Add(Rule(FanX(fs), top, FanX(fs), bottom, Palette.Critical, 1, 4, 4));

        if (chart.ZeroRpmEdgeC is double edge)
        {
            var zone = new Rectangle { Width = Math.Max(0, FanX(edge) - left), Height = h, Fill = Palette.Muted, Opacity = 0.15 };
            Place(zone, left, top);
            canvas.Children.Add(zone);
            var t = Label(chart.ZeroRpmLabel, 12);
            Place(t, left + 4, bottom - 18);
            canvas.Children.Add(t);
        }
        FanChartCaption.Text = chart.Caption;
        FanChartCaption.IsVisible = chart.Caption.Length > 0;

        if (o.Mode == FanMode.Smart)
        {
            if (chart.CeilingC is { } ceilAt)
                canvas.Children.Add(Rule(FanX(ceilAt.Value), top, FanX(ceilAt.Value), bottom, Palette.Critical, 1.5, 4, 4));
            if (chart.LearnedCurve is { } learned)
            {
                // Curve style: the activity's learned curve (not draggable: it moves itself), flat outside its points.
                var temps = learned.TempsC; // its own points' temperatures, as the controller holds them
                var line = new List<Point> { new(FanX(FanChartMinC), FanY(learned.Percents[0])) };
                line.AddRange(temps.Select((c, i) => new Point(FanX(c), FanY(learned.Percents[i]))));
                line.Add(new Point(FanX(FanChartMaxC), FanY(learned.Percents[^1])));
                canvas.Children.Add(new Polyline { Points = line, Stroke = Palette.Info, StrokeThickness = 2, StrokeJoin = PenLineJoin.Round });
                for (int i = 0; i < temps.Count; i++) canvas.Children.Add(Dot(FanX(temps[i]), FanY(learned.Percents[i]), 6, Palette.Info));
                if (chart.TargetC is { } la) canvas.Children.Add(Rule(FanX(la.Value), top, FanX(la.Value), bottom, Palette.Info, 1, 4, 3));
                // The dot on the curve where Auto is heading; a ring where the fans are while the hold and ramps catch up.
                _fanNowDot = Dot(0, 0, 10, Palette.Muted);
                canvas.Children.Add(_fanNowDot);
                // Over the dot and a little wider, so a gap of a few % still shows (under it, 1 % was a 2 px sliver).
                _fanRealRing = new Ellipse { Width = 16, Height = 16, Stroke = Palette.Muted, StrokeThickness = 2 };
                canvas.Children.Add(_fanRealRing);
                PlaceNowDot(_fanNowDot);
                Glide(_fanNowDot);
                Glide(_fanRealRing);
                return;
            }
            if (chart.TargetC is { } target)
            {
                double at = target.Value;
                var band = new Rectangle
                {
                    Width = Math.Max(1, FanX(at + chart.DeadbandC) - FanX(at - chart.DeadbandC)), Height = h,
                    Fill = Palette.Info, Opacity = 0.12,
                };
                Place(band, FanX(at - chart.DeadbandC), top);
                canvas.Children.Add(band);
                canvas.Children.Add(Rule(FanX(at), top, FanX(at), bottom, Palette.Info, 2, 4, 3));
            }
        }
        else if (o.Mode != FanMode.Driver)
        {
            var preview = o with { Curve = curve };
            var points = new List<Point>();
            for (double c = FanChartMinC; c <= FanChartMaxC; c += 0.5)
                points.Add(new Point(FanX(c), FanY(FanChartState.PreviewPercent(preview, chart.FailsafeC, c))));
            canvas.Children.Add(new Polyline { Points = points, Stroke = Palette.Info, StrokeThickness = 2, StrokeJoin = PenLineJoin.Round });
        }

        if (o.Mode == FanMode.Curve)
            for (int i = 0; i < curve.Count; i++)
            {
                bool dragging = i == _dragIndex;
                canvas.Children.Add(Dot(FanX(curve[i].TempC), FanY(curve[i].Percent), dragging ? 12 : 9, Palette.Info));
                if (dragging)
                {
                    var tag = Label($"{curve[i].TempC:F0} °C · {curve[i].Percent}%", 12);
                    Place(tag, Math.Clamp(FanX(curve[i].TempC) + 8, left, Math.Max(left, right - 90)), Math.Clamp(FanY(curve[i].Percent) - 22, top, bottom));
                    canvas.Children.Add(tag);
                }
            }

        _fanNowDot = Dot(0, 0, 10, Palette.Muted);
        canvas.Children.Add(_fanNowDot);
        PlaceNowDot(_fanNowDot);
        Glide(_fanNowDot); // after the first placement, so a rebuilt chart doesn't fly the dot in from the corner
    }

    /// <summary>Moves the live dot to the current temperature and fan speed (<see cref="MainViewModel.FanNow"/>).</summary>
    private void PlaceNowDot(Ellipse dot)
    {
        var now = ViewModel.FanNow;
        if (now.TempC is not double c) { dot.IsVisible = false; if (_fanRealRing is { } r0) r0.IsVisible = false; return; }
        dot.IsVisible = true;
        dot.Fill = now.Active ? Palette.Ok : Palette.Muted;
        Place(dot, FanX(c) - dot.Width / 2, FanY(now.DotPercent) - dot.Height / 2);
        if (_fanRealRing is { } ring)
        {
            ring.IsVisible = Math.Abs(now.Percent - now.DotPercent) >= 1;
            Place(ring, FanX(c) - ring.Width / 2, FanY(now.Percent) - ring.Height / 2);
        }
    }

    /// <summary>
    /// Every later move of <paramref name="e"/> glides instead of jumping, on Hyprland's default curve
    /// (bezier 0.05, 0.9, 0.1, 1.05: quick start, a touch of overshoot). Shorter than the 1 s update.
    /// </summary>
    private static void Glide(Control e)
    {
        var easing = new SplineEasing(0.05, 0.9, 0.1, 1.05);
        var duration = TimeSpan.FromMilliseconds(600);
        e.Transitions =
        [
            new DoubleTransition { Property = Canvas.LeftProperty, Duration = duration, Easing = easing },
            new DoubleTransition { Property = Canvas.TopProperty, Duration = duration, Easing = easing },
        ];
    }

    private static Ellipse Dot(double x, double y, double size, IBrush fill)
    {
        var e = new Ellipse { Width = size, Height = size, Fill = fill };
        Place(e, x - size / 2, y - size / 2);
        return e;
    }

    private void RedrawCharts()
    {
        if (!IsVisible) return; // nothing to draw while hidden in the tray
        var o = ViewModel.AlertOptions;
        double peak = ViewModel.PowerHistory.Count > 0 ? ViewModel.PowerHistory.Max(p => p.V) : 0;
        Draw(PowerChart, [(ViewModel.PowerHistory, Palette.Info)], 0, Math.Max(50, peak * 1.2), [], MainViewModel.HistorySeconds);
        // Never an empty or upside-down scale: a critical-low threshold at 12.4 V or more made min reach max (divide by zero).
        Draw(VoltChart, [(ViewModel.VoltHistory, Palette.Info)], o.CriticalLowVolts - 0.2, Math.Max(12.4, o.WarnLowVolts + 0.2),
             [o.WarnLowVolts, o.CriticalLowVolts], MainViewModel.HistorySeconds);
        // °C and % share one scale from 0: 100 fits the fans and a normal card, and a hotter peak raises it (clamped, the
        // very peak the chart is for drew flat along the top, review 2026-11-20).
        double hottest = ViewModel.HotspotHistory.Concat(ViewModel.CoreHistory).Select(p => p.V).DefaultIfEmpty(0).Max();
        Draw(FanHistoryChart, [(ViewModel.HotspotHistory, Palette.Warn), (ViewModel.CoreHistory, Palette.Ok), (ViewModel.FanHistory, Palette.Info)],
             0, Math.Max(100, hottest * 1.1), [], MainViewModel.FanHistorySeconds, gapSeconds: 2.5 * MainViewModel.FanHistoryStepSeconds);
    }

    /// <summary>Elements of a history chart, created once per canvas and then only moved.</summary>
    private sealed record HistoryChart(Line[] Thresholds, Avalonia.Controls.Shapes.Path[] Lines);
    private readonly Dictionary<Canvas, HistoryChart> _historyCharts = [];

    private void Draw(Canvas canvas, IReadOnlyList<(IReadOnlyList<(double T, double V)> Data, IBrush Brush)> series, double min, double max,
                      double[] thresholds, double spanSeconds, double gapSeconds = double.PositiveInfinity)
    {
        double w = canvas.Bounds.Width, h = canvas.Bounds.Height;
        if (w <= 0 || h <= 0) return;

        if (!_historyCharts.TryGetValue(canvas, out var chart) || chart.Thresholds.Length != thresholds.Length)
        {
            canvas.Children.Clear();
            var lines = thresholds.Select((_, i) => Rule(0, 0, 0, 0, i == 0 ? Palette.Warn : Palette.Critical, 1, 4, 4)).ToArray();
            var polys = series.Select(x => new Avalonia.Controls.Shapes.Path { Stroke = x.Brush, StrokeThickness = 2, StrokeJoin = PenLineJoin.Round }).ToArray();
            foreach (var l in lines) canvas.Children.Add(l);
            foreach (var p in polys) canvas.Children.Add(p);
            _historyCharts[canvas] = chart = new HistoryChart(lines, polys);
        }

        double Y(double v) => h - Math.Clamp((v - min) / (max - min), 0, 1) * h;

        for (int i = 0; i < thresholds.Length; i++)
        {
            chart.Thresholds[i].StartPoint = new Point(0, Y(thresholds[i]));
            chart.Thresholds[i].EndPoint = new Point(w, Y(thresholds[i]));
        }

        // Now on the right edge, the same for every line: a sensor that stopped kept its last trace pinned there (review).
        double now = Environment.TickCount64 / 1000.0;
        for (int s = 0; s < series.Count; s++)
        {
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                double? last = null;
                bool open = false;
                foreach (var (t, v) in series[s].Data)
                {
                    if (now - t > spanSeconds) continue;
                    var at = new Point(w - (now - t) / spanSeconds * w, Y(v));
                    // A gap in the readings (a sensor out, sleep) breaks the line instead of drawing across it.
                    if (last is not double lt || t - lt > gapSeconds) { if (open) g.EndFigure(false); g.BeginFigure(at, false); open = true; }
                    else g.LineTo(at);
                    last = t;
                }
                if (open) g.EndFigure(false);
            }
            chart.Lines[s].Data = geometry; // one property change instead of a new element
        }
    }
}
