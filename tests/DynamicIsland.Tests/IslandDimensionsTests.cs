using DynamicIsland.App.Models;
using Xunit;

namespace DynamicIsland.Tests
{
    public class IslandDimensionsTests
    {
        [Theory]
        [InlineData(IslandState.Resting, 168, 36, 18)]
        [InlineData(IslandState.CalendarDeck, 360, 180, 28)]
        [InlineData(IslandState.CompactMusic, 270, 38, 19)]
        [InlineData(IslandState.ExpandedMusic, 360, 180, 28)]
        [InlineData(IslandState.VoiceCompanion, 350, 70, 28)]
        [InlineData(IslandState.GamingTelemetry, 290, 34, 17)]
        [InlineData(IslandState.VolumeHud, 224, 38, 19)]
        [InlineData(IslandState.FileTransfer, 360, 140, 28)]
        public void DimensionMatrix_MatchesSpecification(IslandState state, double expectedWidth, double expectedHeight, double expectedRadius)
        {
            var dims = IslandDimensions.ForState(state);

            Assert.Equal(expectedWidth, dims.Width);
            Assert.Equal(expectedHeight, dims.Height);
            Assert.Equal(expectedRadius, dims.CornerRadius);

            // Radius must follow: min(Height / 2, 28)
            double calculatedRadius = System.Math.Min(dims.Height / 2.0, 28.0);
            Assert.Equal(calculatedRadius, dims.CornerRadius);
        }
    }
}
