using System.Text.Json;
using Redline.Core.Alerts;
using Redline.Core.Fans;
using Redline.Core.Gpu;
using Redline.Core.Safety;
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

    // ---------------- checkup ----------------

    IpcMessage GetCheckup(IpcMessage req)
    {
        var s = Primary;
        GpuLink? link = null;
        if (s?.Dev is IGpuLinkInfo li) { try { link = li.ReadLink(); } catch (Exception) { } }
        Core.Checkup.SystemFacts? sys = null;
        try { sys = _system?.Read(); } catch (Exception) { }
        return IpcMessage.OkFor(req.Id, new CheckupResponse(s?.Dev.Name ?? "", s?.Dev.Vendor ?? Vendor.Simulated, link,
            s?.LastTelemetry is { UsagePct: >= 50 }, sys, s is null ? null : Core.Drivers.DriverPolicy.Check(s.Dev.Vendor, s.Dev.DriverVersion)));
    }

    // ---------------- driver changes & stability check ----------------

    (string Profile, string Old, string New)? _driverChangedSkip;
    CancellationTokenSource? _stabilityCts;
    public Task? StabilityTask { get; private set; }

    /// <summary>Profiles tested with Redline 1.0 have no driver recorded; assume the driver installed now.</summary>
    void StampDriverOnOldProfiles()
    {
        if (Primary is not { } p || p.Dev.DriverVersion.Length == 0) return;
        foreach (var prof in _profiles.All().Where(x => x.StabilityTested && x.TestedDriver is null && x.Id != Profile.FactoryId))
            _profiles.Update(prof with { TestedDriver = p.Dev.DriverVersion });
    }

    public const int MinCheckMinutes = 1, MaxCheckMinutes = 30;

    async Task<IpcMessage> StartStabilityCheckAsync(IpcMessage req)
    {
        var r = Need<StabilityCheckRequest>(req);
        var s = SlotFor(r.DeviceId);
        if (Busy) throw new InvalidOperationException("Another test is running.");
        if (r.Minutes is < MinCheckMinutes or > MaxCheckMinutes) throw new ArgumentException($"A check runs {MinCheckMinutes}–{MaxCheckMinutes} minutes.");
        if (s.Dev is IRequiresWaiver { WaiverAccepted: false }) throw new InvalidOperationException("Accept Intel's overclocking terms first.");
        var prof = TryProfile(r.ProfileId) ?? throw new KeyNotFoundException($"No profile '{r.ProfileId}'.");
        if (prof.Id == Profile.FactoryId || prof.Gpu.IsFactory) throw new InvalidOperationException("Factory settings don't need a check.");

        CancelPending(s);
        var before = s.Active;
        var beforeId = s.ActiveProfileId;
        var testing = SafetyPolicy.Validate(prof.Gpu, s.Dev.Capabilities, _settings.Safety).Clamped;
        var cts = _stabilityCts = new CancellationTokenSource();
        var minutes = r.Minutes;
        void Progress(double f, string label) =>
            Emit(MessageTypes.StabilityCheckProgress, new StabilityCheckProgressEvent(s.Dev.Id, prof.Id, f, label, null));

        // Applied while this request holds the lock. Not confirmed: if the PC crashes during the check,
        // Redline starts at factory settings next time.
        var applied = await ApplyLockedAsync(s, testing, $"stability check: {prof.Name}", confirm: false);
        s.ActiveProfileId = prof.Id;

        StabilityTask = Task.Run(async () =>
        {
            var outcome = StabilityOutcome.Passed;
            string? detail = null;
            try
            {
                for (var m = 0; m < minutes; m++)
                {
                    Progress((double)m / minutes, $"Minute {m + 1} of {minutes}");
                    var res = await _stress.RunAsync(s.Dev, TimeSpan.FromMinutes(1), cts.Token);
                    if (!res.Completed && cts.IsCancellationRequested) { outcome = StabilityOutcome.Cancelled; break; }
                    if (!res.Stable)
                    {
                        outcome = StabilityOutcome.Failed;
                        detail = res.DriverReset ? "The graphics driver reset under load." : res.Errors > 0 ? $"{res.Errors} calculation errors under load." : "The test couldn't finish.";
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { outcome = StabilityOutcome.Cancelled; }
            catch (Exception e) { outcome = StabilityOutcome.Interrupted; detail = e.Message; }

            await _gate.WaitAsync();
            try
            {
                if (s.Active != applied && outcome != StabilityOutcome.Failed)
                {
                    // Something else changed the card meanwhile (temperature guard, a driver reset, another profile).
                    outcome = StabilityOutcome.Interrupted;
                    detail ??= "Your settings changed during the check.";
                }
                else if (outcome == StabilityOutcome.Passed)
                {
                    _journal.MarkConfirmed(s.Dev.Id, s.Active);
                    s.LastGood = s.Active;
                    var latest = TryProfile(prof.Id) ?? prof;
                    _profiles.Update(latest with { StabilityTested = true, TestedAt = _time.GetUtcNow(), TestedDriver = s.Dev.DriverVersion });
                }
                else
                {
                    if (s.Active == applied)
                    {
                        await ApplyLockedAsync(s, SafetyPolicy.Validate(before, s.Dev.Capabilities, _settings.Safety).Clamped, "stability check ended", confirm: true);
                        s.ActiveProfileId = beforeId;
                    }
                    if (outcome == StabilityOutcome.Failed && TryProfile(prof.Id) is { } latest)
                        _profiles.Update(latest with { StabilityTested = false, TestedAt = null });
                }
            }
            catch (Exception e) { outcome = StabilityOutcome.Interrupted; detail = e.Message; await TryApplyFactoryAsync(s, "stability check error"); }
            finally { _gate.Release(); }

            var msg = outcome switch
            {
                StabilityOutcome.Passed => $"{prof.Name} passed on driver {s.Dev.DriverVersion}.",
                StabilityOutcome.Failed => $"{prof.Name} isn't stable on this driver. {detail} Your previous settings are back on. Running Auto-tune again will find new safe settings.",
                StabilityOutcome.Cancelled => "Check stopped. Your previous settings are back on.",
                _ => $"The check was interrupted. {detail}",
            };
            Emit(MessageTypes.StabilityCheckProgress, new StabilityCheckProgressEvent(s.Dev.Id, prof.Id, 1, "Done", new StabilityCheckResult(outcome, msg)));
            Emit(MessageTypes.State, BuildState());
        });
        Track(StabilityTask);
        return IpcMessage.OkFor(req.Id);
    }

    IpcMessage CancelStabilityCheck(IpcMessage req)
    {
        _stabilityCts?.Cancel();
        return IpcMessage.OkFor(req.Id);
    }

    /// <summary>Stops a running stability check and waits until its settings are reverted (it needs the request lock).</summary>
    async Task StopStabilityCheckAsync()
    {
        _stabilityCts?.Cancel();
        if (StabilityTask is { IsCompleted: false } t)
        {
            try { await t.WaitAsync(TimeSpan.FromSeconds(30)); } catch (Exception) { }
        }
    }

    // ---------------- video memory scan ----------------

    CancellationTokenSource? _vramCts;
    Slot? _vramSlot;
    volatile string? _vramStopReason;
    int _vramHot;
    public Task? VramTask { get; private set; }

    /// <summary>Memory chips this hot (°C) stop the scan. GDDR is rated to about 95–105 °C, so this stays below that.</summary>
    public const int VramScanMemTempLimitC = 95;

    /// <summary>Called on every tick: stops a running memory scan if the card gets too hot or its readings disappear.</summary>
    void CheckVramScanHeat(Slot s, Telemetry? t)
    {
        if (!ReferenceEquals(s, _vramSlot) || VramTask is not { IsCompleted: false } || _vramCts is not { } cts) { _vramHot = 0; return; }
        string? why = null;
        if (t is null) { if (++_vramHot >= 3) why = "the card's temperature couldn't be read"; }
        else if (t.TempC >= _settings.TempCeilingC + 5) why = $"the card reached {t.TempC:0} °C";
        else if (t.MemTempC is { } m && m >= VramScanMemTempLimitC) why = $"the memory reached {m:0} °C";
        else if (t.TempC >= _settings.TempCeilingC) { if (++_vramHot >= 3) why = $"the card stayed at {_settings.TempCeilingC} °C or hotter"; }
        else _vramHot = 0;
        if (why is null) return;
        _vramStopReason = $"{Core.Vram.VramAdvice.SafetyStopPrefix}: {why}.";
        _vramHot = 0;
        cts.Cancel();
    }

    IpcMessage StartVramTest(IpcMessage req)
    {
        var r = Need<VramTestRequest>(req);
        var s = SlotFor(r.DeviceId);
        if (_vram is null) throw new NotSupportedException("The video memory test isn't available here.");
        if (Busy) throw new InvalidOperationException("Another test is running.");
        if (r.Passes is < Core.Vram.VramAdvice.MinPasses or > Core.Vram.VramAdvice.MaxPasses)
            throw new ArgumentException($"Choose {Core.Vram.VramAdvice.MinPasses}–{Core.Vram.VramAdvice.MaxPasses} passes.");
        var cts = _vramCts = new CancellationTokenSource();
        _vramSlot = s; _vramStopReason = null; _vramHot = 0;
        var memOffset = s.Active.MemoryOffsetMhz;
        var progress = new VramProgress(p => Emit(MessageTypes.VramTestProgress, new VramTestProgressEvent(s.Dev.Id, p, null, null)));
        VramTask = Task.Run(async () =>
        {
            Core.Vram.VramTestResult res;
            try { res = await _vram.RunAsync(s.Dev, r.Passes, progress, cts.Token); }
            catch (Exception e) when (e is not OperationCanceledException) { res = new(false, 0, 0, 0, false, e.Message); }
            catch (OperationCanceledException) { res = new(false, 0, 0, 0, false, _vramStopReason); }
            if (res.DriverReset) OnDriverReset(s.Dev.Id);   // same recovery as any driver reset: back to factory
            Emit(MessageTypes.VramTestProgress, new VramTestProgressEvent(s.Dev.Id, new Core.Vram.VramTestProgress(1, "Done"), res,
                Core.Vram.VramAdvice.For(res, memOffset)));
        });
        Track(VramTask);
        return IpcMessage.OkFor(req.Id);
    }

    IpcMessage CancelVramTest(IpcMessage req)
    {
        _vramCts?.Cancel();
        return IpcMessage.OkFor(req.Id);
    }

    sealed class VramProgress(Action<Core.Vram.VramTestProgress> a) : IProgress<Core.Vram.VramTestProgress>
    {
        public void Report(Core.Vram.VramTestProgress v) => a(v);
    }
}
