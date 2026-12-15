using Redline.Ipc;

namespace Redline.App.ViewModels;

public sealed record OverlayItemChoice(string Key, string Label);

/// <summary>In-game overlay text. Visible only while it's on and a game has presented frames in the last few seconds.</summary>
public sealed class OverlayViewModel(ShellViewModel shell) : ObservableObject
{
    DateTimeOffset _last = DateTimeOffset.MinValue;
    FpsSampleEvent? _fpsSample;
    TelemetryEvent? _tele;
    string _fps = "", _stats = "";
    bool _visible;

    public static IReadOnlyList<OverlayItemChoice> AllItems { get; } =
    [
        new("fps", "FPS"), new("lows", "1% lows"), new("gpuTemp", "GPU temperature"), new("hotspot", "GPU hotspot"),
        new("gpuLoad", "GPU load"), new("gpuPower", "GPU power"), new("gpuClock", "GPU clock"), new("vram", "Video memory used"),
        new("cpuTemp", "CPU temperature"), new("cpuLoad", "CPU load"), new("ram", "RAM used"),
    ];

    /// <summary>What it showed before it could be customised; used while the list in settings is empty.</summary>
    public static IReadOnlyList<string> DefaultItems { get; } = ["fps", "lows", "gpuTemp", "gpuLoad", "gpuPower", "cpuTemp", "cpuLoad"];

    public IReadOnlyList<string> Items => shell.State?.Settings.OverlayItems is { Count: > 0 } i ? i : DefaultItems;
    public bool Shows(string key) => Items.Contains(key);

    public async Task SetItemAsync(string key, bool on)
    {
        var list = Items.ToList();
        if (on && !list.Contains(key)) list.Add(key);
        if (!on) list.Remove(key);
        if (list.Count == 0) return;   // keep at least one thing on screen
        var ordered = AllItems.Select(a => a.Key).Where(list.Contains).ToList();
        await shell.UpdateSettingsAsync(s => s with { OverlayItems = ordered });
    }

    public bool Enabled => shell.State?.Settings.OverlayEnabled == true;
    public string Corner => shell.State?.Settings.OverlayCorner ?? "TopLeft";
    public string Size => shell.State?.Settings.OverlaySize ?? "Medium";
    public double Scale => Size switch { "Small" => 0.8, "Large" => 1.3, _ => 1.0 };
    public bool Visible { get => _visible; private set => SetProperty(ref _visible, value); }
    public string FpsText { get => _fps; private set => SetProperty(ref _fps, value); }
    public string StatsText { get => _stats; private set => SetProperty(ref _stats, value); }

    internal void OnFps(FpsSampleEvent e)
    {
        _last = DateTimeOffset.UtcNow;
        _fpsSample = e;
        Render();
        Tick(_last);
    }

    internal void OnTelemetry(TelemetryEvent e) { _tele = e; Render(); }

    void Render()
    {
        var top = new List<string>();
        if (_fpsSample is { } f)
        {
            if (Shows("fps")) top.Add($"{f.AvgFps:0} FPS");
            if (Shows("lows")) top.Add($"1% low {f.OnePercentLowFps:0}");
        }
        var rest = new List<string>();
        if (_tele?.Gpu is { } g)
        {
            var gpu = new List<string>();
            if (Shows("gpuTemp")) gpu.Add($"{g.TempC:0}°");
            if (Shows("hotspot") && g.HotspotC is { } h) gpu.Add($"hot {h:0}°");
            if (Shows("gpuLoad")) gpu.Add($"{g.UsagePct:0}%");
            if (Shows("gpuPower")) gpu.Add($"{g.PowerW:0} W");
            if (Shows("gpuClock")) gpu.Add($"{g.CoreClockMhz:0} MHz");
            if (Shows("vram")) gpu.Add($"{g.VramUsedMb / 1024:0.0} GB");
            if (gpu.Count > 0) rest.Add("GPU " + string.Join(" · ", gpu));
        }
        if (_tele?.Cpu is { } c)
        {
            var cpu = new List<string>();
            if (Shows("cpuTemp") && c.PackageTempC is { } t) cpu.Add($"{t:0}°");
            if (Shows("cpuLoad")) cpu.Add($"{c.UsagePct:0}%");
            if (Shows("ram") && c.RamUsedGb is { } r) cpu.Add($"RAM {r:0.0} GB");
            if (cpu.Count > 0) rest.Add("CPU " + string.Join(" · ", cpu));
        }
        // With no frame numbers chosen, the sensors take the big line.
        if (top.Count == 0 && rest.Count > 0) { FpsText = rest[0]; StatsText = string.Join("   ", rest.Skip(1)); return; }
        FpsText = string.Join(" · ", top);
        StatsText = string.Join("   ", rest);
    }

    public void Tick(DateTimeOffset now) => Visible = Enabled && now - _last < TimeSpan.FromSeconds(3);

    internal void OnState()
    {
        OnPropertyChanged(nameof(Enabled)); OnPropertyChanged(nameof(Corner)); OnPropertyChanged(nameof(Size)); OnPropertyChanged(nameof(Scale));
        OnPropertyChanged(nameof(Items));
        Render();
        Tick(DateTimeOffset.UtcNow);
    }
}
