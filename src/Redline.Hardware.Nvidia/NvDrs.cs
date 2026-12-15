using System.Runtime.InteropServices;
using Redline.Core.Fps;

namespace Redline.Hardware.Nvidia;

/// <summary>
/// NVIDIA's documented driver settings interface (NVAPI DRS, public SDK) for the global "Max Frame Rate" setting —
/// the same value the NVIDIA Control Panel / NVIDIA App writes. Nothing is injected into games and no clocks or
/// voltages are touched. Every call opens and closes its own session, and every write is read back to confirm it.
/// The helper runs this in a short-lived child process so a driver fault can't take the helper down.
/// </summary>
public sealed unsafe class NvDrs : IFpsCapDriver
{
    const uint FrlFpsId = 0x10835002;            // FRL_FPS_ID (NvApiDriverSettings.h): 0 = off, max 0x3ff
    const int NvapiOk = 0, SettingNotFound = -160;
    const int SettingSize = 0x3020;               // sizeof(NVDRS_SETTING_V1), pack 4
    const uint SettingVersion = SettingSize | (1u << 16);
    const int OffId = 4100, OffType = 4104, OffCurrent = 8220;
    const int OffIsCurrentPredefined = 4112;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate nint QueryInterfaceFn(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NoArgFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int SessionOutFn(out nint session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int SessionFn(nint session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int BaseProfileFn(nint session, out nint profile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GetSettingFn(nint session, nint profile, uint id, byte* setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int SetSettingFn(nint session, nint profile, byte* setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int DeleteSettingFn(nint session, nint profile, uint id);

    NoArgFn? _init;
    SessionOutFn? _create;
    SessionFn? _destroy, _load, _save;
    BaseProfileFn? _base;
    GetSettingFn? _get;
    SetSettingFn? _set;
    DeleteSettingFn? _delete;
    bool _ready;

    NvDrs() { }

    /// <summary>Null when NVAPI isn't present (no NVIDIA driver) or doesn't offer these entry points.</summary>
    public static NvDrs? TryLoad()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            if (!NativeLibrary.TryLoad(Environment.Is64BitProcess ? "nvapi64.dll" : "nvapi.dll", out var lib)) return null;
            if (!NativeLibrary.TryGetExport(lib, "nvapi_QueryInterface", out var qiPtr)) return null;
            var qi = Marshal.GetDelegateForFunctionPointer<QueryInterfaceFn>(qiPtr);
            T? F<T>(uint id) where T : Delegate { var p = qi(id); return p == 0 ? null : Marshal.GetDelegateForFunctionPointer<T>(p); }
            var d = new NvDrs
            {
                _init = F<NoArgFn>(0x0150e828),
                _create = F<SessionOutFn>(0x0694d52e), _destroy = F<SessionFn>(0xdad9cff8),
                _load = F<SessionFn>(0x375dbd6b), _save = F<SessionFn>(0xfcbc7e14),
                _base = F<BaseProfileFn>(0xda8466a0), _get = F<GetSettingFn>(0x73bf8338),
                _set = F<SetSettingFn>(0x577dd202), _delete = F<DeleteSettingFn>(0xe4a26362),
            };
            if (d._init is null || d._create is null || d._destroy is null || d._load is null || d._save is null
                || d._base is null || d._get is null || d._set is null || d._delete is null) return null;
            d._ready = d._init() == NvapiOk;
            return d._ready ? d : null;
        }
        catch (Exception) { return null; }
    }

    public FpsCapReading? Read() => WithSession(save: false, (s, p) => ReadIn(s, p));

    public bool Set(int fps)
    {
        if (!FpsCapManager.IsValid(fps) || fps > 0x3ff) return false;
        return WithSession(save: true, (s, p) =>
        {
            var buf = stackalloc byte[SettingSize];
            new Span<byte>(buf, SettingSize).Clear();
            *(uint*)buf = SettingVersion;
            *(uint*)(buf + OffId) = FrlFpsId;
            *(uint*)(buf + OffType) = 0;                    // NVDRS_DWORD_TYPE
            *(uint*)(buf + OffCurrent) = (uint)fps;
            return _set!(s, p, buf) == NvapiOk ? true : (bool?)null;
        }) == true && Read() is { UserSet: true } r && r.Value == fps;
    }

    public bool Clear()
    {
        var ok = WithSession(save: true, (s, p) =>
        {
            var r = _delete!(s, p, FrlFpsId);
            return r is NvapiOk or SettingNotFound ? true : (bool?)null;
        }) == true;
        return ok && Read() is { UserSet: false };
    }

    FpsCapReading? ReadIn(nint s, nint p)
    {
        var buf = stackalloc byte[SettingSize];
        new Span<byte>(buf, SettingSize).Clear();
        *(uint*)buf = SettingVersion;
        var r = _get!(s, p, FrlFpsId, buf);
        if (r == SettingNotFound) return new FpsCapReading(false, 0);
        if (r != NvapiOk) return null;
        var value = (int)*(uint*)(buf + OffCurrent);
        var predefined = *(uint*)(buf + OffIsCurrentPredefined) != 0;
        return new FpsCapReading(!predefined && value != 0, value);
    }

    T? WithSession<T>(bool save, Func<nint, nint, T?> op)
    {
        if (!_ready) return default;
        nint session = 0;
        try
        {
            if (_create!(out session) != NvapiOk || session == 0) return default;
            if (_load!(session) != NvapiOk) return default;
            if (_base!(session, out var profile) != NvapiOk || profile == 0) return default;
            var result = op(session, profile);
            if (save && result is not null && _save!(session) != NvapiOk) return default;
            return result;
        }
        catch (Exception) { return default; }
        finally { if (session != 0) try { _destroy!(session); } catch (Exception) { } }
    }
}
