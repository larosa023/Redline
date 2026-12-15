using Redline.Core.Checkup;
using Redline.Core.Drivers;
using Redline.Core.Gpu;
using Xunit;

namespace Redline.Core.Tests.Checkup;

public class CheckupTests
{
    static CheckupFacts Facts(GpuLink? link = null, bool busy = true, SystemFacts? sys = null, int? hz = 165, int? max = 165, bool? gm = true) =>
        new("NVIDIA GeForce RTX 4090", Vendor.Nvidia, link, busy, sys, hz, max, gm, new DriverVerdict(DriverStatus.Ok, null));

    static CheckItem Item(CheckupFacts f, string id) => Redline.Core.Checkup.Checkup.Evaluate(f).Single(i => i.Id == id);

    [Fact]
    public void Display_RunningBelowMax_IsAProblem()
    {
        var i = Item(Facts(hz: 60, max: 165), "display");
        Assert.Equal(CheckStatus.Problem, i.Status);
        Assert.Contains("165", i.HowTo);
        Assert.Equal(CheckStatus.Good, Item(Facts(hz: 164, max: 165), "display").Status);   // 164.9 Hz rounding
        Assert.Equal(CheckStatus.Unknown, Item(Facts(hz: null), "display").Status);
    }

    [Fact]
    public void Pcie_WidthOnlyJudgedUnderLoad()
    {
        var x8 = new GpuLink(4, 4, 8, 16, 32768);
        Assert.Equal(CheckStatus.Problem, Item(Facts(x8), "pcie").Status);
        Assert.Equal(CheckStatus.Unknown, Item(Facts(x8, busy: false), "pcie").Status);
        Assert.Equal(CheckStatus.Tip, Item(Facts(new GpuLink(3, 4, 16, 16, 32768)), "pcie").Status);
        Assert.Equal(CheckStatus.Good, Item(Facts(new GpuLink(4, 4, 16, 16, 32768)), "pcie").Status);
        Assert.Equal(CheckStatus.Unknown, Item(Facts(null), "pcie").Status);
    }

    [Fact]
    public void ResizableBar_FromBar1Size()
    {
        Assert.Equal(CheckStatus.Good, Item(Facts(new GpuLink(4, 4, 16, 16, 32768)), "rebar").Status);
        Assert.Equal(CheckStatus.Tip, Item(Facts(new GpuLink(4, 4, 16, 16, 256)), "rebar").Status);
        Assert.Equal(CheckStatus.Unknown, Item(Facts(new GpuLink(4, 4, 16, 16, null)), "rebar").Status);
    }

    [Theory]
    [InlineData("F5-6000J3038F16G", 6000)]
    [InlineData("CMK32GX5M2B5600C36", 5600)]
    [InlineData("KF560C36BBE-16", 6000)]
    [InlineData("KF432C16BB/16", 3200)]
    [InlineData("KF548C38-16", 4800)]
    [InlineData("F4-3600C16-16GTZNC", 3600)]
    [InlineData("M425R2GA3BB0-CQKOL", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void RatedSpeed_FromPartNumber(string? part, int? mts) => Assert.Equal(mts, Redline.Core.Checkup.Checkup.RatedMts(part));

    [Fact]
    public void Ram_BelowRated_SuggestsExpo()
    {
        var sys = new SystemFacts([new RamModule(4800, 4800, "F5-6000J3038F16G", 34), new RamModule(4800, 4800, "F5-6000J3038F16G", 34)], true);
        var i = Item(Facts(sys: sys), "ram");
        Assert.Equal(CheckStatus.Tip, i.Status);
        Assert.Contains("6000", i.Summary);
        Assert.Contains("EXPO", i.HowTo);
        var fast = sys with { Ram = [new RamModule(6000, 4800, "F5-6000J3038F16G", 34)] };
        Assert.Equal(CheckStatus.Good, Item(Facts(sys: fast), "ram").Status);
        var unknownPart = sys with { Ram = [new RamModule(4800, 4800, "ABC", 34)] };
        Assert.Equal(CheckStatus.Tip, Item(Facts(sys: unknownPart), "ram").Status);
        Assert.Equal(CheckStatus.Unknown, Item(Facts(sys: null), "ram").Status);
    }

    [Fact]
    public void Hags_MattersForFrameGenCards()
    {
        var off = new SystemFacts([], false);
        Assert.Equal(CheckStatus.Tip, Item(Facts(sys: off), "hags").Status);
        var older = Facts(sys: off) with { GpuName = "NVIDIA GeForce RTX 3080" };
        Assert.Equal(CheckStatus.Good, Item(older, "hags").Status);
    }

    [Fact]
    public void GameMode_And_Driver()
    {
        Assert.Equal(CheckStatus.Tip, Item(Facts(gm: false), "gamemode").Status);
        var old = Facts() with { Driver = new DriverVerdict(DriverStatus.TooOld, "Too old.") };
        Assert.Equal(CheckStatus.Problem, Item(old, "driver").Status);
    }
}
