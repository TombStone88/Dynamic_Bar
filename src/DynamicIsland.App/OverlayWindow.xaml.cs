using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DynamicIsland.App
{
    /// <summary>
    /// Transparent, click-through WPF overlay spanning the virtual desktop for Skydive-style screen guidance.
    /// </summary>
    public partial class OverlayWindow : Window
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private static readonly TimeSpan DefaultAutoHide = TimeSpan.FromSeconds(6);
        private readonly DispatcherTimer _autoHideTimer;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        public OverlayWindow()
        {
            InitializeComponent();

            SyncToVirtualDesktop();

            _autoHideTimer = new DispatcherTimer();
            _autoHideTimer.Tick += (_, _) => ClearHighlight();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                exStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
            }
        }

        public void HighlightRegion(Rect screenBounds, string label, TimeSpan? autoHideAfter = null)
        {
            if (screenBounds.Width <= 0 || screenBounds.Height <= 0)
                return;

            SyncToVirtualDesktop();
            _autoHideTimer.Stop();

            if (!IsVisible)
            {
                Show();
            }

            // Convert physical screen pixels (UI Automation / Win32) to WPF DIPs
            Matrix fromDevice;
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null)
            {
                fromDevice = source.CompositionTarget.TransformFromDevice;
            }
            else
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                fromDevice = new Matrix(1.0 / dpi.DpiScaleX, 0, 0, 1.0 / dpi.DpiScaleY, 0, 0);
            }

            Point topLeft = fromDevice.Transform(new Point(screenBounds.Left, screenBounds.Top));
            Point bottomRight = fromDevice.Transform(new Point(screenBounds.Right, screenBounds.Bottom));

            double dipX = Math.Max(0, topLeft.X - Left);
            double dipY = Math.Max(0, topLeft.Y - Top);
            double dipW = Math.Max(16, bottomRight.X - topLeft.X);
            double dipH = Math.Max(16, bottomRight.Y - topLeft.Y);

            HighlightBox.Width = dipW;
            HighlightBox.Height = dipH;
            Canvas.SetLeft(HighlightBox, dipX);
            Canvas.SetTop(HighlightBox, dipY);
            HighlightBox.Visibility = Visibility.Visible;

            if (!string.IsNullOrWhiteSpace(label))
            {
                LabelText.Text = label.Trim();
                LabelBadge.Visibility = Visibility.Visible;

                double badgeY = dipY >= 34 ? dipY - 30 : dipY + dipH + 6;
                double badgeX = Math.Max(4, dipX);
                Canvas.SetLeft(LabelBadge, badgeX);
                Canvas.SetTop(LabelBadge, badgeY);
            }
            else
            {
                LabelBadge.Visibility = Visibility.Collapsed;
            }

            _autoHideTimer.Interval = autoHideAfter ?? DefaultAutoHide;
            _autoHideTimer.Start();
        }

        public void ShowNumberedBadges(System.Collections.Generic.IReadOnlyList<(int Number, Rect Bounds)> items, TimeSpan? autoHideAfter = null)
        {
            if (items == null || items.Count == 0) return;

            SyncToVirtualDesktop();
            _autoHideTimer.Stop();
            NumberBadgesCanvas.Children.Clear();

            if (!IsVisible) Show();

            Matrix fromDevice;
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null)
            {
                fromDevice = source.CompositionTarget.TransformFromDevice;
            }
            else
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                fromDevice = new Matrix(1.0 / dpi.DpiScaleX, 0, 0, 1.0 / dpi.DpiScaleY, 0, 0);
            }

            foreach (var (num, bounds) in items)
            {
                if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0) continue;
                Point topLeft = fromDevice.Transform(new Point(bounds.Left, bounds.Top));
                double dipX = Math.Max(2, topLeft.X - Left - 6);
                double dipY = Math.Max(2, topLeft.Y - Top - 6);

                var badge = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x0F, 0x17, 0x2A)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0x00, 0xF0, 0xFF)),
                    BorderThickness = new Thickness(1.5),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(6, 1, 6, 1),
                    Child = new TextBlock
                    {
                        Text = num.ToString(),
                        Foreground = Brushes.White,
                        FontFamily = new FontFamily("Segoe UI Variable Display"),
                        FontSize = 11.5,
                        FontWeight = FontWeights.Bold
                    }
                };
                Canvas.SetLeft(badge, dipX);
                Canvas.SetTop(badge, dipY);
                NumberBadgesCanvas.Children.Add(badge);
            }

            _autoHideTimer.Interval = autoHideAfter ?? TimeSpan.FromSeconds(8);
            _autoHideTimer.Start();
        }

        public void ClearHighlight()
        {
            _autoHideTimer.Stop();
            HighlightBox.Visibility = Visibility.Collapsed;
            LabelBadge.Visibility = Visibility.Collapsed;
            NumberBadgesCanvas.Children.Clear();
            if (IsVisible)
            {
                Hide();
            }
        }

        private void SyncToVirtualDesktop()
        {
            Left = SystemParameters.VirtualScreenLeft;
            Top = SystemParameters.VirtualScreenTop;
            Width = SystemParameters.VirtualScreenWidth;
            Height = SystemParameters.VirtualScreenHeight;
        }
    }
}
