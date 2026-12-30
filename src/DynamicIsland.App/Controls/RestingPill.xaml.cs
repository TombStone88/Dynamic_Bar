using System;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DynamicIsland.App.Controls
{
    public partial class RestingPill : UserControl
    {
        private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(5) };
        private readonly DispatcherTimer _weatherTimer;
        private bool _isSheenRunning;

        public event Action? MuteBadgeClicked;

        public RestingPill()
        {
            InitializeComponent();
            UpdateClock();

            // Weather refresh timer: every 30 minutes
            _weatherTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
            _weatherTimer.Tick += async (s, e) => await RefreshWeatherAsync();
            _weatherTimer.Start();

            _ = RefreshWeatherAsync();

            Loaded += (s, e) => StartSheenAnimation();
            Unloaded += (s, e) => StopSheenAnimation();
            IsVisibleChanged += (s, e) =>
            {
                if (IsVisible) StartSheenAnimation();
                else StopSheenAnimation();
            };
        }

        public void StartSheenAnimation()
        {
            if (_isSheenRunning) return;
            _isSheenRunning = true;

            var dur = TimeSpan.FromSeconds(7.5);

            // Translation keyframes: sweeps from X = -100 to X = 200 over 3.0s, rests for 4.5s
            var transX = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
            transX.KeyFrames.Add(new LinearDoubleKeyFrame(-100, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            transX.KeyFrames.Add(new SplineDoubleKeyFrame(50, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.5)), new KeySpline(0.4, 0, 0.2, 1)));
            transX.KeyFrames.Add(new SplineDoubleKeyFrame(200, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(3.0)), new KeySpline(0.4, 0, 0.2, 1)));
            transX.KeyFrames.Add(new LinearDoubleKeyFrame(200, KeyTime.FromTimeSpan(dur)));
            SheenTranslate.BeginAnimation(TranslateTransform.XProperty, transX);

            // Opacity keyframes: 0 -> 0.35 (at 1.5s) -> 0 (at 3.0s) -> 0 (at 7.5s)
            var opacityAnim = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
            opacityAnim.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            opacityAnim.KeyFrames.Add(new SplineDoubleKeyFrame(0.35, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.5)), new KeySpline(0.4, 0, 0.2, 1)));
            opacityAnim.KeyFrames.Add(new SplineDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(3.0)), new KeySpline(0.4, 0, 0.2, 1)));
            opacityAnim.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(dur)));
            SheenBar.BeginAnimation(UIElement.OpacityProperty, opacityAnim);
        }

        public void StopSheenAnimation()
        {
            if (!_isSheenRunning) return;
            _isSheenRunning = false;

            SheenTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            SheenBar.BeginAnimation(UIElement.OpacityProperty, null);
            SheenBar.Opacity = 0.0;
        }

        public void UpdateClock()
        {
            var timer = Services.FocusTimerService.Instance.TickCheck();
            if (timer.IsActive)
            {
                int totalSeconds = Math.Max(0, (int)Math.Ceiling(timer.Remaining.TotalSeconds));
                int primary = totalSeconds >= 3600 ? totalSeconds / 3600 : totalSeconds / 60;
                int secondary = totalSeconds >= 3600 ? (totalSeconds % 3600) / 60 : totalSeconds % 60;
                HourText.Text = primary.ToString("D2");
                MinuteText.Text = secondary.ToString("D2");
                AmPmText.Text = totalSeconds >= 3600 ? "HR" : "TMR";
                return;
            }

            var now = DateTime.Now;
            HourText.Text = now.ToString("%h");
            MinuteText.Text = now.ToString("mm");
            AmPmText.Text = now.ToString("tt");
        }

        public void SetMicrophoneMuted(bool isMuted)
        {
            MicMutedBadge.Visibility = isMuted ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnMicMutedBadgeMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            MuteBadgeClicked?.Invoke();
            e.Handled = true;
        }

        private async Task RefreshWeatherAsync()
        {
            try
            {
                // Retrieve current weather using wttr.in format=j1 (real data, zero API key)
                var response = await HttpClient.GetStringAsync("https://wttr.in/?format=j1").ConfigureAwait(false);
                using var doc = JsonDocument.Parse(response);
                var currentCondition = doc.RootElement.GetProperty("current_condition")[0];
                var tempC = currentCondition.GetProperty("temp_C").GetString();
                var weatherDesc = currentCondition.GetProperty("weatherDesc")[0].GetProperty("value").GetString() ?? "";

                string descLower = weatherDesc.ToLowerInvariant();
                Color iconColor = Color.FromRgb(0x93, 0xC5, 0xFD); // Default sky blue

                if (descLower.Contains("sun") || descLower.Contains("clear"))
                {
                    iconColor = Color.FromRgb(0xFB, 0xBF, 0x24); // Sunny amber
                }
                else if (descLower.Contains("rain") || descLower.Contains("drizzle"))
                {
                    iconColor = Color.FromRgb(0x60, 0xA5, 0xFA); // Rainy blue
                }

                Dispatcher.Invoke(() =>
                {
                    WeatherText.Text = $"{tempC}°";
                    WeatherCloudPath.Fill = new SolidColorBrush(iconColor);
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[RestingPill] Weather update note: {ex.Message}");
            }
        }
    }
}
