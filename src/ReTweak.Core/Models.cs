namespace ReTweak.Core;

/// <summary>One 12V pin of the 12V-2x6 / 12VHPWR connector.</summary>
public readonly record struct PinReading(int Pin, double Volts, double Amps, bool Valid)
{
    public double Watts => Valid ? Volts * Amps : 0;
}

/// <param name="PerPin">False when the sensor reads only the whole connector (<see cref="WholeConnector"/>).</param>
public sealed record ConnectorReading(IReadOnlyList<PinReading> Pins, bool PerPin = true)
{
    /// <summary>Spec limit for a 12V-2x6 power pin.</summary>
    public const double PinRatedAmps = 9.5;
    /// <summary>12V power pins on a 12V-2x6 / 12VHPWR connector (the ASUS chip reports each).</summary>
    public const int PinCount = 6;

    /// <summary>
    /// A sensor that reads only the whole connector (NVIDIA's power monitor): its current shared evenly over the pins, so the
    /// totals, the voltage and the average pin current hold, while balance and spread say nothing.
    /// </summary>
    public static ConnectorReading WholeConnector(double volts, double amps) =>
        new(Enumerable.Range(1, PinCount).Select(i => new PinReading(i, volts, amps / PinCount, true)).ToArray(), PerPin: false);

    /// <summary>Under load: spread and imbalance only mean something then (<see cref="AlertOptions.MinLoadAmpsForBalance"/>).</summary>
    public bool IsLoaded(double minLoadAmps) => TotalAmps >= minLoadAmps && Pins.Count(p => p.Valid) >= 2;

    public double TotalAmps => Pins.Where(p => p.Valid).Sum(p => p.Amps);
    public double TotalWatts => Pins.Sum(p => p.Watts);
    public double MinVolts => Pins.Where(p => p.Valid).Select(p => p.Volts).DefaultIfEmpty().Min();
    public double MaxAmps => Pins.Where(p => p.Valid).Select(p => p.Amps).DefaultIfEmpty().Max();

    /// <summary>Highest pin current relative to the average (1.0 = perfectly balanced).</summary>
    public double Imbalance
    {
        get
        {
            var valid = Pins.Where(p => p.Valid).ToList();
            double avg = valid.Count > 0 ? valid.Average(p => p.Amps) : 0;
            return avg > 0.5 ? MaxAmps / avg : 1.0; // ignore noise at idle
        }
    }
}

/// <summary>The one plausible range for a temperature read from a sensor: outside it, the sensor is absent or glitched.</summary>
public static class Plausible
{
    /// <summary>Above 0 °C and below 150 °C (no GPU sensor reads 0 or less on a running card, and 150 is past any limit).</summary>
    public static bool Celsius(double c) => c is > 0 and < 150;
    /// <summary>The core's: under 130 °C, like NVAPI's. The card shuts itself down well before, and NVML read 145 °C while a
    /// driver was being replaced, which raised a critical alert (log, 2026-12-19).</summary>
    public static bool CoreCelsius(double c) => Celsius(c) && c < 130;

    // While a driver update reloads it, NVML answered "success" with junk for ~15 s: 1,166,757 W, 251,721,853 % load,
    // 3,170,924 MHz, and Auto took them as real (log, 2026-11-24 21:02). No card draws 2 kW, and no clock reaches 20 GHz
    // (GDDR7's memory clock reads 15,001 MHz in NVML).
    /// <summary>A load from 0 to 100 %.</summary>
    public static bool Percent(uint p) => p <= 100;
    /// <summary>Power from 0 W to under 2,000 W.</summary>
    public static bool Watts(double w) => w is >= 0 and < 2000;
    /// <summary>A core or memory clock under 20,000 MHz.</summary>
    public static bool Mhz(uint mhz) => mhz < 20_000;
}

/// <summary>One ASUS board temperature sensor; <see cref="Celsius"/> is null when absent or implausible.</summary>
public readonly record struct BoardTemp(string Name, double? Celsius);

/// <summary>Power limits the driver allows for a card, in watts.</summary>
public sealed record PowerLimits(double MinW, double MaxW, double DefaultW);

public sealed record GpuInfo(int Index, string Name, uint PciBus, ushort DeviceId, ushort SubVendorId, ushort SubDeviceId)
{
    public bool IsAsus => SubVendorId == 0x1043;
}

public sealed record GpuSnapshot(
    DateTime Time,
    GpuInfo Gpu,
    uint? TemperatureC,
    uint? CoreClockMhz,
    uint? MemoryClockMhz,
    uint? GpuUtilization,
    uint? MemoryUtilization,
    double? PowerWatts,
    double? PowerLimitWatts,
    IReadOnlyList<uint> FanPercents,
    ulong? VramUsedBytes,
    ulong? VramTotalBytes,
    ConnectorReading? Connector,
    double? CoreTempPreciseC = null,
    double? MemoryTempC = null,
    IReadOnlyList<BoardTemp>? BoardTemps = null,
    string? MemoryTempSource = null,
    double? HotspotC = null,                      // RTX 50 hotspot, averaged over the last second (10 Hz)
    IReadOnlyList<double?>? ThermalChannels = null, // each GPU thermal channel, averaged the same way
    double? HotspotMaxC = null,                   // highest hotspot reading in the last second
    uint? DecoderUtilization = null,              // video decode engine load (%)
    uint? EncoderUtilization = null,              // video encode engine load (%)
    IReadOnlyList<int>? MemoryChipsC = null,       // each memory chip's temperature (PawnIO), when available
    double? HotspotSpreadC = null,                // hotspot minus the coolest die sensor, averaged over the last second
    double? PowerDefaultLimitWatts = null,        // the card's default power limit, whatever limit is set now
    ulong? ClockLimitReasons = null,              // why the clocks are held back now (ClockLimits.Describe)
    IReadOnlyList<uint>? FanRpms = null,          // each fan's measured speed (RPM)
    uint? PcieReplays = null,                     // PCIe link errors the card has retried since the driver loaded
    ulong? EnergyMillijoules = null,              // energy the card has used since the driver loaded
    IReadOnlyDictionary<int, uint>? ProgramLoads = null, // GPU share (SM %) per program (process id) since the last snapshot
    double? SlotAmps = null,                      // PCIe slot 12 V current (NVIDIA's power monitor, Windows)
    double? MonitorConnectorAmps = null)          // the 16-pin connector's current by NVIDIA's monitor, chip or not
{
    /// <summary>
    /// Power as a fraction of the card's default limit. Not of the current limit: Auto's learned airflow is per
    /// load, and a lowered power limit must not make the same watts look like more load.
    /// </summary>
    // A limit of 0 W would give infinity (and NaN load swings in the activity classifier): none then.
    public double? LoadFraction => (PowerDefaultLimitWatts ?? PowerLimitWatts) is double l && l > 0 ? PowerWatts / l : null;

    /// <summary>NVIDIA's die average (thermal channel #6), or null.</summary>
    public double? DieAverageC => ThermalChannels is { } c && c.Count > NvidiaHotspot.AverageChannel ? c[NvidiaHotspot.AverageChannel] : null;

    /// <summary>Best available core temperature: the precise sensor if present, else NVML's integer value.</summary>
    public double? CoreTempC => CoreTempPreciseC ?? TemperatureC;

    /// <summary>Hottest memory chip (PawnIO), or null.</summary>
    public int? MemoryChipMaxC => MemoryChipsC is { Count: > 0 } c ? c.Max() : null;

    /// <summary>Hottest VRM board sensor (ASUS), or null.</summary>
    public double? VrmMaxC => BoardTemps is { } b ? AsusPowerDetector.VrmSensors.Where(i => i < b.Count).Select(i => b[i].Celsius).Max() : null;
}
