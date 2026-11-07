using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DynamicIsland.App.Models;
using DynamicIsland.App.Services;

namespace DynamicIsland.App.Controls
{
    public partial class MusicDeck : UserControl
    {
        public event Action? PlayPauseRequested;
        public event Action? SkipNextRequested;
        public event Action? SkipPreviousRequested;
        public event Action<TimeSpan>? SeekRequested;
        public event Action<int>? PageRequested;

        private readonly DispatcherTimer _visualizerTimer;
        private readonly Random _random = new();
        private bool _isPlaying;
        private bool _isLavaAnimating;
        private bool _isDragging;
        private DateTime _seekSuppressUntil = DateTime.MinValue;
        private TimeSpan _currentPosition;
        private TimeSpan _currentDuration;

        public MusicDeck()
        {
            InitializeComponent();

            _visualizerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _visualizerTimer.Tick += OnVisualizerTick;

            ProgressBarContainer.SizeChanged += (s, e) =>
            {
                if (_currentDuration > TimeSpan.Zero)
                    UpdateProgressFill(_currentPosition.TotalSeconds / _currentDuration.TotalSeconds);
            };

            ProgressBarContainer.MouseEnter += (s, e) =>
            {
                if (_currentDuration > TimeSpan.Zero)
                    ScrubThumb.Visibility = Visibility.Visible;
            };

            ProgressBarContainer.MouseLeave += (s, e) =>
            {
                if (!_isDragging)
                    ScrubThumb.Visibility = Visibility.Collapsed;
            };

            ProgressBarContainer.LostMouseCapture += (s, e) =>
            {
                if (_isDragging)
                {
                    _isDragging = false;
                    if (!ProgressBarContainer.IsMouseOver)
                        ScrubThumb.Visibility = Visibility.Collapsed;
                }
            };

            Loaded += (s, e) => UpdateAnimationStates();
            Unloaded += (s, e) => StopLavaAnimations();
            IsVisibleChanged += (s, e) => UpdateAnimationStates();
        }

        public void StartLavaAnimations()
        {
            if (_isLavaAnimating) return;
            _isLavaAnimating = true;

            // ── Sphere Node 1 (Duration 8.5s, fluid orbital path matching showcase) ──
            var dur1 = TimeSpan.FromSeconds(8.5);

            var orbit1X = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
            orbit1X.KeyFrames.Add(new LinearDoubleKeyFrame(-55, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            orbit1X.KeyFrames.Add(new SplineDoubleKeyFrame(40, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.8)), new KeySpline(0.4, 0, 0.2, 1)));
            orbit1X.KeyFrames.Add(new SplineDoubleKeyFrame(45, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(5.6)), new KeySpline(0.4, 0, 0.2, 1)));
            orbit1X.KeyFrames.Add(new SplineDoubleKeyFrame(-55, KeyTime.FromTimeSpan(dur1), new KeySpline(0.4, 0, 0.2, 1)));
            Orbit1Translate.BeginAnimation(TranslateTransform.XProperty, orbit1X);

            var orbit1Y = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
            orbit1Y.KeyFrames.Add(new LinearDoubleKeyFrame(-25, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            orbit1Y.KeyFrames.Add(new SplineDoubleKeyFrame(35, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.8)), new KeySpline(0.4, 0, 0.2, 1)));
            orbit1Y.KeyFrames.Add(new SplineDoubleKeyFrame(-30, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(5.6)), new KeySpline(0.4, 0, 0.2, 1)));
            orbit1Y.KeyFrames.Add(new SplineDoubleKeyFrame(-25, KeyTime.FromTimeSpan(dur1), new KeySpline(0.4, 0, 0.2, 1)));
            Orbit1Translate.BeginAnimation(TranslateTransform.YProperty, orbit1Y);

            var orbit1Scale = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
            orbit1Scale.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            orbit1Scale.KeyFrames.Add(new SplineDoubleKeyFrame(1.22, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.8)), new KeySpline(0.4, 0, 0.2, 1)));
            orbit1Scale.KeyFrames.Add(new SplineDoubleKeyFrame(0.85, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(5.6)), new KeySpline(0.4, 0, 0.2, 1)));
            orbit1Scale.KeyFrames.Add(new SplineDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(dur1), new KeySpline(0.4, 0, 0.2, 1)));
            Orbit1Scale.BeginAnimation(ScaleTransform.ScaleXProperty, orbit1Scale);
            Orbit1Scale.BeginAnimation(ScaleTransform.ScaleYProperty, orbit1Scale);

            var orbit1Rotate = new DoubleAnimation(0, 360, dur1) { RepeatBehavior = RepeatBehavior.Forever };
            Orbit1Rotate.BeginAnimation(RotateTransform.AngleProperty, orbit1Rotate);

            // ── Sphere Node 2 (Duration 9.2s, counter-orbiting path matching showcase) ──
            var dur2 = TimeSpan.FromSeconds(9.2);

            var orbit2X = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
            orbit2X.KeyFrames.Add(new LinearDoubleKeyFrame(50, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            orbit2X.KeyFrames.Add(new SplineDoubleKeyFrame(-35, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(3.0)), new KeySpline(0.4, 0, 0.2, 1)));
            orbit2X.KeyFrames.Add(new SplineDoubleKeyFrame(-45, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(6.1)), new KeySpline(0.4, 0, 0.2, 1)));
            orbit2X.KeyFrames.Add(new SplineDoubleKeyFrame(50, KeyTime.FromTimeSpan(dur2), new KeySpline(0.4, 0, 0.2, 1)));
            Orbit2Translate.BeginAnimation(TranslateTransform.XProperty, orbit2X);

            var orbit2Y = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
            orbit2Y.KeyFrames.Add(new LinearDoubleKeyFrame(30, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            orbit2Y.KeyFrames.Add(new SplineDoubleKeyFrame(-35, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(3.0)), new KeySpline(0.4, 0, 0.2, 1)));
            orbit2Y.KeyFrames.Add(new SplineDoubleKeyFrame(25, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(6.1)), new KeySpline(0.4, 0, 0.2, 1)));
            orbit2Y.KeyFrames.Add(new SplineDoubleKeyFrame(30, KeyTime.FromTimeSpan(dur2), new KeySpline(0.4, 0, 0.2, 1)));
            Orbit2Translate.BeginAnimation(TranslateTransform.YProperty, orbit2Y);

            var orbit2Scale = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
            orbit2Scale.KeyFrames.Add(new LinearDoubleKeyFrame(0.9, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            orbit2Scale.KeyFrames.Add(new SplineDoubleKeyFrame(1.18, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(3.0)), new KeySpline(0.4, 0, 0.2, 1)));
            orbit2Scale.KeyFrames.Add(new SplineDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(6.1)), new KeySpline(0.4, 0, 0.2, 1)));
            orbit2Scale.KeyFrames.Add(new SplineDoubleKeyFrame(0.9, KeyTime.FromTimeSpan(dur2), new KeySpline(0.4, 0, 0.2, 1)));
            Orbit2Scale.BeginAnimation(ScaleTransform.ScaleXProperty, orbit2Scale);
            Orbit2Scale.BeginAnimation(ScaleTransform.ScaleYProperty, orbit2Scale);

            var orbit2Rotate = new DoubleAnimation(360, 0, dur2) { RepeatBehavior = RepeatBehavior.Forever };
            Orbit2Rotate.BeginAnimation(RotateTransform.AngleProperty, orbit2Rotate);

            // ── Core Swirl (Duration 11s, gentle pulsing rotation) ──
            var durCore = TimeSpan.FromSeconds(11.0);
            var coreScale = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
            coreScale.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            coreScale.KeyFrames.Add(new SplineDoubleKeyFrame(1.15, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(5.5)), new KeySpline(0.4, 0, 0.2, 1)));
            coreScale.KeyFrames.Add(new SplineDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(durCore), new KeySpline(0.4, 0, 0.2, 1)));
            CoreScale.BeginAnimation(ScaleTransform.ScaleXProperty, coreScale);
            CoreScale.BeginAnimation(ScaleTransform.ScaleYProperty, coreScale);

            var coreRotate = new DoubleAnimation(0, 360, durCore) { RepeatBehavior = RepeatBehavior.Forever };
            CoreRotate.BeginAnimation(RotateTransform.AngleProperty, coreRotate);
        }

        public void StopLavaAnimations()
        {
            if (!_isLavaAnimating) return;
            _isLavaAnimating = false;

            Orbit1Translate.BeginAnimation(TranslateTransform.XProperty, null);
            Orbit1Translate.BeginAnimation(TranslateTransform.YProperty, null);
            Orbit1Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            Orbit1Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            Orbit1Rotate.BeginAnimation(RotateTransform.AngleProperty, null);

            Orbit2Translate.BeginAnimation(TranslateTransform.XProperty, null);
            Orbit2Translate.BeginAnimation(TranslateTransform.YProperty, null);
            Orbit2Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            Orbit2Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            Orbit2Rotate.BeginAnimation(RotateTransform.AngleProperty, null);

            CoreScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            CoreScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            CoreRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        }

        public void SetThemeColors(MusicThemeColors colors)
        {
            var duration = TimeSpan.FromMilliseconds(500);

            // Animate Sphere 1 gradient stops
            Sphere1Stop1.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(colors.Color1, duration));
            Sphere1Stop2.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(colors.DeepColor, duration));

            // Animate Sphere 2 gradient stops
            Sphere2Stop1.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(colors.Color2, duration));
            Sphere2Stop2.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(colors.Color1, duration));

            // Animate Core Swirl gradient stops
            CoreSwirlStop1.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(colors.Color1, duration));
            CoreSwirlStop2.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(colors.TertiaryColor, duration));

            // Animate deep background color
            LavaDeepBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(colors.DeepColor, duration));
        }

        public void UpdateMedia(MediaInfo info)
        {
            TitleText.Text = string.IsNullOrWhiteSpace(info.Title) ? "No Track Active" : info.Title;
            ArtistText.Text = string.IsNullOrWhiteSpace(info.Artist) ? "Spotify / Media" : info.Artist;
            AlbumText.Text = info.AlbumTitle;
            AlbumText.Visibility = string.IsNullOrWhiteSpace(info.AlbumTitle) ? Visibility.Collapsed : Visibility.Visible;

            if (info.AlbumArt != null)
            {
                CoverImage.Source = info.AlbumArt;
                CoverImage.Visibility = Visibility.Visible;
                DefaultArtText.Visibility = Visibility.Collapsed;
            }
            else
            {
                CoverImage.Visibility = Visibility.Collapsed;
                DefaultArtText.Visibility = Visibility.Visible;
            }

            SetPlaying(info.IsPlaying);
            UpdateTimeline(info.Position, info.Duration);
        }

        public void SetPlaying(bool isPlaying)
        {
            _isPlaying = isPlaying;
            PlayPauseIcon.Text = isPlaying ? "⏸" : "▶";
            PlayPauseIcon.Margin = isPlaying ? new Thickness(0) : new Thickness(1.5, 0, 0, 0);

            UpdateAnimationStates();
        }

        private void UpdateAnimationStates()
        {
            // Lava orbital gradient runs continuously whenever MusicDeck is visible
            if (IsVisible)
            {
                StartLavaAnimations();
            }
            else
            {
                StopLavaAnimations();
            }

            // Visualizer bounce bars run only when playing and visible
            if (_isPlaying && IsVisible)
            {
                if (!_visualizerTimer.IsEnabled) _visualizerTimer.Start();
            }
            else
            {
                _visualizerTimer.Stop();
                ResetVisualizerBars();
            }
        }

        private void ResetVisualizerBars()
        {
            VBar1.Height = 6;
            VBar2.Height = 10;
            VBar3.Height = 14;
            VBar4.Height = 8;
            VBar5.Height = 11;
            VBar6.Height = 5;
        }

        public void UpdateTimeline(TimeSpan position, TimeSpan duration)
        {
            _currentDuration = duration;
            if (_isDragging) return;

            if (DateTime.UtcNow < _seekSuppressUntil)
            {
                if (Math.Abs((position - _currentPosition).TotalSeconds) > 2.0)
                    return;
            }

            if (position < TimeSpan.Zero) position = TimeSpan.Zero;
            if (duration > TimeSpan.Zero && position > duration) position = duration;

            _currentPosition = position;
            CurrentTimeText.Text = FormatTime(position);

            if (duration > TimeSpan.Zero)
            {
                var remaining = duration - position;
                if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                RemainingTimeText.Text = $"-{FormatTime(remaining)}";

                double ratio = Math.Clamp(position.TotalSeconds / duration.TotalSeconds, 0.0, 1.0);
                UpdateProgressFill(ratio);
            }
            else
            {
                RemainingTimeText.Text = "-0:00";
                ProgressFill.Width = 0;
                ScrubThumb.Visibility = Visibility.Collapsed;
            }
        }

        private void OnProgressBarMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_currentDuration <= TimeSpan.Zero) return;
            _isDragging = true;
            ProgressBarContainer.CaptureMouse();
            ScrubThumb.Visibility = Visibility.Visible;
            SeekToMouse(e.GetPosition(ProgressBarContainer).X);
        }

        private void OnProgressBarMouseMove(object sender, MouseEventArgs e)
        {
            if (_isDragging && _currentDuration > TimeSpan.Zero)
            {
                SeekToMouse(e.GetPosition(ProgressBarContainer).X);
            }
        }

        private void OnProgressBarMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_isDragging)
            {
                _isDragging = false;
                _seekSuppressUntil = DateTime.UtcNow.AddMilliseconds(400);
                ProgressBarContainer.ReleaseMouseCapture();
                if (!ProgressBarContainer.IsMouseOver)
                    ScrubThumb.Visibility = Visibility.Collapsed;

                SeekRequested?.Invoke(_currentPosition);
            }
        }

        private void SeekToMouse(double mouseX)
        {
            double containerWidth = ProgressBarContainer.ActualWidth;
            if (containerWidth <= 0 || _currentDuration <= TimeSpan.Zero) return;

            double ratio = Math.Clamp(mouseX / containerWidth, 0.0, 1.0);
            _currentPosition = TimeSpan.FromSeconds(ratio * _currentDuration.TotalSeconds);

            CurrentTimeText.Text = FormatTime(_currentPosition);
            var remaining = _currentDuration - _currentPosition;
            if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
            RemainingTimeText.Text = $"-{FormatTime(remaining)}";

            UpdateProgressFill(ratio);
        }

        private static string FormatTime(TimeSpan time)
        {
            if (time < TimeSpan.Zero) time = TimeSpan.Zero;
            if (time.TotalHours >= 1)
                return $"{(int)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}";
            return $"{(int)time.TotalMinutes}:{time.Seconds:D2}";
        }

        private void UpdateProgressFill(double progressRatio)
        {
            double containerWidth = ProgressBarContainer.ActualWidth;
            if (containerWidth > 0)
            {
                double width = Math.Clamp(progressRatio * containerWidth, 0.0, containerWidth);
                ProgressFill.Width = width;
                Canvas.SetLeft(ScrubThumb, Math.Clamp(width - 5, 0, Math.Max(0, containerWidth - 10)));
            }
        }

        private void OnVisualizerTick(object? sender, EventArgs e)
        {
            if (!_isPlaying) return;

            VBar1.Height = _random.Next(4, 16);
            VBar2.Height = _random.Next(6, 20);
            VBar3.Height = _random.Next(8, 22);
            VBar4.Height = _random.Next(6, 18);
            VBar5.Height = _random.Next(7, 19);
            VBar6.Height = _random.Next(4, 14);
        }

        private void OnPreviousClick(object sender, RoutedEventArgs e) => SkipPreviousRequested?.Invoke();
        private void OnPlayPauseClick(object sender, RoutedEventArgs e) => PlayPauseRequested?.Invoke();
        private void OnNextClick(object sender, RoutedEventArgs e) => SkipNextRequested?.Invoke();
        private void OnDotCalendarClick(object sender, MouseButtonEventArgs e) => PageRequested?.Invoke(0);
    }
}
