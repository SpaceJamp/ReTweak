namespace ReTweak.Core;

/// <summary>
/// Core clock per board watt over the last minute under load, for the dashboard: what an undervolt gains in use, not only
/// in the scan (a higher clock at the same power, or the same clock at less). Seconds under <see cref="MinLoadPercent"/>
/// load are left out: at idle a low clock over a few watts says nothing about the card. A minute without load clears it.
/// </summary>
public sealed class Efficiency
{
    public const uint MinLoadPercent = 50;
    public const int Seconds = 60;
    private readonly Queue<(TimeSpan At, double Mhz, double Watts)> _last = new();
    private double _mhz, _watts;

    /// <summary>One reading (a second apart); <paramref name="now"/> is a monotonic clock (Environment.TickCount64).</summary>
    public void Add(uint? coreMhz, double? watts, uint? gpuLoad, TimeSpan now)
    {
        if (gpuLoad >= MinLoadPercent && coreMhz is uint mhz && watts is double w && w > 0)
        {
            _last.Enqueue((now, mhz, w));
            (_mhz, _watts) = (_mhz + mhz, _watts + w);
        }
        // The last minute by the clock: 1 s of load every 30 s averaged half an hour by count, and a sleep kept old ones.
        while (_last.Count > 0 && now - _last.Peek().At >= TimeSpan.FromSeconds(Seconds))
        {
            var (_, m, p) = _last.Dequeue();
            (_mhz, _watts) = (_mhz - m, _watts - p);
        }
        if (_last.Count == 0) (_mhz, _watts) = (0, 0); // no drift left over
    }

    /// <summary>MHz per W over the last minute's load readings; null with fewer than 10 of them.</summary>
    public double? MhzPerWatt => _last.Count >= 10 && _watts > 0 ? _mhz / _watts : null;
}
