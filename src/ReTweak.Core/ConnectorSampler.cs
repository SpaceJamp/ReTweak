using System.Diagnostics;

namespace ReTweak.Core;

/// <summary>
/// A new frame from the connector sensor, with raw and smoothed values.
/// <paramref name="Uptime"/> is monotonic (unaffected by clock changes) and is what
/// timing logic uses; <paramref name="Time"/> is wall-clock time for display/logs.
/// </summary>
public sealed record ConnectorFrame(DateTime Time, TimeSpan Uptime, ConnectorReading Raw, ConnectorReading Smoothed);

/// <summary>
/// Polls the connector sensor on a background thread. The ASUS chip publishes new
/// values every ~600 ms; polling at 100 ms picks each one up within 100 ms
/// while using ~4% of the I2C bus. Duplicate reads are dropped, so
/// subscribers and the alert engine see each frame exactly once.
/// </summary>
public sealed class ConnectorSampler : IDisposable
{
    private readonly GpuMonitor _monitor;
    private readonly int _gpuIndex;
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);
    /// <summary>EMA weight for new frames: 0.3 averages over ~3 frames (~0.6 s).</summary>
    private const double Smoothing = 0.3;
    private readonly Thread _thread;
    private readonly CancellationTokenSource _cts = new();
    private CsvLogger? _log;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private ConnectorReading? _lastRaw;
    private long _lastReadMs = long.MinValue; // last read that answered, new frame or not
    private TimeSpan _lastChange, _lastFrameAt;
    private readonly double?[] _emaVolts = new double?[ConnectorReading.PinCount], _emaAmps = new double?[ConnectorReading.PinCount];
    private readonly ConnectorMinute _minute = new();
    private readonly ConnectorWear? _wear;

    public AlertEngine Alerts { get; }

    /// <summary>
    /// The chip's pace. The alerts count frames (critical after 2) and are tuned for one every ~600 ms; NVIDIA's monitor
    /// reads something new at every 100 ms poll, which made critical 0.2 s of a spike and the log 6 times longer (bug check,
    /// 2026-12-10). Whole-connector readings are taken at most this often.
    /// </summary>
    public static readonly TimeSpan WholeConnectorFrame = TimeSpan.FromMilliseconds(600);

    /// <summary>A whole-connector reading too soon after the last frame, to drop (<see cref="WholeConnectorFrame"/>).</summary>
    public static bool TooSoon(ConnectorReading raw, ConnectorReading? last, TimeSpan sinceLastFrame) =>
        !raw.PerPin && last is not null && sinceLastFrame < WholeConnectorFrame;

    /// <summary>The last frame, while reads still answer (within 2 s); null otherwise. Any thread.</summary>
    public ConnectorReading? Latest =>
        _clock.ElapsedMilliseconds - Interlocked.Read(ref _lastReadMs) <= 2000 ? Volatile.Read(ref _lastRaw) : null;

    /// <summary>Starts or stops CSV logging at runtime. The previous logger is closed.</summary>
    public void SetLog(CsvLogger? log) => Interlocked.Exchange(ref _log, log)?.Dispose();

    /// <summary>
    /// Ends the log that failed, and only that one: a write to the old log, disposed as logging was turned on again, threw
    /// and the catch ended the new log too, so logging stopped without a word (review, 2026-11-19). Public for the simulation.
    /// </summary>
    public static void DropFailedLog(ref CsvLogger? current, CsvLogger failed)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref current, null, failed), failed)) failed.Dispose();
    }

    /// <summary>File currently being logged to, or null.</summary>
    public string? LogPath => Volatile.Read(ref _log)?.Path;

    /// <summary>Raised on the sampler thread for every new frame.</summary>
    public event Action<ConnectorFrame>? FrameReceived;

    /// <summary>Raised on the sampler thread if a subscriber or the logger throws. Monitoring continues.</summary>
    public event Action<Exception>? Error;

    /// <param name="wear">The connector's weeks-long trend, kept for this card: only the session controlling it, so a second
    /// copy watching (the CLI's --alerts) doesn't write the file over.</param>
    public ConnectorSampler(GpuMonitor monitor, int gpuIndex, AlertEngine? alerts = null, CsvLogger? log = null, ConnectorWear? wear = null)
    {
        if (!monitor.HasConnectorSensor(gpuIndex))
            throw new InvalidOperationException("This GPU has no connector sensor.");
        _monitor = monitor;
        _gpuIndex = gpuIndex;
        _log = log;
        _wear = wear;
        Alerts = alerts ?? new AlertEngine();
        _thread = new Thread(Run) { IsBackground = true, Name = "ConnectorSampler", Priority = ThreadPriority.AboveNormal };
    }

    /// <summary>Starts reading; a wear warning from earlier days shows from the start, not at the first loaded minute.</summary>
    public void Start()
    {
        if (_wear is not null) Alerts.Connector.Wear(_wear.Check(DateOnly.FromDateTime(DateTime.Now)));
        _thread.Start();
    }

    private void Run()
    {
        var token = _cts.Token;
        var next = _clock.Elapsed; // monotonic: wall-clock jumps can't stall or burst the loop
        while (!token.IsCancellationRequested)
        {
            // A safety monitor must not die because a subscriber, the logger or a read threw.
            try { Tick(); }
            catch (Exception ex)
            {
                Diag.Error(DiagCategory.Connector, "connector sampler tick threw", ex);
                try { Error?.Invoke(ex); } catch { }
            }

            next += Interval;
            var wait = next - _clock.Elapsed;
            if (wait > TimeSpan.Zero) token.WaitHandle.WaitOne(wait);
            else next = _clock.Elapsed; // fell behind; don't burst to catch up
        }
    }

    private void Tick()
    {
        var uptime = _clock.Elapsed;
        var raw = _monitor.ReadConnector(_gpuIndex);

        if (raw is null)
        {
            Diag.Warn(DiagCategory.Connector, "connector read failed");
            Alerts.Connector.ReadFailed();
            return;
        }
        Interlocked.Exchange(ref _lastReadMs, (long)uptime.TotalMilliseconds);
        if (TooSoon(raw, _lastRaw, uptime - _lastChange)) return;
        if (_lastRaw is not null && raw.Pins.SequenceEqual(_lastRaw.Pins))
        {
            // Reads succeed but the chip hasn't published anything new.
            // A chip at idle repeats itself: an RTX 5080 showed gaps of 10-24 s under 120 W, 66 against 1 under load (logs, 2026-11-05).
            Alerts.Connector.NoNewData(uptime - _lastChange, _lastRaw.TotalAmps); // ConnectorAlerts.Frozen decides
            return;
        }

        _lastRaw = raw;
        _lastChange = uptime;
        var frame = new ConnectorFrame(DateTime.Now, uptime, raw, Smooth(raw));
        if (Diag.IsOn(DiagLevel.Debug))
            Diag.Debug(DiagCategory.Connector, "frame", new
            {
                pins = raw.Pins.Select(p => new { p.Pin, v = Math.Round(p.Volts, 3), a = Math.Round(p.Amps, 3), p.Valid }),
                totalW = Math.Round(raw.TotalWatts, 1),
                imbalance = Math.Round(raw.Imbalance, 3),
                sincePreviousMs = Math.Round((uptime - _lastFrameAt).TotalMilliseconds),
            });
        _lastFrameAt = uptime;
        if (_minute.Add(frame, Alerts.Options.MinLoadAmpsForBalance) is { } summary)
        {
            Diag.Info(DiagCategory.Connector, "connector minute", summary);
            var today = DateOnly.FromDateTime(frame.Time);
            if (_wear?.Add(summary, today) == true) Alerts.Connector.Wear(_wear.Check(today));
        }
        Alerts.Connector.Process(frame);
        // A full disk ends the log, not the live readings.
        var log = Volatile.Read(ref _log);
        try { log?.Write(frame); }
        catch (Exception ex)
        {
            Diag.Warn(DiagCategory.Connector, "connector log stopped", new { ex.Message });
            DropFailedLog(ref _log, log!);
        }
        FrameReceived?.Invoke(frame);
    }

    private ConnectorReading Smooth(ConnectorReading raw)
    {
        var pins = new PinReading[raw.Pins.Count];
        for (int i = 0; i < pins.Length; i++)
        {
            var p = raw.Pins[i];
            if (p.Valid && i < _emaVolts.Length)
            {
                // Seed from the first *valid* value so a glitched first frame can't poison the average.
                _emaVolts[i] = _emaVolts[i] is double v ? v + Smoothing * (p.Volts - v) : p.Volts;
                _emaAmps[i] = _emaAmps[i] is double a ? a + Smoothing * (p.Amps - a) : p.Amps;
            }
            bool have = i < _emaVolts.Length && _emaVolts[i].HasValue;
            pins[i] = new PinReading(p.Pin, _emaVolts[i] ?? 0, _emaAmps[i] ?? 0, p.Valid && have);
        }
        return raw with { Pins = pins };
    }

    public void Dispose()
    {
        _cts.Cancel();
        if (_thread.IsAlive && !_thread.Join(TimeSpan.FromSeconds(2)))
            return; // still inside a driver call; let the background thread finish on its own
        _cts.Dispose();
        SetLog(null);
        _wear?.Save(); // after the thread: it adds to the days
    }
}
