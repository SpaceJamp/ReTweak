namespace ReTweak.Core;

/// <summary>ReTweak's per-user data folder: settings, learned data, the user's diagnostics. Below AppSettings and Diag, which both use it.</summary>
public static class AppFolders
{
    // Create: without it .NET returns "" when ~/.local/share doesn't exist yet (a fresh Linux account), and settings and
    // logs landed in "ReTweak" under whatever folder ReTweak was started from (seen in Arch WSL, 2026-10-27).
    public static string Data { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "ReTweak");
}
