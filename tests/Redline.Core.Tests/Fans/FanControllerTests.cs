using Redline.Core.Fans;
using Xunit;

namespace Redline.Core.Tests.Fans;

public class FanControllerTests
{
    static FanCurve Curve(int h = 3, int? zero = null) =>
        new([new(30, 30), new(50, 40), new(65, 55), new(75, 75), new(85, 100)]) { HysteresisC = h, ZeroRpmBelowC = zero };

    static int Pct(FanCommand c) => Assert.IsType<FanCommand.SetPercent>(c).Pct;

    [Fact]
    public void RisingTemperature_FollowsCurveImmediately()
    {
        var f = new FanController();
        Assert.Equal(55, Pct(f.Step(65, Curve())));
        Assert.Equal(75, Pct(f.Step(75, Curve())));
    }

    [Fact]
    public void SmallDrop_HoldsSpeed_ThenFollowsOnceCooledEnough()
    {
        var f = new FanController();
        f.Step(75, Curve(h: 3));
        Assert.Equal(75, Pct(f.Step(74, Curve(h: 3))));
        Assert.Equal(75, Pct(f.Step(73, Curve(h: 3))));
        Assert.Equal(Curve().Evaluate(72), Pct(f.Step(72, Curve(h: 3))));
    }

    [Fact]
    public void NoSmoothing_FollowsCurveBothWays()
    {
        var f = new FanController();
        f.Step(75, Curve(h: 0));
        Assert.Equal(Curve().Evaluate(74), Pct(f.Step(74, Curve(h: 0))));
    }

    [Fact]
    public void NeverBelowCurve_ForAnyTemperaturePath()
    {
        var rng = new Random(42);
        var f = new FanController();
        var c = Curve(h: 8);
        double t = 50;
        for (var i = 0; i < 5000; i++)
        {
            t = Math.Clamp(t + rng.Next(-4, 5), 20, 100);
            Assert.True(Pct(f.Step(t, c)) >= c.Evaluate(t), $"at {t} °C");
        }
    }

    [Fact]
    public void ZeroRpm_HandsOffBelowThreshold_AndResumesWithMargin()
    {
        var f = new FanController();
        var c = Curve(zero: 45);
        Assert.IsType<FanCommand.SetPercent>(f.Step(50, c));
        Assert.IsType<FanCommand.Auto>(f.Step(44, c));
        Assert.True(f.HandedOff);
        Assert.IsType<FanCommand.Keep>(f.Step(46, c));      // inside the margin: stay with the card
        Assert.IsType<FanCommand.Keep>(f.Step(47, c));
        Assert.Equal(c.Evaluate(48), Pct(f.Step(48, c)));   // 45 + 3
        Assert.False(f.HandedOff);
    }

    [Fact]
    public void ZeroRpm_TurnedOff_TakesFansBack()
    {
        var f = new FanController();
        f.Step(40, Curve(zero: 45));
        Assert.IsType<FanCommand.SetPercent>(f.Step(40, Curve(zero: null)));
    }

    [Fact]
    public void Validate_RejectsBadSmoothingAndFanStop()
    {
        Assert.NotEmpty(Curve(h: 9).Validate(30));
        Assert.NotEmpty(Curve(h: -1).Validate(30));
        Assert.NotEmpty(Curve(zero: 60).Validate(30));
        Assert.NotEmpty(Curve(zero: 20).Validate(30));
        Assert.Empty(Curve(h: 8, zero: 55).Validate(30));
    }

    [Fact]
    public void Equality_IncludesBehaviour()
    {
        Assert.NotEqual(Curve(h: 3), Curve(h: 4));
        Assert.NotEqual(Curve(zero: 40), Curve(zero: null));
        Assert.Equal(Curve(h: 3, zero: 40), Curve(h: 3, zero: 40));
    }

    [Fact]
    public void Json_RoundTrip_KeepsBehaviour_AndOldFilesLoad()
    {
        var c = Curve(h: 5, zero: 40);
        var json = System.Text.Json.JsonSerializer.Serialize(c, Redline.Core.Storage.Json.Options);
        Assert.Equal(c, System.Text.Json.JsonSerializer.Deserialize<FanCurve>(json, Redline.Core.Storage.Json.Options));
        var old = System.Text.Json.JsonSerializer.Deserialize<FanCurve>("{\"points\":[{\"tempC\":30,\"pct\":30},{\"tempC\":85,\"pct\":100}]}", Redline.Core.Storage.Json.Options)!;
        Assert.Equal(0, old.HysteresisC);
        Assert.Null(old.ZeroRpmBelowC);
    }

    [Fact]
    public void Watchdog_TripsAfterFiveSamplesOfStoppedFanWhileWarm()
    {
        var w = new FanWatchdog();
        for (var i = 0; i < 4; i++) Assert.False(w.Observe(70, 0, 50));
        Assert.True(w.Observe(70, 0, 50));
    }

    [Theory]
    [InlineData(55, 0.0, 50)]       // cool
    [InlineData(70, 1200.0, 50)]    // spinning
    [InlineData(70, null, 50)]      // no RPM sensor
    [InlineData(70, 0.0, null)]     // Redline isn't driving the fans
    [InlineData(70, 0.0, 20)]       // asking for very little
    public void Watchdog_StaysQuiet(int temp, double? rpm, int? cmd)
    {
        var w = new FanWatchdog();
        for (var i = 0; i < 10; i++) Assert.False(w.Observe(temp, rpm, cmd));
    }
}

public class FanCurveSafetyTests
{
    static readonly Redline.Core.Gpu.Capabilities Caps = new(
        new Dictionary<Redline.Core.Gpu.Control, Redline.Core.Gpu.ControlRange>
        {
            [Redline.Core.Gpu.Control.FanSpeed] = new(30, 100, 1, 0),
        }, HasFanCurve: true, Has16PinConnector: false);

    [Xunit.Fact]
    public void UnsafeCurve_IsDropped_SoTheCardKeepsItsOwnFanControl()
    {
        var bad = new FanCurve([new(30, 30), new(95, 30)]);   // 30% at 95 °C breaks the 85 °C rule
        var r = Redline.Core.Safety.SafetyPolicy.Validate(Redline.Core.Gpu.TuneSettings.Factory with { Fan = bad }, Caps, Redline.Core.Safety.SafetyOptions.Default);
        Xunit.Assert.Null(r.Clamped.Fan);
        Xunit.Assert.Contains(Redline.Core.Safety.SafetyIssue.UnsafeFanCurve, r.Issues);
    }

    [Xunit.Fact]
    public void BadSmoothing_IsDropped()
    {
        var r = Redline.Core.Safety.SafetyPolicy.Validate(Redline.Core.Gpu.TuneSettings.Factory with { Fan = FanCurve.Default with { HysteresisC = 40 } }, Caps, Redline.Core.Safety.SafetyOptions.Default);
        Xunit.Assert.Null(r.Clamped.Fan);
    }

    [Xunit.Fact]
    public void GoodCurve_IsKept()
    {
        var r = Redline.Core.Safety.SafetyPolicy.Validate(Redline.Core.Gpu.TuneSettings.Factory with { Fan = FanCurve.Default with { ZeroRpmBelowC = 45 } }, Caps, Redline.Core.Safety.SafetyOptions.Default);
        Xunit.Assert.Equal(FanCurve.Default with { ZeroRpmBelowC = 45 }, r.Clamped.Fan);
        Xunit.Assert.Empty(r.Issues);
    }
}
