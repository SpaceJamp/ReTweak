namespace ReTweak.Core;

/// <summary>What NVML's clock event reasons (nvmlClocksEventReason* in nvml.h) mean, in plain words.</summary>
public static class ClockLimits
{
    private static readonly (ulong Bit, string Text)[] Reasons =
    [
        (0x1, "idle"),
        (0x4, "power limit"),
        (0x8, "hardware slowdown"),
        (0x10, "sync boost"),
        (0x20, "temperature"),
        (0x40, "temperature (hardware)"),
        (0x80, "power brake (PSU signal)"),
        (0x100, "display clock"),
        (0x200, "board limit"),
        (0x400, "voltage reliability limit"),
    ];

    /// <summary>Each reason set in <paramref name="reasons"/>, in nvml.h order.</summary>
    public static IEnumerable<string> Names(ulong reasons) => Reasons.Where(r => (reasons & r.Bit) != 0).Select(r => r.Text);

    /// <summary>"power limit, temperature", or "" when nothing holds the clocks back.</summary>
    public static string Describe(ulong reasons) => string.Join(", ", Names(reasons));
}
