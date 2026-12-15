using System.Globalization;
using Redline.Core.Cpu;
using Redline.Core.Gpu;

namespace Redline.Core.Stats;

/// <summary>One CSV row per sample, in invariant culture (dots for decimals) so any spreadsheet reads it.</summary>
public static class SensorCsv
{
    public const string Header =
        "time,gpu_core_mhz,gpu_mem_mhz,gpu_temp_c,gpu_hotspot_c,gpu_mem_temp_c,gpu_power_w,gpu_load_pct,gpu_fan_pct,gpu_fan_rpm,vram_used_mb,"
        + "cpu_temp_c,cpu_load_pct,cpu_clock_mhz,cpu_power_w,ram_used_gb,fps,fps_1pct_low";

    public static string Row(DateTimeOffset at, Telemetry? g, CpuState? c, double? fps, double? low) =>
        string.Join(',',
            at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            N(g?.CoreClockMhz, 0), N(g?.MemClockMhz, 0), N(g?.TempC, 1), N(g?.HotspotC, 1), N(g?.MemTempC, 1), N(g?.PowerW, 1),
            N(g?.UsagePct, 0), N(g?.FanPct, 0), N(g?.FanRpm, 0), N(g?.VramUsedMb, 0),
            N(c?.PackageTempC, 1), N(c?.UsagePct, 0), N(c?.EffectiveClockMhz, 0), N(c?.PackagePowerW, 1), N(c?.RamUsedGb, 2),
            N(fps, 1), N(low, 1));

    static string N(double? v, int decimals) =>
        v is { } d && double.IsFinite(d) ? Math.Round(d, decimals).ToString(CultureInfo.InvariantCulture) : "";
}
