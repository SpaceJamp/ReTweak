using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ReTweak.Core.Interop;

/// <summary>The program in front: its process name and whether its window fills its monitor.</summary>
/// <summary><paramref name="ProcessPath"/>: the program's full path, for game folders and Steam libraries; null if Windows won't say.
/// <paramref name="Pid"/>: its process id, to find its own share of the GPU (ReTweak's own window too, with no name).</summary>
public readonly record struct ForegroundApp(string? ProcessName, bool Fullscreen, string? ProcessPath = null, int? Pid = null)
{
    public static readonly ForegroundApp None = new(null, false);
}

/// <summary>
/// Reads the foreground window for activity detection (on Linux, a running Steam game instead). Local only: the name is
/// used to tell a game from a render and never leaves the PC (it does appear in the diagnostic log when that's on).
/// </summary>
public static unsafe partial class Foreground
{
    private static int _cachedPid;
    private static string? _cachedName, _cachedPath;

    public static ForegroundApp Read()
    {
        if (OperatingSystem.IsLinux()) return SteamGameLinux("/proc");
        if (!OperatingSystem.IsWindows()) return ForegroundApp.None;
        try
        {
            nint hwnd = GetForegroundWindow();
            if (hwnd == 0) return ForegroundApp.None;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return ForegroundApp.None;
            if (pid == Environment.ProcessId) return ForegroundApp.None with { Pid = (int)pid }; // ReTweak's own window: no app
            if (pid != _cachedPid)
            {
                using var p = Process.GetProcessById((int)pid);
                (_cachedPid, _cachedName, _cachedPath) = ((int)pid, p.ProcessName, ImagePath(pid));
            }
            return new ForegroundApp(_cachedName, IsFullscreen(hwnd), _cachedPath, (int)pid);
        }
        catch (Exception) { return ForegroundApp.None; } // process exited, access denied: not worth failing a tick
    }

    private static readonly Lock NameLock = new();
    private static readonly Dictionary<int, (string? Name, long At)> Names = [];

    /// <summary>
    /// A process's name by id, or null if it's gone or not ours to read. Cached for a minute: the activity rules ask for every
    /// program using the GPU each second. shortcut: a reused process id can show the old name for up to a minute, harmless
    /// for telling a game from a render; key on the start time too if a name ever decides anything risky.
    /// </summary>
    public static string? NameOf(int pid)
    {
        long now = Environment.TickCount64;
        lock (NameLock)
            if (Names.TryGetValue(pid, out var hit) && now - hit.At < 60_000) return hit.Name;
        string? name;
        try { using var p = Process.GetProcessById(pid); name = p.ProcessName; }
        catch (Exception) { name = null; } // exited, or not ours to read
        lock (NameLock)
        {
            if (Names.Count > 256) Names.Clear();
            Names[pid] = (name, now);
        }
        return name;
    }

    private static readonly Lock RunLock = new();
    private static IReadOnlyList<RunningProcess> _running = [];
    // Not long.MinValue: now minus that overflows to a negative age, so the list never left empty (bug check, 2026-12-19).
    private static long _runningAt = -5000;
    private static readonly Dictionary<int, string?> Paths = [];

    /// <summary>
    /// Every running program with its path (Windows; empty elsewhere), refreshed every 5 s: a game runs as Gaming without
    /// being in front (asked for 2026-12-13). Paths cached by process id, dropped when it exits. shortcut: a process id
    /// reused within 5 s keeps the old path until the next exit; key on the start time if that ever matters.
    /// </summary>
    public static IReadOnlyList<RunningProcess> Running()
    {
        if (!OperatingSystem.IsWindows()) return [];
        long now = Environment.TickCount64;
        lock (RunLock)
        {
            if (now - _runningAt < 5000) return _running;
            var list = new List<RunningProcess>();
            var alive = new HashSet<int>();
            foreach (var p in Process.GetProcesses())
                using (p)
                {
                    try
                    {
                        int id = p.Id;
                        alive.Add(id);
                        if (!Paths.TryGetValue(id, out var path)) Paths[id] = path = ImagePath((uint)id);
                        list.Add(new(id, p.ProcessName, path));
                    }
                    catch (InvalidOperationException) { } // exited while listed
                }
            foreach (int gone in Paths.Keys.Where(k => !alive.Contains(k)).ToList()) Paths.Remove(gone);
            (_running, _runningAt) = (list, now);
            return list;
        }
    }

    private static readonly Lock ProcLock = new();
    private static readonly Dictionary<int, string?> ProcGames = []; // pid -> the Steam game path in its command line, or null
    private static string? _procRoot;
    private static int _procScans;

    /// <summary>
    /// Linux: Wayland doesn't tell one program which window another has in front, so instead: the first running process
    /// started from a Steam library. Native games run from steamapps/common; Proton games' command lines carry the game's
    /// path (Z:\...\steamapps\common\...). Proton and the Steam Linux Runtime live there too and are skipped. Each process's
    /// command line is read once (non-games again every 10 s, in case they exec'd into a game); a scan just lists
    /// <paramref name="procRoot"/>. Public for the simulation, which passes a fake /proc.
    /// </summary>
    public static ForegroundApp SteamGameLinux(string procRoot)
    {
        lock (ProcLock)
        {
            if (procRoot != _procRoot) { ProcGames.Clear(); _procRoot = procRoot; }
            if (++_procScans % 10 == 0)
                foreach (int pid in ProcGames.Where(p => p.Value is null).Select(p => p.Key).ToList()) ProcGames.Remove(pid);
            var running = new HashSet<int>();
            string? found = null;
            int foundPid = 0;
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(procRoot))
                {
                    if (!int.TryParse(Path.GetFileName(dir), out int pid)) continue;
                    running.Add(pid);
                    if (!ProcGames.TryGetValue(pid, out var path)) ProcGames[pid] = path = SteamGamePath(Path.Combine(dir, "cmdline"));
                    if (found is null && path is not null) (found, foundPid) = (path, pid);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ForegroundApp.None; }
            foreach (int gone in ProcGames.Keys.Where(k => !running.Contains(k)).ToList()) ProcGames.Remove(gone);
            // With its pid: the name is the game's Steam folder, which no process is called, so its GPU share read 0 (bug check, 2026-12-07).
            return found is null ? ForegroundApp.None : new ForegroundApp(SteamGameName(found), false, found, foundPid);
        }
    }

    /// <summary>
    /// The program, when it's in a Steam game's folder (not Proton, the runtime or SteamVR), or the .exe Proton was given: not
    /// any argument, or an editor opening a file in there counted as the game (review, 2026-11-03).
    /// </summary>
    private static string? SteamGamePath(string cmdlineFile)
    {
        string cmdline;
        try { cmdline = File.ReadAllText(cmdlineFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; } // exited, or not ours to read
        var args = cmdline.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        // The script a shell or interpreter runs counts as the program too: native games start through launch scripts
        // (/bin/sh .../steamapps/common/Game/start.sh).
        bool interpreter = args.Length > 1 && Path.GetFileName(args[0]) is "sh" or "bash" or "dash" or "zsh" or "python" or "python3";
        for (int i = 0; i < args.Length; i++)
            if ((i == 0 || (i == 1 && interpreter) || args[i].EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) && SteamGameName(args[i]) is { } name
                && !name.StartsWith("Proton", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("SteamLinuxRuntime", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("Steamworks", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("SteamVR", StringComparison.OrdinalIgnoreCase))
                return args[i];
        return null;
    }

    /// <summary>The game's folder name after steamapps/common (either slash), or null for any other path.</summary>
    private static string? SteamGameName(string path)
    {
        int at = path.Replace('\\', '/').IndexOf("/steamapps/common/", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var rest = path[(at + "/steamapps/common/".Length)..].Split('/', '\\');
        return rest.Length > 1 && rest[0].Length > 0 ? rest[0] : null; // a file inside the game's folder, not the folder itself
    }

    /// <summary>
    /// The program's full path. Limited query rights only, which Windows grants even for games with anti-cheat that
    /// refuse a full open (what Process.MainModule needs). Null if refused anyway.
    /// </summary>
    private static string? ImagePath(uint pid)
    {
        nint h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == 0) return null;
        try
        {
            char* buf = stackalloc char[1024];
            uint len = 1024;
            return QueryFullProcessImageNameW(h, 0, buf, ref len) ? new string(buf, 0, (int)len) : null;
        }
        finally { CloseHandle(h); }
    }

    private static bool IsFullscreen(nint hwnd)
    {
        // The desktop and taskbar cover the screen too but aren't an app.
        char* buf = stackalloc char[64];
        int n = GetClassNameW(hwnd, buf, 64);
        var name = new ReadOnlySpan<char>(buf, Math.Max(0, n));
        if (name.SequenceEqual("Progman") || name.SequenceEqual("WorkerW") || name.SequenceEqual("Shell_TrayWnd")) return false;

        if (!GetWindowRect(hwnd, out var r)) return false;
        nint monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(monitor, ref info)) return false;
        var m = info.Monitor;
        return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }

    [LibraryImport("user32.dll")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")] private static partial uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetWindowRect(nint hwnd, out Rect rect);
    [LibraryImport("user32.dll")] private static partial nint MonitorFromWindow(nint hwnd, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [LibraryImport("user32.dll")] private static partial int GetClassNameW(nint hwnd, char* name, int max);
    [LibraryImport("kernel32.dll")] private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool QueryFullProcessImageNameW(nint process, uint flags, char* name, ref uint size);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseHandle(nint handle);
}
