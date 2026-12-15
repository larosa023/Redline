using System.Collections.ObjectModel;
using Redline.Core.Alerts;

namespace Redline.App.ViewModels;

public sealed record SensorChoice(AlertSensor Sensor, string Name);

public sealed class AlertRuleViewModel : ObservableObject
{
    readonly Action _changed;
    AlertSensor _sensor;
    bool _above, _enabled;
    double _threshold;
    double _for;

    public AlertRuleViewModel(AlertRule r, Action changed, Action<AlertRuleViewModel> remove)
    {
        Id = r.Id; _sensor = r.Sensor; _above = r.When == AlertWhen.Above; _threshold = r.Threshold; _for = r.ForSeconds; _enabled = r.Enabled;
        _changed = changed;
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    public string Id { get; }
    public RelayCommand RemoveCommand { get; }
    public AlertSensor Sensor { get => _sensor; set { if (SetProperty(ref _sensor, value)) { OnPropertyChanged(nameof(Unit)); OnPropertyChanged(nameof(Words)); _changed(); } } }
    public bool Above { get => _above; set { if (SetProperty(ref _above, value)) { OnPropertyChanged(nameof(Words)); _changed(); } } }
    public double Threshold { get => _threshold; set { if (SetProperty(ref _threshold, value)) { OnPropertyChanged(nameof(Words)); _changed(); } } }
    public double ForSeconds { get => _for; set { if (SetProperty(ref _for, value)) { OnPropertyChanged(nameof(Words)); _changed(); } } }
    public bool Enabled { get => _enabled; set { if (SetProperty(ref _enabled, value)) _changed(); } }
    public string Unit => AlertEvaluator.Unit(_sensor);

    /// <summary>The rule in one sentence, e.g. "GPU hotspot above 100 °C for 10 s".</summary>
    public string Words => _sensor == AlertSensor.FanStoppedWhileHot
        ? $"GPU fans stopped while the card is above {_threshold:0} °C for {_for:0} s"
        : $"{AlertEvaluator.SensorName(_sensor)} {(_above ? "above" : "below")} {_threshold:0.#} {Unit} for {_for:0} s";

    public AlertRule ToRule() => new(Id, _sensor, _above || _sensor == AlertSensor.FanStoppedWhileHot ? AlertWhen.Above : AlertWhen.Below,
        _threshold, (int)Math.Round(double.IsFinite(_for) ? _for : 0), _enabled);
}

/// <summary>Settings › Alerts: a pop-up when any sensor crosses a line you pick.</summary>
public sealed class AlertsViewModel : ObservableObject
{
    readonly ShellViewModel _shell;
    bool _loading, _dirty;
    string _error = "";

    public AlertsViewModel(ShellViewModel shell)
    {
        _shell = shell;
        AddCommand = new RelayCommand(Add, () => Rules.Count < AlertRule.MaxRules);
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => _dirty && Error.Length == 0);
        DefaultsCommand = new RelayCommand(() => Load(AlertRule.Defaults, dirty: true));
    }

    public static IReadOnlyList<SensorChoice> Sensors { get; } =
        Enum.GetValues<AlertSensor>().Select(s => new SensorChoice(s, AlertEvaluator.SensorName(s))).ToList();

    public ObservableCollection<AlertRuleViewModel> Rules { get; } = new();
    public RelayCommand AddCommand { get; }
    public AsyncRelayCommand SaveCommand { get; }
    public RelayCommand DefaultsCommand { get; }
    public string Error { get => _error; private set => SetProperty(ref _error, value); }
    public bool Dirty => _dirty;

    internal void OnState()
    {
        if (_dirty || _shell.State is not { } s) return;
        Load(s.Settings.Alerts, dirty: false);
    }

    void Load(IReadOnlyList<AlertRule> rules, bool dirty)
    {
        _loading = true;
        Rules.Clear();
        foreach (var r in rules) Rules.Add(new AlertRuleViewModel(r, Changed, Remove));
        _loading = false;
        _dirty = dirty;
        Validate();
    }

    void Add()
    {
        var n = 1;
        while (Rules.Any(r => r.Id == $"custom-{n}")) n++;
        Rules.Add(new AlertRuleViewModel(new AlertRule($"custom-{n}", AlertSensor.GpuTemp, AlertWhen.Above, 85, 10), Changed, Remove));
        Changed();
    }

    void Remove(AlertRuleViewModel r) { Rules.Remove(r); Changed(); }

    void Changed()
    {
        if (_loading) return;
        _dirty = true;
        Validate();
    }

    void Validate()
    {
        Error = Rules.SelectMany(r => r.ToRule().Validate()).FirstOrDefault() ?? "";
        OnPropertyChanged(nameof(Dirty));
        SaveCommand.NotifyCanExecuteChanged();
        AddCommand.NotifyCanExecuteChanged();
    }

    async Task SaveAsync()
    {
        var rules = Rules.Select(r => r.ToRule()).ToList();
        _dirty = false;
        await _shell.UpdateSettingsAsync(s => s with { Alerts = rules });
        if (_shell.LastError is { } e) { _dirty = true; Error = e; }
        Validate();
    }
}
