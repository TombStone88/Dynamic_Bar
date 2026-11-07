using System;
using System.Runtime.InteropServices;

namespace DynamicIsland.App.Native
{
    /// <summary>
    /// Desktop Window Manager (DWM) API interop for visual effects.
    /// </summary>
    public static class DwmApi
    {
        [DllImport("dwmapi.dll", PreserveSig = true)]
        public static extern int DwmSetWindowAttribute(
            IntPtr hwnd,
            int attr,
            ref int attrValue,
            int attrSize);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(
            IntPtr hwnd,
            int dwAttribute,
            out int pvAttribute,
            int cbAttribute);

        public const int DWMWA_CLOAKED = 14;

        // DWMWA_USE_IMMERSIVE_DARK_MODE = 20
        public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

        // DWMWA_WINDOW_CORNER_PREFERENCE = 33
        public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;

        // DWM_WINDOW_CORNER_PREFERENCE values
        public const int DWMWCP_DEFAULT = 0;
        public const int DWMWCP_DONOTROUND = 1;
        public const int DWMWCP_ROUND = 2;
        public const int DWMWCP_ROUNDSMALL = 3;

        /// <summary>
        /// Enables immersive dark mode for the window.
        /// </summary>
        public static void EnableDarkMode(IntPtr hwnd)
        {
            int value = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
        }

        /// <summary>
        /// Disables DWM rounding since we handle our own corners.
        /// </summary>
        public static void DisableDwmRounding(IntPtr hwnd)
        {
            int value = DWMWCP_DONOTROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref value, sizeof(int));
        }
    }
}
