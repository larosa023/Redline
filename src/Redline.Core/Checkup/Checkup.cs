using System.Text.RegularExpressions;
using Redline.Core.Drivers;
using Redline.Core.Gpu;

namespace Redline.Core.Checkup;

public sealed record RamModule(int? ConfiguredMts, int? SpeedMts, string? PartNumber, int? SmbiosMemoryType);

/// <summary>Facts the helper reads from Windows (read-only).</summary>
public sealed record SystemFacts(IReadOnlyList<RamModule> Ram, bool? HardwareSchedulingOn);

public sealed record CheckupFacts(string GpuName, Vendor Vendor, GpuLink? Link, bool GpuBusy, SystemFacts? System,
    int? DisplayHz, int? DisplayMaxHz, bool? GameModeOn, DriverVerdict? Driver);

public enum CheckStatus { Good, Tip, Problem, Unknown }

/// <summary>One finding. Redline never changes these itself; <see cref="HowTo"/> says what the user can do.</summary>
public sealed record CheckItem(string Id, string Title, CheckStatus Status, string Summary, string? HowTo);

/// <summary>A read-only look at settings outside Redline that hold a fast PC back.</summary>
public static partial class Checkup
{
    public static IReadOnlyList<CheckItem> Evaluate(CheckupFacts f) =>
        [Display(f), PcieLink(f), ResizableBar(f), Ram(f), Hags(f), GameMode(f), Driver(f)];

    static CheckItem Display(CheckupFacts f)
    {
        const string id = "display", title = "Monitor refresh rate";
        if (f.DisplayHz is not { } hz || f.DisplayMaxHz is not { } max) return new(id, title, CheckStatus.Unknown, "Couldn't read your main monitor's refresh rate.", null);
        if (hz + 1 < max)
            return new(id, title, CheckStatus.Problem, $"Your main monitor is running at {hz} Hz, but it supports {max} Hz.",
                $"Open Windows Settings, then System > Display > Advanced display, and pick {max} Hz under \"Choose a refresh rate\".");
        return new(id, title, CheckStatus.Good, $"Running at its highest refresh rate, {hz} Hz.", null);
    }

    static CheckItem PcieLink(CheckupFacts f)
    {
        const string id = "pcie", title = "Graphics card connection";
        if (f.Link is not { } l || l.CurrentWidth is null || l.MaxWidth is null)
            return new(id, title, CheckStatus.Unknown, "Your graphics driver doesn't report how the card is connected.", null);
        if (!f.GpuBusy)
            return new(id, title, CheckStatus.Unknown, $"Cards slow their connection when idle. Run this again while a game is running for a real reading (now x{l.CurrentWidth}, up to x{l.MaxWidth}).", null);
        if (l.CurrentWidth < l.MaxWidth)
            return new(id, title, CheckStatus.Problem, $"Your card is connected at x{l.CurrentWidth} instead of x{l.MaxWidth}, so it has less bandwidth than it could.",
                "Make sure the card is in the top full-length slot and pushed fully in. Some motherboards share lanes with M.2 slots; your motherboard manual shows which.");
        if (l.CurrentGen is { } g && l.MaxGen is { } mg && g < mg)
            return new(id, title, CheckStatus.Tip, $"Your card is running PCIe Gen {g} even though it and the slot support Gen {mg}.",
                "In your BIOS, set the PCIe slot speed to Auto. A riser cable can also hold the speed back.");
        return new(id, title, CheckStatus.Good, $"Full speed: x{l.CurrentWidth}{(l.CurrentGen is { } cg ? $", PCIe Gen {cg}" : "")}.", null);
    }

    static CheckItem ResizableBar(CheckupFacts f)
    {
        const string id = "rebar", title = "Resizable BAR";
        if (f.Link?.Bar1Mb is not { } bar) return new(id, title, CheckStatus.Unknown, "Your graphics driver doesn't report this.", null);
        if (bar >= 1024) return new(id, title, CheckStatus.Good, "On. Your processor can reach all of the card's memory at once.", null);
        return new(id, title, CheckStatus.Tip, "Off. Some games run faster with it on.",
            "In your BIOS, turn on \"Above 4G Decoding\" and \"Re-Size BAR Support\" (Redline's BIOS guide shows where). They need Windows installed in UEFI mode, which is usual on Windows 11.");
    }

    static CheckItem Ram(CheckupFacts f)
    {
        const string id = "ram", title = "Memory speed";
        var mods = f.System?.Ram.Where(m => m.ConfiguredMts is > 0).ToList();
        if (mods is not { Count: > 0 }) return new(id, title, CheckStatus.Unknown, "Couldn't read your memory speed.", null);
        var running = mods.Min(m => m.ConfiguredMts!.Value);
        var rated = mods.Select(m => RatedMts(m.PartNumber)).Where(r => r is not null).Select(r => r!.Value).DefaultIfEmpty(0).Min();
        var ddr5 = mods.Any(m => m.SmbiosMemoryType == 34) || running > 4000;
        var jedec = ddr5 ? 4800 : 2666;
        var profile = ddr5 ? "EXPO or XMP" : "XMP or DOCP";
        if (rated > 0 && running + 100 < rated)
            return new(id, title, CheckStatus.Tip, $"Your memory runs at {running} MT/s, but it's rated for {rated} MT/s.",
                $"Turn on the {profile} memory profile in your BIOS. If the PC then won't start, it resets to safe settings after a few tries; you can also clear the BIOS settings.");
        if (rated == 0 && running <= jedec)
            return new(id, title, CheckStatus.Tip, $"Your memory runs at {running} MT/s, the standard default. Most gaming memory is rated faster.",
                $"Check your memory's rated speed on its label or box. If it's higher, turn on the {profile} profile in your BIOS.");
        return new(id, title, CheckStatus.Good, $"Running at {running} MT/s{(rated > 0 ? ", its rated speed" : "")}.", null);
    }

    /// <summary>Rated speed from common part numbers, e.g. F5-6000J3038F16G, CMK32GX5M2B5600C36, KF560C36BBE-16 (Kingston: 5 = DDR5, 60 = 6000).</summary>
    public static int? RatedMts(string? part)
    {
        if (string.IsNullOrWhiteSpace(part)) return null;
        var p = part.Trim().ToUpperInvariant();
        var kingston = KingstonFury().Match(p);
        if (kingston.Success) return int.Parse(kingston.Groups[2].Value) * 100;   // KF5 60 C.. = DDR5-6000
        foreach (Match m in FourDigits().Matches(p))
        {
            var v = int.Parse(m.Value);
            if (v is >= 2133 and <= 9600 && v % 100 is 0 or 33 or 66) return v;
        }
        return null;
    }

    [GeneratedRegex(@"^KF([45])(\d{2})C\d{2}")] private static partial Regex KingstonFury();
    [GeneratedRegex(@"(?<!\d)\d{4}(?!\d)")] private static partial Regex FourDigits();

    static CheckItem Hags(CheckupFacts f)
    {
        const string id = "hags", title = "Hardware-accelerated GPU scheduling";
        if (f.System?.HardwareSchedulingOn is not { } on) return new(id, title, CheckStatus.Unknown, "Couldn't read this setting.", null);
        if (on) return new(id, title, CheckStatus.Good, "On.", null);
        var frameGen = f.Vendor == Vendor.Nvidia && FrameGenCard().IsMatch(f.GpuName);
        return new(id, title, frameGen ? CheckStatus.Tip : CheckStatus.Good,
            frameGen ? "Off. DLSS Frame Generation on your card needs it on." : "Off. That's fine for most games.",
            frameGen ? "Open Windows Settings, then System > Display > Graphics > Change default graphics settings, turn it on and restart." : null);
    }

    [GeneratedRegex(@"RTX\s*[45]0\d0", RegexOptions.IgnoreCase)] private static partial Regex FrameGenCard();

    static CheckItem GameMode(CheckupFacts f)
    {
        const string id = "gamemode", title = "Windows Game Mode";
        return f.GameModeOn switch
        {
            null => new(id, title, CheckStatus.Unknown, "Couldn't read this setting.", null),
            true => new(id, title, CheckStatus.Good, "On. Windows puts the game first.", null),
            false => new(id, title, CheckStatus.Tip, "Off. Game Mode stops Windows Update and background work from interrupting games.",
                "Open Windows Settings, then Gaming > Game Mode, and turn it on."),
        };
    }

    static CheckItem Driver(CheckupFacts f)
    {
        const string id = "driver", title = "Graphics driver";
        return f.Driver?.Status switch
        {
            DriverStatus.Ok => new(id, title, CheckStatus.Good, "Supported for tuning.", null),
            DriverStatus.TooOld or DriverStatus.KnownBad => new(id, title, CheckStatus.Problem, f.Driver.Message ?? "Your driver should be updated.",
                f.Vendor switch
                {
                    Vendor.Nvidia => "Update it from the NVIDIA app or nvidia.com.",
                    Vendor.Amd => "Update it from AMD Software: Adrenalin Edition or amd.com.",
                    Vendor.Intel => "Update it from Intel Graphics Software or intel.com.",
                    _ => null,
                }),
            _ => new(id, title, CheckStatus.Unknown, "Couldn't check your driver version.", null),
        };
    }
}
