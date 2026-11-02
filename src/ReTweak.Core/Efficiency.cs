namespace ReTweak.Core;

/// <summary>
/// Core clock per board watt over the last minute under load, for the dashboard: what an undervolt gains in use, not only
/// in the scan (a higher clock at the same power, or the same clock at less). Seconds under <see cref="MinLoadPercent"/>
/// load are left out: at idle a low clock over a few watts says nothing about the card.
/// </summary>
public sealed class Efficiency
{
    public const uint MinLoadPercent = 50;
    public const int Seconds = 60;
    private readonly Queue<(double Mhz, double Watts)> _last = new();
    private double _mhz, _watts;
    private int _sinceLoad = int.MaxValue;

    /// <summary>One reading a second.</summary>
    public void Add(uint? coreMhz, double? watts, uint? gpuLoad)
    {
        if (gpuLoad >= MinLoadPercent && coreMhz is uint mhz && watts is double w && w > 0)
        {
            _last.Enqueue((mhz, w));
            (_mhz, _watts) = (_mhz + mhz, _watts + w);
            _sinceLoad = 0;
        }
        else _sinceLoad++;
        // A minute of readings under load, and a minute without load clears them (an old game's figure isn't now's).
        while (_last.Count > Seconds || (_sinceLoad >= Seconds && _last.Count > 0))
        {
            var (m, p) = _last.Dequeue();
            (_mhz, _watts) = (_mhz - m, _watts - p);
        }
    }

    /// <summary>MHz per W over the readings kept; null with fewer than 10 s of load.</summary>
    public double? MhzPerWatt => _last.Count >= 10 && _watts > 0 ? _mhz / _watts : null;
}
