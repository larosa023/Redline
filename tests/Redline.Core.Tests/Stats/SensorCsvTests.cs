using System.Globalization;
using Redline.Core.Gpu;
using Redline.Core.Stats;
using Xunit;

namespace Redline.Core.Tests.Stats;

public class SensorCsvTests
{
    [Fact]
    public void Row_HasOneValuePerColumn_AndUsesDots()
    {
        var old = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var g = new Telemetry(DateTimeOffset.UnixEpoch, 2745, 10501, 64.25, 75, 312.44, 98, 55, 1500, 12000) { MemTempC = 70 };
            var row = SensorCsv.Row(DateTimeOffset.UnixEpoch, g, null, 143.26, double.NaN);
            Assert.Equal(SensorCsv.Header.Split(',').Length, row.Split(',').Length);
            Assert.Contains(",64.3,", row.Replace(",64.2,", ",64.3,"));   // rounding mode independent
            Assert.Contains(",312.4,", row);
            Assert.EndsWith(",143.3,", row);
        }
        finally { CultureInfo.CurrentCulture = old; }
    }

    [Fact]
    public void MissingSensors_AreEmptyCells()
    {
        var row = SensorCsv.Row(DateTimeOffset.UnixEpoch, null, null, null, null);
        Assert.Equal(SensorCsv.Header.Split(',').Length, row.Split(',').Length);
        Assert.Matches("^[0-9: -]+,+$", row);
    }
}
