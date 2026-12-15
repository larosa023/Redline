using Redline.Core.Score;
using Redline.Core.Sharing;
using Redline.Core.Stats;
using Redline.Core.Storage;
using Redline.Ipc;

namespace Redline.App.ViewModels;

/// <summary>Profile tools: before/after check, chip score, share codes.</summary>
public sealed class ToolsViewModel : ObservableObject
{
    readonly ShellViewModel _shell;
    string? _profileId = Profile.SendItId;
    string _import = "", _message = "";
    bool _busy;

    public ToolsViewModel(ShellViewModel shell)
    {
        _shell = shell;
        BeforeAfterCommand = new AsyncRelayCommand(BeforeAfterAsync, () => !_busy && Selected is { Gpu.IsFactory: false });
        ImportCommand = new AsyncRelayCommand(ImportAsync, () => _import.Trim().Length > 0);
        SaveCapCommand = new AsyncRelayCommand(SaveCapAsync, () => Selected is { } p && p.Id != Profile.FactoryId && FpsCapAvailable);
    }

    // ---- frame rate cap through the graphics driver, per profile ----
    bool _capOn;
    double _cap = 141;

    public AsyncRelayCommand SaveCapCommand { get; }
    public bool FpsCapAvailable => _shell.State?.FpsCapAvailable == true;
    public bool CapEditable => FpsCapAvailable && Selected is { } p && p.Id != Profile.FactoryId;
    public bool CapOn { get => _capOn; set => SetProperty(ref _capOn, value); }
    public double CapFps { get => _cap; set => SetProperty(ref _cap, Math.Clamp(Math.Round(double.IsFinite(value) ? value : 141), Core.Fps.FpsCapManager.MinFps, Core.Fps.FpsCapManager.MaxFps)); }
    public string CapHint => !FpsCapAvailable
        ? "A frame rate cap through the graphics driver is available on NVIDIA cards for now."
        : Selected is { Id: Profile.FactoryId } ? "Factory never changes the frame rate cap. Pick another profile."
        : _shell.Device?.ActiveProfileId == _profileId && _shell.State?.FpsCapActive is { } a ? $"On now: {a} FPS."
        : "Uses the same frame rate limit as NVIDIA's own control panel, for every game, while this profile is on. Your own setting comes back when the profile turns off, on Factory, or if you uninstall Redline. A cap a few FPS under your monitor's refresh rate keeps input lag low with G-SYNC.";

    async Task SaveCapAsync()
    {
        if (Selected is not { } p) return;
        await _shell.SendAsync(MessageTypes.SaveProfile, new ProfileRequest(p with { FpsCap = _capOn ? (int)_cap : null }));
        Message = _capOn ? $"{p.Name} will cap games at {(int)_cap} FPS when it's on." : $"{p.Name} won't change the frame rate cap.";
    }

    public AsyncRelayCommand BeforeAfterCommand { get; }

    /// <summary>Why "Run check" is greyed out, when it is.</summary>
    public string BeforeAfterHint => Selected is { Gpu.IsFactory: true }
        ? "Pick a tuned profile above to check it. Factory has nothing to compare."
        : "";
    public AsyncRelayCommand ImportCommand { get; }

    Profile? Selected => _shell.State?.Profiles.FirstOrDefault(p => p.Id == _profileId);
    string GpuName => _shell.Device?.Name ?? "";

    public string? SelectedProfileId
    {
        get => _profileId;
        set { if (SetProperty(ref _profileId, value)) Refresh(); }
    }

    public string ImportCode { get => _import; set { if (SetProperty(ref _import, value)) ImportCommand.NotifyCanExecuteChanged(); } }
    public string Message { get => _message; private set => SetProperty(ref _message, value); }
    public bool Busy { get => _busy; private set { if (SetProperty(ref _busy, value)) BeforeAfterCommand.NotifyCanExecuteChanged(); } }

    public string ShareCode => Selected is { } p ? Core.Sharing.ShareCode.Encode(p, GpuName) : "";
    public ChipScoreResult? Score => Selected is { StabilityTested: true } p && p.Id != Profile.FactoryId ? ChipScore.Compute(GpuName, p.Gpu) : null;
    public string ScoreText => Score is { } s ? $"{s.Score} / 100 · {s.Tier} (estimate)" : "Run auto-tune on this profile to get a chip score.";

    public static string Words(BeforeAfter b) =>
        $"{Numbers.Signed(b.PerfChangePct)}% performance · {Numbers.Signed(b.TempChangeC)} °C · {Numbers.Signed(b.PowerChangeW)} W";

    internal void OnState() => Refresh();

    void Refresh()
    {
        if (Selected is { } sel) { _capOn = sel.FpsCap is not null; if (sel.FpsCap is { } c) _cap = c; }
        OnPropertyChanged(nameof(CapOn)); OnPropertyChanged(nameof(CapFps)); OnPropertyChanged(nameof(FpsCapAvailable));
        OnPropertyChanged(nameof(CapEditable)); OnPropertyChanged(nameof(CapHint));
        SaveCapCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShareCode)); OnPropertyChanged(nameof(Score)); OnPropertyChanged(nameof(ScoreText));
        BeforeAfterCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(BeforeAfterHint));
    }

    async Task BeforeAfterAsync()
    {
        if (_shell.Device is not { } d || _profileId is null) return;
        Message = "Testing for about a minute: 30 seconds at factory, then 30 seconds with your tune…";
        if (await _shell.SendAsync(MessageTypes.RunBeforeAfter, new BeforeAfterRequest(d.Id, _profileId)) is not null) Busy = true;
        else Message = _shell.LastError ?? "";
    }

    internal void OnBeforeAfter(BeforeAfterResultEvent e)
    {
        Busy = false;
        Message = e.Result is { } r ? Words(r) : e.Error ?? "The check didn't finish.";
    }

    async Task ImportAsync()
    {
        var r = Core.Sharing.ShareCode.Decode(_import, GpuName);
        if (r.Error is not null || r.Profile is null)
        {
            Message = r.Error == ShareCodeError.UnsupportedVersion ? "That code is from a newer version of Redline." : "That doesn't look like a Redline code.";
            return;
        }
        if (await _shell.SendAsync(MessageTypes.ImportProfile, new ImportProfileRequest(r.Profile)) is null) return;
        Message = r.ModelMismatch
            ? $"Added \"{r.Profile.Name}\". It was made on a {r.GpuModel}, so Redline kept it inside your card's safe range. Test it before relying on it."
            : $"Added \"{r.Profile.Name}\". Run a before/after check or auto-tune to confirm it's stable on your card.";
        ImportCode = "";
    }

    /// <summary>
    /// Saves a diagnostics zip into <paramref name="folder"/> (the app passes Downloads) and returns its path.
    /// Works even if the helper is down: then the zip has only the app's logs. Nothing is uploaded.
    /// </summary>
    public async Task<string?> CreateReportAsync(string folder, IEnumerable<string> appLogDirs)
    {
        IReadOnlyDictionary<string, string> helperFiles = new Dictionary<string, string>();
        if (await _shell.SendAsync(MessageTypes.ExportReport, null) is { } r && r.PayloadAs<ReportResponse>() is { } rep)
            helperFiles = rep.Files;
        else
            helperFiles = new Dictionary<string, string> { ["helper-unavailable.txt"] = "Redline Helper didn't answer when this report was made." };
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"Redline-report-{DateTime.Now:yyyy-MM-dd-HHmmss}.zip");
            await Task.Run(() => Redline.Core.Diagnostics.ReportBuilder.BuildZip(path, helperFiles, appLogDirs,
                Redline.Core.Diagnostics.ReportRedaction.ForCurrentUser(), DateTimeOffset.Now));
            Message = $"Report saved: {Path.GetFileName(path)}. Attach it to a GitHub issue if you'd like help.";
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Message = $"Couldn't save the report: {e.Message}";
            return null;
        }
    }
}
