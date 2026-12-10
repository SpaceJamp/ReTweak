using System.Runtime.InteropServices;

namespace ReTweak.Core.Interop;

/// <summary>
/// The small slice of NVAPI needed for I2C reads. Functions are resolved by ID
/// through nvapi_QueryInterface, the same way GPU Tweak III does it.
/// </summary>
internal sealed unsafe class NvApi
{
    private const uint IdInitialize = 0x0150E828;
    private const uint IdEnumPhysicalGpus = 0xE5AC921F;
    private const uint IdGetBusId = 0x1BE0B8E5;
    private const uint IdI2CReadEx = 0x4D7B0709;
    private const uint IdThermalGetSensors = 0x65FE3AAD; // undocumented; used by HWiNFO / LibreHardwareMonitor
    private const uint IdGetAllClockFrequencies = 0xDCB616C3;
    private const uint IdPowerMonitorGetInfo = 0xC12EB19E;   // undocumented; how HWMonitor 1.68 reads the input rails
    private const uint IdPowerMonitorGetStatus = 0xF40238EF; // undocumented, same

    /// <summary>Slot value the driver returns for "no sensor here" (255 °C in 1/256 °C units).</summary>
    public const int NoThermalSensor = 0xFF00;

    public enum I2CSpeed : uint { Default = 0, Khz3 = 1, Khz10 = 2, Khz33 = 3, Khz100 = 4, Khz200 = 5, Khz400 = 6 }

    [StructLayout(LayoutKind.Sequential)]
    private struct I2CInfoV3
    {
        public uint Version;
        public uint DisplayMask;
        public byte IsDdcPort;
        public byte DevAddress;     // 8-bit form (7-bit address << 1)
        public byte* RegAddress;
        public uint RegAddrSize;
        public byte* Data;
        public uint DataSize;
        public uint SpeedDeprecated;
        public I2CSpeed SpeedKhz;
        public byte PortId;
        public uint IsPortIdSet;
    }

    private readonly delegate* unmanaged[Cdecl]<nint*, uint*, int> _enumGpus;
    private readonly delegate* unmanaged[Cdecl]<nint, uint*, int> _getBusId;
    private readonly delegate* unmanaged[Cdecl]<nint, I2CInfoV3*, uint*, int> _i2cReadEx;
    private readonly delegate* unmanaged[Cdecl]<nint, ThermalSensors*, int> _thermalGetSensors; // null if unavailable
    private readonly delegate* unmanaged[Cdecl]<nint, ClockFrequencies*, int> _getClocks;          // null if unavailable
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, int> _powerMonitorInfo, _powerMonitorStatus; // null if unavailable

    /// <summary>NV_GPU_CLOCK_FREQUENCIES_V2: the clock type asked for, then 32 domains of (present flag, kHz).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ClockFrequencies
    {
        public uint Version;
        public uint ClockType;       // 0 current, 1 base, 2 boost (low 4 bits)
        public fixed uint Domain[64]; // per domain: bit 0 present, then the frequency in kHz; 0 graphics, 4 memory
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThermalSensors
    {
        public uint Version;
        public uint Mask;
        public fixed int Reserved[8];
        public fixed int Temp[32]; // 1/256 °C
    }

    private NvApi(nint lib)
    {
        var qi = (delegate* unmanaged[Cdecl]<uint, nint>)NativeLibrary.GetExport(lib, "nvapi_QueryInterface");
        nint Resolve(uint id) => qi(id) is var p && p != 0 ? p : throw new NvApiException($"NVAPI function 0x{id:X8} unavailable");

        var init = (delegate* unmanaged[Cdecl]<int>)Resolve(IdInitialize);
        if (init() is var rc && rc != 0) throw new NvApiException($"NvAPI_Initialize failed ({rc})");
        _enumGpus = (delegate* unmanaged[Cdecl]<nint*, uint*, int>)Resolve(IdEnumPhysicalGpus);
        _getBusId = (delegate* unmanaged[Cdecl]<nint, uint*, int>)Resolve(IdGetBusId);
        _i2cReadEx = (delegate* unmanaged[Cdecl]<nint, I2CInfoV3*, uint*, int>)Resolve(IdI2CReadEx);
        _thermalGetSensors = (delegate* unmanaged[Cdecl]<nint, ThermalSensors*, int>)qi(IdThermalGetSensors); // optional
        _getClocks = (delegate* unmanaged[Cdecl]<nint, ClockFrequencies*, int>)qi(IdGetAllClockFrequencies); // optional
        _powerMonitorInfo = (delegate* unmanaged[Cdecl]<nint, byte*, int>)qi(IdPowerMonitorGetInfo);       // optional
        _powerMonitorStatus = (delegate* unmanaged[Cdecl]<nint, byte*, int>)qi(IdPowerMonitorGetStatus);   // optional
    }

    /// <summary>
    /// Widest sensor mask (1..32 bits) the driver accepts for this GPU, or 0 if the call
    /// is unavailable. Probe once; the answer doesn't change while the driver is loaded.
    /// </summary>
    public int ProbeThermalSensorCount(nint gpu)
    {
        if (_thermalGetSensors == null) return 0;
        Span<int> temps = stackalloc int[32];
        for (int bits = 32; bits > 0; bits--)
            if (ReadThermalSensors(gpu, bits, temps)) return bits;
        return 0;
    }

    /// <summary>Reads <paramref name="count"/> sensor slots in 1/256 °C into <paramref name="temps"/>.</summary>
    public bool ReadThermalSensors(nint gpu, int count, Span<int> temps)
    {
        if (_thermalGetSensors == null || count is < 1 or > 32) return false;
        var t = new ThermalSensors
        {
            Version = (uint)sizeof(ThermalSensors) | (2u << 16),
            Mask = count == 32 ? uint.MaxValue : (1u << count) - 1,
        };
        if (_thermalGetSensors(gpu, &t) != 0) return false;
        for (int i = 0; i < count && i < temps.Length; i++) temps[i] = t.Temp[i];
        return true;
    }

    /// <summary>
    /// The card's rated core clocks in MHz, as its maker sets them in the VBIOS: (base, boost), what GPU Tweak III and
    /// GPU-Z show. 2295 and 2760 on an ASUS ROG Astral RTX 5080 OC (driver 621.01). Null if the driver won't say.
    /// </summary>
    public (int Base, int Boost)? RatedCoreClocks(nint gpu)
    {
        if (_getClocks == null) return null;
        int? Core(uint type)
        {
            var c = new ClockFrequencies { Version = (uint)sizeof(ClockFrequencies) | (2u << 16), ClockType = type };
            return _getClocks(gpu, &c) == 0 && (c.Domain[0] & 1) != 0 && c.Domain[1] > 0 ? (int)(c.Domain[1] / 1000) : null;
        }
        return Core(1) is int b && Core(2) is int boost ? (b, boost) : null;
    }

    /// <summary>
    /// The power monitor's layout (<paramref name="status"/> false) or readings (true) into <paramref name="buffer"/>, whose
    /// first bytes the caller fills (version, and the channel mask for readings). False if unavailable or refused.
    /// </summary>
    public bool PowerMonitor(nint gpu, bool status, Span<byte> buffer)
    {
        var call = status ? _powerMonitorStatus : _powerMonitorInfo;
        if (call == null) return false;
        fixed (byte* b = buffer) return call(gpu, b) == 0;
    }

    /// <summary>Loads NVAPI, or returns null when no NVIDIA driver is present.</summary>
    public static NvApi? TryLoad()
    {
        string name = Environment.Is64BitProcess ? "nvapi64.dll" : "nvapi.dll";
        // System32 only (the driver installs it there): never a copy planted next to an elevated ReTweak.
        if (!NativeLibrary.TryLoad(name, typeof(NvApi).Assembly, DllImportSearchPath.System32, out var lib)) return null;
        try { return new NvApi(lib); }
        catch (NvApiException) { return null; }
    }

    /// <summary>Physical GPU handles keyed by PCI bus number.</summary>
    public Dictionary<uint, nint> GpusByBus()
    {
        var handles = stackalloc nint[64];
        uint count;
        if (_enumGpus(handles, &count) != 0) return [];
        var result = new Dictionary<uint, nint>();
        for (int i = 0; i < count; i++)
        {
            uint bus;
            if (_getBusId(handles[i], &bus) == 0) result[bus] = handles[i];
        }
        return result;
    }

    /// <summary>Reads <paramref name="buffer"/>.Length bytes starting at a 1-byte register.</summary>
    public int I2CRead(nint gpu, byte port, byte devAddress8, byte register, Span<byte> buffer)
    {
        byte reg = register;
        fixed (byte* data = buffer)
        {
            var info = new I2CInfoV3
            {
                Version = (uint)sizeof(I2CInfoV3) | (3u << 16),
                DevAddress = devAddress8,
                RegAddress = &reg,
                RegAddrSize = 1,
                Data = data,
                DataSize = (uint)buffer.Length,
                SpeedDeprecated = 0xFFFF,
                SpeedKhz = I2CSpeed.Khz100,
                PortId = port,
                IsPortIdSet = 1,
            };
            uint unknown = 1; // matches GPU Tweak III
            return _i2cReadEx(gpu, &info, &unknown);
        }
    }
}

public sealed class NvApiException(string message) : Exception(message);
