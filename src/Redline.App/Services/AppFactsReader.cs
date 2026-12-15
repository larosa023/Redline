using System.Runtime.InteropServices;
using Microsoft.Win32;
using Redline.App.ViewModels;

namespace Redline.App.Services;

/// <summary>Reads (never changes) the main monitor's refresh rate and Windows Game Mode for the Checkup page.</summary>
public static class AppFactsReader
{
    public static AppFacts Read() => new(CurrentHz(), MaxHz(), GameMode());

    static int? CurrentHz()
    {
        var dm = NewMode();
        return EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm) && dm.dmDisplayFrequency > 1 ? (int)dm.dmDisplayFrequency : null;
    }

    /// <summary>Highest refresh rate the main monitor offers at its current resolution.</summary>
    static int? MaxHz()
    {
        var cur = NewMode();
        if (!EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref cur)) return null;
        int best = 0;
        for (var i = 0; i < 4000; i++)
        {
            var dm = NewMode();
            if (!EnumDisplaySettingsW(null, i, ref dm)) break;
            if (dm.dmPelsWidth == cur.dmPelsWidth && dm.dmPelsHeight == cur.dmPelsHeight && dm.dmDisplayFrequency > best)
                best = (int)dm.dmDisplayFrequency;
        }
        return best > 1 ? best : null;
    }

    static bool? GameMode()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\GameBar");
            return k?.GetValue("AutoGameModeEnabled") is int v ? v != 0 : true;   // not set = Windows' default, which is on
        }
        catch (Exception) { return null; }
    }

    static DEVMODEW NewMode() => new() { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };

    const int ENUM_CURRENT_SETTINGS = -1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, ref DEVMODEW devMode);
}
