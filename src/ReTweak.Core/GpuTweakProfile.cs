using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace ReTweak.Core;

/// <summary>
/// The fan curve from a GPU Tweak III profile export (.xml): each fan's points (FanService for fan 1, Fan2Service for fan 2,
/// GPUTempN / FanDutyN, by GPU core temperature). ReTweak drives every fan at one speed, so the two are combined at the
/// higher speed at each temperature; Fan3/Fan4Service are left out (GT III writes them for cards with two fan channels too,
/// like the RTX 5080 Astral it was checked on). Five points come out, the Settings editor's: a curve with another number is
/// resampled at five evenly spaced temperatures. Only the fan curve is read: never the clocks or the voltage curve.
/// </summary>
public static class GpuTweakProfile
{
    public const int Points = 5;

    /// <param name="Profile">The GT III profile's name.</param>
    /// <param name="Curve">Five points, checked as the Settings dialog checks a curve.</param>
    /// <param name="Note">What was combined or resampled, for the user; empty when it was taken as is.</param>
    public sealed record Imported(string Profile, IReadOnlyList<FanPoint> Curve, string Note);

    /// <summary>Reads <paramref name="path"/>; throws <see cref="InvalidDataException"/> saying what's wrong.</summary>
    public static Imported Read(string path)
    {
        XDocument doc;
        try
        {
            // A settings file from anywhere: no DTDs, no external entities, and small (GT III's are a few kB).
            if (new FileInfo(path).Length > 1_000_000) throw new IOException("over 1 MB");
            // GT III writes <?xml version="1"?>, which the XML reader refuses ("1.0" only): the declaration is dropped.
            string text = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), @"^\s*<\?xml[^>]*\?>", "");
            var xs = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1_000_000 };
            using var reader = XmlReader.Create(new StringReader(text), xs);
            doc = XDocument.Load(reader);
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"not a readable GPU Tweak III profile: {ex.Message}");
        }

        // The first profile with a fan curve: an export holds the profile it was saved from.
        var profile = doc.Descendants().FirstOrDefault(e => e.Name.LocalName.StartsWith("UserProfile", StringComparison.Ordinal)
                                                           && e.Element("FanService") is not null)
                      ?? throw new InvalidDataException("no GPU Tweak III profile with a fan curve in it");
        string name = (string?)profile.Attribute("name") ?? profile.Name.LocalName;
        var fans = new[] { "FanService", "Fan2Service" }.Select(n => profile.Element(n)).OfType<XElement>().Select(Nodes).ToList();
        if (fans.Any(f => f.Count < 2)) throw new InvalidDataException("a fan curve with fewer than two points");

        // Every temperature any fan has a point at, each at the highest speed of the fans there.
        var temps = fans.SelectMany(f => f.Select(p => p.TempC)).Distinct().Order().ToList();
        double Speed(double t) => fans.Max(f => At(f, t));
        var notes = new List<string>();
        if (fans.Count > 1 && temps.Any(t => fans.Select(f => At(f, t)).Distinct().Count() > 1))
            notes.Add("fan 1 and fan 2 differ, so the higher speed is kept at each point (ReTweak runs both fans at one speed)");
        if (temps.Count != Points)
        {
            double lo = temps[0], hi = temps[^1];
            temps = Enumerable.Range(0, Points).Select(i => Math.Round(lo + (hi - lo) * i / (Points - 1))).Distinct().ToList();
            if (temps.Count != Points) throw new InvalidDataException($"the curve spans {lo:0}-{hi:0} °C, too little for {Points} points");
            notes.Add($"resampled to {Points} points");
        }
        var curve = temps.Select(t => new FanPoint(t, (int)Math.Round(Math.Clamp(Speed(t), 0, 100)))).ToList();
        if (new FanOptions { Curve = curve }.Validate() is { } why) throw new InvalidDataException(why);
        return new(name, curve, string.Join("; ", notes));
    }

    private static List<FanPoint> Nodes(XElement fan)
    {
        int count = int.TryParse((string?)fan.Attribute("FanNodeCounts"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0;
        var points = new List<FanPoint>();
        for (int i = 0; i < count && i < 32; i++)
        {
            if (!double.TryParse((string?)fan.Attribute($"GPUTemp{i}"), NumberStyles.Float, CultureInfo.InvariantCulture, out double t)
                || !int.TryParse((string?)fan.Attribute($"FanDuty{i}"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int d))
                throw new InvalidDataException($"{fan.Name.LocalName}: point {i + 1} isn't a temperature and a speed");
            points.Add(new(t, d));
        }
        return points;
    }

    /// <summary>The fan speed of <paramref name="curve"/> at <paramref name="tempC"/>, held flat beyond its ends.</summary>
    private static double At(List<FanPoint> curve, double tempC)
    {
        if (tempC <= curve[0].TempC) return curve[0].Percent;
        for (int i = 1; i < curve.Count; i++)
            if (tempC <= curve[i].TempC)
            {
                var (a, b) = (curve[i - 1], curve[i]);
                return b.TempC == a.TempC ? b.Percent : a.Percent + (b.Percent - a.Percent) * (tempC - a.TempC) / (b.TempC - a.TempC);
            }
        return curve[^1].Percent;
    }
}
