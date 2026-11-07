using System;
using DynamicIsland.App.Models;
using Xunit;

namespace DynamicIsland.Tests
{
    public class SubsystemsTests
    {
        [Fact]
        public void MediaInfo_InitializesWithDefaultValues()
        {
            var media = new MediaInfo();
            Assert.Equal(string.Empty, media.Title);
            Assert.Equal(string.Empty, media.Artist);
            Assert.False(media.IsPlaying);
            Assert.Equal(TimeSpan.Zero, media.Position);
            Assert.Equal(TimeSpan.Zero, media.Duration);
        }

        [Fact]
        public void GameTelemetry_RaisesPropertyChanged()
        {
            var telemetry = new GameTelemetry();
            bool raised = false;
            telemetry.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(GameTelemetry.Fps))
                    raised = true;
            };

            telemetry.Fps = 120;
            Assert.True(raised);
            Assert.Equal(120, telemetry.Fps);
        }
    }
}
