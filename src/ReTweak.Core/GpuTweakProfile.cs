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
    private const int MaxChars = 1_000_000, MaxNodes = 32;

    /// <param name="Profile">The GT III profile's name.</param>
    /// <param name="Curve">Five points, checked as the Settings dialog checks a curve.</param>
    /// <param name="Note">What was combined, lifted or resampled, for the user; empty when it was taken as is.</param>
    public sealed record Imported(string Profile, IReadOnlyList<FanPoint> Curve, string Note);

    /// <summary>Reads <paramref name="path"/>; throws <see cref="InvalidDataException"/> saying what's wrong.</summary>
    public static Imported Read(string path)
    {
        XDocument doc;
        try
        {
            // A settings file from anywhere: no DTDs, no external entities, and small (GT III's are a few kB). Read up to the
            // cap, not by its length: a device or pipe reports 0 and never ends (review, 2026-11-03).
            string text;
            using (var reader = new StreamReader(path))
            {
                var buf = new char[MaxChars + 1];
                int n = reader.ReadBlock(buf, 0, buf.Length);
                if (n > MaxChars) throw new IOException("over 1 MB");
                text = new string(buf, 0, n);
            }
            // GT III writes <?xml version="1"?>, which the XML reader refuses ("1.0" only): the declaration is dropped.
            text = System.Text.RegularExpressions.Regex.Replace(text, "^[\\s\\uFEFF]*<\\?xml[^>]*\\?>", "");
            var xs = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxChars };
            using var xml = XmlReader.Create(new StringReader(text), xs);
            doc = XDocument.Load(xml);
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException($"not a readable GPU Tweak III profile: {ex.Message}");
        }

        // The first profile with a usable fan curve; a fan with no points (a single-fan card's fan 2) is left out.
        var found = doc.Descendants()
            .Where(e => e.Name.LocalName.StartsWith("UserProfile", StringComparison.Ordinal))
            .Select(e => (Profile: e, Fans: new[] { ("fan 1", e.Element("FanService")), ("fan 2", e.Element("Fan2Service")) }
                .Where(f => f.Item2 is not null).Select(f => Nodes(f.Item1, f.Item2!)).Where(f => f.Count > 0).ToList()))
            .FirstOrDefault(p => p.Fans.Count > 0);
        if (found.Profile is null) throw new InvalidDataException("no GPU Tweak III profile with a fan curve in it");
        var fans = found.Fans;
        if (fans.Any(f => f.Count < 2)) throw new InvalidDataException("a fan curve with fewer than two points");
        string name = (string?)found.Profile.Attribute("name") ?? found.Profile.Name.LocalName;

        var notes = new List<string>();
        // A curve whose speed drops as it warms can't be a ReTweak curve: lifted to its running maximum, the cooler side.
        for (int i = 0; i < fans.Count; i++)
        {
            int top = 0;
            var lifted = fans[i].Select(p => p with { Percent = top = Math.Max(top, p.Percent) }).ToList();
            if (!lifted.SequenceEqual(fans[i])) notes.Add("a speed that dropped as it warmed was held at the higher one before it");
            fans[i] = lifted;
        }
        // Every temperature any fan has a point at, each at the highest speed of the fans there.
        var temps = fans.SelectMany(f => f.Select(p => p.TempC)).Distinct().Order().ToList();
        double Speed(double t) => fans.Max(f => At(f, t));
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
        return new(name, curve, string.Join("; ", notes.Distinct()));
    }

    /// <summary>One fan's points, in temperature order, the higher speed kept where a temperature repeats.</summary>
    private static List<FanPoint> Nodes(string fanName, XElement fan)
    {
        string? countText = (string?)fan.Attribute("FanNodeCounts");
        if (!int.TryParse(countText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) || count < 0)
            throw new InvalidDataException($"{fanName}: FanNodeCounts \"{countText}\" isn't a count");
        if (count > MaxNodes) throw new InvalidDataException($"{fanName}: {count} points, more than the {MaxNodes} read");
        var points = new List<FanPoint>();
        for (int i = 0; i < count; i++)
        {
            if (!double.TryParse((string?)fan.Attribute($"GPUTemp{i}"), NumberStyles.Float, CultureInfo.InvariantCulture, out double t) || !double.IsFinite(t)
                || !int.TryParse((string?)fan.Attribute($"FanDuty{i}"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int d))
                throw new InvalidDataException($"{fanName}: point {i + 1} isn't a temperature and a speed");
            // Named as GT III shows it: refused under the combined curve's numbering, the point named one GT III never wrote.
            if (t is < 20 or > 110) throw new InvalidDataException($"{fanName}: point {i + 1} is at {t:0} °C; ReTweak's curve takes 20-110 °C");
            if (d is < 0 or > 100) throw new InvalidDataException($"{fanName}: point {i + 1} is {d} %; a speed is 0-100 %");
            points.Add(new(t, d));
        }
        return points.GroupBy(p => p.TempC).Select(g => g.MaxBy(p => p.Percent)!).OrderBy(p => p.TempC).ToList();
    }

    /// <summary>The fan speed of <paramref name="curve"/> at <paramref name="tempC"/>, held flat beyond its ends.</summary>
    private static double At(List<FanPoint> curve, double tempC)
    {
        if (tempC <= curve[0].TempC) return curve[0].Percent;
        for (int i = 1; i < curve.Count; i++)
            if (tempC <= curve[i].TempC)
            {
                var (a, b) = (curve[i - 1], curve[i]);
                return a.Percent + (b.Percent - a.Percent) * (tempC - a.TempC) / (b.TempC - a.TempC);
            }
        return curve[^1].Percent;
    }
}
