using System.Diagnostics;
using System.Runtime.InteropServices;
using UltimateAiPlayer.Core;

namespace UltimateAiPlayer.App;

internal static class PlaybackDisplay
{
    // Follow the video window between displays, including fullscreen and fractional DPI.
    // EnumDisplaySettings returns the current mode in physical pixels in any DPI context.
    public static VideoRaster? ForProcess(Process player)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            player.Refresh();
            return ForWindow(player.MainWindowHandle);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; } // mpv closed during observation
    }

    internal static VideoRaster? ForWindow(nint window)
    {
        if (!OperatingSystem.IsWindows() || window == 0 || !IsWindowVisible(window))
            return null;
        nint monitor = MonitorFromWindow(window, 0);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = "" };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info))
            return null;
        var mode = new DisplayMode { Size = (ushort)Marshal.SizeOf<DisplayMode>() };
        if (!EnumDisplaySettings(info.Device, -1, ref mode) || mode.Width <= 0 || mode.Height <= 0)
            return null;
        return new(mode.Width, mode.Height);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public int Left, Top, Right, Bottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    // DEVMODEW contains unions. Only dmSize, dmPelsWidth and dmPelsHeight are used.
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DisplayMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(172)] public int Width;
        [FieldOffset(176)] public int Height;
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint fallback);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool EnumDisplaySettings(string device, int modeNumber, ref DisplayMode mode);
}
