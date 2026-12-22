using System.Security.Cryptography;
using Redline.Core.Updates;
using Redline.Helper;
using Redline.Ipc;
using Xunit;

namespace Redline.Helper.Tests;

public sealed class SelfUpdateTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "rl-selfupdate-" + Guid.NewGuid().ToString("N"));
    readonly string _source, _staging;
    readonly string _priv, _pub;
    readonly List<string> _launched = new();
    readonly Inner _inner = new();

    public SelfUpdateTests()
    {
        _source = Path.Combine(_root, "src"); _staging = Path.Combine(_root, "staging");
        Directory.CreateDirectory(_source);
        File.WriteAllText(Path.Combine(_source, "Redline.Helper.exe"), "new helper");
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _priv = ec.ExportPkcs8PrivateKeyPem(); _pub = ec.ExportSubjectPublicKeyInfoPem();
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    SelfUpdateHandler Handler(string? key) => new(_inner, key, _staging, "1.0.1", dir => _launched.Add(dir));
    static IpcMessage Req(string dir) => IpcMessage.Create(7, MessageTypes.UpdateHelper, new UpdateHelperRequest(dir));

    [Fact]
    public async Task SignedNewerPackage_IsCopiedToStaging_AndItsInstallerStarted()
    {
        HelperPackage.Sign(_source, "1.1.0", _priv);
        var r = await Handler(_pub).HandleAsync(Req(_source), default);
        Assert.Equal(MessageTypes.Ok, r.Type);
        Assert.Equal(new[] { _staging }, _launched);
        Assert.Equal("new helper", File.ReadAllText(Path.Combine(_staging, "Redline.Helper.exe")));
    }

    [Fact]
    public async Task UnsignedPackage_IsRefused_AndNothingStarts()
    {
        var r = await Handler(_pub).HandleAsync(Req(_source), default);
        Assert.Equal(MessageTypes.ErrorResponse, r.Type);
        Assert.Empty(_launched);
    }

    [Fact]
    public async Task TamperedPackage_IsRefused()
    {
        HelperPackage.Sign(_source, "1.1.0", _priv);
        File.WriteAllText(Path.Combine(_source, "Redline.Helper.exe"), "swapped");
        var r = await Handler(_pub).HandleAsync(Req(_source), default);
        Assert.Equal(MessageTypes.ErrorResponse, r.Type);
        Assert.Empty(_launched);
    }

    [Fact]
    public async Task OlderPackage_IsRefused()
    {
        HelperPackage.Sign(_source, "1.0.0", _priv);
        var r = await Handler(_pub).HandleAsync(Req(_source), default);
        Assert.Equal(MessageTypes.ErrorResponse, r.Type);
        Assert.Empty(_launched);
    }

    [Fact]
    public async Task BuildWithoutReleaseKey_Refuses()
    {
        HelperPackage.Sign(_source, "1.1.0", _priv);
        var r = await Handler(null).HandleAsync(Req(_source), default);
        Assert.Equal(MessageTypes.ErrorResponse, r.Type);
        Assert.Empty(_launched);
    }

    [Fact]
    public async Task OtherRequests_GoToTheEngine()
    {
        var r = await Handler(_pub).HandleAsync(IpcMessage.Create<object?>(3, MessageTypes.GetState, null), default);
        Assert.Equal(MessageTypes.Ok, r.Type);
        Assert.Equal(1, _inner.Calls);
    }

    sealed class Inner : IRequestHandler
    {
        public int Calls;
        public event Action<IpcMessage>? Event { add { } remove { } }
        public int SubscriberCount { get; set; }
        public Task<IpcMessage> HandleAsync(IpcMessage req, CancellationToken ct) { Calls++; return Task.FromResult(IpcMessage.OkFor(req.Id, null)); }
    }
}
