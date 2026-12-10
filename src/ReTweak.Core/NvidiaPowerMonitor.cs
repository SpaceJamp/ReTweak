using System.Buffers.Binary;
using ReTweak.Core.Interop;

namespace ReTweak.Core;

/// <summary>One reading of the card's power inputs; null where the card has no such channel.</summary>
public readonly record struct PowerRails(ConnectorReading? Connector, double? SlotAmps);

/// <summary>
/// The card's power inputs as NVIDIA's own power monitor sees them: the 16-pin connector as a whole (one voltage and one
/// current, so no per-pin readings: <see cref="ConnectorReading.PerPin"/> false) and the PCIe slot's 12 V. Read the way
/// HWMonitor 1.68 does (docs/power-detector.md, "NVIDIA power monitor"). Windows only (NVAPI). Read-only.
/// </summary>
public sealed class NvidiaPowerMonitor
{
    public const int InfoSize = 0xCA8, StatusSize = 0x24D8;
    private const int InfoMask = 0x10, InfoChannels = 0x38, InfoStride = 0x3C;
    private const int StatusMask = 0x04, StatusChannels = 0x50, StatusStride = 0xD8;
    private const int Channels = 32;

    /// <summary>
    /// The rail code of the 16-pin connector. On an RTX 5080 it averaged 7.31 A against the ASUS chip's 7.28 A over its six
    /// pins; 0xFF (0.79 A) is the PCIe slot and 0xF5 the sum of the two (probe, 2026-12-10).
    /// </summary>
    public const byte ConnectorRail = 0xDA;
    /// <summary>The PCIe slot's 12 V rail (0.79 A on that RTX 5080 under light load).</summary>
    public const byte SlotRail = 0xFF;

    private readonly NvApi _nvapi;
    private readonly nint _gpu;
    private readonly uint _mask;
    private readonly int _connector, _slot; // channel numbers, -1 when absent

    private NvidiaPowerMonitor(NvApi nvapi, nint gpu, uint mask, int connector, int slot) =>
        (_nvapi, _gpu, _mask, _connector, _slot) = (nvapi, gpu, mask, connector, slot);

    /// <summary>A 16-pin connector channel: an 8-pin card has only the slot.</summary>
    public bool HasConnector => _connector >= 0;

    /// <summary>Null when the driver lacks the calls or the card reports neither the 16-pin connector nor the slot.</summary>
    internal static NvidiaPowerMonitor? TryCreate(NvApi nvapi, nint gpu)
    {
        var info = new byte[InfoSize];
        BinaryPrimitives.WriteUInt32LittleEndian(info, InfoSize | 3u << 16);
        if (!nvapi.PowerMonitor(gpu, status: false, info)) return null;
        int connector = FindChannel(info, ConnectorRail), slot = FindChannel(info, SlotRail);
        return connector < 0 && slot < 0 ? null
            : new(nvapi, gpu, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(InfoMask)), connector, slot);
    }

    /// <summary>The first present channel on <paramref name="rail"/> in a power monitor layout, or -1.</summary>
    public static int FindChannel(ReadOnlySpan<byte> info, byte rail)
    {
        uint mask = BinaryPrimitives.ReadUInt32LittleEndian(info[InfoMask..]);
        for (int i = 0; i < Channels; i++)
            if ((mask >> i & 1) != 0 && info[InfoChannels + i * InfoStride] == rail) return i;
        return -1;
    }

    /// <summary>
    /// One channel of a readings buffer as (volts, amps); null when implausible: 0 V, which no running card reads, or past
    /// 20 V or 200 A, which no 12 V input reaches. NVML answered junk for ~15 s in a driver reload (Plausible); this
    /// must not raise a critical slot alert the same way (bug check, 2026-12-10).
    /// </summary>
    public static (double Volts, double Amps)? Channel(ReadOnlySpan<byte> status, int channel)
    {
        if (channel < 0) return null;
        var c = status[(StatusChannels + channel * StatusStride)..];
        double amps = BinaryPrimitives.ReadUInt32LittleEndian(c[0x0C..]) / 1000.0;  // mA
        double volts = BinaryPrimitives.ReadUInt32LittleEndian(c[0x10..]) / 1e6;    // µV
        return volts is > 0 and < 20 && amps < 200 ? (volts, amps) : null;
    }

    /// <summary>The connector from one channel of a readings buffer, or null.</summary>
    public static ConnectorReading? Parse(ReadOnlySpan<byte> status, int channel) =>
        Channel(status, channel) is var (v, a) ? ConnectorReading.WholeConnector(v, a) : null;

    /// <summary>One reading of both inputs (under 1 ms on an RTX 5080), or null if the driver refused.</summary>
    public PowerRails? ReadRails()
    {
        Span<byte> status = stackalloc byte[StatusSize]; // per call: Sample and the sampler may read on different threads
        status.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(status, StatusSize | 1u << 16);
        BinaryPrimitives.WriteUInt32LittleEndian(status[StatusMask..], _mask);
        if (!_nvapi.PowerMonitor(_gpu, status: true, status)) return null;
        return new PowerRails(Parse(status, _connector), Channel(status, _slot)?.Amps);
    }

    /// <summary>The connector alone, or null.</summary>
    public ConnectorReading? Read() => ReadRails()?.Connector;
}
