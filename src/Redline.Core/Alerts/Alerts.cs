using Redline.Core.Cpu;
using Redline.Core.Gpu;

namespace Redline.Core.Alerts;

/// <summary>Sensors an alert can watch. Units: °C, W, %, RPM, FPS.</summary>
public enum AlertSensor
{
    GpuTemp, Hotspot, MemoryTemp, GpuPower, PowerLimitUse, GpuLoad, VramUsePct, FanRpm, FanPct,
    CpuTemp, CpuPower, CpuLoad, RamUsePct, Fps,
    /// <summary>GPU fans report 0 RPM while the GPU is at or above the threshold temperature.</summary>
    FanStoppedWhileHot,
}

public enum AlertWhen { Above, Below }

/// <summary>Notify when a sensor stays past a threshold. Alerts only notify; they never change settings.</summary>
public sealed record AlertRule(string Id, AlertSensor Sensor, AlertWhen When, double Threshold, int ForSeconds = 5, bool Enabled = true)
{
    public const int MaxRules = 20;

    public static IReadOnlyList<AlertRule> Defaults { get; } =
    [
        new("fan-stopped", AlertSensor.FanStoppedWhileHot, AlertWhen.Above, 70, 10),
        new("memory-hot", AlertSensor.MemoryTemp, AlertWhen.Above, 100, 10),
        new("hotspot-hot", AlertSensor.Hotspot, AlertWhen.Above, 100, 10),
        new("cpu-hot", AlertSensor.CpuTemp, AlertWhen.Above, 95, 30, Enabled: false),
    ];

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(Id) || Id.Length > 40) e.Add("Alert needs a short id.");
        if (ForSeconds is < 1 or > 3600) e.Add("An alert must wait between 1 second and 1 hour.");
        if (double.IsNaN(Threshold) || double.IsInfinity(Threshold) || Threshold is < -50 or > 100_000) e.Add("That threshold isn't a usable number.");
        if (Sensor == AlertSensor.FanStoppedWhileHot && When != AlertWhen.Above) e.Add("A stopped-fan alert watches for the card getting hotter.");
        return e;
    }
}

/// <summary>One reading of everything an alert can watch. Null = this PC doesn't report it.</summary>
public sealed record SensorSnapshot(DateTimeOffset At, IReadOnlyDictionary<AlertSensor, double> Values)
{
    public static SensorSnapshot From(DateTimeOffset at, Telemetry? g, CpuState? c, double? fps)
    {
        var v = new Dictionary<AlertSensor, double>();
        if (g is not null)
        {
            v[AlertSensor.GpuTemp] = g.TempC;
            v[AlertSensor.GpuPower] = g.PowerW;
            v[AlertSensor.GpuLoad] = g.UsagePct;
            if (g.HotspotC is { } h) v[AlertSensor.Hotspot] = h;
            if (g.MemTempC is { } m) v[AlertSensor.MemoryTemp] = m;
            if (g.PowerLimitUsePct is { } pl) v[AlertSensor.PowerLimitUse] = pl;
            if (g.VramTotalMb is > 0) v[AlertSensor.VramUsePct] = g.VramUsedMb / g.VramTotalMb.Value * 100;
            if (g.FanRpm is { } rpm) v[AlertSensor.FanRpm] = rpm;
            if (g.FanPct is { } fp) v[AlertSensor.FanPct] = fp;
            if (g.FanRpm is { } r2) v[AlertSensor.FanStoppedWhileHot] = r2 <= 0 ? g.TempC : double.NegativeInfinity;
        }
        if (c is not null)
        {
            v[AlertSensor.CpuLoad] = c.UsagePct;
            if (c.PackageTempC is { } ct) v[AlertSensor.CpuTemp] = ct;
            if (c.PackagePowerW is { } cp) v[AlertSensor.CpuPower] = cp;
            if (c.RamUsedGb is { } used && c.RamTotalGb is > 0) v[AlertSensor.RamUsePct] = used / c.RamTotalGb.Value * 100;
        }
        if (fps is { } f) v[AlertSensor.Fps] = f;
        return new SensorSnapshot(at, v);
    }
}

public sealed record AlertFired(AlertRule Rule, double Value, string Title, string Message);

/// <summary>
/// Checks rules against each reading. A rule fires once the condition has held for its time, then stays quiet until
/// the reading has clearly recovered and at least <see cref="Cooldown"/> has passed.
/// </summary>
public sealed class AlertEvaluator
{
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);

    sealed class RuleState { public DateTimeOffset? Since; public bool Fired; public DateTimeOffset? LastFired; }
    readonly Dictionary<string, RuleState> _state = new();

    public IReadOnlyList<AlertFired> Evaluate(SensorSnapshot s, IEnumerable<AlertRule> rules)
    {
        var fired = new List<AlertFired>();
        var seen = new HashSet<string>();
        foreach (var r in rules)
        {
            if (!seen.Add(r.Id)) continue;
            if (!_state.TryGetValue(r.Id, out var st)) _state[r.Id] = st = new RuleState();
            if (!r.Enabled || !s.Values.TryGetValue(r.Sensor, out var v)) { st.Since = null; continue; }

            var past = r.When == AlertWhen.Above ? v >= r.Threshold : v <= r.Threshold;
            if (!past)
            {
                st.Since = null;
                if (st.Fired && Recovered(r, v)) st.Fired = false;
                continue;
            }
            st.Since ??= s.At;
            if (st.Fired || s.At - st.Since.Value < TimeSpan.FromSeconds(r.ForSeconds)) continue;
            if (st.LastFired is { } lf && s.At - lf < Cooldown) continue;
            st.Fired = true;
            st.LastFired = s.At;
            fired.Add(new AlertFired(r, v, Title(r), Message(r, v)));
        }
        foreach (var k in _state.Keys.Where(k => !seen.Contains(k)).ToList()) _state.Remove(k);
        return fired;
    }

    static bool Recovered(AlertRule r, double v)
    {
        var margin = Math.Max(1, Math.Abs(r.Threshold) * 0.03);
        return r.When == AlertWhen.Above ? v < r.Threshold - margin : v > r.Threshold + margin;
    }

    public static string SensorName(AlertSensor s) => s switch
    {
        AlertSensor.GpuTemp => "GPU temperature", AlertSensor.Hotspot => "GPU hotspot", AlertSensor.MemoryTemp => "GPU memory temperature",
        AlertSensor.GpuPower => "GPU power", AlertSensor.PowerLimitUse => "GPU power limit use", AlertSensor.GpuLoad => "GPU load",
        AlertSensor.VramUsePct => "Video memory use", AlertSensor.FanRpm => "GPU fan speed (RPM)", AlertSensor.FanPct => "GPU fan speed (%)",
        AlertSensor.CpuTemp => "CPU temperature", AlertSensor.CpuPower => "CPU power", AlertSensor.CpuLoad => "CPU load",
        AlertSensor.RamUsePct => "RAM use", AlertSensor.Fps => "Frame rate", AlertSensor.FanStoppedWhileHot => "GPU fans stopped while warm",
        _ => s.ToString(),
    };

    public static string Unit(AlertSensor s) => s switch
    {
        AlertSensor.GpuTemp or AlertSensor.Hotspot or AlertSensor.MemoryTemp or AlertSensor.CpuTemp or AlertSensor.FanStoppedWhileHot => "°C",
        AlertSensor.GpuPower or AlertSensor.CpuPower => "W",
        AlertSensor.FanRpm => "RPM",
        AlertSensor.Fps => "FPS",
        _ => "%",
    };

    static string Title(AlertRule r) => r.Sensor == AlertSensor.FanStoppedWhileHot ? "GPU fans aren't spinning" : $"{SensorName(r.Sensor)} alert";

    static string Message(AlertRule r, double v) => r.Sensor == AlertSensor.FanStoppedWhileHot
        ? $"Your graphics card is at {v:0} °C but its fans report 0 RPM. If this keeps happening, check that nothing is blocking them."
        : $"{SensorName(r.Sensor)} is {v:0.#} {Unit(r.Sensor)}, {(r.When == AlertWhen.Above ? "above" : "below")} your alert at {r.Threshold:0.#} {Unit(r.Sensor)}.";
}
