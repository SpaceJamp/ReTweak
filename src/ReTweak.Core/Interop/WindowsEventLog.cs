using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace ReTweak.Core.Interop;

/// <summary>A driver error from the system's own records: when, where it came from, and what it said.</summary>
public sealed record DriverError(DateTime Time, string Source, string Detail);

/// <summary>
/// NVIDIA driver errors from the Windows System event log (wevtapi, read-only): the driver's own errors and warnings
/// (nvlddmkm, e.g. event 153 "Error occurred on GPUID: 100") and Windows resetting it (Display 4101, "display
/// driver stopped responding and has successfully recovered").
/// </summary>
public static unsafe partial class WindowsEventLog
{
    private const string Ns = "{http://schemas.microsoft.com/win/2004/08/events/event}";

    /// <summary>Errors logged after <paramref name="since"/> (UTC), oldest first. Empty if the log can't be read.</summary>
    public static List<DriverError> DriverErrorsSince(DateTime since)
    {
        string query = "*[System[(Provider[@Name='nvlddmkm'] or (Provider[@Name='Display'] and EventID=4101))" +
                       $" and (Level=1 or Level=2 or Level=3) and TimeCreated[@SystemTime>'{since:yyyy-MM-ddTHH:mm:ss.fffffff}Z']]]";
        var found = new List<DriverError>();
        nint results = EvtQuery(0, "System", query, 0x1 /* EvtQueryChannelPath */);
        if (results == 0)
        {
            // Not "no errors": the query itself failed. Said, so a silent log isn't read as a clean one.
            Diag.Debug(DiagCategory.Driver, "driver error log not readable", new { error = Marshal.GetLastPInvokeError() });
            return found;
        }
        try
        {
            nint evt;
            while (EvtNext(results, 1, &evt, 0, 0, out int returned) && returned == 1)
            {
                // One event that won't parse is skipped: unguarded it threw out of every tick for a day (review, 2026-11-03).
                try { if (Parse(Render(evt)) is { } e) found.Add(e); }
                catch (System.Xml.XmlException ex) { Diag.Debug(DiagCategory.Driver, "driver error event skipped", new { ex.Message }); }
                finally { EvtClose(evt); }
            }
        }
        finally { EvtClose(results); }
        return found;
    }

    private static string Render(nint evt)
    {
        EvtRender(0, evt, 1 /* EvtRenderEventXml */, 0, null, out int bytes, out _); // asks for the size
        char[] buf = new char[bytes / 2 + 1];
        fixed (char* p = buf)
            return EvtRender(0, evt, 1, buf.Length * 2, p, out bytes, out _) ? new string(p, 0, Math.Max(0, bytes / 2 - 1)) : "";
    }

    /// <summary>One event's XML as a DriverError. Public for the simulation.</summary>
    public static DriverError? Parse(string xml)
    {
        if (xml.Length == 0) return null;
        var root = XElement.Parse(xml);
        var system = root.Element(Ns + "System");
        string provider = system?.Element(Ns + "Provider")?.Attribute("Name")?.Value ?? "?";
        string id = system?.Element(Ns + "EventID")?.Value ?? "?";
        var time = DateTime.TryParse(system?.Element(Ns + "TimeCreated")?.Attribute("SystemTime")?.Value, null,
                                     System.Globalization.DateTimeStyles.AdjustToUniversal, out var t) ? t : DateTime.UtcNow;
        // The text parts; nvlddmkm also stores a binary dump as a long row of numbers, which says nothing here.
        var data = root.Element(Ns + "EventData")?.Elements(Ns + "Data").Select(d => d.Value.Trim())
                       .Where(v => v.Length > 0 && v.Any(char.IsLetter)) ?? [];
        return new DriverError(time, $"{provider} {id}", string.Join(" · ", data));
    }

    [LibraryImport("wevtapi.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint EvtQuery(nint session, string path, string query, int flags);

    [LibraryImport("wevtapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtNext(nint resultSet, int size, nint* events, int timeout, int flags, out int returned);

    [LibraryImport("wevtapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtRender(nint context, nint fragment, int flags, int bufferSize, char* buffer, out int bufferUsed, out int propertyCount);

    [LibraryImport("wevtapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtClose(nint handle);
}
