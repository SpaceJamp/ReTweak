using ReTweak.Core.Interop;

namespace ReTweak.Core;

/// <summary>
/// Monitor for NVIDIA GPUs. General sensors come from NVML; ASUS cards
/// with a Power Detector chip additionally get per-pin connector readings, other 16-pin cards the whole connector from
/// NVIDIA's power monitor (Windows).
/// Everything is read-only except the fan setters, which <see cref="FanController"/> drives.
/// <see cref="Sample"/> and <see cref="ReadConnector"/> may run on different threads,
/// but each should only be called from one thread at a time.
/// </summary>
public sealed class GpuMonitor : IDisposable
{
    private sealed record Device(GpuInfo Info, nint Nvml, uint FanCount, AsusPowerDetector? Detector, NvidiaThermal? Thermal,
                                 HotspotSampler? Hotspot, HotspotAvailability HotspotState, string HotspotNote,
                                 PowerLimits? Limits, string ConnectorNote, (int Base, int Boost)? RatedClocks,
                                 NvidiaPowerMonitor? PowerMonitor);

    private readonly List<Device> _devices = [];
    private bool _disposed;

    public string DriverVersion { get; } = "?";
    public IReadOnlyList<GpuInfo> Gpus => _devices.Select(d => d.Info).ToList();

    /// <param name="usePawnIo">Read the RTX 50 hotspot through PawnIO on Windows (<see cref="AppSettings.UsePawnIo"/>).</param>
    public GpuMonitor(bool usePawnIo = false)
    {
        try
        {
            if (Nvml.Init() != Nvml.Success) throw new InvalidOperationException("NVML failed to initialise.");
        }
        catch (DllNotFoundException)
        {
            throw new InvalidOperationException("nvml.dll not found. Is an NVIDIA driver installed?");
        }

        try { DriverVersion = Nvml.GetDriverVersion(); Enumerate(usePawnIo); }
        catch
        {
            foreach (var d in _devices) d.Hotspot?.Dispose(); // stop sampler threads already started
            Nvml.Shutdown(); // don't leak the NVML init if enumeration fails
            throw;
        }
    }

    private void Enumerate(bool usePawnIo)
    {
        var nvapi = NvApi.TryLoad();
        var nvapiByBus = nvapi?.GpusByBus() ?? [];

        // Logged: a failed count left no GPUs and nothing said why (review, 2026-11-09).
        if (Nvml.DeviceGetCount(out uint count) is var countRc && countRc != Nvml.Success)
            Diag.Warn(DiagCategory.App, "couldn't count the GPUs", new { error = Nvml.ErrorString(countRc) });
        for (uint i = 0; i < count; i++)
        {
            if (Nvml.DeviceGetHandleByIndex(i, out var handle) != Nvml.Success) continue;
            if (Nvml.DeviceGetPciInfo(handle, out var pci) != Nvml.Success) pci = default;
            // The position in _devices, which every caller indexes by: NVML's index skipped one whose handle failed.
            var info = new GpuInfo(
                _devices.Count,
                Nvml.GetName(handle),
                pci.Bus,
                (ushort)(pci.PciDeviceId >> 16),
                (ushort)(pci.PciSubSystemId & 0xFFFF),
                (ushort)(pci.PciSubSystemId >> 16));

            if (Nvml.DeviceGetNumFans(handle, out uint fans) != Nvml.Success) fans = 0;

            // Only probe the I2C bus on ASUS boards: address 0x56 means nothing on other vendors' cards.
            AsusPowerDetector? detector = null;
            NvidiaPowerMonitor? powerMonitor = null;
            NvidiaThermal? thermal = null;
            HotspotSampler? hotspot = null;
            // Older cards report it through NVAPI, which is Windows-only.
            string hotspotNote = OperatingSystem.IsWindows() ? "Not reported by this card" : "Not read on Linux for this card";
            var hotspotState = HotspotAvailability.NotApplicable;
            uint? arch = Nvml.DeviceGetArchitecture(handle, out uint a) == Nvml.Success ? a : null;
            string connectorNote = info.IsAsus ? "ASUS connector chip not found" : "not an ASUS card";
            (int Base, int Boost)? rated = null; // NVAPI only (Windows): NVML says "not supported" on GeForce cards
            if (nvapi is not null && nvapiByBus.TryGetValue(pci.Bus, out var nvHandle))
            {
                if (info.IsAsus) detector = AsusPowerDetector.TryCreate(nvapi, nvHandle);
                // The slot, and the connector as a whole: what's read without the ASUS chip, and a second opinion with it.
                // RTX 50 only, like the thermal slots: the rail codes were matched on an RTX 5080, and another generation
                // could put an 8-pin rail on the slot's code (bug check, 2026-12-10).
                if (arch == Nvml.ArchBlackwell) powerMonitor = NvidiaPowerMonitor.TryCreate(nvapi, nvHandle);
                rated = nvapi.RatedCoreClocks(nvHandle);
                uint? nvmlCore = Nvml.DeviceGetTemperature(handle, 0, out uint c) == Nvml.Success ? c : null;
                if (arch is uint ar) thermal = NvidiaThermal.TryCreate(nvapi, nvHandle, ar, nvmlCore);
            }
            else if (OperatingSystem.IsLinux() && info.IsAsus)
            {
                detector = AsusPowerDetector.TryCreateLinux($"/sys/bus/pci/devices/{LinuxPciAddress(pci)}", out connectorNote);
                Diag.Info(DiagCategory.Connector, "connector sensor", new { gpu = info.Index, found = detector is not null, note = connectorNote });
            }
            if (detector is not null && OperatingSystem.IsWindows()) connectorNote = $"connector chip v{detector.Version:X}";
            else if (powerMonitor?.HasConnector == true) connectorNote = $"{connectorNote}; whole connector from NVIDIA's power monitor";
            // RTX 50 dropped the hotspot from the driver APIs; read the GPU register instead: through PawnIO on
            // Windows, a read-only mapping of BAR0 from sysfs on Linux.
            if (arch == Nvml.ArchBlackwell && OperatingSystem.IsWindows() && !usePawnIo)
                (hotspotState, hotspotNote) = (HotspotAvailability.TurnedOff, "Off: turn on PawnIO in Settings to read it");
            else if (arch == Nvml.ArchBlackwell && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
            {
                var reader = OperatingSystem.IsWindows()
                    ? NvidiaHotspot.TryCreate(pci.Bus, pci.Device, PciFunction(pci), out hotspotState, out string why)
                    : NvidiaHotspot.TryCreateLinux($"/sys/bus/pci/devices/{LinuxPciAddress(pci)}",
                                                   $"/sys/kernel/retweak_hotspot/{LinuxPciAddress(pci)}/channels", out hotspotState, out why);
                hotspot = reader is null ? null : new HotspotSampler(reader);
                hotspotNote = hotspot is null ? $"Unavailable: {why}"
                            : OperatingSystem.IsWindows() ? "from GPU register via PawnIO" : $"from GPU register ({reader!.Source})";
            }

            PowerLimits? limits = Nvml.DeviceGetPowerManagementLimitConstraints(handle, out uint minMw, out uint maxMw) == Nvml.Success
                                  && Nvml.DeviceGetPowerManagementDefaultLimit(handle, out uint defMw) == Nvml.Success && defMw > 0
                ? new PowerLimits(minMw / 1000.0, maxMw / 1000.0, defMw / 1000.0) : null;
            _devices.Add(new Device(info, handle, fans, detector, thermal, hotspot, hotspotState, hotspotNote, limits, connectorNote, rated, powerMonitor));
        }
    }

    /// <summary>The kernel's name for the GPU, e.g. "0000:01:00.0".</summary>
    private static string LinuxPciAddress(Nvml.PciInfo pci) => $"{pci.Domain:x4}:{pci.Bus:x2}:{pci.Device:x2}.{PciFunction(pci)}";

    /// <summary>"0000:01:00.0" -> 0. NVML's PCI struct has no separate function field.</summary>
    private static unsafe uint PciFunction(Nvml.PciInfo pci)
    {
        var id = System.Text.Encoding.ASCII.GetString(new ReadOnlySpan<byte>(pci.BusId, 32)).TrimEnd('\0');
        int dot = id.LastIndexOf('.');
        return dot >= 0 && uint.TryParse(id.AsSpan(dot + 1), System.Globalization.NumberStyles.HexNumber, null, out uint f) ? f : 0;
    }

    public bool HasHotspot(int gpuIndex) => _devices[gpuIndex].Hotspot is not null;

    /// <summary>Where the connector readings come from, or why there are none.</summary>
    public string ConnectorNote(int gpuIndex) => _devices[gpuIndex].ConnectorNote;

    /// <summary>The hotspot is averaged over this window; a fresh monitor needs this long for a full one.</summary>
    public static TimeSpan HotspotWindow => HotspotSampler.WindowLength;

    public HotspotAvailability HotspotState(int gpuIndex) => _devices[gpuIndex].HotspotState;

    /// <summary>Where the hotspot comes from, or why there isn't one (shown under the value).</summary>
    public string HotspotNote(int gpuIndex) => _devices[gpuIndex].HotspotNote;

    /// <summary>Any connector readings: per pin (ASUS chip) or the whole connector (NVIDIA's power monitor).</summary>
    public bool HasConnectorSensor(int gpuIndex) => _devices[gpuIndex].Detector is not null || _devices[gpuIndex].PowerMonitor?.HasConnector == true;

    /// <summary>Readings for each pin (the ASUS chip), not just the whole connector.</summary>
    public bool HasPerPinConnector(int gpuIndex) => _devices[gpuIndex].Detector is not null;

    /// <summary>True if a memory temperature is available (ASUS board sensors, or the chip sensor on Blackwell).</summary>
    public bool HasMemoryTemperature(int gpuIndex) =>
        _devices[gpuIndex].Detector is not null || _devices[gpuIndex].Thermal?.HasMemory == true;

    /// <summary>Connector-only read (fast path for high-rate sampling). Null if unsupported or the read failed.</summary>
    public ConnectorReading? ReadConnector(int gpuIndex)
    {
        var d = _devices[gpuIndex];
        if (!HasConnectorSensor(gpuIndex)) return null;
        using var timer = Diag.Time(d.Detector is not null ? "asus.i2c.pins" : "nvapi.power_monitor");
        var r = d.Detector is { } detector ? detector.Read() : d.PowerMonitor!.Read();
        if (r is null) timer.Fail("read failed");
        return r;
    }

    /// <param name="includeConnector">False when a <see cref="ConnectorSampler"/> already polls the connector.</param>
    public GpuSnapshot Sample(int gpuIndex, bool includeConnector = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var d = _devices[gpuIndex];
        var h = d.Nvml;

        static T? Get<T>(int rc, T value) where T : struct => rc == Nvml.Success ? value : null;
        // Times one NVML call for the diagnostic log and records a failing return code.
        static int Timed(string call, Func<int> nvml)
        {
            using var timer = Diag.Time(call);
            int rc = nvml();
            if (rc != Nvml.Success) timer.Fail(Nvml.ErrorString(rc));
            return rc;
        }

        uint t = 0, c = 0, m = 0, mw = 0, limitMw = 0;
        Nvml.Utilization util = default;
        Nvml.Memory vram = default;
        // Checked like every other sensor: just after a wake from sleep NVML read the core as 0 °C, and with NVAPI not
        // ready yet Auto steered on it (log, 2026-11-26 14:04).
        uint? temp = Get(Timed("nvml.temperature", () => Nvml.DeviceGetTemperature(h, 0, out t)), t) is uint tc && Plausible.CoreCelsius(tc) ? tc : null;
        uint? core = Get(Timed("nvml.clock.graphics", () => Nvml.DeviceGetClockInfo(h, Nvml.ClockType.Graphics, out c)), c) is uint cc && Plausible.Mhz(cc) ? cc : null;
        uint? mem = Get(Timed("nvml.clock.memory", () => Nvml.DeviceGetClockInfo(h, Nvml.ClockType.Memory, out m)), m) is uint mc && Plausible.Mhz(mc) ? mc : null;
        int utilRc = Timed("nvml.utilization", () => Nvml.DeviceGetUtilizationRates(h, out util));
        int powerRc = Timed("nvml.power", () => Nvml.DeviceGetPowerUsage(h, out mw));
        int limitRc = Timed("nvml.power_limit", () => Nvml.DeviceGetEnforcedPowerLimit(h, out limitMw));
        int vramRc = Timed("nvml.memory_info", () => Nvml.DeviceGetMemoryInfo(h, out vram));
        uint dec = 0, enc = 0;
        // Checked like the load: junk during a driver reload held Video or took Compute for up to a minute (bug check, 2026-12-07).
        uint? decoder = Get(Timed("nvml.decoder", () => Nvml.DeviceGetDecoderUtilization(h, out dec, out _)), dec) is uint dv && Plausible.Percent(dv) ? dv : null;
        uint? encoder = Get(Timed("nvml.encoder", () => Nvml.DeviceGetEncoderUtilization(h, out enc, out _)), enc) is uint ev && Plausible.Percent(ev) ? ev : null;
        ulong reasons = 0;
        ulong? limits = Get(Timed("nvml.clock_limits", () => Nvml.DeviceGetCurrentClocksEventReasons(h, out reasons)), reasons);

        var fans = new List<uint>();
        var rpms = new List<uint>();
        for (uint f = 0; f < d.FanCount; f++)
        {
            uint pct = 0, fan = f;
            if (Timed("nvml.fan_speed", () => Nvml.DeviceGetFanSpeed(h, fan, out pct)) == Nvml.Success) fans.Add(pct);
            var rpm = Nvml.FanSpeedInfo.For(f);
            if (Timed("nvml.fan_rpm", () => Nvml.DeviceGetFanSpeedRpm(h, ref rpm)) == Nvml.Success) rpms.Add(rpm.Rpm);
        }
        uint replays = 0;
        uint? pcieReplays = Get(Timed("nvml.pcie_replays", () => Nvml.DeviceGetPcieReplayCounter(h, out replays)), replays);
        ulong energy = 0;
        ulong? energyMj = Get(Timed("nvml.energy", () => Nvml.DeviceGetTotalEnergyConsumption(h, out energy)), energy);
        IReadOnlyDictionary<int, uint>? programs;
        using (Diag.Time("nvml.process_utilization")) programs = ProgramLoads(d);

        (double? corePrecise, double? memChip) = (null, null);
        if (d.Thermal is { } thermal)
        {
            using var timer = Diag.Time("nvapi.thermal_sensors");
            (corePrecise, memChip) = thermal.Read();
            if (corePrecise is null && memChip is null) timer.Fail("no reading");
        }

        // Memory temperature: on ASUS boards use the board sensors by the memory (what GPU Tweak III
        // shows); otherwise fall back to the memory chips' own sensor (reads ~10 °C higher).
        IReadOnlyList<BoardTemp>? board = null;
        if (d.Detector is { } detector)
        {
            using var timer = Diag.Time("asus.i2c.board_temps");
            board = detector.ReadBoardTemps();
            if (board is null) timer.Fail("read failed");
        }
        PowerRails? rails = null;
        if (d.PowerMonitor is { } pm)
        {
            using var timer = Diag.Time("nvapi.power_monitor");
            rails = pm.ReadRails();
            if (rails is null) timer.Fail("read failed");
        }
        var hotspot = d.Hotspot?.Summary(); // last second at 10 Hz; hotspot = channel #5, the max of sensors #1-#4
        double? memBoard = board is null ? null
            : new[] { board[AsusPowerDetector.MemorySensor1].Celsius, board[AsusPowerDetector.MemorySensor2].Celsius }.Max();
        double? memTemp = memBoard ?? memChip;
        string? memSource = memBoard is not null ? "ASUS board sensors" : memChip is not null ? "memory chip sensor" : null;

        var snapshot = new GpuSnapshot(
            DateTime.Now,
            d.Info,
            temp,
            core,
            mem,
            utilRc == Nvml.Success && Plausible.Percent(util.Gpu) ? util.Gpu : null,
            utilRc == Nvml.Success && Plausible.Percent(util.Memory) ? util.Memory : null,
            powerRc == Nvml.Success && Plausible.Watts(mw / 1000.0) ? mw / 1000.0 : null,
            limitRc == Nvml.Success && Plausible.Watts(limitMw / 1000.0) ? limitMw / 1000.0 : null,
            fans.Count == d.FanCount ? fans : [], // all or none, as the RPMs: a failed read would shift fan 2's % to fan 1
            vramRc == Nvml.Success ? vram.Used : null,
            vramRc == Nvml.Success ? vram.Total : null,
            !includeConnector ? null : d.Detector is not null ? ReadConnector(gpuIndex) : rails?.Connector,
            corePrecise,
            memTemp,
            board,
            memSource,
            hotspot?.AverageC,
            hotspot?.Channels,
            hotspot?.MaxC,
            decoder,
            encoder,
            d.Hotspot?.MemoryChips(),
            hotspot?.SpreadC,
            d.Limits?.DefaultW,
            limits,
            rpms.Count == d.FanCount && rpms.Count > 0 ? rpms : null, // all or none: a failed read would shift fan 2's RPM to fan 1
            pcieReplays,
            energyMj,
            programs,
            rails?.SlotAmps,
            rails?.Connector?.TotalAmps);
        if (Diag.IsOn(DiagLevel.Debug)) LogSnapshot(snapshot, hotspot?.Samples);
        return snapshot;
    }

    /// <summary>Every reading in one diagnostic line, so a log can be replayed against a problem.</summary>
    private static void LogSnapshot(GpuSnapshot s, int? hotspotSamples) => Diag.Debug(DiagCategory.Sensor, "snapshot", new
    {
        gpu = s.Gpu.Index,
        coreC = s.CoreTempC,
        coreNvmlC = s.TemperatureC,
        hotspotC = s.HotspotC,
        hotspotMaxC = s.HotspotMaxC,
        hotspotSamples,
        thermalChannelsC = s.ThermalChannels,
        hotspotSpreadC = s.HotspotSpreadC,
        dieAverageC = s.DieAverageC,
        memoryChipsC = s.MemoryChipsC,
        decoderPct = s.DecoderUtilization,
        encoderPct = s.EncoderUtilization,
        memoryC = s.MemoryTempC,
        memorySource = s.MemoryTempSource,
        board = s.BoardTemps?.Select(b => new { b.Name, b.Celsius }),
        coreMhz = s.CoreClockMhz,
        memMhz = s.MemoryClockMhz,
        clockLimits = s.ClockLimitReasons is ulong r ? ClockLimits.Describe(r) : null,
        loadPct = s.GpuUtilization,
        memLoadPct = s.MemoryUtilization,
        powerW = s.PowerWatts,
        powerLimitW = s.PowerLimitWatts,
        fansPct = s.FanPercents,
        fansRpm = s.FanRpms,
        pcieReplays = s.PcieReplays,
        energyMj = s.EnergyMillijoules,
        programs = s.ProgramLoads,
        vramUsedMiB = s.VramUsedBytes / 1048576,
    });

    public int FanCount(int gpuIndex) => (int)_devices[gpuIndex].FanCount;

    /// <summary>The power limits the driver allows, or null if the card doesn't report them.</summary>
    public PowerLimits? PowerLimits(int gpuIndex) => _devices[gpuIndex].Limits;
    /// <summary>The rated base and boost core clocks (MHz), or null where the driver won't say (Linux, older drivers).</summary>
    public (int Base, int Boost)? RatedCoreClocks(int gpuIndex) => _devices[gpuIndex].RatedClocks;

    /// <summary>
    /// Sets the power limit to <paramref name="percent"/> of the card's default (clamped to what the driver
    /// allows); 100 restores the default. Needs administrator rights.
    /// </summary>
    public CardWrite SetPowerLimitPercent(int gpuIndex, int percent, out double watts)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var d = _devices[gpuIndex];
        watts = 0;
        if (d.Limits is not { } l) return CardWrite.NotSupported("this card doesn't report its power limits");
        // Never above the default, whatever asks: the settings refuse more, and this is the one place a limit is written.
        // Max/Min, not Clamp: odd driver figures (a default under its minimum) made Clamp throw, and a throw here lost an
        // emergency cut. The driver's minimum wins, so 0 % is always the lowest it takes (review, 2026-11-03).
        watts = Math.Max(l.MinW, Math.Min(Math.Min(l.MaxW, l.DefaultW), l.DefaultW * Math.Min(percent, AppSettings.PowerLimitMaxPercent) / 100.0));
        using var timer = Diag.Time("nvml.set_power_limit");
        int rc = Nvml.DeviceSetPowerManagementLimit(d.Nvml, (uint)Math.Round(watts * 1000));
        if (rc != Nvml.Success) timer.Fail(Nvml.ErrorString(rc));
        return CardWrite.FromNvml(rc);
    }

    /// <summary>
    /// The card's fixed facts in one line: "VBIOS 98.03.3b.c0.70 · PCIe 5.0 x16 · Resizable BAR on · CUDA 13.5". A part the
    /// driver won't give is left out. Fixed facts only: the dashboard builds this once, and the link's current speed changes
    /// (it drops at idle to save power).
    /// </summary>
    public string Details(int gpuIndex)
    {
        var h = _devices[gpuIndex].Nvml;
        var parts = new List<string>();
        if (Nvml.GetVbiosVersion(h) is { } vbios) parts.Add($"VBIOS {vbios}");
        if (Nvml.DeviceGetMaxPcieLinkGeneration(h, out uint maxGen) == Nvml.Success
            && Nvml.DeviceGetMaxPcieLinkWidth(h, out uint maxWidth) == Nvml.Success)
        {
            string link = $"PCIe {maxGen}.0 x{maxWidth}";
            if (Nvml.DeviceGetGpuMaxPcieLinkGeneration(h, out uint cardGen) == Nvml.Success && cardGen > maxGen)
                link += $" (card supports {cardGen}.0; the slot doesn't)";
            parts.Add(link);
        }
        // Without Resizable BAR the CPU sees VRAM through a 256 MiB window. With it, BAR1 is larger: usually all of VRAM,
        // though some boards open less.
        if (Nvml.DeviceGetBar1MemoryInfo(h, out var bar1) == Nvml.Success)
            parts.Add(bar1.Total > 256UL << 20 ? "Resizable BAR on" : "Resizable BAR off");
        if (Nvml.SystemGetCudaDriverVersion(out int cuda) == Nvml.Success) parts.Add($"CUDA {cuda / 1000}.{cuda % 1000 / 10}");
        return string.Join("  ·  ", parts);
    }

    /// <summary>The core (or memory) clock offset at P0 and the range the driver allows (MHz), or null if not supported.</summary>
    public (int Offset, int Min, int Max)? ClockOffset(int gpuIndex, bool memory)
    {
        var info = Nvml.ClockOffset.For(memory ? Nvml.ClockType.Memory : Nvml.ClockType.Graphics);
        return Nvml.DeviceGetClockOffsets(_devices[gpuIndex].Nvml, ref info) == Nvml.Success
            ? (info.OffsetMhz, info.MinOffsetMhz, info.MaxOffsetMhz) : null;
    }

    /// <summary>
    /// "core -90 MHz (-1000 to +1000) · memory 0 MHz (-2000 to +6000)": the offsets now and the driver's ranges, as the CLI
    /// and Settings show them; null when the card can't set offsets.
    /// </summary>
    public string? ClockOffsetSummary(int gpuIndex)
    {
        static string Part(string name, (int Offset, int Min, int Max) c) => $"{name} {c.Offset:+0;-0;0} MHz ({c.Min} to +{c.Max})";
        return ClockOffset(gpuIndex, false) is { } core && ClockOffset(gpuIndex, true) is { } memory
            ? $"{Part("core", core)} · {Part("memory", memory)}" : null;
    }

    /// <summary>Sets the core (or memory) clock offset at P0 (MHz). Needs administrator rights.</summary>
    public CardWrite SetClockOffset(int gpuIndex, bool memory, int mhz)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var info = Nvml.ClockOffset.For(memory ? Nvml.ClockType.Memory : Nvml.ClockType.Graphics);
        info.OffsetMhz = mhz;
        using var timer = Diag.Time("nvml.set_clock_offset");
        int rc = Nvml.DeviceSetClockOffsets(_devices[gpuIndex].Nvml, ref info);
        if (rc != Nvml.Success) timer.Fail(Nvml.ErrorString(rc));
        return CardWrite.FromNvml(rc);
    }

    /// <summary>
    /// The core clocks the card supports at full memory clock: the lowest (its idle floor) and the highest (its stock
    /// maximum boost), in MHz; null if the driver won't say. 180-3090 on an RTX 5080 (driver 621.01).
    /// </summary>
    public unsafe (int Min, int Max)? CoreClockRange(int gpuIndex)
    {
        nint h = _devices[gpuIndex].Nvml;
        uint count = 0;
        int rc = Nvml.DeviceGetSupportedMemoryClocks(h, ref count, null);
        if (rc is not (Nvml.InsufficientSize or Nvml.Success) || count == 0) return null;
        var memory = new uint[count];
        fixed (uint* p = memory) rc = Nvml.DeviceGetSupportedMemoryClocks(h, ref count, p);
        if (rc != Nvml.Success || count == 0) return null;
        uint memoryTop = memory.Take((int)count).Max();
        count = 0;
        rc = Nvml.DeviceGetSupportedGraphicsClocks(h, memoryTop, ref count, null);
        if (rc is not (Nvml.InsufficientSize or Nvml.Success) || count == 0) return null;
        var core = new uint[count];
        fixed (uint* p = core) rc = Nvml.DeviceGetSupportedGraphicsClocks(h, memoryTop, ref count, p);
        if (rc != Nvml.Success || count == 0) return null;
        var list = core.Take((int)count).ToList();
        // The top boost can sit above the supported list's top; the cap never goes past either.
        int max = Nvml.DeviceGetMaxClockInfo(h, Nvml.ClockType.Graphics, out uint top) == Nvml.Success ? (int)Math.Min(top, list.Max()) : (int)list.Max();
        return ((int)list.Min(), max);
    }

    /// <summary>
    /// Caps the core clock at <paramref name="maxMhz"/> (the card's range floor to the cap), or removes the cap with null.
    /// Needs administrator rights.
    /// </summary>
    public CardWrite SetCoreClockCap(int gpuIndex, int minMhz, int? maxMhz)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var timer = Diag.Time("nvml.set_locked_clocks");
        nint h = _devices[gpuIndex].Nvml;
        int rc = maxMhz is int max ? Nvml.DeviceSetGpuLockedClocks(h, (uint)minMhz, (uint)max) : Nvml.DeviceResetGpuLockedClocks(h);
        if (rc != Nvml.Success) timer.Fail(Nvml.ErrorString(rc));
        return CardWrite.FromNvml(rc);
    }

    /// <summary>Lowest and highest manual fan speed the driver accepts (%), or null if unknown.</summary>
    public (int Min, int Max)? FanSpeedRange(int gpuIndex) =>
        Nvml.DeviceGetMinMaxFanSpeed(_devices[gpuIndex].Nvml, out uint min, out uint max) == Nvml.Success && max > min
            ? ((int)min, (int)max) : null;

    /// <summary>Speed the driver is currently driving fan <paramref name="fan"/> towards (%), or null.</summary>
    public int? FanTarget(int gpuIndex, int fan) =>
        Nvml.DeviceGetTargetFanSpeed(_devices[gpuIndex].Nvml, (uint)fan, out uint pct) == Nvml.Success ? (int)pct : null;

    /// <summary>
    /// Holds every fan at <paramref name="percent"/>. A failure leaves the fans already set at it: the caller hands them all
    /// back (<see cref="FanController"/> calls <see cref="RestoreAutoFans"/>).
    /// </summary>
    public CardWrite SetFanSpeed(int gpuIndex, int percent)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var d = _devices[gpuIndex];
        if (d.FanCount == 0) return CardWrite.NotSupported("this card reports no fans");
        for (uint f = 0; f < d.FanCount; f++)
        {
            using var timer = Diag.Time("nvml.set_fan_speed");
            if (Nvml.DeviceSetFanSpeed(d.Nvml, f, (uint)percent) is var rc && rc != Nvml.Success)
            {
                timer.Fail(Nvml.ErrorString(rc));
                return CardWrite.FromNvml(rc) with { Partial = f > 0 }; // fans before f are at the new speed
            }
        }
        return CardWrite.Ok;
    }

    /// <summary>Returns every fan to the driver's automatic curve.</summary>
    public CardWrite RestoreAutoFans(int gpuIndex)
    {
        if (_disposed) return CardWrite.Failed("monitor closed");
        var d = _devices[gpuIndex];
        return RestoreFans(d.Nvml, d.FanCount);
    }

    /// <summary>
    /// Every fan of one card back to the driver's curve, each tried even when one refuses: the first refusal, or Ok. Also the
    /// watchdog's (<see cref="FanWatchdog"/>), which has no monitor.
    /// </summary>
    internal static CardWrite RestoreFans(nint nvml, uint fanCount)
    {
        var result = CardWrite.Ok;
        for (uint f = 0; f < fanCount; f++) // try every fan even if one fails
        {
            using var timer = Diag.Time("nvml.restore_fan");
            if (Nvml.DeviceSetDefaultFanSpeed(nvml, f) is var rc && rc != Nvml.Success)
            {
                timer.Fail(Nvml.ErrorString(rc));
                if (result.IsOk) result = CardWrite.FromNvml(rc);
            }
        }
        return result;
    }

    private readonly Dictionary<nint, ulong> _programsSeen = []; // per GPU: the newest program sample read so far (µs)

    /// <summary>
    /// Each program's GPU share (SM %) since the last call, averaged over the driver's samples, by process id. Empty when
    /// no program used it; null when the driver can't tell. Read-only and works unelevated (RTX 5080, driver 621.01).
    /// </summary>
    private unsafe IReadOnlyDictionary<int, uint>? ProgramLoads(Device d)
    {
        _programsSeen.TryGetValue(d.Nvml, out ulong seen);
        uint count = 0;
        int rc = Nvml.DeviceGetProcessUtilization(d.Nvml, null, ref count, seen);
        if (rc == Nvml.NotFound) return new Dictionary<int, uint>();
        if (rc is not (Nvml.InsufficientSize or Nvml.Success) || count == 0) return null;
        var buf = new Nvml.ProcessSample[count];
        fixed (Nvml.ProcessSample* p = buf) rc = Nvml.DeviceGetProcessUtilization(d.Nvml, p, ref count, seen);
        if (rc == Nvml.NotFound) return new Dictionary<int, uint>();
        if (rc != Nvml.Success) return null;
        var samples = buf.Take((int)Math.Min(count, (uint)buf.Length)).ToList();
        if (samples.Count > 0) _programsSeen[d.Nvml] = samples.Max(s => s.TimeStamp);
        return samples.GroupBy(s => (int)s.Pid).ToDictionary(g => g.Key, g => (uint)Math.Round(g.Average(s => s.Sm)));
    }

    private readonly Dictionary<int, nint> _xidSets = []; // per GPU; 0 when the driver can't report Xid events

    /// <summary>
    /// The next driver error (Xid code) on this GPU, or null when none is waiting. Doesn't block. Linux only: NVML has
    /// no events on Windows, where the System event log is read instead (WindowsEventLog).
    /// </summary>
    public ulong? NextXid(int gpuIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_xidSets.TryGetValue(gpuIndex, out nint set))
        {
            set = 0;
            if (Nvml.EventSetCreate(out nint created) == Nvml.Success)
            {
                int rc = Nvml.DeviceRegisterEvents(_devices[gpuIndex].Nvml, Nvml.EventTypeXidCriticalError, created);
                if (rc == Nvml.Success) set = created;
                else
                {
                    Nvml.EventSetFree(created);
                    Diag.Info(DiagCategory.Driver, "driver error events unavailable", new { error = Nvml.ErrorString(rc) });
                }
            }
            _xidSets[gpuIndex] = set;
        }
        return set != 0 && Nvml.EventSetWait(set, out var data, 0) == Nvml.Success
               && (data.EventType & Nvml.EventTypeXidCriticalError) != 0 ? data.EventData_ : null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var set in _xidSets.Values.Where(s => s != 0)) Nvml.EventSetFree(set);
        foreach (var d in _devices) d.Hotspot?.Dispose();
        Nvml.Shutdown();
    }
}

public enum CardWriteResult { Ok, NoPermission, NotSupported, Failed }

/// <summary>What a write to the card did. <see cref="Text"/> is for display; <see cref="Result"/> decides what happens next.</summary>
public readonly record struct CardWrite(CardWriteResult Result, string? Text, bool Partial = false)
{
    public static readonly CardWrite Ok = new(CardWriteResult.Ok, null);
    public bool IsOk => Result == CardWriteResult.Ok;
    public static CardWrite Denied(string text) => new(CardWriteResult.NoPermission, text);
    public static CardWrite NotSupported(string text) => new(CardWriteResult.NotSupported, text);
    public static CardWrite Failed(string text) => new(CardWriteResult.Failed, text);

    /// <summary>An NVML return code as a result; the text is NVML's own sentence for it.</summary>
    internal static CardWrite FromNvml(int rc) => rc switch
    {
        Nvml.Success => Ok,
        Nvml.NoPermission => Denied(Nvml.ErrorString(rc)),
        Nvml.NotSupported => NotSupported(Nvml.ErrorString(rc)),
        _ => Failed(Nvml.ErrorString(rc)),
    };
}
