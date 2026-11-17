using System.Runtime.InteropServices;
using System.Text;

namespace ReTweak.Core.Interop;

/// <summary>
/// Minimal NVML bindings. nvml.dll ships with every NVIDIA driver (System32).
/// Only documented calls are used here; all are read-only except the fan, power-limit and clock-offset setters.
/// </summary>
internal static partial class Nvml
{
    private const string Lib = "nvml.dll";

    // Linux ships the same library as libnvidia-ml.so.1; map the Windows name to it so the bindings work unchanged.
    // Runs before the first NVML call (and only once, as SetDllImportResolver requires).
    static Nvml() =>
        NativeLibrary.SetDllImportResolver(typeof(Nvml).Assembly, (name, assembly, path) =>
            name == Lib && OperatingSystem.IsLinux() ? NativeLibrary.Load("libnvidia-ml.so.1") : 0);

    public const int Success = 0;
    public const int NotSupported = 3;

    public enum ClockType : uint { Graphics = 0, Sm = 1, Memory = 2, Video = 3 }

    [StructLayout(LayoutKind.Sequential)]
    public struct Utilization { public uint Gpu; public uint Memory; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Memory { public ulong Total; public ulong Free; public ulong Used; }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct PciInfo
    {
        public fixed byte BusIdLegacy[16];
        public uint Domain;
        public uint Bus;
        public uint Device;
        public uint PciDeviceId;     // (device << 16) | vendor
        public uint PciSubSystemId;  // (subsystem << 16) | subvendor
        public fixed byte BusId[32];
    }

    [LibraryImport(Lib, EntryPoint = "nvmlInit_v2")]
    public static partial int Init();

    [LibraryImport(Lib, EntryPoint = "nvmlShutdown")]
    public static partial int Shutdown();

    [LibraryImport(Lib, EntryPoint = "nvmlSystemGetDriverVersion")]
    private static unsafe partial int SystemGetDriverVersion(byte* buf, uint len);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetCount_v2")]
    public static partial int DeviceGetCount(out uint count);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    public static partial int DeviceGetHandleByIndex(uint index, out nint device);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetName")]
    private static unsafe partial int DeviceGetName(nint device, byte* buf, uint len);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetPciInfo_v3")]
    public static partial int DeviceGetPciInfo(nint device, out PciInfo pci);

    /// <summary>nvmlDeviceArchitecture_t values used here.</summary>
    public const uint ArchBlackwell = 10;

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetArchitecture")]
    public static partial int DeviceGetArchitecture(nint device, out uint arch);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetTemperature")]
    public static partial int DeviceGetTemperature(nint device, uint sensor, out uint celsius);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetClockInfo")]
    public static partial int DeviceGetClockInfo(nint device, ClockType type, out uint mhz);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetUtilizationRates")]
    public static partial int DeviceGetUtilizationRates(nint device, out Utilization util);

    /// <summary>Video decode engine load (%); a video playing shows here, not in GPU load.</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetDecoderUtilization")]
    public static partial int DeviceGetDecoderUtilization(nint device, out uint percent, out uint samplingPeriodUs);

    /// <summary>Video encode engine load (%): streaming, recording, transcoding.</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetEncoderUtilization")]
    public static partial int DeviceGetEncoderUtilization(nint device, out uint percent, out uint samplingPeriodUs);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetMemoryInfo")]
    public static partial int DeviceGetMemoryInfo(nint device, out Memory mem);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetPowerUsage")]
    public static partial int DeviceGetPowerUsage(nint device, out uint milliwatts);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetEnforcedPowerLimit")]
    public static partial int DeviceGetEnforcedPowerLimit(nint device, out uint milliwatts);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetPowerManagementLimitConstraints")]
    public static partial int DeviceGetPowerManagementLimitConstraints(nint device, out uint minMilliwatts, out uint maxMilliwatts);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetPowerManagementDefaultLimit")]
    public static partial int DeviceGetPowerManagementDefaultLimit(nint device, out uint milliwatts);

    /// <summary>Needs administrator rights. Lasts until the driver reloads (a reboot).</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlDeviceSetPowerManagementLimit")]
    public static partial int DeviceSetPowerManagementLimit(nint device, uint milliwatts);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetNumFans")]
    public static partial int DeviceGetNumFans(nint device, out uint count);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetFanSpeed_v2")]
    public static partial int DeviceGetFanSpeed(nint device, uint fan, out uint percent);

    // Fan control: the only calls that write to the GPU. Setting a speed needs administrator rights.
    public const int NoPermission = 4;

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetMinMaxFanSpeed")]
    public static partial int DeviceGetMinMaxFanSpeed(nint device, out uint min, out uint max);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetTargetFanSpeed")]
    public static partial int DeviceGetTargetFanSpeed(nint device, uint fan, out uint percent);

    /// <summary>Takes the fan off the driver's automatic control and holds it at <paramref name="percent"/>.</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlDeviceSetFanSpeed_v2")]
    public static partial int DeviceSetFanSpeed(nint device, uint fan, uint percent);

    /// <summary>Hands the fan back to the driver's (and the card's VBIOS) automatic curve.</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlDeviceSetDefaultFanSpeed_v2")]
    public static partial int DeviceSetDefaultFanSpeed(nint device, uint fan);

    /// <summary>Why the clocks are below their maximum right now: a bitmask of nvmlClocksEventReason* (see ClockLimits).</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetCurrentClocksEventReasons")]
    public static partial int DeviceGetCurrentClocksEventReasons(nint device, out ulong reasons);

    /// <summary>nvmlFanSpeedInfo_v1_t: in, the fan; out, its measured speed in RPM.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FanSpeedInfo
    {
        public uint Version, Fan, Rpm;
        public static FanSpeedInfo For(uint fan) =>
            new() { Version = (uint)Marshal.SizeOf<FanSpeedInfo>() | (1u << 24), Fan = fan }; // NVML_STRUCT_VERSION(FanSpeedInfo, 1)
    }

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetFanSpeedRPM")]
    public static partial int DeviceGetFanSpeedRpm(nint device, ref FanSpeedInfo info);

    /// <summary>PCIe transfers the card had to retry since the driver loaded: a rising count points at the slot, riser or seating.</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetPcieReplayCounter")]
    public static partial int DeviceGetPcieReplayCounter(nint device, out uint count);

    /// <summary>Energy the card has used since the driver loaded (millijoules).</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetTotalEnergyConsumption")]
    public static partial int DeviceGetTotalEnergyConsumption(nint device, out ulong millijoules);

    /// <summary>nvmlProcessUtilizationSample_t: one program's share of the GPU over one of the driver's sample periods.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessSample { public uint Pid; public ulong TimeStamp; public uint Sm, Mem, Enc, Dec; }

    public const int NotFound = 6, InsufficientSize = 7;

    /// <summary>
    /// Programs using the GPU, one sample per program per driver sample period newer than <paramref name="lastSeen"/> (µs).
    /// With <paramref name="samples"/> null, sets <paramref name="count"/> to the buffer size needed. NotFound: none newer.
    /// </summary>
    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetProcessUtilization")]
    public static unsafe partial int DeviceGetProcessUtilization(nint device, ProcessSample* samples, ref uint count, ulong lastSeen);

    // Driver errors (Xid) as events. Linux only: "Events are not supported on Windows" (nvml.h).
    public const ulong EventTypeXidCriticalError = 0x8;
    public const int Timeout = 10;

    [StructLayout(LayoutKind.Sequential)]
    public struct EventData { public nint Device; public ulong EventType; public ulong EventData_; public uint GpuInstanceId, ComputeInstanceId; }

    [LibraryImport(Lib, EntryPoint = "nvmlEventSetCreate")]
    public static partial int EventSetCreate(out nint set);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceRegisterEvents")]
    public static partial int DeviceRegisterEvents(nint device, ulong eventTypes, nint set);

    [LibraryImport(Lib, EntryPoint = "nvmlEventSetFree")]
    public static partial int EventSetFree(nint set);

    /// <summary>Waits up to <paramref name="timeoutMs"/> for an event; <see cref="Timeout"/> when none came.</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlEventSetWait_v2")]
    public static partial int EventSetWait(nint set, out EventData data, uint timeoutMs);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetVbiosVersion")]
    private static unsafe partial int DeviceGetVbiosVersion(nint device, byte* buf, uint len);

    public static unsafe string? GetVbiosVersion(nint device)
    {
        byte* buf = stackalloc byte[64];
        return DeviceGetVbiosVersion(device, buf, 64) == Success ? CString(buf, 64) : null;
    }

    /// <summary>The fastest link this card and this PC's slot both support (a 5.0 card in a 4.0 slot: 4).</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetMaxPcieLinkGeneration")]
    public static partial int DeviceGetMaxPcieLinkGeneration(nint device, out uint gen);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetMaxPcieLinkWidth")]
    public static partial int DeviceGetMaxPcieLinkWidth(nint device, out uint width);

    /// <summary>The fastest link the card itself supports, whatever the slot.</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetGpuMaxPcieLinkGeneration")]
    public static partial int DeviceGetGpuMaxPcieLinkGeneration(nint device, out uint gen);

    [StructLayout(LayoutKind.Sequential)]
    public struct Bar1Memory { public ulong Total; public ulong Free; public ulong Used; }

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetBAR1MemoryInfo")]
    public static partial int DeviceGetBar1MemoryInfo(nint device, out Bar1Memory bar1);

    /// <summary>CUDA driver version as 1000 x major + 10 x minor (13050 = 13.5).</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlSystemGetCudaDriverVersion_v2")]
    public static partial int SystemGetCudaDriverVersion(out int version);

    /// <summary>nvmlClockOffset_v1_t: a clock domain's offset at one P-state, with the range the driver allows.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ClockOffset
    {
        public uint Version;
        public ClockType Type;
        public uint Pstate; // nvmlPstates_t; 0 is P0, full performance
        public int OffsetMhz, MinOffsetMhz, MaxOffsetMhz;
        public static ClockOffset For(ClockType type) =>
            new() { Version = (uint)Marshal.SizeOf<ClockOffset>() | (1u << 24), Type = type }; // NVML_STRUCT_VERSION(ClockOffset, 1)
    }

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetClockOffsets")]
    public static partial int DeviceGetClockOffsets(nint device, ref ClockOffset info);

    /// <summary>Shifts the clock's whole voltage-frequency curve; voltages stay the driver's. Needs administrator rights.</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlDeviceSetClockOffsets")]
    public static partial int DeviceSetClockOffsets(nint device, ref ClockOffset info);

    /// <summary>The card's top clock of a domain (MHz): its stock maximum boost.</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetMaxClockInfo")]
    public static partial int DeviceGetMaxClockInfo(nint device, ClockType type, out uint mhz);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetSupportedMemoryClocks")]
    public static unsafe partial int DeviceGetSupportedMemoryClocks(nint device, ref uint count, uint* mhz);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceGetSupportedGraphicsClocks")]
    public static unsafe partial int DeviceGetSupportedGraphicsClocks(nint device, uint memoryMhz, ref uint count, uint* mhz);

    /// <summary>Keeps the core clock within [min, max] MHz until reset or reboot. Needs administrator rights.</summary>
    [LibraryImport(Lib, EntryPoint = "nvmlDeviceSetGpuLockedClocks")]
    public static partial int DeviceSetGpuLockedClocks(nint device, uint minMhz, uint maxMhz);

    [LibraryImport(Lib, EntryPoint = "nvmlDeviceResetGpuLockedClocks")]
    public static partial int DeviceResetGpuLockedClocks(nint device);

    public static string ErrorString(int rc) => rc switch
    {
        Success => "ok",
        NotSupported => "not supported on this card",
        // For display only: a fan write tells a permission problem by the code (GpuMonitor.SetFanSpeed).
        NoPermission => OperatingSystem.IsWindows() ? "needs administrator rights" : "needs root (administrator rights)",
        _ => $"NVML error {rc}",
    };

    public static unsafe string GetDriverVersion()
    {
        byte* buf = stackalloc byte[80];
        return SystemGetDriverVersion(buf, 80) == Success ? CString(buf, 80) : "?";
    }

    public static unsafe string GetName(nint device)
    {
        byte* buf = stackalloc byte[96];
        return DeviceGetName(device, buf, 96) == Success ? CString(buf, 96) : "NVIDIA GPU";
    }

    private static unsafe string CString(byte* buf, int max)
    {
        int n = 0;
        while (n < max && buf[n] != 0) n++;
        return Encoding.ASCII.GetString(buf, n);
    }
}
