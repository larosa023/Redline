using Redline.Core.Alerts;
using Redline.Core.Cpu;
using Redline.Core.Gpu;
using Xunit;

namespace Redline.Core.Tests.Alerts;

public class AlertTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    static SensorSnapshot Snap(int sec, double? memTemp = null, double gpuTemp = 60, double? rpm = 1500, double? cpuTemp = null) =>
        SensorSnapshot.From(T0.AddSeconds(sec),
            new Telemetry(T0, 2500, 10500, gpuTemp, null, 300, 90, 50, rpm, 4096) { MemTempC = memTemp, VramTotalMb = 24576 },
            cpuTemp is null ? null : new CpuState("cpu", cpuTemp, 20, 5000, 100, false), null);

    static readonly AlertRule Mem = new("m", AlertSensor.MemoryTemp, AlertWhen.Above, 100, ForSeconds: 5);

    [Fact]
    public void FiresOnlyAfterHeldForItsTime()
    {
        var e = new AlertEvaluator();
        for (var s = 0; s < 5; s++) Assert.Empty(e.Evaluate(Snap(s, memTemp: 102), [Mem]));
        var f = Assert.Single(e.Evaluate(Snap(5, memTemp: 102), [Mem]));
        Assert.Contains("102", f.Message);
    }

    [Fact]
    public void BriefSpike_DoesNotFire()
    {
        var e = new AlertEvaluator();
        Assert.Empty(e.Evaluate(Snap(0, memTemp: 105), [Mem]));
        Assert.Empty(e.Evaluate(Snap(3, memTemp: 90), [Mem]));
        Assert.Empty(e.Evaluate(Snap(6, memTemp: 105), [Mem]));
        Assert.Empty(e.Evaluate(Snap(9, memTemp: 105), [Mem]));
    }

    [Fact]
    public void FiresOnce_ThenWaitsForRecoveryAndCooldown()
    {
        var e = new AlertEvaluator();
        e.Evaluate(Snap(0, memTemp: 102), [Mem]);
        Assert.Single(e.Evaluate(Snap(6, memTemp: 102), [Mem]));
        Assert.Empty(e.Evaluate(Snap(60, memTemp: 102), [Mem]));              // still hot: no repeat
        Assert.Empty(e.Evaluate(Snap(61, memTemp: 99.5), [Mem]));             // inside the recovery margin
        Assert.Empty(e.Evaluate(Snap(62, memTemp: 102), [Mem]));
        e.Evaluate(Snap(70, memTemp: 90), [Mem]);                             // recovered
        e.Evaluate(Snap(80, memTemp: 102), [Mem]);
        Assert.Empty(e.Evaluate(Snap(90, memTemp: 102), [Mem]));              // within 10-minute cooldown
        e.Evaluate(Snap(700, memTemp: 90), [Mem]);
        e.Evaluate(Snap(701, memTemp: 102), [Mem]);
        Assert.Single(e.Evaluate(Snap(707, memTemp: 102), [Mem]));
    }

    [Fact]
    public void MissingSensor_NeverFires()
    {
        var e = new AlertEvaluator();
        for (var s = 0; s < 30; s++) Assert.Empty(e.Evaluate(Snap(s, memTemp: null), [Mem]));
    }

    [Fact]
    public void Disabled_NeverFires()
    {
        var e = new AlertEvaluator();
        for (var s = 0; s < 30; s++) Assert.Empty(e.Evaluate(Snap(s, memTemp: 120), [Mem with { Enabled = false }]));
    }

    [Fact]
    public void Below_Works()
    {
        var e = new AlertEvaluator();
        var r = new AlertRule("fps", AlertSensor.GpuLoad, AlertWhen.Below, 95, 2);
        e.Evaluate(Snap(0), [r]);
        e.Evaluate(Snap(1), [r]);
        Assert.Single(e.Evaluate(Snap(2), [r]));
    }

    [Fact]
    public void FanStoppedWhileHot_UsesRpmAndTemperature()
    {
        var r = AlertRule.Defaults.Single(x => x.Sensor == AlertSensor.FanStoppedWhileHot);
        var e = new AlertEvaluator();
        for (var s = 0; s <= 20; s++) Assert.Empty(e.Evaluate(Snap(s, gpuTemp: 80, rpm: 1500), [r]));   // spinning
        for (var s = 0; s <= 20; s++) Assert.Empty(new AlertEvaluator().Evaluate(Snap(s, gpuTemp: 45, rpm: 0), [r]));  // cool + stopped is normal
        var e2 = new AlertEvaluator();
        var any = Enumerable.Range(0, 12).SelectMany(s => e2.Evaluate(Snap(s, gpuTemp: 75, rpm: 0), [r])).ToList();
        Assert.Single(any);
        Assert.Contains("0 RPM", any[0].Message);
    }

    [Fact]
    public void Defaults_AreValid_AndCpuAlertStartsOff()
    {
        Assert.All(AlertRule.Defaults, r => Assert.Empty(r.Validate()));
        Assert.False(AlertRule.Defaults.Single(r => r.Sensor == AlertSensor.CpuTemp).Enabled);
    }

    [Fact]
    public void Validate_RejectsNonsense()
    {
        Assert.NotEmpty((Mem with { ForSeconds = 0 }).Validate());
        Assert.NotEmpty((Mem with { Threshold = double.NaN }).Validate());
        Assert.NotEmpty((Mem with { Id = "" }).Validate());
        Assert.NotEmpty(new AlertRule("x", AlertSensor.FanStoppedWhileHot, AlertWhen.Below, 70).Validate());
    }

    [Fact]
    public void Snapshot_ComputesPercentages()
    {
        var s = SensorSnapshot.From(T0, new Telemetry(T0, 1, 1, 50, null, 200, 10, null, null, 12288) { VramTotalMb = 24576, PowerLimitW = 400 },
            new CpuState("c", 60, 10, null, null, false) { RamUsedGb = 16, RamTotalGb = 64 }, 144);
        Assert.Equal(50, s.Values[AlertSensor.VramUsePct]);
        Assert.Equal(50, s.Values[AlertSensor.PowerLimitUse]);
        Assert.Equal(25, s.Values[AlertSensor.RamUsePct]);
        Assert.Equal(144, s.Values[AlertSensor.Fps]);
        Assert.False(s.Values.ContainsKey(AlertSensor.FanStoppedWhileHot));
    }
}
