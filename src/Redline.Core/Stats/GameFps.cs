namespace Redline.Core.Stats;

/// <summary>Frame times seen in one game with one profile, kept as a compact histogram (0.1 ms buckets up to 100 ms).</summary>
public sealed class GameFpsRecord
{
    public const int Buckets = 1000;
    public string Exe { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public long Frames { get; set; }
    public double TotalMs { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    /// <summary>Sparse histogram: bucket index → frame count.</summary>
    public Dictionary<int, long> Histogram { get; set; } = new();

    public double Seconds => TotalMs / 1000;
    public double AvgFps => TotalMs > 0 ? 1000.0 * Frames / TotalMs : 0;

    /// <summary>FPS of the slowest 1% of frames (same idea as <see cref="FrameStats.From"/>).</summary>
    public double OnePercentLowFps
    {
        get
        {
            if (Frames == 0) return 0;
            var want = Math.Max(1, (long)Math.Ceiling(Frames * 0.01));
            long taken = 0;
            double ms = 0;
            foreach (var (b, n) in Histogram.OrderByDescending(kv => kv.Key))
            {
                var use = Math.Min(n, want - taken);
                ms += use * (b + 0.5) / 10.0;
                taken += use;
                if (taken >= want) break;
            }
            return taken == 0 ? 0 : 1000.0 / (ms / taken);
        }
    }

    public void Add(IEnumerable<double> frameTimesMs, DateTimeOffset at)
    {
        foreach (var ms in frameTimesMs)
        {
            if (!(ms > 0) || ms > 1000) continue;
            var b = Math.Min(Buckets - 1, (int)(ms * 10));
            Histogram[b] = Histogram.GetValueOrDefault(b) + 1;
            Frames++;
            TotalMs += ms;
        }
        LastSeen = at;
    }
}

public sealed record GameFpsSummary(string Exe, string ProfileId, double Seconds, double AvgFps, double OnePercentLowFps);

/// <summary>How a game compares under one profile versus factory settings. Null figures = not enough play yet.</summary>
public sealed record GameComparison(string Exe, string ProfileId, GameFpsSummary? WithProfile, GameFpsSummary? Factory)
{
    public const double MinSeconds = 60;
    public bool Ready => WithProfile is { Seconds: >= MinSeconds } && Factory is { Seconds: >= MinSeconds };
    public double? AvgGainPct => Ready ? (WithProfile!.AvgFps / Factory!.AvgFps - 1) * 100 : null;
    public double? LowGainPct => Ready ? (WithProfile!.OnePercentLowFps / Factory!.OnePercentLowFps - 1) * 100 : null;
}

/// <summary>Real-game frame rate per game and profile. Read-only measurement; nothing is changed in the game.</summary>
public sealed class GameFpsLog
{
    public const int MaxRecords = 200;

    /// <summary>Apps that present frames but aren't games.</summary>
    public static readonly IReadOnlySet<string> NotGames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "dwm.exe", "explorer.exe", "Redline.exe", "Redline.Helper.exe", "SearchHost.exe", "StartMenuExperienceHost.exe",
        "TextInputHost.exe", "ShellExperienceHost.exe", "chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "opera.exe",
        "Discord.exe", "Spotify.exe", "steamwebhelper.exe", "EpicGamesLauncher.exe", "Steam.exe", "Teams.exe", "ms-teams.exe",
        "Code.exe", "obs64.exe", "Photoshop.exe", "vlc.exe", "mpc-hc64.exe", "Slack.exe", "WhatsApp.exe", "NVIDIA app.exe",
        "NVIDIA Overlay.exe", "GameBar.exe", "XboxPcApp.exe", "Battle.net.exe", "EADesktop.exe", "upc.exe", "GalaxyClient.exe",
        "ApplicationFrameHost.exe", "SystemSettings.exe", "LockApp.exe", "Widgets.exe",
    };

    readonly List<GameFpsRecord> _records;

    public GameFpsLog(IEnumerable<GameFpsRecord>? records = null) => _records = records?.Where(r => !string.IsNullOrEmpty(r.Exe)).ToList() ?? new();

    public IReadOnlyList<GameFpsRecord> Records => _records;

    /// <summary>File name from a Windows or Unix path.</summary>
    public static string FileName(string exe) => exe[(exe.LastIndexOfAny(['\\', '/']) + 1)..].Trim();

    public static bool IsGame(string exe) => !string.IsNullOrWhiteSpace(exe) && FileName(exe).Length > 0 && !NotGames.Contains(FileName(exe));

    public void Add(string exe, string profileId, IReadOnlyList<double> frameTimesMs, DateTimeOffset at)
    {
        if (!IsGame(exe) || frameTimesMs.Count == 0) return;
        exe = FileName(exe);
        var r = _records.FirstOrDefault(x => string.Equals(x.Exe, exe, StringComparison.OrdinalIgnoreCase) && x.ProfileId == profileId);
        if (r is null)
        {
            if (_records.Count >= MaxRecords) _records.Remove(_records.MinBy(x => x.LastSeen)!);
            _records.Add(r = new GameFpsRecord { Exe = exe, ProfileId = profileId });
        }
        r.Add(frameTimesMs, at);
    }

    public void ForgetProfile(string profileId) => _records.RemoveAll(r => r.ProfileId == profileId);
    public void Clear() => _records.Clear();

    static GameFpsSummary Sum(GameFpsRecord r) => new(r.Exe, r.ProfileId, r.Seconds, r.AvgFps, r.OnePercentLowFps);

    /// <summary>For each game, how each non-factory profile compares with factory settings, most recently played first.</summary>
    public IReadOnlyList<GameComparison> Compare(string factoryId)
    {
        var list = new List<GameComparison>();
        foreach (var g in _records.GroupBy(r => r.Exe, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Max(r => r.LastSeen)))
        {
            var f = g.FirstOrDefault(r => r.ProfileId == factoryId);
            var others = g.Where(r => r.ProfileId != factoryId).OrderByDescending(r => r.LastSeen).ToList();
            if (others.Count == 0) list.Add(new GameComparison(g.Key, factoryId, null, f is null ? null : Sum(f)));
            foreach (var o in others) list.Add(new GameComparison(g.Key, o.ProfileId, Sum(o), f is null ? null : Sum(f)));
        }
        return list;
    }
}
