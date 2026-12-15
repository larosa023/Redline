using Redline.Core.Gpu;

namespace Redline.Engine;

public sealed partial class Engine
{
    readonly Core.Fps.FpsCapManager? _fpsCap;
    int? _fpsCapActive;

    /// <summary>Only through NVIDIA's own driver settings for now; AMD and Intel show it as unavailable.</summary>
    bool FpsCapAvailable => _fpsCap is not null && Primary?.Dev.Vendor is Vendor.Nvidia or Vendor.Simulated;

    /// <summary>Caller holds _gate. Null = put back what was there before Redline.</summary>
    async Task ApplyFpsCapAsync(int? fps, string profileName)
    {
        if (_fpsCap is null) return;
        if (fps is null) { await RestoreFpsCapAsync(); return; }
        if (!FpsCapAvailable) return;
        if (_fpsCapActive == fps) return;
        var ok = await Task.Run(() => { try { return _fpsCap.Apply(fps); } catch (Exception) { return false; } });
        _fpsCapActive = ok ? fps : null;
        Core.Diagnostics.HelperLog.Write($"frame rate cap {fps} for {profileName}: {(ok ? "on" : "failed")}");
        if (!ok) Toast("Couldn't set the frame rate cap", $"{profileName} is on, but the graphics driver didn't accept the {fps} FPS cap, so nothing was changed there.", "warning");
    }

    async Task RestoreFpsCapAsync()
    {
        if (_fpsCap is null) return;
        var ok = await Task.Run(() => { try { return _fpsCap.Restore(); } catch (Exception) { return false; } });
        if (ok) _fpsCapActive = null;
        else Core.Diagnostics.HelperLog.Write("frame rate cap: couldn't put the original back yet; will retry");
    }
}
