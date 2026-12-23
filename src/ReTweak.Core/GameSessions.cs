namespace ReTweak.Core;

/// <summary>One game played: when, how long, and how hot, hungry and loud the card got.</summary>
public sealed record GameSession(DateTime Start, int Seconds, string Game, double? CoreMaxC, double? HotspotMaxC, double? MemoryMaxC,
                                 double? PowerAvgW, int? FanMaxPercent);

/// <summary>
/// The games played, seen by Auto (asked for 2026-12-20): one session while it's Gaming or the game runs beside other work, or
/// to a different recognised game. Kept only for a recognised game (list, folder, Steam), at least a minute: a benchmark found by its
/// load would read as "a game". The newest <see cref="Kept"/> are saved per GPU
/// in game-sessions.json. Fed by the control tick; read by the window: locked.
/// </summary>
public sealed class GameSessions
{
    public const int Kept = 200, MinSeconds = 60;
    private const string File = "game-sessions.json";
    private readonly List<GameSession> _done;
    private readonly string _gpu;
    private readonly string? _folder;
    private readonly Lock _gate = new();
    private DateTime? _start;
    private int _seconds, _powerN;
    private string? _game;
    private double? _core, _hotspot, _memory;
    private double _powerSum;
    private int? _fan;

    /// <param name="folder">The simulation's own; null for the settings folder.</param>
    public GameSessions(string gpu, string? folder = null)
    {
        (_gpu, _folder) = (gpu, folder);
        // A file anyone could edit: nonsense dropped.
        _done = (AirflowStore.Load<GameSession[]>(File, gpu, "game sessions", folder) ?? [])
            .Where(g => g is { Game.Length: > 0 } && g.Seconds > 0).OrderBy(g => g.Start).TakeLast(Kept).ToList();
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<GameSession> All
    {
        get { lock (_gate) return _done.AsEnumerable().Reverse().ToList(); }
    }

    /// <summary>The session in progress, once it's long enough to keep; else null.</summary>
    public GameSession? Playing
    {
        get { lock (_gate) return Current(); }
    }

    /// <summary>Each game's sessions as one, the most played first: the time added up, the peaks the highest, the power averaged
    /// over the time.</summary>
    public static IReadOnlyList<(GameSession Total, int Sessions)> Totals(IEnumerable<GameSession> sessions) =>
        sessions.GroupBy(g => g.Game, StringComparer.OrdinalIgnoreCase).Select(g =>
        {
            var powered = g.Where(x => x.PowerAvgW is not null).ToList();
            return (new GameSession(g.Max(x => x.Start), g.Sum(x => x.Seconds), g.First().Game, g.Max(x => x.CoreMaxC), g.Max(x => x.HotspotMaxC),
                                    g.Max(x => x.MemoryMaxC),
                                    powered.Count > 0 ? Math.Round(powered.Sum(x => x.PowerAvgW!.Value * x.Seconds) / powered.Sum(x => (double)x.Seconds)) : null,
                                    g.Max(x => x.FanMaxPercent)), g.Count());
        }).OrderByDescending(g => g.Item1.Seconds).ToList();

    /// <summary>One second. Returns the session that just ended (and was kept), or null.</summary>
    /// <param name="gaming">Gaming, or a recognised game running under another activity.</param>
    /// <param name="game">The recognised game's name, or null (a game found by its load, or a lobby): the last name stays.</param>
    /// <param name="closing">The game closed and Gaming waits 20 s for it to reopen: not counted, the session kept open.</param>
    public GameSession? Add(DateTime now, bool gaming, string? game, GpuSnapshot s, int? fanPercent, bool closing = false)
    {
        lock (_gate)
        {
            GameSession? ended = null;
            if (!gaming || (game is not null && _game is not null && !game.Equals(_game, StringComparison.OrdinalIgnoreCase))) ended = EndLocked();
            if (!gaming || closing) return ended;
            _start ??= now;
            _seconds++;
            _game = game ?? _game;
            _core = Max(_core, s.CoreTempC);
            _hotspot = Max(_hotspot, s.HotspotMaxC ?? s.HotspotC);
            _memory = Max(_memory, s.MemoryTempC);
            if (s.PowerWatts is double w) (_powerSum, _powerN) = (_powerSum + w, _powerN + 1);
            if (fanPercent is int f) _fan = Math.Max(_fan ?? 0, f);
            // Each minute too: Windows shutting down ended ReTweak without End, and 43 min of Roblox were lost (log, 2026-12-20 18:32).
            if (_seconds % 60 == 0 && Current() is { } soFar) Save([.. _done, soFar]);
            return ended;
        }
    }

    /// <summary>Ends the session in progress (at exit): kept if long enough, no summary.</summary>
    public void End()
    {
        lock (_gate) EndLocked();
    }

    /// <summary>The session in progress, or null when it's too short or has no name yet.</summary>
    private GameSession? Current() =>
        _start is not DateTime start || _seconds < MinSeconds || _game is not { } name ? null
            : new GameSession(start, _seconds, name, Round(_core), Round(_hotspot), Round(_memory),
                              _powerN > 0 ? Math.Round(_powerSum / _powerN) : null, _fan);

    private void Save(IEnumerable<GameSession> sessions) =>
        AirflowStore.Save(File, _gpu, sessions.TakeLast(Kept).ToArray(), "game sessions", DiagLevel.Debug, _folder);

    private GameSession? EndLocked()
    {
        var g = Current();
        (_start, _seconds, _game, _core, _hotspot, _memory, _powerSum, _powerN, _fan) = (null, 0, null, null, null, null, 0, 0, null);
        if (g is null) return null;
        _done.Add(g);
        if (_done.Count > Kept) _done.RemoveRange(0, _done.Count - Kept);
        Save(_done);
        return g;
    }

    /// <summary>"1 h 12 min · core up to 71 °C · hotspot 78 °C · 210 W average · fans up to 55 %".</summary>
    public static string Describe(GameSession g)
    {
        var t = TimeSpan.FromSeconds(g.Seconds);
        string length = t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{Math.Max(1, (int)t.TotalMinutes)} min";
        return string.Join(" · ", new[]
        {
            length,
            g.CoreMaxC is double c ? $"core up to {c:F0} °C" : null,
            g.HotspotMaxC is double h ? $"hotspot {h:F0} °C" : null,
            g.MemoryMaxC is double m ? $"memory {m:F0} °C" : null,
            g.PowerAvgW is double w ? $"{w:F0} W average" : null,
            g.FanMaxPercent is int f ? $"fans up to {f} %" : null,
        }.OfType<string>());
    }

    private static double? Max(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
    private static double? Round(double? v) => v is double d ? Math.Round(d, 1) : null;
}
