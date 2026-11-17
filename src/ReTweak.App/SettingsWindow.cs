using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ReTweak.Core;

namespace ReTweak.App;

/// <summary>Settings window. ShowDialog returns the saved settings, or null if cancelled.</summary>
internal sealed class SettingsWindow : Window
{
    /// <param name="saveDiagnostics">Writes the diagnostics zip and returns its path.</param>
    /// <param name="resetLearning">Forgets what Auto learned about this card; returns the error, or null.</param>
    public SettingsWindow(AppSettings current, string? activeLogPath, Func<string> saveDiagnostics, string? powerLimitInfo, string? clockOffsetInfo,
                          Func<string?> resetLearning)
    {
        Title = "ReTweak settings";
        Width = 640;
        Height = 760;
        Icon = new WindowIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "ReTweak.ico"));
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        bool windows = OperatingSystem.IsWindows();
        var o = current.Alerts;
        // Avalonia's inputs have no Header: each control's caption, added when it's laid out (see Field).
        var headers = new Dictionary<Control, string>();
        // The caption is its name for screen readers too: shown as a separate TextBlock, ~60 controls had none (review).
        T H<T>(T control, string header) where T : Control
        {
            headers[control] = header;
            Avalonia.Automation.AutomationProperties.SetName(control, header);
            return control;
        }

        var startState = Autostart.State;
        var autostart = new ToggleSwitch
        {
            Content = windows ? "Start with Windows as administrator (in the tray, no window)" : "Open ReTweak when you log in (in the tray, if your desktop has one)",
            IsChecked = startState != AutostartState.Off,
        };
        var autostartNote = Caption(startState switch
        {
            AutostartState.Stale => "Registered for a ReTweak in another folder. Save to point it at this one" +
                                    (TrustedPaths.IsElevated || !windows ? "." : "; Windows asks for permission once."),
            _ when !windows => "An entry in ~/.config/autostart. The fans and power are the service's job; this is the window and its tray.",
            _ => "Uses a Task Scheduler logon task with highest privileges, so ReTweak starts elevated without a prompt" +
                 (TrustedPaths.IsElevated ? "." : ". Turning it on or off asks for administrator permission once."),
        });
        var tray = new ToggleSwitch { Content = "Keep monitoring in the tray when the window is closed" + (windows ? "" : " (KDE, or GNOME with the AppIndicator extension)"),
                                      IsChecked = current.CloseToTray };
        var toasts = new ToggleSwitch { Content = $"{(windows ? "Windows" : "Desktop")} notifications for warnings and critical alerts", IsChecked = current.Toasts };
        var log = new ToggleSwitch { Content = "Log connector readings to CSV", IsChecked = current.LogConnector };
        var logFolder = H(new TextBox { Text = current.LogFolder }, "Log folder");
        // Diagnostic log
        var diagLevel = H(new ComboBox
        {
            MinWidth = 300,
            ItemsSource = new[]
            {
                "Off",
                "Events: startup, settings, alerts, errors, fan mode changes",
                "Detailed: + every sensor reading, fan decision, driver-call timing",
                "Everything: + raw 10 Hz hotspot reads (large files)",
            },
            SelectedIndex = DiagIndex(current.DiagnosticsLevel),
            IsEnabled = !Diagnostics.ForcedByArg,
        }, "Diagnostic log");
        var diagNote = Caption((Diagnostics.Problem is { } problem ? problem + " " : "") +
                               (Diagnostics.ForcedByArg ? "Started with --debug: logging everything for this run. " : "") +
                               (Diag.CurrentFile is { } f0 ? $"Writing {f0}" : $"Files go to {Diagnostics.Folder} (10 MB each, the newest 100 MB kept)."));
        var saveDiag = new Button { Content = "Save diagnostics to Desktop" };
        var openDiag = new HyperlinkButton { Content = "Open log folder", IsVisible = windows };
        saveDiag.Click += async (_, _) =>
        {
            saveDiag.IsEnabled = false;
            diagNote.Text = "Saving diagnostics...";
            try
            {
                // Off the UI thread: fan control and the power guard tick on it, and the zip can hold 100 MB of logs.
                string zip = await Task.Run(saveDiagnostics);
                if (windows) Diagnostics.Reveal(zip);
                else diagNote.Text = $"Saved {zip}";
            }
            catch (Exception ex) { diagNote.Text = $"Couldn't save diagnostics: {ex.Message}"; }
            finally { saveDiag.IsEnabled = true; }
        };
        openDiag.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(Diagnostics.Folder);
                if (windows) TrustedPaths.OpenInExplorer(Diagnostics.Folder); // full path to explorer.exe, no ShellExecute
            }
            catch (Exception ex) { diagNote.Text = $"Couldn't open the folder: {ex.Message}"; }
        };
        var diagButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { saveDiag, openDiag } };

        // Security check (Windows): runs off the UI thread (signature checks, registry, ACLs), results shown inline.
        var securityResults = new StackPanel { Spacing = 6 };
        var runSecurity = new Button { Content = "Run security check" };
        runSecurity.Click += async (_, _) =>
        {
            runSecurity.IsEnabled = false;
            securityResults.Children.Clear();
            securityResults.Children.Add(new ProgressBar { IsIndeterminate = true, Width = 120, HorizontalAlignment = HorizontalAlignment.Left });
            IReadOnlyList<SecurityFinding> findings;
            try { findings = await Task.Run(() => DiagnosticsBundle.SecurityFindings(current) ?? []); }
            catch (Exception ex)
            {
                securityResults.Children.Clear();
                securityResults.Children.Add(Caption($"The security check couldn't run: {ex.Message}"));
                runSecurity.IsEnabled = true;
                return;
            }
            securityResults.Children.Clear();
            int warn = findings.Count(x => x.Status == CheckStatus.Warn), fail = findings.Count(x => x.Status == CheckStatus.Fail);
            securityResults.Children.Add(InfoBox(fail > 0 ? Palette.Critical : warn > 0 ? Palette.Warn : Palette.Ok,
                fail > 0 ? $"{fail} problem(s) found" : warn > 0 ? $"{warn} thing(s) to look at" : "All clear",
                $"{findings.Count(x => x.Status == CheckStatus.Pass)} passed, {findings.Count(x => x.Status == CheckStatus.Info)} for information.").Box);
            foreach (var x in findings.OrderByDescending(x => x.Status))
            {
                var item = new StackPanel { Spacing = 2 };
                item.Children.Add(new TextBlock
                {
                    Text = $"{(x.Status switch { CheckStatus.Fail => "✖", CheckStatus.Warn => "⚠", CheckStatus.Info => "ℹ", _ => "✔" })}  {x.Area} · {x.Title}",
                    FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap,
                    Foreground = x.Status switch { CheckStatus.Fail => Palette.Critical, CheckStatus.Warn => Palette.Warn, CheckStatus.Pass => Palette.Ok, _ => Palette.Muted },
                });
                if (x.Detail.Length > 0) item.Children.Add(Caption(x.Detail));
                if (x.Advice.Length > 0) item.Children.Add(Caption("→ " + x.Advice));
                securityResults.Children.Add(item);
            }
            runSecurity.IsEnabled = true;
        };

        var logNote = Caption(activeLogPath is null ? "Not logging right now." : $"Logging to {activeLogPath}");

        NumericUpDown Num(string header, double value, double step = 0.1) =>
            H(new NumericUpDown { Value = (decimal)value, Increment = (decimal)step, MinWidth = 150 }, header);
        static double V(NumericUpDown n) => n.Value is decimal d ? (double)d : double.NaN;
        static bool On(ToggleSwitch t) => t.IsChecked == true;

        var pinWarn = Num("Pin current warning (A)", o.PinWarnAmps);
        var pinCrit = Num("Pin current critical (A)", o.PinCriticalAmps);
        var lowWarn = Num("Low voltage warning (V)", o.WarnLowVolts, 0.01);
        var lowCrit = Num("Low voltage critical (V)", o.CriticalLowVolts, 0.01);
        var highWarn = Num("High voltage warning (V)", o.WarnHighVolts, 0.01);
        var spreadWarn = Num("Pin voltage spread warning (mV)", o.WarnSpreadVolts * 1000, 5);
        var spreadCrit = Num("Pin voltage spread critical (mV)", o.CriticalSpreadVolts * 1000, 5);
        var imbWarn = Num("Current imbalance warning (×)", o.WarnImbalance, 0.01);
        var imbCrit = Num("Current imbalance critical (×)", o.CriticalImbalance, 0.01);
        var coreWarn = Num("GPU core temperature warning (°C)", o.WarnCoreTempC, 1);
        var coreCrit = Num("GPU core temperature critical (°C)", o.CriticalCoreTempC, 1);
        var memWarn = Num("Memory temperature warning (°C)", o.WarnMemoryTempC, 1);
        var memCrit = Num("Memory temperature critical (°C)", o.CriticalMemoryTempC, 1);
        var hotWarn = Num("Hotspot temperature warning (°C)", o.WarnHotspotTempC, 1);
        var hotCrit = Num("Hotspot temperature critical (°C)", o.CriticalHotspotTempC, 1);
        var dieWarn = Num("Die spread warning (°C above the coolest sensor)", o.WarnDieSpreadC, 1);
        var dieCrit = Num("Die spread critical (°C)", o.CriticalDieSpreadC, 1);

        Control Field(Control c) => headers.TryGetValue(c, out var h)
            ? new StackPanel { Spacing = 4, Children = { new TextBlock { Text = h, FontSize = 12 }, c } }
            : c;
        Grid Pairs(params (Control, Control?)[] rows)
        {
            var g = new Grid { ColumnSpacing = 12, RowSpacing = 8, ColumnDefinitions = new ColumnDefinitions("*,*") };
            for (int r = 0; r < rows.Length; r++)
            {
                g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var a = Field(rows[r].Item1);
                Grid.SetRow(a, r);
                g.Children.Add(a);
                if (rows[r].Item2 is { } b0)
                {
                    var b = Field(b0);
                    Grid.SetRow(b, r);
                    Grid.SetColumn(b, 1);
                    g.Children.Add(b);
                }
            }
            return g;
        }

        var grid = Pairs((pinWarn, pinCrit), (lowWarn, lowCrit), (highWarn, null), (spreadWarn, spreadCrit), (imbWarn, imbCrit),
                         (coreWarn, coreCrit), (memWarn, memCrit), (hotWarn, hotCrit), (dieWarn, dieCrit));

        var reset = new HyperlinkButton { Content = "Reset thresholds to defaults" };
        reset.Click += (_, _) =>
        {
            var d = new AlertOptions();
            pinWarn.Value = (decimal)d.PinWarnAmps; pinCrit.Value = (decimal)d.PinCriticalAmps;
            lowWarn.Value = (decimal)d.WarnLowVolts; lowCrit.Value = (decimal)d.CriticalLowVolts; highWarn.Value = (decimal)d.WarnHighVolts;
            spreadWarn.Value = (decimal)(d.WarnSpreadVolts * 1000); spreadCrit.Value = (decimal)(d.CriticalSpreadVolts * 1000);
            imbWarn.Value = (decimal)d.WarnImbalance; imbCrit.Value = (decimal)d.CriticalImbalance;
            coreWarn.Value = (decimal)d.WarnCoreTempC; coreCrit.Value = (decimal)d.CriticalCoreTempC;
            memWarn.Value = (decimal)d.WarnMemoryTempC; memCrit.Value = (decimal)d.CriticalMemoryTempC;
            hotWarn.Value = (decimal)d.WarnHotspotTempC; hotCrit.Value = (decimal)d.CriticalHotspotTempC;
            dieWarn.Value = (decimal)d.WarnDieSpreadC; dieCrit.Value = (decimal)d.CriticalDieSpreadC;
        };

        // Fan control
        var f = current.Fans;
        var fanMode = H(new ComboBox
        {
            MinWidth = 220, SelectedIndex = Math.Max(0, Array.IndexOf(MainViewModel.FanModeOrder, f.Mode)),
            ItemsSource = new[] { "Auto (ReTweak holds a target)", "Driver (card's curve + safety net)", "Fixed speed", "Curve" },
        }, "Fan mode");
        var smartHot = Num("Auto: target (°C, on Auto's input)", f.SmartTargetHotspotC, 1);
        var smartCore = Num("Auto: without a hotspot, hold the core at (°C)", f.SmartTargetCoreC, 1);
        var smartStyle = H(new ComboBox
        {
            MinWidth = 220, SelectedIndex = (int)f.SmartStyle,
            ItemsSource = new[] { "Curve (learns a fan curve)", "Target (holds a temperature)" },
        }, "Auto style");
        ToolTip.SetTip(smartStyle, "Curve: each activity has a fan curve that learns how much fan this card needs, so steady load " +
                                   "gives steady fans. Target: Auto holds each activity's target temperature, as before 2026-11.");
        var smartInput = H(new ComboBox
        {
            MinWidth = 220, SelectedIndex = (int)f.SmartInput,
            ItemsSource = new[] { "Hotspot (fastest)", "Average of core and hotspot (steadier)" },
        }, "Auto: hold the target on");
        ToolTip.SetTip(smartInput, "The average moves less with every load change. It runs below the hotspot (about 2 °C at idle, " +
                                   "about 5 °C in games on an RTX 5080), so pick targets for it. Failsafes, the ceiling and the memory " +
                                   "and VRM limits always watch each sensor on its own.");
        var smartPriority = H(new ComboBox
        {
            MinWidth = 220, SelectedIndex = (int)f.SmartPriority,
            ItemsSource = new[] { "Quiet (slow, rare changes)", "Balanced", "Tight (holds within ~1 °C)" },
        }, "Auto: favour");
        var smartIdle = new ToggleSwitch { Content = "Auto: 0 RPM at light load (idle, desktop, video, a light listed game)", IsChecked = f.SmartIdleStop };
        var learnedModel = new ToggleSwitch { Content = "Auto: learn a thermal model of this card (experimental)", IsChecked = f.SmartLearnedModel };
        var resetLearned = new Button { Content = "Reset what Auto learned…" };
        ToolTip.SetTip(resetLearned, "Forgets the airflow table, the thermal model and its correction, here and in their saved files. " +
                                     "Use it after a new cooler, a repaste or a new case. They learn again as Auto runs (the model in about 3 minutes).");
        resetLearned.Click += async (_, _) =>
        {
            if (!await Ask(this, "Reset what Auto learned?",
                    "Auto forgets how much airflow this card needs at each power level, its thermal model and the model's correction. " +
                    "Until it relearns, the fans start from the built-in estimate and the temperature correction, so they may run a " +
                    "little louder or move more for a while. The model is used again after about 3 minutes of Auto.", "Reset", "Cancel")) return;
            await Message(this, "Reset what Auto learned", resetLearning() is { } why ? $"Not reset: {why}." : "Done: Auto is learning this card from scratch.");
        };
        ToolTip.SetTip(learnedModel, "Auto learns how fast power heats this card and how much the fans cool it, and uses that to " +
                                     "correct its starting fan speed for any target. Takes about 3 minutes of use to start, and is kept between sessions.");
        var powerLimit = Num($"Power limit (% of the card's default, {AppSettings.PowerLimitMinPercent}-{AppSettings.PowerLimitMaxPercent})", current.PowerLimitPercent, 5);
        powerLimit.IsEnabled = powerLimitInfo is not null;
        ToolTip.SetTip(powerLimit, "Less power means less heat for the fans to move, for a few % of performance (often less with DLSS). " +
                                   "100 % is the card's default. The driver resets it at reboot; ReTweak sets it again when it starts.");
        var connectorCut = new ToggleSwitch { Content = "Cut power on a critical connector alert", IsChecked = current.ConnectorPowerCut,
                                              IsEnabled = powerLimitInfo is not null }; // the cut is a power limit, like the field above
        ToolTip.SetTip(connectorCut, "A pin over its current, current imbalance, pin voltages diverging or a pin's voltage too low: the power limit " +
                                     "drops to the driver's minimum until the pins have been normal for 60 s, then your limit comes back. " +
                                     "Like MSI's GPU Safeguard+, from the card's own pin readings (ASUS Power Detector+).");
        var coreOffset = Num($"Core clock offset (MHz, {AppSettings.CoreOffsetMinMhz} to 0; up to +{AppSettings.CoreOffsetMaxMhz} with the undervolt)", current.CoreClockOffsetMhz, 15);
        var memoryOffset = Num($"Memory clock offset (MHz, {AppSettings.MemoryOffsetMinMhz} to 0)", current.MemoryClockOffsetMhz, 50);
        coreOffset.IsEnabled = memoryOffset.IsEnabled = clockOffsetInfo is not null;
        // Off until you turn it on yourself; the cap's value does nothing until then.
        var undervolt = new ToggleSwitch { Content = "Undervolt: cap the core clock (experimental)", IsChecked = current.UndervoltEnabled, IsEnabled = clockOffsetInfo is not null };
        var boostCap = new ToggleSwitch { Content = "Never above the card's rated boost clock", IsChecked = current.CapAtRatedBoost,
                                          IsEnabled = clockOffsetInfo is not null };
        ToolTip.SetTip(boostCap, "GPU Boost runs the core past its rated boost when there's power and temperature headroom. This holds it " +
                                 "at or under the rated boost the driver reports (with the undervolt on, the lower cap holds). " +
                                 "Not on Linux: the driver doesn't report the rated boost there.");
        var clockCap = Num($"Core clock cap (MHz, {AppSettings.CoreClockCapMinMhz} to {AppSettings.CoreClockCapMaxMhz}; never above the card's own top clock)", current.CoreClockCapMhz, 15);
        clockCap.IsEnabled = current.UndervoltEnabled && undervolt.IsEnabled;
        undervolt.IsCheckedChanged += (_, _) => clockCap.IsEnabled = On(undervolt);
        var smartIdleBelow = Num("Auto: 0 RPM below (°C, on Auto's input)", f.SmartIdleStopBelowC, 1);
        ToolTip.SetTip(smartIdleBelow, "Without a hotspot reading Auto's input is the core, and it stops 8 °C lower on it.");
        var smartIdleGap = Num("Auto: fans back on this far above it (°C)", f.SmartIdleStopGapC, 1);
        var ceiling = Num("Auto: keep the hotspot under (°C, 0 = no ceiling)", f.CeilingC, 1);
        // The curve's last point, never learned (asked for 2026-11-12): the 10 points spread evenly from 45 °C to it.
        var curveTopC = Num("Auto curve: top point (°C, on Auto's input)", f.SmartCurveTopC, 1);
        var curveTopPct = Num("Auto curve: fan at the top point (%)", f.SmartCurveTopPercent, 1);
        ToolTip.SetTip(curveTopPct, "The learned curve never goes above this. The limits (memory, VRM, the ceiling) can still push the fans higher, and the failsafes go to 100 %.");
        var adapt = new ToggleSwitch { Content = "Auto: adapt to what you're doing (idle, video, gaming, rendering)", IsChecked = f.AdaptToActivity };
        var foreground = new ToggleSwitch
        {
            Content = windows ? "Auto: look at the foreground app (fullscreen, program name; stays on this PC)"
                              : "Auto: look for a running Steam game (program path; stays on this PC)",
            IsChecked = f.UseForegroundApp,
        };
        // One per line. A listed program, or anything run from a game folder or a Steam library, counts as Gaming when in front.
        static string Lines(IEnumerable<string> items) => string.Join(Environment.NewLine, items);
        static string[] FromLines(string? text) => (text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var games = H(new TextBox { Text = Lines(f.Games), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64 },
                      "Auto: games (program names, one per line; Steam games count without being listed)");
        var gameFolders = H(new TextBox { Text = Lines(f.GameFolders), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 48 },
                            "Auto: game folders (anything run from these counts as a game, one per line)");
        var addGameFolder = new Button { Content = "Add folder…" };
        AutomationProperties.SetName(addGameFolder, "Add a game folder");
        addGameFolder.Click += async (_, _) =>
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose a folder your games run from" });
            if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } folder) return;
            var folders = FromLines(gameFolders.Text).ToList();
            if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) folders.Add(folder);
            gameFolders.Text = Lines(folders);
        };
        var kinds = new[] { ActivityKind.Idle, ActivityKind.Desktop, ActivityKind.Video, ActivityKind.Gaming, ActivityKind.Compute };
        var styles = new[] { "Quiet", "Balanced", "Tight" };
        var actTargets = new Dictionary<ActivityKind, NumericUpDown>();
        var actStyles = new Dictionary<ActivityKind, ComboBox>();
        var actPower = new Dictionary<ActivityKind, NumericUpDown>();
        var actCap = new Dictionary<ActivityKind, NumericUpDown>();
        void FillActivities(IReadOnlyDictionary<ActivityKind, ActivityProfile> profiles)
        {
            foreach (var k in kinds)
            {
                var prof = profiles.TryGetValue(k, out var v) ? v : FanOptions.DefaultActivities[k];
                actTargets[k].Value = (decimal)prof.TargetHotspotC;
                actStyles[k].SelectedIndex = (int)prof.Priority;
                actPower[k].Value = prof.PowerLimitPercent;
                actCap[k].Value = prof.CoreClockCapMhz;
            }
        }
        foreach (var k in kinds)
        {
            actTargets[k] = Num($"{k}: target (°C, on Auto's input)", 0, 1);
            ToolTip.SetTip(actTargets[k], "Without a hotspot reading Auto's input is the core: Target style holds it 8 °C lower.");
            actStyles[k] = H(new ComboBox { ItemsSource = styles, MinWidth = 150 }, $"{k}: style");
            // Empty: your own power limit. Only Auto knows the activity, so only Auto applies these.
            // No Minimum: a cleared box could be clipped to it, and empty (yours) unreachable. The range is checked on save.
            actPower[k] = H(new NumericUpDown { Increment = 5, MinWidth = 150 }, $"{k}: power limit (%, empty or 0 = yours)");
            // Like the power limit; only with the undervolt on (never above the rated boost while that cap is on).
            actCap[k] = H(new NumericUpDown { Increment = 15, MinWidth = 150 }, $"{k}: undervolt cap (MHz, empty or 0 = yours)");
        }
        FillActivities(f.Activities);
        var activityGrid = Pairs(kinds.Chunk(2).Select(c => ((Control)actTargets[c[0]], c.Length > 1 ? (Control?)actTargets[c[1]] : null)).ToArray());
        var activityStyles = Pairs(kinds.Chunk(2).Select(c => ((Control)actStyles[c[0]], c.Length > 1 ? (Control?)actStyles[c[1]] : null)).ToArray());
        var activityPower = Pairs(kinds.Chunk(2).Select(c => ((Control)actPower[c[0]], c.Length > 1 ? (Control?)actPower[c[1]] : null)).ToArray());
        var activityCap = Pairs(kinds.Chunk(2).Select(c => ((Control)actCap[c[0]], c.Length > 1 ? (Control?)actCap[c[1]] : null)).ToArray());
        var fanSource = H(new ComboBox
        {
            MinWidth = 220, SelectedIndex = (int)f.Source,
            ItemsSource = new[] { "Core temperature", "Hotspot (needs PawnIO; else core)", "Memory temperature", "Hottest of the three" },
        }, "Curve follows");
        var fanFixed = Num("Fixed fan speed (%)", f.FixedPercent, 1);
        var fanHyst = Num("Curve hysteresis (°C)", f.HysteresisC, 0.5);
        var rampUp = Num("Speed up at most (%/s, 0 = instant)", f.RampUpPerSecond, 1);
        var rampDown = Num("Slow down at most (%/s, 0 = instant)", f.RampDownPerSecond, 1);
        var smoothing = Num("Average temperature over (s)", f.SmoothingSeconds, 0.5);
        var zeroRpm = new ToggleSwitch { Content = "Curve: let the driver stop the fans (0 RPM) when cool", IsChecked = f.ZeroRpm };
        var zeroBelow = Num("Zero RPM below (°C)", f.ZeroRpmBelowC, 1);
        var failCore = Num("Full speed at core (°C)", f.FailsafeTempC, 1);
        var failHot = Num("Full speed at hotspot (°C)", f.FailsafeHotspotC, 1);
        var failMem = Num("Full speed at memory (°C)", f.FailsafeMemoryC, 1);
        var assist = new ToggleSwitch { Content = "Auto: step in when the driver's curve isn't enough", IsChecked = f.AutoAssist };
        var assistHot = Num("Step in at hotspot (°C)", f.AssistHotspotC, 1);
        var assistMem = Num("Step in at memory (°C)", f.AssistMemoryC, 1);
        var assistGap = Num("Step in at hotspot above core (°C)", f.AssistGapC, 1);
        var assistBoost = Num("Boost over the driver's speed (%)", f.AssistBoostPercent, 1);
        var assistHold = Num("Hand back after cool for (s)", f.AssistHoldSeconds, 1);
        var assistMargin = Num("Cool means below by (°C)", f.AssistReleaseMarginC, 1);

        const int CurvePoints = 5;
        var curveTemps = new NumericUpDown[CurvePoints];
        var curvePcts = new NumericUpDown[CurvePoints];
        for (int i = 0; i < CurvePoints; i++)
        {
            curveTemps[i] = Num($"Point {i + 1} · °C", 0, 1);
            curvePcts[i] = Num($"Point {i + 1} · fan %", 0, 1);
        }
        var curveGrid = Pairs(Enumerable.Range(0, CurvePoints).Select(i => ((Control)curveTemps[i], (Control?)curvePcts[i])).ToArray());
        // The editor has 5 points; a saved curve with another count (settings.json takes 2 or more) is shown as best it
        // fits and kept as it is on Save unless the curve is changed, rather than replaced with the default (review).
        // Points past the 5th ride along after the boxes, so editing one box doesn't drop them.
        bool curveEdited = false;
        IReadOnlyList<FanPoint> curveExtra = [];
        void FillCurve(IReadOnlyList<FanPoint> pts)
        {
            for (int i = 0; i < CurvePoints; i++)
            {
                var p = pts[Math.Min(i, pts.Count - 1)]; // shorter saved curves: repeat the last point (rejected on save)
                curveTemps[i].Value = (decimal)p.TempC;
                curvePcts[i].Value = p.Percent;
            }
            curveExtra = pts.Skip(CurvePoints).ToList();
            curveEdited = true; // a preset, reset or import counts even when it lands on the same values (no ValueChanged)
        }
        FillCurve(f.Curve);
        curveEdited = false;
        foreach (var box in curveTemps.Concat(curvePcts)) box.ValueChanged += (_, _) => curveEdited = true;

        var presetRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        presetRow.Children.Add(new TextBlock { Text = "Load preset:", VerticalAlignment = VerticalAlignment.Center });
        foreach (var (name, pts) in FanOptions.Presets)
        {
            var b = new HyperlinkButton { Content = name };
            b.Click += (_, _) => FillCurve(pts);
            presetRow.Children.Add(b);
        }
        // A GPU Tweak III profile's fan curve into the fields above (by core temperature); kept only on Save, and the mode
        // isn't changed: switch to Curve to use it.
        var importGt = new HyperlinkButton { Content = "Import from GPU Tweak III…" };
        importGt.Click += async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import a GPU Tweak III profile's fan curve",
                FileTypeFilter = [new FilePickerFileType("GPU Tweak III profile") { Patterns = ["*.xml"] }],
            });
            if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
            try
            {
                var gt = GpuTweakProfile.Read(path);
                FillCurve(gt.Curve);
                fanSource.SelectedIndex = (int)FanSource.Core;
                Diag.Info(DiagCategory.Settings, "GPU Tweak III fan curve imported", new { path, gt.Profile, gt.Curve, gt.Note });
                await Message(this, "Import from GPU Tweak III",
                    $"Imported \"{gt.Profile}\": " + string.Join(", ", gt.Curve.Select(p => $"{p.TempC:0} °C {p.Percent} %")) + " (core temperature)." +
                    (gt.Note.Length > 0 ? $" Note: {gt.Note}." : "") +
                    " Speeds under the driver's minimum run at the minimum. Press Save to keep it, and choose Curve under Fan mode to use it.");
            }
            catch (InvalidDataException ex) { await Message(this, "Import from GPU Tweak III", $"Not imported: {ex.Message}."); }
        };
        presetRow.Children.Add(importGt);

        var fanNote = Caption("Fixed, Curve and the Auto safety net write to the card and need ReTweak to run as administrator" +
                              (windows ? "" : " (root on Linux)") + ". " +
                              "Switching to Auto without the safety net, closing ReTweak or losing the temperature reading hands the fans " +
                              "back to the driver. Close GPU Tweak III and other fan tools first, or they'll fight over the fans.");
        var assistNote = Caption("The driver's own curve only sees the core. The safety net watches the hotspot and memory too, and " +
                                 "a hotspot far above the core, a sign of poor cooler contact. Thresholds are starting points, not load-tested.");
        var fanReset = new HyperlinkButton { Content = "Reset fan settings to defaults" };
        fanReset.Click += (_, _) =>
        {
            var d = new FanOptions();
            learnedModel.IsChecked = d.SmartLearnedModel;
            fanSource.SelectedIndex = (int)d.Source;
            smartHot.Value = (decimal)d.SmartTargetHotspotC; smartCore.Value = (decimal)d.SmartTargetCoreC;
            smartPriority.SelectedIndex = (int)d.SmartPriority; smartIdle.IsChecked = d.SmartIdleStop; smartIdleBelow.Value = (decimal)d.SmartIdleStopBelowC; smartIdleGap.Value = (decimal)d.SmartIdleStopGapC;
            curveTopC.Value = (decimal)d.SmartCurveTopC; curveTopPct.Value = d.SmartCurveTopPercent;
            smartInput.SelectedIndex = (int)d.SmartInput; smartStyle.SelectedIndex = (int)d.SmartStyle;
            ceiling.Value = (decimal)d.CeilingC; adapt.IsChecked = d.AdaptToActivity; foreground.IsChecked = d.UseForegroundApp;
            games.Text = Lines(d.Games); gameFolders.Text = Lines(d.GameFolders);
            FillActivities(d.Activities);
            fanFixed.Value = d.FixedPercent; fanHyst.Value = (decimal)d.HysteresisC;
            rampUp.Value = (decimal)d.RampUpPerSecond; rampDown.Value = (decimal)d.RampDownPerSecond; smoothing.Value = (decimal)d.SmoothingSeconds;
            zeroRpm.IsChecked = d.ZeroRpm; zeroBelow.Value = (decimal)d.ZeroRpmBelowC;
            failCore.Value = (decimal)d.FailsafeTempC; failHot.Value = (decimal)d.FailsafeHotspotC; failMem.Value = (decimal)d.FailsafeMemoryC;
            assist.IsChecked = d.AutoAssist; assistHot.Value = (decimal)d.AssistHotspotC; assistMem.Value = (decimal)d.AssistMemoryC; assistGap.Value = (decimal)d.AssistGapC;
            assistBoost.Value = d.AssistBoostPercent; assistHold.Value = (decimal)d.AssistHoldSeconds; assistMargin.Value = (decimal)d.AssistReleaseMarginC;
            FillCurve(d.Curve);
        };

        var error = InfoBox(Palette.Critical, "Can't save", "");
        error.Box.IsVisible = false;

        static TextBlock Section(string text) => new() { Text = text, FontSize = 14, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) };
        // Folded unless their mode is in use: settings you don't see were blocking saves you did make (log, 2026-10-21).
        Expander Fold(string header, bool open, params Control[] items)
        {
            var body = new StackPanel { Spacing = 8 };
            foreach (var i in items) body.Children.Add(Field(i));
            return new Expander { Header = header, IsExpanded = open, Content = body, HorizontalAlignment = HorizontalAlignment.Stretch,
                                  HorizontalContentAlignment = HorizontalAlignment.Stretch };
        }
        var curveFold = Fold("Curve", f.Mode == FanMode.Curve,
                             presetRow, curveGrid, Pairs((fanHyst, smoothing), (rampUp, rampDown)), zeroRpm, zeroBelow);
        // What only Auto's older Target style really uses, out of the way (asked for 2026-11-12); open while it's in use.
        var advancedFold = Fold("Advanced (mostly Target style)", f.SmartStyle == SmartStyle.Target,
                                Caption("Target style steers by these. In Curve style the style and favour only set how much the input " +
                                        "is smoothed and how hard a limit pushes; the model only feeds a limit's estimate."),
                                activityStyles, Pairs((smartPriority, smartCore)), learnedModel);
        var assistFold = Fold("Auto safety net (Driver mode)", f.Mode == FanMode.Driver,
                              assistNote, assist, Pairs((assistHot, assistMem), (assistGap, assistBoost), (assistHold, assistMargin)));
        var exportSettings = new Button { Content = "Export…" };
        var importSettings = new Button { Content = "Import…" };
        var settingsFileButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { exportSettings, importSettings } };
        var settingsFileTypes = new[] { new FilePickerFileType("ReTweak settings") { Patterns = ["*.json"] } };
        exportSettings.Click += async (_, _) =>
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export ReTweak settings", SuggestedFileName = "retweak-settings.json", DefaultExtension = "json", FileTypeChoices = settingsFileTypes,
            });
            if (file?.TryGetLocalPath() is not { } path) return;
            // What's saved, not this window's unsaved edits.
            if (AppSettings.ExportSaved(path) is { } why) await Message(this, "Export settings", $"Not exported: {why}");
            else Diag.Info(DiagCategory.Settings, "settings exported", new { path });
        };
        importSettings.Click += async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Import ReTweak settings", FileTypeFilter = settingsFileTypes });
            if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
            if (AppSettings.Import(path, current, out string? why) is not { } imported)
            {
                await Message(this, "Import settings", $"Not imported: {why}");
                return;
            }
            if (!await Ask(this, "Import settings?", $"Replace all your settings with the ones in {Path.GetFileName(path)}? " +
                           "Your undervolt, clock offsets, power limit and fan settings change to the file's.", "Import", "Cancel")) return;
            var saved = AppSettings.Update(_ => imported, current, out string? saveWhy);
            if (saveWhy is not null) { await Message(this, "Import settings", $"Not imported: {saveWhy}"); return; }
            Diag.Info(DiagCategory.Settings, "settings imported", new { path });
            Close(saved);
        };
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(20, 12, 24, 12) };
        // Start at logon, the tray and notifications on both; the security check (registry, ACLs) on Windows only.
        var items = new List<Control> { error.Box, Section("General"), autostart, autostartNote, tray, toasts };
        items.AddRange([
            Section("Logging"), log, logFolder, logNote,
            Section("Diagnostics"), diagLevel, diagNote, diagButtons,
            Section("Settings file"), settingsFileButtons,
            Caption("Export saves your saved settings to a file: a backup, or to bring them to another PC (Windows or Linux). " +
                    "Import replaces them with a file's, checked first; this PC's disclaimer, log folder, diagnostics level and game folders stay."),
            Section("About"), Caption($"ReTweak {BuildInfo.Display}"),
        ]);
        if (windows)
            items.AddRange([Section("Security"), Caption("Checks ReTweak's files, autostart, the PawnIO driver, data folders, known UAC-bypass entries, " +
                                                         "risky drivers and Windows protections. Read-only."), runSecurity, securityResults]);
        items.AddRange([
            Section("Alert thresholds"), grid, reset,
            Section("Power"), powerLimit, Caption(powerLimitInfo ?? "This card doesn't report its power limits."), connectorCut,
            // Folded like Curve: out of the way unless something here differs from the default, so a choice in it is never hidden.
            Fold("Clocks", current.CoreClockOffsetMhz != 0 || current.MemoryClockOffsetMhz != 0 || current.UndervoltEnabled || !current.CapAtRatedBoost,
                Pairs((coreOffset, memoryOffset)),
            Caption((clockOffsetInfo ?? "This card's driver can't set clock offsets.") + " Shifts the clocks at full performance; " +
                    "voltages stay the driver's. The memory clock ReTweak shows is the effective rate, like GPU Tweak III's, and moves by the memory offset (-200 → 200 MHz lower). They stay set after " +
                    "ReTweak exits: set 0 here to remove them. ReTweak doesn't overclock: offsets are 0 or below, except the core offset with the undervolt on."),
            boostCap, undervolt, clockCap,
            Caption("The undervolt caps the core clock and lets the core offset go positive: the offset lifts the voltage-frequency curve, " +
                    "so the card reaches the cap at a lower voltage, and the cap stops it going faster. Less voltage means less heat and power " +
                    "at about the same clock. ReTweak never sets a voltage; the driver picks it. Start with a cap a little under your card's usual " +
                    "game clock and the offset at 0, then raise the offset in small steps: too much crashes games or the driver. The cap stays set " +
                    "after ReTweak exits, until you turn the undervolt off or restart the PC.")),
            Section("Fan control"), fanNote, Pairs((fanMode, fanSource)), fanFixed,
            Section("Auto"), ceiling, adapt, foreground,
        ]);
        // Windows only: Linux finds Steam games by their path, so names and folders never match there. Hidden, they still
        // save as they were, so a settings.json brought over from Windows keeps them.
        if (windows) items.AddRange([games, gameFolders, addGameFolder]);
        items.AddRange([
            activityGrid,
            activityPower, activityCap,
            Pairs((smartStyle, smartInput), (curveTopC, curveTopPct)), smartIdle, Pairs((smartIdleBelow, smartIdleGap)), resetLearned,
            Caption("When Auto can't tell what you're doing (no load readings), it uses this target:"),
            Pairs((smartHot, null)),
            advancedFold,
            curveFold,
            Section("Failsafes (all modes that write)"), Pairs((failCore, failHot), (failMem, null)),
            assistFold,
            fanReset,
        ]);
        foreach (var e in items) panel.Children.Add(Field(e));

        Closing += (_, e) => { if (_busy) e.Cancel = true; };
        var save = new Button { Content = "Save", Classes = { "accent" }, IsDefault = true, MinWidth = 90 };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90 };
        cancel.Click += (_, _) => Close(null);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center,
                                       Margin = new Thickness(20, 12), Children = { save, cancel } };
        DockPanel.SetDock(buttons, Dock.Bottom);
        Content = new DockPanel { Children = { buttons, new ScrollViewer { Content = panel } } };

        save.Click += async (_, _) =>
        {
            string? problem = null;
            var boxes = new[] { pinWarn, pinCrit, lowWarn, lowCrit, highWarn, spreadWarn, spreadCrit, imbWarn, imbCrit, coreWarn, coreCrit, memWarn, memCrit, hotWarn, hotCrit, dieWarn, dieCrit };
            if (boxes.Any(b => double.IsNaN(V(b)))) problem = "Every threshold needs a number.";

            var alerts = current.Alerts with
            {
                PinWarnAmps = V(pinWarn),
                PinCriticalAmps = V(pinCrit),
                WarnLowVolts = V(lowWarn),
                CriticalLowVolts = V(lowCrit),
                WarnHighVolts = V(highWarn),
                WarnSpreadVolts = V(spreadWarn) / 1000,
                CriticalSpreadVolts = V(spreadCrit) / 1000,
                WarnImbalance = V(imbWarn),
                CriticalImbalance = V(imbCrit),
                WarnCoreTempC = V(coreWarn),
                CriticalCoreTempC = V(coreCrit),
                WarnMemoryTempC = V(memWarn),
                CriticalMemoryTempC = V(memCrit),
                WarnHotspotTempC = V(hotWarn),
                CriticalHotspotTempC = V(hotCrit),
                WarnDieSpreadC = V(dieWarn),
                CriticalDieSpreadC = V(dieCrit),
            };
            // Empty boxes here; what the values may be is AppSettings.Problem(), below, the same check as --set.
            if (double.IsNaN(V(powerLimit))) problem ??= "The power limit needs a number (100 leaves the card at its default).";
            if (double.IsNaN(V(coreOffset)) || double.IsNaN(V(memoryOffset))) problem ??= "Each clock offset needs a number (0 leaves the card alone).";

            var fanBoxes = curveTemps.Concat(curvePcts).Concat(new[]
            {
                fanFixed, fanHyst, rampUp, rampDown, smoothing, zeroBelow, failCore, failHot, failMem, smartHot, smartCore, ceiling, smartIdleBelow, smartIdleGap, curveTopC, curveTopPct,
                assistHot, assistMem, assistGap, assistBoost, assistHold, assistMargin,
            }).Concat(actTargets.Values);
            if (problem is null && fanBoxes.Any(b => double.IsNaN(V(b)))) problem = "Every fan setting needs a number.";
            var fans = current.Fans with
            {
                Mode = MainViewModel.FanModeOrder[Math.Max(0, fanMode.SelectedIndex)],
                SmartTargetHotspotC = V(smartHot),
                SmartTargetCoreC = V(smartCore),
                SmartPriority = (SmartPriority)Math.Max(0, smartPriority.SelectedIndex),
                SmartInput = (SmartInput)Math.Max(0, smartInput.SelectedIndex),
                SmartStyle = (SmartStyle)Math.Max(0, smartStyle.SelectedIndex),
                SmartIdleStop = On(smartIdle),
                SmartLearnedModel = On(learnedModel),
                SmartIdleStopBelowC = V(smartIdleBelow),
                SmartIdleStopGapC = V(smartIdleGap),
                SmartCurveTopC = V(curveTopC),
                SmartCurveTopPercent = (int)Math.Round(V(curveTopPct)),
                CeilingC = V(ceiling),
                AdaptToActivity = On(adapt),
                UseForegroundApp = On(foreground),
                Games = FromLines(games.Text),
                GameFolders = FromLines(gameFolders.Text),
                Activities = kinds.ToDictionary(k => k, k =>
                {
                    var old = current.Fans.Activities.TryGetValue(k, out var v) ? v : FanOptions.DefaultActivities[k];
                    return old with { TargetHotspotC = V(actTargets[k]), Priority = (SmartPriority)Math.Max(0, actStyles[k].SelectedIndex),
                                      PowerLimitPercent = WholeOrNone(actPower[k].Value), CoreClockCapMhz = WholeOrNone(actCap[k].Value) };
                }),
                Source = (FanSource)Math.Max(0, fanSource.SelectedIndex),
                FixedPercent = (int)Math.Round(V(fanFixed)),
                Curve = !curveEdited ? current.Fans.Curve
                      : Enumerable.Range(0, CurvePoints).Select(i => new FanPoint(V(curveTemps[i]), (int)Math.Round(V(curvePcts[i])))).Concat(curveExtra).ToList(),
                HysteresisC = V(fanHyst),
                RampUpPerSecond = V(rampUp),
                RampDownPerSecond = V(rampDown),
                SmoothingSeconds = V(smoothing),
                ZeroRpm = On(zeroRpm),
                ZeroRpmBelowC = V(zeroBelow),
                FailsafeTempC = V(failCore),
                FailsafeHotspotC = V(failHot),
                FailsafeMemoryC = V(failMem),
                AutoAssist = On(assist),
                AssistHotspotC = V(assistHot),
                AssistMemoryC = V(assistMem),
                AssistGapC = V(assistGap),
                AssistBoostPercent = (int)Math.Round(V(assistBoost)),
                AssistHoldSeconds = V(assistHold),
                AssistReleaseMarginC = V(assistMargin),
            };
            if (problem is null && On(log) && string.IsNullOrWhiteSpace(logFolder.Text)) problem = "Choose a log folder or turn logging off.";

            var updated = current with
            {
                Alerts = alerts,
                Fans = fans,
                CloseToTray = On(tray),
                Toasts = On(toasts),
                LogConnector = On(log),
                LogFolder = (logFolder.Text ?? "").Trim(),
                PowerLimitPercent = double.IsNaN(V(powerLimit)) ? 100 : (int)Math.Round(V(powerLimit)),
                ConnectorPowerCut = On(connectorCut),
                CoreClockOffsetMhz = double.IsNaN(V(coreOffset)) ? 0 : (int)Math.Round(V(coreOffset)),
                MemoryClockOffsetMhz = double.IsNaN(V(memoryOffset)) ? 0 : (int)Math.Round(V(memoryOffset)),
                UndervoltEnabled = On(undervolt),
                CapAtRatedBoost = On(boostCap),
                CoreClockCapMhz = double.IsNaN(V(clockCap)) ? current.CoreClockCapMhz : (int)Math.Round(V(clockCap)),
                // Unchanged in the list keeps the level as set: Warn and Error (--set) have no entry, and saved as Trace.
                DiagnosticsLevel = Diagnostics.ForcedByArg || diagLevel.SelectedIndex == DiagIndex(current.DiagnosticsLevel) ? current.DiagnosticsLevel
                    : diagLevel.SelectedIndex switch { 1 => DiagLevel.Info, 2 => DiagLevel.Debug, 3 => DiagLevel.Trace, _ => DiagLevel.Off },
            };

            problem ??= updated.Problem();

            // Only what was changed here goes onto the settings as they are now: the tray, the dashboard or the CLI may
            // have changed others while this was open, and saving the copy from when it opened undid them.
            AppSettings? saved = null;
            string? notSaved = null; // in use but not written (unreadable file, failed save)
            if (problem is null)
            {
                saved = AppSettings.Update(latest => AppSettings.Merge(latest, current, updated), current, out string? why, out bool inForce);
                // A rule the merge broke (something changed elsewhere meanwhile): stay open. An unreadable file or a failed
                // save: in use anyway, like the dashboard's quick settings, and said once the window has closed.
                if (why is not null && !inForce) problem = $"Not saved: {why}";
                else notSaved = why;
            }

            // The logon task after the settings are saved: before, a refused save left it changed while saying "Not saved".
            bool wantStart = On(autostart);
            string? startProblem = null;
            if (problem is null && (wantStart != (startState != AutostartState.Off) || (wantStart && startState != AutostartState.On)))
            {
                // Registering the task can show a UAC prompt: wait for it off the UI thread.
                save.IsEnabled = cancel.IsEnabled = false;
                // Saved already: closing now (the X, during the UAC prompt) would hand the main window nothing, and it would run
                // on the old settings until a restart. It closes with them once the prompt is answered (review of the fix).
                _busy = true;
                try
                {
                    string? why = await Task.Run(() => Autostart.Set(wantStart, elevate: true));
                    if (why is not null) startProblem = $"{(windows ? "Start with Windows" : "Open at login")} wasn't {(wantStart ? "set up" : "turned off")}: {why}";
                    else startState = wantStart ? AutostartState.On : AutostartState.Off;
                }
                catch (Exception ex) { startProblem = $"{(windows ? "Start with Windows" : "Open at login")} wasn't changed: {ex.Message}"; }
                finally { save.IsEnabled = cancel.IsEnabled = true; _busy = false; }
                // Saved either way: the main window gets them, and the start-up problem is said once the dialog has closed.
                if (startProblem is not null) Diag.Warn(DiagCategory.Settings, "autostart not changed", new { startProblem });
                if (startProblem is not null && Owner is Window owner)
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = Message(owner, notSaved is null ? "Settings saved" : "Settings in use, not saved",
                                                                                  notSaved is null ? startProblem : $"{notSaved}. {startProblem}"));
            }
            if (problem is not null)
            {
                Diag.Warn(DiagCategory.Settings, "settings not saved", new { problem });
                error.Message.Text = problem;
                error.Box.IsVisible = true;
                curveFold.IsExpanded = assistFold.IsExpanded = advancedFold.IsExpanded = true; // the box at fault may be folded away
                // It sits at the top of a long, scrolled window: Save was pressed 20+ times with it out of sight (log, 2026-10-21).
                error.Box.BringIntoView();
                return; // stay open so the user can fix it
            }
            // Said once, after any start-up message: a second one over the first hid it (review, 2026-11-10).
            if (notSaved is not null && startProblem is null && Owner is Window notSavedOwner)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = Message(notSavedOwner, "Settings in use, not saved", notSaved));
            Close(saved);
        };
    }

    // Warn and Error (set with --set) have no entry: shown as Events, their nearest, and kept as set unless the list changes.
    // Shown as Everything, picking Everything kept Error instead of switching to it (review of the fix, 2026-11-03).
    private bool _busy; // saved, waiting on the logon task's UAC prompt: not closable until it's answered

    private static int DiagIndex(DiagLevel level) => level switch
    {
        DiagLevel.Off => 0, DiagLevel.Info or DiagLevel.Warn or DiagLevel.Error => 1, DiagLevel.Debug => 2, _ => 3,
    };

    /// <summary>A typed whole number, or null for empty or 0; clamped so a huge value is refused by the checks, not a crash.</summary>
    private static int? WholeOrNone(decimal? v) => v is decimal d && d != 0 ? (int)Math.Clamp(Math.Round(d), int.MinValue, int.MaxValue) : null;

    private static TextBlock Caption(string text) =>
        new() { Text = text, FontSize = 12, Foreground = Palette.Secondary, TextWrapping = TextWrapping.Wrap };

    /// <summary>Stands in for WinUI's InfoBar: a card with a coloured edge, a title and a message.</summary>
    private static (Border Box, TextBlock Message) InfoBox(IBrush edge, string title, string message)
    {
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        var box = new Border
        {
            Classes = { "infobar" }, BorderBrush = edge,
            Child = new StackPanel { Spacing = 2, Children = { new TextBlock { Text = title, FontWeight = FontWeight.SemiBold }, text } },
        };
        return (box, text);
    }

    /// <summary>A small message window with OK.</summary>
    public static Task Message(Window owner, string title, string text)
    {
        var ok = new Button { Content = "OK", IsDefault = true, IsCancel = true, MinWidth = 90, HorizontalAlignment = HorizontalAlignment.Right };
        var w = new Window
        {
            Title = title, Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(20), Spacing = 16, Children = { new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, ok } },
        };
        ok.Click += (_, _) => w.Close();
        return w.ShowDialog(owner);
    }

    /// <summary>A small question window with two buttons; true for <paramref name="yes"/>, false for the other or closing it.</summary>
    public static async Task<bool> Ask(Window owner, string title, string text, string yes, string no)
    {
        var accept = new Button { Content = yes, IsDefault = true, MinWidth = 90 };
        var decline = new Button { Content = no, IsCancel = true, MinWidth = 90 };
        var w = new Window
        {
            Title = title, Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 16,
                Children =
                {
                    new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { decline, accept } },
                },
            },
        };
        accept.Click += (_, _) => w.Close(true);
        decline.Click += (_, _) => w.Close(false);
        return await w.ShowDialog<bool?>(owner) == true;
    }
}
