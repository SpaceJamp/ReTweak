using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using ReTweak.Core;

namespace ReTweak.App;

/// <summary>The games played on this card, newest first (asked for 2026-12-20): how long, how hot, how loud.</summary>
internal sealed class HistoryWindow : Window
{
    public HistoryWindow(IReadOnlyList<GameSession> sessions)
    {
        Title = "ReTweak game history";
        Width = 620;
        Height = 640;
        Icon = new WindowIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "ReTweak.ico"));
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var list = new StackPanel { Spacing = 10, Margin = new Thickness(16) };
        if (sessions.Count == 0)
            list.Children.Add(new TextBlock { Text = "No games yet. Each game you play in Auto shows here once it closes: games on your list, " +
                                                     "in a Steam library or in a game folder.", TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                                              Classes = { "caption" } });
        foreach (var g in sessions)
            list.Children.Add(new Border
            {
                Classes = { "card" },
                Child = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new Grid
                        {
                            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                            Children =
                            {
                                new TextBlock { Text = g.Game, Classes = { "strong" }, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis },
                                new TextBlock { Text = g.Start.ToString("ddd d MMM, HH:mm"), Classes = { "caption" }, [Grid.ColumnProperty] = 1,
                                                VerticalAlignment = VerticalAlignment.Center },
                            },
                        },
                        new TextBlock { Text = GameSessions.Describe(g), Classes = { "caption" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    },
                },
            });
        Content = new ScrollViewer { Content = list };
    }
}
