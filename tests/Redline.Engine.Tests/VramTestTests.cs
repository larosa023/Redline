using Redline.Core.Gpu;
using Redline.Core.Vram;
using Redline.Ipc;
using Xunit;

namespace Redline.Engine.Tests;

public class VramTestTests : IAsyncLifetime
{
    sealed class FakeVram(VramTestResult result) : IVramTester
    {
        public TaskCompletionSource Gate = new();
        public bool Wait;
        public async Task<VramTestResult> RunAsync(IGpuDevice d, int passes, IProgress<VramTestProgress>? p, CancellationToken ct)
        {
            p?.Report(new VramTestProgress(0.5, "Pass 1"));
            if (Wait) await Gate.Task.WaitAsync(ct);
            return result with { Passes = passes };
        }
    }

    readonly EngineFixture F = new();
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await F.DisposeAsync();

    VramTestProgressEvent Final()
    {
        lock (F.Events)   // events arrive from background threads
            return F.Events.Where(e => e.Type == MessageTypes.VramTestProgress).Select(e => e.PayloadAs<VramTestProgressEvent>()!).Last(e => e.Result is not null);
    }

    [Fact]
    public async Task Clean_Result_ChangesNothing()
    {
        await F.StartAsync(vram: new FakeVram(new VramTestResult(true, 0, 16000, 0, false, null)));
        Assert.Equal(MessageTypes.Ok, (await F.Send(MessageTypes.StartVramTest, new VramTestRequest("gpu0", 2))).Type);
        await F.Engine.VramTask!;
        var f = Final();
        Assert.True(f.Result!.Clean);
        Assert.Contains("No errors", f.Advice);
        Assert.True(F.Gpu.Current.IsFactory);
    }

    [Fact]
    public async Task Errors_WithMemoryOverclock_AdviseLoweringIt()
    {
        await F.StartAsync(vram: new FakeVram(new VramTestResult(true, 12, 16000, 0, false, null)));
        var r = (await F.Send(MessageTypes.StageApply, new StageApplyRequest("gpu0", TuneSettings.Factory with { MemoryOffsetMhz = 800 }, EngineFixture.Safe)))
            .PayloadAs<StageApplyResponse>()!;
        await F.Send(MessageTypes.ConfirmKeep, new TokenRequest(r.Token));
        await F.Send(MessageTypes.StartVramTest, new VramTestRequest("gpu0", 1));
        await F.Engine.VramTask!;
        Assert.Contains("+800 MHz", Final().Advice);
    }

    [Fact]
    public async Task OneTestAtATime_AndUnavailableWithoutTester()
    {
        var v = new FakeVram(new VramTestResult(true, 0, 1, 0, false, null)) { Wait = true };
        await F.StartAsync(vram: v);
        await F.Send(MessageTypes.StartVramTest, new VramTestRequest("gpu0", 1));
        Assert.Equal(MessageTypes.ErrorResponse, (await F.Send(MessageTypes.StartVramTest, new VramTestRequest("gpu0", 1))).Type);
        Assert.Equal(MessageTypes.ErrorResponse, (await F.Send(MessageTypes.StartStabilityCheck, new StabilityCheckRequest("gpu0", "send-it", 1))).Type);
        await F.Send(MessageTypes.CancelVramTest);
        await F.Engine.VramTask!;
        Assert.False(Final().Result!.Completed);
        Assert.Equal(MessageTypes.ErrorResponse, (await F.Send(MessageTypes.StartVramTest, new VramTestRequest("gpu0", 99))).Type);
    }

    [Fact]
    public async Task NoTester_ReportsNotAvailable()
    {
        await F.StartAsync();
        Assert.Equal(MessageTypes.ErrorResponse, (await F.Send(MessageTypes.StartVramTest, new VramTestRequest("gpu0", 1))).Type);
    }
}
