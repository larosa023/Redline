using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Redline.Core.Gpu;
using Redline.Core.Vram;
using SharpGen.Runtime;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Redline.Stress;

/// <summary>
/// Video memory scan through Direct3D 11: allocates up to 70% of the video memory Windows says is free (in 128 MB
/// chunks, stopping at the first allocation the driver refuses), writes four patterns and reads them back.
/// It runs at whatever settings are on the card and changes none of them.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class D3D11VramTester(bool forceWarp = false, long? maxMb = null) : IVramTester
{
    const uint GroupSize = 256, GroupsX = 4096, ChunkElements = 32u * 1024 * 1024;   // 128 MB of uints
    const double FreeFraction = 0.7;
    const int Patterns = 4;

    [StructLayout(LayoutKind.Sequential)]
    struct Params { public uint Seed, Mode, N, RowWidth; }

    public Task<VramTestResult> RunAsync(IGpuDevice d, int passes, IProgress<VramTestProgress>? progress, CancellationToken ct) =>
        Task.Factory.StartNew(() => Run(d, Math.Clamp(passes, VramAdvice.MinPasses, VramAdvice.MaxPasses), progress, ct),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    VramTestResult Run(IGpuDevice d, int passes, IProgress<VramTestProgress>? progress, CancellationToken ct)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        using var adapter = forceWarp || d.Vendor == Vendor.Simulated ? null : PickAdapter(factory, d.Name);
        if (adapter is null && !forceWarp && d.Vendor != Vendor.Simulated)
            return new VramTestResult(false, 0, 0, 0, false, "Windows didn't list this graphics card for Direct3D.");
        var levels = new[] { FeatureLevel.Level_11_0 };
        var hr = adapter is null
            ? D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.None, levels, out var device)
            : D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.None, levels, out device);
        if (hr.Failure || device is null) return new VramTestResult(false, 0, 0, 0, false, "Direct3D couldn't start on this card.");
        using var _ = device;
        var ctx = device.ImmediateContext;

        var targetMb = TargetMb(adapter);
        if (maxMb is { } cap) targetMb = Math.Min(targetMb, cap);
        var chunkMb = ChunkElements * 4L / (1024 * 1024);
        var chunks = new List<(ID3D11Buffer Buf, ID3D11UnorderedAccessView Uav, uint N)>();
        long errors = 0, testedMb = 0;
        var done = 0;
        try
        {
            var source = LoadShader();
            using var csFill = device.CreateComputeShader(Compiler.Compile(source, "VramFill", "stress.hlsl", "cs_5_0").Span);
            using var csCheck = device.CreateComputeShader(Compiler.Compile(source, "VramCheck", "stress.hlsl", "cs_5_0").Span);
            using var csReset = device.CreateComputeShader(Compiler.Compile(source, "Reset", "stress.hlsl", "cs_5_0").Span);
            using var result = device.CreateBuffer(new BufferDescription(8, BindFlags.UnorderedAccess, ResourceUsage.Default,
                CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 4));
            using var resUav = device.CreateUnorderedAccessView(result, new UnorderedAccessViewDescription(result, Format.Unknown, 0u, 2u));
            using var staging = device.CreateBuffer(new BufferDescription(8, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
            using var cb = device.CreateBuffer(new BufferDescription(16, BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));

            progress?.Report(new VramTestProgress(0, "Reserving video memory"));
            for (long mb = 0; mb + chunkMb <= Math.Max(chunkMb, targetMb) && !ct.IsCancellationRequested; mb += chunkMb)
            {
                var n = (uint)Math.Min(ChunkElements, Math.Max(1, (targetMb - mb) * 1024 * 1024 / 4));
                try
                {
                    var buf = device.CreateBuffer(new BufferDescription(n * 4, BindFlags.UnorderedAccess, ResourceUsage.Default,
                        CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 4));
                    chunks.Add((buf, device.CreateUnorderedAccessView(buf, new UnorderedAccessViewDescription(buf, Format.Unknown, 0u, n)), n));
                    testedMb += n * 4L / (1024 * 1024);
                }
                catch (SharpGenException e) when (!IsDeviceLost(e.ResultCode)) { break; }   // out of memory: test what we have
            }
            if (chunks.Count == 0) return new VramTestResult(false, 0, 0, 0, false, "Not enough free video memory to test. Close games and try again.");

            ctx.CSSetUnorderedAccessView(1, resUav);
            ctx.CSSetConstantBuffer(0, cb);
            var rowWidth = GroupsX * GroupSize;
            var steps = passes * Patterns;
            for (var pass = 0; pass < passes && !ct.IsCancellationRequested; pass++)
            {
                for (uint mode = 0; mode < Patterns && !ct.IsCancellationRequested; mode++)
                {
                    var seed = (uint)(pass * 7919 + 1);
                    progress?.Report(new VramTestProgress((double)(pass * Patterns + mode) / steps, $"Pass {pass + 1} of {passes}, pattern {mode + 1} of {Patterns}"));
                    foreach (var c in chunks)
                    {
                        if (ct.IsCancellationRequested) break;
                        SetParams(ctx, cb, new Params { Seed = seed, Mode = mode, N = c.N, RowWidth = rowWidth });
                        ctx.CSSetUnorderedAccessView(0, c.Uav);
                        ctx.CSSetShader(csFill); ctx.Dispatch(GroupsXFor(c.N, rowWidth), GroupsYFor(c.N, rowWidth), 1);
                    }
                    ctx.CSSetShader(csReset); ctx.Dispatch(1, 1, 1);
                    foreach (var c in chunks)
                    {
                        if (ct.IsCancellationRequested) break;
                        SetParams(ctx, cb, new Params { Seed = seed, Mode = mode, N = c.N, RowWidth = rowWidth });
                        ctx.CSSetUnorderedAccessView(0, c.Uav);
                        ctx.CSSetShader(csCheck); ctx.Dispatch(GroupsXFor(c.N, rowWidth), GroupsYFor(c.N, rowWidth), 1);
                    }
                    ctx.CopyResource(staging, result);
                    var r = ctx.Map(staging, 0, MapMode.Read);
                    errors += (uint)Marshal.ReadInt32(r.DataPointer, 4);
                    ctx.Unmap(staging, 0);
                }
                if (!ct.IsCancellationRequested) done++;
            }
        }
        catch (SharpGenException e) when (IsDeviceLost(e.ResultCode) || device.DeviceRemovedReason.Failure)
        {
            return new VramTestResult(false, errors, testedMb, done, true, null);
        }
        finally
        {
            ctx.ClearState();
            foreach (var c in chunks) { c.Uav.Dispose(); c.Buf.Dispose(); }
        }
        progress?.Report(new VramTestProgress(1, "Done"));
        return new VramTestResult(!ct.IsCancellationRequested, errors, testedMb, done, false, null);
    }

    static uint GroupsXFor(uint n, uint rowWidth) => n < rowWidth ? (n + GroupSize - 1) / GroupSize : GroupsX;
    static uint GroupsYFor(uint n, uint rowWidth) => (n + rowWidth - 1) / rowWidth;

    static long TargetMb(IDXGIAdapter1? a)
    {
        if (a is null) return 256;   // software renderer: keep it small
        try
        {
            using var a3 = a.QueryInterface<IDXGIAdapter3>();
            var info = a3.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
            var free = (long)info.Budget - (long)info.CurrentUsage;
            if (free > 0) return (long)(free * FreeFraction / (1024 * 1024));
        }
        catch (SharpGenException) { }
        return (long)((ulong)a.Description1.DedicatedVideoMemory / 2 / (1024 * 1024));   // fallback: half the card
    }

    static void SetParams(ID3D11DeviceContext ctx, ID3D11Buffer cb, Params p)
    {
        var m = ctx.Map(cb, 0, MapMode.WriteDiscard);
        Marshal.StructureToPtr(p, m.DataPointer, false);
        ctx.Unmap(cb, 0);
    }

    static bool IsDeviceLost(Result r) =>
        r.Code == unchecked((int)0x887A0005) || r.Code == unchecked((int)0x887A0007) || r.Code == unchecked((int)0x887A0006);

    static IDXGIAdapter1? PickAdapter(IDXGIFactory1 f, string name)
    {
        var all = new List<IDXGIAdapter1>();
        for (uint i = 0; f.EnumAdapters1(i, out var a).Success; i++) all.Add(a);
        var best = all.FirstOrDefault(a => name.Contains(a.Description1.Description.Trim(), StringComparison.OrdinalIgnoreCase)
                                           || a.Description1.Description.Contains(name, StringComparison.OrdinalIgnoreCase))
                   ?? all.Where(a => (a.Description1.Flags & AdapterFlags.Software) == 0).OrderByDescending(a => a.Description1.DedicatedVideoMemory).FirstOrDefault();
        foreach (var a in all) if (a != best) a.Dispose();
        return best;
    }

    static string LoadShader()
    {
        using var s = typeof(D3D11VramTester).Assembly.GetManifestResourceStream("Redline.Stress.stress.hlsl")!;
        return new StreamReader(s).ReadToEnd();
    }
}
