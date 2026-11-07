using System;
using System.Windows.Controls;
using System.Windows.Media;

namespace DynamicIsland.App.Controls
{
    public partial class GamingChip : UserControl
    {
        private static readonly SolidColorBrush EmeraldBrush = CreateFrozen(Color.FromRgb(0x10, 0xB9, 0x81));
        private static readonly SolidColorBrush AmberBrush = CreateFrozen(Color.FromRgb(0xF5, 0x9E, 0x0B));
        private static readonly SolidColorBrush MutedBrush = CreateFrozen(Color.FromRgb(0x8E, 0x8E, 0x93));

        private static SolidColorBrush CreateFrozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        public GamingChip()
        {
            InitializeComponent();
        }

        public void SetGameName(string gameName)
        {
            GameTitleText.Text = string.IsNullOrWhiteSpace(gameName) ? "Game Active" : gameName;
        }

        public void UpdateTelemetry(int fps, float gpuTemp, float cpuUsage)
        {
            if (fps > 0)
            {
                FpsText.Text = $"{fps} FPS";
                FpsText.Foreground = (fps >= 45) ? EmeraldBrush : AmberBrush;

                double frametimeMs = 1000.0 / fps;
                FrametimeText.Text = $"{frametimeMs:F1}ms";
            }
            else
            {
                FpsText.Text = "FPS --";
                FpsText.Foreground = MutedBrush;
                FrametimeText.Text = (cpuUsage >= 0) ? $"CPU {Math.Round(cpuUsage)}%" : "-- ms";
            }

            GpuTempText.Text = (gpuTemp > 0) ? $"GPU {Math.Round(gpuTemp)}°C" : "GPU --";
        }

        /// <summary>
        /// Clears stale gaming information when a game exits.
        /// </summary>
        public void ClearTelemetry()
        {
            GameTitleText.Text = "Game Active";
            FpsText.Text = "FPS --";
            FpsText.Foreground = MutedBrush;
            GpuTempText.Text = "GPU --";
            FrametimeText.Text = "-- ms";
        }
    }
}
