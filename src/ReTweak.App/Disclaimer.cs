using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ReTweak.Core;

namespace ReTweak.App;

/// <summary>
/// Shown once, before ReTweak does anything (no monitoring, no fan or power writes): the warranty disclaimer and
/// limitation of liability. "I Agree" works once the checkbox is ticked and its version is saved
/// (<see cref="Core.AppSettings.DisclaimerVersion"/>); "Decline", or closing the window, exits.
/// </summary>
internal static class Disclaimer
{
    public const string Title = "Disclaimer of Warranty and Limitation of Liability";
    /// <summary>Raise when the terms change: everyone who accepted an older version is asked again.</summary>
    public const int Version = 1;

    /// <summary>Numbered sections, shown in order. Sections 2 and 3 follow GNU GPL v3 sections 15 and 16.</summary>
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
         "(GNU General Public License v3, Section 15)."),
        ("3. Limitation of liability",
         "In no event, unless required by applicable law, shall the author or any contributor be liable to you for " +
         "damages, including any general, special, incidental or consequential damages arising out of the use of or " +
         "inability to use ReTweak, including but not limited to loss of data, damage to hardware, or loss of profits, " +
         "even if advised of the possibility of such damages (GNU General Public License v3, Section 16)."),
        ("4. Assumption of risk",
         "You assume full responsibility for your use of ReTweak and for every setting you choose, including verifying " +
         "that it is safe for your hardware. Changing these settings may void your hardware warranty. ReTweak is not " +
         "affiliated with, or endorsed by, NVIDIA, ASUS or any other hardware manufacturer."),
        ("5. Acceptance",
         "By selecting \"I Agree\", you confirm that you have read and understood this notice and agree to be bound by " +
         "its terms. If you do not agree, select \"Decline\": ReTweak will close without reading from or making any " +
         "change to your hardware."),
    ];

    /// <summary>The record of every answer: always written, whatever the diagnostic log is set to (even Off).</summary>
    public static string RecordPath => Path.Combine(AppSettings.Folder, "disclaimer.log");

    /// <summary>
    /// Adds one line to <see cref="RecordPath"/>: when (UTC), the answer, the terms version, the ReTweak build, and the
    /// user and PC. Rewritten whole through WriteFileSafely, not appended: the app often runs elevated, and an append
    /// would follow a link planted in the user's folder.
    /// </summary>
    public static void Record(bool accepted)
    {
        try
        {
            string old = File.Exists(RecordPath) ? File.ReadAllText(RecordPath) : "";
            string line = $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}  {(accepted ? "accepted" : "declined")}  version {Version}  " +
                          $"ReTweak {BuildInfo.Display}  user {Environment.UserName} on {Environment.MachineName}";
            TrustedPaths.WriteFileSafely(RecordPath, old + line + Environment.NewLine);
        }
        catch (Exception ex) { Diag.Warn(DiagCategory.App, "couldn't record the disclaimer answer", new { ex.Message }); }
    }

    /// <param name="answered">True when accepted; called once, before the window closes.</param>
    public static Window Create(Action<bool> answered)
    {
        bool done = false;
        var read = new CheckBox { Content = "I have read and understand this notice." };
        var accept = new Button { Content = "I Agree", IsDefault = true, IsEnabled = false, MinWidth = 110, HorizontalContentAlignment = HorizontalAlignment.Center };
        var quit = new Button { Content = "Decline", IsCancel = true, MinWidth = 110, HorizontalContentAlignment = HorizontalAlignment.Center };
        read.IsCheckedChanged += (_, _) => accept.IsEnabled = read.IsChecked == true;
        var terms = new StackPanel { Spacing = 12 };
        foreach (var (heading, text) in Sections)
            terms.Children.Add(new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = heading, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                },
            });
        var w = new Window
        {
            Title = $"ReTweak: {Title}", Width = 620, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Icon = new WindowIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "ReTweak.ico")),
            Content = new StackPanel
            {
                Margin = new Thickness(24), Spacing = 16,
                Children =
                {
                    new TextBlock { Text = Title, FontSize = 20, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "Please read this notice carefully before using ReTweak.", Foreground = Palette.Secondary },
                    new Border
                    {
                        Classes = { "card" },
                        Child = new ScrollViewer { MaxHeight = 380, Content = terms },
                    },
                    read,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { quit, accept } },
                },
            },
        };
        void Answer(bool yes)
        {
            if (done) return;
            done = true;
            answered(yes);
            w.Close();
        }
        accept.Click += (_, _) => Answer(true);
        quit.Click += (_, _) => Answer(false);
        w.Closing += (_, _) => Answer(false); // the window's X is a no
        return w;
    }
}
