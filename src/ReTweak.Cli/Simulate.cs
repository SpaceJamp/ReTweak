using ReTweak.Core;

/// <summary>
/// Feeds scripted scenarios through the alert engine at the real chip's frame rate
/// (~600 ms, measured in a load test), reports when each alert fires relative to the
/// hard limit, and checks each scenario's expectation. Exit code = failed scenarios.
/// </summary>
static class Simulate
{
    private const double FrameSec = 0.6;
    private static int _failures, _skipped;

    public static int Run()
    {
        (_failures, _skipped) = (0, 0);

        Scenario("Voltage sag: all pins fall 60 mV/s under 30 A load", 20, t =>
            Pins(v: _ => 12.0 - Math.Max(0, t - 2) * 0.060, a: _ => 5.0),
            limit: r => r.MinVolts < 11.40, limitName: "pin < 11.40 V",
            expect: "trend:volts", beforeLimit: true);

        Scenario("Bad contact: pin 3 voltage drifts 8 mV/s, current shifts away", 30, t =>
        {
            double d = Math.Max(0, t - 2);
            return Pins(v: p => p == 3 ? 11.98 - d * 0.008 : 11.98,
                        a: p => p == 3 ? Math.Max(1, 5 - d * 0.15) : 5 + d * 0.03);
        }, limit: r => r.MinVolts < 11.40, limitName: "pin < 11.40 V", expect: "spread");

        Scenario("Current ramp: pin 1 climbs 1 A/s from 6 A", 10, t =>
            Pins(v: _ => 11.95, a: p => p == 1 ? 6 + Math.Max(0, t - 1) : 6),
            limit: r => r.MaxAmps >= 9.5, limitName: "pin >= 9.5 A",
            expect: "trend:amps", beforeLimit: true);

        Scenario("Hovering at the critical line: pin 4 alternates 9.4 / 9.6 A", 6, t =>
            Pins(v: _ => 11.95, a: p => p == 4 ? (Math.Round(t / FrameSec) % 2 == 0 ? 9.6 : 9.4) : 6),
            limit: r => r.MaxAmps >= 9.5, limitName: "pin >= 9.5 A", expect: "amps:4", severity: AlertSeverity.Critical);

        Scenario("Hovering at the warning line: pin 2 alternates 7.5 / 7.7 A", 12, t =>
            Pins(v: _ => 11.95, a: p => p == 2 ? (Math.Round(t / FrameSec) % 2 == 0 ? 7.7 : 7.5) : 6),
            limit: _ => false, limitName: "none", expect: "amps:2", severity: AlertSeverity.Warning);

        Scenario("Normal load step: game starts, 1 -> 6 A per pin in 0.6 s, 80 mV droop (no alert)", 10, t =>
        {
            double k = Math.Clamp((t - 2) / 0.6, 0, 1);
            return Pins(v: _ => 12.0 - 0.08 * k, a: _ => 1 + 5 * k);
        }, limit: _ => false, limitName: "none", expect: null);

        Scenario("Single-frame glitch: one frame reads 8 V (no alert)", 5, t =>
            Pins(v: p => p == 2 && Math.Abs(t - 2) < 0.01 ? 8.0 : 11.98, a: _ => 5),
            limit: _ => false, limitName: "none", expect: null);

        StaleCheck();
        TempCheck();
        HotspotDecodeCheck();
        DieSpreadCheck();
        FanCheck();
        SmartCheck();
        HardeningCheck();
        PowerEmergencyCheck();
        SettingsSetCheck();
        LogCheck();
        AdaptiveCheck();
        TrustedPathsCheck();
        LinuxHotspotCheck();
        BugScan2Check();
        LearnedCurveCheck();
        AlertSplitCheck();
        WearCheck();
        FanWearCheck();
        GameSessionsCheck();
        PowerMonitorCheck();
        SettingRulesCheck();

        if (_skipped > 0) Console.WriteLine($"\n{_skipped} check(s) skipped here (this OS or this machine can't set them up).");
        Console.WriteLine(_failures == 0 ? "\nAll scenarios passed." : $"\n{_failures} scenario(s) FAILED.");
        return _failures;
    }

    private static void Scenario(string name, double seconds, Func<double, ConnectorReading> at,
                                 Func<ConnectorReading, bool> limit, string limitName,
                                 string? expect, AlertSeverity severity = AlertSeverity.Warning, bool beforeLimit = false)
    {
        Console.WriteLine($"\n== {name}");
        var engine = new AlertEngine();
        var start = new DateTime(2026, 1, 1);
        double now = 0;
        double? limitHit = null, expectedAt = null;
        int raised = 0;
        engine.Raised += a =>
        {
            raised++;
            Console.WriteLine($"  t={now,5:F1}s  {a.Severity,-8} {a.Title}: {a.Detail}");
            if (expectedAt is null && a.Key == expect && a.Severity >= severity) expectedAt = now;
        };
        engine.Cleared += k => Console.WriteLine($"  t={now,5:F1}s  cleared  {k}");

        for (now = 0; now <= seconds; now = Math.Round(now + FrameSec, 3))
        {
            var r = at(now);
            if (limitHit is null && limit(r))
            {
                limitHit = now;
                Console.WriteLine($"  t={now,5:F1}s  ** hard limit reached ({limitName})");
            }
            engine.Connector.Process(new ConnectorFrame(start.AddSeconds(now), TimeSpan.FromSeconds(now), r, r));
        }

        string verdict;
        bool pass;
        if (expect is null)
        {
            pass = raised == 0;
            verdict = pass ? "no alerts, as expected" : $"{raised} unexpected alert(s)";
        }
        else if (expectedAt is null)
        {
            pass = false;
            verdict = $"expected {severity} '{expect}' never fired";
        }
        else if (beforeLimit && limitHit is double hit)
        {
            pass = expectedAt < hit;
            verdict = pass ? $"'{expect}' fired {hit - expectedAt:F1} s before the limit" : $"'{expect}' fired late (t={expectedAt:F1}s)";
        }
        else
        {
            pass = true;
            verdict = $"'{expect}' fired at t={expectedAt:F1}s";
        }
        if (!pass) _failures++;
        Console.WriteLine($"  {(pass ? "PASS" : "FAIL")}: {verdict}");
    }

    private static void StaleCheck()
    {
        Console.WriteLine("\n== Frozen sensor: reads succeed but data stops changing for 12 s");
        var engine = new AlertEngine();
        bool fired = false;
        engine.Raised += a => { if (a.Key == "stale") { fired = true; Console.WriteLine($"  {a.Severity} {a.Title}: {a.Detail}"); } };
        for (double t = 0; t <= 12; t += 0.1)
            engine.Connector.NoNewData(TimeSpan.FromSeconds(t), lastTotalAmps: 20); // under load: StaleAfter applies
        if (!fired) _failures++;
        Console.WriteLine($"  {(fired ? "PASS" : "FAIL")}: stale-data alert {(fired ? "fired" : "never fired")}");
    }

    /// <summary>GPU temperature alerts, sampled once a second like the app does.</summary>
    private static void TempCheck()
    {
        var gpu = new GpuInfo(0, "Simulated GPU", 0, 0, 0, 0);
        GpuSnapshot Snap(double core, double mem) => new(DateTime.Now, gpu, (uint)core, null, null, null, null, null, null,
                                                          [], null, null, null, CoreTempPreciseC: core, MemoryTempC: mem);

        Console.WriteLine("\n== Memory temperature climbs 1 °C/s from 70 °C (warn 90, critical 100)");
        var engine = new AlertEngine();
        double? warnAt = null, critAt = null;
        int t = 0;
        engine.Raised += a =>
        {
            if (a.Key != "temp:memory") return;
            Console.WriteLine($"  t={t,3}s  {a.Severity,-8} {a.Title}: {a.Detail}");
            if (a.Severity == AlertSeverity.Warning) warnAt ??= t;
            if (a.Severity == AlertSeverity.Critical) critAt ??= t;
        };
        for (t = 0; t <= 40; t++) engine.Gpu.Process(Snap(60, 70 + t));
        bool pass = warnAt is >= 20 and <= 24 && critAt is >= 30 && critAt <= 33;
        if (!pass) _failures++;
        Console.WriteLine($"  {(pass ? "PASS" : "FAIL")}: warning at {warnAt?.ToString() ?? "never"} s (crossed 90 °C at 20 s), " +
                          $"critical at {critAt?.ToString() ?? "never"} s (crossed 100 °C at 30 s)");

        Console.WriteLine("\n== One-second memory spike to 101 °C (no alert)");
        var quiet = new AlertEngine();
        int raised = 0;
        quiet.Raised += _ => raised++;
        for (t = 0; t <= 10; t++) quiet.Gpu.Process(Snap(60, t == 5 ? 101 : 70));
        if (raised != 0) _failures++;
        Console.WriteLine($"  {(raised == 0 ? "PASS" : "FAIL")}: {raised} alert(s)");

        HotspotCheck(gpu);
    }

    /// <summary>RTX 50 hotspot alerts (placeholder thresholds: warn 95, critical 105).</summary>
    private static void HotspotCheck(GpuInfo gpu)
    {
        GpuSnapshot Snap(double? hotspot) => new(DateTime.Now, gpu, 70, null, null, null, null, null, null,
                                                 [], null, null, null, CoreTempPreciseC: 70, MemoryTempC: 70, HotspotC: hotspot);
        var o = new AlertOptions();

        Console.WriteLine($"\n== Hotspot climbs 1 °C/s from 80 °C (warn {o.WarnHotspotTempC:F0}, critical {o.CriticalHotspotTempC:F0})");
        var engine = new AlertEngine();
        double? warnAt = null, critAt = null;
        int t = 0;
        engine.Raised += a =>
        {
            if (a.Key != "temp:hotspot") return;
            Console.WriteLine($"  t={t,3}s  {a.Severity,-8} {a.Title}: {a.Detail}");
            if (a.Severity == AlertSeverity.Warning) warnAt ??= t;
            if (a.Severity == AlertSeverity.Critical) critAt ??= t;
        };
        for (t = 0; t <= 35; t++) engine.Gpu.Process(Snap(80 + t));
        bool pass = warnAt is >= 15 and <= 19 && critAt is >= 25 and <= 28;
        if (!pass) _failures++;
        Console.WriteLine($"  {(pass ? "PASS" : "FAIL")}: warning at {warnAt?.ToString() ?? "never"} s (crossed 95 °C at 15 s), " +
                          $"critical at {critAt?.ToString() ?? "never"} s (crossed 105 °C at 25 s)");

        Console.WriteLine("\n== One-second hotspot spike to 110 °C (no alert)");
        var quiet = new AlertEngine();
        int raised = 0;
        quiet.Raised += _ => raised++;
        for (t = 0; t <= 10; t++) quiet.Gpu.Process(Snap(t == 5 ? 110 : 85));
        if (raised != 0) _failures++;
        Console.WriteLine($"  {(raised == 0 ? "PASS" : "FAIL")}: {raised} alert(s)");

        Console.WriteLine("\n== Hotspot hovers at 94.5 / 95.5 °C, then cools to 85 °C (hysteresis)");
        var hover = new AlertEngine();
        double? firedAt = null, clearedAt = null;
        hover.Raised += a => { if (a.Key == "temp:hotspot") firedAt ??= t; };
        hover.Cleared += k => { if (k == "temp:hotspot") clearedAt ??= t; };
        for (t = 0; t <= 12; t++) hover.Gpu.Process(Snap(t % 2 == 0 ? 95.5 : 94.5));
        int cooledFrom = t;
        for (; t < 40; t++) hover.Gpu.Process(Snap(85));
        pass = firedAt is not null && clearedAt == cooledFrom + GpuAlerts.ClearSamples - 1; // the 15th cool sample clears it
        if (!pass) _failures++;
        Console.WriteLine($"  {(pass ? "PASS" : "FAIL")}: warning at {firedAt?.ToString() ?? "never"} s, cleared at " +
                          $"{clearedAt?.ToString() ?? "never"} s (cooled at {cooledFrom} s, needs {GpuAlerts.ClearSamples} cool samples)");

        Console.WriteLine("\n== Hotspot reading lost (PawnIO unavailable) while critical: alert stays");
        var lost = new AlertEngine();
        bool cleared = false;
        lost.Cleared += k => cleared |= k == "temp:hotspot";
        for (t = 0; t < 5; t++) lost.Gpu.Process(Snap(108));
        for (; t < 30; t++) lost.Gpu.Process(Snap(null));
        pass = !cleared && lost.Active.Any(a => a.Key == "temp:hotspot" && a.Severity == AlertSeverity.Critical);
        if (!pass) _failures++;
        Console.WriteLine($"  {(pass ? "PASS" : "FAIL")}: {(pass ? "critical alert kept" : "alert cleared without a reading")}");
    }

    private static void HotspotDecodeCheck()
    {
        // Raw values in the format of GPU register 0xAD0A90 (bit 30 = valid, low 16 bits = 1/256 °C).
        var cases = new (long Raw, double? Expect, string What)[]
        {
            (0x40002600, 38.0, "valid 38.00 °C"),
            (0x400025CD, 37.8, "valid 37.80 °C"),
            (0x00002600, null, "valid bit clear"),
            (0x4000FF00, null, "255 °C: no sensor"),
            (0x40000000, null, "0 °C: implausible"),
        };
        Console.WriteLine("\n== Hotspot register decoding");
        foreach (var (raw, expect, what) in cases)
        {
            double? got = NvidiaHotspot.Decode(raw);
            bool pass = expect is null ? got is null : got is double g && Math.Abs(g - expect.Value) < 0.01;
            if (!pass) _failures++;
            Console.WriteLine($"  {(pass ? "PASS" : "FAIL")}: 0x{raw:X8} ({what}) -> {got?.ToString("F2") ?? "none"}");
        }
    }

    private static void DieSpreadCheck()
    {
        void Check(string what, bool pass, string detail)
        {
            if (!pass) _failures++;
            Console.WriteLine($"  {(pass ? "PASS" : "FAIL")}: {what} ({detail})");
        }
        Console.WriteLine("\n== Die spread and self-check of a read");
        // Real reads from the RTX 5080: idle, and a game at ~350 W.
        double?[] idle = [37.1, 34.3, 35.3, 38.7, 38.7, 35.6], game = [71.6, 52.3, 45.9, 67.4, 71.6, 63.9];
        Check("Spread is the hotspot minus the coolest sensor", Math.Abs(NvidiaHotspot.Spread(idle)!.Value - 4.4) < 0.01
              && Math.Abs(NvidiaHotspot.Spread(game)!.Value - 25.7) < 0.01, $"idle {NvidiaHotspot.Spread(idle):F1}, game {NvidiaHotspot.Spread(game):F1}");
        double?[] contradicts = [37.1, 34.3, 35.3, 38.7, 30.0, 35.6];
        Check("A maximum below the coolest sensor is rejected", NvidiaHotspot.Hotspot(contradicts) is null && NvidiaHotspot.Spread(contradicts) is null,
              $"hotspot {NvidiaHotspot.Hotspot(contradicts)?.ToString("F1") ?? "none"}");
        double?[] noMax = [37.1, 34.3, 35.3, 38.7, null, null], oneMissing = [37.1, null, 35.3, 38.7, 38.7, 35.6];
        Check("Without #5 the hottest sensor stands in; the spread needs all four sensors",
              NvidiaHotspot.Hotspot(noMax) == 38.7 && NvidiaHotspot.Spread(noMax) is double sp && Math.Abs(sp - 4.4) < 0.01
              && NvidiaHotspot.Spread(oneMissing) is null, $"spread with a sensor missing {NvidiaHotspot.Spread(oneMissing)?.ToString("F1") ?? "none"}");

        var window = new HotspotWindow(TimeSpan.FromSeconds(1));
        bool keptGood = window.Add(TimeSpan.FromMilliseconds(100), idle), keptBad = window.Add(TimeSpan.FromMilliseconds(200), contradicts);
        window.Add(TimeSpan.FromMilliseconds(300), [41.1, 34.3, 35.3, 38.7, 41.1, 36.0]);
        var sum = window.Summarize(TimeSpan.FromMilliseconds(300))!;
        Check("The window drops a bad read and averages the spread", keptGood && !keptBad && sum.Samples == 2
              && Math.Abs(sum.SpreadC!.Value - 5.6) < 0.01 && Math.Abs(sum.DieAverageC!.Value - 35.8) < 0.01,
              $"{sum.Samples} samples, spread {sum.SpreadC:F1}, die average {sum.DieAverageC:F1}");

        var gpu = new GpuInfo(0, "Simulated", 1, 0x2C02, 0x1043, 0x89DE);
        GpuSnapshot Snap(double? spread) => new(DateTime.Now, gpu, 70, null, null, null, null, null, null,
                                                [], null, null, null, CoreTempPreciseC: 70, HotspotC: 70, HotspotSpreadC: spread);
        // Fans: stopped while set to spin (critical after 10 s), much slower than its sibling at the same setting (warning
        // after 30 s); a spin-up, fans set differently (the driver's curves) and healthy spread raise nothing.
        GpuSnapshot Fans(uint[] percent, uint[] rpm) => new(DateTime.Now, gpu, 50, null, null, null, null, null, null,
                                                             percent, null, null, null, CoreTempPreciseC: 50, FanRpms: rpm);
        var fanAlerts = new AlertEngine();
        for (int t = 0; t < 5; t++) fanAlerts.Gpu.Process(Fans([45, 45], [0, 1400]));   // 5 s at 0 RPM: a spin-up, not yet
        for (int t = 0; t < 60; t++) fanAlerts.Gpu.Process(Fans([30, 51], [500, 1282])); // set differently: by design
        for (int t = 0; t < 60; t++) fanAlerts.Gpu.Process(Fans([60, 60], [1500, 1380])); // 0.92x: healthy
        bool fansQuiet = !fanAlerts.Active.Any(a => a.Key.StartsWith("fan:"));
        for (int t = 0; t < 12; t++) fanAlerts.Gpu.Process(Fans([60, 60], [0, 1500]));
        var fanStopped = fanAlerts.Active.FirstOrDefault(a => a.Key == "fan:stopped:1");
        var slowAlerts = new AlertEngine();
        for (int t = 0; t < 32; t++) slowAlerts.Gpu.Process(Fans([60, 60], [600, 1500]));
        var fanSlow = slowAlerts.Active.FirstOrDefault(a => a.Key == "fan:slow");
        // ...and a gap in the readings restarts the count; a short good spell doesn't clear a raised alert at once.
        var gapAlerts = new AlertEngine();
        for (int t = 0; t < 9; t++) gapAlerts.Gpu.Process(Fans([60, 60], [0, 1500]));
        gapAlerts.Gpu.Process(Fans([60], [0, 1500]));                                       // one setting unread: skipped
        for (int t = 0; t < 3; t++) gapAlerts.Gpu.Process(Fans([60, 60], [0, 1500]));
        bool gapRestarted = !gapAlerts.Active.Any(a => a.Key.StartsWith("fan:"));
        slowAlerts.Gpu.Process(Fans([60, 60], [1400, 1500]));
        bool heldThroughBlip = slowAlerts.Active.Any(a => a.Key == "fan:slow");
        Check("Fans: 0 RPM while set to spin and much slower than its sibling are warnings; spin-ups, gaps and different settings aren't",
              fansQuiet && fanStopped?.Severity == AlertSeverity.Warning && fanSlow?.Severity == AlertSeverity.Warning
              && gapRestarted && heldThroughBlip,
              $"quiet before: {fansQuiet}; stopped: {fanStopped?.Severity.ToString() ?? "none"}; slow: {fanSlow?.Severity.ToString() ?? "none"} ({fanSlow?.Title}); " +
              $"gap restarts the count: {gapRestarted}; held through one good reading: {heldThroughBlip}");

        var o = new AlertOptions();
        var alerts = new AlertEngine();
        for (int t = 0; t < 30; t++) alerts.Gpu.Process(Snap(31.6)); // the most a healthy card showed, at 380 W
        bool quiet = !alerts.Active.Any(a => a.Key == "temp:spread");
        for (int t = 0; t < 10; t++) alerts.Gpu.Process(Snap(45));
        var warn = alerts.Active.FirstOrDefault(a => a.Key == "temp:spread")?.Severity;
        for (int t = 0; t < 10; t++) alerts.Gpu.Process(Snap(55));
        var crit = alerts.Active.FirstOrDefault(a => a.Key == "temp:spread")?.Severity;
        Check($"Die-spread alert: none at a healthy 31.6 °C, warning over {o.WarnDieSpreadC:F0}, critical over {o.CriticalDieSpreadC:F0}",
              quiet && warn == AlertSeverity.Warning && crit == AlertSeverity.Critical, $"{warn}, then {crit}");
    }

    /// <summary>
    /// The second bug scan's fixes (2026-11-09), one check each so they can't come back. Each was run against the code
    /// without its fix and failed there.
    /// </summary>
    private static void BugScan2Check()
    {
        // Logs, 2026-11-09: an idle connector chip went quiet for 60 and 65 s (236 s on 11-07) and "readings frozen" fired.
        var idleAmps = 2.4; var ao = new AlertOptions();
        bool Frozen(double amps, double watts, double seconds) => ConnectorAlerts.Frozen(TimeSpan.FromSeconds(seconds), amps, watts, ao);
        Check("Connector: a chip quiet at idle for up to 5 minutes isn't 'frozen'; under load 10 s still is",
              !Frozen(idleAmps, 18, 236) && Frozen(idleAmps, 18, 301) && Frozen(20, 240, 11) && !Frozen(20, 240, 9)
              // Frozen at idle amps while the card draws 300 W: under load, so 10 s counts.
              && Frozen(idleAmps, 300, 11),
              $"idle 236 s frozen: {Frozen(idleAmps, 18, 236)}, 301 s: {Frozen(idleAmps, 18, 301)}; " +
              $"frozen at idle amps under 300 W after 11 s: {Frozen(idleAmps, 300, 11)}");

        // Without #5, the hottest sensor stands in only when all four read: one invalid can be the hottest.
        double?[] hottestMissing = [37.1, null, 35.3, 38.0, null, 35.6];
        Check("Hotspot: without #5 and with a sensor missing, no hotspot rather than a cooler one",
              NvidiaHotspot.Hotspot(hottestMissing) is null, $"hotspot {NvidiaHotspot.Hotspot(hottestMissing)?.ToString("F1") ?? "none"}");


        // Driver's safety net with only a core reading: after a core failsafe it handed back at 74 °C 30 s later.
        var coreOnly = new FakeFans();
        var netOpts = new FanOptions { Mode = FanMode.Driver, AutoAssist = true, FailsafeTempC = 75, AssistReleaseMarginC = 5, AssistHoldSeconds = 30 };
        using (var fc = coreOnly.Make(netOpts))
        {
            for (int t = 0; t < 5; t++) coreOnly.Tick(fc, 80);
            int? atFailsafe = coreOnly.Speed;
            for (int t = 0; t < 45; t++) coreOnly.Tick(fc, 74);
            int? stillWarm = coreOnly.Speed;
            for (int t = 0; t < 40; t++) coreOnly.Tick(fc, 60);
            Check("Driver safety net with only the core: held until the core is 5 °C under the failsafe, then handed back",
                  atFailsafe == 100 && stillWarm is not null && coreOnly.Speed is null,
                  $"{atFailsafe?.ToString() ?? "driver"} % at 80 °C, {stillWarm?.ToString() ?? "driver"} after 45 s at 74 °C, {coreOnly.Speed?.ToString() ?? "driver"} after 40 s at 60 °C");
        }

        // An assist cut short by turning the safety net off came back with its old target when turned on again.
        var toggled = new FakeFans();
        using (var fc = toggled.Make(netOpts))
        {
            for (int t = 0; t < 3; t++) toggled.Tick(fc, 60, hotspot: 100);
            int? assisting = toggled.Speed;
            fc.Options = fc.Options with { AutoAssist = false };
            toggled.Tick(fc, 60, hotspot: 100);
            fc.Options = fc.Options with { AutoAssist = true };
            toggled.Tick(fc, 50, hotspot: 60);
            Check("Driver safety net: turned off mid-assist and back on while cool, the driver keeps the fans",
                  assisting is not null && toggled.Speed is null, $"assisting at {assisting?.ToString() ?? "none"} %, then {toggled.Speed?.ToString() ?? "driver"}");
        }

        // A lobby's "light game" stayed on a non-game app at 40-44 % load and gave it Desktop's profile.
        var lobby = new ActivityClassifier { Games = ["robloxplayerbeta.exe"] };
        for (int t = 0; t < 75; t++) lobby.Update(new ActivitySample(10, 5, 0, 0, 0.05, false, "RobloxPlayerBeta"));
        bool lightInLobby = lobby.LightListedGame;
        for (int t = 0; t < 20; t++) lobby.Update(new ActivitySample(42, 5, 0, 0, 0.2, false, "SomeTool"));
        Check("Activity: another app at 42 % after a Roblox lobby is busy Gaming, not the lobby's light profile",
              lightInLobby && lobby.Current == ActivityKind.Gaming && !lobby.LightListedGame,
              $"lobby light {lightInLobby}; then {lobby.Current}, light {lobby.LightListedGame}");

        // "Gaming": null in settings.json threw and put the whole file to defaults (power limit 100 %).
        string nullFile = Path.Combine(Path.GetTempPath(), $"retweak-null-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(nullFile, "{ \"PowerLimitPercent\": 85, \"Fans\": { \"Activities\": { \"Gaming\": null } } }");
            var (loaded, nullProblems, _, _) = AppSettings.Load(nullFile);
            bool kept = loaded.PowerLimitPercent == 85 && loaded.Fans.Activities.TryGetValue(ActivityKind.Gaming, out var g)
                        && g == FanOptions.DefaultActivities[ActivityKind.Gaming];
            Check("Settings: an activity set to null goes back to its defaults; the rest of the file stays",
                  kept, $"power {loaded.PowerLimitPercent} %, problems: {string.Join("; ", nullProblems)}");
        }
        finally { File.Delete(nullFile); File.Delete(nullFile + ".bad"); }

    }

    /// <summary>Auto's learned fan curve (docs/superpowers/specs/2026-11-09-learned-fan-curve-design.md).</summary>
    private static void LearnedCurveCheck()
    {
        static double[] Deltas(LearnedCurve c) => c.Percents.Select((p, i) => p - LearnedCurve.StartPercents[i]).ToArray();
        static string Show(IEnumerable<double> d) => string.Join(" ", d.Select(x => x.ToString("+0.##;-0.##;0")));

        var c = new LearnedCurve(30, 100);
        Check("Curve: linear between points, the first below 45 °C, 100 % from 72 °C",
              c.PercentAt(40) == 30 && c.PercentAt(45) == 30 && Math.Abs(c.PercentAt(67.5) - 79) < 1e-9 && c.PercentAt(72) == 100 && c.PercentAt(80) == 100,
              $"40 °C {c.PercentAt(40)}, 67.5 °C {c.PercentAt(67.5)}, 80 °C {c.PercentAt(80)}");

        var down = new LearnedCurve(30, 100);
        double? stepDown = down.Learn(64, 68);
        double[] dd = Deltas(down);
        // What a step must do, not its constants: down only, most around the input (64 °C sits between 63 and 66), less
        // further out, the top never, and the curve still rising.
        static bool FallsOff(double[] d, int at1, int at2) => Enumerable.Range(0, d.Length - 1)
            .All(i => Math.Abs(d[i]) <= Math.Abs(d[Math.Clamp(i < at1 ? i + 1 : i > at2 ? i - 1 : i, 0, d.Length - 2)]) + 1e-9);
        static bool Rising(LearnedCurve k) => k.Percents.Zip(k.Percents.Skip(1)).All(p => p.Second >= p.First);
        Check("Curve: under target the curve steps down, most around the input and less further out; the top doesn't move",
              stepDown < 0 && dd.All(x => x <= 0) && dd[6] == dd.Min() && dd[7] == dd.Min() && FallsOff(dd, 6, 7) && Math.Abs(dd[4]) < Math.Abs(dd[6]) && dd[9] == 0 && Rising(down),
              $"step {stepDown}, deltas {Show(dd)}");

        var up = new LearnedCurve(30, 100);
        double? stepUp = up.Learn(70, 68);
        double[] du = Deltas(up);
        Check("Curve: over target from 69 °C up the curve steps up, most at 69 °C and less further down; the top doesn't move",
              stepUp > 0 && du.All(x => x >= 0) && du[8] == du.Max() && FallsOff(du, 8, 8) && du[6] < du[8] && du[9] == 0 && Rising(up),
              $"step {stepUp}, deltas {Show(du)}");

        var band = new LearnedCurve(30, 100);
        bool kept = band.Learn(67, 68) is null && band.Learn(68.9, 68) is null && Deltas(band).All(d => d == 0);
        Check("Curve: inside the band (2 °C under to 1 °C over) nothing moves", kept, $"deltas {Show(Deltas(band))}");

        var rnd = new Random(7);
        var walk = new LearnedCurve(30, 100);
        bool rules = true;
        for (int i = 0; i < 200 && rules; i++)
        {
            walk.Learn(40 + rnd.NextDouble() * 35, 68);
            var p = walk.Percents;
            rules = p.All(x => x is >= 30 and <= 100) && p.Zip(p.Skip(1)).All(z => z.Second >= z.First) && p[^1] == 100;
        }
        Check("Curve: after 200 random steps every point is in range, the curve never falls, 72 °C is 100 %",
              rules, $"points {string.Join(" ", walk.Percents.Select(x => x.ToString("0.#")))}");

        // The same lesson again and again: the 63 °C point falls 2 % a step, 60 °C only 1 %, so without repair they cross.
        var same = new LearnedCurve(30, 100);
        for (int i = 0; i < 12; i++) same.Learn(64, 68);
        var sp = same.Percents;
        Check("Curve: twelve steps down at 64 °C still leave a curve that never falls",
              sp.Zip(sp.Skip(1)).All(z => z.Second >= z.First), $"points {string.Join(" ", sp.Select(x => x.ToString("0.#")))}");

        // Task 2: the style setting, a curve per activity in the controller, and fan-curves.json.
        var owner = new FakeFans();
        using (var fc = owner.Make(new FanOptions { Mode = FanMode.Smart }, range: (30, 100)))
        {
            fc.CurveFor(ActivityKind.Gaming).Learn(64, 68);
            bool copied = fc.LearnedCopy().Curves![ActivityKind.Gaming].SequenceEqual(fc.CurveFor(ActivityKind.Gaming).Percents);
            fc.ResetLearning();
            bool reset = fc.CurveFor(ActivityKind.Gaming).Percents.SequenceEqual(LearnedCurve.StartPercents);
            double[] desktop = [30, 31, 32, 33, 34, 35, 36, 37, 38, 100];
            using var fromFile = owner.Make(new FanOptions { Mode = FanMode.Smart }, range: (30, 100),
                learned: new LearnedState(null, null, null, new Dictionary<ActivityKind, double[]> { [ActivityKind.Gaming] = [.. LearnedCurve.StartPercents.Take(9)], [ActivityKind.Desktop] = desktop }, null));
            bool loaded = fromFile.CurveFor(ActivityKind.Gaming).Percents.SequenceEqual(LearnedCurve.StartPercents)
                          && fromFile.CurveFor(ActivityKind.Desktop).Percents.SequenceEqual(desktop);
            Check("Curve: the controller keeps a curve per activity, copies it for saving, resets it, and refuses a bad saved one",
                  copied && reset && loaded, $"copied {copied}, reset {reset}, bad Gaming kept the start and Desktop loaded {loaded}");
        }
        string curveDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"retweak-curves-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(curveDir);
            bool missing = AirflowStore.Load("Sim GPU", curveDir).Curves is null;
            var saved = new Dictionary<ActivityKind, double[]> { [ActivityKind.Gaming] = [30, 33.123, 37, 42, 48, 55, 63, 72, 86, 100] };
            string? why = AirflowStore.Save("Sim GPU", new LearnedState(null, null, null, saved, null), DiagLevel.Debug, curveDir);
            var back = AirflowStore.Load("Sim GPU", curveDir).Curves;
            bool roundTrip = why is null && back is not null && back[ActivityKind.Gaming].SequenceEqual(saved[ActivityKind.Gaming]);
            Check("Curve: fan-curves.json is missing at first (no curves, no error), then saves and loads per GPU",
                  missing && roundTrip, $"missing gives none {missing}; saved and read back {roundTrip} {why}");
        }
        finally { try { Directory.Delete(curveDir, recursive: true); } catch (IOException) { } }

        // Task 3: Curve style in SmartTick, on the simulated card.
        var gamingOpts = new FanOptions
        {
            Mode = FanMode.Smart,
            Activities = new Dictionary<ActivityKind, ActivityProfile>(FanOptions.DefaultActivities) { [ActivityKind.Gaming] = new(68, SmartPriority.Tight, 5) },
        };
        static ActivitySample Game(int _) => new(95, 50, 0, 0, 0.65, true, "Frostpunk");
        // A move starts where the fans were still, or where they turn round: a ramp counts once, 1 Hz pumping every second.
        static int Moves(IReadOnlyList<int> fan, int from) =>
            Enumerable.Range(Math.Max(from, 2), fan.Count - Math.Max(from, 2))
                      .Count(i => fan[i] != fan[i - 1] && (fan[i - 1] == fan[i - 2] || Math.Sign(fan[i] - fan[i - 1]) != Math.Sign(fan[i - 1] - fan[i - 2])));
        var steady = RunPlant(gamingOpts, _ => 260, 20 * 60, startC: 45, activity: Game);
        int moves = Moves(steady.FanPercent, 15 * 60);
        Check("Curve: steady 260 W, the fans move at most 5 times in minutes 15-20 and the curve has learned",
              moves <= 5 && steady.Statuses[^1].Why is FanWhy.LearnedCurve or FanWhy.Limit && !steady.Curves![ActivityKind.Gaming].SequenceEqual(LearnedCurve.StartPercents) && steady.Curves[ActivityKind.Gaming][^1] == 100,
              $"{moves} moves; Gaming curve {string.Join(" ", steady.Curves![ActivityKind.Gaming].Select(x => x.ToString("0.#")))}; " +
              $"status \"{steady.Statuses[^1].Text}\"");
        var settled = RunPlant(gamingOpts, _ => 260, 3 * 3600, startC: 45, activity: Game);
        double settledC = settled.Statuses.Skip(settled.Statuses.Count - 600).Average(s => s.SourceTempC ?? 0);
        Check("Curve: after 3 hours at steady 260 W the input settles within the band around the 68 °C target (66-69 °C)",
              settledC is >= 66 and <= 69 && settled.Statuses[^1].Why is FanWhy.LearnedCurve or FanWhy.Limit, $"last 10 min average {settledC:F1} °C, fan {settled.FanPercent.Skip(settled.FanPercent.Count - 600).Average():F0} %");

        var chips = RunPlant(gamingOpts, _ => 260, 20 * 60, startC: 45, activity: Game, memoryChips: (t, _, _) => t >= 600 ? 100 : 60);
        double plainFan = steady.FanPercent.Skip(700).Average(), chipsFan = chips.FanPercent.Skip(700).Average();
        Check("Curve: memory chips over their target add fan above the curve",
              chipsFan > plainFan + 5, $"fan {chipsFan:F0} % with hot chips against {plainFan:F0} % without");
        var burst = RunPlant(gamingOpts with { CeilingC = 70 }, t => t < 300 ? 200 : 420, 900, startC: 45, activity: Game);
        Check("Curve: a 420 W burst over the hotspot ceiling (70 °C here) still reaches 100 %, with the ceiling steering",
              burst.FanPercent.Skip(300).Max() == 100 && burst.Statuses.Any(st => st.Why == FanWhy.Limit && st.Steering?.Contains("ceiling") == true),
              $"max {burst.FanPercent.Skip(300).Max()} %; ceiling named {burst.Statuses.Any(st => st.Why == FanWhy.Limit && st.Steering?.Contains("ceiling") == true)}");

        var noHot = RunPlant(gamingOpts, _ => 260, 20 * 60, startC: 45, activity: Game, hasHotspot: false);
        double coreGap = noHot.Statuses.Skip(noHot.Statuses.Count - 60).Average(st => st.SourceTempC ?? 0)
                         - noHot.HotspotC.Skip(noHot.HotspotC.Count - 60).Average(h => h - 7);
        Check("Curve: without a hotspot the core stands in 8 °C higher on hotspot input",
              Math.Abs(coreGap - 8) < 1, $"input runs {coreGap:F1} °C above the core");
        Check("Curve: without a hotspot it runs on the core and learns nothing",
              noHot.Statuses[^1].Why == FanWhy.LearnedCurve && noHot.Statuses[^1].Input == FanInput.Core && noHot.Curves![ActivityKind.Gaming].SequenceEqual(LearnedCurve.StartPercents),
              $"\"{noHot.Statuses[^1].Text}\"; curve {string.Join(" ", noHot.Curves![ActivityKind.Gaming].Select(x => x.ToString("0.#")))}");

        // 60 s of game, 120 s of desktop: Gaming runs ~150 s (the 60 s hold and the 30 s wait included), then Desktop ~30 s,
        // so no single activity fills a 3-minute window.
        // Both targets far above the 60 °C input, so a window carried across the switch would learn.
        var flipper = new FakeFans();
        var flipOpts = gamingOpts with
        {
            Activities = new Dictionary<ActivityKind, ActivityProfile>(gamingOpts.Activities) { [ActivityKind.Desktop] = new(70, SmartPriority.Quiet, 0) },
        };
        using (var fc = flipper.Make(flipOpts, range: (30, 100)))
        {
            for (int t = 0; t < 1200; t++)
            {
                flipper.Now += TimeSpan.FromSeconds(1);
                var smp = t % 180 < 60 ? Game(t) : new ActivitySample(20, 10, 0, 0, 0.65, false, "explorer");
                fc.Tick(new FanTemps(52, 60, null, 60.5, 0.65, Activity: smp));
            }
            bool untouched = fc.CurveFor(ActivityKind.Gaming).Percents.SequenceEqual(LearnedCurve.StartPercents)
                             && fc.CurveFor(ActivityKind.Desktop).Percents.SequenceEqual(LearnedCurve.StartPercents);
            Check("Curve: switching activity before a 3-minute window fills learns nothing, in either activity",
                  untouched, $"Gaming and Desktop curves at the start: {untouched}");
        }

        var idle = RunPlant(gamingOpts with { SmartIdleStop = true, SmartIdleStopBelowC = 50 }, _ => 30, 15 * 60, startC: 40,
                            activity: _ => new ActivitySample(3, 5, 0, 0, 0.075, false, "explorer"));
        Check("Curve: idle 0 RPM still hands the fans to the driver",
              idle.Statuses[^1].Percent is null && idle.Statuses[^1].Why == FanWhy.ZeroRpm, $"\"{idle.Statuses[^1].Text}\"");

        var switched = RunPlant(gamingOpts, _ => 260, 15 * 60, startC: 45, activity: Game, style: t => t < 300 ? SmartStyle.Target : SmartStyle.Curve);
        int jump = Enumerable.Range(300, 120).Max(i => Math.Abs(switched.FanPercent[i] - switched.FanPercent[i - 1]));
        Check("Curve: switching from Target to Curve while running moves the fans by ramps, no jump",
              jump <= 5 && switched.Statuses[^1].Why is FanWhy.LearnedCurve or FanWhy.Limit, $"largest one-second change after the switch {jump} %");

        var resumed = new FakeFans();
        using (var fc = resumed.Make(gamingOpts, range: (30, 100)))
        {
            FanTemps At60() => new(52, 60, null, 60.5, 0.65, Activity: Game(0));
            for (int t = 0; t < 100; t++) { resumed.Now += TimeSpan.FromSeconds(1); fc.Tick(At60()); }
            fc.ForgetLastReading();
            for (int t = 0; t < 100; t++) { resumed.Now += TimeSpan.FromSeconds(1); fc.Tick(At60()); }
            bool notYet = fc.CurveFor(ActivityKind.Gaming).Percents.SequenceEqual(LearnedCurve.StartPercents);
            for (int t = 0; t < 100; t++) { resumed.Now += TimeSpan.FromSeconds(1); fc.Tick(At60()); }
            bool later = !fc.CurveFor(ActivityKind.Gaming).Percents.SequenceEqual(LearnedCurve.StartPercents);
            Check("Curve: after a resume the 3-minute window starts again (nothing learned at 200 s), then learns",
                  notYet && later, $"unchanged at 200 s {notYet}, learned by 300 s {later}");
        }

        // Fix pass (final review, 2026-11-09).
        // Real game power swings more than 5 % second to second: judged per reading, 1 window in 5 h of Gaming completed.
        var noisy = RunPlant(gamingOpts, t => 260 * (1 + 0.08 * Math.Sin(t * 1.7)), 30 * 60, startC: 45, activity: Game);
        Check("Curve: power swinging ±8 % second to second around a steady 260 W still counts as steady, so the curve learns",
              !noisy.Curves![ActivityKind.Gaming].SequenceEqual(LearnedCurve.StartPercents),
              $"Gaming curve {string.Join(" ", noisy.Curves![ActivityKind.Gaming].Select(x => x.ToString("0.#")))}");

        var leaving = new FakeFans();
        using (var fc = leaving.Make(gamingOpts, range: (30, 100)))
        {
            for (int t = 0; t < 5; t++) { leaving.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(52, 60, null, 60.5, 0.65, Activity: Game(0))); }
            bool had = fc.CurveTick is not null;
            fc.Options = fc.Options with { Mode = FanMode.Driver };
            leaving.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(52, 60, null, 60.5, 0.65));
            Check("Curve: leaving Auto clears the curve tick, so no stale curve minutes are logged",
                  had && fc.CurveTick is null, $"tick in Auto {had}, after switching to Driver {(fc.CurveTick is null ? "none" : "still there")}");
        }

        // Idle with 0 RPM at 40 °C: the fans only run from 40 to 45 °C, so an Idle target of 40 always read as over.
        var bandFans = new FakeFans();
        var bandOpts = gamingOpts with
        {
            SmartIdleStop = true, SmartIdleStopBelowC = 40,
            Activities = new Dictionary<ActivityKind, ActivityProfile>(gamingOpts.Activities) { [ActivityKind.Idle] = new(40, SmartPriority.Quiet, 0) },
        };
        using (var fc = bandFans.Make(bandOpts, range: (30, 100)))
        {
            for (int t = 0; t < 400; t++) { bandFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(36, 43, null, 43.5, 0.05, Activity: new ActivitySample(1, 2, 0, 0, 0.05, false, "explorer"))); }
            Check("Curve: inside the 0 RPM band (40-45 °C here) the Idle curve doesn't learn upwards",
                  fc.CurveFor(ActivityKind.Idle).Percents.SequenceEqual(LearnedCurve.StartPercents), $"Idle curve {Show(Deltas(fc.CurveFor(ActivityKind.Idle)))}");
        }

        // A light Roblox lobby runs on Desktop's profile: its lessons belong to Desktop's curve, not Gaming's.
        var lobbyFans = new FakeFans();
        using (var fc = lobbyFans.Make(gamingOpts with { Games = ["RobloxPlayerBeta"] }, range: (30, 100)))
        {
            for (int t = 0; t < 600; t++) { lobbyFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(44, 50, null, 50.5, 0.05, Activity: new ActivitySample(10, 5, 0, 0, 0.05, false, "RobloxPlayerBeta"))); }
            bool gamingKept = fc.CurveFor(ActivityKind.Gaming).Percents.SequenceEqual(LearnedCurve.StartPercents);
            bool desktopLearned = !fc.CurveFor(ActivityKind.Desktop).Percents.SequenceEqual(LearnedCurve.StartPercents);
            bool gameKept = fc.CurveFor(ActivityKind.Gaming, "RobloxPlayerBeta").Percents.SequenceEqual(LearnedCurve.StartPercents);
            Check("Curve: a light lobby (Desktop's profile) teaches Desktop's curve and leaves Gaming's and the game's own alone",
                  gamingKept && desktopLearned && gameKept, $"Gaming untouched {gamingKept}, Desktop learned {desktopLearned}, game's own untouched {gameKept}");
            // Still named for the game history: a session of nothing but a quiet lobby went unrecorded (bug check, 2026-12-20).
            Check("Game sessions: a light lobby is still Gaming and named, so its session is kept",
                  fc.Status.Activity == ActivityKind.Gaming && fc.Status.Game == "RobloxPlayerBeta" && fc.Status.CurveGame is null,
                  $"{fc.Status.Activity}, game {fc.Status.Game ?? "none"}, curve's game {fc.Status.CurveGame ?? "none"}");
            for (int t = 0; t < 4; t++) { lobbyFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(44, 50, null, 50.5, 0.3, Activity: new ActivitySample(30, 5, 0, 0, 0.3, false, "Bionic", Running: [new(7, "RobloxPlayerBeta", null)]))); }
            var beside = fc.Status;
            lobbyFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(44, 50, null, 50.5, 0.3, Activity: new ActivitySample(30, 5, 0, 0, 0.3, false, "Bionic", Running: [new(8, "Bionic", null)])));
            var gone = fc.Status;
            lobbyFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(44, 50, null, 50.5, 0.3, Activity: new ActivitySample(30, 5, 0, 0, 0.3, false, "RobloxPlayerBeta")));
            bool again = fc.Status.GameRunning;
            fc.Options = gamingOpts with { Mode = FanMode.Fixed };
            lobbyFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(44, 50, null, 50.5, 0.3, Activity: new ActivitySample(30, 5, 0, 0, 0.3, false, "RobloxPlayerBeta")));
            Check("Game sessions: a game running beside a compute program still counts as played, until it closes; never out of Auto",
                  beside is { Activity: ActivityKind.Compute, Game: "RobloxPlayerBeta", GameRunning: true } && gone is { Activity: ActivityKind.Compute, GameRunning: false }
                  && again && !fc.Status.GameRunning, $"beside {beside.Activity}, {beside.Game}, running {beside.GameRunning}; closed {gone.GameRunning}; Fixed {fc.Status.GameRunning}");
        }
        // A recognised game learns its own curve from the default; other games share Gaming's (asked for 2026-11-20).
        var ownFans = new FakeFans();
        using (var fc = ownFans.Make(gamingOpts with { Games = ["RobloxPlayerBeta"] }, range: (30, 100)))
        {
            var robloxBusy = new ActivitySample(95, 50, 0, 0, 0.65, true, "RobloxPlayerBeta");
            for (int t = 0; t < 400; t++) { ownFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(52, 60, null, 60.5, 0.65, Activity: robloxBusy)); }
            bool own = !fc.CurveFor(ActivityKind.Gaming, "robloxplayerbeta").Percents.SequenceEqual(LearnedCurve.StartPercents);
            bool gamingKept = fc.CurveFor(ActivityKind.Gaming).Percents.SequenceEqual(LearnedCurve.StartPercents);
            bool named = fc.Status.CurveGame == "RobloxPlayerBeta" && fc.LearnedCopy().GameCurves!.ContainsKey("RobloxPlayerBeta");
            Check("Curve: a busy listed game learns its own curve (named in the status and the save), Gaming's stays at the start",
                  own && gamingKept && named, $"own learned {own}, Gaming untouched {gamingKept}, named {named} ({fc.Status.CurveGame ?? "none"})");
            // Still rendering with a browser in front (a second monitor): its own curve, not Gaming's (review, 2026-11-20).
            for (int t = 0; t < 5; t++) { ownFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(52, 60, null, 60.5, 0.65, Activity: robloxBusy with { Fullscreen = false, ProcessName = "chrome" })); }
            bool behind = fc.Status.CurveGame == "RobloxPlayerBeta";
            Check("Curve: a listed game still busy behind another window keeps its own curve", behind, $"curve {fc.Status.CurveGame ?? "Gaming's"}");
            for (int t = 0; t < 60; t++) { ownFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(52, 60, null, 60.5, 0.65, Activity: Game(t))); }
            var gameCurve = fc.CurveFor(ActivityKind.Gaming, "RobloxPlayerBeta").Percents.ToArray();
            for (int t = 0; t < 400; t++) { ownFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(52, 60, null, 60.5, 0.65, Activity: Game(t))); }
            bool shared = fc.Status.CurveGame is null && !fc.CurveFor(ActivityKind.Gaming).Percents.SequenceEqual(LearnedCurve.StartPercents);
            bool gameSame = fc.CurveFor(ActivityKind.Gaming, "RobloxPlayerBeta").Percents.ToArray().SequenceEqual(gameCurve);
            Check("Curve: an unlisted game after it learns Gaming's shared curve and leaves the listed game's as it was",
                  shared && gameSame, $"on Gaming's {shared}, listed game's kept {gameSame}");
            fc.ResetLearning();
            Check("Curve: Reset learning starts the games' own curves over too",
                  fc.CurveFor(ActivityKind.Gaming, "RobloxPlayerBeta").Percents.SequenceEqual(LearnedCurve.StartPercents),
                  $"game {Show(Deltas(fc.CurveFor(ActivityKind.Gaming, "RobloxPlayerBeta")))}");
        }
        string gameDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"retweak-game-curves-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(gameDir);
            double[] gamePts = [30, 32, 35, 40, 46, 53, 61, 70, 84, 100];
            var acts = new Dictionary<ActivityKind, double[]> { [ActivityKind.Gaming] = LearnedCurve.StartPercents.ToArray() };
            string? why = AirflowStore.Save("Sim GPU", new LearnedState(null, null, null, acts, SmartInput.Hotspot,
                                                                     new Dictionary<string, double[]> { ["RobloxPlayerBeta"] = gamePts }), DiagLevel.Debug, gameDir);
            var back = AirflowStore.Load("Sim GPU", gameDir);
            string file = File.ReadAllText(Path.Combine(gameDir, "fan-curves.json"));
            using var fromFile = new FakeFans().Make(new FanOptions { Mode = FanMode.Smart }, range: (30, 100), learned: back);
            bool ok = why is null && file.Contains("\"game:RobloxPlayerBeta\"") && back.Curves is { Count: 1 }
                      && back.GameCurves is { Count: 1 } g && g["robloxplayerbeta"].SequenceEqual(gamePts)
                      && fromFile.CurveFor(ActivityKind.Gaming, "RobloxPlayerBeta").Percents.SequenceEqual(gamePts);
            Check("Curve: a game's own curve saves as \"game:<name>\" beside the activities (which an older build skips) and loads back",
                  ok, $"{why ?? "saved"}; activities {back.Curves?.Count}, games {back.GameCurves?.Count}");
        }
        finally { Directory.Delete(gameDir, true); }
        // 0 RPM ends on power averaged over a few seconds, not one second's: a 121 W spike started the fans at 39 °C (2026-11-19).
        var spikeFans = new FakeFans();
        using (var fc = spikeFans.Make(gamingOpts with { SmartIdleStop = true, SmartIdleStopBelowC = 40, SmartIdleStopGapC = 3 }, range: (30, 100)))
        {
            var video = new ActivitySample(8, 6, 0, 3, 0.12, false, "chrome");
            void Tick(double power) { spikeFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(34, 38, null, 38.5, power, Activity: video with { PowerFraction = power })); }
            for (int t = 0; t < 30; t++) Tick(0.12);
            bool stoppedFirst = fc.ZeroRpmStopped;
            Tick(0.34); // one second over 30 % of the limit
            bool keptThroughSpike = fc.ZeroRpmStopped;
            for (int t = 0; t < 5; t++) Tick(0.12);
            bool stillStopped = fc.ZeroRpmStopped;
            int lastingFor = 0;
            for (; lastingFor < 30 && fc.ZeroRpmStopped; lastingFor++) Tick(0.35); // a lasting load just over 30 %
            Check("0 RPM: a one-second power spike doesn't start the fans; a lasting one does within seconds",
                  stoppedFirst && keptThroughSpike && stillStopped && !fc.ZeroRpmStopped && lastingFor <= 10,
                  $"stopped {stoppedFirst}; through a 1 s spike {keptThroughSpike}, after {stillStopped}; a lasting 35 % started them after {lastingFor} s");
        }
        // Closing hides to the tray, but never blocks Windows shutting down or signing out (2026-11-19).
        var trayOn = new AppSettings { CloseToTray = true };
        Check("Close to tray: the window hides on close, but not when exiting or when Windows shuts down or signs out",
              trayOn.HidesOnClose(exiting: false, shuttingDown: false) && !trayOn.HidesOnClose(false, shuttingDown: true)
              && !trayOn.HidesOnClose(exiting: true, false) && !new AppSettings { CloseToTray = false }.HidesOnClose(false, false),
              $"plain close hides {trayOn.HidesOnClose(false, false)}; shutdown hides {trayOn.HidesOnClose(false, true)}");
        // 0 RPM: unknown power ends it at once (counted as 35 %), and its average starts over after sleep (2026-11-19).
        var unknownFans = new FakeFans();
        using (var fc = unknownFans.Make(gamingOpts with { SmartIdleStop = true, SmartIdleStopBelowC = 40, SmartIdleStopGapC = 3 }, range: (30, 100)))
        {
            var idleNow = new ActivitySample(1, 2, 0, 0, 0.05, false, "explorer");
            for (int t = 0; t < 30; t++) { unknownFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(34, 38, null, 38.5, 0.05, Activity: idleNow)); }
            bool stopped = fc.ZeroRpmStopped;
            unknownFans.Now += TimeSpan.FromSeconds(1);
            fc.Tick(new FanTemps(34, 38, null, 38.5, null, Activity: idleNow with { PowerFraction = null }));
            Check("0 RPM: power the card won't report ends it at once (counted as moderate load), not after the average catches up",
                  stopped && !fc.ZeroRpmStopped, $"stopped {stopped}; after one tick without power still stopped {fc.ZeroRpmStopped}");
        }
        // 0 RPM hands the fans to the driver, which decides when they stop: the status says what they're doing, not "can stop"
        // while they audibly run (logs, 2026-11-23 and 11-26).
        var spinFans = new FakeFans();
        using (var fc = spinFans.Make(gamingOpts with { SmartIdleStop = true, SmartIdleStopBelowC = 40, SmartIdleStopGapC = 3 }, range: (30, 100)))
        {
            var idleNow = new ActivitySample(1, 2, 0, 0, 0.05, false, "explorer");
            string At(int? rpm) { spinFans.Now += TimeSpan.FromSeconds(1); return fc.Tick(new FanTemps(34, 38, null, 38.5, 0.05, Activity: idleNow, FanRpm: rpm)).Text; }
            for (int t = 0; t < 30; t++) At(500);
            string spinning = At(790), stopped = At(0), unknown = At(null);
            Check("0 RPM: the status says the driver is still running the fans while they spin, and when it has stopped them",
                  fc.ZeroRpmStopped && spinning.Contains("still running the fans at 790 RPM") && stopped.Contains("fans stopped by the driver")
                  && unknown.Contains("driver can stop the fans"),
                  $"spinning: {spinning} | stopped: {stopped} | no reading: {unknown}");
        }
        // A desktop burst takes the hotspot past back-on for a few seconds (1-9 s in the logs, 2026-11-23 to 11-28): the fans
        // stay stopped. Over it for 10 s they come back, and 8 °C over it at once.
        bool StaysStopped(double[] hotspots)
        {
            var burstFans = new FakeFans();
            using var fc = burstFans.Make(gamingOpts with { SmartIdleStop = true, SmartIdleStopBelowC = 43, SmartIdleStopGapC = 2 }, range: (30, 100));
            var desk = new ActivitySample(5, 3, 0, 0, 0.09, false, "explorer");
            void At(double hot) { burstFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(hot - 4, hot, null, hot + 0.5, 0.09, Activity: desk, FanRpm: 0)); }
            for (int t = 0; t < 30; t++) At(41);
            if (!fc.ZeroRpmStopped) return false;
            foreach (double h in hotspots) At(h);
            return fc.ZeroRpmStopped;
        }
        // Auto's input is smoothed (~4 s at idle), so a reading reaches it a few seconds late: 25 s at 46 °C puts it over 45 °C
        // for well over 10 s, 5 s at 60 °C takes it past 53 °C.
        double[] burst8s = [.. Enumerable.Repeat(48.0, 8), .. Enumerable.Repeat(42.0, 20)];
        double[] lasting = [.. Enumerable.Repeat(46.0, 25)];
        double[] bigJump = [.. Enumerable.Repeat(60.0, 5)];
        bool burstKept = StaysStopped(burst8s), lastingKept = StaysStopped(lasting), jumpKept = StaysStopped(bigJump);
        Check("0 RPM: an 8 s burst past back-on keeps the fans stopped; 10 s over it brings them back, 8 °C over it at once",
              burstKept && !lastingKept && !jumpKept,
              $"8 s at 48 °C: {(burstKept ? "stopped" : "restarted")}; 25 s at 46 °C: {(lastingKept ? "stopped" : "restarted")}; 5 s at 60 °C: {(jumpKept ? "stopped" : "restarted")}");
        // The card's own fan stop keeps the fans at ~530 RPM from ~60 W (log, 2026-11-27): Auto takes them back after
        // DriverStopWait, and hands over again only well under that power, where the driver does stop them.
        var keptFans = new FakeFans();
        using (var fc = keptFans.Make(gamingOpts with { SmartIdleStop = true, SmartIdleStopBelowC = 43, SmartIdleStopGapC = 2 }, range: (30, 100)))
        {
            var desk = new ActivitySample(10, 5, 0, 0, 0.15, false, "explorer");
            void At(double power, int rpm) { keptFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(36, 39, null, 39.5, power, Activity: desk with { PowerFraction = power }, FanRpm: rpm)); }
            At(0.15, 530);
            bool handedOver = fc.ZeroRpmStopped;
            int tookBackAfter = 0;
            for (; tookBackAfter < 120 && fc.ZeroRpmStopped; tookBackAfter++) At(0.15, 530);
            int? tookBackAt = fc.Status.Percent;
            bool ours = !fc.ZeroRpmStopped && tookBackAt >= 30;
            for (int t = 0; t < 180; t++) At(0.15, 530); // the same power, minutes on: not handed over again
            bool keptAtSamePower = !fc.ZeroRpmStopped;
            int toIdle = 0;
            for (; toIdle < 60 && !fc.ZeroRpmStopped; toIdle++) At(0.09, 0); // ~36 W: the driver stops them here
            for (int t = 0; t < 120; t++) At(0.09, 0);
            Check("0 RPM: fans the driver keeps running after a handover are taken back, and handed over again only at lower power",
                  handedOver && tookBackAfter is >= 44 and <= 47 && ours && keptAtSamePower && toIdle <= 15 && fc.ZeroRpmStopped,
                  $"handed over {handedOver}; taken back after {tookBackAfter} s at {tookBackAt}%; same power 3 min later still ours {keptAtSamePower}; " +
                  $"at lower power handed over after {toIdle} s, still stopped {fc.ZeroRpmStopped}");
        }
        var sleepFans = new FakeFans();
        using (var fc = sleepFans.Make(gamingOpts with { SmartIdleStop = true, SmartIdleStopBelowC = 40, SmartIdleStopGapC = 3 }, range: (30, 100)))
        {
            var video = new ActivitySample(8, 6, 0, 3, 0.9, false, "chrome");
            for (int t = 0; t < 60; t++) { sleepFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(34, 38, null, 38.5, 0.9, Activity: video)); }
            bool runningUnderLoad = !fc.ZeroRpmStopped;
            fc.ForgetLastReading(); // asleep, then awake and idle
            sleepFans.Now += TimeSpan.FromMinutes(30);
            fc.Tick(new FanTemps(34, 38, null, 38.5, 0.05, Activity: video with { PowerFraction = 0.05 }));
            Check("0 RPM: after sleep its power average starts from the new reading, not the load before",
                  runningUnderLoad && fc.ZeroRpmStopped, $"running under load {runningUnderLoad}; first idle tick after waking stopped {fc.ZeroRpmStopped}");
        }
        // A failed write ends that log only: logging turned on again meanwhile keeps its new log (2026-11-19).
        // In the profile: elevated (CI runs as root), a log outside it is refused on purpose.
        string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"retweak-swap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(logDir);
        try
        {
            var oldLog = new CsvLogger(Path.Combine(logDir, "old.csv"));
            var newLog = new CsvLogger(Path.Combine(logDir, "new.csv"));
            CsvLogger? current = newLog; // the user turned logging on again: the sampler's field holds the new log
            ConnectorSampler.DropFailedLog(ref current, oldLog);
            bool keptNew = ReferenceEquals(current, newLog);
            CsvLogger? onlyOne = oldLog;
            ConnectorSampler.DropFailedLog(ref onlyOne, oldLog);
            Check("Connector log: a failed write ends only that log, not one just turned on in its place",
                  keptNew && onlyOne is null, $"new log kept {keptNew}; the failed one ended {onlyOne is null}");
            newLog.Dispose();
        }
        finally { Directory.Delete(logDir, recursive: true); }
        // Into Auto from a mode on another input: Auto starts from its own reading, not the last mode's (2026-11-19).
        var modeFans = new FakeFans();
        using (var fc = modeFans.Make(gamingOpts with { Mode = FanMode.Smart, SmartInput = SmartInput.Hotspot }, range: (30, 100)))
        {
            var idleNow = new ActivitySample(1, 2, 0, 0, 0.05, false, "explorer");
            var reading = new FanTemps(40, 50, null, 50.5, 0.05, Activity: idleNow);
            for (int t = 0; t < 10; t++) { modeFans.Now += TimeSpan.FromSeconds(1); fc.Tick(reading); } // Auto on the hotspot first
            fc.Options = gamingOpts with { Mode = FanMode.Curve, Source = FanSource.Core };
            for (int t = 0; t < 30; t++) { modeFans.Now += TimeSpan.FromSeconds(1); fc.Tick(reading); }
            fc.Options = gamingOpts with { Mode = FanMode.Smart, SmartInput = SmartInput.Hotspot };
            modeFans.Now += TimeSpan.FromSeconds(1);
            fc.Tick(reading);
            Check("Mode switch: Auto starts from its own input (the hotspot, 50 °C), not the core the last mode followed (40 °C)",
                  fc.Status.SourceTempC >= 49, $"first Auto reading {fc.Status.SourceTempC:F1} °C");
        }
        // A light listed game gets 0 RPM like the desktop: a game on the list kept the fans on at 37 °C (log, 2026-11-10).
        var lobbyZero = new FakeFans();
        using (var fc = lobbyZero.Make(gamingOpts with { Games = ["RobloxPlayerBeta"], SmartIdleStop = true, SmartIdleStopBelowC = 40, SmartIdleStopGapC = 3 }, range: (30, 100)))
        {
            for (int t = 0; t < 30; t++) { lobbyZero.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(34, 38, null, 38.5, 0.1, Activity: new ActivitySample(10, 5, 0, 0, 0.1, false, "RobloxPlayerBeta"))); }
            bool lobbyStopped = fc.ZeroRpmStopped;
            var lobbyActivity = fc.Status.Activity;
            for (int t = 0; t < 60; t++) { lobbyZero.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(34, 38, null, 38.5, 0.6, Activity: new ActivitySample(70, 60, 0, 0, 0.6, false, "RobloxPlayerBeta"))); }
            Check("0 RPM: a light listed game stops the fans below 40 °C; a busy one doesn't",
                  lobbyStopped && lobbyActivity == ActivityKind.Gaming && !fc.ZeroRpmStopped, $"light: stopped {lobbyStopped} ({lobbyActivity}); busy: stopped {fc.ZeroRpmStopped}");
        }

        var resetMid = new FakeFans();
        using (var fc = resetMid.Make(gamingOpts, range: (30, 100)))
        {
            for (int t = 0; t < 170; t++) { resetMid.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(52, 60, null, 60.5, 0.65, Activity: Game(0))); }
            fc.ResetLearning();
            for (int t = 0; t < 20; t++) { resetMid.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(52, 60, null, 60.5, 0.65, Activity: Game(0))); }
            Check("Curve: a reset 170 s into a window starts the window again, so nothing from before it is learned",
                  fc.CurveFor(ActivityKind.Gaming).Percents.SequenceEqual(LearnedCurve.StartPercents), $"Gaming {Show(Deltas(fc.CurveFor(ActivityKind.Gaming)))}");
        }

        var failsafeFans = new FakeFans();
        using (var fc = failsafeFans.Make(gamingOpts, range: (30, 100)))
        {
            failsafeFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(55, 60, null, 60.5, 0.65, Activity: Game(0)));
            failsafeFans.Now += TimeSpan.FromSeconds(1); var st = fc.Tick(new FanTemps(80, 108, null, 110, 0.9, Activity: Game(0)));
            Check("Curve: a hotspot failsafe still goes straight to 100 %", failsafeFans.Speed == 100 && st.Why == FanWhy.Failsafe,
                  $"{failsafeFans.Speed} %, \"{st.Text}\"");
        }

        string keyDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"retweak-keys-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(keyDir);
            File.WriteAllText(Path.Combine(keyDir, "fan-curves.json"),
                "{\"Sim GPU\":{\"Gaming\":[30,33,37,42,48,55,63,72,86,100],\"Turbo\":[1,2,3]},\"Other GPU\":{\"Idle\":[30,30,30,30,30,30,30,30,30,100]}}");
            var got = AirflowStore.Load("Sim GPU", keyDir).Curves;
            Check("Curve: an activity name this build doesn't know is skipped, not the whole file",
                  got is not null && got.ContainsKey(ActivityKind.Gaming) && got.Count == 1, got is null ? "nothing loaded" : $"loaded {string.Join(",", got.Keys)}");
        }
        finally { try { Directory.Delete(keyDir, recursive: true); } catch (IOException) { } }

        var gappy = new CurveMinute();
        CurveMinuteSummary? gs = null;
        for (int t = 0; t <= 60; t++)
            gs ??= gappy.Add(TimeSpan.FromSeconds(t), new CurveTick(ActivityKind.Gaming, 68, t < 30 ? double.NaN : 64, 50, false, null, null, t, null), 50, pts0());
        Check("Curve minute: seconds without a readable input are left out of its input average", gs is { InputAvgC: 64, InputMaxC: 64 },
              $"input avg {gs?.InputAvgC}, max {gs?.InputMaxC}");
        var split = new CurveMinute();
        var split1 = new List<CurveMinuteSummary>();
        for (int t = 0; t < 30; t++)
            if (split.Add(TimeSpan.FromSeconds(t), new CurveTick(ActivityKind.Gaming, 68, 64, 50, false, null, null, t, null), 50, pts0()) is { } x) split1.Add(x);
        for (int t = 100; t < 140; t++)
            if (split.Add(TimeSpan.FromSeconds(t), new CurveTick(ActivityKind.Desktop, 45, 50, 30, false, null, null, t - 100, null), 30, pts0()) is { } x) split1.Add(x);
        Check("Curve minute: a gap or an activity change closes the minute, so Gaming's ticks aren't filed under Desktop",
              split1.Count >= 1 && split1[0].Activity == "Gaming" && split1[0].InputAvgC == 64,
              split1.Count == 0 ? "no summary" : $"first: {split1[0].Activity}, input {split1[0].InputAvgC}");
        static double[] pts0() => [.. LearnedCurve.StartPercents];

        // The chart's 0 RPM zone is the controller's own, on its own scale, and only while it applies.
        var zeroFans = new FakeFans();
        using (var fc = zeroFans.Make(gamingOpts with { SmartIdleStop = true, SmartIdleStopBelowC = 40 }, range: (30, 100)))
        {
            var idleSample = new ActivitySample(1, 2, 0, 0, 0.05, false, "explorer");
            void Run(int secs, FanTemps temps) { for (int t = 0; t < secs; t++) { zeroFans.Now += TimeSpan.FromSeconds(1); fc.Tick(temps); } }
            Run(30, new FanTemps(33, 38, null, 38.5, 0.05, Activity: idleSample));
            bool stopped = fc.ZeroRpmStopped;
            Run(30, new FanTemps(37, 43, null, 43.5, 0.05, Activity: idleSample));
            var zone = fc.ZeroRpmZone;
            bool stillStopped = fc.ZeroRpmStopped; // 43 °C: above the 40 °C stop, under the 45 °C back-on
            Run(30, new FanTemps(41, 47, null, 47.5, 0.05, Activity: idleSample));
            Check("0 RPM zone: stopped below 40 °C, still stopped at 43 °C (zone 40-45), running from 45 °C",
                  stopped && stillStopped && zone == (40, 45) && !fc.ZeroRpmStopped, $"38 °C {stopped}, 43 °C {stillStopped} {zone}, 47 °C {fc.ZeroRpmStopped}");
            Run(30, new FanTemps(33, 38, null, 38.5, 0.05, Activity: idleSample));
            zeroFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(33, 38, 101, 38.5, 0.05, Activity: idleSample));
            Check("0 RPM zone: a failsafe while stopped clears it (the fans are at full speed, not in 0 RPM)",
                  !fc.ZeroRpmStopped && zeroFans.Speed == 100, $"stopped {fc.ZeroRpmStopped}, fans {zeroFans.Speed}%");
            Run(30, new FanTemps(33, 38, null, 38.5, 0.05, Activity: idleSample)); // stopped again
            bool stoppedBefore = fc.ZeroRpmStopped;
            fc.ReleaseToDriver();
            Check("0 RPM zone: handing stopped fans to the driver clears it, in the status too", stoppedBefore && fc.ZeroRpmZone is null && !fc.ZeroRpmStopped
                  && fc.Status.ZeroRpmZone is null && !fc.Status.ZeroRpmStopped, $"stopped before {stoppedBefore}, after {fc.ZeroRpmZone}, status {fc.Status.ZeroRpmZone}");
        }
        // A gap you choose: off below 40 °C, on again from 43 °C (asked for 2026-11-09).
        var gapFans = new FakeFans();
        using (var fc = gapFans.Make(gamingOpts with { SmartIdleStop = true, SmartIdleStopBelowC = 40, SmartIdleStopGapC = 3 }, range: (30, 100)))
        {
            var idleSample = new ActivitySample(1, 2, 0, 0, 0.05, false, "explorer");
            void Run(int secs, double hot) { for (int t = 0; t < secs; t++) { gapFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(hot - 5, hot, null, hot + 0.5, 0.05, Activity: idleSample)); } }
            Run(30, 38);
            bool off = fc.ZeroRpmStopped;
            Run(30, 42.2);
            bool stillOff = fc.ZeroRpmStopped;
            var zone = fc.ZeroRpmZone;
            Run(30, 43.6);
            Check("0 RPM gap: with a 3 °C gap the fans stop below 40 °C, stay off at 42 °C and come back from 43 °C",
                  off && stillOff && zone == (40, 43) && !fc.ZeroRpmStopped, $"38 °C off {off}, 42 °C off {stillOff} {zone}, 43.6 °C off {fc.ZeroRpmStopped}");
        }
        string gapFile = Path.Combine(Path.GetTempPath(), $"retweak-gap-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(gapFile, "{ \"Fans\": { \"SmartIdleStopGapC\": 0, \"FailsafeTempC\": 80 } }");
            var gapLoaded = AppSettings.Load(gapFile).Settings.Fans;
            Check("0 RPM gap: an out-of-range gap in settings.json is clamped, not a reason to reset the whole fan section",
                  gapLoaded.SmartIdleStopGapC == 1 && gapLoaded.FailsafeTempC == 80, $"gap {gapLoaded.SmartIdleStopGapC}, core failsafe {gapLoaded.FailsafeTempC}");
        }
        finally { File.Delete(gapFile); File.Delete(gapFile + ".bad"); }
        // A new Auto input starts the curves over, judged against the input they were learned on (saved with them), so a
        // change made while nothing ran counts too; startup on the same input and other settings keep them (2026-11-10).
        double[] learnedPts = LearnedCurve.StartPercents.Select(p => Math.Min(100, p + 5)).ToArray();
        var fresh = new LearnedCurve(30, 100).Percents;
        bool Starts(SmartInput? learnedOn, Action<FanController> then)
        {
            var at = TimeSpan.Zero;
            using var fc = new FanController(_ => CardWrite.Ok, () => null, () => null, (30, 100), () => at,
                new LearnedState(null, null, null, new Dictionary<ActivityKind, double[]> { [ActivityKind.Gaming] = learnedPts }, learnedOn)); // as GpuControl: load, then settings
            then(fc);
            return fc.CurveFor(ActivityKind.Gaming).Percents.SequenceEqual(learnedPts);
        }
        bool keptAtStart = Starts(SmartInput.Average, fc => fc.Options = gamingOpts with { SmartInput = SmartInput.Average });
        bool keptOldFile = Starts(null, fc => fc.Options = gamingOpts with { SmartInput = SmartInput.Average });
        bool keptOnOther = Starts(SmartInput.Average, fc => { fc.Options = gamingOpts with { SmartInput = SmartInput.Average }; fc.Options = gamingOpts with { SmartInput = SmartInput.Average, CeilingC = 79 }; });
        bool keptInTest = Starts(SmartInput.Average, fc => fc.Options = new FanOptions { Mode = FanMode.Fixed, FixedPercent = 50 }); // --fan 50: defaults' input
        bool resetOnChange = !Starts(SmartInput.Average, fc => { fc.Options = gamingOpts with { SmartInput = SmartInput.Average }; fc.Options = gamingOpts with { SmartInput = SmartInput.Hotspot }; });
        bool resetWhileOff = !Starts(SmartInput.Hotspot, fc => fc.Options = gamingOpts with { SmartInput = SmartInput.Average }); // --set while nothing ran
        Check("Curve: a new Auto input starts the learned curves over (also one set while nothing ran); same input, other settings and other modes keep them",
              keptAtStart && keptOldFile && keptOnOther && keptInTest && resetOnChange && resetWhileOff,
              $"kept: startup {keptAtStart}, old file {keptOldFile}, other setting {keptOnOther}, Fixed test {keptInTest}; reset: change {resetOnChange}, set while off {resetWhileOff}");
        string inputDir = Path.Combine(Path.GetTempPath(), $"retweak-curves-input-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(inputDir);
            var curvesOnly = new Dictionary<ActivityKind, double[]> { [ActivityKind.Gaming] = learnedPts };
            AirflowStore.Save("Sim GPU", new LearnedState(null, null, null, curvesOnly, SmartInput.Average), DiagLevel.Debug, inputDir);
            var backIn = AirflowStore.Load("Sim GPU", inputDir).CurvesInput;
            var backCurves = AirflowStore.Load("Sim GPU", inputDir).Curves;
            AirflowStore.Save("Sim GPU", new LearnedState(null, null, null, curvesOnly, null), DiagLevel.Debug, inputDir);
            var noneIn = AirflowStore.Load("Sim GPU", inputDir).CurvesInput;
            Check("Curve: fan-curves.json keeps the input beside the curves, and the curves read back without it as an activity",
                  backIn == SmartInput.Average && backCurves is { Count: 1 } && backCurves[ActivityKind.Gaming].SequenceEqual(learnedPts) && noneIn is null,
                  $"input {backIn}, curves {backCurves?.Count}, unsaved input {noneIn?.ToString() ?? "none"}");
        }
        finally { Directory.Delete(inputDir, true); }
        // Your own top point for Auto's curve (asked for 2026-11-12).
        bool sameSpread = LearnedCurve.Spread(72).SequenceEqual(new double[] { 45, 48, 51, 54, 57, 60, 63, 66, 69, 72 }) && LearnedCurve.Spread(80)[^1] == 80;
        var topCurve = new LearnedCurve(30, 85, 80);
        for (int i = 0; i < 30; i++) topCurve.Learn(78, 60); // hot: steps up again and again
        bool pinned = topCurve.Percents[^1] == 85 && topCurve.Percents.All(p => p <= 85) && topCurve.PercentAt(80) == 85 && topCurve.PercentAt(90) == 85
                      && Math.Abs(topCurve.PercentAt(76.5) - (topCurve.Percents[8] + topCurve.Percents[9]) / 2) < 1e-9; // 76.5 halfway on the 80 °C spacing
        Check("Curve top: the points spread from 45 °C to your top (72 as before), and learning never moves the top or goes over it",
              sameSpread && pinned, $"72 spread same {sameSpread}; top {topCurve.Percents[^1]} %, highest {topCurve.Percents.Max()} %");
        var topFans = new FakeFans();
        using (var fc = topFans.Make(gamingOpts with { SmartCurveTopC = 80, SmartCurveTopPercent = 85 }, range: (30, 100)))
        {
            var g = fc.CurveFor(ActivityKind.Gaming);
            bool made = g.Temps[^1] == 80 && g.Percents[^1] == 85;
            fc.Options = gamingOpts with { SmartCurveTopC = 75, SmartCurveTopPercent = 70 };
            bool reshaped = g.Temps[^1] == 75 && g.Percents[^1] == 70 && g.Percents.All(p => p <= 70);
            var topGame = new ActivitySample(95, 50, 0, 0, 0.65, true, "Frostpunk");
            topFans.Now += TimeSpan.FromSeconds(1);
            fc.Tick(new FanTemps(70, 106, null, 106.5, 0.65, Activity: topGame));
            Check("Curve top: the controller's curves take your top, a new one reshapes them, and a failsafe still goes to 100 %",
                  made && reshaped && fc.Status.Percent == 100, $"made {made}, reshaped {reshaped}, failsafe {fc.Status.Percent} %");
        }
        string topFile = Path.Combine(Path.GetTempPath(), $"retweak-top-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(topFile, "{ \"Fans\": { \"SmartCurveTopC\": 95, \"SmartCurveTopPercent\": 150, \"FailsafeTempC\": 80 } }");
            var topLoaded = AppSettings.Load(topFile).Settings.Fans;
            Check("Curve top: out of range in settings.json is clamped, not a reason to reset the fan section",
                  topLoaded is { SmartCurveTopC: 90, SmartCurveTopPercent: 100, FailsafeTempC: 80 }, $"top {topLoaded.SmartCurveTopC} °C {topLoaded.SmartCurveTopPercent} %, core failsafe {topLoaded.FailsafeTempC}");
        }
        finally { File.Delete(topFile); File.Delete(topFile + ".bad"); }
        string lowFailFile = Path.Combine(Path.GetTempPath(), $"retweak-lowfail-{Guid.NewGuid():N}.json");
        try
        {
            // A hotspot failsafe of 71 °C (above every default target) was valid before the top point existed: still valid, not a reset of the fans (review).
            File.WriteAllText(lowFailFile, "{ \"Fans\": { \"FailsafeHotspotC\": 71, \"SmartTargetHotspotC\": 60, \"FailsafeTempC\": 80 } }");
            var lowLoaded = AppSettings.Load(lowFailFile).Settings.Fans;
            Check("Curve top: a hotspot failsafe under the top (71 °C here) is still valid and keeps the fan section",
                  lowLoaded is { FailsafeHotspotC: 71, FailsafeTempC: 80 }, $"hotspot failsafe {lowLoaded.FailsafeHotspotC}, core failsafe {lowLoaded.FailsafeTempC}");
        }
        finally { File.Delete(lowFailFile); File.Delete(lowFailFile + ".bad"); }
        var topMinute = new CurveMinute();
        CurveMinuteSummary? topSum = null;
        for (int t = 0; t <= 61 && topSum is null; t++)
            topSum = topMinute.Add(TimeSpan.FromSeconds(t), new CurveTick(ActivityKind.Gaming, 68, 64, 50, false, null, null, t, null), 50, LearnedCurve.StartPercents, 80);
        var topLine = System.Text.Json.JsonSerializer.Serialize(new { msg = "curve minute", data = topSum });
        var topReport = CurveReport.Read([topLine]);
        var topText = new StringWriter();
        CurveReport.Print(topReport, topText);
        Check("Curve top: curve minutes carry the top, and --curve-report labels the points on it",
              topSum?.TopC == 80 && topReport is [{ TopC: 80 }], topText.ToString().Trim());
        // The VRM reading comes from the sensors' places, not their labels: a renamed label dropped the VRM limit silently.
        var boards = Enumerable.Range(0, 8).Select(i => new BoardTemp($"Sensor {i}", i switch { 0 => 70.0, 4 => 81.0, _ => 40.0 })).ToList();
        var vrmSnap = new GpuSnapshot(DateTime.Now, new GpuInfo(0, "Simulated card", 0, 0, 0, 0), 50, null, null, null, null, 100, 360, [], null, null, null,
                                      BoardTemps: boards);
        Check("VRM: the hottest VRM sensor is read by its place on the board, whatever the labels say", vrmSnap.VrmMaxC == 81,
              $"VRM {vrmSnap.VrmMaxC?.ToString() ?? "none"} with every label renamed");
        // Audit, 2026-11-11.
        var auditGame = new ActivitySample(95, 50, 0, 0, 0.65, true, "Frostpunk");
        KnobCheck();
        var nanFans = new FakeFans();
        using (var fc = nanFans.Make(gamingOpts, range: (30, 100)))
        {
            // The desktop: its Quiet profile smooths the input, where a NaN stuck (Gaming's Tight one doesn't smooth).
            var game = new ActivitySample(22, 10, 0, 0, 0.10, false, "explorer");
            for (int t = 0; t < 5; t++) { nanFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(double.NaN, double.NaN, null, double.NaN, 0.10, Activity: game)); }
            for (int t = 0; t < 60; t++) { nanFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(40, 46, null, 46.5, 0.10, Activity: game)); }
            int? afterNaN = fc.Status.Percent;
            nanFans.Now += TimeSpan.FromSeconds(1);
            fc.Tick(new FanTemps(95, double.NaN, null, double.NaN, 0.65, Activity: game));
            Check("NaN readings count as none: good readings bring the fans back off 100 %, and a NaN hotspot doesn't hide a hot core",
                  afterNaN < 100 && fc.Status.Percent == 100 && fc.Status.Why == FanWhy.Failsafe && fc.Status.Sensor == FanSensor.Core, $"after NaN then 58 °C: {afterNaN} %; core 95 °C: {fc.Status.Percent} % \"{fc.Status.Text}\"");
        }
        var vrmFans = new FakeFans();
        using (var fc = vrmFans.Make(gamingOpts, range: (30, 100)))
        {
            for (int t = 0; t < 10; t++) { vrmFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(50, 58, null, 58.5, 0.65, VrmMaxC: 70, Activity: auditGame)); }
            int before = fc.Status.Percent ?? 0;
            vrmFans.Now += TimeSpan.FromSeconds(1);
            fc.Tick(new FanTemps(50, 58, null, 58.5, 0.65, VrmMaxC: gamingOpts.VrmLimitC + 1, Activity: auditGame));
            Check("Failsafe: a VRM at its limit sends the fans straight to 100 %, not up at the ramp rate",
                  before < 100 && fc.Status.Percent == 100 && fc.Status.Why == FanWhy.Failsafe && fc.Status.Sensor == FanSensor.Vrm, $"{before} % -> {fc.Status.Percent} % \"{fc.Status.Text}\"");
        }
        var guardFans = new FakeFans();
        var guardOpts = gamingOpts with { SmartIdleStop = true, SmartIdleStopBelowC = 40 };
        using (var fc = guardFans.Make(guardOpts, range: (30, 100)))
        {
            var idleSample = new ActivitySample(1, 2, 0, 0, 0.05, false, "explorer");
            var cool = new FanTemps(33, 36, null, 36.5, 0.05, Activity: idleSample);
            for (int t = 0; t < 30; t++) { guardFans.Now += TimeSpan.FromSeconds(1); fc.Tick(cool); }
            bool stopped = fc.ZeroRpmStopped;
            fc.Options = guardOpts with { SmartIdleStop = false };
            for (int t = 0; t < 5; t++) { guardFans.Now += TimeSpan.FromSeconds(1); fc.Tick(cool); }
            fc.Options = guardOpts;
            bool againSoon = false;
            for (int t = 0; t < 20; t++) { guardFans.Now += TimeSpan.FromSeconds(1); fc.Tick(cool); againSoon |= fc.ZeroRpmStopped; }
            Check("0 RPM: once the fans come back, by any route (here 0 RPM turned off and on), they run a minute before stopping again",
                  stopped && !againSoon, $"stopped first {stopped}, stopped again within 20 s {againSoon}");
        }
        var stepFans = new FakeFans();
        using (var fc = stepFans.Make(gamingOpts, range: (30, 100)))
        {
            // Steady 62 °C on the hotspot against Gaming's 68: each 3-minute window steps the curve down 2 %, under the 5 % hold.
            var steadyGame = new FanTemps(55, 62, null, 62.5, 0.65, Activity: auditGame);
            int? firstStep = null, fanAtStep = null;
            fc.CurveDecided += d => { if (d.Step is not null && firstStep is null) firstStep = 1; };
            int st = 0;
            for (; st < 400 && firstStep is null; st++) { stepFans.Now += TimeSpan.FromSeconds(1); fc.Tick(steadyGame); fanAtStep = fc.Status.Percent; }
            for (int i = 0; i < 15; i++) { stepFans.Now += TimeSpan.FromSeconds(1); fc.Tick(steadyGame); }
            Check("Curve: a learning step reaches the fans at once, not held back by the 5 % output hold until the next window",
                  firstStep is not null && fc.CurveTick is { } ct && Math.Abs((fc.Status.Percent ?? 0) - ct.DemandPercent) < 1,
                  $"step after {st} s; fans {fanAtStep} % at the step, {fc.Status.Percent} % 15 s later, curve wants {fc.CurveTick?.DemandPercent:F1} %");
        }
        // Review of the graph and settings (2026-11-10): each line where the controller acts, on the chart's axis.
        string stopFile = Path.Combine(Path.GetTempPath(), $"retweak-stop-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(stopFile, "{ \"Fans\": { \"SmartIdleStopBelowC\": 75, \"FailsafeTempC\": 80 } }");
            var stopLoaded = AppSettings.Load(stopFile).Settings.Fans;
            Check("0 RPM temperature: out of range in settings.json is clamped, not a reason to reset the whole fan section",
                  stopLoaded.SmartIdleStopBelowC == 70 && stopLoaded.FailsafeTempC == 80, $"stop {stopLoaded.SmartIdleStopBelowC}, core failsafe {stopLoaded.FailsafeTempC}");
        }
        finally { File.Delete(stopFile); File.Delete(stopFile + ".bad"); }
        double? ChartLines(FanOptions opts, FanTemps temps, Func<FanController, double?> read)
        {
            var ff = new FakeFans();
            using var fc = ff.Make(opts, range: (30, 100));
            for (int t = 0; t < 5; t++) { ff.Now += TimeSpan.FromSeconds(1); fc.Tick(temps); }
            return read(fc);
        }
        var busy = new ActivitySample(95, 50, 0, 0, 0.65, true, "Frostpunk");
        var avgOpts = gamingOpts with { SmartInput = SmartInput.Average };
        double? avgCeil = ChartLines(avgOpts, new FanTemps(50, 60, null, 60.5, 0.65, Activity: busy), f => f.ChartCeilingC);
        double? hotCeil = ChartLines(gamingOpts, new FanTemps(50, 60, null, 60.5, 0.65, Activity: busy), f => f.ChartCeilingC);
        Check("Chart: the hotspot ceiling sits half the core-hotspot spread lower on the average's axis, at itself on the hotspot's",
              avgCeil == 75 && hotCeil == 80, $"average axis {avgCeil} (80 - 5), hotspot axis {hotCeil}");
        double? coreCurveCeil = ChartLines(avgOpts, new FanTemps(50, null, null, null, 0.65, Activity: busy), f => f.ChartCeilingC);
        double? coreTargetCeil = ChartLines(gamingOpts with { SmartStyle = SmartStyle.Target }, new FanTemps(50, null, null, null, 0.65, Activity: busy), f => f.ChartCeilingC);
        Check("Chart: without a hotspot the ceiling is the core's (80 - 8), plus the curve's offset in Curve style",
              coreCurveCeil == 76 && coreTargetCeil == 72, $"Curve, average offset {coreCurveCeil}; Target style {coreTargetCeil}");
        double? coreTarget = ChartLines(gamingOpts with { SmartStyle = SmartStyle.Target }, new FanTemps(50, null, null, null, 0.65, Activity: busy), f => f.ChartTargetC);
        double? hotTarget = ChartLines(gamingOpts with { SmartStyle = SmartStyle.Target }, new FanTemps(50, 60, null, 60.5, 0.65, Activity: busy), f => f.ChartTargetC);
        Check("Chart: Target style without a hotspot draws the target on the core's scale (Gaming 68 - 8), where Auto steers",
              coreTarget == 60 && hotTarget == 68, $"core {coreTarget}, hotspot {hotTarget}");
        var hotGame = gamingOpts with
        {
            SmartStyle = SmartStyle.Target,
            Activities = new Dictionary<ActivityKind, ActivityProfile>(gamingOpts.Activities) { [ActivityKind.Gaming] = new(100, SmartPriority.Tight, 5) },
        };
        double? cappedTarget = ChartLines(hotGame, new FanTemps(50, null, null, null, 0.65, Activity: busy), f => f.ChartTargetC);
        Check("Chart: the target line is capped under the failsafe like the steering (core 100 - 8 = 92, held at 88 - 3)",
              cappedTarget == hotGame.FailsafeTempC - 3, $"line at {cappedTarget}, failsafe {hotGame.FailsafeTempC}");
        var refusedFans = new FakeFans();
        using (var fc = refusedFans.Make(gamingOpts with { Games = ["RobloxPlayerBeta"] }, range: (30, 100)))
        {
            var lobby = new FanTemps(44, 50, null, 50.5, 0.1, Activity: new ActivitySample(10, 5, 0, 0, 0.1, false, "RobloxPlayerBeta"));
            for (int t = 0; t < 10; t++) { refusedFans.Now += TimeSpan.FromSeconds(1); fc.Tick(lobby); }
            refusedFans.Refuse = CardWrite.Failed("driver reset");
            for (int t = 0; t < 10; t++) { refusedFans.Now += TimeSpan.FromSeconds(1); fc.Tick(lobby with { CoreC = 58, HotspotC = 64, HotspotMaxC = 64.5 }); } // warmer: a new speed to write
            // The refused write's status carries the curve too: the one the chart shows must be the lobby's (Desktop's).
            Check("Chart: after a refused write the curve to show is still the lobby's (Desktop's), not Unknown's",
                  fc.Status.Why == FanWhy.Blocked && fc.Status.CurveActivity == ActivityKind.Desktop
                  && fc.Status.Curve?.Percents.SequenceEqual(fc.CurveFor(ActivityKind.Desktop).Percents) == true,
                  $"why {fc.Status.Why}, curve activity {fc.Status.CurveActivity}, curve {(fc.Status.Curve is null ? "none" : "set")}");
        }
        var coreZero = new FakeFans();
        using (var fc = coreZero.Make(gamingOpts with { SmartIdleStop = true, SmartIdleStopBelowC = 40 }, range: (30, 100)))
        {
            var idleSample = new ActivitySample(1, 2, 0, 0, 0.05, false, "explorer");
            for (int t = 0; t < 30; t++) { coreZero.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(30, null, null, null, 0.05, Activity: idleSample)); }
            // Stops at core 32 (40 - 8); in Curve style the chart's axis is the curve's input, core + 8: the zone is drawn there.
            Check("0 RPM zone: without a hotspot, in Curve style, it's on the curve's scale (40-45 °C), where the dot is",
                  fc.ZeroRpmZone == (40, 45) && fc.ZeroRpmStopped && fc.Status.SourceTempC == 38, $"{fc.ZeroRpmZone}, stopped {fc.ZeroRpmStopped}, dot at {fc.Status.SourceTempC}");
            Check("0 RPM zone: the status carries the zone and state with the reading (one snapshot for the chart)",
                  fc.Status.ZeroRpmZone == fc.ZeroRpmZone && fc.Status.ZeroRpmStopped, $"{fc.Status.ZeroRpmZone}, {fc.Status.ZeroRpmStopped}");
        }

        // Review of 389282d..8aa5801 (2026-11-09).
        var keep = new FakeFans();
        using (var fc = keep.Make(gamingOpts, range: (30, 100)))
        {
            void At60(int secs) { for (int t = 0; t < secs; t++) { keep.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(52, 60, null, 60.5, 0.65, Activity: Game(0))); } }
            At60(100);
            // What every settings save does: the same settings, read again, a new Activities dictionary.
            fc.Options = fc.Options with { Activities = new Dictionary<ActivityKind, ActivityProfile>(fc.Options.Activities) };
            At60(100);
            Check("Curve: saving unchanged settings mid-window doesn't restart the window (it learns at 180 s)",
                  !fc.CurveFor(ActivityKind.Gaming).Percents.SequenceEqual(LearnedCurve.StartPercents), $"Gaming {Show(Deltas(fc.CurveFor(ActivityKind.Gaming)))}");
        }
        var backFans = new FakeFans();
        using (var fc = backFans.Make(gamingOpts, range: (30, 100)))
        {
            for (int t = 0; t < 20; t++) { backFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(70, 86, null, 87, 0.9, Activity: Game(0))); }
            fc.Options = fc.Options with { Mode = FanMode.Fixed, FixedPercent = 60 };
            for (int t = 0; t < 120; t++) { backFans.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(45, 50, null, 50.5, 0.3)); }
            fc.Options = fc.Options with { Mode = FanMode.Smart };
            backFans.Now += TimeSpan.FromSeconds(1); var first = fc.Tick(new FanTemps(45, 50, null, 50.5, 0.3, Activity: Game(0)));
            Check("Curve: back in Auto after a cool spell, an old ceiling high doesn't push the fans",
                  first.Why != FanWhy.Ceiling && first.Steering?.Contains("ceiling") != true, $"\"{first.Text}\"");
        }
        var blind = new FakeFans();
        using (var fc = blind.Make(gamingOpts, range: (30, 100)))
        {
            blind.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(55, 62, null, 62.5, 0.65, Activity: Game(0)));
            blind.Now += TimeSpan.FromSeconds(1); var st = fc.Tick(new FanTemps(55, double.NaN, null, double.NaN, 0.65, Activity: Game(0)));
            Check("Curve: an unreadable input doesn't show as 0 °C", st.SourceTempC is not 0 && !st.Text.Contains("0.0 °C"), $"shown {st.SourceTempC?.ToString() ?? "nothing"}, \"{st.Text}\"");
        }
        string dupDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"retweak-dup-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dupDir);
            File.WriteAllText(Path.Combine(dupDir, "fan-curves.json"),
                "{\"Sim GPU\":{\"1\":[30,30,30,30,30,30,30,30,30,100],\"Desktop\":[30,31,32,33,34,35,36,37,38,100],\"Idle,Gaming\":[30,30,30,30,30,30,30,30,30,100]}}");
            IReadOnlyDictionary<ActivityKind, double[]>? dup = null; string? crash = null;
            try { dup = AirflowStore.Load("Sim GPU", dupDir).Curves; } catch (Exception ex) { crash = ex.GetType().Name; }
            Check("Curve: number keys and name lists in fan-curves.json are skipped, not a crash",
                  crash is null && dup is { Count: 1 } && dup[ActivityKind.Desktop][1] == 31, crash ?? $"loaded {(dup is null ? "nothing" : string.Join(",", dup.Keys))}");
        }
        finally { try { Directory.Delete(dupDir, recursive: true); } catch (IOException) { } }

        // Deferred minors (2026-11-09).
        var huge = new string('x', 3 * 1024 * 1024);
        var read = CurveReport.ReadLines(new StringReader(huge + "\n" + "{\"msg\":\"curve kept\"}\n"), 1024 * 1024).ToList();
        var atCap = CurveReport.ReadLines(new StringReader(new string('y', 1024 * 1024) + "\r\n" + "z\r\n"), 1024 * 1024).ToList();
        Check("Curve report: a Windows (CRLF) line exactly at the 1 MB cap is kept, its CR not counted",
              atCap.Count == 2 && atCap[0].Length == 1024 * 1024 && atCap[1] == "z", $"{atCap.Count} line(s), first {atCap.FirstOrDefault()?.Length} chars");
        var overCap = CurveReport.ReadLines(new StringReader(new string('y', 1024 * 1024 + 1) + "\n" + "z\n"), 1024 * 1024).ToList();
        Check("Curve report: a line over 1 MB is skipped while reading (one char over too), the next one still read",
              read.Count == 1 && read[0].StartsWith("{") && overCap is ["z"], $"{read.Count} line(s) kept; one over the cap: {overCap.Count} kept");

        var takeover = RunPlant(gamingOpts, _ => 300, 3, startC: 80, driverSpeed: 55, activity: Game);
        Check("Curve: takes over from wherever the driver had the fans, then ramps at 5 %/s",
              takeover.FanPercent.Select((f, i) => Math.Abs(f - (55 + 5 * (i + 1)))).Max() <= 1 && takeover.Statuses[^1].Why is FanWhy.LearnedCurve or FanWhy.Limit,
              $"driver at 55% -> {string.Join(", ", takeover.FanPercent)} %; \"{takeover.Statuses[^1].Text}\"");
        var curveDenied = new FakeFans { Refuse = CardWrite.Denied("needs administrator rights") };
        using (var fc = curveDenied.Make(gamingOpts, range: (30, 100)))
        {
            FanStatus last = fc.Status;
            for (int t = 0; t < 90; t++) { curveDenied.Now += TimeSpan.FromSeconds(1); last = fc.Tick(new FanTemps(55, 62, null, 62.5, 0.65, Activity: Game(0))); }
            Check("Curve: a permission error isn't retried, and the status asks for administrator rights",
                  curveDenied.Writes == 1 && last.NeedsAdmin, $"{curveDenied.Writes} write attempt(s) in 90 s; needs admin {last.NeedsAdmin}: \"{last.Text}\"");
        }
        var curveFlaky = new FakeFans { Refuse = CardWrite.Failed("GPU is lost") };
        using (var fc = curveFlaky.Make(gamingOpts, range: (30, 100)))
        {
            curveFlaky.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(55, 62, null, 62.5, 0.65, Activity: Game(0)));
            curveFlaky.Refuse = null;
            for (int t = 0; t < 4; t++) { curveFlaky.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(55, 62, null, 62.5, 0.65, Activity: Game(0))); }
            bool waiting = curveFlaky.Speed is null; // still waiting out the failed write's retry
            curveFlaky.Now += TimeSpan.FromSeconds(1); var hot = fc.Tick(new FanTemps(80, 106, null, 108, 0.9, Activity: Game(0)));
            Check("Curve: a hotspot failsafe right after a failed write still goes to full speed", waiting && curveFlaky.Speed == 100,
                  $"waiting before {waiting}; {curveFlaky.Speed?.ToString() ?? "driver"}%: {hot.Text}");
        }
        var coreFlaky = new FakeFans { Refuse = CardWrite.Failed("GPU is lost") };
        using (var fc = coreFlaky.Make(gamingOpts, range: (30, 100)))
        {
            coreFlaky.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(55, 62, null, 62.5, 0.65, Activity: Game(0)));
            coreFlaky.Refuse = null;
            for (int t = 0; t < 4; t++) { coreFlaky.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(55, 62, null, 62.5, 0.65, Activity: Game(0))); }
            coreFlaky.Now += TimeSpan.FromSeconds(1); var hot = fc.Tick(new FanTemps(90, 70, null, 70.5, 0.9, Activity: Game(0)));
            Check("Curve: a core failsafe (90 °C) right after a failed write still goes to full speed", coreFlaky.Speed == 100,
                  $"{coreFlaky.Speed?.ToString() ?? "driver"}%: {hot.Text}");
        }

        // Task 4: the curve minute and --curve-report, on scripted ticks and log lines shaped as Diag writes them.
        var cm = new CurveMinute();
        var sums = new List<CurveMinuteSummary>();
        double[] pts = [.. LearnedCurve.StartPercents];
        for (int t = 0; t < 130; t++)
        {
            var tick = t < 60 ? new CurveTick(ActivityKind.Gaming, 68, 64, 50, Held: t < 20, null, null, t, null)
                     : t < 90 ? new CurveTick(ActivityKind.Gaming, 68, 70, 50, false, "memory chips", 80, 0, "limit active")
                     : t < 120 ? new CurveTick(ActivityKind.Gaming, 68, 66, 50, false, null, null, 0, "unsteady power")
                     : new CurveTick(ActivityKind.Gaming, 68, 66, 50, false, null, null, t - 120, null);
            if (cm.Add(TimeSpan.FromSeconds(t), tick, t < 60 ? 50 : 80, pts) is { } sum) sums.Add(sum);
        }
        int Total(Func<CurveMinuteSummary, int> f) => sums.Sum(f);
        int Reason(string r) => sums.Sum(x => x.Blocked.GetValueOrDefault(r));
        Check("Curve minute: held ticks, limit ticks and each blocking reason are counted where they fell",
              sums.Count == 2 && Total(x => x.HeldTicks) == 20 && Total(x => x.LimitTicks) == 30 && Reason("limit active") == 30
              && Reason("unsteady power") == 30 && sums[1].Limit == "memory chips" && sums[0].FanChanges == 1 && sums[0].InputMaxC == 70,
              $"{sums.Count} minutes; held {Total(x => x.HeldTicks)}, limit {Total(x => x.LimitTicks)} ({sums.LastOrDefault()?.Limit}), " +
              $"limit active {Reason("limit active")}, unsteady {Reason("unsteady power")}, first minute's changes {sums.FirstOrDefault()?.FanChanges}");

        string Line(string msg, object data) =>
            $"{{\"t\":\"2026-11-09T20:00:00.000-05:00\",\"lvl\":\"Info\",\"cat\":\"Fan\",\"thr\":1,\"msg\":\"{msg}\",\"data\":" +
            System.Text.Json.JsonSerializer.Serialize(data, data.GetType()) + "}";
        var lines = sums.Select(x => Line("curve minute", x)).ToList();
        // The records FanMinuteLog writes, so a renamed field fails here; their names are the log's, lower case, as before.
        string learnedLine = Line(CurveLearned.Message, new CurveLearned("Gaming", -2.0, 64.0, 68.0, pts, pts));
        lines.Add(learnedLine);
        lines.Add("{ not json");
        lines.Add(Line(CurveKept.Message, new CurveKept("Gaming", 67.5, 68.0)));
        Check("Curve report: the curve learned / kept lines keep their field names",
              learnedLine.Contains("\"data\":{\"activity\":\"Gaming\",\"step\":-2,\"avgC\":64,\"targetC\":68,\"before\":[") && learnedLine.Contains("\"after\":["),
              learnedLine[learnedLine.IndexOf("\"data\"")..][..80]);
        lines.Add(Line("curve minute", sums[0] with { Activity = "Video", Ticks = 30 }));
        var report = CurveReport.Read(lines);
        var gr = report.SingleOrDefault(r => r.Activity == "Gaming");
        var vr = report.SingleOrDefault(r => r.Activity == "Video");
        Check("Curve report: a closed-early minute counts by its ticks (30 s is half a minute)", vr is { Minutes: 0.5 }, $"Video {vr?.Minutes} min");
        Check("Curve report: minutes, steps, kept, the top blocking reason and the latest curve from the log; a bad line is skipped",
              gr is { Minutes: 2, StepsDown: 1, StepsUp: 0, Kept: 1, LimitMinutes: 0.5 } && gr.TopBlocked[0].Ticks == 30 && gr.LatestCurve.SequenceEqual(pts),
              gr is null ? "no Gaming row" : $"{gr.Minutes} min, down {gr.StepsDown}, up {gr.StepsUp}, kept {gr.Kept}, limit min {gr.LimitMinutes}, top {gr.TopBlocked.FirstOrDefault()}");

        double[] start = [.. LearnedCurve.StartPercents];
        bool refuses = !new LearnedCurve(30, 100).Load([]) && !new LearnedCurve(30, 100).Load(start[..9])
                       && !new LearnedCurve(30, 100).Load([.. start[..5], double.NaN, .. start[6..]]);
        var loads = new LearnedCurve(30, 100);
        bool accepts = loads.Load(start) && loads.Percents.SequenceEqual(start);
        // Saved on a card (or range) that differs a little: kept, brought into this range, rather than lost at the next save.
        var floor35 = new LearnedCurve(35, 100);
        bool clamped = floor35.Load([30, 31, 37, 42, 48, 55, 63, 72, 86, 95]) && floor35.Percents[0] == 35 && floor35.Percents[1] == 35
                       && floor35.Percents[2] == 37 && floor35.Percents[^1] == 100;
        Check("Curve: a saved curve with the wrong count or a non-number is refused; one out of this card's range is brought into it",
              refuses && accepts && clamped, $"refused {refuses}, took the start {accepts}, clamped into 35-100 {clamped}: {Show(floor35.Percents)}");
    }

    private sealed class FakeFans
    {
        public int? Speed;            // null = driver's automatic curve
        public int DriverSpeed = 35;  // what the driver's own curve is running at
        public int Writes, Restores;
        public CardWrite? Refuse;
        public int? ForeignTarget;    // another program's speed, if one is fighting
        public TimeSpan Now;
        public FanController Make(FanOptions o, (int, int)? range = null, LearnedState? learned = null) => new(
            p => { Writes++; if (Refuse is { } refused) return refused; Speed = p; return CardWrite.Ok; },
            () => { Restores++; Speed = null; return null; },
            () => ForeignTarget ?? Speed ?? DriverSpeed, range ?? (0, 100), () => Now, learned) { Options = o };

        /// <summary>One second passes, then a tick.</summary>
        public FanStatus Tick(FanController fc, double? core, double? hotspot = null, double? memory = null)
        {
            Now += TimeSpan.FromSeconds(1);
            return fc.Tick(new FanTemps(core, hotspot, memory));
        }
    }

    /// <summary>A card for the knob tests: what was written to it (refused writes too), and what its driver refuses.</summary>
    private sealed class FakeCard(int index) : ICard
    {
        public int Index => index;
        public string Name => "Simulated card";
        public bool OneOfSeveral => false;
        public PowerLimits? PowerLimits { get; } = new(250, 400, 360);
        public int? RatedBoost { get; init; }
        public int? CoreOffset = 0, MemoryOffset = 0; // on the card (MHz)
        public int? Cap;                              // on the card (MHz), null for none
        public bool RefusePower, RefuseCap, RefuseOffset;
        public readonly List<string> Writes = [];
        public readonly Queue<ulong> Xids = new();
        public int Count(string what) => Writes.Count(w => w.StartsWith(what));
        public CardWrite SetPowerLimitPercent(int percent, out double watts)
        {
            watts = Math.Max(250, 360 * Math.Min(percent, 100) / 100.0);
            Writes.Add($"power {percent}");
            return RefusePower ? CardWrite.Failed("refused") : CardWrite.Ok;
        }
        public (int Offset, int Min, int Max)? ClockOffset(bool memory) => (memory ? MemoryOffset : CoreOffset) is int o ? (o, -1000, 1000) : null;
        public CardWrite SetClockOffset(bool memory, int mhz)
        {
            Writes.Add($"{(memory ? "memory" : "core")} {mhz}");
            if (RefuseOffset) return CardWrite.Failed("refused");
            if (memory) MemoryOffset = mhz; else CoreOffset = mhz;
            return CardWrite.Ok;
        }
        public (int Min, int Max)? CoreClockRange() => (180, 3090);
        public CardWrite SetCoreClockCap(int minMhz, int? maxMhz)
        {
            Writes.Add(maxMhz is int m ? $"cap {m}" : "cap off");
            if (RefuseCap) return CardWrite.Failed("refused");
            Cap = maxMhz;
            return CardWrite.Ok;
        }
        public ulong? NextXid() => Xids.Count > 0 ? Xids.Dequeue() : null;
    }

    /// <summary>The control claim, as the ReTweak in control holds it.</summary>
    private sealed class HeldClaim : IDisposable { public void Dispose() { } }

    /// <summary>The values ReTweak holds on the card, on a fake card: what an earlier run left, the cut's retries, a fanless card's upkeep.</summary>
    private static void KnobCheck()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"retweak-sim-knobs-{Environment.ProcessId}");
        Directory.CreateDirectory(folder);
        try
        {
            long ms = 0;
            string CapMarker(int index) => Path.Combine(folder, $"clock-cap-held-{index}.txt");
            var noCap = new AppSettings { CapAtRatedBoost = false };
            // Our cap's marker there: the +200 the undervolt left is ours. 0 on the card, or no reading: nothing to adopt.
            var ours = new FakeCard(1) { CoreOffset = 200 };
            var zero = new FakeCard(2) { CoreOffset = 0 };
            var unread = new FakeCard(3) { CoreOffset = null };
            var theirs = new FakeCard(4) { CoreOffset = 200 }; // another tool's offset: no cap marker of ours
            foreach (var card in new[] { ours, zero, unread }) File.WriteAllText(CapMarker(card.Index), "1");
            foreach (var card in new[] { ours, zero, unread, theirs })
                using (var control = new GpuControl(card, new HeldClaim(), null, folder, ticks: () => ms)) control.Apply(noCap);
            Check("Start: an offset left on the card counts as applied, so a 0 set meanwhile is written before the cap comes off",
                  ours.Writes.SequenceEqual(["core 0", "cap off"]) && zero.Writes.SequenceEqual(["cap off"]) && unread.Writes.SequenceEqual(["cap off"])
                  && theirs.Writes.Count == 0 && !File.Exists(CapMarker(ours.Index)),
                  $"ours +200: {string.Join(", ", ours.Writes)}; 0: {string.Join(", ", zero.Writes)}; no reading: {string.Join(", ", unread.Writes)}; " +
                  $"another tool's: {(theirs.Writes.Count == 0 ? "left alone" : string.Join(", ", theirs.Writes))}");

            // The cap going up never runs a positive offset above the undervolt's cap: turning the undervolt off wrote the
            // rated-boost cap before the 0, and a refused undervolt cap let +200 on under the boost cap (bug check, 2026-12-07).
            var under = new AppSettings { UndervoltEnabled = true, CoreClockCapMhz = 2400, CoreClockOffsetMhz = 150 };
            var boostOnly = new AppSettings();
            var turnOff = new FakeCard(9) { RatedBoost = 2760 };
            var refused = new FakeCard(10) { RatedBoost = 2760 };
            using (var control = new GpuControl(turnOff, new HeldClaim(), null, folder, ticks: () => ms))
            {
                control.Apply(under);
                turnOff.Writes.Clear();
                control.Apply(boostOnly);
            }
            using (var control = new GpuControl(refused, new HeldClaim(), null, folder, ticks: () => ms))
            {
                control.Apply(boostOnly);
                refused.RefuseCap = true;
                control.Apply(under with { CoreClockOffsetMhz = 200 });
            }
            int zeroAt = turnOff.Writes.IndexOf("core 0"), raisedAt = turnOff.Writes.IndexOf("cap 2760");
            Check("Clock cap: the offset comes down before the cap goes up; a refused undervolt cap keeps a positive offset off",
                  zeroAt >= 0 && raisedAt > zeroAt && !refused.Writes.Contains("core 200") && refused.CoreOffset <= 0,
                  $"undervolt off: {string.Join(", ", turnOff.Writes)}; cap refused: {string.Join(", ", refused.Writes)}");

            // The cut: written when it starts, again every 5 s while on after the driver refused it; not when done, or off.
            var cutCard = new FakeCard(5) { RefusePower = true };
            var power = new PowerLimitKnob(cutCard, Path.Combine(folder, "power-held-5.txt"), inControl: true, () => ms);
            bool startRefused = power.Cut(starts: true, active: true) is { IsOk: false } && power.CutFailed && !power.CutOnCard;
            ms += 1000;
            bool notYetDue = power.Cut(false, true) is null;
            ms += 4000;
            bool offWhenDue = power.Cut(false, active: false) is null;
            cutCard.RefusePower = false;
            bool retried = power.Cut(false, true) is { IsOk: true } && power.CutOnCard && power.CutWatts == 250;
            ms += 5000;
            bool doneStays = power.Cut(false, true) is null;
            // Not in control (no rights): nothing written, but the needed cut is said to have failed, not to be in place.
            var notOursCard = new FakeCard(6);
            var notOursKnob = new PowerLimitKnob(notOursCard, Path.Combine(folder, "power-held-6.txt"), inControl: false, () => ms);
            bool notOurs = notOursKnob.Cut(true, true) is { IsOk: false } && notOursKnob.CutFailed && !notOursKnob.CutOnCard
                           && notOursCard.Count("power 0") == 0 && notOursKnob.Cut(false, true) is null;
            // A cut that ended with the restore refused, then sleep: the card's still at the minimum, so 100 % is written after
            // the wake; forgotten as "unknown", 100 % read as already there and the card stayed cut (bug check, 2026-12-07).
            var nappedCard = new FakeCard(13);
            var napped = new PowerLimitKnob(nappedCard, Path.Combine(folder, "power-held-13.txt"), inControl: true, () => ms);
            napped.Cut(starts: true, active: true);
            nappedCard.RefusePower = true;
            napped.Hold(100, 100); // the restore, refused
            napped.AfterSleep(cut: false);
            nappedCard.RefusePower = false;
            ms += 10_000;
            bool restoredAfterSleep = napped.Hold(100, 100) && nappedCard.Writes.Last() == "power 100";
            Check("Power limit: a restore refused before sleep is still written after the wake",
                  restoredAfterSleep, string.Join(", ", nappedCard.Writes));

            // A refused power limit is retried every 5 s, not every tick; another value goes at once.
            var holdCard = new FakeCard(9) { RefusePower = true };
            var hold = new PowerLimitKnob(holdCard, Path.Combine(folder, "power-held-9.txt"), inControl: true, () => ms);
            hold.Hold(80, 100);
            ms += 1000;
            hold.Hold(80, 100);
            int writesInTheFirstSecond = holdCard.Count("power 80");
            ms += 4000;
            hold.Hold(80, 100);
            int afterFive = holdCard.Count("power 80");
            hold.Hold(70, 100);
            Check("Power limit: one the driver refuses is tried again every 5 s, not every tick; a new value at once",
                  writesInTheFirstSecond == 1 && afterFive == 2 && holdCard.Count("power 70") == 1,
                  $"{writesInTheFirstSecond} write(s) in the first second, {afterFive} by 5 s, new value written {holdCard.Count("power 70")}");
            // Waking during a cut: the cut is written again, and a refusal then is retried like any other.
            var sleptCard = new FakeCard(8);
            var slept = new PowerLimitKnob(sleptCard, Path.Combine(folder, "power-held-8.txt"), inControl: true, () => ms);
            slept.Cut(starts: true, active: true);
            sleptCard.RefusePower = true;
            slept.AfterSleep(cut: true);
            bool wakeRefusedSeen = slept.CutFailed;
            sleptCard.RefusePower = false;
            ms += 5000;
            bool wakeRetried = slept.Cut(false, true) is { IsOk: true } && slept.CutOnCard;
            Check("Power cut: one refused when the card wakes from sleep is retried",
                  wakeRefusedSeen && wakeRetried, $"refusal seen {wakeRefusedSeen}, retried at 5 s {wakeRetried}");
            Check("Power cut: written when it starts, and again every 5 s while on after the driver refused it",
                  startRefused && notYetDue && offWhenDue && retried && doneStays && notOurs && cutCard.Count("power 0") == 2,
                  $"start refused {startRefused}; not before 5 s {notYetDue}; off {offWhenDue}; retried at 5 s {retried}; done stays {doneStays}; " +
                  $"not in control {notOurs}; {cutCard.Count("power 0")} writes");

            // One rule for a positive core offset: only under the undervolt's cap. With the cap refused, a +200 an earlier run
            // left (our marker) is retried down to 0, not left uncapped because the setting asks for +200 (the retry's copy of
            // the rule skipped the cap).
            var uv = new AppSettings { UndervoltEnabled = true, CoreClockOffsetMhz = 200, CapAtRatedBoost = false };
            var left = new FakeCard(7) { CoreOffset = 200, RefuseCap = true, RefuseOffset = true };
            File.WriteAllText(CapMarker(left.Index), "1");
            using (var control = new GpuControl(left, new HeldClaim(), null, folder, ticks: () => ms, eventLog: _ => []))
            {
                control.Apply(uv);
                int afterStart = left.Count("core ");
                var snap = new GpuSnapshot(DateTime.Now, new GpuInfo(7, "Simulated card", 0, 0, 0, 0), 50, null, null, null, null, 100, 360, [], null, null, null);
                ms += 1000;
                control.Tick(snap);
                int afterRetry = left.Count("core ");
                left.RefuseOffset = false;
                ms += 300_000;
                control.Tick(snap);
                Check("Clocks: a positive core offset left without the undervolt's cap is retried down to 0",
                      afterStart == 1 && afterRetry == 2 && left.CoreOffset == 0 && left.Cap is null,
                      $"core writes: {afterStart} at start, {afterRetry} after the first retry; on the card now {left.CoreOffset:+0;-0;0} MHz, cap {left.Cap?.ToString() ?? "none"}");
            }

            // A card without fans still gets the card's upkeep: the cap retried, written again after sleep, driver errors read.
            DateTime wall = new(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc);
            int logReads = 0;
            var bare = new FakeCard(8) { RatedBoost = 2760, CoreOffset = -90, RefuseCap = true };
            string? notice = null;
            using (var control = new GpuControl(bare, new HeldClaim(), null, folder, () => wall, () => ms,
                       since => { logReads++; return [new(wall, "nvlddmkm", "Xid 79")]; }))
            {
                control.Notice += (title, _) => notice ??= title;
                control.Apply(new AppSettings { CapAtRatedBoost = true });
                var snap = new GpuSnapshot(DateTime.Now, new GpuInfo(8, "Simulated card", 0, 0, 0, 0), 50, null, null, null, null, 100, 360, [], null, null, null);
                if (OperatingSystem.IsLinux()) bare.Xids.Enqueue(79);
                bool fanless = control.Fan is null && control.Tick(snap) is null;
                for (int t = 0; t < 70; t++) { wall += TimeSpan.FromSeconds(1); ms += 1000; control.Tick(snap); }
                int capRetries = bare.Count("cap ");
                bare.RefuseCap = false;
                wall += TimeSpan.FromMinutes(2); // asleep: the wall clock runs on, the ticks don't
                ms += 1000;
                control.Tick(snap);
                bool reapplied = bare.Count("cap ") == capRetries + 1 && bare.Cap == 2760 && control.CoreClockCap == 2760;
                bool errorsRead = notice == "ReTweak: NVIDIA driver error" && (OperatingSystem.IsLinux() || logReads >= 2);
                Check("No fans: the cap is retried, written again after sleep, and driver errors are read (they stopped at the missing fans)",
                      fanless && capRetries == 2 && reapplied && errorsRead,
                      $"cap writes before sleep {capRetries} (1 at start + 1 retry), after sleep {(reapplied ? "written again" : "not written")}; " +
                      $"driver error notice {notice ?? "none"}, event log read {logReads}x");
            }

            // Waking from sleep, the driver refuses the cap for a few seconds (no clock range yet): it's back within 10 s of the
            // driver answering, not 5 minutes later (log, 2026-11-26 14:03-14:08).
            DateTime wakeWall = new(2026, 11, 26, 13, 59, 0, DateTimeKind.Utc);
            var woke = new FakeCard(10) { RatedBoost = 2760 };
            using (var control = new GpuControl(woke, new HeldClaim(), null, folder, () => wakeWall, () => ms, _ => []))
            {
                control.Apply(new AppSettings { CapAtRatedBoost = true });
                var snap = new GpuSnapshot(DateTime.Now, new GpuInfo(10, "Simulated card", 0, 0, 0, 0), 40, null, null, null, null, 30, 360, [], null, null, null);
                control.Tick(snap);
                woke.RefuseCap = true;
                wakeWall += TimeSpan.FromMinutes(4); // asleep
                int backAfter = -1;
                for (int t = 1; t <= 60 && backAfter < 0; t++)
                {
                    if (t == 6) woke.RefuseCap = false; // the driver answers again 5 s after the wake
                    wakeWall += TimeSpan.FromSeconds(1); ms += 1000; control.Tick(snap);
                    if (woke.Cap == 2760 && control.CoreClockCap == 2760) backAfter = t;
                }
                Check("Clocks: a cap refused just after waking from sleep is back within 10 s of the driver answering, not 5 minutes",
                      backAfter is > 0 and <= 16, $"cap back {(backAfter > 0 ? $"{backAfter} s after the wake" : "not within 60 s")}");
            }

            // A failing fan (fan 1 at 0 RPM while set to 40 %): the power goes to the driver's minimum and the core clock to
            // 1,500 MHz. The readings alone never shut down; a failsafe held 30 s during that cut shuts Windows down, once.
            var hotCard = new FakeCard(11);
            var engine = new AlertEngine();
            var cutFans = new FakeFans();
            int shutdowns = 0;
            DateTime fanWall = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
            using (var fc = cutFans.Make(new FanOptions { Mode = FanMode.Fixed, FixedPercent = 40 }, range: (30, 100)))
            using (var control = new GpuControl(hotCard, new HeldClaim(), fc, folder, () => fanWall, () => ms, _ => [], () => { shutdowns++; return true; })
                   { Connector = engine })
            {
                control.Apply(new AppSettings { CapAtRatedBoost = false });
                GpuSnapshot At(double coreC, uint fan1Rpm) => new(DateTime.Now, new GpuInfo(11, "Simulated card", 0, 0, 0, 0), (uint)coreC, null, null, 50, 10,
                                                                  200, 360, [40, 40], null, null, null, FanRpms: [fan1Rpm, 1000]);
                void Run(int seconds, double coreC, uint fan1Rpm = 0)
                {
                    for (int t = 0; t < seconds; t++)
                    {
                        (ms, fanWall, cutFans.Now) = (ms + 1000, fanWall.AddSeconds(1), cutFans.Now + TimeSpan.FromSeconds(1));
                        var snap = At(coreC, fan1Rpm);
                        engine.Gpu.Process(snap);
                        control.Tick(snap);
                    }
                }
                Run(40, 60); // the fan's dead, the card's fine
                bool cutDone = hotCard.Count("power 0") == 1 && hotCard.Cap == PowerCuts.FanCutCapMhz;
                int shutdownsWhileCool = shutdowns;
                Run(40, 95); // and now it overheats with the power cut
                Run(120, 60, fan1Rpm: 1000); // the fan reads normally again (and the card cools): all back after a minute
                bool undone = !control.EmergencyActive && hotCard.Count("power 100") >= 1 && hotCard.Cap is null;
                Check("Fan failing: power to the minimum and the clock capped at 1,500 MHz; a failsafe held 30 s during that cut shuts down, once; all back after",
                      cutDone && shutdownsWhileCool == 0 && shutdowns == 1 && undone,
                      $"cut {(cutDone ? "in place" : "missing")}; shutdowns while cool {shutdownsWhileCool}, after 40 s at a failsafe {shutdowns}; " +
                      $"fan normal again: power {(hotCard.Count("power 100") >= 1 ? "back" : "still cut")}, cap {hotCard.Cap?.ToString() ?? "off"}");
            }

            // Exiting during the fan cut gives the power limit back, and the clock too: the 1,500 MHz cap stayed until a reboot
            // (bug check, 2026-12-07).
            var exitCard = new FakeCard(12);
            var exitEngine = new AlertEngine();
            var exitFans = new FakeFans();
            DateTime exitWall = new(2026, 12, 3, 13, 0, 0, DateTimeKind.Utc);
            using (var fc = exitFans.Make(new FanOptions { Mode = FanMode.Fixed, FixedPercent = 40 }, range: (30, 100)))
            using (var control = new GpuControl(exitCard, new HeldClaim(), fc, folder, () => exitWall, () => ms, _ => [], () => true) { Connector = exitEngine })
            {
                control.Apply(new AppSettings { CapAtRatedBoost = false });
                for (int t = 0; t < 40; t++)
                {
                    (ms, exitWall, exitFans.Now) = (ms + 1000, exitWall.AddSeconds(1), exitFans.Now + TimeSpan.FromSeconds(1));
                    var snap = new GpuSnapshot(DateTime.Now, new GpuInfo(12, "Simulated card", 0, 0, 0, 0), 60, null, null, 50, 10,
                                               200, 360, [40, 40], null, null, null, FanRpms: [0, 1000]);
                    exitEngine.Gpu.Process(snap);
                    control.Tick(snap);
                }
            }
            Check("Fan failing: exiting during the cut takes the 1,500 MHz cap off with the power limit",
                  exitCard.Count("power 0") == 1 && exitCard.Cap is null,
                  $"cut {(exitCard.Count("power 0") == 1 ? "made" : "missing")}; cap after exit {exitCard.Cap?.ToString() ?? "off"}");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void Check(string name, bool pass, string detail)
    {
        if (!pass) _failures++;
        Console.WriteLine($"\n== {name}\n  {(pass ? "PASS" : "FAIL")}: {detail}");
    }

    /// <summary>A check this OS or machine can't set up: counted and said, never a pass (a missing junction or symlink
    /// made such checks pass untested).</summary>
    private static void Skip(string name, string why)
    {
        _skipped++;
        Console.WriteLine($"\n== {name}\n  SKIP: {why}");
    }

    private static void FanCheck()
    {
        // Pure curve logic: no ramping, smoothing or safety net. Balanced: 40/30 55/40 65/55 75/75 83/100, 3 °C hysteresis.
        var curve = new FanOptions { Mode = FanMode.Curve, RampUpPerSecond = 0, RampDownPerSecond = 0, SmoothingSeconds = 0, AutoAssist = false };

        var fake = new FakeFans();
        using (var fc = fake.Make(curve))
        {
            var up = Enumerable.Range(40, 41).Select(t => { fake.Tick(fc, t); return fake.Speed ?? -1; }).ToList();
            bool rising = up.Zip(up.Skip(1)).All(x => x.Second >= x.First);
            Check("Fan curve: core 40 -> 80 °C", rising && up[0] == 30 && up[25] == 55 && up[40] == 91,
                  $"speeds never drop, 30% at 40 °C ({up[0]}), 55% at 65 °C ({up[25]}), 91% at 80 °C ({up[40]})");

            fake.Tick(fc, 70);
            int at70 = fake.Speed ?? -1;
            int writes = fake.Writes;
            for (int i = 0; i < 20; i++) fake.Tick(fc, i % 2 == 0 ? 69 : 71); // ±1 °C wobble
            Check("Fan curve: core wobbles 69/71 °C after cooling from 80 °C", fake.Writes - writes <= 1,
                  $"{fake.Writes - writes} speed change(s) in 20 s with hysteresis (held {at70}%)");

            fake.Tick(fc, 60);
            Check("Fan curve: core cools to 60 °C", fake.Speed is >= 47 and <= 55,
                  $"stepped down to {fake.Speed}% (curve says 48% at 60 °C, 55% at 63 °C)");
        }
        Check("Fan control: dispose", fake.Speed is null && fake.Restores == 1, $"driver back in charge, {fake.Restores} restore(s)");

        fake = new FakeFans();
        using (var fc = fake.Make(curve with { Mode = FanMode.Fixed, FixedPercent = 35 }))
        {
            fake.Tick(fc, 60);
            int before = fake.Speed ?? -1;
            var st = fake.Tick(fc, 90);
            Check("Fixed 35% when core hits 90 °C (failsafe 88 °C)", before == 35 && fake.Speed == 100 && st.Severity == AlertSeverity.Warning,
                  $"{before}% -> {fake.Speed}% : {st.Text}");
        }

        fake = new FakeFans();
        using (var fc = fake.Make(curve))
        {
            fake.Tick(fc, 60);
            var st = fc.Status;
            for (int i = 0; i < FanController.MissedTempsBeforeRelease; i++) st = fake.Tick(fc, null);
            Check("Temperature reading lost for 3 s", fake.Speed is null && fake.Restores == 1, st.Text);
            fake.Tick(fc, 60);
            Check("Temperature reading back", fake.Speed == 48, $"curve resumed at {fake.Speed}%");
        }

        fake = new FakeFans { Refuse = CardWrite.Denied("needs administrator rights") };
        using (var fc = fake.Make(curve))
        {
            var st = fake.Tick(fc, 60);
            for (int i = 0; i < 5; i++) st = fake.Tick(fc, 60);
            Check("Not running as administrator", st.NeedsAdmin && fake.Writes == 1 && fake.Restores == 1 && fake.Speed is null,
                  $"{fake.Writes} write attempt(s), fans on automatic: {st.Text}");
        }

        fake = new FakeFans();
        using (var fc = fake.Make(curve with { Curve = [new(40, 0), new(80, 100)] }, range: (30, 100)))
        {
            fake.Tick(fc, 40);
            Check("Curve asks 0% but the driver's minimum is 30%", fake.Speed == 30, $"set {fake.Speed}%");
        }

        fake = new FakeFans();
        using (var fc = fake.Make(curve))
        {
            fake.Tick(fc, 60);
            fc.Options = curve with { Mode = FanMode.Driver };
            fake.Tick(fc, 60);
            fake.Tick(fc, 60);
            Check("Switch Curve -> Auto", fake.Speed is null && fake.Restores == 1 && fake.Writes == 1,
                  $"{fake.Restores} restore(s), no further writes ({fake.Writes} total)");
        }

        fake = new FakeFans();
        using (var fc = fake.Make(curve))
        {
            fake.Tick(fc, 60);
            fake.ForeignTarget = 80; // e.g. GPU Tweak III's fan service still running
            var st = fc.Status;
            for (int i = 0; i < 4; i++) st = fake.Tick(fc, 60);
            Check("Another program keeps setting 80%", st.Severity == AlertSeverity.Warning && fake.Speed == 48, st.Text);
        }

        var bad = new FanOptions { Curve = [new(60, 50), new(50, 60)] }.Validate();
        Check("Curve with falling temperatures is rejected", bad is not null, bad ?? "accepted");

        // ---- Ramping ----
        var ramped = curve with { Mode = FanMode.Fixed, FixedPercent = 80, RampUpPerSecond = 10, RampDownPerSecond = 3 };
        fake = new FakeFans { DriverSpeed = 30 };
        using (var fc = fake.Make(ramped))
        {
            var seq = Enumerable.Range(0, 6).Select(_ => { fake.Tick(fc, 60); return fake.Speed ?? -1; }).ToList();
            Check("Ramp up 10 %/s: driver 30% -> fixed 80%", seq.SequenceEqual([40, 50, 60, 70, 80, 80]),
                  "speeds " + string.Join(", ", seq) + " (starts from the driver's speed)");
            fc.Options = ramped with { FixedPercent = 50 };
            var down = Enumerable.Range(0, 5).Select(_ => { fake.Tick(fc, 60); return fake.Speed ?? -1; }).ToList();
            Check("Ramp down 3 %/s: 80% -> 50%", down.SequenceEqual([77, 74, 71, 68, 65]), "speeds " + string.Join(", ", down));
            fake.Tick(fc, 90);
            Check("Failsafe skips the ramp", fake.Speed == 100, $"core 90 °C -> {fake.Speed}% in one tick");
        }

        // ---- Smoothing ----
        fake = new FakeFans();
        using (var fc = fake.Make(curve with { SmoothingSeconds = 2 }))
        {
            for (int i = 0; i < 5; i++) fake.Tick(fc, 60);
            int steady = fake.Speed ?? -1;
            fake.Tick(fc, 75); // a one-second spike
            int spike = fake.Speed ?? -1;
            Check("2 s smoothing: one-second spike 60 -> 75 °C", steady == 48 && spike <= 56,
                  $"{steady}% -> {spike}% (unsmoothed: 75%)");
        }

        // ---- Source ----
        fake = new FakeFans();
        using (var fc = fake.Make(curve with { Source = FanSource.Hotspot }))
        {
            var st = fake.Tick(fc, 50, hotspot: 65);
            bool fromHotspot = fake.Speed == 55;
            var st2 = fake.Tick(fc, 50, hotspot: null);
            Check("Curve follows hotspot; core when it's missing", fromHotspot && fake.Speed is >= 37 and <= 55 && st2.Input == FanInput.Core,
                  $"hotspot 65 °C -> 55% ({st.Text}); no hotspot -> {st2.Text}");
        }
        fake = new FakeFans();
        using (var fc = fake.Make(curve with { Source = FanSource.Hottest }))
        {
            fake.Tick(fc, 50, hotspot: 60, memory: 70);
            Check("Curve follows the hottest of core/hotspot/memory", fake.Speed == 65, $"memory 70 °C -> {fake.Speed}%");
        }
        fake = new FakeFans();
        using (var fc = fake.Make(curve))
        {
            var st = fake.Tick(fc, 70, hotspot: 106);
            Check("Hotspot failsafe (105 °C) with the curve on core", fake.Speed == 100, st.Text);
        }

        // ---- Zero RPM ----
        fake = new FakeFans();
        using (var fc = fake.Make(curve with { ZeroRpm = true, ZeroRpmBelowC = 50 }))
        {
            var log = new List<string>();
            foreach (double t in new[] { 45.0, 51, 54, 51, 48 })
            {
                fake.Tick(fc, t);
                log.Add($"{t} °C: {(fake.Speed is int sp ? $"{sp}%" : "driver")}");
            }
            bool pass = log[0].EndsWith("driver") && log[1].EndsWith("driver") && !log[2].EndsWith("driver")
                     && !log[3].EndsWith("driver") && log[4].EndsWith("driver");
            Check("Zero RPM below 50 °C (takes over at 53 °C, hysteresis 3)", pass, string.Join("; ", log));
        }

        // ---- Auto safety net ----
        var auto = curve with { Mode = FanMode.Driver, AutoAssist = true };
        fake = new FakeFans { DriverSpeed = 40 };
        using (var fc = fake.Make(auto))
        {
            fake.Tick(fc, 70, hotspot: 90);
            bool idle = fake.Speed is null && fake.Writes == 0;
            var st = fake.Tick(fc, 70, hotspot: 96);
            int start = fake.Speed ?? -1;
            for (int i = 0; i < 10; i++) fake.Tick(fc, 70, hotspot: 96);
            int crept = fake.Speed ?? -1;
            for (int i = 0; i < 5; i++) fake.Tick(fc, 70, hotspot: 92); // in the release band: hold
            bool held = fake.Speed == crept;
            for (int i = 0; i < 30; i++) fake.Tick(fc, 72, hotspot: 85); // first cool reading starts the 30 s hold
            bool stillHeld = fake.Speed is not null;
            fake.Tick(fc, 72, hotspot: 85);
            Check("Auto safety net: hotspot 96 °C (driver at 40%)",
                  idle && start == 60 && crept == 80 && held && stillHeld && fake.Speed is null && st.Assisting,
                  $"90 °C: driver; 96 °C: {start}% then {crept}% after 10 s; held at 92 °C; back to the driver after 30 s cool ({st.Text})");
        }
        fake = new FakeFans { DriverSpeed = 40 };
        using (var fc = fake.Make(auto))
        {
            var st = fake.Tick(fc, 60, hotspot: 92);
            Check("Auto safety net: hotspot 32 °C above core", st.Assisting && fake.Speed == 60 && st.Why == FanWhy.SafetyNet && st.Sensor == FanSensor.CoolerContact, st.Text);
        }
        // A healthy RTX 5080 reached a 25.9 °C gap for a second at 300+ W (logs, 2026-10-21): not a contact problem.
        var healthy = new FakeFans { DriverSpeed = 40 };
        using (var fc = healthy.Make(auto))
        {
            var st = healthy.Tick(fc, 60, hotspot: 86);
            Check("Auto safety net: a healthy card's 26 °C gap doesn't trigger it", !st.Assisting && healthy.Speed is null, st.Text);
        }
        fake = new FakeFans { DriverSpeed = 40 };
        using (var fc = fake.Make(auto with { RampUpPerSecond = 10 }))
        {
            var st = fake.Tick(fc, 70, memory: 101);
            Check("Auto: memory failsafe (100 °C) jumps to full speed", fake.Speed == 100, st.Text);
        }
        fake = new FakeFans { Refuse = CardWrite.Denied("needs administrator rights") };
        using (var fc = fake.Make(auto))
        {
            var st = fake.Tick(fc, 70, hotspot: 97);
            Check("Auto safety net without admin rights", st.NeedsAdmin && st.Severity == AlertSeverity.None && fake.Speed is null, st.Text);
        }

        var presets = FanOptions.Presets.Select(p => (p.Key, Problem: new FanOptions { Curve = p.Value }.Validate())).ToList();
        Check("Presets are valid curves", presets.All(p => p.Problem is null), string.Join(", ", presets.Select(p => $"{p.Key} {p.Problem ?? "ok"}")));
        var lowered = new FanOptions { FailsafeTempC = 75, FailsafeHotspotC = 85, FailsafeMemoryC = 80 }.Validate();
        Check("Lowered failsafes (core 75, hotspot 85, memory 80 °C) can be saved", lowered is null, lowered ?? "accepted");

        // ---- Hotspot window: average to show, peak for safety ----
        fake = new FakeFans();
        using (var fc = fake.Make(curve with { Source = FanSource.Hotspot }))
        {
            fc.Tick(new FanTemps(60, HotspotC: 70, HotspotMaxC: 78));
            int fromAverage = fake.Speed ?? -1;
            var st = fc.Tick(new FanTemps(60, HotspotC: 70, HotspotMaxC: 106));
            Check("Hotspot failsafe uses the 1 s peak, the curve the average", fromAverage == 65 && fake.Speed == 100 && st.Text.Contains("106"),
                  $"average 70 °C, peak 78 °C -> curve {fromAverage}%; peak 106 °C -> {st.Text}");
        }
        fake = new FakeFans { DriverSpeed = 40 };
        using (var fc = fake.Make(curve with { Mode = FanMode.Driver, AutoAssist = true }))
        {
            var st = fc.Tick(new FanTemps(75, HotspotC: 88, HotspotMaxC: 96));
            Check("Auto safety net steps in on a 96 °C peak (average 88 °C)", st.Assisting && fake.Speed == 60, st.Text);
        }

        fake = new FakeFans { DriverSpeed = 40 };
        using (var fc = fake.Make(curve with { Mode = FanMode.Driver, AutoAssist = true }))
        {
            fake.Tick(fc, 70, hotspot: 96);
            for (int i = 0; i < FanController.MissedTempsBeforeRelease; i++) fake.Tick(fc, null);
            bool released = fake.Speed is null;
            var st = fake.Tick(fc, 60, hotspot: 65);
            Check("Readings drop out during an assist, then return cool", released && fake.Speed is null && !st.Assisting,
                  $"released on dropout: {released}; after: {st.Text}");
        }
        fake = new FakeFans();
        using (var fc = fake.Make(curve))
        {
            var st = fc.Tick(new FanTemps(null, HotspotC: 108, HotspotMaxC: 108));
            Check("No core reading but hotspot 108 °C", fake.Speed == 100, st.Text);
        }

        var window = new HotspotWindow(TimeSpan.FromSeconds(1));
        for (int i = 0; i < 10; i++) // 10 Hz, jumpy like the real register
        {
            double hot = i % 2 == 0 ? 40.0 : 46.0; // channel #5 = the max of sensors #1-#4
            window.Add(TimeSpan.FromMilliseconds(100 * i), [35.0, 34.0, 33.0, hot, hot, null]);
        }
        var sum = window.Summarize(TimeSpan.FromMilliseconds(950))!;
        bool windowOk = Math.Abs(sum.AverageC - 43) < 0.01 && sum.MaxC == 46 && sum.Samples == 10 && sum.Channels[0] == 35 && sum.Channels[5] is null;
        var stale = window.Summarize(TimeSpan.FromSeconds(5));
        double? fallback = NvidiaHotspot.Hotspot([35.0, 38.5, 36.0, 37.0, null, 34.0]);
        double? fromCh5 = NvidiaHotspot.Hotspot([35.9, 34.0, 35.0, 37.4, 37.4, 35.3]);
        Check("Hotspot is channel #5; hottest of #1-#4 if #5 is invalid", fromCh5 == 37.4 && fallback == 38.5,
              $"logged read -> {fromCh5} °C (HWMonitor's #1 would say 35.9); #5 invalid -> {fallback} °C from sensor #2");
        Check("Hotspot window: 1 s average and peak, empties when reads stop", windowOk && stale is null,
              $"40/46 °C alternating -> average {sum.AverageC:F1}, peak {sum.MaxC:F1}, {sum.Samples} samples; 4 s later: {(stale is null ? "empty" : "not empty")}");
    }

    /// <summary>
    /// A rough GPU thermal model for closed-loop tests: board power heats the die, airflow from
    /// the fans cools it. Calibrated so 300 W needs ~40% fan for an 80 °C hotspot and 30% fans let
    /// it reach ~90 °C, close to an RTX 5080 Astral. Readings get the hotspot's ±1.5 °C jitter.
    /// </summary>
    private sealed record PlantRun(List<double> HotspotC, List<int> FanPercent, List<FanStatus> Statuses, IReadOnlyList<double> Airflow,
                                   ThermalModel? Thermal = null, Dictionary<ActivityKind, double[]>? Curves = null);

    /// <param name="activity">Load/foreground readings for activity detection each second (null: none).</param>
    /// <param name="memoryChips">Memory-chip temperature given (second, hotspot, fan %), or null.</param>
    /// <param name="cooling">Scales the fans' cooling: below 1 is a card/case needing more airflow than expected.</param>
    /// <param name="airflow">A learned airflow table to start from (from an earlier run).</param>
    private static PlantRun RunPlant(FanOptions o, Func<int, double> watts, int seconds, double startC = 50, int driverSpeed = 30,
                                     bool hasHotspot = true, bool refuse = false, Func<int, ActivitySample>? activity = null,
                                     Func<int, double, int, double?>? memoryChips = null, double cooling = 1,
                                     IReadOnlyList<double>? airflow = null, double peakSpread = 1,
                                     double spreadPerWatt = 0, Func<int, FanMode>? mode = null, bool reportStopped = true,
                                     ThermalModelState? model = null, bool residual = true, double convection = 1, double fanCurve = 1,
                                     Func<int, SmartStyle>? style = null)
    {
        const double ambient = 30, heatCapacity = 150, powerLimit = 400;
        var fake = new FakeFans { DriverSpeed = driverSpeed, Refuse = refuse ? CardWrite.Denied("needs administrator rights") : null };
        var rng = new Random(42);
        var run = new PlantRun([], [], [], []);
        double hot = startC;
        using var fc = fake.Make(o, range: (30, 100));
        fc.Airflow.Load(airflow);
        fc.Thermal.Load(model);
        fc.LearnResidual = residual;
        for (int t = 0; t < seconds; t++)
        {
            double w = watts(t);
            if (mode?.Invoke(t) is FanMode m && fc.Options.Mode != m) fc.Options = o with { Mode = m };
            if (style?.Invoke(t) is SmartStyle st && fc.Options.SmartStyle != st) fc.Options = fc.Options with { SmartStyle = st };
            int fan = fake.Speed ?? driverSpeed;
            // W per °C above ambient. fanCurve bends the fans' cooling around 40 %, the speed the plant is calibrated at.
            double conductance = 2 + 10 * cooling * Math.Pow(fan / 100.0, fanCurve) * Math.Pow(0.4, 1 - fanCurve);
            // convection > 1: the air takes heat away faster the hotter the card (a linear model can't fit that everywhere).
            double above = Math.Max(hot - ambient, 0);
            hot += (w - conductance * Math.Pow(above, convection) * Math.Pow(40, 1 - convection)) / heatCapacity;
            // spreadPerWatt: the hotspot sits above the die by an amount that follows power at once (an RTX 5080
            // measured ~25 °C at 320 W), so a load dip drops the reading within a second, unlike the slow die.
            double noisy = hot + spreadPerWatt * w + (rng.NextDouble() - 0.5) * 3;
            fake.Now += TimeSpan.FromSeconds(1);
            double peak = noisy + rng.NextDouble() * peakSpread; // the 1 s peak runs above the average by 0..spread °C
            run.Statuses.Add(fc.Tick(new FanTemps(hot - 7, hasHotspot ? noisy : null, null, hasHotspot ? peak : null, w / powerLimit,
                                                  MemoryChipMaxC: memoryChips?.Invoke(t, hot, fan), Activity: activity?.Invoke(t),
                                                  FansStopped: reportStopped && fan == 0)));
            run.HotspotC.Add(hot);
            run.FanPercent.Add(fake.Speed ?? driverSpeed);
        }
        return run with { Airflow = fc.Airflow.Corrections.ToArray(), Thermal = fc.Thermal,
                          Curves = Enum.GetValues<ActivityKind>().ToDictionary(a => a, a => fc.CurveFor(a).Percents.ToArray()) };
    }

    /// <summary>The diagnostic log: rotation by total size, and the per-minute fan summary.</summary>
    private static void LogCheck()
    {
        // Eleven full 10 MB files, then three 1 MB ones from restarts (newest), 113 MB in all. The old rule kept 10 files
        // and deleted 4 full ones; by size, the newest 100 MB stay and only the 2 oldest go.
        const long mb = 1024 * 1024;
        var files = Enumerable.Range(1, 14).Select(i => ($"diag-20261024-{i:00}0000-000-1.jsonl", i <= 11 ? 10 * mb : 1 * mb)).ToList();
        var deleted = Diag.FilesToDelete(files).OrderBy(f => f, StringComparer.Ordinal).ToList();
        Check("Logs: the newest 100 MB are kept, small restart files don't push out history",
              deleted.SequenceEqual(["diag-20261024-010000-000-1.jsonl", "diag-20261024-020000-000-1.jsonl"]),
              $"deleted {string.Join(", ", deleted)}");


        // A minute of ticks: a 3 s surge to 100 % in the middle, one tick with the driver in charge.
        var gpu = new GpuInfo(0, "test", 1, 0x2C02, 0x1043, 0x89DE);
        var minute = new FanMinute();
        FanMinuteSummary? summary = null;
        for (int t = 0; t <= 60 && summary is null; t++)
        {
            int? fan = t == 20 ? null : t is >= 30 and < 33 ? 100 : 34;
            var snap = new GpuSnapshot(DateTime.Now, gpu, null, null, null, null, null, 80 + t % 2, 400, [34, 34], null, null, null,
                                       CoreTempPreciseC: 40 + (t is >= 30 and < 33 ? 2 : 0), HotspotC: 44);
            var st = new FanStatus(FanMode.Smart, fan, "", Activity: ActivityKind.Desktop);
            summary = minute.Add(TimeSpan.FromSeconds(t), snap, st, failsafe: false, targetC: 42);
        }
        Check("Logs: the minute summary keeps a short surge, the driver's ticks and how much the fans moved",
              summary is { Ticks: 61, FanMax: 100, FanMin: 34, FanChanges: 2, FanTravel: 132, DriverTicks: 1, CoreMaxC: 42, AverageMaxC: 43, TargetC: 42, Activity: "Desktop" }
              && summary.FanAvg is > 34 and < 40,
              summary is null ? "no summary after 60 s" : $"{summary}");

        // Clock limits as a share of the minute, each fan's RPM, and PCIe retries: 3 within the minute, 1 more right at
        // the start of the next (a rise across the boundary still counts).
        // Energy at a steady 300 W, and programs: a game at 60 %, a browser at 10 % for the first half, a tray app under 1 %.
        var diag = new FanMinute { ProgramName = pid => pid switch { 100 => "game", 200 => "browser", _ => "tray" } };
        FanMinuteSummary? first = null, second = null;
        for (int t = 0; t <= 121 && second is null; t++)
        {
            var programs = new Dictionary<int, uint> { [100] = 60, [300] = 0 };
            if (t < 30) programs[200] = 10;
            var snap = new GpuSnapshot(DateTime.Now, gpu, null, null, null, null, null, 300, 360, [50, 50], null, null, null,
                                       ClockLimitReasons: t < 30 ? 0x4UL | 0x400 : 0x400UL, FanRpms: [1500, (uint)(t % 2 == 0 ? 1180 : 1220)],
                                       PcieReplays: t < 40 ? 5u : t <= 60 ? 8u : 9u, EnergyMillijoules: (ulong)t * 300_000, ProgramLoads: programs,
                                       SlotAmps: t is >= 10 and < 13 ? 5.0 : 0.8);
            var done = diag.Add(TimeSpan.FromSeconds(t), snap, new FanStatus(FanMode.Smart, 50, ""), failsafe: false, targetC: 65);
            if (done is not null) { if (first is null) first = done; else second = done; }
        }
        string Pct(FanMinuteSummary? m) => m?.ClockLimitsPct is { } p ? string.Join(", ", p.Select(kv => $"{kv.Key} {kv.Value}%")) : "none";
        Check("Logs: the minute summary has clock limits as a share, each fan's RPM and PCIe retries (across minutes too)",
              first?.ClockLimitsPct is { } pct && pct["power limit"] == 49 && pct["voltage reliability limit"] == 100
              && first.FanRpmAvg is [1500, 1200] && first is { PcieReplays: 8, PcieReplaysAdded: 3 } && second is { PcieReplays: 9, PcieReplaysAdded: 1 },
              $"{Pct(first)}; RPM {string.Join("/", first?.FanRpmAvg ?? [])}; PCIe {first?.PcieReplays} (+{first?.PcieReplaysAdded}), then {second?.PcieReplays} (+{second?.PcieReplaysAdded})");
        // 60 s at 300 W = 5 Wh; the browser's 10 % for 30 of 61 ticks averages 4.9 %; the tray app's 0 % is left out.
        string Programs(FanMinuteSummary? m) => string.Join(", ", m?.TopPrograms?.Select(p => $"{p.Name} {p.SmAvg}%") ?? []);
        Check("Logs: the minute summary has the energy used and the programs using the GPU most",
              first is { EnergyWh: 5 } && first.TopPrograms is [{ Name: "game", SmAvg: 60 }, { Name: "browser", SmAvg: 4.9 }],
              $"{first?.EnergyWh} Wh; {Programs(first)}");
        // The slot at 0.8 A with a 3-second 5 A surge: (58 x 0.8 + 3 x 5) / 61 ticks.
        Check("Logs: the minute summary has the PCIe slot's average and peak current",
              first is { SlotAvgA: 1.01, SlotMaxA: 5 }, $"slot {first?.SlotAvgA} A average, {first?.SlotMaxA} A peak");

        // Connector health per minute: a 3-second 8.4 A peak on pin 3 (x1.40 the average, a real imbalance under load) and one
        // 11.80 V frame on pin 5; at idle, x4.5 on a 2 A total that mustn't count (the alerts ignore it too). Frames are 0.6 s apart.
        var connMinute = new ConnectorMinute();
        ConnectorMinuteSummary? conn = null;
        for (double t = 0; t <= 61 && conn is null; t = Math.Round(t + FrameSec, 3))
        {
            bool idle = t >= 50;
            var r = idle ? Pins(v: _ => 12.05, a: p => p == 1 ? 1.5 : 0.1)
                         : Pins(v: p => p == 5 && t is >= 19.9 and < 20.5 ? 11.80 : 11.95, a: p => p == 3 && t is >= 10 and < 13 ? 8.4 : 5.5);
            conn = connMinute.Add(new ConnectorFrame(new DateTime(2026, 1, 1).AddSeconds(t), TimeSpan.FromSeconds(t), r, r), minLoadAmps: 10);
        }
        Check("Logs: the connector minute keeps the worst pin current and voltage, and only loaded imbalance",
              conn is { MaxPinAmps: 8.4, MaxAmpsPin: 3, MinPinVolts: 11.8, MinVoltsPin: 5 } && conn.MaxImbalance is > 1.39 and < 1.42 && conn.MaxSpreadMv == 150,
              conn is null ? "no summary after 61 s" : $"{conn}");

        // A real nvlddmkm event's shape (System log, 2026-10-27 19:32:59): text parts kept, the binary dump left out.
        const string eventXml = "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='nvlddmkm'/>" +
            "<EventID Qualifiers='49322'>153</EventID><Level>2</Level><TimeCreated SystemTime='2026-10-27T23:32:59.1234567Z'/></System>" +
            @"<EventData><Data>\Device\Video3</Data><Data>Error occurred on GPUID: 100</Data><Data>0 0 0 0 2 0 48 0 0 0 0 0 153</Data></EventData></Event>";
        // Notifications: an Xid every second for 15 minutes with a core offset set is 2 notifications (at 0 and 10 min),
        // not 900; none without offsets, none for errors from before this start.
        int notices = 0;
        TimeSpan? last = null;
        for (int sec = 0; sec < 900; sec++)
            if (DriverErrorWatch.NotifyDriverError(false, -90, 0, TimeSpan.FromSeconds(sec), last)) { notices++; last = TimeSpan.FromSeconds(sec); }
        bool noOffsets = DriverErrorWatch.NotifyDriverError(false, 0, 0, TimeSpan.Zero, null), fromBefore = DriverErrorWatch.NotifyDriverError(true, -90, 0, TimeSpan.Zero, null);
        Check("Driver errors: one notification per 10 minutes in a flood, none without offsets or from before the start",
              notices == 2 && !noOffsets && !fromBefore, $"{notices} in 15 min of Xids; without offsets {noOffsets}; from before {fromBefore}");

        var parsed = ReTweak.Core.Interop.WindowsEventLog.Parse(eventXml);
        Check("Driver errors: an nvlddmkm event reads as its source, time and text",
              parsed is { Source: "nvlddmkm 153", Detail: @"\Device\Video3 · Error occurred on GPUID: 100" }
              && parsed.Time == new DateTime(2026, 10, 27, 23, 32, 59, DateTimeKind.Utc).AddTicks(1234567),
              parsed is null ? "not parsed" : $"{parsed.Source} at {parsed.Time:o}: {parsed.Detail}");
    }

    /// <summary>--set: one setting by path, checked like the Settings dialog; nothing else changes.</summary>
    private static void SettingsSetCheck()
    {
        var s = new AppSettings().With("powerlimitpercent", "85").With("Fans.Mode", "smart").With("fans.failsafetempc", "80");
        Check("--set changes settings by path, names and enums ignoring case",
              s.PowerLimitPercent == 85 && s.Fans.Mode == FanMode.Smart && s.Fans.FailsafeTempC == 80 && s.Toasts,
              $"{s.PowerLimitPercent} %, {s.Fans.Mode}, failsafe {s.Fans.FailsafeTempC}");

        string Refused(string path, string value)
        {
            try { new AppSettings().With(path, value); return "accepted"; }
            catch (ArgumentException ex) { return ex.Message; }
        }
        var refusals = new[] { Refused("PowerLimit", "85"), Refused("PowerLimitPercent", "300"), Refused("PowerLimitPercent", "lots"),
                               Refused("Fans.Mode", "Turbo"), Refused("Fans.Mode", "99"), Refused("Fans.FailsafeTempC", "1000"),
                               Refused("Toasts.Value", "1"), Refused("Fans.Games", "[\"\"]"),
                               OperatingSystem.IsWindows() ? Refused("Fans.GameFolders", "[\"Games\"]") : "n/a: full paths are checked on Windows" };
        // The default settings (game folder C:\Games) must load on Linux too, or every fan setting would reset there.
        Check("Settings: the default game folder passes the checks on this OS", new FanOptions().Validate() is null, new FanOptions().Validate() ?? "valid");
        // A missing ~/.local/share once made it the relative "ReTweak", under whatever folder ReTweak started in.
        Check("Settings: the settings folder is a full path", Path.IsPathFullyQualified(AppSettings.Folder), AppSettings.Folder);
        // PawnIO is a kernel driver: off unless turned on (asked for 2026-12-13), including for a settings file from before the switch.
        var pawnOld = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"CloseToTray\": true}")!;
        var pawnOn = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"UsePawnIo\": true}")!;
        Check("Settings: PawnIO is off by default and in an older settings file, and stays on once turned on",
              !new AppSettings().UsePawnIo && !pawnOld.UsePawnIo && pawnOn.UsePawnIo, $"default {new AppSettings().UsePawnIo}, older file {pawnOld.UsePawnIo}, turned on {pawnOn.UsePawnIo}");
        Check("--set refuses unknown names, bad values and settings the checks would reset", !refusals.Contains("accepted"),
              string.Join(" | ", refusals));

        // Never above the card's default (the user's rule): 101 % refused, in Settings and per activity.
        bool over100Refused = new AppSettings { PowerLimitPercent = 101 }.Problem()?.StartsWith("Power limit must be 50-100 %") == true
                              && new FanOptions { Activities = new Dictionary<ActivityKind, ActivityProfile>(FanOptions.DefaultActivities)
                                  { [ActivityKind.Gaming] = new(65, SmartPriority.Balanced, 5, PowerLimitPercent: 110) } }.Validate()?.Contains("power limit must be 50-100") == true
                              && new AppSettings { PowerLimitPercent = 100 }.Problem() is null;
        Check("Power limit: never above 100 % of the card's default", over100Refused, $"101 % and 110 % per activity refused, 100 % accepted: {over100Refused}");

        // One check for the dialog and --set: fine as is, and the dialog's words for each kind of problem.
        string? ok = new AppSettings().Problem(), power = new AppSettings { PowerLimitPercent = 300 }.Problem(),
                offset = new AppSettings { CoreClockOffsetMhz = 5000 }.Problem(), fan = new AppSettings { Fans = new FanOptions { FailsafeTempC = 1000 } }.Problem();
        Check("Settings: one Problem() check, with the dialog's words",
              ok is null && power?.StartsWith("Power limit must be 50-100 %") == true && offset?.StartsWith("Core clock offset") == true && fan is not null,
              $"defaults: {ok ?? "fine"} | {power} | {offset} | {fan}");

        // The diagnostics bundle (now Core, for the CLI and the Linux service): a zip with the environment summary, and the
        // security check on Windows. In the user's profile: elevated (CI is), ReTweak refuses folders outside it.
        string bundleDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"retweak-bundle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(bundleDir);
        string[] entries;
        try
        {
            using var bundle = System.IO.Compression.ZipFile.OpenRead(DiagnosticsBundle.Save(bundleDir, null, new AppSettings()));
            entries = bundle.Entries.Select(e => e.FullName).ToArray();
        }
        finally { Directory.Delete(bundleDir, recursive: true); }
        Check("Diagnostics bundle: saved from Core with the environment summary (and the security check on Windows)",
              entries.Contains("environment.json") && entries.Contains("security-check.txt") == OperatingSystem.IsWindows(),
              string.Join(", ", entries.Where(e => !e.StartsWith("diagnostics/"))));

        // Run from the CLI, the security check judged ReTweak.Cli.exe against the logon task's ReTweak.exe: "runs a
        // different program" on every installed PC (sweep, 2026-12-03). The app beside it is the one checked.
        string appDir = Path.Combine(Path.GetTempPath(), $"retweak-app-{Guid.NewGuid():N}");
        Directory.CreateDirectory(appDir);
        string cli = Path.Combine(appDir, "ReTweak.Cli.exe"), app = Path.Combine(appDir, OperatingSystem.IsWindows() ? "ReTweak.exe" : "ReTweak");
        string? alone, beside;
        try
        {
            File.WriteAllText(cli, "");
            alone = SecurityCheck.AppExe(cli);
            File.WriteAllText(app, "");
            beside = SecurityCheck.AppExe(cli);
        }
        finally { Directory.Delete(appDir, recursive: true); }
        Check("Security check: from the CLI it checks the ReTweak app beside it, else itself", alone == cli && beside == app, $"{alone} / {beside}");

        // The Linux service link: the status the window reads is dropped once stale, and the settings file root follows
        // must be a plain absolute path (a symlink could lead root to some other file). In the profile, like the bundle.
        string linkDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"retweak-link-{Guid.NewGuid():N}");
        Directory.CreateDirectory(linkDir);
        string symlinkCase;
        bool linkOk;
        try
        {
            string status = Path.Combine(linkDir, "status.json"), owner = Path.Combine(linkDir, "service-owner");
            var now = DateTime.UtcNow;
            var pin = new Alert("pin3", AlertSeverity.Critical, "Pin 3 over current", "10.2 A", now, AlertSource.Connector, CutsPower: true);
            ServiceLink.WriteStatus(new(now, "test", FanMode.Smart, "Auto holds 65 °C", AlertSeverity.None, 100, false, null, [pin]), status);
            var read = ServiceLink.ReadStatus(now.AddSeconds(2), status);
            var fanAlert = new Alert("fan:slow", AlertSeverity.Warning, "Fan 2 much slower than fan 1", "", now, AlertSource.Fan);
            bool fresh = read?.Text == "Auto holds 65 °C"
                         && read.Alerts is [{ Key: "pin3", Severity: AlertSeverity.Critical, Source: AlertSource.Connector, CutsPower: true }]
                         // the temperatures the window raises itself aren't taken from the service (they showed twice)
                         && ServiceLink.OnlyFromService([pin, new Alert("temp:core", AlertSeverity.Warning, "GPU core temperature high", "", now, AlertSource.Temperature), fanAlert])
                                       .Select(a => a.Key).SequenceEqual(["pin3", "fan:slow"])
                         // nor the fans when the window reads their RPM itself
                         && ServiceLink.OnlyFromService([pin, fanAlert], windowReadsFans: true).Select(a => a.Key).SequenceEqual(["pin3"]);
            bool staleDropped = ServiceLink.ReadStatus(now + ServiceLink.Fresh, status) is null;
            string settings = Path.Combine(linkDir, "settings.json");
            File.WriteAllText(owner, settings + "\n");
            bool plain = ServiceLink.FollowedSettings(out _, owner) == settings;
            File.WriteAllText(owner, "relative/settings.json");
            bool relative = ServiceLink.FollowedSettings(out string? whyRelative, owner) is null && whyRelative is not null;
            bool noOwner = ServiceLink.FollowedSettings(out string? whyNone, Path.Combine(linkDir, "missing")) is null && whyNone is null;
            bool? linked;
            try
            {
                string link = Path.Combine(linkDir, "link.json");
                File.CreateSymbolicLink(link, settings);
                File.WriteAllText(owner, link);
                linked = ServiceLink.FollowedSettings(out _, owner) is null;
                symlinkCase = linked == true ? "symlink refused" : "symlink FOLLOWED";
            }
            catch (Exception ex) { linked = null; symlinkCase = $"symlink case not tested ({ex.GetType().Name}: no rights to make one here)"; }
            linkOk = fresh && staleDropped && plain && relative && noOwner && linked != false;
            if (linked is null) Skip("Linux service link: a symlinked settings path isn't followed", "no rights to make a symlink here");
            symlinkCase = $"fresh {fresh}, stale dropped {staleDropped}, plain followed {plain}, relative refused {relative}, no owner file {noOwner}; {symlinkCase}";
        }
        finally { Directory.Delete(linkDir, recursive: true); }
        Check("Linux service link: status (with its alerts) read while fresh; only a plain absolute settings path is followed", linkOk, symlinkCase);

        // A setting this build doesn't know (written by a newer one) survives loading, a change and saving: an older build
        // dropped them, and the disclaimer's accepted version with them.
        string futureFile = Path.Combine(Path.GetTempPath(), $"retweak-settings-{Guid.NewGuid():N}.json");
        File.WriteAllText(futureFile, """{ "PowerLimitPercent": 90, "FutureSetting": { "Level": 3 }, "Fans": { "FutureFan": 7 }, "Alerts": { "FutureAlert": true } }""");
        // A section reset for a bad value keeps them too (an empty curve resets Fans).
        string resetFile = Path.Combine(Path.GetTempPath(), $"retweak-settings-{Guid.NewGuid():N}.json");
        File.WriteAllText(resetFile, """{ "Fans": { "FutureFan": 7, "Curve": [] } }""");
        bool keptThroughReset;
        try { keptThroughReset = AppSettings.Load(resetFile).Settings.Describe().Contains("\"FutureFan\": 7"); }
        finally { File.Delete(resetFile); }
        AppSettings future;
        try { future = AppSettings.Load(futureFile).Settings.With("PowerLimitPercent", "95"); }
        finally { File.Delete(futureFile); }
        string written = future.Describe();
        // The log's link check on the open handle (Windows): a plain file passes; a hard link to it (another name for the same
        // file, made without admin rights) doesn't, nor does a path that isn't the file's.
        if (OperatingSystem.IsWindows())
        {
            string nameDir = Path.Combine(Path.GetTempPath(), $"retweak-names-{Guid.NewGuid():N}");
            Directory.CreateDirectory(nameDir);
            try
            {
                string plainFile = Path.Combine(nameDir, "plain.csv"), hardLink = Path.Combine(nameDir, "hard.csv");
                File.WriteAllText(plainFile, "x");
                bool plainOk;
                using (var fs = new FileStream(plainFile, FileMode.Append, FileAccess.Write)) plainOk = TrustedPaths.OpenedAsNamed(fs.SafeFileHandle, plainFile);
                using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(TrustedPaths.SystemExe("cmd.exe"), $"/c mklink /H \"{hardLink}\" \"{plainFile}\"")
                    { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!) mk.WaitForExit();
                bool hardRefused, otherRefused;
                using (var fs = new FileStream(hardLink, FileMode.Append, FileAccess.Write)) hardRefused = !TrustedPaths.OpenedAsNamed(fs.SafeFileHandle, hardLink);
                File.Delete(hardLink);
                using (var fs = new FileStream(plainFile, FileMode.Append, FileAccess.Write)) otherRefused = !TrustedPaths.OpenedAsNamed(fs.SafeFileHandle, Path.Combine(nameDir, "other.csv"));
                // Through an 8.3 short folder name (a profile with a space has one): the same file, so it passes.
                string longDir = Path.Combine(nameDir, "long folder name");
                Directory.CreateDirectory(longDir);
                string inLong = Path.Combine(longDir, "x.csv");
                File.WriteAllText(inLong, "x");
                string? shortDir = null;
                using (var sn = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(TrustedPaths.SystemExe("cmd.exe"), $"/c for %I in (\"{longDir}\") do @echo %~sI")
                    { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
                { shortDir = sn.StandardOutput.ReadToEnd().Trim(); sn.WaitForExit(); }
                bool shortTested = !string.IsNullOrEmpty(shortDir) && !string.Equals(shortDir, longDir, StringComparison.OrdinalIgnoreCase);
                bool shortOk = true;
                if (!shortTested) Skip("Log file link check: an 8.3 short name passes", "8.3 names aren't available on this volume");
                if (shortTested)
                    using (var fs = new FileStream(Path.Combine(shortDir!, "x.csv"), FileMode.Append, FileAccess.Write))
                        shortOk = TrustedPaths.OpenedAsNamed(fs.SafeFileHandle, Path.Combine(shortDir!, "x.csv"));
                Check("Log file link check: a plain file passes (also by an 8.3 short name); a hard link or another path is refused (on the open handle)",
                      plainOk && hardRefused && otherRefused && shortOk,
                      $"plain {plainOk}, short name {(shortTested ? shortOk.ToString() : "not available on this volume")}, hard link refused {hardRefused}, other path refused {otherRefused}");
            }
            finally { Directory.Delete(nameDir, recursive: true); }
        }

        Check("Settings: one this build doesn't know is kept and written back",
              future.PowerLimitPercent == 95 && written.Contains("\"FutureSetting\"") && written.Contains("\"Level\": 3")
              && written.Contains("\"FutureFan\": 7") && written.Contains("\"FutureAlert\": true") && keptThroughReset,
              $"top level {(written.Contains("FutureSetting") ? "kept" : "dropped")}, in Fans {(written.Contains("FutureFan") ? "kept" : "dropped")}, " +
              $"in Alerts {(written.Contains("FutureAlert") ? "kept" : "dropped")}, through a reset Fans section {(keptThroughReset ? "kept" : "dropped")}");

        // The Linux service following the window's settings (SettingsFollower): applies a clean change, keeps the running
        // settings for a broken or slow file (a FIFO hung the loop; a broken file applied defaults), stops when the owner goes.
        string followDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"retweak-follow-{Guid.NewGuid():N}");
        Directory.CreateDirectory(followDir);
        string followDetail;
        bool followOk;
        try
        {
            string ownerPath = Path.Combine(followDir, "service-owner"), windowFile = Path.Combine(followDir, "settings.json");
            var at = DateTime.UtcNow;
            void Write(string json) { File.WriteAllText(windowFile, json); File.SetLastWriteTimeUtc(windowFile, at = at.AddSeconds(10)); }
            Write("""{ "PowerLimitPercent": 90 }""");
            File.WriteAllText(ownerPath, windowFile);
            var follower = new SettingsFollower(ownerPath, timeout: TimeSpan.FromSeconds(2));
            int? startPower = follower.Initial()?.PowerLimitPercent;
            var same = follower.Check().What;
            Write("""{ "PowerLimitPercent": 80 }""");
            var applied = follower.Check();
            Write("{ broken");
            var broken = follower.Check().What;
            Write("""{ "PowerLimitPercent": 70 }""");
            var fixedAgain = follower.Check();
            bool slowNow = true;
            var slow = new SettingsFollower(ownerPath, load: p => { if (slowNow) Thread.Sleep(3000); return AppSettings.Load(p); },
                                            timeout: TimeSpan.FromMilliseconds(200));
            Write("""{ "PowerLimitPercent": 60 }""");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var hung = slow.Check().What;
            long hungMs = clock.ElapsedMilliseconds;
            slowNow = false;
            var retried = slow.Check(); // the file didn't change: a slow read is still tried again
            // A read that never returns (a FIFO): at most 3 readers stuck at once, not one per check.
            int started = 0;
            using var never = new ManualResetEventSlim(false);
            string stuckPath = windowFile;
            var fifo = new SettingsFollower(ownerPath, load: p => { if (p == stuckPath) { Interlocked.Increment(ref started); never.Wait(); return null; } return AppSettings.Load(p); },
                                            timeout: TimeSpan.FromMilliseconds(20));
            Write("""{ "PowerLimitPercent": 55 }""");
            for (int i = 0; i < 10; i++) fifo.Check();
            int stuck = started;
            // Pointed at a fixed file while the stuck reads still hang: it reads again (they're counted per path).
            string fixedFile = Path.Combine(followDir, "fixed.json");
            File.WriteAllText(fixedFile, """{ "PowerLimitPercent": 65 }""");
            File.WriteAllText(ownerPath, fixedFile);
            var recovered = fifo.Check();
            File.WriteAllText(ownerPath, windowFile);
            never.Set();
            File.WriteAllText(Path.Combine(followDir, "owner-missing"), Path.Combine(followDir, "gone.json"));
            var missingAtStart = new SettingsFollower(Path.Combine(followDir, "owner-missing")).Initial();
            File.Delete(ownerPath);
            var stopped = follower.Check();
            followOk = startPower == 90 && same == SettingsFollower.Outcome.Unchanged
                       && applied is { What: SettingsFollower.Outcome.Applied, Settings.PowerLimitPercent: 80 }
                       && broken == SettingsFollower.Outcome.Kept
                       && fixedAgain is { What: SettingsFollower.Outcome.Applied, Settings.PowerLimitPercent: 70 }
                       && hung == SettingsFollower.Outcome.Kept && hungMs < 1500
                       && retried is { What: SettingsFollower.Outcome.Applied, Settings.PowerLimitPercent: 60 }
                       && missingAtStart is null
                       && stopped.What == SettingsFollower.Outcome.Stopped && follower.FollowedPath is null && stuck is >= 1 and <= 3
                       && recovered is { What: SettingsFollower.Outcome.Applied, Settings.PowerLimitPercent: 65 };
            followDetail = $"start {startPower} %, then {same}, {applied.What} {applied.Settings?.PowerLimitPercent} %, broken {broken}, " +
                           $"{fixedAgain.What} {fixedAgain.Settings?.PowerLimitPercent} %, slow read {hung} in {hungMs} ms then {retried.What} {retried.Settings?.PowerLimitPercent} %, " +
                           $"missing file at start {(missingAtStart is null ? "none (root's own used)" : "DEFAULTS")}, owner removed {stopped.What}, " +
                           $"never-returning read: {stuck} readers in 10 checks, then a fixed file: {recovered.What} {recovered.Settings?.PowerLimitPercent} %";
        }
        finally { Directory.Delete(followDir, recursive: true); }
        Check("Linux service: follows clean changes, keeps the running settings for a broken or slow file, stops without an owner",
              followOk, followDetail);

        // Power limit per activity: the activity's own in Auto with activity detection on; yours otherwise, or when the
        // activity sets none.
        var plMine = new AppSettings { PowerLimitPercent = 95 };
        var plDesktop = new ActivityProfile(45, SmartPriority.Quiet, 3, PowerLimitPercent: 70);
        var plGaming = new ActivityProfile(65, SmartPriority.Balanced, 3);
        int inAuto = GpuControl.EffectivePowerLimit(plMine, plDesktop), noneSet = GpuControl.EffectivePowerLimit(plMine, plGaming);
        int fixedMode = GpuControl.EffectivePowerLimit(plMine with { Fans = plMine.Fans with { Mode = FanMode.Fixed } }, plDesktop);
        int noAdapt = GpuControl.EffectivePowerLimit(plMine with { Fans = plMine.Fans with { AdaptToActivity = false } }, plDesktop);
        string? tooLow = (plMine.Fans with { Activities = new Dictionary<ActivityKind, ActivityProfile>(plMine.Fans.Activities) { [ActivityKind.Desktop] = plDesktop with { PowerLimitPercent = 20 } } }).Validate();
        string plFile = Path.Combine(Path.GetTempPath(), $"retweak-pl-{Guid.NewGuid():N}.json");
        File.WriteAllText(plFile, """{ "Fans": { "Mode": 2, "Activities": { "Desktop": { "TargetHotspotC": 45, "Priority": 0, "LeadSeconds": 3, "PowerLimitPercent": 40 } } } }""");
        AppSettings plLoaded;
        try { plLoaded = AppSettings.Load(plFile).Settings; } finally { File.Delete(plFile); }
        bool onlyDropped = plLoaded.Fans.Mode == FanMode.Curve && plLoaded.Fans.Activities[ActivityKind.Desktop] is { TargetHotspotC: 45, PowerLimitPercent: null };
        Check("Power limit per activity: the activity's own in Auto, yours otherwise; out of range refused, or dropped alone from a file",
              onlyDropped &&
              inAuto == 70 && noneSet == 95 && fixedMode == 95 && noAdapt == 95 && tooLow is not null,
              $"Desktop in Auto {inAuto} %, Gaming (none set) {noneSet} %, Fixed mode {fixedMode} %, adapt off {noAdapt} %; 20 %: {tooLow ?? "accepted"}; " +
              $"40 % in a file: {(onlyDropped ? "dropped alone" : "reset more")}");

        // Settings export/import: round trip; this PC's disclaimer and log folder kept; a file with a section out of range is
        // refused whole (Load would repair it quietly); garbage refused.
        string exDir = Path.Combine(Path.GetTempPath(), $"retweak-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(exDir);
        bool exportOk;
        string exportDetail;
        try
        {
            var mine = new AppSettings { PowerLimitPercent = 90, DisclaimerVersion = 1, LogFolder = "/mine" };
            var other = new AppSettings { PowerLimitPercent = 80, DisclaimerVersion = 0, LogFolder = "/theirs", UndervoltEnabled = true, CoreClockOffsetMhz = 60 };
            string good = Path.Combine(exDir, "good.json"), bad = Path.Combine(exDir, "bad.json"), junk = Path.Combine(exDir, "junk.json");
            string? exportErr = other.Export(good);
            var back = AppSettings.Import(good, mine, out string? goodWhy);
            bool roundTrip = exportErr is null && goodWhy is null && back is { PowerLimitPercent: 80, UndervoltEnabled: true, CoreClockOffsetMhz: 60, DisclaimerVersion: 1, LogFolder: "/mine" }
                             && back.DiagnosticsLevel == mine.DiagnosticsLevel && back.Fans.GameFolders.SequenceEqual(mine.Fans.GameFolders);
            // A settings file that can't be read isn't exported as defaults.
            string broken = Path.Combine(exDir, "broken-settings.json");
            File.WriteAllText(broken, "{ broken");
            bool unreadableRefused = AppSettings.ExportSaved(Path.Combine(exDir, "out.json"), broken) is not null && !File.Exists(Path.Combine(exDir, "out.json"));
            File.WriteAllText(bad, File.ReadAllText(good).Replace("\"PowerLimitPercent\": 80", "\"PowerLimitPercent\": 5"));
            bool badRefused = AppSettings.Import(bad, mine, out string? badWhy) is null && badWhy is not null;
            File.WriteAllText(junk, "not json");
            bool junkRefused = AppSettings.Import(junk, mine, out string? junkWhy) is null && junkWhy is not null;
            exportOk = roundTrip && badRefused && junkRefused && unreadableRefused;
            exportDetail = $"round trip (kept disclaimer, log folder): {roundTrip}; 5 % power: {badWhy ?? "IMPORTED"}; junk: {junkWhy ?? "IMPORTED"}; unreadable settings not exported: {unreadableRefused}";
        }
        finally { Directory.Delete(exDir, recursive: true); }
        Check("Settings export/import: round trip keeps this PC's own, a bad section or junk refused whole", exportOk, exportDetail);
        // GPU Tweak III import: the user's own export (two fans, 5 points, fan 2 lower at 45 °C) comes in at the higher speed
        // per point by core temperature; a 3-point curve is resampled to 5; a DTD (external entities) and junk are refused.
        string gtDir = Path.Combine(Path.GetTempPath(), $"retweak-gt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(gtDir);
        bool gtOk;
        string gtDetail;
        try
        {
            string Profile(string fans) => $"""<?xml version="1"?><CardProfile><Card index="0"><Profiles><UserProfile4 name="Fans" _3D_GPUClock="2760" VolOffset0="450">{fans}</UserProfile4></Profiles></Card></CardProfile>""";
            string mine = Path.Combine(gtDir, "mine.xml"), three = Path.Combine(gtDir, "three.xml"), dtd = Path.Combine(gtDir, "dtd.xml"), junk = Path.Combine(gtDir, "junk.xml");
            File.WriteAllText(mine, Profile("""<FanService FanNodeCounts="5" GPUTemp0="34" FanDuty0="20" GPUTemp1="35" FanDuty1="45" GPUTemp2="45" FanDuty2="60" GPUTemp3="60" FanDuty3="80" GPUTemp4="70" FanDuty4="100" /><Fan2Service FanNodeCounts="5" GPUTemp0="34" FanDuty0="20" GPUTemp1="35" FanDuty1="45" GPUTemp2="45" FanDuty2="55" GPUTemp3="60" FanDuty3="80" GPUTemp4="70" FanDuty4="100" /><Fan3Service FanNodeCounts="3" GPUTemp0="55" FanDuty0="33" GPUTemp1="61" FanDuty1="55" GPUTemp2="81" FanDuty2="100" />"""));
            File.WriteAllText(three, Profile("""<FanService FanNodeCounts="3" GPUTemp0="40" FanDuty0="30" GPUTemp1="60" FanDuty1="50" GPUTemp2="80" FanDuty2="100" />"""));
            File.WriteAllText(dtd, """<?xml version="1.0"?><!DOCTYPE x [<!ENTITY e SYSTEM "file:///c:/windows/win.ini">]><CardProfile>&e;</CardProfile>""");
            File.WriteAllText(junk, "not xml");
            // From the review: NaN refused; unsorted and repeated points read right; an empty fan 2 skipped; a dropping speed
            // lifted; a point under 20 °C named as GT III numbers it.
            string nan = Path.Combine(gtDir, "nan.xml"), odd = Path.Combine(gtDir, "odd.xml"), drop = Path.Combine(gtDir, "drop.xml"), cold = Path.Combine(gtDir, "cold.xml");
            File.WriteAllText(nan, Profile("""<FanService FanNodeCounts="2" GPUTemp0="NaN" FanDuty0="30" GPUTemp1="70" FanDuty1="100" />"""));
            File.WriteAllText(odd, Profile("""<FanService FanNodeCounts="6" GPUTemp0="60" FanDuty0="80" GPUTemp1="40" FanDuty1="30" GPUTemp2="40" FanDuty2="50" GPUTemp3="50" FanDuty3="60" GPUTemp4="70" FanDuty4="100" GPUTemp5="30" FanDuty5="30" /><Fan2Service FanNodeCounts="0" />"""));
            File.WriteAllText(drop, Profile("""<FanService FanNodeCounts="5" GPUTemp0="40" FanDuty0="30" GPUTemp1="50" FanDuty1="60" GPUTemp2="60" FanDuty2="55" GPUTemp3="70" FanDuty3="80" GPUTemp4="80" FanDuty4="100" />"""));
            File.WriteAllText(cold, Profile("""<FanService FanNodeCounts="2" GPUTemp0="15" FanDuty0="30" GPUTemp1="70" FanDuty1="100" />"""));
            var g1 = GpuTweakProfile.Read(mine);
            var g3 = GpuTweakProfile.Read(three);
            string? GtRefused(string p) { try { GpuTweakProfile.Read(p); return null; } catch (InvalidDataException ex) { return ex.Message; } }
            string? dtdWhy = GtRefused(dtd), junkWhy = GtRefused(junk), nanWhy = GtRefused(nan), coldWhy = GtRefused(cold);
            var gOdd = GpuTweakProfile.Read(odd);
            var gDrop = GpuTweakProfile.Read(drop);
            bool reviewOk = nanWhy is not null && coldWhy is not null && coldWhy.Contains("fan 1: point 1")
                            && gOdd.Curve.Select(p => (p.TempC, p.Percent)).SequenceEqual([(30.0, 30), (40.0, 50), (50.0, 60), (60.0, 80), (70.0, 100)])
                            && gDrop.Curve.Select(p => (p.TempC, p.Percent)).SequenceEqual([(40.0, 30), (50.0, 60), (60.0, 60), (70.0, 80), (80.0, 100)])
                            && gDrop.Note.Contains("dropped");
            bool mineOk = g1.Profile == "Fans" && g1.Curve.Select(p => (p.TempC, p.Percent)).SequenceEqual([(34.0, 20), (35.0, 45), (45.0, 60), (60.0, 80), (70.0, 100)])
                          && g1.Note.Contains("higher speed");
            bool threeOk = g3.Curve.Select(p => (p.TempC, p.Percent)).SequenceEqual([(40.0, 30), (50.0, 40), (60.0, 50), (70.0, 75), (80.0, 100)]);
            gtOk = mineOk && threeOk && dtdWhy is not null && junkWhy is not null && reviewOk;
            gtDetail = $"yours: {string.Join(", ", g1.Curve.Select(p => $"{p.TempC:0}/{p.Percent}"))}; 3 points: {string.Join(", ", g3.Curve.Select(p => $"{p.TempC:0}/{p.Percent}"))}; " +
                       $"DTD {(dtdWhy is null ? "READ" : "refused")}; junk {(junkWhy is null ? "READ" : "refused")}; NaN {(nanWhy is null ? "READ" : "refused")}; " +
                       $"unsorted/repeated/empty fan 2: {string.Join(", ", gOdd.Curve.Select(p => $"{p.TempC:0}/{p.Percent}"))}; dropping: {string.Join(", ", gDrop.Curve.Select(p => $"{p.TempC:0}/{p.Percent}"))}; 15 °C: {coldWhy}";
        }
        finally { Directory.Delete(gtDir, recursive: true); }
        Check("GPU Tweak III import: two fans at the higher speed, resampled to 5 points, DTDs and junk refused", gtOk, gtDetail);

        // Efficiency: MHz per W over the last minute under load; idle seconds don't count, a minute without load clears it.
        var eff = new Efficiency();
        int effClock = 0;
        TimeSpan Sec() => TimeSpan.FromSeconds(effClock++);
        for (int t = 0; t < 5; t++) eff.Add(2400, 300, 98, Sec());
        bool effTooFew = eff.MhzPerWatt is null;
        for (int t = 0; t < 120; t++) eff.Add(t % 2 == 0 ? 2400u : 2600u, 300, 98, Sec());
        double? effLoad = eff.MhzPerWatt;
        for (int t = 0; t < 30; t++) eff.Add(300, 20, 2, Sec());                              // idle: left out, older load ages out
        bool effIdleIgnored = eff.MhzPerWatt is double ei && Math.Abs(ei - 2500.0 / 300) < 0.01;
        for (int t = 0; t < 30; t++) eff.Add(300, 20, 2, Sec());
        bool effCleared = eff.MhzPerWatt is null;
        eff.Add(2400, 300, 98, Sec());
        eff.Add(2400, 300, 98, Sec() + TimeSpan.FromHours(1));                                  // a sleep: the old reading is gone
        bool effSleep = eff.MhzPerWatt is null;
        Check("Efficiency: MHz per W over the last minute under load, idle left out, cleared after a minute idle",
              effTooFew && effLoad is double el && Math.Abs(el - 2500.0 / 300) < 0.01 && effIdleIgnored && effCleared && effSleep,
              $"5 s: {(effTooFew ? "none yet" : "SHOWN")}; load {effLoad * 100:N0} MHz per 100 W; 30 s idle kept: {effIdleIgnored}; 60 s idle cleared: {effCleared}");
        // Never above the rated boost (on by default): capped there without the undervolt, the lower of the two with it,
        // nothing where the driver won't report it (Linux), and off when you turn it off.
        var stock = new AppSettings();
        int? boostOnly = GpuControl.WantedCap(stock, null, 2760);
        int? lowerOfTwo = GpuControl.WantedCap(stock with { UndervoltEnabled = true, CoreClockCapMhz = 2700 }, null, 2760);
        int? boostLower = GpuControl.WantedCap(stock with { UndervoltEnabled = true, CoreClockCapMhz = 2900 }, null, 2760);
        int? noRated = GpuControl.WantedCap(stock, null, null);
        int? turnedOff = GpuControl.WantedCap(stock with { CapAtRatedBoost = false }, null, 2760);
        bool sources = GpuControl.CapSource(stock, null, 2760) == "rated boost"
                       && GpuControl.CapSource(stock with { UndervoltEnabled = true, CoreClockCapMhz = 2700 }, null, 2760) == "undervolt"
                       && GpuControl.CapSource(stock with { UndervoltEnabled = true, CoreClockCapMhz = 2900 }, null, 2760) == "rated boost"
                       && GpuControl.CapSource(stock with { CapAtRatedBoost = false }, null, 2760) is null;
        Check("Never above the rated boost: the dashboard names the cap that holds (rated boost or undervolt)", sources,
              $"named right: {sources}");
        Check("Never above the rated boost: capped there by default, the lower cap with the undervolt, nothing without a rated boost or when off",
              stock.CapAtRatedBoost && boostOnly == 2760 && lowerOfTwo == 2700 && boostLower == 2760 && noRated is null && turnedOff is null,
              $"default {boostOnly}, undervolt 2700 -> {lowerOfTwo}, undervolt 2900 -> {boostLower}, no rated boost -> {noRated?.ToString() ?? "none"}, off -> {turnedOff?.ToString() ?? "none"} MHz");

        // Undervolt cap per activity: the same rule as the power limit.
        var capMine = new AppSettings { CoreClockCapMhz = 2700 };
        var capDesktop = new ActivityProfile(45, SmartPriority.Quiet, 3, CoreClockCapMhz: 1800);
        int capAuto = GpuControl.EffectiveCap(capMine, capDesktop), capNone = GpuControl.EffectiveCap(capMine, plGaming);
        int capFixed = GpuControl.EffectiveCap(capMine with { Fans = capMine.Fans with { Mode = FanMode.Fixed } }, capDesktop);
        string? capBad = (capMine.Fans with { Activities = new Dictionary<ActivityKind, ActivityProfile>(capMine.Fans.Activities) { [ActivityKind.Desktop] = capDesktop with { CoreClockCapMhz = 100 } } }).Validate();
        Check("Undervolt cap per activity: the activity's own in Auto, yours otherwise; out of range refused",
              capAuto == 1800 && capNone == 2700 && capFixed == 2700 && capBad is not null,
              $"Desktop in Auto {capAuto}, none set {capNone}, Fixed mode {capFixed} MHz; 100 MHz: {capBad ?? "accepted"}");

        // Clock offsets, no overclocking: 0 or below, except the core offset under the undervolt's cap. Out of range refused
        // (the same check resets a hand-edited settings.json on load).
        var undervolt = new AppSettings().With("UndervoltEnabled", "true");
        string RefusedWith(AppSettings from, string path, string value)
        {
            try { from.With(path, value); return "accepted"; }
            catch (ArgumentException ex) { return ex.Message; }
        }
        var clocks = undervolt.With("CoreClockCapMhz", "2700").With("CoreClockOffsetMhz", "150").With("MemoryClockOffsetMhz", "-500");
        var down = new AppSettings().With("CoreClockOffsetMhz", "-100");
        var clockRefusals = new[]
        {
            Refused("CoreClockOffsetMhz", "150"),                      // a positive core offset without the cap: an overclock
            Refused("MemoryClockOffsetMhz", "200"),                    // a positive memory offset: an overclock
            RefusedWith(undervolt, "CoreClockOffsetMhz", "1001"), Refused("MemoryClockOffsetMhz", "-2001"),
            RefusedWith(undervolt, "CoreClockCapMhz", "400"),
            RefusedWith(clocks, "UndervoltEnabled", "false"),          // the cap can't go while the offset is positive
        };
        Check("Settings: no overclocking (offsets 0 or below; a positive core offset only under the undervolt's cap)",
              clocks is { UndervoltEnabled: true, CoreClockCapMhz: 2700, CoreClockOffsetMhz: 150, MemoryClockOffsetMhz: -500 }
              && down.CoreClockOffsetMhz == -100 && !clockRefusals.Contains("accepted"),
              $"{clocks.CoreClockOffsetMhz}/{clocks.MemoryClockOffsetMhz} MHz under a {clocks.CoreClockCapMhz} MHz cap; {string.Join(" | ", clockRefusals)}");

        // Clock limits: NVML's bits in nvml.h order; a bit newer than this list is left out rather than misnamed.
        string none = ClockLimits.Describe(0), two = ClockLimits.Describe(0x4 | 0x20), unknown = ClockLimits.Describe(0x800 | 0x400);
        Check("Clock limits: none, two reasons, and an unknown bit", none == "" && two == "power limit, temperature" && unknown == "voltage reliability limit",
              $"'{none}' | '{two}' | '{unknown}'");

        // Per-activity Auto targets sit in a keyed list; Linux has no Settings dialog to reach them otherwise.
        var gaming = new AppSettings().With("Fans.Activities.gaming.TargetHotspotC", "65").With("fans.activities.Gaming.Priority", "tight");
        var g = gaming.Fans.Activities[ActivityKind.Gaming];
        string unknownActivity = Refused("Fans.Activities.Party.TargetHotspotC", "65");
        Check("--set reaches per-activity targets and names the activities on a typo",
              g.TargetHotspotC == 65 && g.Priority.ToString() == "Tight" && unknownActivity.Contains("Gaming")
              && gaming.Fans.Activities[ActivityKind.Idle].TargetHotspotC == new AppSettings().Fans.Activities[ActivityKind.Idle].TargetHotspotC,
              $"Gaming {g.TargetHotspotC} °C, {g.Priority}; typo: {unknownActivity}");

        // A debounce of 0 frames would fire every alert as Critical on the first reading.
        var timing = new[] { Refused("Alerts.CriticalFrames", "0"), Refused("Alerts.WarningFrames", "-1"), Refused("Alerts.ClearFrames", "0"),
                             Refused("Alerts.StaleAfter", "00:00:00"), Refused("Alerts.StaleAfter", "soon") };
        var stale = new AppSettings().With("alerts.staleafter", "00:00:20").Alerts.StaleAfter;
        Check("--set refuses zero debounce and times, and takes a bare time", !timing.Contains("accepted") && stale == TimeSpan.FromSeconds(20),
              $"StaleAfter {stale}; " + string.Join(" | ", timing));

        // One controller at a time: a second claim (here another thread; across processes the OS does the same) is refused.
        string name = OperatingSystem.IsWindows() ? $@"Local\ReTweak.Test.{Guid.NewGuid():N}" : Path.Combine(Path.GetTempPath(), $"retweak-claim-{Guid.NewGuid():N}");
        var first = GpuControl.TryClaim(name);
        IDisposable? Elsewhere() { IDisposable? m = null; var t = new Thread(() => m = GpuControl.TryClaim(name)); t.Start(); t.Join(); return m; }
        var second = Elsewhere();
        // Root's alone: with read access, any user could hold a shared lock and keep the service from claiming.
        bool rootOnly = OperatingSystem.IsWindows() || File.GetUnixFileMode(name) == (UnixFileMode.UserRead | UnixFileMode.UserWrite);
        if (!OperatingSystem.IsWindows())
        {
            // A lock file left with loose permissions is tightened by the claim, not trusted as it is.
            string loose = name + ".loose";
            File.WriteAllText(loose, "");
            File.SetUnixFileMode(loose, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            GpuControl.TryClaim(loose)?.Dispose();
            rootOnly &= File.GetUnixFileMode(loose) == (UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Delete(loose);
        }
        first?.Dispose();
        var after = Elsewhere();
        Check("Only one ReTweak controls the fans; the claim frees when its holder stops, and on Linux only root can touch the lock",
              first is not null && second is null && after is not null && rootOnly,
              $"first {first is not null}, second while held {second is not null}, after release {after is not null}, root-only {rootOnly}");
        after?.Dispose();
        if (!OperatingSystem.IsWindows()) File.Delete(name);
    }

    /// <summary>The hail mary: power cut only when full fans can't hold a failsafe, and given back once cool.</summary>
    private static void PowerEmergencyCheck()
    {
        var e = new PowerEmergency();
        var acts = new List<PowerEmergency.Action>();
        TimeSpan T(int s) => TimeSpan.FromSeconds(s);
        for (int s = 0; s < 9; s++) acts.Add(e.Update(true, true, T(s)));           // 9 s: not yet
        acts.Add(e.Update(false, true, T(9)));                                        // a cooler second resets it
        for (int s = 10; s < 20; s++) acts.Add(e.Update(true, false, T(s)));          // hot, but fans not at max: never
        bool quietSoFar = acts.All(a => a == PowerEmergency.Action.None);
        PowerEmergency.Action cut = PowerEmergency.Action.None;
        for (int s = 20; s <= 30; s++) cut = e.Update(true, true, T(s)) is var a && a != PowerEmergency.Action.None ? a : cut;
        var stillHot = e.Update(true, true, T(60));                                   // no repeat while active
        var early = e.Update(false, true, T(61));
        var restore = PowerEmergency.Action.None;
        for (int s = 62; s <= 125; s++) restore = e.Update(false, false, T(s)) is var a && a != PowerEmergency.Action.None ? a : restore;
        // A cut must still end after a switch to Driver mode with the safety net off, where the tick returns early.
        var fans = new FakeFans();
        bool released = false;
        using (var fc = fans.Make(new FanOptions { Mode = FanMode.Fixed, FixedPercent = 100 }, range: (30, 100)))
        {
            var pe = new PowerEmergency();
            for (int s = 0; s <= 12; s++) { fans.Now += T(1); var st = fc.Tick(new FanTemps(95)); pe.Update(fc.FailsafeActive, st.Percent >= fc.Range.Max, T(s)); }
            bool cutOn = pe.Active;
            fc.Options = new FanOptions { Mode = FanMode.Driver, AutoAssist = false };
            for (int s = 13; s <= 80; s++) { fans.Now += T(1); var st = fc.Tick(new FanTemps(50)); released |= pe.Update(fc.FailsafeActive, st.Percent >= fc.Range.Max, T(s)) == PowerEmergency.Action.Restore; }
            Check("Hail mary: a cut still ends after switching to Driver mode (safety net off)", cutOn && released, $"cut {cutOn}, restored {released}");
        }
        Check("Hail mary: power cut after 10 s of failsafe at full fans, restored after 60 s cool",
              quietSoFar && cut == PowerEmergency.Action.Cut && stillHot == PowerEmergency.Action.None && early == PowerEmergency.Action.None
              && restore == PowerEmergency.Action.Restore && !e.Active,
              $"before: {(quietSoFar ? "nothing" : "fired early")}, at 30 s: {cut}, after cooling: {restore}");

        // Connector power cut (ConnectorPowerCut): which alerts count, that a real over-current frame stream makes one, and
        // the timing: cut at the first tick (the alert is debounced already), back only after 60 s of normal pins; a relapse
        // inside those 60 s starts the wait again.
        // Which alerts count: each kind raised for real, then its CutsPower flag (set where it's raised) read back.
        string[] danger = ["amps:3", "imbalance", "spread", "vlow:2"], harmless = ["temp:core", "stale", "sensor", "vhigh:5", "trend:amps"];
        var everRaised = new List<Alert>();
        var kinds = new AlertEngine();
        kinds.Raised += everRaised.Add;
        var t0 = new DateTime(2026, 1, 1);
        for (double t = 0; t <= 3; t = Math.Round(t + FrameSec, 3))
        {
            // Pin 3 at 14 A (x1.9 the average), pin 2 at 11.30 V (650 mV below the rest), pin 5 at 12.70 V.
            var r = Pins(v: p => p == 2 ? 11.30 : p == 5 ? 12.70 : 11.95, a: p => p == 3 ? 14 : 6);
            kinds.Connector.Process(new ConnectorFrame(t0.AddSeconds(t), TimeSpan.FromSeconds(t), r, r));
        }
        for (double t = 3.6; t <= 12; t = Math.Round(t + FrameSec, 3)) // pin 1 climbing 0.5 A/s towards 9.5 A
        {
            var r = Pins(v: _ => 11.95, a: p => p == 1 ? 3 + 0.5 * t : 6);
            kinds.Connector.Process(new ConnectorFrame(t0.AddSeconds(t), TimeSpan.FromSeconds(t), r, r));
        }
        kinds.Connector.NoNewData(TimeSpan.FromSeconds(11), lastTotalAmps: 40);
        for (int i = 0; i < 101; i++) kinds.Connector.ReadFailed(t0.AddMilliseconds(100 * i)); // 10 s of failures
        var gpuInfo = new GpuInfo(0, "Simulated", 1, 0x2C02, 0x1043, 0x89DE);
        for (int i = 0; i < 5; i++) kinds.Gpu.Process(new(DateTime.Now, gpuInfo, 95, null, null, null, null, null, null, [], null, null, null, CoreTempPreciseC: 95));
        var byKey = everRaised.GroupBy(a => a.Key).ToDictionary(g => g.Key, g => g.ToList());
        bool keysRight = danger.Concat(harmless).All(byKey.ContainsKey)
                         && danger.All(k => byKey[k].All(a => a.CutsPower)) && harmless.All(k => byKey[k].All(a => !a.CutsPower));
        var pins = new AlertEngine();
        for (double t = 0; t <= 3; t = Math.Round(t + FrameSec, 3))
        {
            var r = Pins(v: _ => 11.95, a: p => p == 3 ? 10 : 6); // pin 3 at 10 A, over the 9.5 A critical line
            pins.Connector.Process(new ConnectorFrame(t0.AddSeconds(t), TimeSpan.FromSeconds(t), r, r));
        }
        bool overload = pins.Active.Any(a => a.Severity == AlertSeverity.Critical && a.CutsPower);
        var guard = new PowerEmergency(triggerAfter: TimeSpan.Zero);
        var first = guard.Update(true, true, T(0));
        var relapse = PowerEmergency.Action.None;
        for (int s = 1; s <= 40; s++) relapse = guard.Update(false, true, T(s)) is var a && a != PowerEmergency.Action.None ? a : relapse; // 40 s normal
        guard.Update(true, true, T(41));                                                                                                  // trouble again
        var back = PowerEmergency.Action.None;
        int backAt = -1;
        for (int s = 42; s <= 110 && back == PowerEmergency.Action.None; s++) { back = guard.Update(false, true, T(s)); backAt = s; }
        Check("Connector power cut: the right alerts count, an over-current pin makes one, cut at once, back 60 s after the last trouble",
              keysRight && overload && first == PowerEmergency.Action.Cut && relapse == PowerEmergency.Action.None
              && back == PowerEmergency.Action.Restore && backAt == 102,
              $"keys {(keysRight ? "right" : "wrong")}; 10 A pin: {(overload ? "critical alert" : "no alert")}; first tick: {first}; " +
              $"after 40 s normal: {relapse}; restored at {backAt} s (trouble last at 41 s)");

        // Both cuts at once share the power limit: connector trouble 0-29 s, the card at a failsafe with full fans 10-99 s.
        // The connector ends first (90 s: 60 s after its last trouble at 29 s) while the card is still hot: the limit must stay
        // cut until the card has cooled too (160 s).
        var cuts = new PowerCuts();
        var steps = Enumerable.Range(0, 200).Select(s => (s, cuts.Update(failsafe: s is >= 10 and < 100, fansAtMax: true, connectorDanger: s < 30, T(s)))).ToList();
        int Event(Func<PowerCuts.Step, bool> f) => steps.FirstOrDefault(x => f(x.Item2)) is var (s, st) && f(st) ? s : -1;
        int connectorCut = Event(x => x.Connector == PowerEmergency.Action.Cut), hailCut = Event(x => x.HailMary == PowerEmergency.Action.Cut);
        int connectorOver = Event(x => x.Connector == PowerEmergency.Action.Restore), hailOver = Event(x => x.HailMary == PowerEmergency.Action.Restore);
        var restores = steps.Where(x => x.Item2.Restore).Select(x => x.s).ToList();
        Check("Both power cuts: the limit comes back only when neither is on",
              connectorCut == 0 && hailCut == 20 && connectorOver == 90 && hailOver == 160 && restores.SequenceEqual([160]) && !cuts.Active,
              $"connector cut {connectorCut} s, over {connectorOver} s; hail mary cut {hailCut} s, over {hailOver} s; limit restored at {string.Join(", ", restores)} s");
    }

    /// <summary>Failure handling found in the 2026-10-20 sweep.</summary>
    private static void HardeningCheck()
    {
        var smart = new FanOptions { Mode = FanMode.Smart, SmartStyle = SmartStyle.Target, AdaptToActivity = false };

        // A power fraction of NaN (0 W limit) used to stick in the look-ahead and integral for good.
        var fake = new FakeFans();
        using (var fc = fake.Make(smart, range: (30, 100)))
        {
            for (int t = 0; t < 30; t++) { fake.Now += TimeSpan.FromSeconds(1); fc.Tick(new FanTemps(60, 75, 50, 76, double.NaN)); }
            int hot = fake.Speed ?? 0;
            bool finite = fc.Airflow.Corrections.All(double.IsFinite);
            Check("Auto: an unreadable power limit (NaN) counts as moderate load, nothing gets poisoned", hot > 30 && finite,
                  $"fans {hot}% at hotspot 75 °C (target 70), learned table finite: {finite}");
        }

        var model = new AirflowModel();
        model.Load([.. Enumerable.Repeat(double.NaN, AirflowModel.Buckets)]);
        Check("A damaged airflow.json (NaN) loads as zeros", model.Corrections.All(c => c == 0) && double.IsFinite(model.Estimate(0.5)),
              $"estimate at 50% power {model.Estimate(0.5):F1}%");
        var learnedMid = new AirflowModel();
        learnedMid.Learn(0.8, 15); // only gaming power learned
        Check("The airflow estimate never falls as load rises", learnedMid.Estimate(1.1) >= learnedMid.Estimate(0.8),
              $"{learnedMid.Estimate(0.8):F1}% at 80% power, {learnedMid.Estimate(1.1):F1}% at 110%");

        // One failed write (a driver reset) used to stop fan control for the rest of the session.
        var flaky = new FakeFans { Refuse = CardWrite.Failed("GPU is lost") };
        using (var fc = flaky.Make(new FanOptions { Mode = FanMode.Fixed, FixedPercent = 60 }))
        {
            var st1 = flaky.Tick(fc, 50);
            flaky.Refuse = null;
            for (int t = 0; t < 10; t++) flaky.Tick(fc, 50);
            bool stillOff = flaky.Speed is null;
            for (int t = 0; t < 25; t++) flaky.Tick(fc, 50);
            Check($"A failed write is retried after {FanController.BlockedRetry.TotalSeconds:F0} s", st1.Percent is null && stillOff && flaky.Speed == 60,
                  $"after the failure: {(stillOff ? "driver" : "manual")} at 10 s, {flaky.Speed?.ToString() ?? "driver"}% at 36 s");
        }
        // ...and a failsafe doesn't wait out those 30 s: it retries at once (audit, 2026-11-01).
        var flakyHot = new FakeFans { Refuse = CardWrite.Failed("GPU is lost") };
        using (var fc = flakyHot.Make(new FanOptions { Mode = FanMode.Fixed, FixedPercent = 60 }))
        {
            flakyHot.Tick(fc, 50);
            flakyHot.Refuse = null;
            for (int t = 0; t < 4; t++) flakyHot.Tick(fc, 50);
            var hot = flakyHot.Tick(fc, 95);
            Check("A failsafe right after a failed write still goes to full speed", flakyHot.Speed == 100, $"{flakyHot.Speed?.ToString() ?? "driver"}% at 95 °C: {hot.Text}");
        }

        // A window saves only what was changed in it, onto the settings as they are now: the tray turned the connector cut on
        // and the fan mode to Fixed while Settings was open, and saving Settings' copy undid both (2026-11-01).
        var opened = new AppSettings { PowerLimitPercent = 100, ConnectorPowerCut = false, Fans = new FanOptions { Mode = FanMode.Smart, FixedPercent = 60 } };
        var meanwhile = opened with { ConnectorPowerCut = true, Fans = opened.Fans with { Mode = FanMode.Fixed } };
        var inWindow = opened with { PowerLimitPercent = 90, Fans = opened.Fans with { FixedPercent = 70 } };
        var merged = AppSettings.Merge(meanwhile, opened, inWindow);
        Check("Settings: a window's save keeps changes made elsewhere while it was open",
              merged is { PowerLimitPercent: 90, ConnectorPowerCut: true } && merged.Fans is { Mode: FanMode.Fixed, FixedPercent: 70 },
              $"power {merged.PowerLimitPercent} %, cut {merged.ConnectorPowerCut}, fans {merged.Fans.Mode} {merged.Fans.FixedPercent} %");

        // Update: an unreadable file never turns into defaults (they'd go to the card: power 100 %, offsets 0); a merge that
        // breaks a rule is refused with the reason, where Checked used to reset the whole section quietly.
        string updFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"retweak-update-{Guid.NewGuid():N}.json");
        string updDetail;
        bool updOk;
        try
        {
            var inForce = new AppSettings { PowerLimitPercent = 85 };
            File.WriteAllText(updFile, "{ broken");
            var onBroken = AppSettings.Update(s => s with { ConnectorPowerCut = true }, inForce, out string? brokenWhy, out bool brokenInForce, updFile);
            bool fileLeft = File.ReadAllText(updFile) == "{ broken";
            new AppSettings { Fans = new FanOptions { FailsafeHotspotC = 95 } }.Save(updFile); // the CLI lowered the failsafe
            var windowOpened = new AppSettings { Fans = new FanOptions { FailsafeHotspotC = 105 } };
            var windowEdited = windowOpened with { Fans = windowOpened.Fans with { SmartTargetHotspotC = 98 } };
            var refusedMerge = AppSettings.Update(l => AppSettings.Merge(l, windowOpened, windowEdited), windowOpened, out string? mergeWhy, out bool mergeInForce, updFile);
            var fine = AppSettings.Update(s => s with { PowerLimitPercent = 90 }, windowOpened, out string? fineWhy, updFile);
            updOk = onBroken is { PowerLimitPercent: 85, ConnectorPowerCut: true } && brokenWhy is not null && fileLeft
                    && mergeWhy is not null && refusedMerge.Fans.FailsafeHotspotC == 95 && refusedMerge.Fans.SmartTargetHotspotC != 98
                    && fineWhy is null && fine.PowerLimitPercent == 90 && AppSettings.Load(updFile).Settings.PowerLimitPercent == 90
                    // what the Settings window goes by: an unreadable file's change is in force, a refused one isn't (2026-11-10)
                    && brokenInForce && !mergeInForce;
            updDetail = $"broken file: power {onBroken.PowerLimitPercent} %, cut {onBroken.ConnectorPowerCut}, file left {fileLeft}; " +
                        $"in force {brokenInForce}; rule-breaking merge refused: {mergeWhy ?? "no"}, in force {mergeInForce}; clean change saved: {fineWhy ?? "yes"}";
        }
        finally { File.Delete(updFile); File.Delete(updFile + ".bad"); }
        Check("Settings: Update keeps the settings in force for an unreadable file and refuses a rule-breaking merge", updOk, updDetail);

        // A file deleted while running loads as defaults: Update builds on the settings in force, not on those (review, 2026-11-09).
        // And one bad fan value resets the fan section but keeps your games and game folders.
        string goneFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"retweak-gone-{Guid.NewGuid():N}.json");
        try
        {
            var gone = AppSettings.Update(s => s with { Toasts = false }, new AppSettings { PowerLimitPercent = 85, ConnectorPowerCut = true }, out string? goneWhy, goneFile);
            bool goneOk = goneWhy is null && gone is { PowerLimitPercent: 85, ConnectorPowerCut: true, Toasts: false }
                          && AppSettings.Load(goneFile).Settings is { PowerLimitPercent: 85, ConnectorPowerCut: true };
            Check("Settings: a change after settings.json was deleted keeps the settings in force", goneOk,
                  $"power {gone.PowerLimitPercent} %, cut {gone.ConnectorPowerCut}, error {goneWhy ?? "none"}");

            string folder = OperatingSystem.IsWindows() ? @"D:\MyGames" : "/games";
            new AppSettings { Fans = new FanOptions { Games = ["mygame"], GameFolders = [folder], Curve = [new FanPoint(50, 10)] } }.Save(goneFile);
            var reset = AppSettings.Load(goneFile).Settings.Fans;
            Check("Settings: a fan section reset for one bad value keeps the games and game folders",
                  reset.Curve.Count == new FanOptions().Curve.Count && reset.Games is ["mygame"] && reset.GameFolders.SequenceEqual([folder]),
                  $"curve {reset.Curve.Count} points, games {string.Join(",", reset.Games)}, folders {string.Join(",", reset.GameFolders)}");
        }
        finally { File.Delete(goneFile); File.Delete(goneFile + ".bad"); }

        // A settings.json that won't parse is kept as settings.json.bad: the first save of the defaults used to erase it.
        string badFile = Path.Combine(Path.GetTempPath(), $"retweak-bad-{Guid.NewGuid():N}.json");
        File.WriteAllText(badFile, "{ \"PowerLimitPercent\": 90, oops }");
        bool keptBad;
        // Root on Linux (CI) doesn't keep it: the text could come from a swapped-in link. Windows checks the handle, so it can.
        try { var badLoad = AppSettings.Load(badFile); keptBad = (!AppSettings.KeepsBadCopy ? !File.Exists(badFile + ".bad")
                                                   : File.Exists(badFile + ".bad") && File.ReadAllText(badFile + ".bad").Contains("oops"))
                                                   && badLoad is { Unreadable: true } && badLoad.KeptBadCopy == AppSettings.KeepsBadCopy; }
        finally { File.Delete(badFile); File.Delete(badFile + ".bad"); }
        Check("Settings: an unreadable settings.json is kept as .bad before defaults are used", keptBad, $"{(AppSettings.KeepsBadCopy ? "kept" : "elevated on Linux, not kept")}: {keptBad}");

        // The bug pass's fixes: a refused restore is retried, a hand-edited name in any case counts, a limit out of range goes
        // to the nearest allowed, and a bare number isn't taken as days.
        int restores = 0, restoreRefusals = 1;
        var restoreClock = TimeSpan.Zero;
        using (var stuck = new FanController(_ => CardWrite.Ok, () => { restores++; return restoreRefusals-- > 0 ? "GPU is lost" : null; }, () => 30, (0, 100), () => restoreClock)
               { Options = new FanOptions { Mode = FanMode.Fixed, FixedPercent = 60, RampUpPerSecond = 0, RampDownPerSecond = 0 } })
        {
            stuck.Tick(new FanTemps(50, null, null));
            stuck.Options = stuck.Options with { Mode = FanMode.Driver, AutoAssist = false };
            var refused = stuck.Tick(new FanTemps(50, null, null)); // refused, and it says so
            restoreClock += TimeSpan.FromSeconds(1);
            stuck.Tick(new FanTemps(50, null, null));               // not asked again each tick
            int soon = restores;
            restoreClock += TimeSpan.FromSeconds(60);
            var back = stuck.Tick(new FanTemps(50, null, null));    // retried, taken
            stuck.Tick(new FanTemps(50, null, null));               // nothing left to restore
            Check("A refused fan restore is tried again until the driver takes the fans, and the status doesn't claim otherwise",
                  soon == 1 && restores == 2 && refused.Why == FanWhy.RestoreRefused && back.Text == "Automatic (driver)",
                  $"{soon} call(s) right away, {restores} after a minute; \"{refused.Text}\" then \"{back.Text}\"");
        }
        string caseFile = Path.Combine(Path.GetTempPath(), $"retweak-case-{Guid.NewGuid():N}.json");
        File.WriteAllText(caseFile, "{ \"powerLimitPercent\": 85 }");
        int lowerCase = AppSettings.Load(caseFile).Settings.PowerLimitPercent;
        File.WriteAllText(caseFile, "{ \"PowerLimitPercent\": 40 }");
        int tooLow = AppSettings.Load(caseFile).Settings.PowerLimitPercent;
        File.Delete(caseFile); File.Delete(caseFile + ".bad");
        bool bareTime = false;
        try { new AppSettings().With("Alerts.StaleAfter", "5"); } catch (ArgumentException) { bareTime = true; }
        bareTime &= new AppSettings().With("Alerts.StaleAfter", "00:00:05").Alerts.StaleAfter == TimeSpan.FromSeconds(5);
        Check("Settings: names ignore case, a limit too low goes to 50 %, a bare number isn't a time", lowerCase == 85 && tooLow == 50 && bareTime,
              $"lowercase key: {lowerCase} %; 40 % in the file: {tooLow} %; --set Alerts.StaleAfter 5 refused: {bareTime}");

        var denied = new FakeFans { Refuse = CardWrite.Denied("needs administrator rights") };
        using (var fc = denied.Make(new FanOptions { Mode = FanMode.Fixed, FixedPercent = 60 }))
        {
            for (int t = 0; t < 40; t++) denied.Tick(fc, 50);
            Check("A permission error isn't retried (it won't fix itself)", denied.Writes == 1, $"{denied.Writes} write attempt(s) in 40 s");
        }

        // A tick that throws in the app hands the fans back.
        var held = new FakeFans();
        using (var fc = held.Make(new FanOptions { Mode = FanMode.Fixed, FixedPercent = 70 }))
        {
            for (int t = 0; t < 5; t++) held.Tick(fc, 50); // ramps up from the driver's speed
            int before = held.Speed ?? 0;
            fc.ReleaseToDriver();
            Check("ReleaseToDriver gives a held speed back to the driver", before == 70 && held.Speed is null && held.Restores == 1,
                  $"{before}% -> {(held.Speed is null ? "driver" : held.Speed + "%")}");
        }
    }

    private static int SpeedChanges(IEnumerable<int> fan) => fan.Zip(fan.Skip(1)).Count(x => x.First != x.Second);
    /// <summary>Total fan movement, % summed over every change: a 10% step counts ten times a 1% one.</summary>
    private static int SpeedTravel(IEnumerable<int> fan) => fan.Zip(fan.Skip(1)).Sum(x => Math.Abs(x.First - x.Second));

    private static void SmartCheck()
    {
        // The controller's own behaviour at an 80 °C operating point (the defaults are lower now; the ceiling is off here).
        var smart = new FanOptions { Mode = FanMode.Smart, SmartStyle = SmartStyle.Target, SmartTargetHotspotC = 80, SmartTargetCoreC = 72, CeilingC = 0 };

        var steady = RunPlant(smart, _ => 300, 400);
        var tail = steady.HotspotC.Skip(240).ToList();
        double meanErr = tail.Average(h => Math.Abs(h - 80)), maxErr = tail.Max(h => Math.Abs(h - 80));
        Check("Auto (smart): steady 300 W, from 50 °C", meanErr <= 1.5 && maxErr <= 3,
              $"last 160 s: hotspot within {maxErr:F1} °C of 80 (mean {meanErr:F1}), fans {steady.FanPercent[^1]}%, " +
              $"{SpeedChanges(steady.FanPercent.Skip(240))} speed changes; {steady.Statuses[^1].Text}");

        // Holding the target at 250 W, then a heavy scene: the power term should move the fans before the heat arrives.
        var step = RunPlant(smart, t => t < 300 ? 250 : 400, 620, startC: 80);
        double peak = step.HotspotC.Skip(300).Max();
        double settled = step.HotspotC.Skip(500).Max(h => Math.Abs(h - 80));
        int fanAtStep = step.FanPercent[299], fanAfter = step.FanPercent[305];
        Check("Auto (smart): load step 250 -> 400 W while holding 80 °C", peak <= 85 && settled <= 3 && fanAfter >= fanAtStep + 10,
              $"fans {fanAtStep}% -> {fanAfter}% within 5 s of the step (power feed-forward), peak {peak:F1} °C, " +
              $"within {settled:F1} °C of 80 two minutes later");

        var drop = RunPlant(smart, t => t < 200 ? 400 : 150, 480, startC: 80);
        double dip = drop.HotspotC.Skip(200).Min();
        Check("Auto (smart): load drop 400 -> 150 W", drop.HotspotC.Skip(380).All(h => h <= 82) && dip >= 60,
              $"fans {drop.FanPercent[199]}% -> {drop.FanPercent[^1]}%, lowest {dip:F1} °C, no overshoot back above target");

        var light = RunPlant(smart, _ => 60, 300);
        Check("Auto (smart): light load stays at the driver's minimum", light.FanPercent.Skip(120).All(f => f == 30) && light.HotspotC[^1] < 80,
              $"fans {light.FanPercent[^1]}%, hotspot {light.HotspotC[^1]:F1} °C (below target, fans can't go under 30% manually)");

        var idle = RunPlant(smart with { SmartIdleStop = true }, _ => 40, 300, startC: 40);
        Check("Auto (smart) with 0 RPM: hands the fans to the driver at idle", idle.Statuses[^1].Percent is null && idle.Statuses[^1].Why == FanWhy.ZeroRpm,
              idle.Statuses[^1].Text);

        // 0 RPM at 40 °C with a driver that really stops the fans: the card warms with no airflow, Auto comes back
        // at 45 °C, cools it, and lets go again. It should cycle slowly, not chatter.
        var zero = smart with { SmartIdleStop = true, SmartIdleStopBelowC = 40 };
        var cycle = RunPlant(zero, _ => 40, 1200, startC: 38, driverSpeed: 0);
        int stops = cycle.FanPercent.Zip(cycle.FanPercent.Skip(1)).Count(x => x.First > 0 && x.Second == 0);
        double hottest = cycle.HotspotC.Max();
        Check("Auto 0 RPM below 40 °C: fans stop, return near 45 °C, and cycle slowly", stops is >= 1 and <= 10 && hottest < 48
              && cycle.FanPercent.Count(f => f == 0) > 300,
              $"{stops} stops in 20 min, {cycle.FanPercent.Count(f => f == 0)} s at 0 RPM, hottest {hottest:F1} °C");

        var desk = RunPlant(zero, _ => 40, 300, startC: 36, driverSpeed: 0,
                            activity: _ => new ActivitySample(22, 10, 0, 0, 0.10, false, "explorer"));
        Check("Auto 0 RPM also on the desktop (the card idles at ~16% power)",
              desk.Statuses[30].Activity == ActivityKind.Desktop && desk.FanPercent.Take(40).Any(f => f == 0), desk.Statuses[30].Text);
        var busy = RunPlant(zero, t => t < 100 ? 40 : 140, 200, startC: 36, driverSpeed: 0);
        Check("Auto 0 RPM ends when the load passes 30% power", busy.FanPercent.Skip(110).All(f => f >= 30), $"fans {busy.FanPercent[^1]}% at 140 W");

        var core = RunPlant(smart, _ => 300, 400, hasHotspot: false);
        double coreErr = core.HotspotC.Skip(240).Select(h => h - 7).Max(c => Math.Abs(c - 72));
        Check("Auto (smart) without a hotspot holds the core at 72 °C", coreErr <= 3 && core.Statuses[^1].Input == FanInput.Core,
              $"core within {coreErr:F1} °C of 72; {core.Statuses[^1].Text}");

        // A high activity target on the core's scale (no hotspot, no ceiling): Gaming at 100 is a core target of 92, above the
        // 88 °C core failsafe. Held 3 °C under it now: before, it reached the failsafe 12 s in 400 (at 420 W), now never.
        var hotTarget = smart with { AdaptToActivity = true, Activities = new Dictionary<ActivityKind, ActivityProfile>(FanOptions.DefaultActivities)
            { [ActivityKind.Gaming] = new(100, SmartPriority.Balanced, 5) } };
        var hotRun = RunPlant(hotTarget, _ => 420, 600, hasHotspot: false,
                              activity: _ => new ActivitySample(85, 30, 0, 0, 0.75, true, "game"));
        double hotCoreMax = hotRun.HotspotC.Skip(60).Max() - 7;
        int atFailsafe = hotRun.HotspotC.Skip(200).Count(h => h - 7 >= hotTarget.FailsafeTempC);
        Check("Auto: a core-scale target above the core failsafe is held under it (fans don't fall as it heats)",
              atFailsafe == 0, $"{atFailsafe} s at the {hotTarget.FailsafeTempC} °C core failsafe in 400; core peak {hotCoreMax:F1} °C; {hotRun.Statuses[^1].Text}");

        var quiet = RunPlant(smart with { SmartPriority = SmartPriority.Quiet }, t => 250 + 60 * Math.Sin(t / 20.0), 500);
        var tight = RunPlant(smart with { SmartPriority = SmartPriority.Tight }, t => 250 + 60 * Math.Sin(t / 20.0), 500);
        double Rms(PlantRun r) => Math.Sqrt(r.HotspotC.Skip(200).Average(h => (h - 80) * (h - 80)));
        Check("Auto (smart): Tight holds closer, Quiet changes speed less (varying load)",
              Rms(tight) < Rms(quiet) && SpeedTravel(quiet.FanPercent.Skip(200)) < SpeedTravel(tight.FanPercent.Skip(200)),
              $"RMS error Quiet {Rms(quiet):F1} / Tight {Rms(tight):F1} °C; fan movement Quiet {SpeedTravel(quiet.FanPercent.Skip(200))}% / Tight {SpeedTravel(tight.FanPercent.Skip(200))}% " +
              $"({SpeedChanges(quiet.FanPercent.Skip(200))} / {SpeedChanges(tight.FanPercent.Skip(200))} steps)");

        var bumpless = RunPlant(smart, _ => 300, 3, startC: 80, driverSpeed: 55);
        Check("Auto (smart) takes over from wherever the driver had the fans", Math.Abs(bumpless.FanPercent[0] - 55) <= 10,
              $"driver at 55% -> first write {bumpless.FanPercent[0]}%");

        var hot = RunPlant(smart, _ => 300, 3, startC: 104);
        bool failsafeHit = hot.Statuses.Any(s => s.Why == FanWhy.Failsafe) && hot.FanPercent.Contains(100);
        Check("Auto (smart): hotspot failsafe still goes straight to 100%", failsafeHit, hot.Statuses.First().Text);

        var denied = RunPlant(smart, _ => 300, 3, refuse: true);
        Check("Auto (smart) without administrator rights", denied.Statuses[^1].NeedsAdmin && denied.FanPercent.All(f => f == 30), denied.Statuses[^1].Text);

        // From a diagnostic log: taking over at idle (43 °C below target, driver at 46%) left the integral
        // pinned at +60, which would have run the fans near full speed once a game started.
        var cold = RunPlant(smart, t => t < 90 ? 30 : 330, 480, startC: 37, driverSpeed: 46);
        int reach = cold.HotspotC.FindIndex(90, h => h >= 78);
        int fanAtReach = reach >= 0 ? cold.FanPercent[reach] : -1;
        double undershoot = reach >= 0 ? cold.HotspotC.Skip(reach).Min() : double.NaN;
        double coldSettled = cold.HotspotC.Skip(380).Max(h => Math.Abs(h - 80));
        Check("Auto (smart): takes over at idle, then a game starts (no wound-up integral)",
              reach >= 0 && fanAtReach <= 75 && undershoot >= 74 && coldSettled <= 3,
              $"fans {fanAtReach}% when the hotspot first reached 78 °C (wound up would be ~90%), lowest after {undershoot:F1} °C, " +
              $"within {coldSettled:F1} °C of 80 at the end");

        // From the same log: ASUS's fan service set 0% every few seconds; never three overrides in a row.
        var fighter = new FakeFans();
        using (var fc = fighter.Make(new FanOptions { Mode = FanMode.Fixed, FixedPercent = 40, RampUpPerSecond = 0, RampDownPerSecond = 0 }))
        {
            FanStatus st = fc.Status;
            for (int i = 0; i < 12; i++)
            {
                fighter.ForeignTarget = i % 2 == 1 ? 0 : null; // every other tick another program sets 0%
                st = fighter.Tick(fc, 50);
            }
            Check("Another program changing the fans every other tick is reported", st.Why == FanWhy.ForeignWriter, st.Text);
        }

        Check("New installs default to Auto (smart) under an 80 °C ceiling",
              new FanOptions().Mode == FanMode.Smart && new FanOptions().Validate() is null && new FanOptions().CeilingC == 80
              && FanOptions.DefaultActivities.Values.All(p => p.TargetHotspotC < 80),
              $"default mode {new FanOptions().Mode}");
    }

    private static void AdaptiveCheck()
    {
        // ---- activity detection ----
        ActivityKind Feed(IEnumerable<ActivitySample> samples)
        {
            var c = new ActivityClassifier();
            var last = ActivityKind.Unknown;
            foreach (var s in samples) last = c.Update(s);
            return last;
        }
        IEnumerable<ActivitySample> Repeat(int n, Func<int, ActivitySample> f) => Enumerable.Range(0, n).Select(f);
        ActivitySample S(double gpu, double power, double dec = 0, double enc = 0, bool fs = false, string? app = null, double mem = 10) =>
            new(gpu, mem, dec, enc, power, fs, app);

        var cases = new (string Name, IEnumerable<ActivitySample> Stream, ActivityKind Expect)[]
        {
            ("idle desktop", Repeat(20, _ => S(1, 0.06)), ActivityKind.Idle),
            ("browsing", Repeat(20, i => S(12 + i % 3, 0.12)), ActivityKind.Desktop),
            ("video in a browser (decoder busy)", Repeat(20, _ => S(14, 0.14, dec: 22, app: "chrome")), ActivityKind.Video),
            ("fullscreen game", Repeat(20, i => S(72 + i % 9, 0.6 + (i % 4) * 0.06, fs: true, app: "Cyberpunk2077")), ActivityKind.Gaming),
            // That 2026-10-20 log was a video whose decoding barely showed: Video since the 1 % threshold, never Gaming.
            ("fullscreen Chrome video at 25% load, decoder at 1% (a real log): Video, not a game", Repeat(20, _ => S(25, 0.27, dec: 1, fs: true, app: "chrome")), ActivityKind.Video),
            ("YouTube in Helium (chrome.exe), decoder at 1-3% (log, 2026-10-24)", Repeat(20, i => S(15 + i % 4, 0.2, dec: 1 + i % 3, app: "chrome")), ActivityKind.Video),
            ("fullscreen msrdc (Remote Desktop / WSL window) at 30% load: not a game", Repeat(20, _ => S(30, 0.25, fs: true, app: "msrdc")), ActivityKind.Desktop),
            ("fullscreen StarCraft at 30% load is a game (\"arc\", the browser, is matched whole)", Repeat(20, _ => S(30, 0.25, fs: true, app: "StarCraft")), ActivityKind.Gaming),
            ("fullscreen Warcraft III at 30% load is a game", Repeat(20, _ => S(30, 0.25, fs: true, app: "Warcraft III")), ActivityKind.Gaming),
            ("fullscreen mpc-hc64 at 30% load: not a game (a prefix match)", Repeat(20, _ => S(30, 0.25, fs: true, app: "mpc-hc64")), ActivityKind.Desktop),
            ("a 2 s hover preview on the desktop stays Desktop", Repeat(20, i => S(15, 0.2, dec: i is 8 or 9 ? 1 : 0)), ActivityKind.Desktop),
            ("browser game: fullscreen Chrome with swinging load still counts", Repeat(20, i => S(60 + i % 9, 0.5 + (i % 4) * 0.06, fs: true, app: "chrome")), ActivityKind.Gaming),
            ("windowed game (power swings frame to frame)", Repeat(20, i => S(65 + i % 15, 0.5 + (i % 3) * 0.08, app: "eldenring")), ActivityKind.Gaming),
            // 2026-10-26: Roblox in a window at a steady ~240 W of 400 (51-83 % load) fell to Desktop 13 times.
            ("windowed game at a steady 240 W and 65% load (log, 2026-10-26)", Repeat(20, i => S(65 + i % 2, 0.60, app: "RobloxPlayerBeta")), ActivityKind.Gaming),
            ("a 3D app on the desktop at 30% load stays Desktop", Repeat(20, _ => S(30, 0.25, app: "explorer")), ActivityKind.Desktop),
            ("Blender render", Repeat(20, _ => S(97, 0.92, app: "blender")), ActivityKind.Compute),
            ("steady 99% job, not fullscreen", Repeat(20, _ => S(99, 0.95, app: "someworker")), ActivityKind.Compute),
            ("OBS encoding", Repeat(20, _ => S(30, 0.3, enc: 45, app: "explorer")), ActivityKind.Compute),
        };
        foreach (var (name, stream, expect) in cases)
        {
            var got = Feed(stream);
            Check($"Activity: {name}", got == expect, $"detected {got}");
        }

        // 120 s of YouTube in Helium recorded with nvidia-smi dmon (2026-10-24, 21:12:14-21:14:10): the decoder reads
        // whole percents, 1 % with the odd 0 %. Averaged, this flipped Video/Desktop all the time; it must stay Video.
        const string ytDecoder = "111111211111111111101111011110111111011101110101111111101100111111101110111010100011111111101111111111111111111111111111";
        int[] ytLoad = [24, 28, 29, 23, 22, 22, 23, 27, 27, 27, 27, 27, 29, 32, 23, 22, 23, 21, 20, 22, 21, 20, 19, 22, 22, 22, 30, 22, 14, 19,
                        18, 12, 12, 12, 17, 18, 18, 17, 21, 20, 22, 16, 20, 20, 20, 20, 23, 18, 21, 23, 19, 20, 19, 23, 19, 19, 19, 20, 18, 22,
                        19, 19, 18, 19, 20, 20, 19, 19, 18, 18, 18, 18, 18, 18, 26, 25, 24, 25, 22, 22, 20, 17, 28, 18, 18, 17, 17, 13, 13, 13,
                        17, 17, 17, 17, 18, 18, 17, 17, 17, 17, 17, 17, 17, 23, 24, 17, 17, 17, 17, 17, 19, 18, 19, 19, 19, 19, 19, 19, 18, 19];
        var yt = new ActivityClassifier();
        int ytChanges = 0;
        var ytPrev = ActivityKind.Unknown;
        for (int i = 0; i < ytDecoder.Length; i++)
        {
            var now = yt.Update(S(ytLoad[i], 0.2, dec: ytDecoder[i] - '0', app: "chrome"));
            if (i >= 10 && now != ytPrev) ytChanges++; // after the first 10 s, which only fill the window
            ytPrev = now;
        }
        Check("Activity: 120 s of real YouTube (decoder 1 % with 0 % dropouts) stays Video",
              yt.Current == ActivityKind.Video && ytChanges == 0, $"ended {yt.Current}, {ytChanges} changes after the first 10 s");

        // Steady playback whose decoder read 0 % for these stretches (seconds, log 2026-10-28 21:57-22:13; 17 % load and
        // 60 W throughout), with 15 s at 1 % between them. Then the video stops: 90 s at 0 %, idle load.
        int[] decoderGaps = [17, 13, 48, 20, 17, 15, 16, 16, 11, 19, 21, 39, 20, 42, 21];
        var gaps = new ActivityClassifier();
        for (int i = 0; i < 15; i++) gaps.Update(S(17, 0.17, dec: 1, app: "chrome"));
        int gapChanges = 0;
        foreach (int gap in decoderGaps)
        {
            for (int i = 0; i < gap; i++) if (gaps.Update(S(17, 0.17, dec: 0, app: "chrome")) != ActivityKind.Video) gapChanges++;
            for (int i = 0; i < 15; i++) if (gaps.Update(S(17, 0.17, dec: 1, app: "chrome")) != ActivityKind.Video) gapChanges++;
        }
        Check("Activity: video whose decoder reads 0 % for up to 48 s (real log) stays Video",
              gapChanges == 0, $"{gapChanges} seconds not Video");
        int leftAfter = 0;
        while (leftAfter < 120 && gaps.Update(S(2, 0.04, dec: 0, app: "chrome")) == ActivityKind.Video) leftAfter++;
        // The minute's hold, then the 30 s a lighter activity waits.
        Check("Activity: a stopped video leaves Video within 95 s", leftAfter <= 95 && gaps.Current != ActivityKind.Video,
              $"left after {leftAfter} s, now {gaps.Current}");

        // The hold stands in for Desktop and Idle only: a fullscreen game at 45 % load right after a video is Gaming soon.
        var afterVideo = new ActivityClassifier();
        for (int i = 0; i < 20; i++) afterVideo.Update(S(17, 0.17, dec: 1, app: "chrome"));
        int toGaming = 0;
        while (toGaming < 90 && afterVideo.Update(S(45, 0.35, dec: 0, fs: true, app: "SomeGame")) != ActivityKind.Gaming) toGaming++;
        Check("Activity: a game started right after a video is Gaming within 15 s", toGaming <= 15,
              $"Gaming after {toGaming} s, now {afterVideo.Current}");

        // ---- recognised games: on the list, in a Steam library, or in a game folder ----
        ActivityKind FeedGame(double load, string app, string? path, string[]? folders = null)
        {
            var c = new ActivityClassifier { Games = ["robloxplayerbeta.exe"], GameFolders = folders ?? [] };
            var last = ActivityKind.Unknown;
            for (int i = 0; i < 20; i++) last = c.Update(new ActivitySample(load, 5, 0, 0, load / 200, false, app, path));
            return last;
        }
        const string robloxPath = @"C:\Users\Yeti\AppData\Local\Roblox\Versions\version-9ac8595712b447a7\RobloxPlayerBeta.exe";
        const string steamPath = @"C:\Program Files (x86)\Steam\steamapps\common\Counter-Strike Global Offensive\game\bin\win64\cs2.exe";
        Check("Games: Roblox in a lobby (11% load, listed as robloxplayerbeta.exe) is Gaming",
              FeedGame(11, "RobloxPlayerBeta", robloxPath) == ActivityKind.Gaming, $"{FeedGame(11, "RobloxPlayerBeta", robloxPath)}");
        Check("Games: anything from a Steam library is Gaming, even at 12% load",
              FeedGame(12, "cs2", steamPath) == ActivityKind.Gaming, $"{FeedGame(12, "cs2", steamPath)}");
        const string wallpaperPath = @"C:\Program Files (x86)\Steam\steamapps\common\wallpaper_engine\wallpaper64.exe";
        const string wallpaperUiPath = @"C:\Program Files (x86)\Steam\steamapps\common\wallpaper_engine\bin\ui\wallpaperui.exe";
        Check("Games: Wallpaper Engine from a Steam library isn't a game (its window is the desktop), nor its settings window",
              FeedGame(12, "wallpaper64", wallpaperPath) != ActivityKind.Gaming && FeedGame(14, "wallpaperui", wallpaperUiPath) != ActivityKind.Gaming
              && ActivityClassifier.GameSource(["wallpaper64"], [], "wallpaper64", wallpaperPath) == "game list",
              $"{FeedGame(12, "wallpaper64", wallpaperPath)}; ui {FeedGame(14, "wallpaperui", wallpaperUiPath)}; listed: {ActivityClassifier.GameSource(["wallpaper64"], [], "wallpaper64", wallpaperPath)}");

        // Linux: no foreground window to ask about; a running process from a Steam library counts instead. A fake /proc with
        // command lines shaped like Steam's: its launcher (reaper) names the runtime and Proton before the game, and a Proton
        // game's own process carries a Windows-style Z:\ path. Plain processes and Proton alone aren't games.
        string fakeProc = Path.Combine(Path.GetTempPath(), $"ReTweakFakeProc-{Guid.NewGuid():N}");
        void FakeProcess(string root, int pid, params string[] args)
        {
            Directory.CreateDirectory(Path.Combine(root, pid.ToString()));
            File.WriteAllText(Path.Combine(root, pid.ToString(), "cmdline"), string.Join('\0', args) + '\0');
        }
        const string steamRoot = "/home/u/.local/share/Steam/steamapps/common";
        FakeProcess(fakeProc, 1, "/usr/lib/systemd/systemd", "--user");
        FakeProcess(fakeProc, 812, "/usr/bin/bash");
        Directory.CreateDirectory(Path.Combine(fakeProc, "self")); // not a process
        var idle = ReTweak.Core.Interop.Foreground.SteamGameLinux(fakeProc);
        FakeProcess(fakeProc, 2201, "/home/u/.local/share/Steam/ubuntu12_32/reaper", "SteamLaunch", "AppId=990080", "--",
                    $"{steamRoot}/SteamLinuxRuntime_sniper/_v2-entry-point", "--verb=waitforexitandrun", "--",
                    $"{steamRoot}/Proton 9.0 (Beta)/proton", "waitforexitandrun", $"{steamRoot}/Hogwarts Legacy/HogwartsLegacy.exe");
        FakeProcess(fakeProc, 2290, @"Z:\home\u\.local\share\Steam\steamapps\common\Hogwarts Legacy\Phoenix\Binaries\Win64\HogwartsLegacy.exe");
        var playing = ReTweak.Core.Interop.Foreground.SteamGameLinux(fakeProc);
        string protonOnly = fakeProc + "-proton";
        FakeProcess(protonOnly, 3000, $"{steamRoot}/Proton 9.0 (Beta)/files/bin/wineserver");
        var proton = ReTweak.Core.Interop.Foreground.SteamGameLinux(protonOnly);
        foreach (var dir in new[] { fakeProc, protonOnly }) Directory.Delete(dir, recursive: true);
        Check("Games (Linux): a running Steam game is found, Proton and plain processes aren't",
              idle.ProcessName is null && playing.ProcessName == "Hogwarts Legacy" && proton.ProcessName is null
              && ActivityClassifier.GameSource([], [], playing.ProcessName, playing.ProcessPath) == "Steam library",
              $"nothing running: {idle.ProcessName ?? "none"}; playing: {playing.ProcessName} ({playing.ProcessPath}); Proton alone: {proton.ProcessName ?? "none"}");
        Check("Games: a Linux Steam path counts as a Steam library",
              ActivityClassifier.GameSource([], [], "cs2", $"{steamRoot}/Counter-Strike Global Offensive/game/bin/linuxsteamrt64/cs2") == "Steam library",
              "forward slashes");
        Check("Games: an unlisted program at 11% load stays Desktop",
              FeedGame(11, "notepad", @"C:\Windows\System32\notepad.exe") == ActivityKind.Desktop, $"{FeedGame(11, "notepad", @"C:\Windows\System32\notepad.exe")}");
        if (OperatingSystem.IsWindows()) // the foreground path only exists on Windows
        {
            var inFolder = FeedGame(15, "Hellraiser", @"C:\Games\CB's Hellraiser - Revival\Binaries\Win64\Hellraiser.exe", [@"C:\Games"]);
            var nextDoor = FeedGame(15, "tool", @"C:\GamesTools\tool.exe", [@"C:\Games"]);
            Check("Games: anything run from C:\\Games is Gaming; C:\\GamesTools isn't", inFolder == ActivityKind.Gaming && nextDoor == ActivityKind.Desktop,
                  $"C:\\Games: {inFolder}, C:\\GamesTools: {nextDoor}");
            var wholeDrive = FeedGame(11, "notepad", @"C:\Windows\System32\notepad.exe", [@"C:\"]);
            Check("Games: a whole drive as a game folder doesn't make everything a game", wholeDrive == ActivityKind.Desktop, $"{wholeDrive}");
        }

        // A recognised game that's light keeps the cooler target (Desktop 40 °C), heavy it uses Gaming's (57 °C).
        var gameOpts = new FanOptions
        {
            Mode = FanMode.Smart, SmartStyle = SmartStyle.Target, Games = ["RobloxPlayerBeta"],
            Activities = new Dictionary<ActivityKind, ActivityProfile>(FanOptions.DefaultActivities)
            {
                [ActivityKind.Desktop] = new(40, SmartPriority.Balanced, 0),
                [ActivityKind.Gaming] = new(57, SmartPriority.Balanced, 5),
            },
        };
        var lobby = RunPlant(gameOpts, _ => 56, 180, activity: _ => new ActivitySample(11, 5, 0, 0, 0.14, false, "RobloxPlayerBeta", robloxPath));
        var match = RunPlant(gameOpts, _ => 200, 180, activity: _ => new ActivitySample(65, 30, 0, 0, 0.5, false, "RobloxPlayerBeta", robloxPath));
        Check("Games: a light game uses the cooler target (40 °C); a busy one Gaming's (57 °C)",
              lobby.Statuses[^1].Activity == ActivityKind.Gaming && lobby.Statuses[^1].Profile?.TargetHotspotC == 40
              && match.Statuses[^1].Activity == ActivityKind.Gaming && match.Statuses[^1].Profile?.TargetHotspotC == 57,
              $"lobby: {lobby.Statuses[^1].Text}; match: {match.Statuses[^1].Text}");

        // ...and runs like the desktop through a bump: Gaming's tighter tuning and hold took the fans 30% -> 72% at
        // 60 W (log, 2026-10-27). Same bump, listed game vs an unlisted app: the fans should match.
        var tightGame = gameOpts with { Activities = new Dictionary<ActivityKind, ActivityProfile>(gameOpts.Activities) { [ActivityKind.Gaming] = new(57, SmartPriority.Tight, 5) } };
        Func<int, double> bump = s => s is >= 60 and < 80 ? 75 : 56;
        var bumpGame = RunPlant(tightGame, bump, 180, startC: 40, activity: _ => new ActivitySample(11, 5, 0, 0, 0.14, false, "RobloxPlayerBeta", robloxPath));
        var bumpDesk = RunPlant(tightGame, bump, 180, startC: 40, activity: _ => new ActivitySample(11, 5, 0, 0, 0.14, false, "notepad", @"C:\Windows\notepad.exe"));
        Check("Games: a light game's fans follow a bump like the desktop's (not Gaming's tuning)",
              bumpGame.Statuses[^1].Activity == ActivityKind.Gaming && bumpDesk.Statuses[^1].Activity == ActivityKind.Desktop
              && bumpGame.FanPercent.Skip(30).Zip(bumpDesk.FanPercent.Skip(30)).All(p => Math.Abs(p.First - p.Second) <= 1),
              $"max fan: game {bumpGame.FanPercent.Skip(30).Max()}%, desktop {bumpDesk.FanPercent.Skip(30).Max()}%");

        // Roblox wobbling around 40 % load (83-125 W, 2026-10-27) flipped between the light (Desktop) and Gaming profiles.
        var wobbleCls = new ActivityClassifier { Games = ["RobloxPlayerBeta"] };
        int profileFlips = 0;
        bool? lastLight = null;
        for (int s = 0; s < 120; s++)
        {
            double wobbleLoad = s < 20 ? 12 : (s / 10) % 2 == 0 ? 37 : 43; // a lobby, then 10 s at 37 %, 10 s at 43 %, ...
            wobbleCls.Update(new ActivitySample(wobbleLoad, 5, 0, 0, wobbleLoad / 200, false, "RobloxPlayerBeta", robloxPath));
            if (s >= 20 && lastLight is bool was && was != wobbleCls.LightListedGame) profileFlips++;
            lastLight = wobbleCls.LightListedGame;
        }
        Check("Games: a game wobbling around 40 % load keeps one profile", profileFlips == 0, $"{profileFlips} profile switches in 100 s");

        // Roblox at 100-165 W but only 19-32 % GPU load stayed "light" on Desktop's 40 °C target, fans at 100 % (19:55).
        var powerCls = new ActivityClassifier { Games = ["RobloxPlayerBeta"] };
        for (int s = 0; s < 20; s++) powerCls.Update(new ActivitySample(12, 5, 0, 0, 0.15, false, "RobloxPlayerBeta", robloxPath));
        bool lobbyLight = powerCls.LightListedGame;
        for (int s = 0; s < 20; s++) powerCls.Update(new ActivitySample(25, 10, 0, 0, 0.38, false, "RobloxPlayerBeta", robloxPath));
        Check("Games: a game drawing a lot of power at low GPU load counts as busy (a lobby stays light)",
              lobbyLight && !powerCls.LightListedGame && powerCls.Current == ActivityKind.Gaming,
              $"lobby (12 %, 15 % of the limit) light: {lobbyLight}; 25 % load at 38 % of the limit light: {powerCls.LightListedGame}");

        // Busy scenes alternating with calm ones every 15 s (Roblox, 60 <-> 200 W, 20:00-20:09) switched profiles 7 times
        // in 9 minutes. Once busy, it should stay busy through the calm gaps, and turn light only after a quiet minute.
        var scenesCls = new ActivityClassifier { Games = ["RobloxPlayerBeta"] };
        for (int s = 0; s < 20; s++) scenesCls.Update(new ActivitySample(15, 5, 0, 0, 0.18, false, "RobloxPlayerBeta", robloxPath));
        int sceneFlips = 0;
        bool sceneWasLight = scenesCls.LightListedGame, lightDuringScenes = false;
        for (int s = 0; s < 120; s++)
        {
            bool busyScene = s % 30 < 15;
            scenesCls.Update(new ActivitySample(busyScene ? 30 : 15, 10, 0, 0, busyScene ? 0.55 : 0.18, false, "RobloxPlayerBeta", robloxPath));
            if (scenesCls.LightListedGame != sceneWasLight) sceneFlips++;
            if (s > 0 && scenesCls.LightListedGame) lightDuringScenes = true;
            sceneWasLight = scenesCls.LightListedGame;
        }
        int quietToLight = -1;
        for (int s = 0; s < 120 && quietToLight < 0; s++)
        {
            scenesCls.Update(new ActivitySample(15, 5, 0, 0, 0.18, false, "RobloxPlayerBeta", robloxPath));
            if (scenesCls.LightListedGame) quietToLight = s + 1;
        }
        int quietTotal = quietToLight + 15; // the scenes ended with a 15 s calm gap
        Check("Games: busy scenes with calm gaps stay busy; light again after a quiet minute",
              sceneFlips == 1 && !lightDuringScenes && quietTotal is >= 60 and <= 75,
              $"{sceneFlips} switch(es) in 2 min of 15 s scenes (light again during them: {lightDuringScenes}); light after {quietTotal} s of quiet");

        // A game at 99 % with another window in front (Hogwarts Legacy, 2026-10-27) turned into Compute after 15 s.
        const string hogwartsPath = @"C:\Program Files (x86)\Steam\steamapps\common\Hogwarts Legacy\Phoenix\Binaries\Win64\HogwartsLegacy.exe";
        var tabbedCls = new ActivityClassifier { Games = [] };
        for (int s = 0; s < 20; s++) tabbedCls.Update(new ActivitySample(99, 60, 0, 0, 0.88, true, "HogwartsLegacy", hogwartsPath));
        for (int s = 0; s < 60; s++) tabbedCls.Update(new ActivitySample(99, 60, 0, 0, 0.88, false, "Discord", @"C:\Users\Yeti\AppData\Local\Discord\app\Discord.exe"));
        var blender = new ActivityClassifier();
        for (int s = 0; s < 30; s++) blender.Update(new ActivitySample(99, 40, 0, 0, 0.85, false, "blender", @"C:\Program Files\Blender\blender.exe"));
        Check("Games: a game rendering behind another window stays Gaming (a render is still Compute)",
              tabbedCls.Current == ActivityKind.Gaming && blender.Current == ActivityKind.Compute,
              $"game behind Discord for 60 s: {tabbedCls.Current} ({tabbedCls.Reason}); Blender: {blender.Current}");

        // Switching to another window from a lobby: Gaming is held for a while, and must stay on the light profile.
        var awayCls = new ActivityClassifier { Games = ["RobloxPlayerBeta"] };
        for (int s = 0; s < 20; s++) awayCls.Update(new ActivitySample(15, 5, 0, 0, 0.15, false, "RobloxPlayerBeta", robloxPath));
        bool lightAway = true;
        for (int s = 0; s < 10; s++)
        {
            awayCls.Update(new ActivitySample(15, 5, 0, 0, 0.15, false, "Claude", @"C:\Program Files\Claude\Claude.exe"));
            if (awayCls.Current == ActivityKind.Gaming) lightAway &= awayCls.LightListedGame;
        }
        Check("Games: switching away from a lobby keeps the light profile while Gaming is held",
              lightAway && awayCls.Current == ActivityKind.Gaming, $"still {awayCls.Current} after 10 s away, light the whole time: {lightAway}");

        // The same game getting busy (90 -> 120 W) moves from Desktop's profile (40 °C, Balanced) to Gaming's (65 °C, Tight).
        // The lobby already ran above 40 °C at ~90 W; a target easing up from 40 °C under the new, tighter tuning met a big
        // error at once and swung the fans 55 -> 71 -> 30 % in 12 s (log, 2026-10-27).
        var busyOpts = gameOpts with
        {
            SmartInput = SmartInput.Average,
            Activities = new Dictionary<ActivityKind, ActivityProfile>(gameOpts.Activities) { [ActivityKind.Gaming] = new(65, SmartPriority.Tight, 5) },
        };
        var busy = RunPlant(busyOpts, t => t < 100 ? 90 : 120, 200, startC: 40, spreadPerWatt: 0.034, cooling: 0.5,
                            activity: t => t < 100 ? new ActivitySample(25, 5, 0, 0, 0.20, false, "RobloxPlayerBeta", robloxPath)
                                                   : new ActivitySample(60, 20, 0, 0, 0.3, false, "RobloxPlayerBeta", robloxPath));
        var afterBusy = busy.FanPercent.Skip(100).Take(60).ToList();
        // A light game drawing short power bursts (Roblox at 10-20 % load, 55 -> 100 W for a few seconds, 2026-10-27): the
        // load estimate followed each burst and swung the fans 32-71 % while the temperature moved 38.5-44 °C.
        var burstOpts = gameOpts with { SmartInput = SmartInput.Average };
        Func<int, double> bursts = t => t % 45 < 12 ? 95 : 55;
        // The RTX 5080's learned airflow table that day: steep between 55 W (-4.6) and 95 W (+13.2), as in the log.
        double[] learnedAirflow = [0, -4.612, 13.151, 3.296, 0.032, 4.195, 2.34, 28.723, 11.025, 0, 0, 0];
        var burst = RunPlant(burstOpts, bursts, 600, startC: 40, spreadPerWatt: 0.034, cooling: 0.6, airflow: learnedAirflow,
                             activity: t => new ActivitySample(15, 5, 0, 0, bursts(t) / 400, false, "RobloxPlayerBeta", robloxPath));
        var burstFans = burst.FanPercent.Skip(120).ToList();
        var burstDie = burst.HotspotC.Skip(120).ToList();
        // Following live power (before the light profiles averaged it): 312 % of fan movement, 77 changes, fans 37-65 %,
        // die 42.95 °C average, 45.03 °C peak. Much less movement at about the same temperature.
        Check("Games: a light game's power bursts don't swing the fans",
              SpeedTravel(burstFans) <= 312 * 0.6 && Math.Abs(burstDie.Average() - 42.95) <= 0.3 && burstDie.Max() <= 45.03 + 0.5,
              $"{SpeedTravel(burstFans)}% of fan movement (312% without averaging), {SpeedChanges(burstFans)} changes, fans {burstFans.Min()}-{burstFans.Max()}%, " +
              $"die {burstDie.Average():F2} °C average, {burstDie.Max():F2} °C peak");

        // Coming down afterwards is right (Gaming's target is 25 °C higher); jumping up first isn't. The old ease: 82 -> 100%.
        int busyPeak = afterBusy.Max(), busyBefore = busy.FanPercent[99], busyFall = busyPeak - afterBusy.Skip(afterBusy.IndexOf(busyPeak)).Min();
        Check("Games: getting busy doesn't spike the fans before the higher target takes over", busyPeak - busyBefore <= 10,
              $"{busyBefore}% before, peak {busyPeak}%, then down {busyFall}% towards the higher target; " +
              $"lobby {busy.HotspotC[99] - 1.33:F1} °C average against a 40 °C target");

        // A loading screen, a menu or an alt-tab in the middle of a game must not drop to Desktop or Video (37 of 63 drops
        // lasted under 15 s, log 2026-11-03); a real exit does, after a quiet minute and the 30 s a lighter activity waits.
        var cls = new ActivityClassifier();
        foreach (var s in Repeat(20, i => S(75 + i % 9, 0.62 + (i % 4) * 0.06, fs: true, app: "game"))) cls.Update(s);
        foreach (var s in Repeat(10, _ => S(8, 0.1, fs: true, app: "game"))) cls.Update(s);
        var afterLoading = cls.Current;
        foreach (var s in Repeat(20, i => S(60 + i % 7, 0.55, app: "game"))) cls.Update(s);
        foreach (var s in Repeat(40, _ => S(15, 0.12, app: "chrome"))) cls.Update(s);                // alt-tab, 40 s
        var afterAltTab = cls.Current;
        foreach (var s in Repeat(55, _ => S(6, 0.08, app: "explorer"))) cls.Update(s);
        Check("Activity: a loading screen or a 40 s alt-tab keeps Gaming; leaving the game drops it after a quiet minute",
              afterLoading == ActivityKind.Gaming && afterAltTab == ActivityKind.Gaming && cls.Current is ActivityKind.Desktop or ActivityKind.Idle,
              $"after loading screen: {afterLoading}; after a 40 s alt-tab: {afterAltTab}; after 95 s on the desktop: {cls.Current}");

        // A recognised game switches at once both ways (asked for 2026-12-13): Gaming its first second in front at lobby load,
        // still held through an alt-tab while it runs, and gone the second its process exits, the hold and the wait skipped.
        bool robloxRuns = true;
        var quick = new ActivityClassifier { Games = ["RobloxPlayerBeta"], IsRunning = pid => pid != 42 || robloxRuns };
        foreach (var s in Repeat(15, _ => S(6, 0.08, app: "explorer") with { Pid = 7 })) quick.Update(s);
        var beforeGame = quick.Current;
        var firstSecond = quick.Update(S(10, 0.1, app: "RobloxPlayerBeta") with { Pid = 42 });
        foreach (var s in Repeat(20, _ => S(60, 0.5, app: "RobloxPlayerBeta") with { Pid = 42 })) quick.Update(s);
        foreach (var s in Repeat(10, _ => S(15, 0.12, app: "chrome") with { Pid = 9 })) quick.Update(s);
        var alongside = quick.Current;
        robloxRuns = false;
        // Waits 20 s for it to reopen (Roblox restarts to join another experience), then leaves at once (asked for 2026-12-20).
        var waiting = Enumerable.Range(0, ActivityClassifier.CloseGraceSeconds).Select(_ => quick.Update(S(6, 0.08, app: "chrome") with { Pid = 9 })).ToList();
        var closed = quick.Update(S(6, 0.08, app: "chrome") with { Pid = 9 });
        Check("Activity: a recognised game is Gaming its first second in front and leaves 20 s after it closes",
              beforeGame != ActivityKind.Gaming && firstSecond == ActivityKind.Gaming && alongside == ActivityKind.Gaming
              && waiting.All(a => a == ActivityKind.Gaming) && closed != ActivityKind.Gaming && quick.ListedGame is null && quick.Reason.StartsWith("game closed"),
              $"before {beforeGame}; first second {firstSecond}; alt-tabbed 10 s {alongside}; 20 s after closing {waiting[^1]}; then {closed} ({quick.Reason})");
        // Reopened inside the 20 s (a new process): Gaming throughout, and its own close still ends it.
        var reopen = new ActivityClassifier { Games = ["RobloxPlayerBeta"], IsRunning = pid => pid != 42 };
        foreach (var s in Repeat(20, _ => S(60, 0.5, app: "RobloxPlayerBeta") with { Pid = 42 })) reopen.Update(s);
        bool newRuns = true;
        reopen.IsRunning = pid => pid != 42 && (pid != 43 || newRuns);
        var reopenGap = Enumerable.Range(0, 12).Select(_ => reopen.Update(S(6, 0.08, app: "explorer") with { Pid = 7 })).ToList();
        foreach (var s in Repeat(30, _ => S(60, 0.5, app: "RobloxPlayerBeta") with { Pid = 43 })) reopenGap.Add(reopen.Update(s));
        newRuns = false;
        var afterClose = Enumerable.Range(0, ActivityClassifier.CloseGraceSeconds + 1).Select(_ => reopen.Update(S(6, 0.08, app: "explorer") with { Pid = 7 })).ToList();
        Check("Activity: a game that reopens within 20 s (Roblox joining another experience) stays Gaming; its next close ends it",
              reopenGap.All(a => a == ActivityKind.Gaming) && afterClose[^2] == ActivityKind.Gaming && afterClose[^1] != ActivityKind.Gaming,
              $"through the gap: {string.Join(",", reopenGap.Distinct())}; after the new one closed: {afterClose[^2]} then {afterClose[^1]} ({reopen.Reason})");

        // A recognised game counts while it runs, in front or not (asked for 2026-12-13): a Steam game started behind a video
        // is Gaming its first second, stays Gaming under the video, and ends the second it closes.
        bool steamRuns = true;
        var steamGame = new RunningProcess(70, "Hades", @"D:\SteamLibrary\steamapps\common\Hades\Hades.exe");
        RunningProcess[] withGame = [new(60, "chrome", @"C:\Program Files\Google\Chrome\chrome.exe"), steamGame];
        var behind = new ActivityClassifier { IsRunning = pid => pid != 70 || steamRuns };
        foreach (var s in Repeat(15, _ => S(17, 0.17, dec: 1, app: "chrome") with { Pid = 60, Running = withGame[..1] })) behind.Update(s);
        var videoFirst = behind.Current;
        var startedBehind = behind.Update(S(20, 0.2, dec: 1, app: "chrome") with { Pid = 60, Running = withGame });
        foreach (var s in Repeat(90, _ => S(20, 0.2, dec: 1, app: "chrome") with { Pid = 60, Running = withGame })) behind.Update(s);
        var underVideo = behind.Current;
        steamRuns = false;
        foreach (var s in Repeat(ActivityClassifier.CloseGraceSeconds, _ => S(17, 0.17, dec: 1, app: "chrome") with { Pid = 60, Running = withGame[..1] })) behind.Update(s);
        var gameClosed = behind.Update(S(17, 0.17, dec: 1, app: "chrome") with { Pid = 60, Running = withGame[..1] });
        Check("Activity: a recognised game running behind another window is Gaming at once and ends when it closes",
              videoFirst == ActivityKind.Video && startedBehind == ActivityKind.Gaming && underVideo == ActivityKind.Gaming
              && behind.ListedGame is null && gameClosed != ActivityKind.Gaming && behind.Reason.StartsWith("game closed"),
              $"video {videoFirst}; game started behind it {startedBehind}; 90 s later {underVideo}; closed {gameClosed} ({behind.Reason})");

        // The same for compute and video: Blender in front is Compute its first second and ends when it closes; a browser
        // playing a video is Video once the decoder shows it (3 of 10 s) and ends when the browser closes, inside the
        // minute's video hold. A video that only stops still waits out the hold (the decoder reads 0 % mid-playback).
        bool blenderRuns = true, chromeRuns = true;
        var named = new ActivityClassifier { IsRunning = pid => pid switch { 50 => blenderRuns, 60 => chromeRuns, _ => true } };
        foreach (var s in Repeat(15, _ => S(6, 0.08, app: "explorer") with { Pid = 7 })) named.Update(s);
        var renderFirst = named.Update(S(90, 0.8, app: "blender") with { Pid = 50 });
        foreach (var s in Repeat(20, _ => S(95, 0.8, app: "blender") with { Pid = 50 })) named.Update(s);
        blenderRuns = false;
        var renderClosed = named.Update(S(6, 0.08, app: "explorer") with { Pid = 7 });
        string renderWhy = named.Reason;
        foreach (var s in Repeat(15, _ => S(6, 0.08, app: "explorer") with { Pid = 7 })) named.Update(s);
        int videoAfter = 0;
        while (videoAfter < 10 && named.Update(S(17, 0.17, dec: 1, app: "chrome") with { Pid = 60 }) != ActivityKind.Video) videoAfter++;
        foreach (var s in Repeat(20, _ => S(17, 0.17, dec: 1, app: "chrome") with { Pid = 60 })) named.Update(s);
        chromeRuns = false;
        var videoClosed = named.Update(S(6, 0.08, app: "explorer") with { Pid = 7 });
        Check("Activity: a compute program or a video in a browser switches at once and ends the second its program closes",
              renderFirst == ActivityKind.Compute && renderClosed != ActivityKind.Compute && renderWhy.StartsWith("program closed")
              && videoAfter <= 3 && videoClosed != ActivityKind.Video && named.Reason.StartsWith("player closed"),
              $"Blender's first second {renderFirst}, closed {renderClosed} ({renderWhy}); video after {videoAfter + 1} s, browser closed {videoClosed} ({named.Reason})");

        // The hold counts from when a game was last seen, not its last busy second (review, 2026-11-03): a calm 2-minute lobby
        // then an alt-tab still holds; a glance at a video during a game holds too, a minute of video is Video; a render after a
        // game is Compute in 3 s.
        var calmLobby = new ActivityClassifier { Games = ["robloxplayerbeta"] };
        foreach (var s in Repeat(120, _ => S(15, 0.15, app: "RobloxPlayerBeta"))) calmLobby.Update(s);
        foreach (var s in Repeat(40, _ => S(10, 0.1, app: "chrome"))) calmLobby.Update(s);
        var toVideo = new ActivityClassifier();
        foreach (var s in Repeat(30, _ => S(80, 0.7, fs: true, app: "game"))) toVideo.Update(s);
        foreach (var s in Repeat(20, _ => S(20, 0.35, dec: 5, app: "chrome"))) toVideo.Update(s);   // a video at 35 % power, 20 s
        var afterGlance = toVideo.Current;
        foreach (var s in Repeat(80, _ => S(20, 0.35, dec: 5, app: "chrome"))) toVideo.Update(s);   // on past the hold and the 15 s
        var toRender = new ActivityClassifier();
        foreach (var s in Repeat(30, _ => S(80, 0.7, fs: true, app: "game"))) toRender.Update(s);
        foreach (var s in Repeat(5, _ => S(97, 0.9, app: "blender"))) toRender.Update(s);
        Check("Activity hold: a calm lobby then a 40 s alt-tab holds; 20 s of video during a game holds, 100 s is Video; a render after a game is Compute in 5 s",
              calmLobby.Current == ActivityKind.Gaming && afterGlance == ActivityKind.Gaming && toVideo.Current == ActivityKind.Video
              && toRender.Current == ActivityKind.Compute,
              $"lobby then alt-tab: {calmLobby.Current}; game then 20 s of video: {afterGlance}, 100 s: {toVideo.Current}; game then render: {toRender.Current}");

        // ---- strategy per activity ----
        var auto = new FanOptions { Mode = FanMode.Smart, SmartStyle = SmartStyle.Target };
        double gTarget = FanOptions.DefaultActivities[ActivityKind.Gaming].TargetHotspotC;
        double cTarget = FanOptions.DefaultActivities[ActivityKind.Compute].TargetHotspotC;
        ActivitySample Game(int t) => S(80 + t % 7, 0.85 + (t % 3) * 0.04, fs: true, app: "game");
        var gaming = RunPlant(auto, _ => 300, 500, activity: Game);
        double gamingErr = gaming.HotspotC.Skip(350).Max(h => Math.Abs(h - gTarget));
        Check($"Auto while gaming holds the Gaming target ({gTarget:F0} °C)", gamingErr <= 2.5 && gaming.Statuses[^1].Activity == ActivityKind.Gaming,
              $"within {gamingErr:F1} °C of {gTarget:F0}; {gaming.Statuses[^1].Text}");

        // A steady game at 310 W on Tight, steering on the average (Hellraiser, 2026-10-27): the temperature's own wobble
        // moved the fans 84 times in 11 minutes. Auto should hold a speed through it at the same temperature.
        var steadyGame = auto with { SmartInput = SmartInput.Average, Activities = new Dictionary<ActivityKind, ActivityProfile>(FanOptions.DefaultActivities)
            { [ActivityKind.Gaming] = new(65, SmartPriority.Tight, 5) } };
        // Hotspot ~10 °C over the core, as measured (core 59, hotspot 69 °C), so the average reads the die - 1.95 °C.
        // Power wanders like the real game's: 310 W, standard deviation ~24 W, a few watts a second.
        var wobble = RunPlant(steadyGame, t => 310 + 25 * Math.Sin(t / 23.0) + 15 * Math.Sin(t / 5.3), 600, startC: 45, activity: Game, spreadPerWatt: 0.01, cooling: 1.6);
        var wobbleFans = wobble.FanPercent.Skip(240).ToList();
        double wobbleErr = wobble.HotspotC.Skip(240).Average(h => h - 1.95 - 65);
        // Without the hold (OutputHoldPercent 0) this run made 82 changes, fans 38-54%, -4.4 °C: fewer changes, same temperature.
        Check("Auto holds a speed through the temperature's wobble at a steady game load",
              SpeedChanges(wobbleFans) <= 25 && Math.Abs(wobbleErr - -4.4) <= 0.5,
              $"{SpeedChanges(wobbleFans)} speed changes in {wobbleFans.Count} s, fans {wobbleFans.Min()}-{wobbleFans.Max()}%, " +
              $"average {wobbleErr:+0.0;-0.0} °C from target");

        // ...and just under full speed (weaker cooling, ~96% needed), where holding the capped speed kept the fans at 100%
        // for 5 minutes under target (Hellraiser, 2026-10-27). The hold mustn't make it louder on average.
        var nearFull = RunPlant(steadyGame, t => 310 + 25 * Math.Sin(t / 23.0) + 15 * Math.Sin(t / 5.3), 600, startC: 45, activity: Game,
                                spreadPerWatt: 0.01, cooling: 0.665);
        var nearFans = nearFull.FanPercent.Skip(240).ToList();
        double nearErr = nearFull.HotspotC.Skip(240).Average(h => h - 1.95 - 65);
        // Without the hold: fans averaged 94.5%, 159 s at 100%, 82 changes, +0.2 °C.
        Check("...and holding just under full speed doesn't keep the fans at 100%",
              nearFans.Average() <= 95 && SpeedChanges(nearFans) <= 41 && Math.Abs(nearErr) <= 1,
              $"fans averaged {nearFans.Average():F1}%, {nearFans.Count(f => f >= 100)} s at 100%, {SpeedChanges(nearFans)} changes, {nearErr:+0.0;-0.0} °C from target");

        // Same game, but the hotspot runs ~30 °C over the core, so it rides the 80 °C ceiling with the fans mid-range.
        // The ceiling squeezed the whole target-to-failsafe span into its 3 °C band (~47% fan per °C on Tight) and read
        // the raw hotspot, whose noise swung the fans 48 -> 98% within seconds: 297 changes, 44-100%. The hotspot here
        // also follows the power wave by ~±3 °C, so the fans must follow it; the check is that the noise no longer does.
        var atCeiling = RunPlant(steadyGame, t => 310 + 25 * Math.Sin(t / 23.0) + 15 * Math.Sin(t / 5.3), 600, startC: 45, activity: Game,
                                 spreadPerWatt: 0.075, cooling: 1.6);
        var ceilFans = atCeiling.FanPercent.Skip(240).ToList();
        double ceilHot = atCeiling.HotspotC.Skip(240).Select((h, k) => h + 0.075 * (310 + 25 * Math.Sin((k + 240) / 23.0) + 15 * Math.Sin((k + 240) / 5.3))).Average();
        Check("Auto holds the hotspot under the ceiling without chasing its noise",
              SpeedChanges(ceilFans) <= 150 && ceilHot <= 80,
              $"{SpeedChanges(ceilFans)} speed changes in {ceilFans.Count} s, fans {ceilFans.Min()}-{ceilFans.Max()}%, hotspot averaged {ceilHot:F1} °C (ceiling 80)");

        // A game at ~320 W with short dips to ~210 W (menus, lighter scenes), as in a real log where Auto then
        // swung the fans 100% → 52% → 100%. The hotspot follows the power at once (die spread), so each dip reads
        // as "well below target". The fans should ride through dips shorter than the hold.
        var dipping = auto with { Activities = new Dictionary<ActivityKind, ActivityProfile>(FanOptions.DefaultActivities)
            { [ActivityKind.Gaming] = new(72, SmartPriority.Balanced, 5) } }; // reachable, so the fans work mid-range
        double DipWatts(int t) => t >= 200 && t % 40 is >= 30 and < 36 ? 210 : 320;
        var dips = RunPlant(dipping, DipWatts, 600, startC: 45, activity: Game, spreadPerWatt: 0.075, cooling: 1.6);
        var steadyPart = dips.FanPercent.Skip(240).ToList();
        int dipLow = steadyPart.Min(), dipHigh = steadyPart.Max();
        Check("Auto in a game with short load dips keeps the fans steady (no 100 → 50 % swings)", dipHigh - dipLow <= 22,
              $"fans {dipLow}-{dipHigh}% after warm-up, {SpeedChanges(steadyPart)} changes in {steadyPart.Count} s");
        var dipsAvg = RunPlant(dipping with { SmartInput = SmartInput.Average, Activities = new Dictionary<ActivityKind, ActivityProfile>(FanOptions.DefaultActivities)
            { [ActivityKind.Gaming] = new(57, SmartPriority.Balanced, 5) } }, DipWatts, 600, startC: 45, activity: Game, spreadPerWatt: 0.075, cooling: 1.6);
        var avgPart = dipsAvg.FanPercent.Skip(240).ToList();
        Check("...and the same holding the average of core and hotspot", avgPart.Max() - avgPart.Min() <= 22 && SpeedChanges(avgPart) <= SpeedChanges(steadyPart),
              $"fans {avgPart.Min()}-{avgPart.Max()}%, {SpeedChanges(avgPart)} changes (hotspot: {SpeedChanges(steadyPart)})");

        // Holding the average, a cool core can't hide a hot hotspot: the ceiling still watches the hotspot itself.
        var hidden = new FakeFans();
        using (var fc = hidden.Make(auto with { SmartInput = SmartInput.Average, AdaptToActivity = false, SmartTargetHotspotC = 70 }, range: (30, 100)))
        {
            FanStatus st = default!;
            for (int t = 0; t < 15; t++) { hidden.Now += TimeSpan.FromSeconds(1); st = fc.Tick(new FanTemps(50, 82, 40, 83, 0.8)); }
            Check("Averaging: a hotspot over the ceiling still drives the fans (average 66 °C, under target)",
                  hidden.Speed == 100 && st.Steering == "hotspot ceiling", $"{hidden.Speed}%, steering {st.Steering}: {st.Text}");
        }
        // The deep kind from the same log: a 5 s loading screen at ~50 W in the middle of a ~310 W game.
        double SceneWatts(int t) => t >= 200 && t % 60 is >= 50 and < 55 ? 50 : 310;
        var scenes = RunPlant(dipping, SceneWatts, 600, startC: 45, activity: Game, spreadPerWatt: 0.075, cooling: 1.6);
        int worstDip = Enumerable.Range(240, 340).Where(t => t % 60 == 49).Max(t => scenes.FanPercent[t] - scenes.FanPercent.Skip(t).Take(12).Min());
        Check("...and a 5 s loading screen (50 W) barely moves them", worstDip <= 10, $"largest drop during a loading screen: {worstDip}%");

        var quit = RunPlant(dipping, t => t < 300 ? 320 : 40, 420, startC: 45, activity: t => t < 300 ? Game(t) : S(3, 0.1),
                            spreadPerWatt: 0.075, cooling: 1.6);
        int fanAtQuit = quit.FanPercent[299];
        int slowedAt = Enumerable.Range(300, 120).FirstOrDefault(t => quit.FanPercent[t] < fanAtQuit - 5, -1);
        Check("...but still slows down soon after the game ends", slowedAt is > 300 and <= 330,
              $"fans {fanAtQuit}% at the end of the game, slowing from {slowedAt - 300} s after, {quit.FanPercent[^1]}% at 2 min");

        // Activity switches (logs, 2026-10-21): at a game's start the first seconds still used the Desktop target, the
        // fans jumped, then dipped 97% -> 80% when the higher Gaming target arrived; after quitting, the Idle target
        // made them spike 42% -> 87% while the card cooled.
        // The user's own Auto: holding the core/hotspot average, a big jump between Desktop and Gaming targets.
        var mine = auto with { SmartInput = SmartInput.Average, Activities = new Dictionary<ActivityKind, ActivityProfile>(FanOptions.DefaultActivities)
        {
            [ActivityKind.Idle] = new(38, SmartPriority.Tight, 0), [ActivityKind.Desktop] = new(43, SmartPriority.Tight, 3),
            [ActivityKind.Gaming] = new(57, SmartPriority.Balanced, 5),
        } };
        var session = RunPlant(mine, t => t is >= 100 and < 400 ? 320 : 40, 520, startC: 40,
                               activity: t => t is >= 100 and < 400 ? Game(t) : S(12, 0.1), spreadPerWatt: 0.075, cooling: 1.6);
        int startPeak = session.FanPercent.Skip(100).Take(15).Max();
        int startDip = startPeak - session.FanPercent.Skip(100 + session.FanPercent.Skip(100).Take(15).ToList().IndexOf(startPeak)).Take(30).Min();
        int atQuit = session.FanPercent[405], afterQuitPeak = session.FanPercent.Skip(406).Take(60).Max();
        Check("Auto: no dip as a game starts, no spike after it ends (activity switches move the target gently)",
              startDip <= 10 && afterQuitPeak <= atQuit + 5,
              $"start: peak {startPeak}%, then down {startDip}%; end: {atQuit}% 5 s after, highest {afterQuitPeak}% in the next minute");

        var render = RunPlant(auto, _ => 320, 500, activity: _ => S(97, 0.95, app: "blender"));
        double renderErr = render.HotspotC.Skip(350).Max(h => Math.Abs(h - cTarget));
        Check($"Auto during a render holds the Compute target ({cTarget:F0} °C)", renderErr <= 2.5 && render.Statuses[^1].Activity == ActivityKind.Compute,
              $"within {renderErr:F1} °C of {cTarget:F0}; {render.Statuses[^1].Text}");

        // The ceiling: a heavy load whose swings would otherwise carry the hotspot over it.
        var tight = auto with { CeilingC = 75 };
        var heavy = RunPlant(tight, t => 360 + 50 * Math.Sin(t / 9.0), 600, startC: 60, activity: Game);
        double heavyPeak = heavy.HotspotC.Skip(150).Max();
        Check("Auto keeps the hotspot under a 75 °C ceiling through load spikes", heavyPeak < 75,
              $"peak {heavyPeak:F1} °C, fans up to {heavy.FanPercent.Skip(150).Max()}%");
        var tooMuch = RunPlant(tight, _ => 560, 400, startC: 70, activity: Game, peakSpread: 6);
        int flips = tooMuch.Statuses.Skip(100).Zip(tooMuch.Statuses.Skip(101)).Count(x => x.First.Severity != x.Second.Severity);
        Check("Auto says so (steadily) when even full fans can't hold the ceiling",
              tooMuch.Statuses[^1].Why == FanWhy.Ceiling && tooMuch.Statuses[^1].Severity == AlertSeverity.Warning && flips == 0,
              $"{tooMuch.HotspotC[^1]:F1} °C at {tooMuch.FanPercent[^1]}%, warning flickered {flips} times: {tooMuch.Statuses[^1].Text}");

        // From the game log (2026-10-20): Gaming near both its target and the ceiling, with the 1 s peak jumping
        // several degrees. Steering the ceiling on that peak made the fans hunt 67-96%.
        var near = RunPlant(auto with { CeilingC = 75 }, _ => 310, 500, startC: 68, activity: Game, peakSpread: 6);
        var held = near.FanPercent.Skip(300).ToList();
        Check("Auto doesn't hunt near the ceiling when the hotspot peak is jumpy",
              held.Max() - held.Min() <= 15 && near.HotspotC.Skip(300).Max() < 75,
              $"fans {held.Min()}-{held.Max()}% over the last 200 s (game log before the fix: 67-96%), hotspot peak {near.HotspotC.Skip(300).Max():F1} °C");

        // ---- every sensor votes: hot memory chips take over while the hotspot looks fine ----
        double? HotChips(int t, double hotC, int fan) => 70 + t * 0.12 - (fan - 30) * 0.25; // VRAM heating faster than the airflow keeps up
        var withChips = RunPlant(auto, _ => 160, 240, startC: 55, activity: Game, memoryChips: HotChips);
        var withoutChips = RunPlant(auto, _ => 160, 240, startC: 55, activity: Game);
        bool chipsSteer = withChips.Statuses.Skip(120).Any(s => s.Steering == "memory chips");
        Check("Auto: memory chips near their limit speed the fans up even with a cool hotspot",
              chipsSteer && withChips.FanPercent[^1] > withoutChips.FanPercent[^1] + 5,
              $"fans {withChips.FanPercent[^1]}% with the chip reading vs {withoutChips.FanPercent[^1]}% without; " +
              $"steering: {withChips.Statuses[^1].Steering}; {withChips.Statuses[^1].Text}");

        // ---- look-ahead: a power ramp starts the fans before the heat arrives ----
        // Holding the Gaming target at 220 W, then a heavy scene arriving within 4 s (to 340 W).
        Func<int, double> ramp = t => t < 300 ? 220 : Math.Min(340, 220 + (t - 300) * 30);
        var lead = RunPlant(auto, ramp, 420, startC: gTarget, activity: Game);
        var noLead = RunPlant(auto with { Activities = new Dictionary<ActivityKind, ActivityProfile>(FanOptions.DefaultActivities)
                               { [ActivityKind.Gaming] = FanOptions.DefaultActivities[ActivityKind.Gaming] with { LeadSeconds = 0 } } },
                           ramp, 420, startC: gTarget, activity: Game); // same tuning, only the look-ahead off
        Check("Auto: 5 s look-ahead on a rising load moves the fans earlier (peak no worse)",
              lead.FanPercent[305] > noLead.FanPercent[305] && lead.HotspotC.Skip(300).Max() <= noLead.HotspotC.Skip(300).Max() + 0.1,
              $"fans 5 s into the ramp: {lead.FanPercent[305]}% vs {noLead.FanPercent[305]}% without look-ahead; " +
              $"peak {lead.HotspotC.Skip(300).Max():F1} vs {noLead.HotspotC.Skip(300).Max():F1} °C");

        // ---- learning: a second session at the same load settles faster ----
        // A card whose airflow differs from the built-in estimate. Learn at 250 W, then compare a fresh
        // controller and a learned one when the load jumps from 120 W to 250 W.
        var first = RunPlant(auto, _ => 250, 900, startC: 55, activity: Game, cooling: 0.8);
        Func<int, double> jump = t => t < 200 ? 120 : 250;
        var fresh = RunPlant(auto, jump, 400, startC: 50, activity: Game, cooling: 0.8);
        var learned = RunPlant(auto, jump, 400, startC: 50, activity: Game, cooling: 0.8, airflow: first.Airflow);
        double Worst(PlantRun r) => r.HotspotC.Skip(200).Max(h => Math.Abs(h - gTarget));
        Check("Auto learns this card's airflow: a load jump at a learned power level is handled better",
              first.Airflow.Any(c => Math.Abs(c) >= 1) && Worst(learned) <= Worst(fresh) + 0.05,
              $"learned corrections {string.Join(" ", first.Airflow.Select(c => c.ToString("+0;-0;0")))}; " +
              $"worst miss after the jump: {Worst(fresh):F1} °C fresh, {Worst(learned):F1} °C with what it learned");

        // ---- learned thermal model ----
        // The plant settles at 30 + W / (2 + 10·fan) °C. Learn it in a game whose power wanders, then compare the fan the
        // model would pick for a target with the plant's own answer.
        double Wander(int t) => 300 + 50 * Math.Sin(t / 37.0) + 20 * Math.Sin(t / 7.1);
        static double TrueFan(double watts, double c) => (watts / (c - 30) - 2) / 10 * 100;
        var learnRun = RunPlant(auto with { SmartLearnedModel = true }, Wander, 900, startC: 45, activity: Game);
        var model = learnRun.Thermal!;
        var picks = new[] { (300.0, gTarget), (250.0, gTarget), (340.0, gTarget), (300.0, gTarget - 8) }
            .Select(x => (x.Item1, x.Item2, Want: TrueFan(x.Item1, x.Item2), Got: model.FanFor(x.Item1 / 400, x.Item2))).ToList();
        // Measured: within 3.6 % at all four, the last at a target it never ran at. The five-coefficient fit gave the fan
        // the wrong sign here and answered nothing.
        Check("Learned thermal model: after 15 min of a game it knows the fan the card needs, at other loads and targets too (±5 %)",
              picks.All(p => p.Got is double g && Math.Abs(g - p.Want) <= 5),
              string.Join(" | ", picks.Select(p => $"{p.Item1:F0} W @ {p.Item2:F0} °C: needs {p.Want:F1}%, model {p.Got:F1}%")) +
              $" ({model.Samples} readings, room {model.RoomC:F1} °C)");

        // Learning at 0 RPM: 10 minutes of a game (fans running), then 25 at the desktop on 30 W with the fans stopped. The plant
        // settles at 30 + 30 / 2 = 45 °C with no fan; the model only knows its "no fan" end from those stopped minutes.
        var stopOpts = auto with { SmartLearnedModel = true, SmartIdleStop = true, SmartIdleStopBelowC = 50 };
        Func<int, ActivitySample> gameThenDesk = t => t < 600 ? Game(t) : S(5, 0.075);
        double Watts(int t) => t < 600 ? Wander(t) : 30;
        var withStops = RunPlant(stopOpts, Watts, 2100, startC: 45, driverSpeed: 0, activity: gameThenDesk);
        var withoutStops = RunPlant(stopOpts, Watts, 2100, startC: 45, driverSpeed: 0, activity: gameThenDesk, reportStopped: false);
        double? Still(PlantRun r) => r.Thermal!.SteadyC(30 / 400.0, 0);
        // Measured: 45.4 °C from 2,098 readings with the stopped minutes, 44.4 °C from 618 without. This ideal plant is close
        // either way; the real card read 3-5 °C too cool at light load, which only its own logs can confirm.
        Check("Learned thermal model: it learns at 0 RPM (fans known stopped), and not while the driver has them at an unknown speed",
              withStops.FanPercent[^1] == 0 && withStops.Thermal!.Samples > withoutStops.Thermal!.Samples + 1000
              && withoutStops.Thermal.Samples < 700 && Still(withStops) is double noFanC && Math.Abs(noFanC - 45) <= 1,
              $"with the stopped minutes: {Still(withStops):F1} °C at no fan ({withStops.Thermal!.Samples} readings); " +
              $"without: {Still(withoutStops):F1} °C ({withoutStops.Thermal!.Samples}); true 45.0 °C");

        // "Stopped" needs both readings: 0 RPM with the driver at 30 % is a broken tach, not stopped fans.
        GpuSnapshot Fans(uint[] percents, uint[] rpms) => new(DateTime.Now, new GpuInfo(0, "test", 1, 0x2C02, 0x1043, 0x89DE), null, null, null, null, null,
                                                              40, 400, percents, null, null, null, FanRpms: rpms);
        bool stopped = FanTemps.From(Fans([0, 0], [0, 0]), ReTweak.Core.Interop.ForegroundApp.None).FansStopped;
        bool brokenTach = FanTemps.From(Fans([30, 30], [0, 0]), ReTweak.Core.Interop.ForegroundApp.None).FansStopped;
        Check("Fans count as stopped only when RPM and the driver's % both say 0", stopped && !brokenTach,
              $"0 RPM at 0 %: {stopped}; 0 RPM at 30 % (broken tach): {brokenTach}");

        // Five minutes in Fixed at 30 % while a 280 W load heats the card (~11 °C), then back to Auto: the model must not read
        // the whole warm-up as one second's change. Same seed, so the first 900 s match learnRun exactly.
        var detour = RunPlant(auto with { SmartLearnedModel = true, FixedPercent = 30 }, t => t < 900 ? Wander(t) : 280, 1202, startC: 45,
                              activity: Game, mode: t => t is >= 900 and < 1200 ? FanMode.Fixed : FanMode.Smart);
        double before = model.FanFor(0.75, gTarget) ?? double.NaN, after = detour.Thermal!.FanFor(0.75, gTarget) ?? double.NaN;
        Check("Learned thermal model: a spell in another mode doesn't teach it a fake jump",
              Math.Abs(after - before) <= 2, $"fan for {gTarget:F0} °C at 300 W: {before:F1}% before, {after:F1}% after 5 min in Fixed");

        // Saved between sessions: a reloaded model answers exactly as before (through JSON, as thermal.json stores it), and
        // a damaged save (NaN) is ignored rather than steering the fans.
        var saved = System.Text.Json.JsonSerializer.Deserialize<ThermalModelState>(System.Text.Json.JsonSerializer.Serialize(model.State));
        var reloaded = new ThermalModel();
        reloaded.Load(saved);
        var damaged = new ThermalModel();
        damaged.Load(saved! with { Parameters = [double.NaN, 0.01, 0.05] });
        Check("Learned thermal model: saved and reloaded it answers the same; a damaged save is ignored",
              reloaded.Trusted && reloaded.FanFor(0.75, gTarget) == model.FanFor(0.75, gTarget) && reloaded.RoomC == model.RoomC
              && damaged.Samples == 0 && !damaged.Trusted,
              $"reloaded: {reloaded.FanFor(0.75, gTarget):F2}% vs {model.FanFor(0.75, gTarget):F2}%, {reloaded.Samples} readings; damaged: {damaged.Samples} readings");

        // Reset (Settings → Auto): a learned model, table and correction are forgotten; the model isn't trusted again until it
        // has relearned (3 minutes), and a reset model learns like a new one.
        var resetFans = new FakeFans();
        using var resetFc = resetFans.Make(auto with { SmartLearnedModel = true });
        resetFc.Thermal.Load(saved);
        resetFc.Airflow.Learn(0.5, 10);
        resetFc.Residual.Learn(0.5, -10);
        bool learnedBefore = resetFc.Thermal.Trusted && resetFc.Airflow.Corrections.Any(c => c != 0);
        resetFc.ResetLearning();
        bool forgotten = !resetFc.Thermal.Trusted && resetFc.Thermal.Samples == 0 && resetFc.Thermal.FanFor(0.75, gTarget) is null
                         && resetFc.Airflow.Corrections.All(c => c == 0) && resetFc.Residual.Corrections.All(c => c == 0);
        // Hot, over target, fans driven: a reset mid-run doesn't step them down (the bumpless start holds the output) and the
        // old integral isn't learned into the cleared table.
        var hotFans = new FakeFans();
        using var hotFc = hotFans.Make(auto, range: (30, 100));
        hotFc.Airflow.Learn(0.75, 25);
        FanTemps Hot() => new(62, 70, null, 70, 0.75);   // on target: the output is the learned estimate
        for (int t = 0; t < 120; t++) { hotFans.Now += TimeSpan.FromSeconds(1); hotFc.Tick(Hot()); }
        int beforeReset = hotFans.Speed ?? -1;
        hotFc.ResetLearning();
        hotFans.Now += TimeSpan.FromSeconds(1);
        hotFc.Tick(Hot());
        int afterReset = hotFans.Speed ?? -1;
        for (int t = 0; t < 30; t++) { hotFans.Now += TimeSpan.FromSeconds(1); hotFc.Tick(Hot()); }
        bool noStep = Math.Abs(afterReset - beforeReset) <= 2 && hotFans.Speed >= beforeReset - 2;
        Check("Reset what Auto learned: the table, the model and its correction are forgotten; the model starts over; hot fans don't step down",
              learnedBefore && forgotten && noStep,
              $"learned before: {learnedBefore}; forgotten: {forgotten} ({resetFc.Thermal.Samples} readings); " +
              $"hot: {beforeReset}% before, {afterReset}% the tick after, {hotFans.Speed}% 30 s later");

        var acc = new ModelAccuracy();
        for (int i = 0; i < 4; i++) acc.Add(66, 65, 66);           // reads 1 °C warm
        acc.Add(60, 50, 58);                                       // climbing 8 °C above its average: left out
        acc.Add(null, 65, 66);                                     // no prediction: left out
        bool notYet = acc.MeanAbsC is null;
        acc.Add(63, 65, 65.5);                                     // reads 2 °C cool
        for (int i = 0; i < ModelAccuracy.Minutes; i++) acc.Add(65.5, 65, 65); // 30 newer minutes push the first five out
        Check("Model accuracy: steady minutes only, needs 5, keeps the last 30",
              notYet && acc.Count == ModelAccuracy.Minutes && acc.MeanAbsC == 0.5 && acc.BiasC == 0.5,
              $"after 4: {(notYet ? "none" : "shown")}; after 35: {acc.Count} minutes, off by {acc.MeanAbsC} °C, bias {acc.BiasC}");

        // A game at 75 °C for 15 minutes, then a render with a 62 °C target at the same power: the table learned the
        // game's fan, the model knows the fan for any target.
        var twoTargets = auto with { Activities = new Dictionary<ActivityKind, ActivityProfile>(FanOptions.DefaultActivities)
            { [ActivityKind.Gaming] = new(75, SmartPriority.Balanced, 5), [ActivityKind.Compute] = new(62, SmartPriority.Balanced, 3) } };
        Func<int, ActivitySample> gameThenRender = t => t < 900 ? Game(t) : S(97, 0.95, app: "blender");
        var withTable = RunPlant(twoTargets, Wander, 1200, startC: 45, activity: gameThenRender, fanCurve: ThermalModel.FanExponent);
        var withModel = RunPlant(twoTargets with { SmartLearnedModel = true }, Wander, 1200, startC: 45, activity: gameThenRender, fanCurve: ThermalModel.FanExponent);
        double GameMiss(PlantRun r) => r.HotspotC.Skip(300).Take(600).Average(h => Math.Abs(h - 75));
        int GameChanges(PlantRun r) => SpeedChanges(r.FanPercent.Skip(300).Take(600).ToList());
        double RenderMiss(PlantRun r) => r.HotspotC.Skip(930).Average(h => Math.Abs(h - 62));
        // Measured: game 5.35 -> 2.43 °C average miss at 36 -> 37 changes; render 1.61 -> 1.48 °C. With the model correction
        // (2026-11-03): 5.35 -> 1.71 °C at 36 -> 40 changes; render 1.61 -> 1.52 °C. The worst miss right after
        // the switch is higher with the model (3.9 -> 5.9 °C) because the game ended ~3.5 °C closer to its 75 °C target, so
        // there's more to cool: the table over-cooled the game. A faster ease after the switch undershot instead (see FanController).
        Check("Learned thermal model: a game holds its target much closer, with no more fan changes, and the next target no worse",
              GameMiss(withModel) <= GameMiss(withTable) - 2 && GameChanges(withModel) <= GameChanges(withTable) + 4
              && RenderMiss(withModel) <= RenderMiss(withTable) + 0.1,
              $"game: {GameMiss(withTable):F2} -> {GameMiss(withModel):F2} °C average miss, {GameChanges(withTable)} -> {GameChanges(withModel)} changes; " +
              $"render: {RenderMiss(withTable):F2} -> {RenderMiss(withModel):F2} °C (table -> model)");

        // A bursty game, as in the logs (power alternating ~120 and ~330 W every 15 s) on a card a linear model can't fit
        // everywhere: the model reads warm at gaming power, as the real one does, so its fan estimate runs high. Without the
        // correction the fans sit pinned at their floor and jump whenever the temperature reaches the target.
        Func<int, double> gameBursts = t => (t / 15) % 2 == 0 ? 120 : 330;
        int Spikes(List<int> f) => Enumerable.Range(10, f.Count - 10).Count(i => f[i] - f.Skip(i - 10).Take(10).Min() >= 20);
        var noFix = RunPlant(twoTargets with { SmartLearnedModel = true }, gameBursts, 3600, startC: 45, activity: Game, convection: 1.4, residual: false, fanCurve: ThermalModel.FanExponent);
        var withFix = RunPlant(twoTargets with { SmartLearnedModel = true }, gameBursts, 3600, startC: 45, activity: Game, convection: 1.4, fanCurve: ThermalModel.FanExponent);
        string Burst(PlantRun r) => $"{Spikes(r.FanPercent.Skip(1800).ToList())} spikes, {SpeedTravel(r.FanPercent.Skip(1800))}% movement, " +
                                    $"fans {r.FanPercent.Skip(1800).Average():F0}% average, {r.HotspotC.Skip(1800).Average(h => Math.Abs(h - 75)):F2} °C miss, " +
                                    $"peak {r.HotspotC.Skip(1800).Max():F1} °C";
        // Measured: fans 54 -> 38 % average, miss 12.54 -> 6.26 °C, movement 2857 -> 1889 %, peak 68.2 -> 76.4 °C (target 75);
        // ticks 20 %+ over the last 10 s: 71 -> 79.
        // With the fan curve, on a card it fits (2026-11-05): fans 45 -> 36 %, miss 10.60 -> 4.63 °C, movement 2999 -> 1366 %,
        // spikes 213 -> 0, peak 70.5 -> 77.3 °C: about 1 °C more peak than before, hence 78 here (it was 77).
        static double Avg(PlantRun r) => r.FanPercent.Skip(1800).Average();
        static double Miss(PlantRun r) => r.HotspotC.Skip(1800).Average(h => Math.Abs(h - 75));
        Check("Model correction: a model that reads warm on a bursty game is corrected (less fan, closer to target, no overshoot)",
              Avg(withFix) <= Avg(noFix) - 8 && Miss(withFix) <= Miss(noFix) - 3 && SpeedTravel(withFix.FanPercent.Skip(1800)) <= SpeedTravel(noFix.FanPercent.Skip(1800))
              && Spikes(withFix.FanPercent.Skip(1800).ToList()) <= Spikes(noFix.FanPercent.Skip(1800).ToList()) * 1.25
              && withFix.HotspotC.Skip(1800).Max() <= 78,
              $"without: {Burst(noFix)} | with: {Burst(withFix)}");

        // The fixed fan curve can be wrong for a card: on one whose fans cool in plain proportion it must still beat the
        // table and stay near its target, with the correction taking up the difference.
        var linearTable = RunPlant(twoTargets, Wander, 1200, startC: 45, activity: gameThenRender);
        var linearModel = RunPlant(twoTargets with { SmartLearnedModel = true }, Wander, 1200, startC: 45, activity: gameThenRender);
        var linearBursts = RunPlant(twoTargets with { SmartLearnedModel = true }, gameBursts, 3600, startC: 45, activity: Game, convection: 1.4);
        Check("Learned thermal model: on a card its fan curve doesn't fit it still beats the table and peaks within 3 °C of target",
              GameMiss(linearModel) <= GameMiss(linearTable) - 2 && linearBursts.HotspotC.Skip(1800).Max() <= 78,
              $"game: {GameMiss(linearTable):F2} -> {GameMiss(linearModel):F2} °C average miss; bursts: {Burst(linearBursts)}");

        // A model saved with the old formula is ignored, not misread: its g1 means something else.
        var oldFormula = new ThermalModel();
        oldFormula.Load(System.Text.Json.JsonSerializer.Deserialize<ThermalModelState>(
            """{"Parameters":[3.3,0.03,0.05],"Covariance":[1,0,0,0,1,0,0,0,1],"RoomC":31,"Samples":47531}""")); // as thermal.json stored it
        var noFan = new ThermalModel();
        noFan.Load(model.State);
        Check("Learned thermal model: a save from another fan curve is ignored; passive cooling alone asks for no fan, not NaN",
              oldFormula.Samples == 0 && !oldFormula.Trusted && noFan.FanFor(0.01, gTarget) == 0,
              $"old save: {oldFormula.Samples} readings; fan at 1 % power: {noFan.FanFor(0.01, gTarget):F1}%");

        // ---- without load readings Auto behaves exactly as before ----
        var plain = RunPlant(auto, _ => 300, 400);
        Check($"Auto without activity readings keeps the general {auto.SmartTargetHotspotC:F0} °C target",
              plain.HotspotC.Skip(240).Max(h => Math.Abs(h - auto.SmartTargetHotspotC)) <= 3 &&
              plain.Statuses[^1].Activity == ActivityKind.Unknown, plain.Statuses[^1].Text);
    }

    /// <summary>The Linux hotspot reader against a fake sysfs GPU folder: a resource0 file with known registers.</summary>
    private static void LinuxHotspotCheck()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip("Linux hotspot reader", "Linux only");
            return;
        }
        string dir = Path.Combine(Path.GetTempPath(), $"retweak-bar0-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "vendor"), "0x10de\n");
            double[] temps = [41.5, 44.25, 39.0, 47.75, 47.75, 45.0];
            using (var f = new FileStream(Path.Combine(dir, "resource0"), FileMode.CreateNew))
            {
                f.SetLength(0xAD1000); // sparse; the registers sit at 0xAD0A90 like on the card
                f.Position = 0xAD0A90;
                using var w = new BinaryWriter(f);
                foreach (double t in temps) w.Write((1u << 30) | (uint)(t * 256));
            }
            string noModule = Path.Combine(dir, "no-module");
            using (var reader = NvidiaHotspot.TryCreateLinux(dir, noModule, out var state, out string why))
            {
                var got = reader?.Read();
                bool same = got is { Length: 6 } && got.Zip(temps).All(p => p.First == p.Second);
                Check("Linux hotspot: reads the six registers from resource0", same && state == HotspotAvailability.Available,
                      got is null ? why : string.Join(", ", got));
                Check("Linux hotspot: no memory chips without PawnIO", reader?.ReadMemoryChips() is null, "");
            }

            // The kernel module's file, in the module's format; it wins over the mapping.
            string moduleFile = Path.Combine(dir, "channels");
            File.WriteAllText(moduleFile, string.Join(' ', temps.Select(t => ((1u << 30) | (uint)(t * 256)).ToString("x8"))) + "\n");
            using (var reader = NvidiaHotspot.TryCreateLinux(dir, moduleFile, out var state, out string why))
            {
                var got = reader?.Read();
                bool same = got is { Length: 6 } && got.Zip(temps).All(p => p.First == p.Second);
                Check("Linux hotspot: reads the retweak_hotspot module's file first", same && reader!.Source == "retweak_hotspot module",
                      got is null ? why : $"{reader!.Source}: {string.Join(", ", got)}");
                bool noFileYet = reader!.ReadMemoryChips() is null; // an older module without "memory"
                File.WriteAllText(Path.Combine(dir, "memory"), "44 46 45 0 200\n"); // the module's format; 0 and 200 aren't plausible
                var chips = reader.ReadMemoryChips();
                Check("Linux memory chips: read from the module's memory file", noFileYet && chips is [44, 46, 45],
                      chips is null ? "none" : string.Join(", ", chips));
            }

            // The connector chip's bus: this GPU's i2c-N folders, matched by the nvidia driver's adapter name and port.
            foreach (var (bus, name) in new[] { ("i2c-2", "NVIDIA i2c adapter 0 at 1:00.0"), ("i2c-3", "NVIDIA i2c adapter 1 at 1:00.0"),
                                                ("i2c-9", "Synopsys DesignWare I2C adapter") })
            {
                Directory.CreateDirectory(Path.Combine(dir, bus));
                File.WriteAllText(Path.Combine(dir, bus, "name"), name + "\n");
            }
            string? port1 = ReTweak.Core.Interop.LinuxI2c.FindBus(dir, 1, out var seen);
            string? port5 = ReTweak.Core.Interop.LinuxI2c.FindBus(dir, 5, out _);
            Check("Linux connector: finds the nvidia driver's bus for port 1 under this GPU", port1 == "/dev/i2c-3" && port5 is null && seen.Length == 3,
                  $"port 1 -> {port1 ?? "none"}, port 5 -> {port5 ?? "none"}; saw {string.Join("; ", seen)}");

            File.WriteAllText(Path.Combine(dir, "vendor"), "0x1002\n");
            bool refused = NvidiaHotspot.TryCreateLinux(dir, noModule, out var other, out _) is null && other == HotspotAvailability.Unsupported;
            bool missing = NvidiaHotspot.TryCreateLinux(Path.Combine(dir, "nope"), noModule, out var gone, out _) is null && gone == HotspotAvailability.Unsupported;
            Check("Linux hotspot: refuses a non-NVIDIA device and a missing one", refused && missing, $"{other}, {gone}");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>The hardening helpers against a real junction (mklink /J works without administrator rights).</summary>
    private static void TrustedPathsCheck()
    {
        if (!OperatingSystem.IsWindows())
        {
            bool underLinux = TrustedPaths.IsUnder("/home/u/.local/share/ReTweak/x", "/home/u/.local/share/ReTweak")
                              && !TrustedPaths.IsUnder("/home/u/.local/share/ReTweak-other", "/home/u/.local/share/ReTweak")
                              && !TrustedPaths.IsUnder("/home/u/.local/share/retweak/x", "/home/u/.local/share/ReTweak"); // case counts
            Check("Trusted paths: 'inside folder' check uses Linux separators and case", underLinux, $"{underLinux}");
            Skip("Trusted paths: junction and system32 checks", "Windows only");
            return;
        }
        string root = Path.Combine(Path.GetTempPath(), $"retweak-paths-{Guid.NewGuid():N}");
        string real = Path.Combine(root, "real"), target = Path.Combine(root, "elsewhere"), link = Path.Combine(root, "link");
        Directory.CreateDirectory(real);
        Directory.CreateDirectory(target);
        try
        {
            using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(TrustedPaths.SystemExe("cmd.exe"), $"/c mklink /J \"{link}\" \"{target}\"")
                   { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!) mk.WaitForExit();
            bool haveLink = Directory.Exists(link);

            bool plainOk = TrustedPaths.IsPlainPath(Path.Combine(real, "not-yet", "file.json"));
            bool linkCaught = haveLink && !TrustedPaths.IsPlainPath(Path.Combine(link, "file.json"));
            Check("Trusted paths: plain folders pass, a junction anywhere in the path is caught", plainOk && linkCaught,
                  haveLink ? $"plain: {plainOk}, through junction: {(linkCaught ? "refused" : "allowed")}" : "couldn't create a junction to test with");

            TrustedPaths.WriteFileSafely(Path.Combine(real, "settings.json"), "{}");
            bool wrote = File.ReadAllText(Path.Combine(real, "settings.json")) == "{}" && Directory.GetFiles(real, "*.tmp").Length == 0;
            bool refused;
            try { TrustedPaths.WriteFileSafely(Path.Combine(link, "settings.json"), "{}"); refused = false; }
            catch (IOException) { refused = true; }
            // Elevated only: unelevated there's nothing to defend, and a symlinked home broke every save (review, 2026-11-03).
            // With a junction really made: a missing one threw too, and passed as "refused" (review, 2026-11-16).
            bool rightForThis = TrustedPaths.IsElevated ? haveLink && refused && !File.Exists(Path.Combine(target, "settings.json")) : !refused;
            Check("Trusted paths: safe write replaces atomically; through a junction refused when elevated, allowed otherwise",
                  wrote && rightForThis,
                  $"plain write ok: {wrote}; through junction ({(TrustedPaths.IsElevated ? "elevated" : "unelevated")}): {(refused ? "refused" : "written")}");

            bool under = TrustedPaths.IsUnder(Path.Combine(root, "real", "x"), root) && !TrustedPaths.IsUnder(root + "-other", root);
            Check("Trusted paths: 'inside folder' check isn't fooled by a shared prefix", under, $"{under}");

            string sysExe = TrustedPaths.SystemExe("schtasks.exe"), explorer = TrustedPaths.SystemExe("explorer.exe");
            Check("Trusted paths: system programs by full path", Path.IsPathRooted(sysExe) && File.Exists(sysExe) && File.Exists(explorer),
                  $"{sysExe}, {explorer}");
        }
        finally
        {
            try { if (Directory.Exists(link)) Directory.Delete(link); } catch (IOException) { } // removes the junction, not its target
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// The alert engine's split (phase 3 of the untangle, 2026-11-16): connector and GPU engines each debounce in their own
    /// unit, one pin rule, the CSV read by the writer's own parser, one plausible temperature range. The behaviour fixes were
    /// each run against the code without them and failed there.
    /// </summary>
    private static void AlertSplitCheck()
    {
        // Fans: the 10 s / 30 s wait is the only debounce. Counted again by the leaky counter, they raised at 12 s and 32 s.
        var gpu = new GpuInfo(0, "Simulated", 1, 0x2C02, 0x1043, 0x89DE);
        GpuSnapshot Fans(uint[] percent, uint[] rpm) => new(DateTime.Now, gpu, 50, null, null, null, null, null, null,
                                                             percent, null, null, null, CoreTempPreciseC: 50, FanRpms: rpm);
        int RaisedAt(string key, uint[] rpm)
        {
            var e = new AlertEngine();
            int sample = 0, at = -1;
            e.Raised += a => { if (a.Key == key && at < 0) at = sample; };
            for (sample = 1; sample <= 40; sample++) e.Gpu.Process(Fans([60, 60], rpm));
            return at;
        }
        int stoppedAt = RaisedAt("fan:stopped:1", [0, 1500]), slowAt = RaisedAt("fan:slow", [600, 1500]);
        Check($"Fan alerts: a stopped fan after {GpuAlerts.FanStallSeconds} s, a slow one after {GpuAlerts.FanSlowSeconds} s, not 2 s later",
              stoppedAt == GpuAlerts.FanStallSeconds && slowAt == GpuAlerts.FanSlowSeconds, $"stopped at sample {stoppedAt}, slow at {slowAt}");

        // Temperatures count samples (seconds): the connector's frame counts don't stretch them.
        var frames = new AlertOptions { CriticalFrames = 5, WarningFrames = 6, ClearFrames = 40 };
        var temps = new AlertEngine(frames);
        int t = 0;
        int? warnAt = null, critAt = null, clearAt = null;
        temps.Raised += a => { if (a.Key != "temp:memory") return; if (a.Severity == AlertSeverity.Warning) warnAt ??= t; else critAt ??= t; };
        temps.Cleared += k => { if (k == "temp:memory") clearAt ??= t; };
        for (t = 0; t <= 40; t++) temps.Gpu.Process(new(DateTime.Now, gpu, 60, null, null, null, null, null, null, [], null, null, null,
                                                         CoreTempPreciseC: 60, MemoryTempC: t <= 35 ? 70 + t : 60));
        for (; t <= 80 && clearAt is null; t++) temps.Gpu.Process(new(DateTime.Now, gpu, 60, null, null, null, null, null, null, [], null, null, null,
                                                         CoreTempPreciseC: 60, MemoryTempC: 60));
        Check("Temperature alerts: 3 s to warn, 2 s to critical, 15 s to clear, whatever the connector's frame counts",
              warnAt == 22 && critAt == 31 && clearAt == 36 + GpuAlerts.ClearSamples - 1,
              $"crossed 90 °C at 20 s, 100 °C at 30 s, cooled at 36 s: warning at {warnAt}, critical at {critAt}, cleared at {clearAt} " +
              $"(chip-frame settings {frames.WarningFrames}/{frames.CriticalFrames}/{frames.ClearFrames})");

        // One pin rule: the dashboard's bar colour is the alerts' rule, voltage high included (the bar stayed green).
        var o = new AlertOptions();
        PinReading[] cases = [new(1, 11.95, 6, true), new(2, 12.70, 6, true), new(3, 11.95, 8, true), new(4, 11.95, 10, true),
                              new(5, 11.50, 6, true), new(6, 11.30, 6, true)];
        var pinEngine = new AlertEngine();
        var frame = new ConnectorReading(cases);
        for (int f = 0; f < 6; f++) pinEngine.Connector.Process(new ConnectorFrame(DateTime.Now, TimeSpan.FromSeconds(f * FrameSec), frame, frame));
        AlertSeverity Raised(int pin) => pinEngine.Active.Where(a => a.Key.EndsWith($":{pin}") && !a.Key.StartsWith("trend")).Select(a => a.Severity).DefaultIfEmpty().Max();
        var levels = cases.Select(p => (p.Pin, Rule: ConnectorAlerts.PinLevel(p, o), Alerts: Raised(p.Pin))).ToList();
        Check("Pins: the bar's colour is the alerts' own rule (current, low and high voltage)",
              levels.All(l => l.Rule == l.Alerts) && levels.Select(l => l.Rule).SequenceEqual(
                  [AlertSeverity.None, AlertSeverity.Warning, AlertSeverity.Warning, AlertSeverity.Critical, AlertSeverity.Warning, AlertSeverity.Critical]),
              string.Join(", ", levels.Select(l => $"pin {l.Pin} {l.Rule}/{l.Alerts}")));

        // The connector log, read back by the writer's own parser: what --replay sees.
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"retweak-csv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "connector.csv");
            var written = new ConnectorReading([new(1, 11.951, 6.25, true), new(2, 12.002, 5.5, true), new(3, 11.9, 7, true),
                                                new(4, 0, 0, false), new(5, 11.95, 6.125, true), new(6, 11.96, 6, true)]);
            var when = new DateTime(2026, 11, 16, 12, 0, 0, DateTimeKind.Local);
            using (var log = new CsvLogger(file)) log.Write(new ConnectorFrame(when, TimeSpan.Zero, written, written));
            var lines = File.ReadAllLines(file);
            var (time, read) = CsvLogger.Parse(lines[1]);
            // A log from before the bad_pins column: every pin reads as valid.
            var (_, old) = CsvLogger.Parse(string.Join(",", lines[1].Split(',')[..^1]));
            bool same = time == when && read.Pins.Count == ConnectorReading.PinCount
                        && read.Pins.Zip(written.Pins).All(x => x.First.Pin == x.Second.Pin && x.First.Valid == x.Second.Valid
                                                                && Math.Abs(x.First.Volts - x.Second.Volts) < 0.0005 && Math.Abs(x.First.Amps - x.Second.Amps) < 0.0005);
            Check("Connector log: the writer's parser reads back each pin, its bad read, the time; and older rows without bad_pins",
                  same && lines[0].Split(',').Length == lines[1].Split(',').Length && old.Pins.All(p => p.Valid),
                  $"{lines[0]} | {lines[1]} -> {string.Join(" ", read.Pins.Select(p => $"{p.Pin}:{p.Volts:F3}/{p.Amps:F3}{(p.Valid ? "" : " bad")}"))}");
        }
        finally { Directory.Delete(dir, recursive: true); }

        // One plausible range: NVAPI's precise sensors dropped a real 130-150 °C reading (alerts and failsafes saw none),
        // and the ASUS board sensors took 0 °C and below (a glitch read as a cool card).
        Check("Temperatures: one plausible range, above 0 and below 150 °C, for every sensor",
              Plausible.Celsius(140) && Plausible.Celsius(0.5) && !Plausible.Celsius(0) && !Plausible.Celsius(-5) && !Plausible.Celsius(150)
              && NvidiaHotspot.Decode(0x40000000 | 140 * 256) == 140,
              $"140 °C: {Plausible.Celsius(140)}, 0 °C: {Plausible.Celsius(0)}, -5 °C: {Plausible.Celsius(-5)}, 150 °C: {Plausible.Celsius(150)}");
        Check("Temperatures: the core's 145 °C from a driver being replaced is refused, a real 105 °C kept",
              !Plausible.CoreCelsius(145) && Plausible.CoreCelsius(105) && !Plausible.CoreCelsius(0), "");
        {
            // A driver update on 2026-12-19 left NVML failing for good: no core temperature or fan control until a restart.
            var loss = new DriverLoss();
            var info = new GpuInfo(0, "Simulated card", 0, 0, 0, 0);
            bool Feed(uint? temp, int second) => loss.Update(new GpuSnapshot(DateTime.Now, info, temp, null, null, null, null, null, null, [], null, null, null), TimeSpan.FromSeconds(second));
            bool never = Enumerable.Range(0, 100).Any(i => Feed(null, i)); // no reading yet: not a replaced driver
            Feed(40, 100);
            bool glitch = Enumerable.Range(101, 20).Any(i => Feed(null, i));
            Feed(40, 121);
            var due = Enumerable.Range(122, 70).Where(i => Feed(null, i)).ToList();
            Check("Driver replaced: checked 30 s after the last reading and every 30 s, not for a short gap or before any reading",
                  !never && !glitch && due.SequenceEqual([151, 181]), $"due at {string.Join(", ", due)} s after a reading at 121 s");
        }
        // The real list, not one passed in: an overflow kept it empty from b408 to b411 and no test saw it (2026-12-19).
        if (OperatingSystem.IsWindows())
            Check("Running programs: the list really has what's running, this program included",
                  ReTweak.Core.Interop.Foreground.Running().Any(p => p.Pid == Environment.ProcessId), $"{ReTweak.Core.Interop.Foreground.Running().Count} programs");
        // The junk NVML returned with "success" during a driver update (log, 2026-11-24 21:02) is refused; real readings pass.
        Check("Readings: the junk from a driver reload (1,166,757 W, 251,721,853 %, 3,170,924 MHz) is refused, real ones kept",
              !Plausible.Watts(1166757.072) && !Plausible.Percent(251721853) && !Plausible.Mhz(3170924)
              && Plausible.Watts(0) && Plausible.Watts(575) && Plausible.Percent(0) && Plausible.Percent(100) && !Plausible.Percent(101)
              && Plausible.Mhz(3090) && Plausible.Mhz(15001) && !Plausible.Mhz(20000),
              $"1166757 W: {Plausible.Watts(1166757.072)}, 575 W: {Plausible.Watts(575)}, 101 %: {Plausible.Percent(101)}, 15001 MHz: {Plausible.Mhz(15001)}");

        // Curve style's input: a lasting rise (FurMark, 42 -> 67 °C and staying) jumps the average to the reading after 5 s; a
        // few-second AI burst (+15 °C for 3 s), a Roblox-sized one (+6 °C) and a fall stay smoothed over 15 s.
        var jump = new CurveTuner(); for (int i = 0; i < 60; i++) jump.Smooth(42, 1);
        double firstSecond = jump.Smooth(67, 1) ?? 0, afterJump = firstSecond;
        for (int i = 1; i < 5; i++) afterJump = jump.Smooth(67, 1) ?? 0;
        var aiBurst = new CurveTuner(); for (int i = 0; i < 60; i++) aiBurst.Smooth(42, 1);
        double afterAi = 0;
        for (int i = 0; i < 3; i++) afterAi = aiBurst.Smooth(57, 1) ?? 0;
        afterAi = aiBurst.Smooth(42, 1) ?? 0;
        var burst = new CurveTuner(); for (int i = 0; i < 60; i++) burst.Smooth(42, 1);
        double afterBurst = burst.Smooth(48, 1) ?? 0;
        var fall = new CurveTuner(); for (int i = 0; i < 60; i++) fall.Smooth(67, 1);
        double afterFall = fall.Smooth(42, 1) ?? 0;
        Check("Curve input: a rise of 8 °C or more lasting 5 s is followed, a 3 s burst, a smaller one and a fall stay smoothed",
              firstSecond < 45 && afterJump == 67 && afterAi < 47 && afterBurst is > 42 and < 44 && afterFall is > 64 and < 67,
              $"42 -> 67: {firstSecond:F1} after 1 s, {afterJump:F1} after 5 s; 3 s at 57: {afterAi:F1}; 42 -> 48: {afterBurst:F1}; 67 -> 42: {afterFall:F1}");

        // A 40 %+ load counts as a game only when the program in front makes it: dwm at 25 % plus a browser read as Gaming
        // with no game running (2026-11-30). A windowed game doing the work still does, and an unknown share keeps the old rule.
        ActivityKind AtLoad(string app, double? own)
        {
            var c = new ActivityClassifier();
            var last = ActivityKind.Unknown;
            for (int i = 0; i < 30; i++) last = c.Update(new ActivitySample(52, 20, 0, 0, 0.3, false, app, null, own));
            return last;
        }
        Check("Activity: 52 % load is a game only when the program in front makes it (not dwm behind a browser or ReTweak)",
              AtLoad("chrome", 8) != ActivityKind.Gaming && AtLoad("", 2) != ActivityKind.Gaming
              && AtLoad("SomeGame", 50) == ActivityKind.Gaming && AtLoad("SomeGame", null) == ActivityKind.Gaming,
              $"chrome at 8 %: {AtLoad("chrome", 8)}; ReTweak in front: {AtLoad("", 2)}; a windowed game at 50 %: {AtLoad("SomeGame", 50)}; share unknown: {AtLoad("SomeGame", null)}");

        // Update check: a newer "bNNN" release of this repo is reported with its page; the same or older build, a tag that
        // isn't a build, a page elsewhere, or a build without a number (0) isn't.
        static string Release(string tag, string url) => $$"""{"tag_name":"{{tag}}","html_url":"{{url}}","assets":[]}""";
        const string page = "https://github.com/SpaceJamp/ReTweak/releases/tag/b400";
        var newer = UpdateCheck.Newer(Release("b400", page), 386);
        Check("Update check: a newer build's release is reported; the same build, a non-build tag, another site and build 0 aren't",
              newer == (400, page) && UpdateCheck.Newer(Release("b386", page), 386) is null
              && UpdateCheck.Newer(Release("v0.9.0-b203", page), 386) is null
              && UpdateCheck.Newer(Release("b400", "https://evil.example/b400"), 386) is null
              && UpdateCheck.Newer(Release("b400", page), 0) is null,
              $"b400 over 386: {newer?.ToString() ?? "none"}");
        // A proxy or portal's 200 with JSON that isn't a release threw past the catch and crashed the app (bug check, 2026-12-07).
        string[] notReleases = ["null", "[]", "5", """{"tag_name":5,"html_url":"x"}""", """{"tag_name":"b400","html_url":7}"""];
        var junkResults = notReleases.Select(j => { try { return UpdateCheck.Newer(j, 386)?.ToString() ?? "none"; } catch (Exception ex) { return ex.GetType().Name; } }).ToList();
        Check("Update check: JSON that isn't a release (null, an array, a number tag) is ignored, not thrown",
              junkResults.All(r => r == "none"), string.Join(", ", junkResults));

        // A game rendering behind another window (clicked into chrome) still makes the load a game, and the reason names it;
        // dwm and chrome alone at the same load don't. The busiest program is named even when the rule didn't need it.
        ActivityClassifier Behind(Dictionary<string, double> programs, double load)
        {
            var c = new ActivityClassifier();
            for (int i = 0; i < 30; i++) c.Update(new ActivitySample(load, 10, 0, 0, load / 150, false, "chrome", null, 2, programs));
            return c;
        }
        var gameBehind = Behind(new() { ["SomeGame"] = 60, ["chrome"] = 2 }, 62);
        var desktopOnly = Behind(new() { ["dwm"] = 25, ["chrome"] = 8 }, 52);
        Check("Activity: a game busy behind another window is Gaming and named; dwm and chrome alone aren't, and the busiest is named",
              gameBehind.Current == ActivityKind.Gaming && gameBehind.Explained.Contains("SomeGame")
              && desktopOnly.Current != ActivityKind.Gaming && desktopOnly.Explained.Contains("dwm using 25% of the GPU"),
              $"game behind chrome: {gameBehind.Current} ({gameBehind.Explained}); dwm + chrome: {desktopOnly.Current} ({desktopOnly.Explained})");

        // The front program's share is by name: Chrome's window process (pid 100) renders nothing, its GPU process (pid 200)
        // does; a Store game's window belongs to ApplicationFrameHost (unknown); ReTweak's own window (no name) by pid.
        var byPid = new Dictionary<int, uint> { [200] = 60, [300] = 4 };
        var byName = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["chrome"] = 60, ["ReTweak"] = 4 };
        double? chromeShare = FanTemps.ForegroundShare(new("chrome", false, null, 100), byPid, byName);
        double? storeShare = FanTemps.ForegroundShare(new("ApplicationFrameHost", false, null, 400), byPid, byName);
        double? ownShare = FanTemps.ForegroundShare(new(null, false, null, 300), byPid, byName);
        double? quietShare = FanTemps.ForegroundShare(new("explorer", false, null, 500), byPid, byName);
        // Linux names a Steam game by its folder, which no process is called: by its pid then (it read 0, bug check 2026-12-07).
        double? steamShare = FanTemps.ForegroundShare(new("Some Game", false, "/games/steamapps/common/Some Game/game", 200), byPid, byName);
        Check("Front program's GPU share: a browser's by name (window and GPU process differ), a Store app unknown, ReTweak by pid, a Linux Steam game by pid",
              chromeShare == 60 && storeShare is null && ownShare == 4 && quietShare == 0 && steamShare == 60,
              $"chrome {chromeShare}, Store app {storeShare?.ToString() ?? "unknown"}, ReTweak {ownShare}, explorer {quietShare}, Steam game {steamShare}");

        // By process too: a compute program working in the background is Compute (llama-server behind a browser read as Idle,
        // 2026-11-26), but not while it idles or with a listed game in front; a fullscreen window counts as a game only if it
        // does the GPU work itself.
        ActivityKind With(string app, double load, double? own, Dictionary<string, double>? programs, bool fullscreen = false)
        {
            var c = new ActivityClassifier { Games = ["robloxplayerbeta"] };
            var last = ActivityKind.Unknown;
            for (int i = 0; i < 30; i++) last = c.Update(new ActivitySample(load, 10, 0, 0, load / 150, fullscreen, app, null, own, programs));
            return last;
        }
        var llamaBusy = new Dictionary<string, double> { ["llama-server"] = 30, ["chrome"] = 3 };
        var llamaIdle = new Dictionary<string, double> { ["llama-server"] = 1, ["chrome"] = 3 };
        ActivityKind behindChrome = With("chrome", 35, 3, llamaBusy), idleBehind = With("chrome", 8, 3, llamaIdle),
                     withRoblox = With("RobloxPlayerBeta", 60, 40, llamaBusy),
                     fsNoWork = With("SomeViewer", 30, 2, new() { ["dwm"] = 25 }, fullscreen: true),
                     fsGame = With("SomeGame", 30, 28, new() { ["SomeGame"] = 28 }, fullscreen: true);
        Check("Activity by process: background AI is Compute (not idle, not over a listed game); fullscreen counts only if it does the work",
              behindChrome == ActivityKind.Compute && idleBehind != ActivityKind.Compute && withRoblox == ActivityKind.Gaming
              && fsNoWork != ActivityKind.Gaming && fsGame == ActivityKind.Gaming,
              $"llama-server at 30 % behind chrome: {behindChrome}; idle: {idleBehind}; with Roblox in front: {withRoblox}; " +
              $"fullscreen at 2 % own: {fsNoWork}; fullscreen game at 28 %: {fsGame}");

        // python training at 11-19 % beside a video crossed the 15 % line ~35 times in 19 min (log, 2026-12-21): once Compute it
        // stays until under 5 %, and a program that never reached 15 % doesn't start it.
        int Switches(Func<int, double> python, out ActivityKind end)
        {
            var c = new ActivityClassifier();
            int switches = 0;
            var was = ActivityKind.Unknown;
            for (int t = 0; t < 600; t++)
            {
                var now = c.Update(new ActivitySample(20 + python(t), 10, 5, 0, 0.2, false, "chrome", null, 4, new Dictionary<string, double> { ["python"] = python(t), ["chrome"] = 4 }));
                if (now != was) switches++;
                was = now;
            }
            end = was;
            return switches;
        }
        int wobble = Switches(t => t < 500 ? (t / 15 % 2 == 0 ? 19 : 11) : 0, out var trained);
        int under = Switches(_ => 12, out var lightWork);
        Check("Activity: training at 11-19 % of the GPU beside a video is Compute without flipping, Video again once it stops; 12 % alone stays Video",
              wobble <= 3 && trained == ActivityKind.Video && lightWork == ActivityKind.Video,
              $"{wobble} switches, then {trained}; at 12 %: {lightWork} ({under} switches)");

        // Epochs beside an open Roblox, 18 s pauses: Compute and Gaming flipped at each (logs, 2026-12-21/22). The pause is waited
        // out while python runs; closed, or paused over 30 s, it's Gaming; Roblox clicked into and working is Gaming at once.
        List<ActivityKind> Training(int seconds, Func<int, double> python, Func<int, bool> alive, Func<int, bool>? robloxFront = null)
        {
            var c = new ActivityClassifier { Games = ["RobloxPlayerBeta"], IsRunning = _ => true };
            var seen = new List<ActivityKind>();
            for (int t = 0; t < seconds; t++)
            {
                bool front = robloxFront?.Invoke(t) == true;
                RunningProcess[] running = alive(t) ? [new(1, "chrome", null), new(2, "RobloxPlayerBeta", null), new(3, "python", null)]
                                                    : [new(1, "chrome", null), new(2, "RobloxPlayerBeta", null)];
                seen.Add(c.Update(new ActivitySample(python(t) + 3, 10, 0, 0, 0.2, false, front ? "RobloxPlayerBeta" : "chrome", null, front ? 20 : 3,
                    new Dictionary<string, double> { ["python"] = python(t) }, front ? 2 : 1, running)));
            }
            return seen;
        }
        static int Flips(List<ActivityKind> k) => k.Zip(k.Skip(1)).Count(p => p.First != p.Second);
        var epochs = Training(600, t => t % 60 < 42 ? 35 : 0, _ => true);
        var stopped = Training(120, t => t < 40 ? 35 : 0, _ => true);
        var quit = Training(120, t => t < 40 ? 35 : 0, t => t < 40);
        var clicked = Training(120, t => t < 40 ? 35 : 0, _ => true, t => t >= 50);
        int stoppedFor = stopped.LastIndexOf(ActivityKind.Compute) - 39, quitFor = quit.LastIndexOf(ActivityKind.Compute) - 39,
            clickedFor = clicked.LastIndexOf(ActivityKind.Compute) - 49;
        Check("Activity: training's 18 s pauses beside an open game stay Compute; stopped for good, closed, or with the game clicked into, it's Gaming",
              Flips(epochs) <= 1 && epochs[^1] == ActivityKind.Compute && stopped[^1] == ActivityKind.Gaming && stoppedFor is > 25 and < 45
              && quitFor <= 10 && clickedFor <= 1,
              $"{Flips(epochs)} flips in 10 min; Gaming {stoppedFor} s after the last batch, {quitFor} s after python closed, {clickedFor} s after the click");

        // python at ~30 % behind Roblox at 5-10 %: Gaming in front, Compute on every click away, 20 switches in 23 min and the
        // fans moving 11-18 times a minute on Compute (log, 2026-12-05 10:07-10:30). The bigger GPU user decides.
        ActivityKind pythonOverRoblox = With("RobloxPlayerBeta", 40, 6, new() { ["python"] = 30, ["RobloxPlayerBeta"] = 6 });
        Check("Activity: a compute program using more of the GPU than the listed game in front is Compute",
              pythonOverRoblox == ActivityKind.Compute, $"python 30 % behind Roblox at 6 %: {pythonOverRoblox}");

        // Roblox rendering at 70 % behind another window lost its own curve after the minute's hold and took Gaming's: the
        // fans 43 -> 67 % at the same 65 °C (log, 2026-12-07 10:00). The game doing the work keeps its name.
        var robloxBehind = new ActivityClassifier { Games = ["robloxplayerbeta"] };
        var roblox = new Dictionary<string, double> { ["RobloxPlayerBeta"] = 70, ["dwm"] = 5 };
        for (int i = 0; i < 15; i++) robloxBehind.Update(new ActivitySample(75, 10, 0, 0, 0.6, false, "RobloxPlayerBeta", null, 70, roblox));
        for (int i = 0; i < 120; i++) robloxBehind.Update(new ActivitySample(75, 10, 0, 0, 0.6, false, "claude", null, 1, roblox));
        Check("Activity: a listed game still doing the work behind another window keeps its own curve past the hold",
              robloxBehind.Current == ActivityKind.Gaming && robloxBehind.ListedGame == "RobloxPlayerBeta",
              $"after 2 min behind: {robloxBehind.Current}, curve game {robloxBehind.ListedGame ?? "none"}");

        // A listed game whose name holds a compute app's ("Unreal") is Gaming, and a game whose name starts like a short player
        // name ("arc") still counts rendering behind another window (bug check, 2026-12-07).
        var unreal = new ActivityClassifier { Games = ["Unreal"] };
        for (int i = 0; i < 30; i++) unreal.Update(new ActivitySample(40, 10, 0, 0, 0.3, false, "Unreal", null, 35, new Dictionary<string, double> { ["Unreal"] = 35 }));
        var archeAge = Behind(new() { ["ArcheAge"] = 70, ["chrome"] = 2 }, 72);
        Check("Activity: a listed game named like a compute app is Gaming; a game named like a short player name counts behind a window",
              unreal.Current == ActivityKind.Gaming && archeAge.Current == ActivityKind.Gaming,
              $"Unreal on the list: {unreal.Current}; ArcheAge behind chrome: {archeAge.Current}");

        // Local AI and benchmarks count as Compute, not Gaming (llama-server, trtexec, Bionic in 45-300 W bursts, 2026-11-26).
        ActivityKind KindOf(string app)
        {
            var c = new ActivityClassifier();
            var last = ActivityKind.Unknown;
            for (int i = 0; i < 20; i++) last = c.Update(new ActivitySample(60, 20, 0, 0, 0.5, false, app, null));
            return last;
        }
        Check("Activity: local AI and benchmark programs (llama-server, trtexec, Bionic) are Compute",
              KindOf("llama-server") == ActivityKind.Compute && KindOf("trtexec") == ActivityKind.Compute && KindOf("Bionic") == ActivityKind.Compute,
              $"llama-server {KindOf("llama-server")}, trtexec {KindOf("trtexec")}, Bionic {KindOf("Bionic")}");

        // Connector reads that fail as the PC goes to sleep and once after waking aren't "10 in a row" (2026-11-26/28); 10
        // failures a moment apart still are.
        var napAlerts = new AlertEngine();
        var asleepAt = new DateTime(2026, 11, 28, 23, 58, 1, DateTimeKind.Utc);
        for (int i = 0; i < 9; i++) napAlerts.Connector.ReadFailed(asleepAt.AddMilliseconds(100 * i));
        napAlerts.Connector.ReadFailed(asleepAt.AddMinutes(16));
        // 10 in the second going to sleep and 13 in the 1.2 s after waking raised it twice: 10 at 10 Hz is only 1 s (log,
        // 2026-12-04 21:26 and 21:50). 32 in 3.02 s did too (log, 2026-12-22 11:24). Failing for 10 s is.
        var downAt = asleepAt.AddHours(1);
        for (int i = 0; i < 32; i++) napAlerts.Connector.ReadFailed(downAt.AddMilliseconds(97.5 * i));
        bool downQuiet = napAlerts.Active.Count == 0;
        var upAt = downAt.AddMinutes(24);
        for (int i = 0; i < 13; i++) napAlerts.Connector.ReadFailed(upAt.AddMilliseconds(100 * i));
        bool napQuiet = downQuiet && napAlerts.Active.Count == 0;
        var deadAt = upAt.AddHours(1);
        for (int i = 0; i < 101; i++) napAlerts.Connector.ReadFailed(deadAt.AddMilliseconds(100 * i));
        Check("Connector: failed reads around sleep (3 s going down, 1 s waking) don't raise \"not responding\"; 10 s of them do",
              napQuiet && napAlerts.Active.Any(a => a.Key == "sensor"),
              $"around sleep {(napQuiet ? "quiet" : "alert")}; 10 s of failures then {(napAlerts.Active.Any(a => a.Key == "sensor") ? "alert" : "quiet")}");

        // Going to sleep every write and restore fails with the fans already the driver's (0 RPM): no "may still be at
        // ReTweak's last speed" (2026-11-28). Fans ReTweak held still get it.
        var clockNow = TimeSpan.Zero;
        bool fail = false;
        var sleepy = new FanController(p => fail ? CardWrite.Failed("NVML error 999") : CardWrite.Ok, () => fail ? "NVML error 999" : null,
                                       () => null, (30, 100), () => clockNow) { Options = new FanOptions { Mode = FanMode.Fixed, FixedPercent = 40 } };
        FanStatus Step() { clockNow += TimeSpan.FromSeconds(1); return sleepy.Tick(new FanTemps(35)); }
        Step();                                                     // ReTweak holds them at 40 %
        fail = true;
        sleepy.Options = new FanOptions { Mode = FanMode.Fixed, FixedPercent = 60 };
        string whileHeld = Step().Text;                             // a write fails with the fans at ReTweak's speed
        var released = new FanController(p => CardWrite.Failed("NVML error 999"), () => "NVML error 999", () => null, (30, 100), () => clockNow)
                       { Options = new FanOptions { Mode = FanMode.Fixed, FixedPercent = 40 } };
        clockNow += TimeSpan.FromSeconds(1);
        string notHeld = released.Tick(new FanTemps(35)).Text;     // never held: the driver has them
        Check("Fans: \"may still be at ReTweak's last speed\" only when ReTweak held them before the failed write",
              whileHeld.Contains("may still be at ReTweak's last speed") && !notHeld.Contains("may still be") && notHeld.Contains("Fans are on automatic"),
              $"held: {whileHeld} | not held: {notHeld}");
        // The first write fails on fan 2 with fan 1 already changed, and the restore is refused: fan 1 is at ReTweak's speed.
        var halfway = new FanController(p => CardWrite.Failed("NVML error 999") with { Partial = true }, () => "NVML error 999", () => null, (30, 100), () => clockNow)
                      { Options = new FanOptions { Mode = FanMode.Fixed, FixedPercent = 40 } };
        clockNow += TimeSpan.FromSeconds(1);
        string half = halfway.Tick(new FanTemps(35)).Text;
        Check("Fans: a first write that changed some fans before failing says they \"may still be at ReTweak's last speed\"",
              half.Contains("may still be at ReTweak's last speed"), half);
    }

    /// <summary>
    /// The settings rules (SettingRule): each table's range is what its Validate accepts at both edges, every default is in
    /// range, a value repaired on load lands on the edge, the README states the table's numbers, and the fixes that came
    /// with the table (2026-11-16).
    /// </summary>
    /// <summary>NVIDIA's power monitor: its buffers decoded as HWMonitor does, and the whole-connector alerts.</summary>
    private static void PowerMonitorCheck()
    {
        // The RTX 5080's layout: channel 0 the card's total (0xF5), channel 2 the 16-pin connector (0xDA).
        var info = new byte[NvidiaPowerMonitor.InfoSize];
        BitConverter.TryWriteBytes(info.AsSpan(0x10), 0b101u);
        info[0x38] = 0xF5;
        info[0x38 + 2 * 0x3C] = NvidiaPowerMonitor.ConnectorRail;
        var status = new byte[NvidiaPowerMonitor.StatusSize];
        int at = 0x50 + 2 * 0xD8;
        BitConverter.TryWriteBytes(status.AsSpan(at + 0x0C), 7305u);       // mA
        BitConverter.TryWriteBytes(status.AsSpan(at + 0x10), 11_828_000u); // µV
        int channel = NvidiaPowerMonitor.FindChannel(info, NvidiaPowerMonitor.ConnectorRail);
        var r = NvidiaPowerMonitor.Parse(status, channel);
        Check("Power monitor: the 16-pin channel found by its rail and read as the whole connector",
              channel == 2 && r is { PerPin: false } && Math.Abs(r.TotalAmps - 7.305) < 1e-9 && Math.Abs(r.MinVolts - 11.828) < 1e-9
              && NvidiaPowerMonitor.FindChannel(info, 0xAA) == -1 && NvidiaPowerMonitor.Parse(new byte[NvidiaPowerMonitor.StatusSize], channel) is null,
              $"channel {channel}, {r?.TotalAmps:F3} A at {r?.MinVolts:F3} V; a missing rail finds none, 0 V reads as nothing");

        static List<Alert> After(double volts, double amps)
        {
            var engine = new AlertEngine();
            for (int i = 0; i < 10; i++)
            {
                var w = ConnectorReading.WholeConnector(volts, amps);
                engine.Connector.Process(new ConnectorFrame(DateTime.Now, TimeSpan.FromSeconds(i * 0.6), w, w));
            }
            return engine.Active.ToList();
        }
        var sag = After(11.50, 30);    // under the pin warning (11.64 V), over the critical (11.40 V)
        var low = After(11.30, 30);
        var over = After(12.00, 60);   // 10 A a pin on average, over the 9.5 A rating
        var load = After(11.80, 45);   // a busy 5090: nothing wrong
        Check("Whole connector: low voltage only warns past the critical level and never cuts power; over-current still does",
              sag.Count == 0 && low.Any(a => a.Key == "vlow:all" && a.Severity == AlertSeverity.Warning && !a.CutsPower)
              && over.Any(a => a.Key == "amps:all" && a.Severity == AlertSeverity.Critical && a.CutsPower) && load.Count == 0,
              $"11.50 V: {sag.Count} alerts; 11.30 V: {string.Join(", ", low.Select(a => $"{a.Key} {a.Severity}"))}; "
              + $"60 A: {string.Join(", ", over.Select(a => $"{a.Key} {a.Severity}"))}; 45 A at 11.80 V: {load.Count}");

        // PCIe slot: sustained draw over 5.5 A warns, over 6.6 A goes critical (a cut helps); a 2 s spike does nothing.
        var gpu = new GpuInfo(0, "Simulated GPU", 0, 0, 0, 0);
        GpuSnapshot Slot(double amps) => new(DateTime.Now, gpu, null, null, null, null, null, null, null, [], null, null, null, SlotAmps: amps);
        static AlertSeverity Run(AlertEngine e, Func<int, GpuSnapshot> at, int seconds)
        {
            for (int t = 0; t < seconds; t++) e.Gpu.Process(at(t));
            return e.Active.FirstOrDefault(a => a.Key == "slot")?.Severity ?? AlertSeverity.None;
        }
        var spike = Run(new AlertEngine(), t => Slot(t is 3 or 4 ? 7.5 : 0.8), 20);
        var warm = Run(new AlertEngine(), _ => Slot(5.9), 10);
        var hotEngine = new AlertEngine();
        var hot = Run(hotEngine, _ => Slot(7.2), 10);
        Check("PCIe slot: over 5.5 A for 5 s warns, over 6.6 A goes critical and asks for a cut; a 2 s spike is nothing",
              spike == AlertSeverity.None && warm == AlertSeverity.Warning && hot == AlertSeverity.Critical
              && hotEngine.Active.Single(a => a.Key == "slot").CutsPower,
              $"spike {spike}, 5.9 A {warm}, 7.2 A {hot}");

        // Second opinion: the chip and NVIDIA's monitor, 60 loaded seconds in a row averaged.
        static ConnectorReading Chip(double amps, bool badPin = false) => new(Enumerable.Range(1, ConnectorReading.PinCount)
            .Select(i => new PinReading(i, 12.0, amps / ConnectorReading.PinCount, !(badPin && i == 3))).ToArray());
        static AlertSeverity Cross(Func<int, (double Chip, double Nvidia)> at, int seconds)
        {
            var e = new AlertEngine();
            for (int t = 0; t < seconds; t++) { var (c, n) = at(t); e.Connector.CrossCheck(Chip(c), n); }
            return e.Active.FirstOrDefault(a => a.Key == "crosscheck")?.Severity ?? AlertSeverity.None;
        }
        var agree = Cross(t => (25 + (t % 2 == 0 ? 3 : -3), 25.5), 70);   // noisy each second, alike on average
        var apart = Cross(_ => (20, 26), 70);                              // 23 % and 6 A apart
        var idle = Cross(_ => (2, 4), 100);                                // idle: twice as much, but not loaded
        var early = Cross(_ => (20, 26), 59);                              // under 60 loaded seconds: no verdict yet
        var small = Cross(_ => (11, 12.8), 70);                            // 14 %: inside the margin
        Check("Connector sensors: 60 loaded seconds in a row 15 % and 2 A apart warn; noise, idle, a short window and a small gap don't",
              agree == AlertSeverity.None && apart == AlertSeverity.Warning && idle == AlertSeverity.None
              && early == AlertSeverity.None && small == AlertSeverity.None,
              $"agree {agree}, apart {apart}, idle {idle}, 59 s {early}, 14 % {small}");

        // Bug check, 2026-12-10: a bad pin isn't a disagreement; NVIDIA's junk isn't a reading; its frames come at the chip's pace.
        var badPin = new AlertEngine();
        for (int t = 0; t < 70; t++) badPin.Connector.CrossCheck(Chip(25, badPin: true), 25); // the total leaves pin 3 out: 20.8 A
        var junk = new byte[NvidiaPowerMonitor.StatusSize];
        BitConverter.TryWriteBytes(junk.AsSpan(0x50 + 0x0C), 1_166_757_000u); // 1.17 MA, as NVML's junk in a driver reload
        BitConverter.TryWriteBytes(junk.AsSpan(0x50 + 0x10), 12_000_000u);
        var whole = ConnectorReading.WholeConnector(11.8, 20);
        // Log, 2026-12-13 09:54: on loads rising 2 -> 10 A, NVIDIA's instant reading is there before the chip's ~600 ms late one.
        // Eight such seconds in fifteen (chip 2-9 A, NVIDIA 10.5), the rest agreeing at 11 A: 8.1 against 10.7 A, which warned.
        var ramps = Cross(t => t % 15 < 8 ? (2 + t % 15, 10.5) : (11, 11), 90);
        // The chip as it is, a 4 s average of what NVIDIA reads at once: python's bursts every 20 s (log, 2026-12-21 18:04), and
        // one jump from a light to the heaviest load. Neither is a disagreement; a chip 20 % low on a moving load still is.
        static (double, double) Lagged(Func<int, double> load, int t, double error = 1) => (Enumerable.Range(0, 4).Average(i => load(t - i)) * error, load(t));
        static double Bursts(int t) => t % 20 is >= 0 and < 5 ? 12 + 3 * (t % 20) : 2;
        static double Game(int t) => 25 + (t % 7 < 3 ? 6 : -4);
        var bursts = Cross(t => Lagged(Bursts, t), 1200);
        var jump = Cross(t => Lagged(i => i < 100 ? 11 : 50, t), 250);
        var lowChip = Cross(t => Lagged(Game, t, 0.78), 120);
        var goodChip = Cross(t => Lagged(Game, t), 600);
        Check("Cross-check: short bursts and one big jump the chip follows late don't warn; a chip reading 22 % low on a moving load does",
              bursts == AlertSeverity.None && jump == AlertSeverity.None && goodChip == AlertSeverity.None && lowChip == AlertSeverity.Warning,
              $"bursts {bursts}, 11 -> 50 A {jump}, a game {goodChip}, chip 22 % low {lowChip}");
        // Once warned, it holds until within half the margin: 20 % apart, then 12 % (under the 15 % line) still warns, 5 % clears.
        var band = new AlertEngine();
        AlertSeverity Band(double chip, double nvidia, int seconds)
        {
            for (int t = 0; t < seconds; t++) band.Connector.CrossCheck(Chip(chip), nvidia);
            return band.Active.FirstOrDefault(a => a.Key == "crosscheck")?.Severity ?? AlertSeverity.None;
        }
        var (wide, near, close) = (Band(20, 25, 60), Band(22, 25, 60), Band(23.8, 25, 60));
        Check("Cross-check: a rising load the chip reports late isn't a disagreement; once warned, it clears only within half the margin",
              ramps == AlertSeverity.None && wide == AlertSeverity.Warning && near == AlertSeverity.Warning && close == AlertSeverity.None,
              $"ramps {ramps}; 20 % apart {wide}, then 12 % {near}, then 5 % {close}");

        Check("Bug check: a bad pin skips the cross-check, junk from NVIDIA's monitor reads as nothing, whole-connector frames wait 600 ms",
              badPin.Active.Count == 0 && NvidiaPowerMonitor.Channel(junk, 0) is null
              && ConnectorSampler.TooSoon(whole, whole, TimeSpan.FromMilliseconds(500))
              && !ConnectorSampler.TooSoon(whole, whole, TimeSpan.FromMilliseconds(600))
              && !ConnectorSampler.TooSoon(whole, null, TimeSpan.Zero)
              && !ConnectorSampler.TooSoon(Chip(20), Chip(20), TimeSpan.FromMilliseconds(100)),
              $"bad pin: {badPin.Active.Count} alerts; junk: {NvidiaPowerMonitor.Channel(junk, 0)?.ToString() ?? "nothing"}; "
              + "500 ms dropped, 600 ms taken, first frame taken, the chip never held back");
    }

    private static void WearCheck()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"retweak-sim-wear-{Environment.ProcessId}");
        Directory.CreateDirectory(folder);
        try
        {
            static ConnectorMinuteSummary Minute(double imbalance, double spreadMv, double watts = 190) =>
                new(120, 3, 5, 11.9, 5, imbalance, spreadMv, watts, watts + 20);
            var day0 = new DateOnly(2026, 11, 1);
            void Days(ConnectorWear w, DateOnly from, int days, int perDay, double imbalance, double spreadMv)
            {
                for (int d = 0; d < days; d++)
                    for (int m = 0; m < perDay; m++) w.Add(Minute(imbalance, spreadMv), from.AddDays(d));
            }

            // As this RTX 5080 ran (x1.07-1.09, 24 mV): learning, then steady.
            var steady = new ConnectorWear("card", folder);
            Days(steady, day0, 3, 30, 1.08, 24);
            string? learning = steady.Check(day0.AddDays(2));
            Days(steady, day0.AddDays(10), 3, 30, 1.09, 24);
            string? fine = steady.Check(day0.AddDays(12));
            // Idle minutes and those without a loaded frame aren't counted.
            bool idleSkipped = !steady.Add(Minute(1.5, 60, watts: 60), day0.AddDays(12)) && !steady.Add(Minute(1.5, 60) with { MaxImbalance = null }, day0.AddDays(12));
            Check("Connector wear: no warning while it learns, nor when it holds steady; idle minutes aren't counted",
                  learning is null && fine is null && idleSkipped, $"learning: {learning ?? "quiet"}; steady: {fine ?? "quiet"}; idle skipped {idleSkipped}");

            var worn = new ConnectorWear("worn", folder);
            Days(worn, day0, 4, 30, 1.07, 24);
            Days(worn, day0.AddDays(20), 2, 30, 1.16, 24);
            string? imbalance = worn.Check(day0.AddDays(21));
            var spread = new ConnectorWear("spread", folder);
            Days(spread, day0, 4, 30, 1.07, 24);
            Days(spread, day0.AddDays(20), 2, 30, 1.07, 33);
            string? spreadDetail = spread.Check(day0.AddDays(21));
            string? stale = spread.Check(day0.AddDays(20 + ConnectorWear.RecentDaysMax + 1)); // the worn minutes are over a month old
            Check("Connector wear: a rise in the worst pin's share (x1.07 to x1.16) or the pin spread (24 to 33 mV) warns; month-old minutes don't",
                  imbalance?.Contains("x1.16") == true && spreadDetail?.Contains("33 mV") == true && stale is null,
                  $"imbalance: {imbalance ?? "quiet"} | spread: {spreadDetail ?? "quiet"} | a month on: {stale ?? "quiet"}");

            // Kept between starts; a file edited to nonsense loses only the nonsense.
            worn.Save();
            var again = new ConnectorWear("worn", folder);
            string path = Path.Combine(folder, "connector-wear.json");
            string json = File.ReadAllText(path).Replace("\"Minutes\":30", "\"Minutes\":-5");
            File.WriteAllText(path, json);
            var edited = new ConnectorWear("worn", folder);
            Check("Connector wear: kept between starts; days that make no sense are dropped",
                  again.Days.Count == 6 && again.Check(day0.AddDays(21)) == imbalance && edited.Days.Count == 0,
                  $"{again.Days.Count} days back; same warning {again.Check(day0.AddDays(21)) == imbalance}; edited: {edited.Days.Count} days");

            // Warned at +0.08, it stays until the rise is under half that: a mean hovering at the line raised and cleared it each minute.
            var hover = new ConnectorWear("hover", folder);
            Days(hover, day0, 4, 30, 1.07, 24);
            Days(hover, day0.AddDays(20), 1, 60, 1.155, 24);
            bool on = hover.Check(day0.AddDays(20)) is not null;
            Days(hover, day0.AddDays(21), 1, 60, 1.14, 24);  // +0.07: under the line, over half of it
            bool held = hover.Check(day0.AddDays(21)) is not null;
            Days(hover, day0.AddDays(22), 1, 60, 1.10, 24);  // +0.03
            bool off = hover.Check(day0.AddDays(22)) is null;
            Days(hover, day0.AddDays(23), 1, 60, 1.14, 24);  // +0.07 again: not back on until +0.08
            bool stillOff = hover.Check(day0.AddDays(23)) is null;
            Check("Connector wear: once warned it holds until the rise is under half the line, and comes back only at the line",
                  on && held && off && stillOff, $"on {on}; held at +0.07 {held}; off at +0.03 {off}; still off at +0.07 {stillOff}");

            var engine = new AlertEngine();
            engine.Connector.Wear(imbalance);
            bool raised = engine.Active.Any(a => a.Key == "wear" && a.Severity == AlertSeverity.Warning && !a.CutsPower);
            engine.Connector.Wear(null);
            Check("Connector wear: a warning (no power cut) until the readings recover",
                  raised && engine.Active.All(a => a.Key != "wear"), $"raised {raised}; cleared {engine.Active.All(a => a.Key != "wear")}");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void GameSessionsCheck()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"retweak-sim-sessions-{Environment.ProcessId}");
        Directory.CreateDirectory(folder);
        try
        {
            var info = new GpuInfo(0, "Simulated card", 0, 0, 0, 0);
            var t0 = new DateTime(2026, 12, 20, 20, 0, 0);
            var log = new GameSessions("card", folder);
            GameSession? Play(int from, int seconds, bool gaming, string? game, double core = 60, double watts = 200, int fan = 40, bool closing = false)
            {
                GameSession? last = null;
                for (int i = from; i < from + seconds; i++)
                    last ??= log.Add(t0.AddSeconds(i), gaming, game,
                                     new GpuSnapshot(t0, info, null, null, null, null, null, watts, null, [], null, null, null, CoreTempPreciseC: core), fan, closing);
                return last;
            }
            Play(0, 89, true, "Roblox", core: 65, watts: 180, fan: 45);
            Play(89, 1, true, null, core: 71, watts: 220, fan: 55); // a lobby second: no name, the session goes on
            Play(90, 20, true, "Roblox", core: 40, watts: 40, fan: 30, closing: true); // closed, Gaming waits 20 s: not play time
            var roblox = Play(110, 1, false, null);
            Play(91 + 20, 30, true, "Roblox");
            var tooShort = Play(121 + 20, 1, false, null);
            Play(122 + 20, 70, true, "Roblox");
            var switched = Play(192 + 20, 1, true, "KINGDOM HEARTS II FINAL MIX"); // another game: Roblox's session ends
            Play(193 + 20, 80, true, "KINGDOM HEARTS II FINAL MIX");
            var unnamed = Play(273 + 20, 1, false, null) is not null && Play(274 + 20, 120, true, null) is null && Play(394 + 20, 1, false, null) is null; // KH ends; a benchmark by load
            log.End();
            var reloaded = new GameSessions("card", folder).All;
            Check("Game sessions: one per game played, its peaks and average power, the 20 s wait after closing left out; under a minute or no game named dropped; kept across starts",
                  roblox is { Game: "Roblox", Seconds: 90, CoreMaxC: 71, FanMaxPercent: 55 } && roblox.PowerAvgW == 180
                  && unnamed && tooShort is null && switched is { Game: "Roblox", Seconds: 70 }
                  && reloaded.Select(g => g.Game).SequenceEqual(["KINGDOM HEARTS II FINAL MIX", "Roblox", "Roblox"]),
                  $"{roblox?.Game} {roblox?.Seconds} s {roblox?.CoreMaxC} °C {roblox?.PowerAvgW} W {roblox?.FanMaxPercent} %; short {tooShort?.Seconds}; " +
                  $"switched {switched?.Game} {switched?.Seconds} s; saved {string.Join(", ", reloaded.Select(g => $"{g.Game} {g.Seconds} s"))}");
            string cutFolder = Path.Combine(folder, "cut");
            Directory.CreateDirectory(cutFolder);
            log = new GameSessions("card", cutFolder);
            Play(1000, 200, true, "Roblox");
            // Killed here, as at a Windows shutdown: no End. The last whole minute is on disk.
            var killed = new GameSessions("card", cutFolder).All;
            var playing = log.Playing;
            var ended = Play(1200, 1, false, "Roblox");
            var finished = new GameSessions("card", cutFolder).All;
            Check("Game sessions: ended by Windows it keeps all but the last minute, once; the one in progress shows as playing",
                  killed is [{ Seconds: 180 }] && playing is { Seconds: 200 } && ended is { Seconds: 200 } && log.Playing is null && finished is [{ Seconds: 200 }],
                  $"killed: {string.Join(", ", killed.Select(g => $"{g.Seconds} s"))}; playing {playing?.Seconds} s; ended {ended?.Seconds} s; "
                  + $"saved {string.Join(", ", finished.Select(g => $"{g.Seconds} s"))}");
            var totals = GameSessions.Totals([new(t0, 100, "A", 60, 70, null, 100, 40), new(t0.AddDays(1), 300, "a", 65, null, null, 200, 30),
                                              new(t0, 50, "B", null, null, null, null, null), new(t0, 600, "A", 50, 60, null, null, null)]);
            Check("Game sessions: totals add up the time, keep the highest peaks and average the power over the time it was read",
                  totals.Count == 2 && totals[0] is { Sessions: 3, Total: { Game: "A", Seconds: 1000, CoreMaxC: 65, HotspotMaxC: 70, MemoryMaxC: null, PowerAvgW: 175, FanMaxPercent: 40 } }
                  && totals[1] is { Sessions: 1, Total: { Game: "B", PowerAvgW: null } } && GameSessions.Totals([]).Count == 0,
                  string.Join("; ", totals.Select(t => $"{t.Sessions}x {t.Total}")));
            Check("Game sessions: the summary reads plainly",
                  GameSessions.Describe(roblox!) == "1 min · core up to 71 °C · 180 W average · fans up to 55 %", GameSessions.Describe(roblox!));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void FanWearCheck()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"retweak-sim-fanwear-{Environment.ProcessId}");
        Directory.CreateDirectory(folder);
        try
        {
            static FanMinuteSummary Minute(int percent, int[] rpm, int min = -1, int driverTicks = 0, int failsafe = 0) =>
                new("Gaming", 70, 61, percent, percent, min < 0 ? percent : min, 0, 0, driverTicks, failsafe,
                    null, null, null, null, null, null, null, null, FanRpmAvg: rpm);
            var day0 = new DateOnly(2026, 11, 1);
            void Run(FanWear w, DateOnly day, int minutes, int percent, params int[] rpm)
            {
                for (int m = 0; m < minutes; m++) w.Add(Minute(percent, rpm), day);
            }

            // As this RTX 5080 Astral ran at 30 %: 502 and 549 RPM, within ~1 % over weeks.
            var steady = new FanWear("card", folder);
            Run(steady, day0, 20, 30, 502, 549);
            string? learning = steady.Check(day0);
            Run(steady, day0.AddDays(1), 20, 30, 502, 549);
            Run(steady, day0.AddDays(10), 30, 30, 499, 545);
            string? fine = steady.Check(day0.AddDays(10));
            bool skipped = !steady.Add(Minute(30, [502, 549], min: 28), day0) && !steady.Add(Minute(30, [502, 549], driverTicks: 5), day0)
                           && !steady.Add(Minute(30, [502, 549], failsafe: 1), day0) && !steady.Add(Minute(30, [0, 549]), day0);
            Check("Fan wear: no warning while it learns, nor when each fan holds its RPM; changing, driver, failsafe and 0 RPM minutes aren't counted",
                  learning is null && fine is null && skipped, $"learning: {learning ?? "quiet"}; steady: {fine ?? "quiet"}; skipped {skipped}");

            // Fan 2 slowing at the same 30 %: warned at -9 %, held at -4.4 % (over half the line), cleared at -1.6 %.
            var worn = new FanWear("worn", folder);
            Run(worn, day0, 40, 30, 502, 549);
            Run(worn, day0.AddDays(20), 30, 30, 502, 500);
            string? warned = worn.Check(day0.AddDays(20));
            Run(worn, day0.AddDays(21), 30, 30, 502, 525);
            bool held = worn.Check(day0.AddDays(21)) is not null;
            Run(worn, day0.AddDays(22), 30, 30, 502, 540);
            bool cleared = worn.Check(day0.AddDays(22)) is null;
            // Speeds aren't mixed: a baseline at 30 % and only 40 % since says nothing.
            var mixed = new FanWear("mixed", folder);
            Run(mixed, day0, 40, 30, 502, 549);
            Run(mixed, day0.AddDays(5), 40, 40, 871, 871);
            string? apart = mixed.Check(day0.AddDays(5));
            Check("Fan wear: a fan 9 % under its own RPM at the same speed warns, holds over half the line, clears; speeds aren't mixed",
                  warned?.Contains("Fan 2") == true && warned.Contains("500 RPM at 30 %") && held && cleared && apart is null,
                  $"warned: {warned ?? "quiet"} | held {held}; cleared {cleared}; 30 % against 40 %: {apart ?? "quiet"}");

            // Kept between starts; nonsense dropped; a minute with a fan's reading missing isn't added to the day.
            worn.Save();
            var again = new FanWear("worn", folder);
            bool shifted = !again.Add(Minute(30, [502]), day0.AddDays(22));
            string path = Path.Combine(folder, "fan-wear.json");
            File.WriteAllText(path, File.ReadAllText(path).Replace("\"Percent\":30", "\"Percent\":300"));
            var edited = new FanWear("worn", folder);
            Check("Fan wear: kept between starts; days that make no sense are dropped; a shorter RPM list isn't added",
                  again.Days.Count == 4 && shifted && edited.Days.Count == 0, $"{again.Days.Count} days back; shorter list refused {shifted}; edited: {edited.Days.Count} days");

            // Its own source: a Fan alert cuts power and clocks (GpuControl.PowerGuard), a slow trend must not.
            var engine = new AlertEngine();
            engine.Gpu.FanWear(warned);
            var alert = engine.Active.FirstOrDefault(a => a.Key == "fan:wear");
            engine.Gpu.FanWear(null);
            Check("Fan wear: a warning of its own source (not Fan, which cuts power), cleared with the readings",
                  alert is { Severity: AlertSeverity.Warning, Source: AlertSource.FanWear } && engine.Active.All(a => a.Key != "fan:wear"),
                  $"source {alert?.Source}; cleared {engine.Active.All(a => a.Key != "fan:wear")}");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void SettingRulesCheck()
    {
        // The license the app and the CLI show is the real one, filled in, and the disclaimer asks for it (2026-11-19).
        string license = License.Text;
        bool licenseShipped = license.Contains("Personal and Non-Commercial Use License (PNC-1.2)") && license.Contains("Copyright (c) 2026 SpaceJamp")
                              && license.Contains("## 18. Acceptance") && !license.Contains("PLACEHOLDER") && !license.Contains("[INSERT")
                              && !license.Contains("[STATE]");
        string disclaimer = string.Join(" ", DisclaimerTerms.Sections.Select(x => x.Body));
        bool disclaimerNamesIt = disclaimer.Contains("PNC-1.2") && !disclaimer.Contains("GNU General Public License") && DisclaimerTerms.Version >= 2;
        Check("License: the full PNC-1.2 text ships in the build, filled in, and the disclaimer asks for it",
              licenseShipped && disclaimerNamesIt, $"full text shipped {licenseShipped} ({license.Length} chars); disclaimer names it {disclaimerNamesIt}");
        bool flagNotValue = Args.Value(["--replay", "--debug"], "--replay") is null && Args.Value(["--replay", "run.csv"], "--replay") == "run.csv"
                            && Args.Value(["--set", "CoreClockOffsetMhz", "-100"], "--set", 2) == "-100";
        bool unknownCaught = Args.Unknown(["--fna", "50"]) == "--fna" && Args.Unknown(["--set", "CoreClockOffsetMhz", "-100", "--debug"]) is null;
        Check("CLI arguments: a flag isn't taken as an option's value, and an unknown flag is caught", flagNotValue && unknownCaught,
              $"flag not a value {flagNotValue}, unknown caught {unknownCaught}");
        // Every property settings.json gets is one it can set back: a computed helper (UnknownProfile) was written into
        // the file as if it were a setting (2026-11-17).
        static IEnumerable<string> Computed(Type t) => t.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), true).Length == 0
                        && p.GetIndexParameters().Length == 0 && !p.CanWrite && p.Name != "EqualityContract")
            .Select(p => $"{t.Name}.{p.Name}");
        var computed = new[] { typeof(AppSettings), typeof(FanOptions), typeof(AlertOptions), typeof(ActivityProfile) }.SelectMany(Computed).ToList();
        Check("Settings: every property written to settings.json is a setting (none computed)", computed.Count == 0,
              computed.Count == 0 ? "none" : string.Join(", ", computed));
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        // A base where no rule between fields trips at an edge: failsafes at their tops, targets at their floors, undervolt on.
        var fansBase = new FanOptions
        {
            FailsafeTempC = 110, FailsafeHotspotC = 125, FailsafeMemoryC = 125, SmartTargetHotspotC = 30, SmartTargetCoreC = 35,
            Activities = FanOptions.DefaultActivities.ToDictionary(a => a.Key, a => a.Value with { TargetHotspotC = 30 }),
        };
        FanOptions WithGaming(ActivityProfile p) =>
            fansBase with { Activities = new Dictionary<ActivityKind, ActivityProfile>(fansBase.Activities) { [ActivityKind.Gaming] = p } };
        var wrong = new List<string>();
        int edges = 0;
        void Edges<T>(IEnumerable<SettingRule<T>> rules, T section, Func<T, string?> validate)
        {
            foreach (var r in rules)
            {
                double step = r.Whole ? 1 : 0.01;
                foreach (var (v, ok) in new[] { (r.Min, true), (r.Min - step, false), (r.Max, true), (r.Max + step, false) })
                {
                    if (double.IsInfinity(v)) continue; // one-sided: the other side is a rule between fields
                    edges++;
                    string? why = validate(r.Set(section, v));
                    if ((why is null) != ok) wrong.Add($"{r.Path} = {v}: {why ?? "accepted"}");
                }
                if (r.Off is double off && validate(r.Set(section, off)) is { } offWhy) wrong.Add($"{r.Path} = {off} (off): {offWhy}");
            }
        }
        Edges(FanOptions.Rules, fansBase, f => f.Validate());
        Edges(FanOptions.ActivityRules, fansBase.Activities[ActivityKind.Gaming], p => WithGaming(p).Validate());
        Edges(AlertOptions.Rules, new AlertOptions(), o => o.Validate());
        Edges(AppSettings.Rules, new AppSettings { UndervoltEnabled = true, Fans = fansBase }, s => s.Problem());
        Check("Settings rules: every table range is what Validate accepts, at both edges", wrong.Count == 0 && edges > 150,
              wrong.Count == 0 ? $"{edges} edges checked" : string.Join(" | ", wrong));

        var outOfRange = FanOptions.Rules.Where(r => !r.InRange(r.Get(new FanOptions()))).Select(r => r.Path)
            .Concat(FanOptions.ActivityRules.SelectMany(r => FanOptions.DefaultActivities.Where(a => !r.InRange(r.Get(a.Value))).Select(a => $"{a.Key} {r.Name}")))
            .Concat(AlertOptions.Rules.Where(r => !r.InRange(r.Get(new AlertOptions()))).Select(r => r.Path))
            .Concat(AppSettings.Rules.Where(r => !r.InRange(r.Get(new AppSettings()))).Select(r => r.Path)).ToList();
        Check("Settings rules: every default is in its range", outOfRange.Count == 0, outOfRange.Count == 0 ? "all in range" : string.Join(", ", outOfRange));

        // Brought into range on load (Checked reads the table): to the nearest edge, the rest of the section kept, said once per repair.
        string dir = Path.Combine(Path.GetTempPath(), $"retweak-rules-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var repaired = new List<string>();
        try
        {
            string file = Path.Combine(dir, "settings.json");
            foreach (var r in FanOptions.Rules.Where(r => r.OnLoad == OutOfRange.Clamp))
                foreach (var (v, edge) in new[] { (r.Max + 50, r.Max), (r.Min - 50, r.Min) })
                {
                    File.WriteAllText(file, $"{{ \"PowerLimitPercent\": 85, \"Fans\": {{ \"Mode\": 2, \"{r.Name}\": {v.ToString(inv)} }} }}");
                    var (loaded, problems, _, _) = AppSettings.Load(file);
                    string said = $"{r.Repair} was brought into {string.Join(" and ", FanOptions.Rules.Where(x => x.Repair == r.Repair).Select(x => x.Range))}";
                    if (r.Get(loaded.Fans) != edge || loaded.Fans.Mode != FanMode.Curve || loaded.PowerLimitPercent != 85 || !problems.Contains(said))
                        repaired.Add($"{r.Name} {v} -> {r.Get(loaded.Fans)} ({string.Join("; ", problems)})");
                }
            foreach (var r in FanOptions.ActivityRules.Where(r => r.OnLoad == OutOfRange.Drop))
            {
                File.WriteAllText(file, $"{{ \"Fans\": {{ \"Activities\": {{ \"Desktop\": {{ \"TargetHotspotC\": 60, \"Priority\": 0, \"LeadSeconds\": 0, \"{r.Name}\": 1 }} }} }} }}");
                var (loaded, problems, _, _) = AppSettings.Load(file);
                var desktop = loaded.Fans.Activities[ActivityKind.Desktop];
                if (r.Get(desktop) is not null || desktop.TargetHotspotC != 60 || !problems.Contains($"an activity {r.Repair} outside {r.Range} was dropped"))
                    repaired.Add($"{r.Name} 1 -> {r.Get(desktop)} ({string.Join("; ", problems)})");
            }
            var power = AppSettings.Rules.Single(r => r.Name == nameof(AppSettings.PowerLimitPercent));
            File.WriteAllText(file, "{ \"PowerLimitPercent\": 300 }");
            var loadedPower = AppSettings.Load(file);
            if (loadedPower.Settings.PowerLimitPercent != power.Max || !loadedPower.Problems.Contains($"power limit 300% reset to {power.Max}%"))
                repaired.Add($"power 300 -> {loadedPower.Settings.PowerLimitPercent} ({string.Join("; ", loadedPower.Problems)})");
        }
        finally { Directory.Delete(dir, recursive: true); }
        Check("Settings rules: a value the table repairs on load lands on the nearest edge, the rest kept, said in one line",
              repaired.Count == 0, repaired.Count == 0 ? "each Fans clamp both ways, each activity drop, the power limit" : string.Join(" | ", repaired));

        // The README's numbers are the table's (they were copied by hand).
        string? readme = null;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null && readme is null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "README.md")) && Directory.Exists(Path.Combine(d.FullName, "src", "ReTweak.Core")))
                readme = File.ReadAllText(Path.Combine(d.FullName, "README.md")).Replace("\r\n", "\n");
        SettingRule<FanOptions> Fan(string name) => FanOptions.Rules.Single(r => r.Name == name);
        var fanDefaults = new FanOptions();
        var powerRule = AppSettings.Rules.Single(r => r.Name == nameof(AppSettings.PowerLimitPercent));
        var coreOffset = AppSettings.Rules.Single(r => r.Name == nameof(AppSettings.CoreClockOffsetMhz));
        string[] stated =
        [
            $"({powerRule.Range} of the card's default",
            $"**top point** ({Fan(nameof(FanOptions.SmartCurveTopC)).Get(fanDefaults):0} °C by default",
            $"curve: top point\" ({Fan(nameof(FanOptions.SmartCurveTopC)).Range})",
            $"\"fan at the top point\" ({Fan(nameof(FanOptions.SmartCurveTopPercent)).Get(fanDefaults):0} % by default)",
            $"They come back {Fan(nameof(FanOptions.SmartIdleStopGapC)).Get(fanDefaults):0} °C higher",
            $"up to +{coreOffset.Max:0}",
        ];
        var missing = readme is null ? [] : stated.Where(t => !readme.Contains(t)).ToList();
        Check("Settings rules: the README's ranges and defaults are the table's", missing.Count == 0,
              readme is null ? "README.md not found above the build: not checked" : missing.Count == 0 ? $"{stated.Length} stated" : "missing: " + string.Join(" | ", missing));

        // Fixes that came with the table. Import read any size (Load caps at 1 MB); this PC's own are every ThisPc property;
        // a file too big to read has no .bad copy (the window said it had); a flag after --replay isn't its file.
        string fixDir = Path.Combine(Path.GetTempPath(), $"retweak-rules-fix-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fixDir);
        try
        {
            string export = Path.Combine(fixDir, "export.json"), big = Path.Combine(fixDir, "big.json"), bigSettings = Path.Combine(fixDir, "settings.json");
            var mine = new AppSettings { DisclaimerVersion = 1, ServicePromptShown = true, LogFolder = "/mine", DiagnosticsLevel = DiagLevel.Info,
                                         Fans = new FanOptions { GameFolders = [Path.GetFullPath(fixDir)] } };
            var other = new AppSettings { PowerLimitPercent = 80, Fans = new FanOptions { FixedPercent = 40 } };
            other.Export(export);
            var back = AppSettings.Import(export, mine, out string? backWhy);
            bool keptOwn = backWhy is null && back is { PowerLimitPercent: 80, Fans.FixedPercent: 40, DisclaimerVersion: 1, ServicePromptShown: true,
                                                         LogFolder: "/mine", DiagnosticsLevel: DiagLevel.Info }
                           && back.Fans.GameFolders.SequenceEqual(mine.Fans.GameFolders);
            string text = File.ReadAllText(export).TrimEnd();
            File.WriteAllText(big, text[..^1] + new string(' ', 1024 * 1024) + "}");
            bool bigRefused = AppSettings.Import(big, mine, out string? bigWhy) is null && bigWhy?.Contains("over 1024 kB") == true;
            File.Copy(big, bigSettings);
            var bigLoad = AppSettings.Load(bigSettings);
            bool noCopy = bigLoad is { Unreadable: true, KeptBadCopy: false } && !File.Exists(bigSettings + ".bad");
            Check("Settings rules: import keeps every one of this PC's own and refuses a file over 1 MB; no .bad claimed for an unread file",
                  keptOwn && bigRefused && noCopy,
                  $"kept this PC's own {keptOwn} ({backWhy ?? "imported"}); over 1 MB: {bigWhy ?? "IMPORTED"}; too big to read: " +
                  $"unreadable {bigLoad.Unreadable}, copy claimed {bigLoad.KeptBadCopy}");
        }
        finally { Directory.Delete(fixDir, recursive: true); }
    }

    private static ConnectorReading Pins(Func<int, double> v, Func<int, double> a) =>
        new(Enumerable.Range(1, ConnectorReading.PinCount).Select(p => new PinReading(p, Math.Round(v(p), 3), Math.Round(a(p), 2), true)).ToList());
}
