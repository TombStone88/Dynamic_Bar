using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace DynamicIsland.App.Controls
{
    public partial class VolumeHud : UserControl
    {
        private const string PathMuted = "M16.5 12c0-1.77-1.02-3.29-2.5-4.03v2.21l2.45 2.45c.03-.2.05-.41.05-.63zm2.5 0c0 .94-.2 1.82-.54 2.64l1.51 1.51C20.63 14.91 21 13.5 21 12c0-4.28-2.99-7.86-7-8.77v2.06c2.89.86 5 3.54 5 6.71zM4.27 3L3 4.27 7.73 9H3v6h4l5 5v-6.73l4.25 4.25c-.67.52-1.42.93-2.25 1.18v2.06c1.38-.31 2.63-.95 3.69-1.81L19.73 21 21 19.73l-9-9L4.27 3zM12 4L9.91 6.09 12 8.18V4z";
        private const string PathLow = "M7 9v6h4l5 5V4L11 9H7z";
        private const string PathMedium = "M3 9v6h4l5 5V4L7 9H3zm13.5 3c0-1.77-1.02-3.29-2.5-4.03v8.05c1.48-.73 2.5-2.25 2.5-4.02z";
        private const string PathHigh = "M3 9v6h4l5 5V4L7 9H3zm13.5 3c0-1.77-1.02-3.29-2.5-4.03v8.05c1.48-.73 2.5-2.25 2.5-4.02zM14 3.23v2.06c2.89.86 5 3.54 5 6.71s-2.11 5.85-5 6.71v2.06c4.01-.91 7-4.49 7-8.77s-2.99-7.86-7-8.77z";

        private readonly DispatcherTimer _dismissTimer;

        /// <summary>
        /// Raised when 1.6 seconds have passed without volume interaction.
        /// </summary>
        public event Action? DismissRequested;

        public VolumeHud()
        {
            InitializeComponent();

            _dismissTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(1600)
            };
            _dismissTimer.Tick += OnDismissTimerTick;

            Unloaded += (s, e) => _dismissTimer.Stop();
        }

        private void OnDismissTimerTick(object? sender, EventArgs e)
        {
            _dismissTimer.Stop();
            DismissRequested?.Invoke();
        }

        /// <summary>
        /// Updates displayed volume and resets the 1.6-second auto-dismiss countdown.
        /// </summary>
        public void UpdateVolume(int percent, bool isMuted)
        {
            percent = Math.Clamp(percent, 0, 100);

            VolPercentText.Text = $"{percent}%";

            // Update track column widths
            ActiveTrackCol.Width = new GridLength(percent, GridUnitType.Star);
            InactiveTrackCol.Width = new GridLength(Math.Max(0.001, 100 - percent), GridUnitType.Star);

            // Update icon
            if (isMuted || percent == 0)
            {
                SpeakerIcon.Data = Geometry.Parse(PathMuted);
                SpeakerIcon.Fill = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)); // Red accent when muted
            }
            else if (percent <= 33)
            {
                SpeakerIcon.Data = Geometry.Parse(PathLow);
                SpeakerIcon.Fill = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            }
            else if (percent <= 66)
            {
                SpeakerIcon.Data = Geometry.Parse(PathMedium);
                SpeakerIcon.Fill = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            }
            else
            {
                SpeakerIcon.Data = Geometry.Parse(PathHigh);
                SpeakerIcon.Fill = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            }

            // Restart dismiss countdown
            _dismissTimer.Stop();
            _dismissTimer.Start();
        }

        /// <summary>
        /// Cancels any active auto-dismiss timer.
        /// </summary>
        public void StopTimer()
        {
            _dismissTimer.Stop();
        }
    }
}
