using Redline.Core.Gpu;

namespace Redline.Core.Vram;

public sealed record VramTestProgress(double Fraction, string Label);

/// <summary>Errors = memory cells that read back differently from what was written.</summary>
public sealed record VramTestResult(bool Completed, long Errors, long TestedMb, int Passes, bool DriverReset, string? Problem)
{
    public bool Clean => Completed && Errors == 0 && !DriverReset && Problem is null;
}

/// <summary>Writes patterns into most of the card's free video memory and reads them back. Changes no settings.</summary>
public interface IVramTester
{
    Task<VramTestResult> RunAsync(IGpuDevice d, int passes, IProgress<VramTestProgress>? progress, CancellationToken ct);
}

public static class VramAdvice
{
    public const int MinPasses = 1, MaxPasses = 20;

    /// <summary>Starts the Problem text when Redline stopped a scan because the card got too hot.</summary>
    public const string SafetyStopPrefix = "Stopped to keep your card safe";

    public static string For(VramTestResult r, int? memoryOffsetMhz)
    {
        var oc = memoryOffsetMhz is > 0;
        if (r.Problem is { } stop && stop.StartsWith(SafetyStopPrefix, StringComparison.Ordinal)) return stop;
        if (r.Problem is { } p && !r.DriverReset) return $"The test couldn't run: {p}";
        if (!r.Completed && !r.DriverReset) return "Test stopped before it finished.";
        if (r.DriverReset)
            return oc ? $"The graphics driver reset during the test. Your memory overclock (+{memoryOffsetMhz} MHz) is likely too high; lower it and test again."
                      : "The graphics driver reset during the test at factory memory speed. If it happens again, check for driver updates or contact your card's maker.";
        if (r.Errors > 0)
            return oc ? $"Found {r.Errors:N0} memory errors with your memory overclock (+{memoryOffsetMhz} MHz). Lower it (Auto-tune can find a safe value) and test again."
                      : $"Found {r.Errors:N0} memory errors at factory memory speed. That can point to a hardware fault; contact your card's maker if it happens again.";
        return $"No errors in {r.TestedMb:N0} MB of video memory over {r.Passes} pass{(r.Passes == 1 ? "" : "es")}.";
    }
}
