namespace Redline.Core.Gpu;

/// <summary>Devices that require the user to accept a vendor overclocking waiver (Intel) before tuning.</summary>
public interface IRequiresWaiver
{
    bool WaiverAccepted { get; }
    void AcceptWaiver();
}

/// <summary>Devices whose fans take a fixed percentage; the engine runs the fan curve and sets it each tick.</summary>
public interface IFanPercentControl
{
    Task SetFanPercentAsync(int pct, CancellationToken ct);
    Task SetFanAutoAsync(CancellationToken ct);
}

/// <summary>How the card is connected (read-only). Any figure the driver doesn't report is null.</summary>
public sealed record GpuLink(int? CurrentGen, int? MaxGen, int? CurrentWidth, int? MaxWidth, long? Bar1Mb);

/// <summary>Devices that can report their PCIe link and BAR size (read-only).</summary>
public interface IGpuLinkInfo
{
    GpuLink? ReadLink();
}
