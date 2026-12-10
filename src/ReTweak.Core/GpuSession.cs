namespace ReTweak.Core;

/// <summary>
/// One GPU's once-a-second loop, the same in the app and the CLI (--run, --alerts): the monitor's sample, the board power
/// for the connector sampler's frozen-chip check, the GPU alerts, then the control tick, always in that order. Owns the
/// connector sampler, the alert engine and the control, wired together, and logs every alert.
/// </summary>
public sealed class GpuSession : IDisposable
{
    private readonly GpuMonitor _monitor;
    public int Gpu { get; }
    /// <summary>Shared: connector frames (sampler thread) and GPU temperatures (the caller's tick).</summary>
    public AlertEngine Alerts { get; }
    /// <summary>The connector's pin sensor; null on cards without one.</summary>
    public ConnectorSampler? Sampler { get; }
    /// <summary>Fans, power and clocks; null for a session that only watches (<c>control: false</c>).</summary>
    public GpuControl? Control { get; }

    /// <summary>An alert appeared or got worse (after it's logged). On the sampler thread or the tick's.</summary>
    public event Action<Alert>? AlertRaised;
    /// <summary>An alert cleared (after it's logged), by key.</summary>
    public event Action<string>? AlertCleared;

    /// <param name="control">False to only watch (the CLI's --alerts): nothing is written to the card.</param>
    /// <param name="connectorLog">The connector's CSV log from the start, or null (<see cref="ConnectorSampler.SetLog"/> later).</param>
    public GpuSession(GpuMonitor monitor, int gpu, AlertOptions? alerts, bool control = true, CsvLogger? connectorLog = null)
    {
        _monitor = monitor;
        Gpu = gpu;
        Alerts = new AlertEngine(alerts);
        Alerts.Raised += a =>
        {
            LogRaised(a);
            AlertRaised?.Invoke(a);
        };
        Alerts.Cleared += key =>
        {
            LogCleared(key);
            AlertCleared?.Invoke(key);
        };
        if (monitor.HasConnectorSensor(gpu))
            Sampler = new ConnectorSampler(monitor, gpu, Alerts, log: connectorLog,
                                       // the wear trend is balance and spread between pins: nothing to follow without them
                                       wear: control && monitor.HasPerPinConnector(gpu) ? new ConnectorWear(monitor.Gpus[gpu].Name) : null);
        // ConnectorPowerCut acts on the connector's alerts: only with the sensor there.
        if (control) Control = new GpuControl(monitor, gpu) { Connector = Alerts }; // fan alerts too, on cards without the pin sensor
    }

    /// <summary>The one log line for an alert raised (or worse): Warn from a warning up, else Info.</summary>
    public static void LogRaised(Alert a) =>
        Diag.Write(a.Severity >= AlertSeverity.Warning ? DiagLevel.Warn : DiagLevel.Info, DiagCategory.Alert, "alert",
                   new { a.Key, severity = a.Severity.ToString(), a.Title, a.Detail, a.Since });

    /// <summary>The one log line for an alert cleared.</summary>
    public static void LogCleared(string key) => Diag.Info(DiagCategory.Alert, "alert cleared", new { key });

    /// <summary>Settings live: the alert thresholds and the control's.</summary>
    public void Apply(AppSettings settings)
    {
        Alerts.Options = settings.Alerts;
        Control?.Apply(settings);
    }

    /// <summary>Starts the connector sampler's thread. Last: started earlier, a throw in setup left it reading a disposed monitor (review).</summary>
    public void Start() => Sampler?.Start();

    /// <summary>One second: the sample (the connector without its pins: the sampler reads those), then the control's status (null with no fans or no control).</summary>
    public (GpuSnapshot Sample, FanStatus? Fan) Tick()
    {
        var s = _monitor.Sample(Gpu, includeConnector: false);
        if (Sampler is not null) Alerts.Connector.BoardWatts = s.PowerWatts; // idle or not, for a frozen-connector check
        Alerts.Gpu.Process(s);
        if (Sampler?.Latest is { PerPin: true } chip && s.MonitorConnectorAmps is double nvidia)
            Alerts.Connector.CrossCheck(chip.TotalAmps, nvidia);
        return (s, Control?.Tick(s));
    }

    /// <summary>
    /// A manual speed, or a power cut, would outlive ReTweak: undo both however the process ends, an unhandled exception
    /// included. Also without fans: the connector cut runs there too (review, 2026-11-03).
    /// </summary>
    public void ReleaseOnExit()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Control?.Dispose();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Control?.Dispose();
    }

    public void Dispose()
    {
        Control?.Dispose(); // power limit back after a cut, learned airflow saved, fans back to the driver
        Sampler?.Dispose();
    }
}
