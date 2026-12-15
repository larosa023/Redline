using Redline.Core.Stats;
using Redline.Ipc;

namespace Redline.App.ViewModels;

/// <summary>Where recordings go. The app writes CSV files to Documents\Redline\Recordings.</summary>
public interface IRecordingSink
{
    /// <summary>Creates a new file and returns a writer for it plus its full path.</summary>
    (TextWriter Writer, string Path) Create(DateTimeOffset startedAt);
}

public sealed class FolderRecordingSink(string folder) : IRecordingSink
{
    public string Folder => folder;

    public (TextWriter Writer, string Path) Create(DateTimeOffset startedAt)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"Redline-sensors-{startedAt.ToLocalTime():yyyy-MM-dd-HHmmss}.csv");
        return (new StreamWriter(path, append: false) { AutoFlush = false }, path);
    }
}

/// <summary>
/// Records every sensor once a second to a CSV file you can open in Excel or Google Sheets. Stops by itself after
/// 24 hours so it can't fill the disk, and stops cleanly if the file can't be written.
/// </summary>
public sealed class RecorderViewModel : ObservableObject
{
    public const int MaxRows = 24 * 60 * 60;
    readonly IRecordingSink _sink;
    TextWriter? _writer;
    DateTimeOffset _lastRow = DateTimeOffset.MinValue;
    double? _fps, _low;
    DateTimeOffset _fpsAt = DateTimeOffset.MinValue;
    int _rows;
    string _path = "", _message = "";

    public RecorderViewModel(IRecordingSink sink)
    {
        _sink = sink;
        StartCommand = new RelayCommand(Start, () => !Recording);
        StopCommand = new RelayCommand(() => Stop($"Saved {_rows:N0} readings to {System.IO.Path.GetFileName(_path)}."), () => Recording);
    }

    public RelayCommand StartCommand { get; }
    public RelayCommand StopCommand { get; }
    public bool Recording => _writer is not null;
    public int Rows { get => _rows; private set { if (SetProperty(ref _rows, value)) OnPropertyChanged(nameof(Status)); } }
    public string FilePath { get => _path; private set => SetProperty(ref _path, value); }
    public string Message { get => _message; private set => SetProperty(ref _message, value); }
    public string Status => Recording ? $"Recording · {_rows:N0} readings ({TimeSpan.FromSeconds(_rows):h\\:mm\\:ss})" : "Not recording";

    /// <summary>Opens the recordings folder (set by the app).</summary>
    public Action? OpenFolder { get; set; }

    void Start()
    {
        try
        {
            var (w, path) = _sink.Create(DateTimeOffset.Now);
            w.WriteLine(SensorCsv.Header);
            _writer = w;
            FilePath = path;
            Rows = 0;
            Message = $"Recording to {System.IO.Path.GetFileName(path)}.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Message = $"Couldn't start recording: {e.Message}";
        }
        Changed();
    }

    public void Stop(string message)
    {
        if (_writer is null) return;
        try { _writer.Flush(); _writer.Dispose(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        _writer = null;
        Message = message;
        Changed();
    }

    internal void OnFps(FpsSampleEvent f) { _fps = f.AvgFps; _low = f.OnePercentLowFps; _fpsAt = DateTimeOffset.UtcNow; }

    public void OnTelemetry(TelemetryEvent t, DateTimeOffset now)
    {
        if (_writer is null || now - _lastRow < TimeSpan.FromSeconds(0.9)) return;
        _lastRow = now;
        var fresh = now - _fpsAt < TimeSpan.FromSeconds(3);
        try
        {
            _writer.WriteLine(SensorCsv.Row(now, t.Gpu, t.Cpu, fresh ? _fps : null, fresh ? _low : null));
            Rows++;
            if (_rows % 30 == 0) _writer.Flush();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            Stop($"Recording stopped because the file couldn't be written: {e.Message}");
            return;
        }
        if (_rows >= MaxRows) Stop($"Recording stopped after 24 hours. Saved to {System.IO.Path.GetFileName(_path)}.");
    }

    void Changed()
    {
        OnPropertyChanged(nameof(Recording)); OnPropertyChanged(nameof(Status));
        StartCommand.NotifyCanExecuteChanged(); StopCommand.NotifyCanExecuteChanged();
    }
}
