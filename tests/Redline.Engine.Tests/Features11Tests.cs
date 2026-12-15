using Redline.Core.Alerts;
using Redline.Core.Fans;
using Redline.Core.Gpu;
using Redline.Core.Sim;
using Redline.Core.Stats;
using Redline.Core.Storage;
using Redline.Core.Tests.Fakes;
using Redline.Ipc;
using Xunit;

namespace Redline.Engine.Tests;

/// <summary>A simulated card whose temperature and fan RPM a test can set, recording every fan command.</summary>
public sealed class FanGpu(SimGpuDevice inner) : IGpuDevice, IFanPercentControl
{
    public double TempC = 60;
    public double? Rpm = 1500;
    public readonly List<string> Commands = new();
    public string Id => inner.Id; public string Name => inner.Name; public Vendor Vendor => Vendor.Nvidia;
    public string DriverVersion => "566.36"; public Capabilities Capabilities => inner.Capabilities;
    public Task<TuneSettings> ReadAsync(CancellationToken ct) => inner.ReadAsync(ct);
    public Task<ApplyResult> ApplyAsync(TuneSettings s, CancellationToken ct) => inner.ApplyAsync(s, ct);
    public Task ResetAsync(CancellationToken ct) => inner.ResetAsync(ct);
    public Telemetry? ReadTelemetry() => inner.ReadTelemetry() is { } t ? t with { TempC = TempC, FanRpm = Rpm } : null;
    public Task SetFanPercentAsync(int pct, CancellationToken ct) { lock (Commands) Commands.Add(pct.ToString()); return Task.CompletedTask; }
    public Task SetFanAutoAsync(CancellationToken ct) { lock (Commands) Commands.Add("auto"); return Task.CompletedTask; }
    public string Last { get { lock (Commands) return Commands[^1]; } }
}

public class Features11Tests : IAsyncLifetime
{
    readonly EngineFixture F = new();
    FanGpu Gpu = null!;
    Redline.Engine.Engine E = null!;
    readonly List<IpcMessage> Events = new();
    int _id;

    sealed class OneGpu(IGpuDevice d) : IGpuBackend
    {
        public Vendor Vendor => Vendor.Nvidia;
        public bool IsAvailable() => true;
        public IReadOnlyList<IGpuDevice> Discover() => [d];
    }

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() { if (E is not null) await E.DisposeAsync(); await F.DisposeAsync(); }

    async Task Start(IFrameSource? frames = null, Redline.Core.Vram.IVramTester? vram = null)
    {
        Gpu = new FanGpu(F.Gpu);
        E = new Redline.Engine.Engine(new EngineOptions(F.DataDir), [new OneGpu(Gpu)], new SimStressRunner(), F.Plan, new FakeCpu(),
            F.Procs, F.Signals, F.Time, frames: frames, vram: vram);
        E.Event += m => { lock (Events) Events.Add(m); };
        await E.StartAsync(default);
    }

    Task<IpcMessage> Send<T>(string type, T payload) => E.HandleAsync(IpcMessage.Create(++_id, type, payload), default);
    Task<IpcMessage> Send(string type) => E.HandleAsync(new IpcMessage(++_id, type, null), default);

    async Task Tick(int n = 1)
    {
        for (var i = 0; i < n; i++) { F.Time.Advance(TimeSpan.FromSeconds(5)); await E.IdleAsync(); }
    }

    async Task ApplyFan(FanCurve curve)
    {
        var r = (await Send(MessageTypes.StageApply, new StageApplyRequest(Gpu.Id, TuneSettings.Factory with { Fan = curve }, EngineFixture.Safe)))
            .PayloadAs<StageApplyResponse>()!;
        await Send(MessageTypes.ConfirmKeep, new TokenRequest(r.Token));
    }

    List<ToastEvent> Toasts() { lock (Events) return Events.Where(e => e.Type == MessageTypes.Toast).Select(e => e.PayloadAs<ToastEvent>()!).ToList(); }

    [Fact]
    public async Task FanSmoothing_HoldsSpeedUntilTheCardCools()
    {
        await Start();
        await ApplyFan(FanCurve.Default);       // smoothing 3 °C
        Gpu.TempC = 75; await Tick();
        Assert.Equal("75", Gpu.Last);
        Gpu.TempC = 73; await Tick();
        Assert.Equal("75", Gpu.Last);           // held
        Gpu.TempC = 71; await Tick();
        Assert.NotEqual("75", Gpu.Last);        // cooled 4 °C: follows the curve again
    }

    [Fact]
    public async Task FanStop_HandsFansToTheCardWhenCool()
    {
        await Start();
        await ApplyFan(FanCurve.Default with { ZeroRpmBelowC = 45 });
        Gpu.TempC = 40; Gpu.Rpm = 0; await Tick();
        Assert.Equal("auto", Gpu.Last);
        Gpu.TempC = 60; Gpu.Rpm = 1200; await Tick();
        Assert.NotEqual("auto", Gpu.Last);
    }

    [Fact]
    public async Task StuckFans_AreHandedBack_AndReapplyRetries()
    {
        await Start();
        await ApplyFan(FanCurve.Default with { HysteresisC = 0 });
        Gpu.TempC = 70; Gpu.Rpm = 0;
        await Tick(6);
        Assert.Equal("auto", Gpu.Last);
        Assert.Contains(Toasts(), t => t.Title.Contains("Fans handed back"));
        var st = (await Send(MessageTypes.GetState)).PayloadAs<HelperState>()!;
        Assert.True(st.Devices[0].FanHandedBack);
        var before = Gpu.Commands.Count;
        await Tick(3);
        Assert.Equal(before, Gpu.Commands.Count);   // Redline leaves the fans alone now

        Gpu.Rpm = 1500;
        await ApplyFan(FanCurve.Default with { HysteresisC = 0 });
        await Tick();
        Assert.NotEqual("auto", Gpu.Last);
        Assert.False((await Send(MessageTypes.GetState)).PayloadAs<HelperState>()!.Devices[0].FanHandedBack);
    }

    [Fact]
    public async Task UnsafeFanCurve_IsNotApplied()
    {
        await Start();
        var r = (await Send(MessageTypes.StageApply, new StageApplyRequest(Gpu.Id,
            TuneSettings.Factory with { Fan = new FanCurve([new(30, 30), new(100, 30)]) }, EngineFixture.Safe))).PayloadAs<StageApplyResponse>()!;
        Assert.Null(r.Applied.Fan);
        Assert.Contains(Core.Safety.SafetyIssue.UnsafeFanCurve, r.Issues);
    }

    [Fact]
    public async Task Alert_FiresAsAToast_AndNeverChangesSettings()
    {
        F.SaveSettings(new AppSettings { Alerts = [new AlertRule("hot", AlertSensor.GpuTemp, AlertWhen.Above, 80, ForSeconds: 10)] });
        await Start();
        Gpu.TempC = 85;
        await Tick(4);
        var t = Assert.Single(Toasts(), x => x.Title.Contains("GPU temperature"));
        Assert.Equal("warning", t.Severity);
        Assert.True((await Send(MessageTypes.GetState)).PayloadAs<HelperState>()!.Devices[0].Active.IsFactory);
    }

    [Fact]
    public async Task DefaultAlerts_CatchFansStoppedWhileHot()
    {
        await Start();
        Gpu.TempC = 75; Gpu.Rpm = 0;
        await Tick(4);
        Assert.Contains(Toasts(), x => x.Title == "GPU fans aren't spinning");
    }

    [Fact]
    public async Task Settings_RejectBadAlerts()
    {
        await Start();
        var bad = new AppSettings { Alerts = [new AlertRule("x", AlertSensor.GpuTemp, AlertWhen.Above, 1e9)] };
        Assert.Equal(MessageTypes.ErrorResponse, (await Send(MessageTypes.UpdateSettings, new SettingsRequest(bad))).Type);
        var dup = new AppSettings { Alerts = [new AlertRule("x", AlertSensor.GpuTemp, AlertWhen.Above, 80), new AlertRule("x", AlertSensor.CpuTemp, AlertWhen.Above, 80)] };
        Assert.Equal(MessageTypes.ErrorResponse, (await Send(MessageTypes.UpdateSettings, new SettingsRequest(dup))).Type);
    }

    [Fact]
    public async Task GameFps_TrackedPerProfile_OnlyWhenTurnedOn_AndSurvivesRestart()
    {
        var frames = new FakeFrames();
        await Start(frames);
        Assert.False(frames.Enabled);
        frames.Push("game.exe", Enumerable.Repeat(10.0, 100).ToList());
        Assert.Empty((await Send(MessageTypes.GetGameFps)).PayloadAs<GameFpsResponse>()!.Games);

        await Send(MessageTypes.UpdateSettings, new SettingsRequest(new AppSettings { FpsTracking = true }));
        Assert.True(frames.Enabled);
        for (var i = 0; i < 70; i++) frames.Push("game.exe", Enumerable.Repeat(10.0, 100).ToList());   // 70 s at factory
        frames.Push("chrome.exe", Enumerable.Repeat(16.0, 100).ToList());
        var g = (await Send(MessageTypes.GetGameFps)).PayloadAs<GameFpsResponse>()!;
        var row = Assert.Single(g.Games);
        Assert.Equal("game.exe", row.Comparison.Exe);
        Assert.Equal(100, row.Comparison.Factory!.AvgFps, 3);
        Assert.True(g.TrackingOn);

        await E.DisposeAsync();
        E = null!;
        await Start(frames);
        Assert.Single((await Send(MessageTypes.GetGameFps)).PayloadAs<GameFpsResponse>()!.Games);
        await Send(MessageTypes.ClearGameFps);
        Assert.Empty((await Send(MessageTypes.GetGameFps)).PayloadAs<GameFpsResponse>()!.Games);
    }

    sealed class SlowVram : Redline.Core.Vram.IVramTester
    {
        public async Task<Redline.Core.Vram.VramTestResult> RunAsync(IGpuDevice d, int passes, IProgress<Redline.Core.Vram.VramTestProgress>? p, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new(true, 0, 1, passes, false, null);
        }
    }

    VramTestProgressEvent VramFinal() { lock (Events) return Events.Where(e => e.Type == MessageTypes.VramTestProgress)
        .Select(e => e.PayloadAs<VramTestProgressEvent>()!).Last(e => e.Result is not null); }

    [Fact]
    public async Task MemoryScan_StopsWhenTheCardRunsHot()
    {
        await Start(vram: new SlowVram());
        Assert.Equal(MessageTypes.Ok, (await Send(MessageTypes.StartVramTest, new VramTestRequest(Gpu.Id, 1))).Type);
        Gpu.TempC = 60; for (var i = 0; i < 3; i++) await E.TickAsync();
        Assert.False(E.VramTask!.IsCompleted);
        Gpu.TempC = 200; await E.TickAsync();
        await E.VramTask!.WaitAsync(TimeSpan.FromSeconds(5));
        var f = VramFinal();
        Assert.False(f.Result!.Completed);
        Assert.StartsWith(Redline.Core.Vram.VramAdvice.SafetyStopPrefix, f.Advice);
        Assert.Contains("200", f.Advice);
    }

    [Fact]
    public async Task MemoryScan_StopsAfterSeveralTicksAtTheCeiling()
    {
        await Start(vram: new SlowVram());
        await Send(MessageTypes.StartVramTest, new VramTestRequest(Gpu.Id, 1));
        Gpu.TempC = 84; await E.TickAsync(); await E.TickAsync();
        Assert.False(E.VramTask!.IsCompleted);
        await E.TickAsync();
        await E.VramTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("83 °C or hotter", VramFinal().Advice);
    }
}
