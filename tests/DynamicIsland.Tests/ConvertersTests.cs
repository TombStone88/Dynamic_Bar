using System;
using System.Globalization;
using System.Windows;
using DynamicIsland.App.Converters;
using Xunit;

namespace DynamicIsland.Tests
{
    public class ConvertersTests
    {
        [Fact]
        public void BoolToVisibilityConverter_ConvertsCorrectly()
        {
            var conv = new BoolToVisibilityConverter();

            Assert.Equal(Visibility.Visible, conv.Convert(true, typeof(Visibility), null!, CultureInfo.InvariantCulture));
            Assert.Equal(Visibility.Collapsed, conv.Convert(false, typeof(Visibility), null!, CultureInfo.InvariantCulture));

            // Inverted
            Assert.Equal(Visibility.Collapsed, conv.Convert(true, typeof(Visibility), "Invert", CultureInfo.InvariantCulture));
            Assert.Equal(Visibility.Visible, conv.Convert(false, typeof(Visibility), "Invert", CultureInfo.InvariantCulture));
        }

        [Fact]
        public void TimeSpanToStringConverter_ConvertsCorrectly()
        {
            var conv = new TimeSpanToStringConverter();
            var ts = TimeSpan.FromSeconds(78); // 1:18

            Assert.Equal("1:18", conv.Convert(ts, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.Equal("-1:18", conv.Convert(ts, typeof(string), "Remaining", CultureInfo.InvariantCulture));
        }

        [Theory]
        [InlineData(60, "#10B981")]
        [InlineData(120, "#10B981")]
        [InlineData(45, "#10B981")]
        [InlineData(44, "#F59E0B")]
        [InlineData(30, "#F59E0B")]
        public void FpsToColorConverter_SelectsEmeraldOrAmber(int fps, string expectedColor)
        {
            var conv = new FpsToColorConverter();
            var result = conv.Convert(fps, typeof(string), null!, CultureInfo.InvariantCulture);

            Assert.Equal(expectedColor, result);
        }
    }
}
