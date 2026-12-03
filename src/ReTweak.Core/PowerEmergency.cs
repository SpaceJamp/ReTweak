namespace ReTweak.Core;

/// <summary>
/// The hail mary: when the fans are already at full speed and a sensor stays at its failsafe anyway, the only
/// lever left is less heat. After <see cref="TriggerAfter"/> of that, cut the power limit to the driver's minimum;
/// after <see cref="ReleaseAfter"/> with no failsafe, give the user's limit back. The card's firmware still throttles
/// on its own near its limit; this acts earlier, at the user's failsafe temperatures. Feed it once per fan tick.
/// </summary>
public sealed class PowerEmergency
{
    public static readonly TimeSpan TriggerAfter = TimeSpan.FromSeconds(10), ReleaseAfter = TimeSpan.FromSeconds(60);
    public enum Action { None, Cut, Restore }

    private TimeSpan? _hotSince, _coolSince;
    private readonly TimeSpan _triggerAfter;
    public bool Active { get; private set; }

    /// <param name="triggerAfter">How long the trouble must last before the cut; default <see cref="TriggerAfter"/>. The
    /// connector guard passes zero: its alerts are already debounced.</param>
    public PowerEmergency(TimeSpan? triggerAfter = null) => _triggerAfter = triggerAfter ?? TriggerAfter;

    public Action Update(bool failsafe, bool fansAtMax, TimeSpan now)
    {
        if (!Active)
        {
            _hotSince = failsafe && fansAtMax ? _hotSince ?? now : null;
            if (_hotSince is not TimeSpan hot || now - hot < _triggerAfter) return Action.None;
            (Active, _hotSince, _coolSince) = (true, null, null);
            return Action.Cut;
        }
        _coolSince = failsafe ? null : _coolSince ?? now;
        if (_coolSince is not TimeSpan cool || now - cool < ReleaseAfter) return Action.None;
        (Active, _coolSince) = (false, null);
        return Action.Restore;
    }
}

/// <summary>
/// The two power cuts sharing one power limit: the hail mary (full fans can't hold a failsafe) and the connector cut
/// (<see cref="AppSettings.ConnectorPowerCut"/>). Either one cuts; the user's limit comes back only when an ending cut
/// leaves no other cut on. In one place so that rule is tested (simulation), not spread over GpuControl.
/// </summary>
public sealed class PowerCuts
{
    public PowerEmergency HailMary { get; } = new();
    public PowerEmergency Connector { get; } = new(triggerAfter: TimeSpan.Zero); // its alerts are debounced already
    /// <summary>A fan stopped or far behind the other (a fan alert, held 10-30 s already): power to the minimum, and the
    /// core clock capped at <see cref="FanCutCapMhz"/> too (GpuControl), until it reads normally for a minute.</summary>
    public PowerEmergency Fan { get; } = new(triggerAfter: TimeSpan.Zero);
    /// <summary>The fan cut's clock cap: with the power limit at the driver's minimum (~250 W on an RTX 5080) it brings a
    /// game's draw down much further than the limit alone can.</summary>
    public const int FanCutCapMhz = 1500;
    public bool Active => HailMary.Active || Connector.Active || Fan.Active;

    /// <summary>What each cut did this tick, and whether the user's limit goes back now.</summary>
    public readonly record struct Step(PowerEmergency.Action HailMary, PowerEmergency.Action Connector, bool Restore,
                                       PowerEmergency.Action Fan = PowerEmergency.Action.None)
    {
        public bool Cut => HailMary == PowerEmergency.Action.Cut || Connector == PowerEmergency.Action.Cut || Fan == PowerEmergency.Action.Cut;
    }

    public Step Update(bool failsafe, bool fansAtMax, bool connectorDanger, TimeSpan now, bool fanFailing = false)
    {
        var hail = HailMary.Update(failsafe, fansAtMax, now);
        var connector = Connector.Update(connectorDanger, true, now);
        var fan = Fan.Update(fanFailing, true, now);
        bool ended = hail == PowerEmergency.Action.Restore || connector == PowerEmergency.Action.Restore || fan == PowerEmergency.Action.Restore;
        return new(hail, connector, ended && !Active, fan);
    }
}
