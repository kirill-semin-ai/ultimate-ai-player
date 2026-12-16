using System.Diagnostics;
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

    internal static VideoRaster? ForWindow(nint window) => PhysicalDisplay.ForWindow(window);
}
