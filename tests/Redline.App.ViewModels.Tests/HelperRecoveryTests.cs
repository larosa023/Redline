using Redline.App.ViewModels;
using Redline.Ipc;
using Xunit;

namespace Redline.App.ViewModels.Tests;

/// <summary>beta.4: after "Update helper" the new helper took longer to start than the app waited, so the
/// setup screen stayed up and every click reinstalled (and restarted) the helper. These pin the recovery.</summary>
public class HelperRecoveryTests
{
    sealed class Gate
    {
        readonly SemaphoreSlim _s = new(0);
        public int Waits;
        public Task Delay(TimeSpan _) { Interlocked.Increment(ref Waits); return _s.WaitAsync(); }
        public void Release() => _s.Release();
    }

    /// <summary>Instant for the first <paramref name="n"/> waits, then never returns (stops background retry loops in tests).</summary>
    internal static Func<TimeSpan, Task> InstantThenNever(int n)
    {
        var count = 0;
        return _ => Interlocked.Increment(ref count) <= n ? Task.CompletedTask : new TaskCompletionSource().Task;
    }

    static async Task Until(Func<bool> cond)
    {
        for (var i = 0; i < 200 && !cond(); i++) await Task.Delay(10);
        Assert.True(cond());
    }

    [Fact]
    public async Task Repair_WaitsForSlowHelper_ThenConnects()
    {
        var h = new FakeHelper();
        var s = new ShellViewModel(h, FakeHelper.Inline) { AppVersion = "1.0.0" };
        var waits = 0;
        s.Delay = _ => { if (++waits == 4) h.Available = true; return Task.CompletedTask; };
        var installs = 0;
        s.Installer = () => { installs++; h.Available = false; return Task.FromResult(true); };

        await s.RepairCommand.ExecuteAsync();

        Assert.Equal(1, installs);
        Assert.False(s.HelperMissing);
        Assert.False(s.Repairing);
        Assert.NotNull(s.State);
        Assert.Null(s.LastError);
    }

    [Fact]
    public async Task Repair_CannotRunTwiceAtOnce()
    {
        var h = new FakeHelper { Available = false };
        var s = new ShellViewModel(h, FakeHelper.Inline);
        var gate = new Gate();
        s.Delay = gate.Delay;
        var install = new TaskCompletionSource<bool>();
        var installs = 0;
        s.Installer = () => { installs++; return install.Task; };

        var first = s.RepairCommand.ExecuteAsync();
        Assert.True(s.Repairing);
        Assert.False(s.RepairCommand.CanExecute(null));
        s.RepairCommand.Execute(null);
        Assert.Equal(1, installs);

        h.Available = true;
        install.SetResult(true);
        await first;
        Assert.False(s.Repairing);
        Assert.False(s.HelperMissing);
    }

    [Fact]
    public async Task Repair_Declined_ShowsMessage()
    {
        var s = new ShellViewModel(new FakeHelper { Available = false }, FakeHelper.Inline) { Delay = InstantThenNever(0) };
        s.Installer = () => Task.FromResult(false);
        await s.RepairCommand.ExecuteAsync();
        Assert.False(s.Repairing);
        Assert.NotNull(s.LastError);
    }

    [Fact]
    public async Task Repair_HelperNeverStarts_GivesUpWithMessage()
    {
        var h = new FakeHelper();
        var s = new ShellViewModel(h, FakeHelper.Inline) { Delay = InstantThenNever(1000) };
        s.Installer = () => { h.Available = false; return Task.FromResult(true); };
        await s.RepairCommand.ExecuteAsync();
        Assert.True(s.HelperMissing);
        Assert.False(s.Repairing);
        Assert.Contains("install.log", s.LastError);
    }

    [Fact]
    public async Task Disconnect_ReconnectsOnItsOwn_WhenHelperComesBack()
    {
        var h = new FakeHelper();
        var gate = new Gate();
        var s = new ShellViewModel(h, FakeHelper.Inline) { Delay = gate.Delay };
        await s.LoadAsync();
        h.Drop();
        Assert.True(s.HelperMissing);

        await Until(() => gate.Waits == 1);
        gate.Release();                       // still down: keeps trying
        await Until(() => gate.Waits == 2);
        h.Available = true;
        gate.Release();
        await Until(() => !s.HelperMissing);
        Assert.Equal(2, gate.Waits);
    }

    [Fact]
    public async Task StartWithoutHelper_ReconnectsOnItsOwn()
    {
        var h = new FakeHelper { Available = false };
        var gate = new Gate();
        var s = new ShellViewModel(h, FakeHelper.Inline) { Delay = gate.Delay };
        await s.LoadAsync();
        Assert.True(s.HelperMissing);
        await Until(() => gate.Waits == 1);
        h.Available = true;
        gate.Release();
        await Until(() => !s.HelperMissing && s.State is not null);   // the retry runs in the background
    }

    [Fact]
    public async Task HelperComesUpLate_ClearsTheSetupError()
    {
        var h = new FakeHelper();
        var gate = new Gate();
        var s = new ShellViewModel(h, FakeHelper.Inline) { Delay = InstantThenNever(1000) };
        s.Installer = () => { h.Available = false; return Task.FromResult(true); };
        await s.RepairCommand.ExecuteAsync();
        Assert.NotNull(s.LastError);                 // gave up waiting
        h.Available = true;
        await s.LoadAsync();                         // the background retry finally connects
        Assert.False(s.HelperMissing);
        Assert.Null(s.LastError);
    }

    sealed class EchoHandler : IRequestHandler
    {
        public event Action<IpcMessage>? Event { add { } remove { } }
        public int SubscriberCount { get; set; }
        public Task<IpcMessage> HandleAsync(IpcMessage req, CancellationToken ct) => Task.FromResult(new IpcMessage(req.Id, MessageTypes.Ok, null));
    }

    [Fact]
    public async Task HelperClient_Reconnect_DoesNotReportOldPipeAsDisconnected()
    {
        var name = $"Redline.Test.{Guid.NewGuid():N}";
        await using var server = new PipeServer(name, new EchoHandler());
        server.Start();
        await using var client = new HelperClient(name);
        var drops = 0;
        client.Disconnected += () => Interlocked.Increment(ref drops);

        await client.ConnectAsync(TimeSpan.FromSeconds(5));
        await client.ConnectAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(200);

        Assert.Equal(0, drops);
        Assert.True(client.Connected);
    }
}

public class SilentHelperUpdateTests
{
    [Fact]
    public async Task OutdatedHelper_UpdatesItself_WithoutTheAdminPrompt()
    {
        var h = new FakeHelper();
        h.Respond = (t, p) => t == MessageTypes.UpdateHelper ? IpcMessage.OkFor(0, null) : null;
        var s = new ShellViewModel(h, FakeHelper.Inline) { AppVersion = "9.9.9", HelperSource = @"C:\app\helper", Delay = HelperRecoveryTests.InstantThenNever(1000) };
        var prompts = 0;
        s.Installer = () => { prompts++; return Task.FromResult(true); };
        await s.LoadAsync();
        Assert.True(s.HelperOutdated);

        await s.RepairCommand.ExecuteAsync();

        var req = (UpdateHelperRequest)h.Sent.Single(m => m.Type == MessageTypes.UpdateHelper).Payload!;
        Assert.Equal(@"C:\app\helper", req.SourceDir);
        Assert.Equal(0, prompts);
    }

    [Fact]
    public async Task HelperCantUpdateItself_FallsBackToTheAdminPrompt()
    {
        var h = new FakeHelper();   // an older helper answers UpdateHelper with an error
        h.Respond = (t, p) => t == MessageTypes.UpdateHelper ? IpcMessage.Error(0, "unknown request") : null;
        var s = new ShellViewModel(h, FakeHelper.Inline) { AppVersion = "9.9.9", HelperSource = @"C:\app\helper", Delay = HelperRecoveryTests.InstantThenNever(1000) };
        var prompts = 0;
        s.Installer = () => { prompts++; return Task.FromResult(true); };
        await s.LoadAsync();

        await s.RepairCommand.ExecuteAsync();

        Assert.Equal(1, prompts);
    }

    [Fact]
    public async Task HelperMissing_UsesTheAdminPrompt()   // nothing to ask: first install
    {
        var h = new FakeHelper { Available = false };
        var s = new ShellViewModel(h, FakeHelper.Inline) { HelperSource = @"C:\app\helper", Delay = HelperRecoveryTests.InstantThenNever(1000) };
        var prompts = 0;
        s.Installer = () => { prompts++; h.Available = true; return Task.FromResult(true); };
        await s.LoadAsync();
        await s.RepairCommand.ExecuteAsync();
        Assert.Equal(1, prompts);
        Assert.DoesNotContain(h.Sent, m => m.Type == MessageTypes.UpdateHelper);
    }
}
