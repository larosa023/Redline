using Redline.Core.Fps;
using Redline.Core.Gpu;
using Redline.Core.Storage;
using Redline.Ipc;
using Xunit;

namespace Redline.Engine.Tests;

public class FpsCapEngineTests : IAsyncLifetime
{
    readonly EngineFixture F = new();
    readonly SimFpsCapDriver Drv = new() { Current = new(true, 60) };   // the user's own 60 FPS cap
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await F.DisposeAsync();

    void Tested(string id, int? cap)
    {
        var store = new ProfileStore(F.DataDir);
        store.Update(store.Get(id) with { Gpu = TuneSettings.Factory with { CoreOffsetMhz = 100 }, StabilityTested = true,
            TestedAt = DateTimeOffset.UnixEpoch, FpsCap = cap });
    }

    [Fact]
    public async Task ProfileCap_IsAppliedAndFactoryPutsTheUsersCapBack()
    {
        Tested("send-it", 141);
        await F.StartAsync(fpsCap: Drv);
        Assert.True((await F.State()).FpsCapAvailable);
        await F.Send(MessageTypes.ApplyProfile, new ApplyProfileRequest("gpu0", "send-it"));
        Assert.Equal(new FpsCapReading(true, 141), Drv.Current);
        Assert.Equal(141, (await F.State()).FpsCapActive);

        await F.Send(MessageTypes.ResetFactory, new DeviceRequest("gpu0"));
        Assert.Equal(new FpsCapReading(true, 60), Drv.Current);
        Assert.Null((await F.State()).FpsCapActive);
    }

    [Fact]
    public async Task ProfileWithoutCap_RemovesRedlinesCap()
    {
        Tested("send-it", 141);
        Tested("whisper", null);
        await F.StartAsync(fpsCap: Drv);
        await F.Send(MessageTypes.ApplyProfile, new ApplyProfileRequest("gpu0", "send-it"));
        await F.Send(MessageTypes.ApplyProfile, new ApplyProfileRequest("gpu0", "whisper"));
        Assert.Equal(new FpsCapReading(true, 60), Drv.Current);
    }

    [Fact]
    public async Task QuitWithoutKeeping_PutsItBack()
    {
        Tested("send-it", 141);
        await F.StartAsync(fpsCap: Drv);
        await F.Send(MessageTypes.ApplyProfile, new ApplyProfileRequest("gpu0", "send-it"));
        await F.Send(MessageTypes.Quit, new QuitRequest(false));
        Assert.Equal(new FpsCapReading(true, 60), Drv.Current);
    }

    [Fact]
    public async Task LeftoverCapFromLastRun_IsPutBackAtStartup()
    {
        new FpsCapManager(Drv, Path.Combine(F.DataDir, "fps-cap.json")).Apply(141);   // e.g. a crash mid-game
        await F.StartAsync(fpsCap: Drv);
        Assert.Equal(new FpsCapReading(true, 60), Drv.Current);
    }

    [Fact]
    public async Task DriverRefuses_ProfileStillApplies_AndWarns()
    {
        Tested("send-it", 141);
        Drv.FailSet = true;
        await F.StartAsync(fpsCap: Drv);
        await F.Send(MessageTypes.ApplyProfile, new ApplyProfileRequest("gpu0", "send-it"));
        Assert.Equal(100, F.Gpu.Current.CoreOffsetMhz);
        Assert.Equal(new FpsCapReading(true, 60), Drv.Current);
        Assert.Contains(F.Events, e => e.Type == MessageTypes.Toast && e.PayloadAs<ToastEvent>()!.Title.Contains("frame rate cap"));
    }

    [Fact]
    public async Task BadCap_IsRejected_AndNoDriver_MeansUnavailable()
    {
        await F.StartAsync();
        Assert.False((await F.State()).FpsCapAvailable);
        var p = (await F.State()).Profiles.First(x => x.Id == "send-it") with { FpsCap = 5 };
        Assert.Equal(MessageTypes.ErrorResponse, (await F.Send(MessageTypes.SaveProfile, new ProfileRequest(p))).Type);
        // Without a driver a cap is simply not applied.
        Tested("send-it", 141);
    }
}
