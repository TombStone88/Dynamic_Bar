using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DynamicIsland.App.Native;

namespace DynamicIsland.App.Services
{
    public sealed record ScreenCaptureResult(
        bool Success,
        string Base64Jpeg,
        int Left,
        int Top,
        int Width,
        int Height,
        string Message
    );

    /// <summary>
    /// Captures the foreground window or primary screen on-demand into a compact JPEG
    /// for qwen3.5:4b vision-based Skydive guidance without any extra NuGet dependencies.
    /// </summary>
    public static class ScreenCaptureService
    {
        private const int SRCCOPY = 0x00CC0020;
        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;
        private const int SM_CXSCREEN = 0;
        private const int SM_CYSCREEN = 1;

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

        [DllImport("gdi32.dll")]
        private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, int rop);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        public static ScreenCaptureResult CaptureForegroundOrScreen(int maxDimension = 960)
        {
            IntPtr hdcScreen = IntPtr.Zero;
            IntPtr hdcMem = IntPtr.Zero;
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr hOld = IntPtr.Zero;

            try
            {
                // Capture the full virtual desktop so the AI sees all visible windows, desktop, and taskbar
                int left = User32.GetSystemMetrics(SM_XVIRTUALSCREEN);
                int top = User32.GetSystemMetrics(SM_YVIRTUALSCREEN);
                int width = User32.GetSystemMetrics(SM_CXVIRTUALSCREEN);
                int height = User32.GetSystemMetrics(SM_CYVIRTUALSCREEN);

                if (width <= 0 || height <= 0)
                {
                    left = 0;
                    top = 0;
                    width = User32.GetSystemMetrics(SM_CXSCREEN);
                    height = User32.GetSystemMetrics(SM_CYSCREEN);
                }

                if (width <= 0 || height <= 0)
                {
                    return new ScreenCaptureResult(false, string.Empty, 0, 0, 0, 0, "Invalid screen capture dimensions.");
                }

                hdcScreen = GetDC(IntPtr.Zero);
                hdcMem = CreateCompatibleDC(hdcScreen);
                hBitmap = CreateCompatibleBitmap(hdcScreen, width, height);
                hOld = SelectObject(hdcMem, hBitmap);

                if (!BitBlt(hdcMem, 0, 0, width, height, hdcScreen, left, top, SRCCOPY))
                {
                    return new ScreenCaptureResult(false, string.Empty, left, top, width, height, "BitBlt screen capture failed.");
                }

                var bmpSource = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());

                BitmapSource finalSource = bmpSource;
                double scale = Math.Min(1.0, (double)maxDimension / Math.Max(width, height));
                if (scale < 0.99)
                {
                    finalSource = new TransformedBitmap(bmpSource, new ScaleTransform(scale, scale));
                }

                var encoder = new JpegBitmapEncoder { QualityLevel = 70 };
                encoder.Frames.Add(BitmapFrame.Create(finalSource));

                using var ms = new MemoryStream();
                encoder.Save(ms);
                string base64 = Convert.ToBase64String(ms.ToArray());

                return new ScreenCaptureResult(
                    true,
                    base64,
                    left,
                    top,
                    width,
                    height,
                    $"Captured screen region ({left},{top} {width}x{height}). Use screen coordinates within X:[{left}..{left + width}], Y:[{top}..{top + height}].");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ScreenCaptureService] Capture error: {ex.Message}");
                return new ScreenCaptureResult(false, string.Empty, 0, 0, 0, 0, $"Screen capture failed: {ex.Message}");
            }
            finally
            {
                if (hOld != IntPtr.Zero && hdcMem != IntPtr.Zero) SelectObject(hdcMem, hOld);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                if (hdcMem != IntPtr.Zero) DeleteDC(hdcMem);
                if (hdcScreen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdcScreen);
            }
        }
    }
}
