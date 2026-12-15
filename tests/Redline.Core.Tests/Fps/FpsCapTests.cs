using Redline.Core.Fps;
using Redline.Core.Tests.Fakes;
using Xunit;

namespace Redline.Core.Tests.Fps;

public class FpsCapTests
{
    readonly TempDir Dir = new();
    string Path => System.IO.Path.Combine(Dir.Path, "fps-cap.json");

    [Fact]
    public void Apply_ThenRestore_PutsBackNoLimit()
    {
        var d = new SimFpsCapDriver();
        var m = new FpsCapManager(d, Path);
        Assert.True(m.Apply(141));
        Assert.Equal(new FpsCapReading(true, 141), d.Current);
        Assert.Equal(141, m.Active);
        Assert.True(m.Restore());
        Assert.False(d.Current.UserSet);
        Assert.Null(m.Active);
        Assert.False(File.Exists(Path));
    }

    [Fact]
    public void UsersOwnCap_IsPutBack()
    {
        var d = new SimFpsCapDriver { Current = new(true, 60) };
        var m = new FpsCapManager(d, Path);
        m.Apply(141);
        m.Apply(237);                          // switching profiles keeps the first original
        Assert.True(m.Apply(null));
        Assert.Equal(new FpsCapReading(true, 60), d.Current);
    }

    [Fact]
    public void Original_SurvivesARestart()
    {
        var d = new SimFpsCapDriver { Current = new(true, 90) };
        new FpsCapManager(d, Path).Apply(141);
        var after = new FpsCapManager(d, Path);   // e.g. after a crash
        Assert.Equal(141, after.Active);
        after.Restore();
        Assert.Equal(new FpsCapReading(true, 90), d.Current);
    }

    [Fact]
    public void UserChangedItMeanwhile_IsLeftAlone()
    {
        var d = new SimFpsCapDriver();
        var m = new FpsCapManager(d, Path);
        m.Apply(141);
        d.Current = new(true, 120);            // changed in the driver's control panel
        Assert.True(m.Restore());
        Assert.Equal(new FpsCapReading(true, 120), d.Current);
        Assert.Null(m.Active);
    }

    [Fact]
    public void FailedWrite_PutsOriginalBack()
    {
        var d = new SimFpsCapDriver { FailSet = true };
        var m = new FpsCapManager(d, Path);
        Assert.False(m.Apply(141));
        Assert.False(d.Current.UserSet);
        Assert.Null(m.Active);
    }

    [Fact]
    public void Unreadable_ChangesNothing()
    {
        var d = new SimFpsCapDriver { FailRead = true };
        var m = new FpsCapManager(d, Path);
        Assert.False(m.Apply(141));
        Assert.Equal(0, d.Writes);
    }

    [Fact]
    public void NothingChanged_RestoreDoesNothing()
    {
        var d = new SimFpsCapDriver { Current = new(true, 75) };
        Assert.True(new FpsCapManager(d, Path).Restore());
        Assert.Equal(0, d.Writes);
    }

    [Theory]
    [InlineData(19)]
    [InlineData(1001)]
    [InlineData(0)]
    public void OutOfRange_Throws(int fps) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new FpsCapManager(new SimFpsCapDriver(), Path).Apply(fps));
}
