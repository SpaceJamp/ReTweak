namespace ReTweak.Core;

/// <summary>Driver mode: the card's own curve, with ReTweak's safety net on top.</summary>
public sealed partial class FanController
{
    /// <summary>Auto: the driver has the fans unless the safety net (or a failsafe) needs to step in.</summary>
    private FanStatus AutoTick(FanOptions o, FanTemps t, string? failsafe, TimeSpan now, double dt)
    {
        // Cooler contact shows as a sustained gap, so compare the averaged hotspot; its 1 s peak runs ~10 °C
        // above the core from noise alone (research/hotspot_probe.py).
        double? gap = t.HotspotC - t.CoreC;
        (string Text, FanSensor? Sensor)? hot = failsafe is not null ? (failsafe, _failsafeSensor)
            : t.HotspotPeakC >= o.AssistHotspotC ? ($"hotspot {t.HotspotPeakC:F0} °C", FanSensor.Hotspot)
            : t.MemoryC >= o.AssistMemoryC ? ($"memory {t.MemoryC:F0} °C", FanSensor.Memory)
            : gap >= o.AssistGapC ? ($"hotspot {gap:F0} °C above core (check cooler contact)", FanSensor.CoolerContact)
            : null;
        // With no hotspot or memory reading, the core is all there is: without it "cool" held with nothing to go on, and
        // after a core failsafe the fans went back to the driver 30 s later at 74 °C (review, 2026-11-09).
        bool cool = !(t.HotspotPeakC >= o.AssistHotspotC - o.AssistReleaseMarginC)
                 && !(t.MemoryC >= o.AssistMemoryC - o.AssistReleaseMarginC)
                 && !(gap >= o.AssistGapC - o.AssistReleaseMarginC)
                 && (t.HotspotPeakC is not null || t.MemoryC is not null || t.CoreC < o.FailsafeTempC - o.AssistReleaseMarginC);

        if (hot is not null)
        {
            if (!_assisting)
            {
                _assisting = true;
                _assistTarget = (_readTarget() ?? _range.Min) + o.AssistBoostPercent;
            }
            else _assistTarget += AssistCreepPerSecond * dt;
            _assistTarget = Math.Min(_assistTarget, 100);
            _coolSince = null;
        }
        else if (_assisting && cool)
        {
            _coolSince ??= now;
            if ((now - _coolSince.Value).TotalSeconds >= o.AssistHoldSeconds)
            {
                _assisting = false;
                _coolSince = null;
                Release();
            }
        }
        else _coolSince = null;

        if (!_assisting)
        {
            Release();
            string watching = t.HotspotPeakC is null ? "safety net watching memory" : "safety net on";
            return Status = new(FanMode.Driver, null, $"Automatic (driver) · {watching}");
        }

        int target = Math.Clamp(failsafe is not null ? 100 : (int)Math.Round(_assistTarget), _range.Min, _range.Max);
        if (Drive(target, jump: failsafe is not null, o, dt) is { } blocked) return blocked;
        string why = hot?.Text ?? (_coolSince is null ? "cooling down" : $"cool, handing back in {o.AssistHoldSeconds - (now - _coolSince.Value).TotalSeconds:F0} s");
        return Status = new(FanMode.Driver, _applied, failsafe is not null ? $"Full speed: {failsafe}" : $"Safety net · {_applied}% · {why}",
                            AlertSeverity.Warning, Assisting: true, Why: failsafe is not null ? FanWhy.Failsafe : FanWhy.SafetyNet, Sensor: hot?.Sensor);
    }
}
