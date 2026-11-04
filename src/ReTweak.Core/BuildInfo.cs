using System.Reflection;

// ReTweak uses Windows APIs throughout (NVAPI, PawnIO, registry, ACLs): say so, so the platform analyzer is satisfied.
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]
// Native DLLs (nvml.dll, kernel32, user32...) come from System32 only, never from the app's own folder or the
// current directory, so a DLL planted next to an elevated ReTweak can't be loaded in its place.
[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]

namespace ReTweak.Core;

/// <summary>
/// Which build this is, from the informational version Directory.Build.props stamps in at build time:
/// "&lt;commits&gt;.&lt;hash&gt;" (commit count + short hash), with ".dirty" for uncommitted changes. No version number:
/// the build number is the version.
/// </summary>
public static class BuildInfo
{
    private static readonly string Raw =
        typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.unknown";

    // Builds before 2026-11-03 had "<version>+" in front; never read here, but a mixed build tree shouldn't misparse.
    private static readonly string[] Parts = (Raw.Contains('+') ? Raw[(Raw.IndexOf('+') + 1)..] : Raw).Split('.');

    /// <summary>Commits in the history at build time; 0 when built without git.</summary>
    public static int Build { get; } = int.TryParse(Parts[0], out int n) ? n : 0;

    /// <summary>Short commit hash, or "unknown".</summary>
    public static string Commit { get; } = Parts.Length >= 2 ? Parts[1] : "unknown";

    /// <summary>Built with uncommitted changes.</summary>
    public static bool Dirty { get; } = Raw.EndsWith(".dirty", StringComparison.Ordinal);

    /// <summary>"build &lt;commits&gt; (&lt;hash&gt;)", with ", modified" for a dirty build.</summary>
    public static string Display { get; } = $"build {Build} ({Commit}{(Dirty ? ", modified" : "")})";

    /// <summary>The full string, for logs: "&lt;commits&gt;.&lt;hash&gt;" (".dirty").</summary>
    public static string Full => Raw;
}
