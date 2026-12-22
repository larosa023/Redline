using System.Collections.ObjectModel;
using Redline.Core.Fans;
using Redline.Core.Gpu;
using Redline.Core.Safety;
using Redline.Ipc;

namespace Redline.App.ViewModels;

public sealed class FanPointViewModel(int temp, int pct, Action changed) : ObservableObject
{
    int _t = temp, _p = pct;
    public int TempC { get => _t; set { if (SetProperty(ref _t, value)) changed(); } }
    public int Pct { get => _p; set { if (SetProperty(ref _p, value)) changed(); } }
}

/// <summary>Drag-to-edit fan curve. Applying stages it like any other change (keep-or-revert).</summary>
public sealed class FansViewModel : ObservableObject
{
    readonly ShellViewModel _shell;
    bool _custom, _fanStop;
    double _smoothing = FanCurve.Default.HysteresisC, _stopBelow = 40;

    public FansViewModel(ShellViewModel shell)
    {
        _shell = shell;
        ApplyCommand = new AsyncRelayCommand(ApplyAsync, () => CanControl && Errors.Count == 0 && HasChanges && _shell.Tune.PendingToken is null);
        AddPointCommand = new RelayCommand(AddPoint, () => Points.Count < 8);
        RemovePointCommand = new RelayCommand(() => { if (Points.Count > 2) { Points.RemoveAt(Points.Count - 2); Changed(); } });
        ResetCommand = new RelayCommand(() => Load(FanCurve.Default));
    }

    public ObservableCollection<FanPointViewModel> Points { get; } = new();
    public ObservableCollection<string> Errors { get; } = new();
    public AsyncRelayCommand ApplyCommand { get; }
    public RelayCommand AddPointCommand { get; }
    public RelayCommand RemovePointCommand { get; }
    public RelayCommand ResetCommand { get; }

    public bool CanControl => _shell.Device?.Caps.HasFanCurve == true;
    public int MinPct => _shell.Device?.Caps.Range(Control.FanSpeed)?.Min ?? 0;
    public bool UseCustomCurve { get => _custom; set { if (SetProperty(ref _custom, value)) Changed(); } }

    public FanCurve Curve => new(Points.Select(p => new FanPoint(p.TempC, p.Pct)).ToList())
    {
        HysteresisC = (int)Math.Round(_smoothing),
        ZeroRpmBelowC = _fanStop ? (int)Math.Round(_stopBelow) : null,
    };

    /// <summary>Degrees the card must cool before fans slow down again, so they don't rev up and down.</summary>
    public double SmoothingC { get => _smoothing; set { if (SetProperty(ref _smoothing, Math.Clamp(Math.Round(value), 0, FanCurve.MaxHysteresisC))) Changed(); } }

    /// <summary>Let the card's own fan-stop take over below a temperature (quiet at the desktop).</summary>
    public bool FanStop { get => _fanStop; set { if (SetProperty(ref _fanStop, value)) Changed(); } }
    public double FanStopBelowC { get => _stopBelow; set { if (SetProperty(ref _stopBelow, Math.Clamp(Math.Round(value), FanCurve.MinZeroRpmC, FanCurve.MaxZeroRpmC))) Changed(); } }
    public int SmoothingMax => FanCurve.MaxHysteresisC;
    public int FanStopMin => FanCurve.MinZeroRpmC;
    public int FanStopMax => FanCurve.MaxZeroRpmC;

    /// <summary>What's on screen differs from what the card is running (so there's something to apply).</summary>
    public bool HasChanges => !Same(_custom ? Curve : null, _shell.Device?.Active.Fan);

    static bool Same(FanCurve? a, FanCurve? b) =>
        a is null || b is null ? a is null && b is null
        : a.HysteresisC == b.HysteresisC && a.ZeroRpmBelowC == b.ZeroRpmBelowC && a.Points.SequenceEqual(b.Points);

    /// <summary>Redline saw the fans not spinning while the card was warm and gave fan control back to the card.</summary>
    public bool FanHandedBack => _shell.Device?.FanHandedBack == true;

    internal void OnState()
    {
        OnPropertyChanged(nameof(CanControl)); OnPropertyChanged(nameof(MinPct)); OnPropertyChanged(nameof(FanHandedBack));
        var active = _shell.Device?.Active.Fan;
        _custom = active is not null;
        OnPropertyChanged(nameof(UseCustomCurve));
        Load(active ?? FanCurve.Default);
    }

    void Load(FanCurve c)
    {
        _smoothing = c.HysteresisC; _fanStop = c.ZeroRpmBelowC is not null; _stopBelow = c.ZeroRpmBelowC ?? 40;
        OnPropertyChanged(nameof(SmoothingC)); OnPropertyChanged(nameof(FanStop)); OnPropertyChanged(nameof(FanStopBelowC));
        Points.Clear();
        foreach (var p in c.Points) Points.Add(new FanPointViewModel(p.TempC, p.Pct, Changed));
        Changed();
    }

    void AddPoint()
    {
        var last = Points[^1];
        var prev = Points.Count > 1 ? Points[^2] : last;
        Points.Insert(Points.Count - 1, new FanPointViewModel((prev.TempC + last.TempC) / 2, (prev.Pct + last.Pct) / 2, Changed));
        Changed();
    }

    void Changed()
    {
        Errors.Clear();
        if (_custom) foreach (var e in Curve.Validate(MinPct)) Errors.Add(e);
        OnPropertyChanged(nameof(HasChanges));
        ApplyCommand.NotifyCanExecuteChanged();
        AddPointCommand.NotifyCanExecuteChanged();
    }

    async Task ApplyAsync()
    {
        if (_shell.Device is not { } d) return;
        var s = d.Active with { Fan = _custom ? Curve : null };
        var safety = _shell.State?.Settings.Safety ?? SafetyOptions.Default;
        await _shell.SendAsync(MessageTypes.StageApply, new StageApplyRequest(d.Id, s, safety));
    }
}
