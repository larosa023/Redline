using Redline.Core.Stats;
using Xunit;

namespace Redline.Core.Tests.Stats;

public class GameFpsTests
{
    static readonly DateTimeOffset T = DateTimeOffset.UnixEpoch;

    static double[] Frames(double ms, int n) => Enumerable.Repeat(ms, n).ToArray();

    [Fact]
    public void AverageAndLows_MatchFrameStats()
    {
        var rng = new Random(4);
        var ft = Enumerable.Range(0, 20_000).Select(_ => 5 + rng.NextDouble() * 10 + (rng.Next(100) == 0 ? 20 : 0)).ToArray();
        var log = new GameFpsLog();
        foreach (var chunk in ft.Chunk(500)) log.Add("game.exe", "factory", chunk, T);
        var r = Assert.Single(log.Records);
        var (avg, low) = FrameStats.From(ft);
        Assert.Equal(avg, r.AvgFps, 6);
        Assert.InRange(r.OnePercentLowFps, low * 0.98, low * 1.02);   // 0.1 ms buckets
        Assert.Equal(ft.Sum() / 1000, r.Seconds, 6);
    }

    [Fact]
    public void Browsers_AndRedline_AreNotGames()
    {
        var log = new GameFpsLog();
        log.Add("chrome.exe", "factory", Frames(16, 100), T);
        log.Add(@"C:\x\Redline.exe", "factory", Frames(16, 100), T);
        Assert.Empty(log.Records);
    }

    [Fact]
    public void Compare_NeedsAMinuteOfEach()
    {
        var log = new GameFpsLog();
        log.Add("game.exe", "factory", Frames(10, 3000), T);          // 30 s at 100 FPS
        log.Add("game.exe", "send-it", Frames(9, 8000), T);           // 72 s
        var c = Assert.Single(log.Compare("factory"));
        Assert.False(c.Ready);
        Assert.Null(c.AvgGainPct);
        log.Add("game.exe", "factory", Frames(10, 4000), T.AddMinutes(1));
        c = Assert.Single(log.Compare("factory"));
        Assert.True(c.Ready);
        Assert.InRange(c.AvgGainPct!.Value, 11.0, 11.2);              // 111.1 vs 100 FPS
    }

    [Fact]
    public void IgnoresBadFrameTimes_AndCapsRecords()
    {
        var log = new GameFpsLog();
        log.Add("g.exe", "p", [double.NaN, -1, 0, 5000, 10], T);
        Assert.Equal(1, log.Records[0].Frames);
        for (var i = 0; i < GameFpsLog.MaxRecords + 20; i++) log.Add($"g{i}.exe", "p", Frames(10, 1), T.AddSeconds(i));
        Assert.Equal(GameFpsLog.MaxRecords, log.Records.Count);
        Assert.DoesNotContain(log.Records, r => r.Exe == "g.exe");
    }

    [Fact]
    public void RoundTripsThroughJson()
    {
        var log = new GameFpsLog();
        log.Add("game.exe", "factory", Frames(10, 100), T);
        var json = System.Text.Json.JsonSerializer.Serialize(log.Records, Redline.Core.Storage.Json.Options);
        var back = new GameFpsLog(System.Text.Json.JsonSerializer.Deserialize<List<GameFpsRecord>>(json, Redline.Core.Storage.Json.Options));
        Assert.Equal(100, back.Records[0].Frames);
        Assert.Equal(log.Records[0].OnePercentLowFps, back.Records[0].OnePercentLowFps);
    }
}
