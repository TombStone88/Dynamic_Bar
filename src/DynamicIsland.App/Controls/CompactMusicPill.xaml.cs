using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DynamicIsland.App.Models;

namespace DynamicIsland.App.Controls
{
    public partial class CompactMusicPill : UserControl
    {
        public event Action? Clicked;

        private readonly DispatcherTimer _visualizerTimer;
        private readonly Random _random = new();
        private bool _isPlaying;

        public CompactMusicPill()
        {
            InitializeComponent();

            MouseLeftButtonDown += (s, e) => Clicked?.Invoke();

            _visualizerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _visualizerTimer.Tick += OnVisualizerTick;

            // Only run visualizer when visible and playing
            IsVisibleChanged += (s, e) => UpdateVisualizerState();
        }

        public void UpdateMedia(MediaInfo info)
        {
            TrackTitleText.Text = string.IsNullOrWhiteSpace(info.Title) ? "Unknown Track" : info.Title;
            ArtistText.Text = string.IsNullOrWhiteSpace(info.Artist) ? "Windows Audio" : info.Artist;

            if (info.AlbumArt != null)
            {
                AlbumThumbnail.Source = info.AlbumArt;
                AlbumThumbnail.Visibility = Visibility.Visible;
                DefaultArtIcon.Visibility = Visibility.Collapsed;
            }
            else
            {
                AlbumThumbnail.Visibility = Visibility.Collapsed;
                DefaultArtIcon.Visibility = Visibility.Visible;
            }

            SetPlaying(info.IsPlaying);
        }

        public void SetPlaying(bool isPlaying)
        {
            _isPlaying = isPlaying;
            UpdateVisualizerState();
        }

        private void UpdateVisualizerState()
        {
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
            Bar1.Height = 4;
            Bar2.Height = 6;
            Bar3.Height = 4;
            Bar4.Height = 5;
            Bar5.Height = 4;
        }

        private void OnVisualizerTick(object? sender, EventArgs e)
        {
            if (!_isPlaying) return;

            Bar1.Height = _random.Next(3, 14);
            Bar2.Height = _random.Next(4, 16);
            Bar3.Height = _random.Next(3, 15);
            Bar4.Height = _random.Next(5, 16);
            Bar5.Height = _random.Next(3, 13);
        }
    }
}
