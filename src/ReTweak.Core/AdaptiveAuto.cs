namespace ReTweak.Core;

/// <summary>What the GPU is being used for, as far as Auto can tell.</summary>
public enum ActivityKind
{
    /// <summary>Not enough information (no load readings): Auto uses its general target and tuning.</summary>
    Unknown,
    Idle,
    Desktop,
    Video,
    Gaming,
    Compute,
}

/// <summary>How Auto behaves for one activity. Editable in Settings.</summary>
/// <param name="TargetHotspotC">Hotspot to hold; the core target is 8 °C lower when there's no hotspot.</param>
/// <param name="LeadSeconds">How far ahead to project a rising power trend, so fans move before the heat arrives.</param>
/// <param name="PowerLimitPercent">The power limit while doing this (% of the default), or null for your own limit.</param>
/// <param name="CoreClockCapMhz">The undervolt's clock cap while doing this (MHz), or null for yours; only with the undervolt on.</param>
public sealed record ActivityProfile(double TargetHotspotC, SmartPriority Priority, double LeadSeconds, int? PowerLimitPercent = null,
                                     int? CoreClockCapMhz = null);

/// <summary>One second of the readings activity detection uses; any may be missing.</summary>
/// <param name="ForegroundLoad">The program in front's own GPU share (%), or null when unknown.</param>
/// <param name="Programs">Every program using the GPU, by name, with its share (%); null when unknown.</param>
/// <param name="Pid">The program in front's process id, so a recognised game's exit is seen at once; null when unknown.</param>
/// <param name="Running">Every running program, so a recognised game counts without being in front; null when unknown.</param>
public readonly record struct ActivitySample(double? GpuLoad, double? MemoryLoad, double? DecoderLoad, double? EncoderLoad,
                                             double? PowerFraction, bool Fullscreen, string? ProcessName, string? ProcessPath = null,
                                             double? ForegroundLoad = null, IReadOnlyDictionary<string, double>? Programs = null,
                                             int? Pid = null, IReadOnlyList<RunningProcess>? Running = null);

/// <summary>A running program: its process id, name and full path (null when it can't be read).</summary>
public readonly record struct RunningProcess(int Pid, string Name, string? Path);

/// <summary>
/// Works out what the user is doing from the last ~10 s of GPU readings and the foreground app.
/// Rules, first match wins:
/// <list type="bullet">
/// <item>Compute: a known render/AI/encode program with real GPU load; or the encoder busy outside a
/// fullscreen app; or very high, steady load (power varies little) outside a fullscreen app.</item>
/// <item>Video: the decode engine busy while the 3D load stays moderate.</item>
/// <item>Gaming: a fullscreen app with real GPU load (not a browser or media player); or 40 %+ GPU load in any
/// window, steady or swinging.</item>
/// <item>Idle: next to no load or power.</item>
/// <item>Desktop: anything else.</item>
/// </list>
/// Hysteresis: a heavier activity takes over after 3 consistent seconds, a lighter one after 30, so a
/// loading screen doesn't drop a game to Desktop. A program in front that names its activity is the exception, asked for
/// 2026-12-13: a recognised game (list, folder or Steam), a compute program, or a browser or player showing a video switches
/// the second it's found, and its activity ends the second its process exits.
/// </summary>
public sealed class ActivityClassifier
{
    private const int Window = 10, HeavierAfter = 3, LighterAfter = 30; // 30: 15 flipped Idle and Desktop back within a minute 76 times in 17 days (logs, 2026-11-23 to 12-10)
    /// <summary>A game that was busy only counts as light again after this many seconds without being busy.</summary>
    private const int LightAfterQuietSeconds = 60;
    private int _quietSeconds = LightAfterQuietSeconds; // a lobby you start in is light straight away
    /// <summary>Video stays Video this long after the decoder last read above 0 %.</summary>
    private const int VideoHoldSeconds = 60;
    /// <summary>A game stays Gaming this long after it was last seen (any rule that finds a game, not this hold).</summary>
    private const int GameHoldSeconds = 60;
    private int _sinceGame = GameHoldSeconds;
    /// <summary>Seconds since a recognised game was last in front: its name outlives it by the hold.</summary>
    private int _sinceListed = GameHoldSeconds;
    private int _sinceDecoder = VideoHoldSeconds + 1;
    /// <summary>The process that named the current activity, last seen in front: its exit ends it at once, hold or not.</summary>
    private int? _ownerPid;
    private ActivityKind _ownerKind;
    private bool _namedNow;
    /// <summary>A closed game's Gaming waits this long for it to reopen: Roblox restarts its process to join another experience,
    /// back within 1-14 s, and each close flipped the profile out and back (12 times in a week, logs 2026-12-13 to 12-20).</summary>
    public const int CloseGraceSeconds = 20;
    private int _closeGrace;
    /// <summary>A game closed and Gaming waits for it to reopen: not play time.</summary>
    public bool GameClosing => _closeGrace > 0;
    private void Own(ActivityKind kind, int? pid) => (_ownerKind, _ownerPid, _namedNow) = (kind, pid, true);
    /// <summary>Whether a process still runs. Replaceable for the simulation.</summary>
    public Func<int, bool> IsRunning { get; set; } = pid =>
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return true; }
        catch (ArgumentException) { return false; } // not running
        catch (InvalidOperationException) { return false; }
    };

    /// <summary>Programs whose GPU use is long, steady work: renderers, AI, video encoders.</summary>
    private static readonly string[] ComputeApps =
    [
        "blender", "python", "ffmpeg", "handbrake", "resolve", "comfyui", "ollama", "lmstudio", "stable",
        "octane", "redshift", "vray", "keyshot", "unreal", "furmark", "cinebench", "octanebench", "tensor",
        "topaz", "premiere", "afterfx", "mediaencoder", "obs64", "kdenlive", "whisper",
        // Local AI and benchmarks: llama-server, trtexec and Bionic ran as "Gaming" by load, in 45-300 W bursts (log, 2026-11-26).
        "llama", "koboldcpp", "vllm", "trtexec", "bionic",
    ];

    /// <summary>
    /// Programs that go fullscreen without being games: browsers and media players. Fullscreen Chrome at
    /// ~25% load (a video whose decoding barely shows on the decoder) was counted as Gaming (diagnostic
    /// log, 2026-10-20). They can still count as Gaming through the swinging-load rule (a browser game).
    /// </summary>
    private static readonly string[] FullscreenNotGames =
    [
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "librewolf", "waterfox",
        "vlc", "mpc-hc", "mpc-be", "mpv", "potplayer", "wmplayer", "video.ui", "microsoft.media.player", "kodi", "plex",
        "netflix", "spotify", "powerpnt", "acrobat",
        "msrdc", // Remote Desktop and WSL's Linux windows: counted as Gaming when fullscreen (log, 2026-10-24)
    ];

    /// <summary>Programs from a Steam library (or a game folder) that aren't games; the game list still overrides this.</summary>
    private static readonly string[] SteamNotGames = ["wallpaper32", "wallpaper64", "wallpaperui"]; // ui: its settings window (2026-11-27)

    /// <summary>A 40 %+ load counts as a game only if the program in front uses at least this much of the GPU itself (%):
    /// a windowed Roblox used ~65 %.</summary>
    public const double MinForegroundLoad = 15;
    /// <summary>A background compute program that made it Compute keeps it down to this share: python training at 15-18 %
    /// beside a video crossed the one 15 % line ~35 times in 19 min (log, 2026-12-21 17:59-18:18).</summary>
    public const double ComputeStaysLoad = 5;
    /// <summary>Compute waits this long for its program to pick up again: python training pauses 5-27 s between epochs, and each
    /// pause flipped Compute and Gaming beside an open Roblox, 23 times (logs, 2026-12-21 18:28 to 12-22 09:43).</summary>
    private const int ComputeHoldSeconds = 30;
    private string? _computeName;
    private int _sinceCompute = ComputeHoldSeconds;
    private void Working(string name) => (_computeName, _sinceCompute) = (name, 0);
    /// <summary>The desktop itself: its GPU use is never a game's.</summary>
    private static readonly string[] DesktopPrograms = ["dwm", "explorer", "ReTweak"];

    /// <summary>The program using the GPU most over the last ~10 s ("chrome using 30% of the GPU"), or null; for the reason.</summary>
    public string? Busiest { get; private set; }
    private string? _busiestName;

    /// <summary><see cref="Reason"/>, naming the program busiest on the GPU when the reason doesn't already: what's doing it,
    /// clicked into or not (the dashboard's "Why" line).</summary>
    public string Explained => _busiestName is { } name && !Reason.Contains(name, StringComparison.OrdinalIgnoreCase) ? $"{Reason} · {Busiest}" : Reason;

    private readonly Queue<ActivitySample> _recent = new();
    private ActivityKind _current = ActivityKind.Unknown, _candidate = ActivityKind.Unknown;
    private int _candidateFor;

    public ActivityKind Current => _current;
    /// <summary>Why <see cref="Current"/> was picked, for the dashboard and the diagnostic log.</summary>
    public string Reason { get; private set; } = "";

    /// <summary>Programs that count as Gaming whenever they're in front (<see cref="FanOptions.Games"/>).</summary>
    public IReadOnlyList<string> Games { get; set; } = [];
    /// <summary>Folders whose programs count as games (<see cref="FanOptions.GameFolders"/>); Steam libraries always do.</summary>
    public IReadOnlyList<string> GameFolders { get; set; } = [];
    /// <summary>
    /// The latest reading was a recognised game (list, folder or Steam) in front at light load (a lobby or menu): it
    /// turns busy from 45 % GPU load or 30 % of the power limit (any second), and light again after a minute under 35 %
    /// load and 22 % of the limit.
    /// </summary>
    public bool LightListedGame { get; private set; }
    /// <summary>The recognised game (list, folder or Steam) by program name, for its own learned curve: set when one is seen,
    /// kept through the hold, and by a game found any other way (fullscreen or load) only within it.</summary>
    public string? ListedGame { get; private set; }
    /// <summary>The recognised game running this second, in front or not, whatever the activity: training beside Roblox is
    /// Compute, and 20 min of play went unrecorded (log, 2026-12-22 09:22-09:43). Null when none.</summary>
    public string? RunningGame { get; private set; }

    /// <summary>Why a program counts as a game, or null: on the list, in a Steam library, or in a game folder.</summary>
    public static string? GameSource(IEnumerable<string> games, IEnumerable<string> folders, string? app, string? path)
    {
        if (IsListedGame(games, app)) return "game list";
        if (string.IsNullOrEmpty(path)) return null;
        // Steam apps that aren't games: Wallpaper Engine's window is the desktop, so a click on it read as a game (2026-11-25).
        if (SteamNotGames.Any(n => n.Equals(app, StringComparison.OrdinalIgnoreCase))) return null;
        // Every Steam library, on any drive, keeps its games in steamapps\common (steamapps/common on Linux).
        if (path.Replace('\\', '/').Contains("/steamapps/common/", StringComparison.OrdinalIgnoreCase)) return "Steam library";
        // A whole drive (Add folder can pick C:\) would make every program a game, a browser on YouTube included.
        // Ignored here rather than refused when settings load: a refused setting resets all fan settings.
        return folders.Select(f => f.Trim()).Any(f => Path.GetPathRoot(f) != f && TrustedPaths.IsUnder(path, f)) ? "game folder" : null;
    }

    /// <summary>"RobloxPlayerBeta" matches "robloxplayerbeta.exe" in the list.</summary>
    public static bool IsListedGame(IEnumerable<string> games, string? app) =>
        !string.IsNullOrEmpty(app) && games.Any(g =>
        {
            string name = g.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            return name.Equals(app, StringComparison.OrdinalIgnoreCase);
        });

    public ActivityKind Update(ActivitySample s)
    {
        _recent.Enqueue(s);
        while (_recent.Count > Window) _recent.Dequeue();
        // shortcut: a pid reused within a second of the game's exit reads as still running; rare, and the hold then ends as before.
        bool exited = _ownerPid is int pid && _current == _ownerKind && pid != s.Pid && !IsRunning(pid);
        // A game waits out the grace first (asked for 2026-12-20); video and compute programs end at once.
        if (exited && _current == ActivityKind.Gaming) (_closeGrace, _ownerPid, exited) = (CloseGraceSeconds + 1, null, false);
        if (_closeGrace > 0 && --_closeGrace == 0) exited = true;
        if (exited)
        {
            // Its own seconds would find it again by load or decoder: judged on this second alone, its hold ended.
            while (_recent.Count > 1) _recent.Dequeue();
            (ListedGame, LightListedGame, _sinceListed, _sinceGame) = (null, false, GameHoldSeconds, GameHoldSeconds);
            (_sinceDecoder, _ownerPid, _sinceCompute) = (VideoHoldSeconds + 1, null, ComputeHoldSeconds);
        }

        _namedNow = false;
        var (raw, why) = Classify();
        if (_closeGrace > 0)
        {
            if (raw == ActivityKind.Gaming && _namedNow) _closeGrace = 0; // it (or another game) is back
            else (raw, why) = (ActivityKind.Gaming, $"game closed, waiting {_closeGrace} s in case it reopens");
        }
        if (exited) why = (_current == ActivityKind.Gaming ? "game" : _current == ActivityKind.Video ? "player" : "program") + $" closed · {why}";
        // Counted every second, readings or not: a stretch without them used to freeze the hold (review, 2026-11-03).
        _sinceGame = raw == ActivityKind.Gaming && !why.StartsWith(HeldWhy, StringComparison.Ordinal) ? 0 : _sinceGame + 1;
        if (raw == _current) { _candidateFor = 0; Reason = why; return _current; }
        if (raw != _candidate) { _candidate = raw; _candidateFor = 0; }
        _candidateFor++;
        bool heavier = Rank(raw) > Rank(_current);
        // Unknown -> anything is immediate: there's nothing to protect yet.
        if (_current == ActivityKind.Unknown || exited || (_namedNow && raw == _ownerKind)
            || _candidateFor >= (heavier ? HeavierAfter : LighterAfter))
        {
            _current = raw;
            _candidateFor = 0;
            Reason = why;
            // An activity found later another way isn't this one: the old process mustn't end that.
            if (_current != _ownerKind) _ownerPid = null;
        }
        return _current;
    }

    private const string HeldWhy = "game held: last seen ";

    /// <summary>A browser or player (<see cref="FullscreenNotGames"/>). Short names (arc, vlc, mpv, kodi, plex) whole, longer
    /// ones as a prefix: matching anywhere took "arc" for StarCraft and Warcraft III, and a prefix match on the short ones
    /// dropped ArcheAge behind another window (bug check, 2026-12-07). A prefix still catches mpc-hc64 and PotPlayerMini64.</summary>
    private static bool NotAGame(string name) => FullscreenNotGames.Any(a => a.Length <= 4
        ? name.Equals(a, StringComparison.OrdinalIgnoreCase)
        : name.StartsWith(a, StringComparison.OrdinalIgnoreCase));

    private static int Rank(ActivityKind a) => a switch
    {
        // Compute above Gaming: a render started after a game takes its settings in 3 s, not 15 (review, 2026-11-03).
        ActivityKind.Compute => 5,
        ActivityKind.Gaming => 4,
        ActivityKind.Video => 3,
        ActivityKind.Desktop => 2,
        ActivityKind.Idle => 1,
        _ => 0,
    };

    private (ActivityKind, string) Classify()
    {
        var latest = _recent.Last();
        string? frontSource = GameSource(Games, GameFolders, latest.ProcessName, latest.ProcessPath);
        var (behind, behindSource) = (latest.Running ?? []).Where(p => p.Pid != latest.Pid)
            .Select(p => (Program: p, Source: GameSource(Games, GameFolders, p.Name, p.Path))).FirstOrDefault(p => p.Source is not null);
        RunningGame = frontSource is not null ? latest.ProcessName : behindSource is not null ? behind.Name : null;
        _sinceCompute++;
        double? Avg(Func<ActivitySample, double?> f) =>
            _recent.Select(f).OfType<double>().DefaultIfEmpty(double.NaN).Average() is var a && !double.IsNaN(a) ? a : null;

        double? gpu = Avg(x => x.GpuLoad), dec = Avg(x => x.DecoderLoad), enc = Avg(x => x.EncoderLoad), power = Avg(x => x.PowerFraction);
        if (gpu is not double load) return (ActivityKind.Unknown, "no load readings");
        var powers = _recent.Select(x => x.PowerFraction).OfType<double>().ToList();
        double swing = powers.Count >= 3 ? StdDev(powers) : 0;
        string app = latest.ProcessName ?? "";
        bool fullscreen = latest.Fullscreen;
        string? computeApp = ComputeApps.FirstOrDefault(a => app.Contains(a, StringComparison.OrdinalIgnoreCase));
        // The program in front's own GPU share over the window, null when unknown: the load and fullscreen rules count a game
        // only when it makes the load (dwm at 25 % plus a browser read as Gaming with none running, log 2026-11-30 08:30).
        double? ownLoad = Avg(x => x.ForegroundLoad);
        bool frontIsWorking = !(ownLoad < MinForegroundLoad);
        // Every program's own GPU share averaged over the window (missing seconds count as 0), busiest first.
        var shares = _recent.SelectMany(x => x.Programs ?? new Dictionary<string, double>())
                            .GroupBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                            .Select(g => (Name: g.Key, Load: g.Sum(kv => kv.Value) / _recent.Count))
                            .OrderByDescending(x => x.Load).ToList();
        (_busiestName, Busiest) = shares.FirstOrDefault(x => x.Load >= 5).Name is { } top
            ? (top, $"{top} using {shares[0].Load:F0}% of the GPU") : (null, null);
        // A program on the compute list working in the background: llama-server behind a browser drew up to 290 W as Idle and
        // Desktop (log, 2026-11-26).
        var (bgCompute, bgLoad) = shares.FirstOrDefault(x => ComputeApps.Any(a => x.Name.Contains(a, StringComparison.OrdinalIgnoreCase)));
        // The busiest program that isn't the desktop, a browser or a player: a game rendering behind another window (a second
        // monitor, a click into Discord) still makes the load a game; dwm and a browser alone don't.
        var (worker, workerLoad) = shares.FirstOrDefault(x => !DesktopPrograms.Contains(x.Name, StringComparer.OrdinalIgnoreCase) && !NotAGame(x.Name));
        bool loadIsAGame = frontIsWorking || workerLoad >= MinForegroundLoad;

        // Busy by load or by power: Roblox drew 100-165 W at only 19-32 % GPU load, stayed "light" on Desktop's 40 °C
        // target and pinned the fans at 100 % (log, 2026-10-27 19:54-19:57).
        // Busy from this second's power, light again only after a quiet minute: its scenes alternate ~60 and ~200 W every
        // 10-20 s, and judging both on the 10 s average switched profiles 7 times in 9 minutes, the fans 55 -> 98 -> 30 %
        // each time (20:00-20:09).
        double powerShare = power ?? 0;
        bool busyNow = load >= 45 || powerShare >= 0.30 || latest.PowerFraction >= 0.30;
        _quietSeconds = busyNow ? 0 : _quietSeconds + 1;
        _sinceDecoder = latest.DecoderLoad >= 1 ? 0 : _sinceDecoder + 1;
        bool lightNow = load < 35 && powerShare < 0.22 && _quietSeconds >= LightAfterQuietSeconds;
        // Stays light while Gaming is held after the game leaves the front (15 s) and it isn't busy:
        // switching to another window flipped a lobby to Gaming's profile at 15 % load (log, 2026-10-27 18:51).
        bool wasLight = LightListedGame && _current == ActivityKind.Gaming;
        // A game still rendering behind another window (a second monitor, an alt-tab) is found by load or fullscreen: its
        // name stays for the hold, or each switch swapped its curve for Gaming's and restarted the window (review, 2026-11-20).
        _sinceListed++;
        string? keptGame = _sinceListed < GameHoldSeconds ? ListedGame : null;
        LightListedGame = wasLight && !busyNow;
        // Before the game list when it out-works the game in front: python at ~30 % behind Roblox at 5-10 % switched Gaming and
        // Compute 20 times in 23 min, the fans moving 11-18 times a minute (log, 2026-12-05 10:07-10:30).
        if (bgCompute is not null && bgLoad >= MinForegroundLoad && bgLoad > ownLoad) // unknown share: the game wins
        {
            Working(bgCompute);
            return (ActivityKind.Compute, $"{bgCompute} using {bgLoad:F0}% of the GPU");
        }
        // A game from the user's list in front is Gaming at any load, so a lobby counts too (Roblox open at 56 W read as
        // Desktop, 2026-10-27). Before the steady-load Compute rule: a GPU-bound windowed game is still a game.
        if (frontSource is { } source)
        {
            // A band, not a line: Roblox at 83-125 W wobbled across a single 40 % line, and each crossing swapped the
            // Desktop and Gaming profiles, swinging the fans 55 -> 71 -> 30 % in 12 s (log, 2026-10-27).
            LightListedGame = wasLight ? !busyNow : lightNow;
            (ListedGame, _sinceListed) = (app, 0);
            Own(ActivityKind.Gaming, latest.Pid);
            return (ActivityKind.Gaming, $"{app} ({source}) at {load:F0}% load");
        }
        // After the game list: a game the user listed whose name holds "python" or "unreal" (Ren'Py, Unreal Gold) read as
        // Compute however it was listed (bug check, 2026-12-07).
        // This second too, not only the 10 s average: a render starting at 90 % took ~10 s to average 20 %.
        if (computeApp is not null && (load >= 20 || latest.GpuLoad >= 20)) { Working(app); Own(ActivityKind.Compute, latest.Pid); return (ActivityKind.Compute, $"{app} with {load:F0}% GPU load"); }
        // After the game list: a game in front stays Gaming while an AI tool idles or does less beside it.
        if (bgCompute is not null && bgLoad >= (_current == ActivityKind.Compute ? ComputeStaysLoad : MinForegroundLoad))
        {
            Working(bgCompute);
            return (ActivityKind.Compute, $"{bgCompute} using {bgLoad:F0}% of the GPU");
        }
        // Paused, not closed (Linux lists no programs: the time alone). A game in front was found above, and doesn't wait.
        if (_current == ActivityKind.Compute && _sinceCompute < ComputeHoldSeconds
            && (latest.Running is not { Count: > 0 } running || running.Any(p => p.Name.Equals(_computeName, StringComparison.OrdinalIgnoreCase))))
            return (ActivityKind.Compute, $"{_computeName} paused {_sinceCompute} s ago");
        if (enc >= 20 && !fullscreen) return (ActivityKind.Compute, $"video encoder at {enc:F0}%");
        // A recognised game running but not in front (behind a video, minimized, on another screen) is still Gaming, asked for
        // 2026-12-13: Roblox behind a video had flipped Gaming and Video 48 times in 17 days (logs, 2026-11-23 to 12-10).
        // After the compute rules (a render beats it), before the video rule (it beats a video).
        if (behindSource is not null)
        {
            LightListedGame = wasLight ? !busyNow : lightNow;
            (ListedGame, _sinceListed) = (behind.Name, 0);
            Own(ActivityKind.Gaming, behind.Pid);
            return (ActivityKind.Gaming, $"{behind.Name} ({behindSource}) running, not in front, at {load:F0}% load");
        }
        // Not from Gaming: a game still rendering at 99 % with another window in front turned into Compute after 15 s
        // and took Compute's settings (Hogwarts Legacy, 2026-10-27). Renders are still caught by name above.
        if (load >= 85 && swing < 0.03 && !fullscreen && _current != ActivityKind.Gaming)
            return (ActivityKind.Compute, $"steady {load:F0}% load");
        // Counted in seconds, not averaged: an RTX 5080 decodes YouTube at 1 % with the odd 0 % second (whole percents
        // only), and reads exactly 0 with nothing playing. A 1 % average fell short in 82 of 111 ten-second windows of a
        // real recording (2026-10-24), flipping to Desktop 13 times in 27 min; the fewest active seconds was 5 of 10.
        int decActive = _recent.Count(x => x.DecoderLoad >= 1);
        // Not within a game's hold: playing Roblox beside a video, a glance at the video flipped Gaming -> Video -> Gaming 20
        // times in 2 days, back within a minute each time (logs, 2026-11-26 to 11-28). A minute of video alone is Video.
        bool gameHeld = _current == ActivityKind.Gaming && _sinceGame < GameHoldSeconds;
        if (decActive >= 3 && load < 50 && !gameHeld)
        {
            // Owned only by a browser or player in front: a video playing behind another program isn't that program's.
            if (NotAGame(app)) Own(ActivityKind.Video, latest.Pid);
            return (ActivityKind.Video, $"video decoder active {decActive} of the last {_recent.Count} s");
        }
        bool notGame = NotAGame(app);
        // Not the listed game any more: a lobby's "light" stayed on another app at 40-44 % and gave it Desktop's profile (review).
        if (fullscreen && load >= 25 && !notGame && frontIsWorking) { (LightListedGame, ListedGame) = (false, keptGame); return (ActivityKind.Gaming, $"fullscreen {app} at {load:F0}% load"); }
        // Any 40 %+ load left after Compute and Video is a game, steady or not. Requiring the power to swing dropped a
        // windowed game running steady at ~240 W to Desktop 13 times (log, 2026-10-26), and the Desktop target sent
        // the fans to 100 % for 10 minutes. Steady compute work is caught by the rules above.
        // Only when a program that isn't the desktop makes the load (loadIsAGame): dwm and a browser at 52 % weren't a game.
        if (load >= 40 && loadIsAGame)
        {
            (LightListedGame, ListedGame) = (false, keptGame);
            if (!frontIsWorking && worker is not null)
            {
                // The recognised game doing the work keeps its own curve past the hold: Roblox at 70 % behind another window
                // took Gaming's after a minute, the fans 43 -> 67 % at the same 65 °C (log, 2026-12-07 10:00).
                if (IsListedGame(Games, worker) || string.Equals(worker, ListedGame, StringComparison.OrdinalIgnoreCase))
                    (ListedGame, _sinceListed) = (worker, 0);
                return (ActivityKind.Gaming, $"{worker} using {workerLoad:F0}% of the GPU, not in front");
            }
            return (ActivityKind.Gaming, swing >= 0.03 ? $"{load:F0}% load, power swinging ±{swing * 100:F0}%" : $"{load:F0}% load, steady");
        }
        // A game stays a game through loading screens, menus and alt-tabs until a minute after it was last seen: 37 of 63
        // drops to Desktop or Video lasted under 15 s, each swinging the target 65 -> 45 °C and back (log, 2026-10-31 to
        // 11-03). From when a game rule last matched (10 s averages), not the last busy second: that never held after a
        // calm lobby, and a power spike a minute held it forever. After the rules that find a game, or holding would hide
        // that it is still running; the video rule above gives way to it.
        if (_current == ActivityKind.Gaming && _sinceGame < GameHoldSeconds)
            return (ActivityKind.Gaming, $"{HeldWhy}{_sinceGame} s ago");
        // Held a minute after the decoder's last active second: steady playback (17 % load, 60 W throughout) read 0 % for
        // up to 48 s at a time, which dropped Video to Desktop 9 times in 15 min (log, 2026-10-28 21:57-22:13). After the
        // game rules, so it only stands in for Desktop or Idle: a game started after a video waited out the minute.
        if (_current == ActivityKind.Video && _sinceDecoder <= VideoHoldSeconds)
            return (ActivityKind.Video, $"video decoder active {_sinceDecoder} s ago");
        // Idle with hysteresis: idle load wanders around 3-7%, which flipped Idle/Desktop every 15-30 s (log, 2026-10-20).
        bool idle = _current == ActivityKind.Idle
            ? load < 10 && (power ?? 0) < 0.18 && (dec ?? 0) < 3
            : load < 5 && (power ?? 0) < 0.15 && (dec ?? 0) < 2;
        if (idle) return (ActivityKind.Idle, $"{load:F0}% load");
        return (ActivityKind.Desktop, $"{load:F0}% load");
    }

    private static double StdDev(List<double> v)
    {
        double mean = v.Average();
        return Math.Sqrt(v.Average(x => (x - mean) * (x - mean)));
    }
}

/// <summary>
/// How much airflow this card needs at each power level, learned while Auto holds its target.
/// The proportional-integral loop ends up carrying a steady offset when the built-in estimate
/// (25% + 55% x power) is off for this card and case; that offset is moved slowly into this table,
/// so next time the fans start at the right speed. Twelve buckets over 0-120% of the power limit.
/// </summary>
public sealed class AirflowModel
{
    public const int Buckets = 12;
    private readonly double MaxCorrection;
    private readonly double[] _correction = new double[Buckets];

    /// <param name="maxCorrection">How far each bucket may move from the built-in estimate (fan %).</param>
    public AirflowModel(double maxCorrection = 30) => MaxCorrection = maxCorrection;

    /// <summary>Forgets everything learned.</summary>
    public void Clear() => Array.Clear(_correction);

    /// <summary>
    /// Keeps <paramref name="baseAt"/> plus this correction rising with power at the bucket points, after a lesson moved
    /// it: down (<paramref name="lowered"/>) brings the buckets below along, up raises the ones above. More power never
    /// gets less fan, and the feed-forward reads one point instead of a maximum that jumps between buckets on bursts.
    /// </summary>
    public void KeepRising(Func<double, double> baseAt, bool lowered)
    {
        double Q(int i) => i * 1.2 / (Buckets - 1);
        if (lowered)
            for (int i = Buckets - 2; i >= 0; i--)
                _correction[i] = Math.Clamp(Math.Min(_correction[i], baseAt(Q(i + 1)) + _correction[i + 1] - baseAt(Q(i))), -MaxCorrection, MaxCorrection);
        else
            for (int i = 1; i < Buckets; i++)
                _correction[i] = Math.Clamp(Math.Max(_correction[i], baseAt(Q(i - 1)) + _correction[i - 1] - baseAt(Q(i))), -MaxCorrection, MaxCorrection);
    }

    /// <summary>The learned correction alone at this power (fan %), without the built-in estimate.</summary>
    public double Correction(double powerFraction) => Interpolate(Math.Clamp(powerFraction, 0, 1.2));

    public IReadOnlyList<double> Corrections => _correction;

    public void Load(IReadOnlyList<double>? saved)
    {
        if (saved is null || saved.Count != Buckets) return;
        // A damaged file (NaN, ∞) must not poison every estimate: such entries are relearned from zero.
        for (int i = 0; i < Buckets; i++) _correction[i] = double.IsFinite(saved[i]) ? Math.Clamp(saved[i], -MaxCorrection, MaxCorrection) : 0;
    }

    /// <summary>Fan % the card needs at this power, before temperature feedback.</summary>
    public double Estimate(double powerFraction)
    {
        double p = Math.Clamp(powerFraction, 0, 1.2);
        // Never less for more load: with only gaming power learned, the unlearned buckets above it estimated lower,
        // and the look-ahead then dropped the fans 99% → 87% as a game's load came back after a dip (2026-10-21).
        // Raw is linear between bucket points, so its max over [0, p] is at p or at one of them.
        double Raw(double q) => 25 + 55 * Math.Min(q, 1) + Interpolate(q);
        double estimate = Raw(p);
        for (int i = 0; i < Buckets && i * 1.2 / (Buckets - 1) <= p; i++) estimate = Math.Max(estimate, Raw(i * 1.2 / (Buckets - 1)));
        return estimate;
    }

    /// <summary>
    /// Raises <see cref="Estimate"/> at this power by exactly <paramref name="amount"/>, spread over the two
    /// neighbouring buckets, so the controller can take the same amount out of its integral with no jump.
    /// Returns how much was actually moved (less when a bucket hits its limit).
    /// </summary>
    public double Learn(double powerFraction, double amount)
    {
        double p = Math.Clamp(powerFraction, 0, 1.2);
        double x = p / 1.2 * (Buckets - 1);
        int i = Math.Min((int)Math.Floor(x), Buckets - 1);
        double f = i + 1 < Buckets ? x - i : 0;
        double before = Interpolate(p);
        // Interpolate(p) = c[i]·(1-f) + c[i+1]·f, so adding k·(1-f) and k·f raises it by k·((1-f)² + f²).
        double k = amount / ((1 - f) * (1 - f) + f * f);
        _correction[i] = Math.Clamp(_correction[i] + k * (1 - f), -MaxCorrection, MaxCorrection);
        if (i + 1 < Buckets) _correction[i + 1] = Math.Clamp(_correction[i + 1] + k * f, -MaxCorrection, MaxCorrection);
        return Interpolate(p) - before;
    }

    private double Interpolate(double p)
    {
        double x = p / 1.2 * (Buckets - 1);
        int i = Math.Clamp((int)Math.Floor(x), 0, Buckets - 1);
        double f = x - i;
        return i + 1 < Buckets ? _correction[i] * (1 - f) + _correction[i + 1] * f : _correction[i];
    }
}
