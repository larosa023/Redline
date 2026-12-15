using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Redline.Core.Fps;
using Redline.Hardware.Nvidia;

namespace Redline.Helper;

/// <summary>
/// Runs each driver-settings call in a short-lived copy of the helper (<c>--nvdrs-frl</c>), so a fault inside the
/// driver's settings library can never take the helper (and its safety watchdogs) down. Anything odd = "couldn't".
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ChildFpsCapDriver(string exePath) : IFpsCapDriver
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public FpsCapReading? Read() => Run("get");
    public bool Set(int fps) => FpsCapManager.IsValid(fps) && Run($"set {fps}") is { UserSet: true } r && r.Value == fps;
    public bool Clear() => Run("clear") is { UserSet: false };

    FpsCapReading? Run(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exePath, "--nvdrs-frl " + args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            if (p is null) return null;
            var stdout = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(Timeout)) { try { p.Kill(true); } catch (Exception) { } return null; }
            return p.ExitCode == 0 ? Parse(stdout.Result) : null;
        }
        catch (Exception) { return null; }
    }

    internal static FpsCapReading? Parse(string json)
    {
        try { return JsonSerializer.Deserialize<FpsCapReading>(json.Trim(), Core.Storage.Json.Options); }
        catch (JsonException) { return null; }
    }

    /// <summary>The child side. Prints the reading after the operation as JSON; exit code 0 = OK.</summary>
    public static int ChildMain(string[] args)
    {
        var drs = NvDrs.TryLoad();
        if (drs is null) return 2;
        var ok = args.Length switch
        {
            >= 2 when args[1] == "get" => true,
            >= 2 when args[1] == "clear" => drs.Clear(),
            >= 3 when args[1] == "set" && int.TryParse(args[2], out var fps) => drs.Set(fps),
            _ => false,
        };
        if (!ok) return 3;
        var r = drs.Read();
        if (r is null) return 4;
        Console.Out.Write(JsonSerializer.Serialize(r, Core.Storage.Json.Options));
        return 0;
    }
}
