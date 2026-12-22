using Redline.App.ViewModels;
using Redline.Core.Alerts;
using Redline.Core.Checkup;
using Redline.Core.Drivers;
using Redline.Core.Fans;
using Redline.Core.Gpu;
using Redline.Core.Stats;
using Redline.Core.Storage;
using Redline.Core.Vram;
using Redline.Ipc;
using Xunit;

namespace Redline.App.ViewModels.Tests;

public class Features11ViewModelTests
{
    sealed class MemorySink : IRecordingSink
    {
        public StringWriter Writer = new();
        public bool Fail;
        public (TextWriter Writer, string Path) Create(DateTimeOffset startedAt) =>
            Fail ? throw new IOException("disk full") : (Writer, "C:/Users/x/Documents/Redline/Recordings/test.csv");
    }

    sealed class BrokenWriter : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("disk full");
    }

    static async Task<ShellViewModel> Shell(FakeHelper h, IRecordingSink? sink = null)
    {
        var s = new ShellViewModel(h, FakeHelper.Inline, sink);
        await s.LoadAsync();
        return s;
    }

    static TelemetryEvent Tele(double gpuTemp = 64, double? cpuTemp = 55) =>
        new("gpu0", new Telemetry(DateTimeOffset.UtcNow, 2700, 10500, gpuTemp, 75, 300, 97, 55, 1500, 9000),
            new Core.Cpu.CpuState("AMD Ryzen 9 7900X", cpuTemp, 40, 5300, 100, false) { RamUsedGb = 18.5 }, true);

    // ---------------- recorder ----------------

    [Fact]
    public async Task Recorder_WritesHeaderAndOneRowPerSecond()
    {
        var sink = new MemorySink();
        var s = await Shell(new FakeHelper(), sink);
        s.Recorder.StartCommand.Execute(null);
        Assert.True(s.Recorder.Recording);
        var t0 = DateTimeOffset.UtcNow;
        s.Recorder.OnTelemetry(Tele(), t0);
        s.Recorder.OnTelemetry(Tele(), t0.AddMilliseconds(300));   // too soon: skipped
        s.Recorder.OnTelemetry(Tele(), t0.AddSeconds(1));
        s.Recorder.StopCommand.Execute(null);
        var lines = sink.Writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(SensorCsv.Header, lines[0]);
        Assert.Equal(3, lines.Length);
        Assert.False(s.Recorder.Recording);
        Assert.Contains("2 readings", s.Recorder.Message);
    }

    [Fact]
    public async Task Recorder_StopsCleanly_WhenTheFileFails()
    {
        var sink = new MemorySink { Fail = true };
        var s = await Shell(new FakeHelper(), sink);
        s.Recorder.StartCommand.Execute(null);
        Assert.False(s.Recorder.Recording);
        Assert.Contains("Couldn't start", s.Recorder.Message);

        sink.Fail = false; sink.Writer = new BrokenWriter();
        s.Recorder.StartCommand.Execute(null);   // header write fails too
        Assert.False(s.Recorder.Recording);
    }

    // ---------------- alerts ----------------

    [Fact]
    public async Task Alerts_LoadDefaults_AddAndSave()
    {
        var h = new FakeHelper();
        var s = await Shell(h);
        Assert.Equal(AlertRule.Defaults.Count, s.Alerts.Rules.Count);
        Assert.False(s.Alerts.SaveCommand.CanExecute(null));
        s.Alerts.AddCommand.Execute(null);
        var added = s.Alerts.Rules[^1];
        added.Threshold = 80;
        Assert.Equal("GPU temperature above 80 °C for 10 s", added.Words);
        await s.Alerts.SaveCommand.ExecuteAsync();
        var saved = ((SettingsRequest)h.Sent.Last(x => x.Type == MessageTypes.UpdateSettings).Payload!).Settings.Alerts;
        Assert.Equal(AlertRule.Defaults.Count + 1, saved.Count);
        Assert.Equal(80, saved[^1].Threshold);
    }

    [Fact]
    public async Task Alerts_BadValue_BlocksSave()
    {
        var s = await Shell(new FakeHelper());
        s.Alerts.Rules[0].ForSeconds = 0;
        Assert.NotEmpty(s.Alerts.Error);
        Assert.False(s.Alerts.SaveCommand.CanExecute(null));
    }

    // ---------------- checkup + memory scan ----------------

    [Fact]
    public async Task Checkup_MergesAppFacts_ProblemsFirst()
    {
        var h = new FakeHelper();
        h.Respond = (t, _) => t == MessageTypes.GetCheckup
            ? IpcMessage.OkFor(0, new CheckupResponse("NVIDIA GeForce RTX 4090", Vendor.Nvidia, new GpuLink(4, 4, 16, 16, 32768), true,
                new SystemFacts([new RamModule(4800, 6000, "KF560C30-32", 34), new RamModule(4800, 6000, "KF560C30-32", 34)], true),
                new DriverVerdict(DriverStatus.Ok, null)))
            : null;
        var s = await Shell(h);
        s.Checkup.ReadAppFacts = () => new AppFacts(60, 144, true);
        await s.Checkup.RefreshAsync();
        Assert.Equal("!", s.Checkup.Items[0].Mark);
        Assert.Contains(s.Checkup.Items.Take(2), i => i.Title == "Monitor refresh rate");
        Assert.Contains(s.Checkup.Items.Take(2), i => i.Summary.Contains("4800"));
        Assert.Contains("1 thing is holding", s.Checkup.Summary);
    }

    [Fact]
    public async Task VramScan_ShowsProgressThenAdvice()
    {
        var h = new FakeHelper();
        var s = await Shell(h);
        s.Checkup.VramPasses = 3;
        await s.Checkup.StartVramCommand.ExecuteAsync();
        Assert.Equal(3, ((VramTestRequest)h.Sent.Last(x => x.Type == MessageTypes.StartVramTest).Payload!).Passes);
        Assert.True(s.Checkup.VramRunning);
        h.Raise(MessageTypes.VramTestProgress, new VramTestProgressEvent("gpu0", new VramTestProgress(0.5, "Pass 2 of 3"), null, null));
        Assert.Equal("Pass 2 of 3", s.Checkup.VramLabel);
        h.Raise(MessageTypes.VramTestProgress, new VramTestProgressEvent("gpu0", new VramTestProgress(1, "Done"),
            new VramTestResult(true, 0, 16000, 3, false, null), "No errors in 16 GB."));
        Assert.False(s.Checkup.VramRunning);
        Assert.Equal("No errors in 16 GB.", s.Checkup.VramResult);
    }

    // ---------------- games ----------------

    [Fact]
    public async Task Games_FpsComparison_ShowsGainsOrWhatsMissing()
    {
        var h = new FakeHelper();
        h.Respond = (t, _) => t == MessageTypes.GetGameFps
            ? IpcMessage.OkFor(0, new GameFpsResponse(
            [
                new GameFpsRow(new GameComparison("Cyberpunk2077.exe", "send-it",
                    new GameFpsSummary("Cyberpunk2077.exe", "send-it", 600, 110, 80), new GameFpsSummary("Cyberpunk2077.exe", "factory", 600, 100, 75)), "Send it"),
                new GameFpsRow(new GameComparison("eldenring.exe", "send-it",
                    new GameFpsSummary("eldenring.exe", "send-it", 30, 60, 50), null), "Send it"),
            ], true))
            : null;
        var s = await Shell(h);
        await s.Games.RefreshFpsAsync();
        Assert.Equal(2, s.Games.FpsResults.Count);
        Assert.StartsWith("+10% average FPS (100 → 110)", s.Games.FpsResults[0].Result);
        Assert.Contains("at factory", s.Games.FpsResults[1].Result);
        s.Games.FpsTracking = true;
        Assert.True(h.State.Settings.FpsTracking);
    }

    // ---------------- fans ----------------

    [Fact]
    public async Task Fans_SmoothingAndFanStop_GoIntoTheCurve()
    {
        var h = new FakeHelper();
        var s = await Shell(h);
        s.Fans.UseCustomCurve = true;
        s.Fans.SmoothingC = 5;
        s.Fans.FanStop = true;
        s.Fans.FanStopBelowC = 99;   // clamped
        Assert.Equal(FanCurve.MaxZeroRpmC, s.Fans.FanStopBelowC);
        await s.Fans.ApplyCommand.ExecuteAsync();
        var fan = ((StageApplyRequest)h.Sent.Last(x => x.Type == MessageTypes.StageApply).Payload!).Settings.Fan!;
        Assert.Equal(5, fan.HysteresisC);
        Assert.Equal(FanCurve.MaxZeroRpmC, fan.ZeroRpmBelowC);
    }

    [Fact]
    public async Task Fans_ApplyOnlyWhenSomethingChanged()
    {
        var h = new FakeHelper();   // card is on its automatic fan control
        var s = await Shell(h);
        Assert.False(s.Fans.UseCustomCurve);
        Assert.False(s.Fans.ApplyCommand.CanExecute(null));   // nothing to apply
        s.Fans.UseCustomCurve = true;
        Assert.True(s.Fans.ApplyCommand.CanExecute(null));
        s.Fans.UseCustomCurve = false;
        Assert.False(s.Fans.ApplyCommand.CanExecute(null));
    }

    [Fact]
    public async Task Fans_ActiveCustomCurve_ApplyWakesUpOnlyAfterAnEdit()
    {
        var h = new FakeHelper();
        var d = h.State.Devices[0];
        h.State = h.State with { Devices = [d with { Active = d.Active with { Fan = FanCurve.Default } }] };
        var s = await Shell(h);
        Assert.True(s.Fans.UseCustomCurve);
        Assert.False(s.Fans.ApplyCommand.CanExecute(null));
        s.Fans.SmoothingC = FanCurve.Default.HysteresisC + 2;
        Assert.True(s.Fans.ApplyCommand.CanExecute(null));
        s.Fans.UseCustomCurve = false;   // going back to automatic is a change too
        Assert.True(s.Fans.ApplyCommand.CanExecute(null));
    }

    [Fact]
    public async Task Fans_HandedBackNotice()
    {
        var h = new FakeHelper();
        h.State = h.State with { Devices = [h.State.Devices[0] with { FanHandedBack = true }] };
        var s = await Shell(h);
        Assert.True(s.Fans.FanHandedBack);
    }

    // ---------------- auto-tune: driver re-check ----------------

    [Fact]
    public async Task AutoTune_RetestBanner_AndStabilityCheck()
    {
        var h = new FakeHelper();
        var profiles = h.State.Profiles.Select(p => p.Id == Profile.SendItId
            ? p with { Gpu = TuneSettings.Factory with { CoreOffsetMhz = 150 }, StabilityTested = true, TestedDriver = "560.10" } : p).ToList();
        h.State = h.State with { Profiles = profiles, Devices = [h.State.Devices[0] with { DriverVersion = "566.36" }] };
        var s = await Shell(h);
        Assert.True(s.AutoTune.HasRetest);
        Assert.Contains("Send it", s.AutoTune.RetestText);
        Assert.Equal(Profile.SendItId, s.AutoTune.CheckProfileId);
        s.AutoTune.CheckMinutes = 5;
        await s.AutoTune.CheckCommand.ExecuteAsync();
        var req = (StabilityCheckRequest)h.Sent.Last(x => x.Type == MessageTypes.StartStabilityCheck).Payload!;
        Assert.Equal((Profile.SendItId, 5), (req.ProfileId, req.Minutes));
        Assert.True(s.AutoTune.Checking);
        h.Raise(MessageTypes.StabilityCheckProgress, new StabilityCheckProgressEvent("gpu0", Profile.SendItId, 1, "Done",
            new StabilityCheckResult(StabilityOutcome.Passed, "Send it passed.")));
        Assert.False(s.AutoTune.Checking);
        Assert.Equal("Send it passed.", s.AutoTune.CheckResult);
    }

    // ---------------- tools: frame rate cap ----------------

    [Fact]
    public async Task Tools_FpsCap_SavedOnTheProfile()
    {
        var h = new FakeHelper();
        h.State = h.State with { FpsCapAvailable = true };
        var s = await Shell(h);
        s.Tools.SelectedProfileId = Profile.SendItId;
        Assert.True(s.Tools.CapEditable);
        s.Tools.CapOn = true;
        s.Tools.CapFps = 5000;
        Assert.Equal(1000, s.Tools.CapFps);
        s.Tools.CapFps = 141;
        await s.Tools.SaveCapCommand.ExecuteAsync();
        Assert.Equal(141, ((ProfileRequest)h.Sent.Last(x => x.Type == MessageTypes.SaveProfile).Payload!).Profile.FpsCap);

        s.Tools.SelectedProfileId = Profile.FactoryId;
        Assert.False(s.Tools.CapEditable);
    }

    [Fact]
    public async Task Tools_FpsCap_UnavailableExplains()
    {
        var s = await Shell(new FakeHelper());
        Assert.False(s.Tools.CapEditable);
        Assert.Contains("NVIDIA", s.Tools.CapHint);
    }

    // ---------------- overlay + tray ----------------

    [Fact]
    public async Task Overlay_ShowsOnlyChosenItems()
    {
        var h = new FakeHelper();
        var s = await Shell(h);
        h.Raise(MessageTypes.Telemetry, Tele());
        h.Raise(MessageTypes.FpsSample, new FpsSampleEvent("game.exe", 143, 98));
        Assert.Equal("143 FPS · 1% low 98", s.Overlay.FpsText);
        Assert.Contains("GPU 64°", s.Overlay.StatsText);

        await s.Overlay.SetItemAsync("lows", false);
        await s.Overlay.SetItemAsync("vram", true);
        Assert.Equal("143 FPS", s.Overlay.FpsText);
        Assert.Contains("8.8 GB", s.Overlay.StatsText);

        foreach (var i in s.Overlay.Items.ToList()) await s.Overlay.SetItemAsync(i, false);
        Assert.Single(s.Overlay.Items);   // never empties completely
    }

    [Fact]
    public async Task Tray_TooltipHasTemperatures_IconNumberOnlyWhenChosen()
    {
        var h = new FakeHelper();
        var s = await Shell(h);
        var changes = 0;
        s.Tray.TemperatureChanged += () => changes++;
        h.Raise(MessageTypes.Telemetry, Tele(64.2, 55));
        h.Raise(MessageTypes.Telemetry, Tele(63.9, 55));   // same whole degree: no change
        Assert.Equal(1, changes);
        Assert.Contains("GPU 64°C · CPU 55°C", s.Tray.Tooltip);
        Assert.Null(s.Tray.IconTemperature);
        await s.UpdateSettingsAsync(x => x with { TrayTemperature = true });
        Assert.Equal(64, s.Tray.IconTemperature);
    }
}
