using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using ReTweak.Core;

namespace ReTweak.App;

/// <summary>The games played on this card, newest first (asked for 2026-12-20): how long, how hot, how loud.</summary>
internal sealed class HistoryWindow : Window
{
    public HistoryWindow(IReadOnlyList<GameSession> sessions, GameSession? playing)
    {
        Title = "ReTweak game history";
        Width = 620;
        Height = 640;
        Icon = new WindowIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "ReTweak.ico"));
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var list = new StackPanel { Spacing = 10, Margin = new Thickness(16) };
        if (playing is not null) list.Children.Add(Card(playing.Game, "Playing now", GameSessions.Describe(playing)));
        // Totals only once a game has more than one session: before that they'd repeat its card.
        var totals = GameSessions.Totals(playing is null ? sessions : [playing, .. sessions]);
        if (totals.Any(t => t.Sessions > 1))
        {
            list.Children.Add(Heading("Totals"));
            foreach (var (total, count) in totals)
                list.Children.Add(Card(total.Game, count == 1 ? "1 session" : $"{count} sessions", GameSessions.Describe(total)));
        }
        if (sessions.Count > 0) list.Children.Add(Heading("Sessions"));
        else if (playing is null)
            list.Children.Add(new TextBlock { Text = "No games yet. Each game you play in Auto shows here after its first minute: games on your list, " +
                                                     "in a Steam library or in a game folder.", TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                                              Classes = { "caption" } });
        foreach (var g in sessions) list.Children.Add(Card(g.Game, g.Start.ToString("ddd d MMM, HH:mm"), GameSessions.Describe(g)));
        Content = new ScrollViewer { Content = list };
    }

    private static TextBlock Heading(string text) => new() { Text = text, Classes = { "strong" }, Margin = new Thickness(0, 6, 0, 0) };

    private static Border Card(string game, string right, string detail) => new()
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
                        new TextBlock { Text = game, Classes = { "strong" }, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = right, Classes = { "caption" }, [Grid.ColumnProperty] = 1, VerticalAlignment = VerticalAlignment.Center },
                    },
                },
                new TextBlock { Text = detail, Classes = { "caption" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
            },
        },
    };
}
