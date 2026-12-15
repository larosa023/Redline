using System.Text.Json;
using Redline.Core.Storage;

namespace Redline.Core.Fps;

/// <summary>The driver's global frame rate limit. UserSet = false means the driver default (no limit).</summary>
public sealed record FpsCapReading(bool UserSet, int Value);

/// <summary>Reads and writes the graphics driver's own frame rate limiter (the same one its control panel uses).</summary>
public interface IFpsCapDriver
{
    /// <returns>Null when the setting couldn't be read.</returns>
    FpsCapReading? Read();
    bool Set(int fps);
    /// <summary>Removes the user value so the driver default (no limit) applies.</summary>
    bool Clear();
}

/// <summary>
/// Puts a frame rate cap on through the driver and remembers what was there before, on disk, so it can always be put
/// back: when a profile without a cap is applied, on Factory, when Redline quits without keeping its tune, after a
/// crash, and on uninstall. If the user changes the cap themselves meanwhile, Redline leaves their value alone.
/// </summary>
public sealed class FpsCapManager(IFpsCapDriver driver, string statePath)
{
    public const int MinFps = 20, MaxFps = 1000;

    sealed record State(bool OriginalUserSet, int OriginalValue, int Applied);

    readonly object _gate = new();

    /// <summary>The cap Redline has in place, or null when it hasn't changed anything.</summary>
    public int? Active { get { lock (_gate) return Load()?.Applied; } }

    public static bool IsValid(int? fps) => fps is null or (>= MinFps and <= MaxFps);

    /// <summary>Null = put back what was there before Redline (if Redline changed it).</summary>
    public bool Apply(int? fps)
    {
        if (!IsValid(fps)) throw new ArgumentOutOfRangeException(nameof(fps), $"Frame rate cap must be {MinFps}–{MaxFps} FPS.");
        lock (_gate)
        {
            if (fps is not { } cap) return RestoreLocked();
            var st = Load();
            if (st is null)
            {
                if (driver.Read() is not { } orig) return false;
                st = new State(orig.UserSet, orig.Value, cap);
                Save(st);                     // remember the original before touching anything
            }
            else Save(st = st with { Applied = cap });
            if (driver.Set(cap) && driver.Read() is { UserSet: true } now && now.Value == cap) return true;
            RestoreLocked();
            return false;
        }
    }

    public bool Restore() { lock (_gate) return RestoreLocked(); }

    bool RestoreLocked()
    {
        var st = Load();
        if (st is null) return true;
        var now = driver.Read();
        if (now is null) return false;                                     // try again later; state stays on disk
        if (now.UserSet && now.Value != st.Applied && !(st.OriginalUserSet && now.Value == st.OriginalValue))
        {
            Delete();                                                      // the user picked their own cap meanwhile: keep it
            return true;
        }
        var ok = st.OriginalUserSet ? driver.Set(st.OriginalValue) : driver.Clear();
        if (ok) Delete();
        return ok;
    }

    State? Load()
    {
        try { return File.Exists(statePath) ? JsonSerializer.Deserialize<State>(File.ReadAllText(statePath), Json.Options) : null; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    void Save(State s) => Json.WriteAtomic(statePath, JsonSerializer.Serialize(s, Json.Options));

    void Delete()
    {
        try { File.Delete(statePath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>In-memory driver for the demo and tests.</summary>
public sealed class SimFpsCapDriver : IFpsCapDriver
{
    public FpsCapReading Current { get; set; } = new(false, 0);
    public bool FailSet { get; set; }
    public bool FailRead { get; set; }
    public int Writes { get; private set; }
    public FpsCapReading? Read() => FailRead ? null : Current;
    public bool Set(int fps) { Writes++; if (FailSet) return false; Current = new(true, fps); return true; }
    public bool Clear() { Writes++; Current = new(false, 0); return true; }
}
