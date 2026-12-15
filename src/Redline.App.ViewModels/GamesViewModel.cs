using System.Collections.ObjectModel;
using Redline.Core.Games;
using Redline.Core.Storage;

namespace Redline.App.ViewModels;

public sealed class GameRuleItem(string exe, string profileName, Func<Task> remove)
{
    public string ExeName { get; } = exe;
    public string ProfileName { get; } = profileName;
    public AsyncRelayCommand RemoveCommand { get; } = new(remove);
}

public sealed record ProfileChoice(string Id, string Name);

/// <summary>One game's real frame rate with a profile versus factory, from normal play.</summary>
public sealed record GameFpsItem(string Game, string ProfileName, string Result, bool Ready)
{
    public static GameFpsItem From(Redline.Ipc.GameFpsRow r)
    {
        var c = r.Comparison;
        var game = Path.GetFileNameWithoutExtension(c.Exe);
        if (c.Ready)
            return new(game, r.ProfileName,
                $"{Numbers.Signed(c.AvgGainPct!.Value)}% average FPS ({c.Factory!.AvgFps:0} → {c.WithProfile!.AvgFps:0}) · {Numbers.Signed(c.LowGainPct!.Value)}% 1% lows ({c.Factory.OnePercentLowFps:0} → {c.WithProfile.OnePercentLowFps:0})",
                true);
        static string Mins(double s) => $"{Math.Floor(s / 60):0} of {Redline.Core.Stats.GameComparison.MinSeconds / 60:0} min";
        var need = new List<string>();
        if (c.WithProfile is not { Seconds: >= Redline.Core.Stats.GameComparison.MinSeconds }) need.Add($"with {r.ProfileName} ({Mins(c.WithProfile?.Seconds ?? 0)})");
        if (c.Factory is not { Seconds: >= Redline.Core.Stats.GameComparison.MinSeconds }) need.Add($"at factory ({Mins(c.Factory?.Seconds ?? 0)})");
        return new(game, r.ProfileName, $"Play a bit more {string.Join(" and ", need)} to compare.", false);
    }
}

/// <summary>Games page: when a chosen game starts, its profile switches on; when it closes, your usual profile comes back.</summary>
public sealed class GamesViewModel : ObservableObject
{
    readonly ShellViewModel _shell;
    string _newExe = "";
    string? _newProfile = Profile.SendItId;

    public GamesViewModel(ShellViewModel shell)
    {
        _shell = shell;
        AddCommand = new AsyncRelayCommand(AddAsync, () => Normalize(_newExe) is { Length: > 4 } && _newProfile is not null);
        RefreshFpsCommand = new AsyncRelayCommand(RefreshFpsAsync);
        ClearFpsCommand = new AsyncRelayCommand(async () => { await _shell.SendAsync(Redline.Ipc.MessageTypes.ClearGameFps, null); await RefreshFpsAsync(); });
    }

    public ObservableCollection<GameFpsItem> FpsResults { get; } = new();
    public AsyncRelayCommand RefreshFpsCommand { get; }
    public AsyncRelayCommand ClearFpsCommand { get; }
    public bool NoFpsResults => FpsResults.Count == 0;

    /// <summary>Measure real games' FPS in the background (needs nothing in the game; uses Windows' own frame events).</summary>
    public bool FpsTracking
    {
        get => _shell.State?.Settings.FpsTracking == true;
        set { if (value != FpsTracking) _ = _shell.UpdateSettingsAsync(s => s with { FpsTracking = value }); }
    }

    public async Task RefreshFpsAsync()
    {
        if (await _shell.SendAsync(Redline.Ipc.MessageTypes.GetGameFps, null) is not { } r || r.PayloadAs<Redline.Ipc.GameFpsResponse>() is not { } g) return;
        FpsResults.Clear();
        foreach (var row in g.Games.OrderByDescending(x => x.Comparison.Ready).ThenBy(x => x.Comparison.Exe)) FpsResults.Add(GameFpsItem.From(row));
        OnPropertyChanged(nameof(NoFpsResults));
    }

    public Func<IReadOnlyList<string>> RunningApps { get; set; } = () => [];
    public ObservableCollection<GameRuleItem> Rules { get; } = new();
    public ObservableCollection<ProfileChoice> Profiles { get; } = new();
    public AsyncRelayCommand AddCommand { get; }

    public string NewExe { get => _newExe; set { if (SetProperty(ref _newExe, value)) AddCommand.NotifyCanExecuteChanged(); } }
    public string? NewProfileId { get => _newProfile; set { if (SetProperty(ref _newProfile, value)) AddCommand.NotifyCanExecuteChanged(); } }

    static string Normalize(string exe)
    {
        var e = Path.GetFileName(exe.Trim().Trim('"'));
        return e.Length == 0 ? "" : e.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? e : e + ".exe";
    }

    internal void OnState()
    {
        OnPropertyChanged(nameof(FpsTracking));
        if (_shell.State is not { } s) return;
        Profiles.Clear();
        foreach (var p in s.Profiles) Profiles.Add(new ProfileChoice(p.Id, p.Name));
        Rules.Clear();
        foreach (var r in s.Settings.GameRules)
            Rules.Add(new GameRuleItem(r.ExeName, s.Profiles.FirstOrDefault(p => p.Id == r.ProfileId)?.Name ?? r.ProfileId, () => RemoveAsync(r)));
    }

    async Task AddAsync()
    {
        var exe = Normalize(_newExe);
        await _shell.UpdateSettingsAsync(s => s.GameRules.Any(r => string.Equals(r.ExeName, exe, StringComparison.OrdinalIgnoreCase))
            ? s
            : s with { GameRules = [.. s.GameRules, new GameRule(exe, _newProfile!)] });
        NewExe = "";
    }

    Task RemoveAsync(GameRule rule) => _shell.UpdateSettingsAsync(s => s with { GameRules = s.GameRules.Where(r => r != rule).ToList() });
}
