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
    /// <param name="answered">True when accepted; called once, before the window closes.</param>
    public static Window Create(Action<bool> answered)
    {
        bool done = false;
        var read = new CheckBox { Content = "I have read and understand this notice." };
        var accept = new Button { Content = "I Agree", IsDefault = true, IsEnabled = false, MinWidth = 110, HorizontalContentAlignment = HorizontalAlignment.Center };
        var quit = new Button { Content = "Decline", IsCancel = true, MinWidth = 110, HorizontalContentAlignment = HorizontalAlignment.Center };
        var viewLicense = new HyperlinkButton { Content = "View license (PNC-1.2)", VerticalAlignment = VerticalAlignment.Center };
        read.IsCheckedChanged += (_, _) => accept.IsEnabled = read.IsChecked == true;
        var terms = new StackPanel { Spacing = 12 };
        foreach (var (heading, text) in DisclaimerTerms.Sections)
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
            Title = $"ReTweak: {DisclaimerTerms.Title}", Width = 620, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Icon = new WindowIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "ReTweak.ico")),
            Content = new StackPanel
            {
                Margin = new Thickness(24), Spacing = 16,
                Children =
                {
                    new TextBlock { Text = DisclaimerTerms.Title, FontSize = 20, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "Please read this notice carefully before using ReTweak.", Foreground = Palette.Secondary },
                    new Border
                    {
                        Classes = { "card" },
                        Child = new ScrollViewer { MaxHeight = 380, Content = terms },
                    },
                    read,
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        Children =
                        {
                            viewLicense,
                            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, [Grid.ColumnProperty] = 1, Children = { quit, accept } },
                        },
                    },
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
        viewLicense.Click += async (_, _) => await Dialogs.Document(w, "ReTweak license (PNC-1.2)", Core.License.Text);
        quit.Click += (_, _) => Answer(false);
        w.Closing += (_, _) => Answer(false); // the window's X is a no
        return w;
    }
}
