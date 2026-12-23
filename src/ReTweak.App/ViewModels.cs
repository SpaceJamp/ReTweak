using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Avalonia.Threading;
using ReTweak.Core;

namespace ReTweak.App;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>Says a computed property changed.</summary>
    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class PinViewModel(int pin) : Observable
{
    public const double BarTrackHeight = 160;

    private string _volts = "-", _amps = "-";
    private double _barHeight;
    private IBrush _brush = Palette.Ok;

    public string Label { get; } = $"Pin {pin}";
    public string Volts { get => _volts; private set => Set(ref _volts, value); }
    public string Amps { get => _amps; private set => Set(ref _amps, value); }
    /// <summary>Bar height in px; a full track is 110% of the pin rating.</summary>
    public double BarHeight { get => _barHeight; private set => Set(ref _barHeight, value); }
    public IBrush Brush { get => _brush; private set => Set(ref _brush, value); }

    /// <summary>The sensor stopped answering: no last frame's numbers, bar or colour.</summary>
    public void Clear() { Volts = Amps = "-"; BarHeight = 0; Brush = Palette.Muted; }

    public void Update(PinReading p, AlertOptions o)
    {
        if (!p.Valid) { Amps = "bad read"; Volts = "-"; BarHeight = 0; Brush = Palette.Muted; return; } // no stale volts or bar
        Volts = $"{p.Volts:F3} V";
        Amps = $"{p.Amps:F2} A";
        BarHeight = Math.Clamp(p.Amps / (o.PinCriticalAmps * 1.1), 0, 1) * BarTrackHeight;
        Brush = Palette.For(ConnectorAlerts.PinLevel(p, o)); // the alerts' own rule: current, low and high voltage
    }
}

public sealed class BoardTempViewModel(string name) : Observable
{
    private string _value = "-";
    public string Name { get; } = name;
    public string Value { get => _value; set => Set(ref _value, value); }
}

public sealed record AlertViewModel(string Key, string Title, string Detail, IBrush Brush);

public sealed class MainViewModel : Observable, IDisposable
{
    /// <summary>
    /// The connector charts' span. Kept by age, not count: the chip publishes a frame every ~600 ms
    /// (docs/power-detector.md; 1.9 a second measured 2026-10-27), and 300 points, meant as 60 s at 5 Hz, stretched
    /// "last 60 s" to over 2.5 minutes.
    /// </summary>
    public const double HistorySeconds = 60;
    /// <summary>The fan card's history: the last half hour, a point every 5 s (in memory only, nothing written).</summary>
    public const double FanHistorySeconds = 30 * 60, FanHistoryStepSeconds = 5;

    private readonly GpuMonitor _monitor;
    // The poll tick, fan control, the power limit and the emergency cut live in Core (shared with the CLI and Linux).
    private readonly GpuSession _session;
    private ConnectorSampler? _sampler => _session.Sampler;
    private GpuControl _control => _session.Control!; // a controlling session: always there
    private FanController? _fan => _control.Fan;
    private AlertEngine _alerts => _session.Alerts; // shared: connector frames (sampler thread) + GPU temps (UI thread)
    private readonly DispatcherTimer _timer;
    private readonly int _gpu;

    private string _temp = "-", _core = "-", _mem = "-", _load = "-", _power = "-", _powerLimit = "", _fans = "-", _vram = "-";
    private double _powerPercent, _vramPercent;
    private string _connAmps = "-", _connWatts = "-", _spread = "-", _imbalance = "-", _status = "All clear";
    private IBrush _statusBrush = Palette.Ok;

    private AppSettings _settings;
    private AlertSeverity _worst;

    public string GpuName { get; }
    public string Subtitle { get; }
    public bool HasConnector => _sampler is not null;
    /// <summary>Readings for each pin (the ASUS chip); without, at most the whole connector from NVIDIA's power monitor.</summary>
    public bool PerPin => _monitor.HasPerPinConnector(_gpu);
    public string ConnectorTitle => PerPin ? "12V-2x6 connector · per pin" : "12V-2x6 connector · whole connector (NVIDIA sensor)";
    public string VoltChartLabel => (PerPin ? "Lowest pin voltage" : "Connector voltage") + " · last 60 s (dashed: warn / critical)";
    /// <summary>Why there are no per-pin readings: no chip on this card, or (ASUS) the chip couldn't be read.</summary>
    public string NoConnectorMessage => HasConnector
        ? "This card has no per-pin sensor, so ReTweak reads the connector as a whole from NVIDIA's power monitor: its total "
          + "current and voltage, but not one pin carrying too much or a loose contact."
        : _monitor.Gpus[_gpu].IsAsus
        ? $"ReTweak couldn't read the ASUS Power Detector chip ({_monitor.ConnectorNote(_gpu)}), so only total board power is available."
        : "This card doesn't have the ASUS Power Detector chip, so only total board power is available.";
    public AlertOptions AlertOptions => _settings.Alerts;
    public AppSettings Settings => _settings;
    public AlertSeverity WorstSeverity => _worst;
    /// <summary>Short status line for the tray tooltip.</summary>
    public string TrayText => $"ReTweak · {Status}" + (HasConnector && ConnectorWatts != "-" ? $" · connector {ConnectorWatts}" : "");
    /// <summary>Raised on the UI thread when the worst alert or the connector reading changes.</summary>
    public event Action? StatusChanged;

    private string _memTemp = "-", _memSource = "", _hotspot = "-";
    public string Hotspot { get => _hotspot; private set => Set(ref _hotspot, value); }
    private string _hotspotChannels = "", _hotspotPeak = "";
    /// <summary>"1 s average · peak 46.8 °C": the shown value is averaged, safety decisions use the peak.</summary>
    public string HotspotPeak { get => _hotspotPeak; private set => Set(ref _hotspotPeak, value); }
    /// <summary>The four GPU thermal sensors the hotspot is the maximum of.</summary>
    public string HotspotChannels { get => _hotspotChannels; private set => Set(ref _hotspotChannels, value); }
    private string _hotspotSpread = "";
    public string HotspotSpread { get => _hotspotSpread; private set => Set(ref _hotspotSpread, value); }
    /// <summary>Where the hotspot comes from, or what the user can do to get one.</summary>
    public string HotspotNote { get; }
    /// <summary>Show the "Get PawnIO" link: an RTX 50 card without the optional driver.</summary>
    public bool OfferPawnIo { get; }
    /// <summary>Tooltip on the hotspot tile: why a driver is involved and what it can do.</summary>
    public string HotspotHelp { get; }
    public bool HasMemoryTemp { get; }
    public string Temperature { get => _temp; private set => Set(ref _temp, value); }
    public string MemoryTemperature { get => _memTemp; private set => Set(ref _memTemp, value); }
    /// <summary>Where the memory temperature comes from (shown under the value).</summary>
    public string MemoryTempSource { get => _memSource; private set => Set(ref _memSource, value); }
    /// <summary>ASUS board sensors (register 0x60); empty on cards without the ASUS chip.</summary>
    public ObservableCollection<BoardTempViewModel> BoardTemps { get; } = [];
    public string CoreClock { get => _core; private set => Set(ref _core, value); }
    public string MemoryClock { get => _mem; private set => Set(ref _mem, value); }
    private string _coreOffset = "", _memoryOffset = "";
    /// <summary>"offset +150 MHz" under the clock while the card has one set, else empty (hidden).</summary>
    public string CoreOffset { get => _coreOffset; private set => Set(ref _coreOffset, value); }
    /// <summary>"boost 2760 · base 2295 MHz": the card's rated clocks, as GPU Tweak III shows them; empty where unknown (Linux).</summary>
    private string _ratedClocks = "";
    /// <summary>"rated boost 2,760 · base 2,295 MHz", and whether GPU Boost runs above it now (it does with headroom).</summary>
    public string RatedClocks { get => _ratedClocks; private set => Set(ref _ratedClocks, value); }
    public string MemoryOffset { get => _memoryOffset; private set => Set(ref _memoryOffset, value); }
    private string _clockLimit = "";
    /// <summary>"held back by power limit": why the core clock is below its maximum now, or empty.</summary>
    public string ClockLimit { get => _clockLimit; private set => Set(ref _clockLimit, value); }
    /// <summary>VBIOS, PCIe link, Resizable BAR and CUDA version, under the subtitle.</summary>
    public string Details { get; }
    private string OffsetText(bool memory) =>
        _monitor.ClockOffset(_gpu, memory) is var (o, _, _) && o != 0 ? $"offset {o:+0;−0} MHz" : "";
    public string Load { get => _load; private set => Set(ref _load, value); }
    public string Power { get => _power; private set => Set(ref _power, value); }
    public string PowerLimit { get => _powerLimit; private set => Set(ref _powerLimit, value); }
    private string _efficiencyText = "";
    private readonly Efficiency _efficiency = new();
    /// <summary>"2,410 MHz per 100 W over the last minute · 0.42 kWh this session"; empty when there's neither.</summary>
    public string EfficiencyText { get => _efficiencyText; private set => Set(ref _efficiencyText, value); }
    public double PowerPercent { get => _powerPercent; private set => Set(ref _powerPercent, value); }
    public string Fans { get => _fans; private set => Set(ref _fans, value); }
    public string Vram { get => _vram; private set => Set(ref _vram, value); }
    public double VramPercent { get => _vramPercent; private set => Set(ref _vramPercent, value); }

    public ObservableCollection<PinViewModel> Pins { get; } = new(Enumerable.Range(1, ConnectorReading.PinCount).Select(i => new PinViewModel(i)));
    public string ConnectorAmps { get => _connAmps; private set => Set(ref _connAmps, value); }
    public string ConnectorWatts { get => _connWatts; private set => Set(ref _connWatts, value); }
    private string _secondOpinion = "";
    /// <summary>NVIDIA's own reading of the connector beside the chip's, and the PCIe slot's current; empty when neither is read.</summary>
    public string SecondOpinion { get => _secondOpinion; private set => Set(ref _secondOpinion, value); }
    public string Spread { get => _spread; private set => Set(ref _spread, value); }
    public string Imbalance { get => _imbalance; private set => Set(ref _imbalance, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public IBrush StatusBrush { get => _statusBrush; private set => Set(ref _statusBrush, value); }

    public ObservableCollection<AlertViewModel> Alerts { get; } = [];

    private string _fanStatus = "", _fanSpeedRange = "";
    private IBrush _fanBrush = Palette.Muted;
    private bool _fanNeedsAdmin;
    private int _fanModeIndex;
    public bool HasFanControl => _fan is not null;
    /// <summary>False while another ReTweak (the CLI's --run / --fan) controls the fans: changing the mode here would do nothing.</summary>
    public bool FanControlsEnabled => !(GpuControl.CanWrite && !_control.InControl);
    public string FanStatus { get => _fanStatus; private set => Set(ref _fanStatus, value); }
    public IBrush FanStatusBrush { get => _fanBrush; private set => Set(ref _fanBrush, value); }
    public bool FanNeedsAdmin { get => _fanNeedsAdmin; private set => Set(ref _fanNeedsAdmin, value); }
    public string FanSpeedRange { get => _fanSpeedRange; private set => Set(ref _fanSpeedRange, value); }
    /// <summary>Order of the mode buttons and Settings list: Auto (smart) first, then Driver, Fixed, Curve.</summary>
    public static readonly FanMode[] FanModeOrder = [FanMode.Smart, FanMode.Driver, FanMode.Fixed, FanMode.Curve];
    /// <summary>The mode buttons' and the trays' labels, in <see cref="FanModeOrder"/>; Settings words them longer.</summary>
    public static IReadOnlyList<string> FanModeLabels { get; } = ["Auto", "Driver", "Fixed", "Curve"];
    /// <summary>The trays' connector-cut switch.</summary>
    public const string CutLabel = "Cut power on connector trouble";
    /// <summary>The cut can be switched here: this copy controls the card, and the card has power limits; one left on stays
    /// switchable off (review of the fix, 2026-11-03). Both trays use it.</summary>
    public bool CanToggleCut => FanControlsEnabled && (PowerLimitInfo is not null || _settings.ConnectorPowerCut);

    /// <summary>"ReTweak running as administrator" (Windows) or "root or the ReTweak service" (Linux).</summary>
    private static string AdminWord => OperatingSystem.IsWindows() ? "ReTweak running as administrator" : "root or the ReTweak service";

    /// <summary>
    /// The one way the app changes a setting: onto settings.json as it is now (<see cref="AppSettings.Update"/>, so a change made
    /// elsewhere meanwhile isn't undone), then applied. In force but not saved (an unreadable file, a failed save) is said here,
    /// once, not silent (review, 2026-11-03); a change that breaks a rule changes nothing, and its caller shows why.
    /// </summary>
    public SettingsChange Change(Func<AppSettings, AppSettings> change)
    {
        var result = new SettingsChange(AppSettings.Update(change, _settings, out string? error, out bool inForce), error, inForce);
        if (!result.InForce) return result;
        Apply(result.Settings);
        if (result.NotSaved is { } why) TellNotSaved(why);
        return result;
    }

    /// <summary>"Not saved", the one way it's said (also for the disclaimer's answer, before there's a view model).</summary>
    public static void TellNotSaved(string why) => Notifications.ShowInfo("ReTweak: in use, not saved", why);

    /// <summary>A one-click setting (the dashboard, the tray, a question answered): with no window of its own to show a broken
    /// rule in, that's said like "not saved".</summary>
    public void QuickChange(Func<AppSettings, AppSettings> change)
    {
        if (Change(change).Refused is { } why) TellNotSaved(why);
    }

    /// <summary>The connector power cut on or off (the tray menu), saved like the other quick settings.</summary>
    public void SetConnectorPowerCut(bool on) => QuickChange(s => s with { ConnectorPowerCut = on });

    /// <summary>Selected index of the dashboard's mode buttons (see <see cref="FanModeOrder"/>); setting it saves the mode.</summary>
    public int FanModeIndex
    {
        get => _fanModeIndex;
        set
        {
            if (value < 0 || value == _fanModeIndex) return;
            // Into Fixed from any control (the Manual switch or the Fixed button): Manual off comes back here.
            if (FanModeOrder[value] == FanMode.Fixed) _manualFrom = FanModeOrder[_fanModeIndex];
            Set(ref _fanModeIndex, value);
            Raise(nameof(ManualFans));
            QuickChange(s => s with { Fans = s.Fans with { Mode = FanModeOrder[value] } });
            PollGpu(); // react now rather than in up to a second
        }
    }

    // shortcut: the mode to go back to lives in memory; switched off after a restart in Manual, it goes to Auto.
    private FanMode _manualFrom = FanMode.Smart;
    private int _manualPercent;
    private DispatcherTimer? _manualSave;

    /// <summary>
    /// Manual fan control (the dashboard's and the tray's switch): Fixed mode at <see cref="ManualPercent"/>, which still goes to
    /// 100 % at a failsafe. Off goes back to the mode it was switched on from.
    /// </summary>
    public bool ManualFans
    {
        get => FanModeOrder[_fanModeIndex] == FanMode.Fixed;
        set
        {
            if (value == ManualFans) return;
            FanModeIndex = Array.IndexOf(FanModeOrder, value ? FanMode.Fixed : _manualFrom == FanMode.Fixed ? FanMode.Smart : _manualFrom);
        }
    }

    /// <summary>The slider's lowest speed: what the driver allows.</summary>
    public int ManualMin => _fan?.Range.Min ?? 0;

    /// <summary>Manual's speed (%): on the fans at once, saved once the slider has rested 0.4 s (not on every step of a drag).</summary>
    public double ManualPercent
    {
        get => _manualPercent;
        set
        {
            int percent = (int)Math.Round(Math.Clamp(value, ManualMin, 100));
            if (percent == _manualPercent) return;
            Set(ref _manualPercent, percent);
            if (_fan is not null && ManualFans) _fan.Options = _fan.Options with { FixedPercent = percent };
            if (_manualSave is null)
            {
                _manualSave = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                _manualSave.Tick += (_, _) =>
                {
                    _manualSave.Stop();
                    QuickChange(s => s with { Fans = s.Fans with { FixedPercent = _manualPercent } });
                };
            }
            _manualSave.Stop();
            _manualSave.Start();
        }
    }
    private string _fanChartLabel = "";
    /// <summary>Caption over the fan chart: what the x axis is.</summary>
    public string FanChartLabel { get => _fanChartLabel; private set => Set(ref _fanChartLabel, value); }

    /// <summary>Saves a new curve (from dragging points or a preset); null if it's in force, else the rule it breaks.</summary>
    public string? SetFanCurve(IReadOnlyList<FanPoint> curve, bool switchToCurve)
    {
        // The mode from disk unless this switches to Curve: the in-memory one may be stale (the CLI changed it meanwhile).
        var result = Change(s => s with { Fans = s.Fans with { Curve = curve, Mode = switchToCurve ? FanMode.Curve : s.Fans.Mode } });
        PollGpu(); // react now rather than in up to a second (also when not saved: it's in force until a restart)
        return result.Refused;
    }

    /// <summary>What the fan chart draws and where its "now" dot is, from this tick's status (one read); null before the first.</summary>
    public FanChartState? FanChart { get; private set; }
    public FanChartDot FanNow { get; private set; }
    /// <summary>Raised on the UI thread when the fan status or curve changes.</summary>
    public event Action? FanChanged;

    /// <summary>(seconds since boot, value) per connector frame, oldest first, the last <see cref="HistorySeconds"/>.</summary>
    public List<(double T, double V)> PowerHistory { get; } = [];
    public List<(double T, double V)> VoltHistory { get; } = [];
    /// <summary>Hotspot and core (°C) and the fans' average (%), a point every <see cref="FanHistoryStepSeconds"/>, the last
    /// <see cref="FanHistorySeconds"/>.</summary>
    public List<(double T, double V)> HotspotHistory { get; } = [];
    public List<(double T, double V)> CoreHistory { get; } = [];
    public List<(double T, double V)> FanHistory { get; } = [];
    private double _nextFanHistory;
    public event Action? HistoryChanged;

    /// <summary>Raised on the UI thread when an alert appears or escalates.</summary>
    public event Action<Alert>? AlertRaised;

    public MainViewModel(GpuMonitor monitor, AppSettings settings)
    {
        _monitor = monitor;
        _settings = settings;
        var gpu = monitor.Gpus.FirstOrDefault(g => monitor.HasConnectorSensor(g.Index)) ?? monitor.Gpus.FirstOrDefault()
                  ?? throw new InvalidOperationException("No NVIDIA GPU found.");
        _gpu = gpu.Index;
        GpuName = gpu.Name;
        Subtitle = $"Driver {monitor.DriverVersion}  ·  PCI bus {gpu.PciBus}  ·  subsystem {gpu.SubVendorId:X4}:{gpu.SubDeviceId:X4}"
                   + (monitor.HasPerPinConnector(_gpu) ? "  ·  ASUS Power Detector found"
                      : monitor.HasConnectorSensor(_gpu) ? "  ·  connector from NVIDIA's power monitor" : "");
        Details = monitor.Details(_gpu);

        HasMemoryTemp = monitor.HasMemoryTemperature(_gpu);
        var hotspotState = monitor.HotspotState(_gpu);
        OfferPawnIo = hotspotState == HotspotAvailability.PawnIoMissing;
        HotspotNote = hotspotState switch
        {
            HotspotAvailability.Available => "", // the normal case needs no line on the tile; the tooltip says where it comes from
            HotspotAvailability.PawnIoMissing => "Needs the optional PawnIO driver",
            HotspotAvailability.TurnedOff => "Off: turn on PawnIO in Settings",
            HotspotAvailability.NeedsAdmin => "Run ReTweak as administrator to read it",
            _ => monitor.HotspotNote(_gpu),
        };
        HotspotHelp = hotspotState == HotspotAvailability.NotApplicable
            ? "This card's driver doesn't report a hotspot."
            : !OperatingSystem.IsWindows()
            ? "RTX 50 drivers no longer report the hotspot. On Linux ReTweak reads it from the GPU's temperature registers " +
              "through its retweak-hotspot kernel module (read-only; see the README's Linux section)."
            : "RTX 50 drivers no longer report the hotspot. ReTweak can read it from the GPU's temperature " +
              "registers through PawnIO, an open-source, signed driver also used by LibreHardwareMonitor and " +
              "FanControl. ReTweak only loads PawnIO's signed NVIDIA module, which can only read those registers. " +
              "PawnIO is optional and off by default: everything else in ReTweak works without it. Turn it on in Settings; " +
              "it needs ReTweak to run as administrator.";

        _session = new GpuSession(monitor, _gpu, settings.Alerts);
        // Raised on the sampler thread or the UI thread; always marshal so handlers run on the UI thread.
        _session.AlertRaised += a => Dispatcher.UIThread.Post(() => OnAlert(a));
        _session.AlertCleared += k => Dispatcher.UIThread.Post(() => OnCleared(k));
        if (_sampler is not null) _sampler.FrameReceived += f => Dispatcher.UIThread.Post(() => OnFrame(f));

        _control.Notice += Notifications.ShowInfo;
        _control.EmergencyChanged += RefreshStatus;
        _session.ReleaseOnExit();
        if (_fan is not null) FanSpeedRange = $" · driver allows {_fan.Range.Min}-{_fan.Range.Max} %";

        Apply(settings);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => PollGpu();
        PollGpu(); // before the timer: a throw here left it polling a disposed monitor behind the error window (review)
        _timer.Start();
        // A minute after start, then daily: is a newer build released? Windows only (the installer is).
        if (OperatingSystem.IsWindows())
        {
            var updates = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            updates.Tick += async (_, _) => { updates.Interval = TimeSpan.FromDays(1); await CheckForUpdate(); };
            updates.Start();
        }
        // Last: started before the control and Apply, a throw there left its thread reading a disposed monitor (review).
        _session.Start();
    }

    /// <summary>The card's power range for the Settings dialog, or null if it doesn't report one.</summary>
    public string? PowerLimitInfo => _monitor.PowerLimits(_gpu) is { } l
        ? $"default {l.DefaultW:F0} W; ReTweak sets {Math.Max(AppSettings.PowerLimitMinPercent, l.MinW / l.DefaultW * 100):F0}-{AppSettings.PowerLimitMaxPercent} % " +
          $"(the driver allows up to {l.MaxW / l.DefaultW * 100:F0} %)" +
          (TrustedPaths.IsElevated ? "" : $". Needs {AdminWord}.")
        : null;

    /// <summary>The clock-offset ranges this card's driver allows, or null if it can't set offsets.</summary>
    public string? ClockOffsetInfo => _monitor.ClockOffsetSummary(_gpu) is { } now
        ? $"Now {now}." + (TrustedPaths.IsElevated ? "" : $" Needs {AdminWord}.")
        : null;

    /// <summary>Applies settings live: thresholds from the next frame, logging on/off, toasts.</summary>
    public void Apply(AppSettings settings)
    {
        Diagnostics.Apply(settings.DiagnosticsLevel);
        Diag.Info(DiagCategory.Settings, "settings applied", settings);
        _settings = settings;
        Notifications.Enabled = settings.Toasts;
        _session.Apply(settings);
        if (_fan is not null)
        {
            Set(ref _fanModeIndex, Math.Max(0, Array.IndexOf(FanModeOrder, settings.Fans.Mode)), nameof(FanModeIndex));
            Raise(nameof(ManualFans));
            Set(ref _manualPercent, settings.Fans.FixedPercent, nameof(ManualPercent));
            FanChartLabel = settings.Fans.Mode switch
            {
                FanMode.Smart => "Auto holds the target · the dot is now",
                FanMode.Driver => "The card's own curve · the dot is now",
                FanMode.Fixed => "Fixed speed · the dot is now",
                _ => "Fan curve · the dot is now",
            };
            // One hint per mode, pointing at what that mode actually has.
            FanHelp = settings.Fans.Mode switch
            {
                FanMode.Smart => "Targets per activity, the ceiling and 0 RPM are in Settings.",
                FanMode.Driver => "The safety net's thresholds are in Settings.",
                FanMode.Fixed => "Manual: set the speed with the slider. Failsafes still take the fans to 100 %.",
                _ => "Drag the points on the chart. Input, ramping, 0 RPM and failsafes are in Settings.",
            };
        }
        if (_sampler is null) return;
        bool logging = _sampler.LogPath is not null;
        static bool SameFolder(string? a, string b) =>
            a is not null && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                                           Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
        // The folder itself, not a prefix: logging to C:\Logs2 counted as already logging to C:\Logs (review, 2026-11-17).
        if (settings.LogConnector && (!logging || !SameFolder(Path.GetDirectoryName(_sampler.LogPath!), settings.LogFolder)))
        {
            try { _sampler.SetLog(CsvLogger.Daily(settings.LogFolder)); }
            catch (Exception ex) when (Diag.IsOn(DiagLevel.Warn) && LogRefused(ex)) { }
            catch (Exception) { _sampler.SetLog(null); } // bad folder: keep monitoring without logging
        }
        else if (!settings.LogConnector && logging)
            _sampler.SetLog(null);
    }

    public string? LogPath => _sampler?.LogPath;

    private bool LogRefused(Exception ex)
    {
        Diag.Warn(DiagCategory.Settings, "connector log not started", new { ex.Message });
        _sampler?.SetLog(null);
        return true;
    }

    /// <summary>Zips logs, settings and an environment summary to the Desktop; returns the zip's path.</summary>
    public string SaveDiagnostics() => Diagnostics.SaveBundle(_monitor, _settings);
    /// <summary>Forgets what Auto learned about this card; the error, or null.</summary>
    public string? ResetLearning() => _control.ResetLearned();
    /// <summary>The games played on this card, newest first.</summary>
    public IReadOnlyList<GameSession> GameSessions => _control.GameSessions;
    public GameSession? Playing => _control.Playing;

    private readonly DriverLoss _driverLoss = new();
    /// <summary>The driver was replaced and works again, but not for this process: only a restart reads the card.</summary>
    public event Action? DriverReplaced;

    private void PollGpu()
    {
        var (s, st) = _session.Tick();
        if (OperatingSystem.IsWindows() && _driverLoss.Update(s, TimeSpan.FromMilliseconds(Environment.TickCount64)))
            _ = Task.Run(() => { if (DriverLoss.DriverIsBack()) Dispatcher.UIThread.Post(() => DriverReplaced?.Invoke()); });
        // Linux, as you: the service (root) controls the fans. Its status is read once a tick, before the tiles: its clock cap
        // showed a tick late, read after them.
        var svc = OperatingSystem.IsLinux() && !TrustedPaths.IsElevated ? ServiceLink.ReadStatus(DateTime.UtcNow) : null;
        _serviceCap = svc?.ClockCapMhz;
        // A stopped service's alerts go too.
        if (OperatingSystem.IsLinux()) ShowServiceAlerts([.. ServiceLink.OnlyFromService(svc?.Alerts ?? [], windowReadsFans: _fan is not null && s.FanRpms is not null)]);

        Temperature = s.CoreTempC is double t ? $"{t:F1} °C" : "-";
        MemoryTemperature = s.MemoryTempC is double mt ? $"{mt:F1} °C" : "-";
        Hotspot = s.HotspotC is double hs ? $"{hs:F1} °C" : "-";
        HotspotPeak = s.HotspotMaxC is double hm ? $"1 s average · peak {hm:F1} °C" : "";
        HotspotChannels = s.ThermalChannels is { } ch
            ? "Sensors " + string.Join("  ", ch.Take(4).Select((c, i) => $"#{i + 1} {(c is double v ? $"{v:F1}" : "-")}"))
            : "";
        HotspotSpread = s.HotspotSpreadC is double sp
            ? $"Die spread {sp:F1} °C" + (s.DieAverageC is double da ? $" · die average {da:F1} °C" : "")
            : "";
        MemoryTempSource = s.MemoryTempSource is { } src ? $"from {src}" : "";
        if (s.BoardTemps is { } board)
        {
            if (BoardTemps.Count == 0)
                foreach (var t0 in board) BoardTemps.Add(new BoardTempViewModel(t0.Name));
            for (int i = 0; i < board.Count && i < BoardTemps.Count; i++)
                BoardTemps[i].Value = board[i].Celsius is double bc ? $"{bc:F1} °C" : "-";
        }
        else foreach (var bt in BoardTemps) bt.Value = "-"; // a failed read shows as one, not the last numbers
        CoreClock = s.CoreClockMhz is uint c ? $"{c} MHz" : "-";
        // Above the rated boost is the card's own GPU Boost, not an overclock: said so, it read as one (2026-11-03).
        string coreOffsetText = OffsetText(false); // from the card: also an offset another tool left
        RatedClocks = _monitor.RatedCoreClocks(_gpu) is var (rb, boost)
            ? $"rated boost {boost} · base {rb} MHz" + (s.CoreClockMhz > boost ? " · above it: GPU Boost headroom" + (coreOffsetText.Length == 0 ? ", no offset" : "") : "") : "";
        // The effective rate, as GPU Tweak III shows it: twice NVML's figure (15001 -> 30002 MHz, GDDR7's 30 Gbps on an RTX 5080).
        MemoryClock = s.MemoryClockMhz is uint m ? $"{m * 2} MHz" : "-";
        // From the card, not the settings: also shows offsets another tool (or an earlier run) left set.
        // NVML can't read the cap back: the one this window set (as administrator), or the Linux service's, never just the
        // setting (unelevated or not in control, nothing is set, and the tile said it was).
        CoreOffset = string.Join(" · ", new[] { coreOffsetText, (_control.CoreClockCap ?? _serviceCap) is int cap ? $"capped at {cap} MHz" + (_control.CapSourceNow is { } capWhy ? $" ({capWhy})" : "") : "" }
                                         .Where(t => t.Length > 0));
        MemoryOffset = OffsetText(true);
        ClockLimit = s.ClockLimitReasons is ulong r && ClockLimits.Describe(r) is { Length: > 0 } why ? $"held back by {why}" : "";
        Load = s.GpuUtilization is uint u ? $"{u} %" : "-";
        Power = s.PowerWatts is double w ? $"{w:F0} W" : "-";
        // Says when it's the activity's own limit, not yours (Auto, per activity).
        PowerLimit = s.PowerLimitWatts is double l
            ? $"of {l:F0} W limit" + (GpuControl.EffectivePowerLimit(_settings, st?.Profile) != _settings.PowerLimitPercent
                ? ((st?.Activity ?? ActivityKind.Unknown) == ActivityKind.Unknown ? " · activity limit" : $" · {st!.Activity}") : "")
            : "";
        PowerPercent = s.PowerWatts is double pw && s.PowerLimitWatts is double pl && pl > 0 ? Math.Clamp(pw / pl * 100, 0, 100) : 0;
        _efficiency.Add(s.CoreClockMhz, s.PowerWatts, s.GpuUtilization, TimeSpan.FromMilliseconds(Environment.TickCount64));
        EfficiencyText = string.Join(" · ", new[]
        {
            _efficiency.MhzPerWatt is double e ? $"{e * 100:N0} MHz per 100 W under load (last minute)" : "",
            _control.SessionEnergyWh is double wh ? (wh >= 1000 ? $"{wh / 1000:F2} kWh" : $"{wh:F0} Wh") + " this session" : "",
        }.Where(t => t.Length > 0));
        // Each fan's target: ReTweak drives them all to the same %; their measured speeds wander a % apart.
        // At 0 RPM the driver's target stays at its minimum (30 %) while the fans stand still: showed 30 % (2026-11-01).
        Fans = s.FanPercents.Count == 0 ? "-"
             : FanTemps.Stopped(s) ? "0% (stopped)"
             : string.Join(" / ", s.FanPercents.Select((f, i) => $"{_monitor.FanTarget(_gpu, i) ?? (int)f}%"));
        _fanPercent = s.FanPercents.Count > 0 ? s.FanPercents.Average(f => (double)f) : null;
        if (Environment.TickCount64 / 1000.0 >= _nextFanHistory)
        {
            _nextFanHistory = Environment.TickCount64 / 1000.0 + FanHistoryStepSeconds;
            if (s.HotspotC is double hot) Push(HotspotHistory, hot, FanHistorySeconds);
            if (s.CoreTempC is double core) Push(CoreHistory, core, FanHistorySeconds);
            if (_fanPercent is double fan) Push(FanHistory, fan, FanHistorySeconds);
            HistoryChanged?.Invoke();
        }
        if (s.VramTotalBytes is ulong total && s.VramUsedBytes is ulong used)
        {
            Vram = $"{used / 1073741824.0:F1} / {total / 1073741824.0:F0} GB";
            VramPercent = (double)used / total * 100;
        }
        else (Vram, VramPercent) = ("-", 0);
        SecondOpinion = string.Join("  ·  ", new[]
        {
            PerPin && s.MonitorConnectorAmps is double nv ? $"NVIDIA's sensor {nv:F1} A" : null, // without the chip, the total is NVIDIA's already
            s.SlotAmps is double slot ? $"PCIe slot {slot:F2} A" : null,
        }.OfType<string>());
        // The connector sensor stopped answering: its tiles say so, not the last frame's numbers (review, 2026-11-03).
        if (_sampler is not null && _alerts.Active.Any(a => a.Source == AlertSource.Sensor)) 
        {
            (ConnectorAmps, ConnectorWatts, Imbalance, Spread) = ("-", "-", "-", "-");
            foreach (var pin in Pins) pin.Clear();
        }
        UpdateFans(s, st, svc);
    }

    private void UpdateFans(GpuSnapshot s, FanStatus? status, ServiceStatus? svc)
    {
        // No fans: the tray's refresh still (it came after an early return once, review 2026-11-03).
        if (_fan is null || status is not { } st)
        {
            FanChanged?.Invoke();
            return;
        }
        (FanChart, FanNow) = FanChartState.From(st, _settings.Fans, _control.InControl, s.CoreTempC, _fanPercent);
        // Unelevated, Auto is simply the driver's curve; mention the safety net quietly instead of
        // nagging with the restart button (that's for Fixed and Curve, which can't work at all).
        bool autoUnelevated = st.Mode == FanMode.Driver && !TrustedPaths.IsElevated;
        FanStatus = autoUnelevated && _fan.Options.AutoAssist ? $"Automatic (driver). The safety net works with {AdminWord}." : st.Text;
        FanModel = ModelText(s, st);
        // Why Auto picked this activity, so a wrong label shows at a glance instead of in the logs.
        FanReason = st.Mode == FanMode.Smart && st.Activity != ActivityKind.Unknown && !string.IsNullOrEmpty(st.ActivityReason)
            ? $"Why {st.Activity}: {st.ActivityReason}" : "";
        var inputs = new List<string> { "core" };
        if (s.HotspotC is not null) inputs.Add("hotspot + 4 sensors");
        if (s.MemoryChipsC is { Count: > 0 } chips) inputs.Add($"{chips.Count} memory chips");
        else if (s.MemoryTempC is not null) inputs.Add("memory");
        if (s.VrmMaxC is not null) inputs.Add("VRMs");
        inputs.Add("load, power, video engines");
        if (_fan.Options.UseForegroundApp) inputs.Add(OperatingSystem.IsWindows() ? "foreground app" : "running Steam games");
        FanInputs = _fan.Options.Mode != FanMode.Smart ? "" // only Auto uses them
            : (s.HotspotC is not null ? (OperatingSystem.IsWindows() ? "Auto sees (PawnIO): " : "Auto sees: ")
               : OperatingSystem.IsWindows() ? "Auto sees (PawnIO adds more): " : "Auto sees (load retweak-hotspot for more): ")
              + string.Join(", ", inputs);
        // The restart button is a UAC prompt: Windows only (on Linux the status says it needs root).
        FanNeedsAdmin = st.NeedsAdmin && !autoUnelevated && !TrustedPaths.IsElevated && OperatingSystem.IsWindows();
        FanStatusBrush = st.Severity > AlertSeverity.None ? Palette.For(st.Severity) : st.Mode == FanMode.Driver ? Palette.Muted : Palette.Ok;
        if (_control.EmergencyActive)
        {
            FanStatus = (_control.EmergencyFailed
                            ? "Emergency: fans are at full speed and still at a failsafe, and the power limit couldn't be lowered. "
                            : $"Emergency power cut to {_control.EmergencyWatts:F0} W: fans are at full speed and still at a failsafe. " +
                              $"Your limit comes back after {PowerEmergency.ReleaseAfter.TotalSeconds:F0} s without one. ") + FanStatus;
            FanStatusBrush = Palette.Critical;
        }
        // Linux, as you: the service (root) controls the fans, so show what it's doing instead of this window's "needs root".
        if (svc is not null)
        {
            FanStatus = $"The ReTweak service controls the fans: {svc.Text}" + (svc.PowerCut ? " Power is cut." : "")
                        + (svc.SettingsFrom is null ? " It uses root's settings, not the ones here." : "");
            FanStatusBrush = svc.Severity > AlertSeverity.None ? Palette.For(svc.Severity) : svc.Mode == FanMode.Driver ? Palette.Muted : Palette.Ok;
            FanNeedsAdmin = false;
        }
        FanChanged?.Invoke();
    }

    private string _updateText = "";
    /// <summary>"Build 400 available" once a newer release is found (the header's button); empty otherwise.</summary>
    public string UpdateText { get => _updateText; private set => Set(ref _updateText, value); }
    /// <summary>That release's page on GitHub, where its installer is attached.</summary>
    public string? UpdateUrl { get; private set; }

    private async Task CheckForUpdate()
    {
        if (await UpdateCheck.CheckAsync() is not var (build, url) || url == UpdateUrl) return;
        UpdateUrl = url;
        UpdateText = $"Build {build} available";
        Diag.Info(DiagCategory.App, "update available", new { build, url });
        Notifications.ShowInfo($"ReTweak build {build} is available", "Open ReTweak and click \"Build " + build + " available\" to download the installer.");
    }

    private string _fanReason = "";
    /// <summary>Auto's reason for the activity it picked ("Why Gaming: RobloxPlayerBeta (game list) at 17% load"); empty otherwise.</summary>
    public string FanReason { get => _fanReason; private set => Set(ref _fanReason, value); }

    private string _fanModel = "";
    /// <summary>What the learned thermal model says the fans need, at this load, for the target and 5 °C above it; empty when off or not trusted yet.</summary>
    public string FanModel { get => _fanModel; private set => Set(ref _fanModel, value); }

    private string ModelText(GpuSnapshot s, ReTweak.Core.FanStatus st)
    {
        var o = _fan!.Options;
        // Auto's own target, on the scale it steers: worked out again here, it missed the core target used without a hotspot.
        if (o.Mode != FanMode.Smart || !o.SmartLearnedModel || !_fan.Thermal.Trusted || st.SmartTargetC is not double target
            || s.LoadFraction is not double load || !double.IsFinite(load)) return "";
        string Fan(double t) => _fan.Thermal.FanFor(load, t) switch
        {
            null => "?",
            > 100 => "more than full",
            double f when f <= _fan.Range.Min => $"minimum ({_fan.Range.Min}%)",
            double f => $"about {f:F0}%",
        };
        var acc = _control.ModelAccuracy;
        string accuracy = acc.MeanAbsC is double e && acc.BiasC is double b
            ? $" · off by {e:F1} °C on average over the last {acc.Count} steady minutes" + (Math.Abs(b) >= 0.5 ? $" (reads {(b > 0 ? "warm" : "cool")})" : "")
            : $" · accuracy after 5 steady minutes ({acc.Count} so far)";
        return $"Learned model: {Fan(target)} fan holds {target:F0} °C at this load · {Fan(target + 5)} at {target + 5:F0} °C" + accuracy;
    }

    public FanOptions FanOptions => _settings.Fans;
    /// <summary>Which sensors Auto can use: more with PawnIO (hotspot, its sensors, memory chips).</summary>
    private string _fanInputs = "";
    public string FanInputs { get => _fanInputs; private set => Set(ref _fanInputs, value); }
    private string _fanHelp = "";
    public string FanHelp { get => _fanHelp; private set => Set(ref _fanHelp, value); }
    /// <summary>Average reported fan speed (%), for the chart while the driver is in charge.</summary>
    private double? _fanPercent;

    private void OnFrame(ConnectorFrame f)
    {
        var o = AlertOptions;
        for (int i = 0; i < Pins.Count && i < f.Smoothed.Pins.Count; i++)
            Pins[i].Update(f.Smoothed.Pins[i], o);

        var r = f.Smoothed;
        var valid = r.Pins.Where(p => p.Valid).ToList();
        // No valid pin: "-", not 0 A and 0 W beside "bad read" pins.
        ConnectorAmps = valid.Count > 0 ? $"{r.TotalAmps:F1} A" : "-";
        ConnectorWatts = valid.Count > 0 ? $"{r.TotalWatts:F0} W" : "-";
        Spread = valid.Count >= 2 ? $"{(valid.Max(p => p.Volts) - valid.Min(p => p.Volts)) * 1000:F0} mV" : "-";
        Imbalance = valid.Count > 0 ? $"x{r.Imbalance:F2}" : "-";
        StatusChanged?.Invoke();

        // A frame with no valid pins would chart as 0 V / 0 W; leave a gap-free history instead.
        if (f.Raw.Pins.Any(p => p.Valid))
        {
            Push(PowerHistory, f.Raw.TotalWatts);
            Push(VoltHistory, f.Raw.MinVolts);
            HistoryChanged?.Invoke();
        }
    }

    private static void Push(List<(double T, double V)> list, double value, double span = HistorySeconds)
    {
        double now = Environment.TickCount64 / 1000.0;
        list.Add((now, value));
        int recent = list.FindIndex(p => p.T >= now - span); // never -1: the newest point is recent
        if (recent > 0) list.RemoveRange(0, recent);
    }

    private void OnAlert(Alert a) => OnAlert(a, notify: true);

    /// <summary>Shows an alert (logged already: this window's by the session, the service's by ShowServiceAlerts).</summary>
    private void OnAlert(Alert a, bool notify)
    {
        var vm = new AlertViewModel(a.Key, a.Title, a.Detail, Palette.For(a.Severity));
        var existing = Alerts.FirstOrDefault(x => x.Key == a.Key);
        if (existing is not null) Alerts[Alerts.IndexOf(existing)] = vm;
        else Alerts.Insert(0, vm);
        RefreshStatus();
        if (notify) AlertRaised?.Invoke(a);
    }

    private int? _serviceCap; // the Linux service's clock cap (undervolt or rated boost), from its status (shown with this window's own)

    // The service's alerts shown last, by key, with their severity: so each is raised once, again only if it gets worse.
    private Dictionary<string, AlertSeverity> _serviceAlerts = [];
    private IReadOnlyList<Alert> _serviceActive = [];

    /// <summary>
    /// Linux: the service's alerts (connector pins, read as root) into the dashboard and notifications, as if raised here.
    /// Keyed "service:" so they can't clash with this window's own.
    /// </summary>
    private void ShowServiceAlerts(IReadOnlyList<Alert> active)
    {
        var now = active.ToDictionary(a => "service:" + a.Key, a => a.Severity);
        _serviceActive = active; // before OnAlert: the status it refreshes reads this, and said "All clear" under a critical card
        foreach (var a in active)
            if (!_serviceAlerts.TryGetValue("service:" + a.Key, out var was) || was != a.Severity) // worse or better: the card's colour follows
            {
                var shown = a with { Key = "service:" + a.Key };
                GpuSession.LogRaised(shown);
                // Notified only when new or worse: a Critical easing to Warning toasted again, every 30 s on a flapping sensor (review).
                OnAlert(shown, notify: !_serviceAlerts.ContainsKey("service:" + a.Key) || a.Severity > was);
            }
        foreach (var key in _serviceAlerts.Keys.Except(now.Keys))
        {
            GpuSession.LogCleared(key);
            OnCleared(key);
        }
        _serviceAlerts = now;
    }

    private void OnCleared(string key)
    {
        var existing = Alerts.FirstOrDefault(x => x.Key == key);
        if (existing is not null) Alerts.Remove(existing);
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        // The Linux service's alerts count too: only it reads the connector pins (audit, 2026-11-01).
        var worst = _alerts.Active.Concat(_serviceActive).OrderByDescending(a => a.Severity).FirstOrDefault();
        Status = worst is null ? "All clear" : $"{worst.Severity}: {worst.Title}";
        StatusBrush = Palette.For(worst?.Severity ?? AlertSeverity.None);
        _worst = worst?.Severity ?? AlertSeverity.None;
        if (_control.EmergencyActive) // outranks any alert: ReTweak itself is holding the card back right now
        {
            Status = _control.EmergencyFailed ? "Emergency: couldn't lower power" : $"Emergency power cut · {_control.EmergencyWatts:F0} W";
            StatusBrush = Palette.Critical;
            _worst = AlertSeverity.Critical;
        }
        else if (_control.ConnectorCutActive) // held 60 s after the pins are normal again, so it can outlast its alert
        {
            Status = "Connector power cut";
            StatusBrush = Palette.Critical;
            _worst = AlertSeverity.Critical;
        }
        StatusChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_manualSave?.IsEnabled == true) // the Manual slider's last move, still waiting its 400 ms: saved, not lost
        {
            _manualSave.Stop();
            Change(s => s with { Fans = s.Fans with { FixedPercent = _manualPercent } });
        }
        _timer.Stop();
        _session.Dispose(); // power limit back after a cut, learned airflow saved, fans back to the driver; the sampler stopped
        _monitor.Dispose();
    }
}

/// <summary>
/// What <see cref="MainViewModel.Change"/> did: the settings now in force and, when something went wrong, why. Not in force
/// (<see cref="Refused"/>): the change broke a rule and nothing changed. In force but <see cref="NotSaved"/>: settings.json
/// can't be read or the save failed, so it holds until a restart.
/// </summary>
public sealed record SettingsChange(AppSettings Settings, string? Error, bool InForce)
{
    public string? NotSaved => InForce ? Error : null;
    public string? Refused => InForce ? null : Error;
}
