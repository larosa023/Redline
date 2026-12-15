using System.Text.Json;
using Redline.Core.Alerts;
using Redline.Core.Fans;
using Redline.Core.Gpu;
using Redline.Core.Stats;
using Redline.Core.Storage;
using Redline.Ipc;

namespace Redline.Engine;

/// <summary>1.1 features: smarter fan control, sensor alerts and real-game frame rates.</summary>
public sealed partial class Engine
{
    readonly AlertEvaluator _alerts = new();
    readonly string _gameFpsPath;
    readonly GameFpsLog _gameFps;
    readonly object _gameFpsLock = new();
    DateTimeOffset _gameFpsSaved;
    bool _gameFpsDirty;

    /// <summary>Frame rate is measured while the overlay is on or game FPS tracking is turned on.</summary>
    bool FramesWanted => _settings.OverlayEnabled || _settings.FpsTracking;

    // ---------------- fans ----------------

    async Task RunFanCurveAsync(Slot s, Telemetry t, List<(string, object)> events)
    {
        if (s.Dev is not IFanPercentControl fan) return;
        var curve = s.Active.Fan;
        if (!Equals(curve, s.FanCurveRunning))
        {
            s.FanCurveRunning = curve;
            s.Fan.Reset();
            s.FanWatch.Reset();
            s.FanHandedBack = false;
        }
        if (curve is null || s.FanHandedBack) return;

        var cmd = s.Fan.Step(t.TempC, curve);
        try
        {
            switch (cmd)
            {
                case FanCommand.SetPercent p: await fan.SetFanPercentAsync(p.Pct, CancellationToken.None); break;
                case FanCommand.Auto: await fan.SetFanAutoAsync(CancellationToken.None); break;
            }
        }
        catch (Exception) { /* next tick tries again; the temperature guard still protects the card */ }

        if (s.FanWatch.Observe(t.TempC, t.FanRpm, s.Fan.HandedOff ? null : s.Fan.LastPct))
        {
            s.FanHandedBack = true;
            try { await fan.SetFanAutoAsync(CancellationToken.None); } catch (Exception) { }
            events.Add((MessageTypes.Toast, new ToastEvent("Fans handed back to your card",
                $"{s.Dev.Name} reported its fans weren't spinning at {t.TempC:0} °C, so Redline gave fan control back to the card. Reapply your profile to use your curve again.",
                "warning")));
            events.Add((MessageTypes.State, BuildState()));
        }
    }

    // ---------------- alerts ----------------

    void CheckAlerts(Core.Cpu.CpuState? cpu, List<(string, object)> events)
    {
        if (_settings.Alerts.Count == 0) return;
        var now = _time.GetUtcNow();
        double? fps = _lastFps is { } f && now - f.At <= TimeSpan.FromSeconds(6) ? f.Fps : null;
        var snap = SensorSnapshot.From(now, Primary?.LastTelemetry, cpu, fps);
        IReadOnlyList<AlertFired> fired;
        try { fired = _alerts.Evaluate(snap, _settings.Alerts); } catch (Exception) { return; }
        foreach (var a in fired) events.Add((MessageTypes.Toast, new ToastEvent(a.Title, a.Message, "warning")));
    }

    // ---------------- game frame rates ----------------

    void RecordGameFrames(string process, IReadOnlyList<double> frameTimesMs)
    {
        if (!_settings.FpsTracking) return;
        var profile = Primary?.ActiveProfileId ?? "custom";
        lock (_gameFpsLock)
        {
            _gameFps.Add(process, profile, frameTimesMs, _time.GetUtcNow());
            _gameFpsDirty = true;
        }
    }

    static GameFpsLog LoadGameFps(string path)
    {
        try
        {
            if (File.Exists(path))
                return new GameFpsLog(JsonSerializer.Deserialize<List<GameFpsRecord>>(File.ReadAllText(path), Json.Options));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new GameFpsLog();
    }

    void MaybeSaveGameFps()
    {
        if (_time.GetUtcNow() - _gameFpsSaved >= TimeSpan.FromMinutes(2)) SaveGameFps();
    }

    void SaveGameFps()
    {
        lock (_gameFpsLock)
        {
            if (!_gameFpsDirty) return;
            try
            {
                Json.WriteAtomic(_gameFpsPath, JsonSerializer.Serialize(_gameFps.Records, Json.Options));
                _gameFpsDirty = false;
                _gameFpsSaved = _time.GetUtcNow();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    IpcMessage GetGameFps(IpcMessage req)
    {
        lock (_gameFpsLock)
        {
            var names = _profiles.All().ToDictionary(p => p.Id, p => p.Name);
            var rows = _gameFps.Compare(Profile.FactoryId)
                .Select(c => new GameFpsRow(c, names.GetValueOrDefault(c.ProfileId, c.ProfileId == "custom" ? "Custom settings" : "Deleted profile")))
                .ToList();
            return IpcMessage.OkFor(req.Id, new GameFpsResponse(rows, _settings.FpsTracking));
        }
    }

    IpcMessage ClearGameFps(IpcMessage req)
    {
        lock (_gameFpsLock) { _gameFps.Clear(); _gameFpsDirty = true; }
        SaveGameFps();
        return IpcMessage.OkFor(req.Id);
    }
}
