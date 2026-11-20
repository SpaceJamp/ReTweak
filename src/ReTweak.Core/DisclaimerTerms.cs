namespace ReTweak.Core;

/// <summary>
/// The warranty disclaimer and limitation of liability, accepted once before ReTweak changes anything (its version is
/// saved, <see cref="AppSettings.DisclaimerVersion"/>). Shown by the window and by <c>ReTweak.Cli --disclaimer</c>; the
/// CLI's commands that drive the card refuse until it's accepted, as the window does (review, 2026-11-03).
/// </summary>
public static class DisclaimerTerms
{
    public const string Title = "Disclaimer of Warranty and Limitation of Liability";
    /// <summary>Raise when the terms change: everyone who accepted an older version is asked again. 2: the PNC-1.2 license
    /// (2026-11-19).</summary>
    public const int Version = 2;

    /// <summary>Numbered sections, shown in order. Sections 2 and 3 follow the license's sections 11 and 12 (LICENSE).</summary>
    public static readonly (string Heading, string Body)[] Sections =
    [
        ("1. Nature of the software",
         "ReTweak modifies operating parameters of your graphics card, including fan speeds, power limits and clock " +
         "offsets, and may reduce power automatically. Such modifications may result in system instability, crashes, " +
         "loss of data, overheating, reduced hardware lifespan, or permanent damage to your graphics card or other components."),
        ("2. No warranty",
         "ReTweak is provided \"AS IS\", without warranty of any kind, either expressed or implied, including, but not " +
         "limited to, the implied warranties of merchantability and fitness for a particular purpose, to the extent " +
         "permitted by applicable law. The entire risk as to the quality and performance of ReTweak is with you " +
         "(the PNC-1.2 license, Section 11)."),
        ("3. Limitation of liability",
         "In no event, unless required by applicable law, shall the author or any contributor be liable to you for " +
         "damages, including any general, special, incidental or consequential damages arising out of the use of or " +
         "inability to use ReTweak, including but not limited to loss of data, damage to hardware, or loss of profits, " +
         "even if advised of the possibility of such damages (the PNC-1.2 license, Section 12)."),
        ("4. Assumption of risk",
         "You assume full responsibility for your use of ReTweak and for every setting you choose, including verifying " +
         "that it is safe for your hardware. Changing these settings may void your hardware warranty. ReTweak is not " +
         "affiliated with, or endorsed by, NVIDIA, ASUS or any other hardware manufacturer."),
        ("5. License",
         "ReTweak is © 2026 SpaceJamp and licensed for personal and non-commercial use only, under the Personal and " +
         "Non-Commercial Use License (PNC-1.2), shown in full under Settings → License, by ReTweak.Cli --license and in the LICENSE file. Selling it, " +
         "using it in or for a business, or using it to make money needs written permission from the author."),
        ("6. Acceptance",
         "By selecting \"I Agree\", you confirm that you have read and understood this notice and the license and agree " +
         "to be bound by their terms. If you do not agree, select \"Decline\": ReTweak will close without reading from or making any " +
         "change to your hardware."),
    ];

    /// <summary>The record of every answer: always written, whatever the diagnostic log is set to (even Off).</summary>
    public static string RecordPath => Path.Combine(AppSettings.Folder, "disclaimer.log");
    private const int MaxRecordBytes = 1024 * 1024; // about 7,000 answers

    /// <summary>
    /// Adds one line to <see cref="RecordPath"/>: when (UTC), the answer, the terms version, the ReTweak build, and the
    /// user and PC. Rewritten whole through WriteFileSafely, not appended: the app often runs elevated, and an append
    /// would follow a link planted in the user's folder.
    /// </summary>
    public static void Record(bool accepted, string via = "window")
    {
        try
        {
            // Elevated, not read through a link planted in the user's folder (its text would land in this file).
            string old = File.Exists(RecordPath) && (!TrustedPaths.IsElevated || TrustedPaths.IsPlainPath(RecordPath))
                ? TrustedPaths.ReadUserFile(RecordPath, MaxRecordBytes) : "";
            string line = $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}  {(accepted ? "accepted" : "declined")}  version {Version}  " +
                          $"ReTweak {BuildInfo.Display}  via {via}  user {Environment.UserName} on {Environment.MachineName}";
            TrustedPaths.WriteFileSafely(RecordPath, old + line + Environment.NewLine);
        }
        catch (Exception ex) { Diag.Warn(DiagCategory.App, "couldn't record the disclaimer answer", new { ex.Message }); }
    }


    /// <summary>Whether these settings accepted the current terms.</summary>
    public static bool Accepted(AppSettings s) => s.DisclaimerVersion >= Version;
}
