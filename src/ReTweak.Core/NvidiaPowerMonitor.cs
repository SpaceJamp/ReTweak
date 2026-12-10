using System.Buffers.Binary;
using ReTweak.Core.Interop;

namespace ReTweak.Core;

/// <summary>
/// The 16-pin connector as NVIDIA's own power monitor sees it, for cards without the ASUS chip: one voltage and one
/// current for the whole connector, so no per-pin readings (<see cref="ConnectorReading.PerPin"/> false). Read the way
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

    private readonly NvApi _nvapi;
    private readonly nint _gpu;
    private readonly uint _mask;
    private readonly int _channel;

    private NvidiaPowerMonitor(NvApi nvapi, nint gpu, uint mask, int channel) =>
        (_nvapi, _gpu, _mask, _channel) = (nvapi, gpu, mask, channel);

    /// <summary>Null when the driver lacks the calls or the card reports no 16-pin channel (an 8-pin card, say).</summary>
    internal static NvidiaPowerMonitor? TryCreate(NvApi nvapi, nint gpu)
    {
        var info = new byte[InfoSize];
        BinaryPrimitives.WriteUInt32LittleEndian(info, InfoSize | 3u << 16);
        if (!nvapi.PowerMonitor(gpu, status: false, info)) return null;
        int channel = FindChannel(info, ConnectorRail);
        return channel < 0 ? null : new(nvapi, gpu, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(InfoMask)), channel);
    }

    /// <summary>The first present channel on <paramref name="rail"/> in a power monitor layout, or -1.</summary>
    public static int FindChannel(ReadOnlySpan<byte> info, byte rail)
    {
        uint mask = BinaryPrimitives.ReadUInt32LittleEndian(info[InfoMask..]);
        for (int i = 0; i < Channels; i++)
            if ((mask >> i & 1) != 0 && info[InfoChannels + i * InfoStride] == rail) return i;
        return -1;
    }

    /// <summary>The connector from one channel of a readings buffer; null at 0 V, which no running card reads.</summary>
    public static ConnectorReading? Parse(ReadOnlySpan<byte> status, int channel)
    {
        var c = status[(StatusChannels + channel * StatusStride)..];
        double amps = BinaryPrimitives.ReadUInt32LittleEndian(c[0x0C..]) / 1000.0;  // mA
        double volts = BinaryPrimitives.ReadUInt32LittleEndian(c[0x10..]) / 1e6;    // µV
        return volts > 0 ? ConnectorReading.WholeConnector(volts, amps) : null;
    }

    /// <summary>One reading (under 1 ms on an RTX 5080), or null if the driver refused.</summary>
    public ConnectorReading? Read()
    {
        Span<byte> status = stackalloc byte[StatusSize]; // per call: Sample and the sampler may read on different threads
        status.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(status, StatusSize | 1u << 16);
        BinaryPrimitives.WriteUInt32LittleEndian(status[StatusMask..], _mask);
        return _nvapi.PowerMonitor(_gpu, status: true, status) ? Parse(status, _channel) : null;
    }
}
