using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace ReTweak.App;

/// <summary>The app's small general dialogs (the dashboard, Settings and the service question use them).</summary>
internal static class Dialogs
{
    /// <summary>A small message window with OK.</summary>
    public static Task Message(Window owner, string title, string text)
    {
        var ok = new Button { Content = "OK", IsDefault = true, IsCancel = true, MinWidth = 90, HorizontalAlignment = HorizontalAlignment.Right };
        var w = new Window
        {
            Title = title, Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(20), Spacing = 16, Children = { new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, ok } },
        };
        ok.Click += (_, _) => w.Close();
        return w.ShowDialog(owner);
    }

    /// <summary>A long text (the license) in a scrolling window with Close; the text can be selected and copied.</summary>
    public static Task Document(Window owner, string title, string text)
    {
        var close = new Button { Content = "Close", IsDefault = true, IsCancel = true, MinWidth = 90, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(close, Dock.Bottom);
        var w = new Window
        {
            Title = title, Width = 760, Height = 640, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new DockPanel
            {
                Margin = new Thickness(20),
                Children = { close, new ScrollViewer { Content = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap } } },
            },
        };
        close.Click += (_, _) => w.Close();
        return w.ShowDialog(owner);
    }

    /// <summary>A small question window with two buttons; true for <paramref name="yes"/>, false for the other or closing it.</summary>
    public static async Task<bool> Ask(Window owner, string title, string text, string yes, string no)
    {
        var accept = new Button { Content = yes, IsDefault = true, MinWidth = 90 };
        var decline = new Button { Content = no, IsCancel = true, MinWidth = 90 };
        var w = new Window
        {
            Title = title, Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 16,
                Children =
                {
                    new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { decline, accept } },
                },
            },
        };
        accept.Click += (_, _) => w.Close(true);
        decline.Click += (_, _) => w.Close(false);
        return await w.ShowDialog<bool?>(owner) == true;
    }
}
