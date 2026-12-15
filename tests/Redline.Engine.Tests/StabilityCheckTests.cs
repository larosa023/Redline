using Redline.Core.Gpu;
using Redline.Core.Storage;
using Redline.Ipc;
using Xunit;

namespace Redline.Engine.Tests;

public class StabilityCheckTests : IAsyncLifetime
{
    readonly EngineFixture F = new();
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await F.DisposeAsync();

    void SaveProfile(int core, bool tested = true, string? driver = "1.0")
    {
        var store = new ProfileStore(F.DataDir);
        store.Update(store.Get("send-it") with { Gpu = TuneSettings.Factory with { CoreOffsetMhz = core }, StabilityTested = tested, TestedDriver = driver });
    }

    async Task<StabilityCheckResult> RunCheck(int minutes = 2)
    {
        var r = await F.Send(MessageTypes.StartStabilityCheck, new StabilityCheckRequest("gpu0", "send-it", minutes));
        Assert.Equal(MessageTypes.Ok, r.Type);
        await F.Engine.StabilityTask!;
        await F.Engine.IdleAsync();
        return F.Events.Where(e => e.Type == MessageTypes.StabilityCheckProgress).Select(e => e.PayloadAs<StabilityCheckProgressEvent>()!)
            .Last(e => e.Result is not null).Result!;
    }

    [Fact]
    public async Task Pass_KeepsProfileOn_AndRecordsDriver()
    {
        SaveProfile(150, tested: false, driver: null);
        await F.StartAsync();
        var res = await RunCheck();
        Assert.Equal(StabilityOutcome.Passed, res.Outcome);
        Assert.Equal(150, F.Gpu.Current.CoreOffsetMhz);
        Assert.Equal(2, F.Stress.Runs);
        var p = (await F.State()).Profiles.Single(x => x.Id == "send-it");
        Assert.True(p.StabilityTested);
        Assert.Equal("1.0", p.TestedDriver);
    }

    [Fact]
    public async Task Fail_PutsPreviousSettingsBack_AndMarksUntested()
    {
        SaveProfile(300);   // the simulated card is stable up to +180
        await F.StartAsync();
        var res = await RunCheck(5);
        Assert.Equal(StabilityOutcome.Failed, res.Outcome);
        Assert.True(F.Gpu.Current.IsFactory);
        Assert.Equal(1, F.Stress.Runs);                      // stops at the first failure
        Assert.False((await F.State()).Profiles.Single(x => x.Id == "send-it").StabilityTested);
    }

    [Fact]
    public async Task Cancel_PutsPreviousSettingsBack_AndKeepsProfileAsItWas()
    {
        SaveProfile(150);
        F.Stress.OnRun = i => { if (i == 1) _ = F.Send(MessageTypes.CancelStabilityCheck); };
        await F.StartAsync();
        var res = await RunCheck(5);
        Assert.Equal(StabilityOutcome.Cancelled, res.Outcome);
        Assert.True(F.Gpu.Current.IsFactory);
        Assert.True((await F.State()).Profiles.Single(x => x.Id == "send-it").StabilityTested);
    }

    [Fact]
    public async Task OnlyOneTestAtATime_AndBadRequestsRejected()
    {
        SaveProfile(150);
        var release = new TaskCompletionSource();
        F.Stress.OnRun = _ => release.Task.Wait(TimeSpan.FromSeconds(10));
        await F.StartAsync();
        Assert.Equal(MessageTypes.Ok, (await F.Send(MessageTypes.StartStabilityCheck, new StabilityCheckRequest("gpu0", "send-it", 1))).Type);
        Assert.Equal(MessageTypes.ErrorResponse, (await F.Send(MessageTypes.StartStabilityCheck, new StabilityCheckRequest("gpu0", "send-it", 1))).Type);
        release.SetResult();
        await F.Engine.StabilityTask!;
        Assert.Equal(MessageTypes.ErrorResponse, (await F.Send(MessageTypes.StartStabilityCheck, new StabilityCheckRequest("gpu0", "send-it", 0))).Type);
        Assert.Equal(MessageTypes.ErrorResponse, (await F.Send(MessageTypes.StartStabilityCheck, new StabilityCheckRequest("gpu0", "factory", 1))).Type);
    }

    [Fact]
    public async Task StartWithWindows_SkipsProfileTestedOnAnotherDriver()
    {
        SaveProfile(150, driver: "0.9");
        F.SaveSettings(new AppSettings { StartWithWindows = true, StartupProfileId = "send-it" });
        await F.StartAsync();
        F.Time.Advance(TimeSpan.FromSeconds(30));
        await F.Engine.IdleAsync();
        Assert.True(F.Gpu.Current.IsFactory);
        Assert.Contains(F.Events, e => e.Type == MessageTypes.Toast && e.PayloadAs<ToastEvent>()!.Title == "Graphics driver updated");
    }

    [Fact]
    public async Task ProfilesFrom10_AreStampedWithTheCurrentDriver_AndStillStart()
    {
        SaveProfile(150, driver: null);
        F.SaveSettings(new AppSettings { StartWithWindows = true, StartupProfileId = "send-it" });
        await F.StartAsync();
        F.Time.Advance(TimeSpan.FromSeconds(30));
        await F.Engine.IdleAsync();
        Assert.Equal(150, F.Gpu.Current.CoreOffsetMhz);
        Assert.Equal("1.0", (await F.State()).Profiles.Single(x => x.Id == "send-it").TestedDriver);
    }

    [Fact]
    public async Task Checkup_ReportsWhatItCan()
    {
        await F.StartAsync();
        var c = (await F.Send(MessageTypes.GetCheckup)).PayloadAs<CheckupResponse>()!;
        Assert.Equal(F.Gpu.Name, c.GpuName);
        Assert.Null(c.Link);          // the simulated card has no PCIe info: the page shows "unknown", never a guess
        Assert.Null(c.System);
    }
}
