using System.Globalization;

namespace ReTweak.Core;

/// <summary>Appends every raw connector frame to a CSV file for later analysis. Thread-safe.</summary>
public sealed class CsvLogger : IDisposable
{
    private readonly StreamWriter _w;
    private bool _disposed;

    public string Path { get; }

    public CsvLogger(string path)
    {
        Path = path;
        if (System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) is { Length: > 0 } dir)
        {
            // The folder comes from user-editable settings: an elevated ReTweak only writes inside the user's
            // profile, never through a junction, and never appends through a planted link.
            if (!TrustedPaths.IsAllowedUserFolder(dir))
                throw new UnauthorizedAccessException($"Not logging to {dir}: running as administrator, logs must go to a plain folder in your profile.");
            Directory.CreateDirectory(dir);
        }
        bool fresh;
        // Held while the file is opened: once open, the handle is the file, whatever happens to the path.
        using (TrustedPaths.HoldPlainFolder(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!))
        {
            // Not guarded by Exists: that's false for a link to a missing file, and the open below would create the target.
            // A missing file reads as -1 here.
            var attrs = new FileInfo(path).Attributes;
            if ((int)attrs != -1 && (attrs & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"{path} is a link; not appending to it.");
            fresh = !File.Exists(path);
            // The check above and the open are two steps, and the folder hold doesn't hold the file: checked again on the
            // handle before anything is written, so a file swapped for a link in between isn't appended through (review).
            var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            if (TrustedPaths.IsElevated && !TrustedPaths.OpenedAsNamed(fs.SafeFileHandle, path))
            {
                fs.Dispose();
                throw new IOException($"{path} is a link; not appending to it.");
            }
            _w = new StreamWriter(fs) { AutoFlush = true };
        }
        if (fresh)
            _w.WriteLine("time," + string.Join(",", Enumerable.Range(1, ConnectorReading.PinCount).Select(i => $"v{i},a{i}")) + ",total_a,total_w,bad_pins");
    }

    /// <summary>A file in <paramref name="folder"/> named for today, e.g. retweak-2026-10-18.csv (appended if it exists).</summary>
    public static CsvLogger Daily(string folder) =>
        new(System.IO.Path.Combine(folder, $"retweak-{DateTime.Now:yyyy-MM-dd}.csv"));

    public void Write(ConnectorFrame f)
    {
        var inv = CultureInfo.InvariantCulture;
        var cells = f.Raw.Pins.SelectMany(p => new[] { p.Volts.ToString("F3", inv), p.Amps.ToString("F3", inv) });
        // Pins whose read was bad (e.g. "3;5"), so --replay skips them as the live alert engine did.
        string bad = string.Join(";", f.Raw.Pins.Where(p => !p.Valid).Select(p => p.Pin));
        string line = $"{f.Time:O},{string.Join(",", cells)},{f.Raw.TotalAmps.ToString("F3", inv)},{f.Raw.TotalWatts.ToString("F1", inv)},{bad}";
        lock (_w)
        {
            if (!_disposed) _w.WriteLine(line); // may race with Dispose when logging is switched off
        }
    }

    /// <summary>
    /// One row written by <see cref="Write"/>: its time and raw reading (smoothing isn't logged). Rows from before the
    /// bad_pins column read with every pin valid. Throws <see cref="FormatException"/> on a row that isn't one.
    /// </summary>
    public static (DateTime Time, ConnectorReading Raw) Parse(string line)
    {
        var inv = CultureInfo.InvariantCulture;
        var c = line.Split(',');
        if (c.Length < 1 + 2 * ConnectorReading.PinCount) throw new FormatException($"{c.Length} columns, not a connector row");
        var time = DateTime.Parse(c[0], inv, DateTimeStyles.RoundtripKind);
        // After time, the pins, total_a and total_w: bad_pins lists pins with a bad read.
        int badColumn = 1 + 2 * ConnectorReading.PinCount + 2;
        var bad = c.Length > badColumn ? c[badColumn].Split(';', StringSplitOptions.RemoveEmptyEntries) : [];
        var pins = Enumerable.Range(0, ConnectorReading.PinCount)
            .Select(i => new PinReading(i + 1, double.Parse(c[1 + 2 * i], inv), double.Parse(c[2 + 2 * i], inv), !bad.Contains($"{i + 1}")))
            .ToList();
        return (time, new ConnectorReading(pins));
    }

    public void Dispose()
    {
        lock (_w)
        {
            if (_disposed) return;
            _disposed = true;
            _w.Dispose();
        }
    }
}
