using System.Collections.ObjectModel;
using Redline.Core.Checkup;
using Redline.Ipc;

namespace Redline.App.ViewModels;

/// <summary>Facts only the app (running as you) can read: your monitor and Windows Game Mode.</summary>
public sealed record AppFacts(int? DisplayHz, int? DisplayMaxHz, bool? GameModeOn);

public sealed record CheckRow(string Title, string Summary, string? HowTo, CheckStatus Status)
{
    public string Mark => Status switch { CheckStatus.Good => "✓", CheckStatus.Tip => "i", CheckStatus.Problem => "!", _ => "?" };
    public bool HasHowTo => !string.IsNullOrEmpty(HowTo);
    public bool Known => Status != CheckStatus.Unknown;
    public bool NotKnown => !Known;
}

/// <summary>
/// Checkup page: a read-only look at what holds a fast PC back (Redline changes none of it), plus a scan of the
/// graphics card's memory for errors.
/// </summary>
public sealed class CheckupViewModel : ObservableObject
{
    readonly ShellViewModel _shell;
    string _summary = "", _vramLabel = "", _vramResult = "";
    double _vramFraction;
    bool _vramRunning;
    double _passes = 2;

    public CheckupViewModel(ShellViewModel shell)
    {
        _shell = shell;
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        StartVramCommand = new AsyncRelayCommand(StartVramAsync, () => !VramRunning && _shell.Device is not null && _shell.Tune.PendingToken is null);
        CancelVramCommand = new AsyncRelayCommand(() => _shell.SendAsync(MessageTypes.CancelVramTest, null), () => VramRunning);
    }

    public Func<AppFacts> ReadAppFacts { get; set; } = () => new AppFacts(null, null, null);
    public ObservableCollection<CheckRow> Items { get; } = new();
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand StartVramCommand { get; }
    public AsyncRelayCommand CancelVramCommand { get; }
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    public double VramPasses { get => _passes; set => SetProperty(ref _passes, Math.Clamp(Math.Round(double.IsFinite(value) ? value : 2), Core.Vram.VramAdvice.MinPasses, 5)); }
    public bool VramRunning { get => _vramRunning; private set { if (SetProperty(ref _vramRunning, value)) { StartVramCommand.NotifyCanExecuteChanged(); CancelVramCommand.NotifyCanExecuteChanged(); } } }
    public double VramFraction { get => _vramFraction; private set => SetProperty(ref _vramFraction, value); }
    public string VramLabel { get => _vramLabel; private set => SetProperty(ref _vramLabel, value); }
    public string VramResult { get => _vramResult; private set => SetProperty(ref _vramResult, value); }

    public async Task RefreshAsync()
    {
        if (await _shell.SendAsync(MessageTypes.GetCheckup, null) is not { } r || r.PayloadAs<CheckupResponse>() is not { } c) return;
        AppFacts app;
        try { app = ReadAppFacts(); } catch (Exception) { app = new AppFacts(null, null, null); }
        var items = Checkup.Evaluate(new CheckupFacts(c.GpuName, c.Vendor, c.Link, c.GpuBusy, c.System, app.DisplayHz, app.DisplayMaxHz, app.GameModeOn, c.Driver));
        Items.Clear();
        foreach (var i in items.OrderBy(i => i.Status switch { CheckStatus.Problem => 0, CheckStatus.Tip => 1, CheckStatus.Good => 2, _ => 3 }))
            Items.Add(new CheckRow(i.Title, i.Summary, i.HowTo, i.Status));
        var problems = items.Count(i => i.Status == CheckStatus.Problem);
        var tips = items.Count(i => i.Status == CheckStatus.Tip);
        Summary = problems > 0 ? $"{problems} thing{(problems == 1 ? "" : "s")} {(problems == 1 ? "is" : "are")} holding your PC back. Redline doesn't change these itself; each one says how."
            : tips > 0 ? $"Nothing is holding your PC back. {tips} optional tip{(tips == 1 ? "" : "s")} below."
            : items.Any(i => i.Status == CheckStatus.Unknown) ? "Everything Redline could read looks right. A few things couldn't be read on this PC."
            : "Everything Redline can check looks right.";
    }

    async Task StartVramAsync()
    {
        if (_shell.Device is not { } d) return;
        VramResult = ""; VramFraction = 0; VramLabel = "Starting…";
        if (await _shell.SendAsync(MessageTypes.StartVramTest, new VramTestRequest(d.Id, (int)_passes)) is not null) VramRunning = true;
        else { VramLabel = ""; VramResult = _shell.LastError ?? ""; }
    }

    internal void OnVramProgress(VramTestProgressEvent e)
    {
        VramFraction = e.Progress.Fraction;
        VramLabel = e.Progress.Label;
        if (e.Result is null) { VramRunning = true; return; }
        VramRunning = false;
        VramLabel = "";
        VramResult = e.Advice ?? "";
    }

    internal void OnState() => StartVramCommand.NotifyCanExecuteChanged();
}
