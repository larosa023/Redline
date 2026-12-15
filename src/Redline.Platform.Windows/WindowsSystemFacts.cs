using System.Management;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Redline.Core.Checkup;
using Redline.Engine;

namespace Redline.Platform.Windows;

/// <summary>Reads memory speed (WMI) and the GPU scheduling setting (registry) for the Checkup page. Read-only.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsSystemFacts : ISystemFacts
{
    public SystemFacts Read() => new(ReadRam(), ReadHags());

    static IReadOnlyList<RamModule> ReadRam()
    {
        try
        {
            using var q = new ManagementObjectSearcher("SELECT ConfiguredClockSpeed, Speed, PartNumber, SMBIOSMemoryType FROM Win32_PhysicalMemory");
            return q.Get().Cast<ManagementObject>().Select(o => new RamModule(
                ToInt(o["ConfiguredClockSpeed"]), ToInt(o["Speed"]), (o["PartNumber"] as string)?.Trim(), ToInt(o["SMBIOSMemoryType"]))).ToList();
        }
        catch (Exception e) when (e is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            return [];
        }
    }

    static int? ToInt(object? v) => v is null ? null : Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture) is var i && i > 0 ? i : null;

    /// <summary>HwSchMode: 2 = on, 1 = off; missing = Windows default (off on older builds).</summary>
    static bool? ReadHags()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers");
            return k?.GetValue("HwSchMode") is int v ? v == 2 : null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }
}
