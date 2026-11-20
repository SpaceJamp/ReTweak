namespace ReTweak.Core;

/// <summary>
/// ReTweak's license: LICENSE at the repository root, embedded at build time, so the app (dashboard, Settings, the
/// disclaimer) and the CLI (--license, --version) show the same text that ships with the source.
/// </summary>
public static class License
{
    public const string Name = "PNC-1.2";
    public const string Notice = "ReTweak © 2026 SpaceJamp · personal and non-commercial use only, under the PNC-1.2 license. " +
                                 "Commercial use needs written permission.";
    /// <summary>The parts under their own licenses (the PNC-1.2 can't apply to them).</summary>
    public const string Exceptions = "The Linux kernel module (linux/retweak-hotspot) is under GPL-2.0, as the kernel requires; " +
                                     "PawnIO's NVIDIA module (src/ReTweak.Core/PawnIo) is under LGPL-2.1. Releases before " +
                                     "this license stay under GPL-3.0.";

    /// <summary>The full license text.</summary>
    public static string Text { get; } = Read();

    private static string Read()
    {
        using var stream = typeof(License).Assembly.GetManifestResourceStream("ReTweak.Core.LICENSE");
        return stream is null ? Notice : new StreamReader(stream).ReadToEnd();
    }
}
