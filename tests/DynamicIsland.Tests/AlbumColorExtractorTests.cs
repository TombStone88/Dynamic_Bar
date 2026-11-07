using System.Windows.Media;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class AlbumColorExtractorTests
    {
        [Fact]
        public void ExtractColors_NullBitmap_ReturnsDefaultFallback()
        {
            var colors = AlbumColorExtractor.ExtractColors(null);

            Assert.NotNull(colors);
            Assert.Equal(MusicThemeColors.DefaultFallback.Color1, colors.Color1);
            Assert.Equal(MusicThemeColors.DefaultFallback.Color2, colors.Color2);
            Assert.Equal(MusicThemeColors.DefaultFallback.DeepColor, colors.DeepColor);

            // Default fallback must be dark obsidian, not vibrant red
            Assert.True(colors.DeepColor.R < 0x30 && colors.DeepColor.G < 0x30 && colors.DeepColor.B < 0x30,
                "Default fallback background must be dark obsidian.");
        }

        [Fact]
        public void RgbToHslAndBack_RoundTripsAccurately()
        {
            byte r = 255;
            byte g = 88;
            byte b = 88; // Coral

            var (h, s, l) = AlbumColorExtractor.RgbToHsl(r, g, b);
            var color = AlbumColorExtractor.HslToRgb(h, s, l);

            Assert.InRange(color.R, 250, 255);
            Assert.InRange(color.G, 85, 92);
            Assert.InRange(color.B, 85, 92);
        }

        [Fact]
        public void ExtractFromBgraPixels_VibrantRedPixels_ExtractsVibrantTheme()
        {
            // 8x8 image of solid vibrant coral-red pixels (BGRA)
            int pixelCount = 64;
            byte[] pixels = new byte[pixelCount * 4];
            for (int i = 0; i < pixelCount; i++)
            {
                int offset = i * 4;
                pixels[offset] = 0x40;     // B
                pixels[offset + 1] = 0x40; // G
                pixels[offset + 2] = 0xE0; // R (vibrant red)
                pixels[offset + 3] = 0xFF; // A
            }

            var colors = AlbumColorExtractor.ExtractFromBgraPixels(pixels, 8, 8);

            Assert.NotNull(colors);
            // Color1 should be vibrant red
            Assert.True(colors.Color1.R > colors.Color1.B);
            Assert.True(colors.Color1.R > colors.Color1.G);

            // Deep color should be dark
            var (_, _, deepL) = AlbumColorExtractor.RgbToHsl(colors.DeepColor.R, colors.DeepColor.G, colors.DeepColor.B);
            Assert.True(deepL < 0.35, "DeepColor lightness should be under 0.35");
        }

        [Fact]
        public void ExtractFromBgraPixels_VibrantGreenPixels_ExtractsEmeraldTheme()
        {
            // 8x8 image of solid vibrant emerald green pixels (BGRA)
            int pixelCount = 64;
            byte[] pixels = new byte[pixelCount * 4];
            for (int i = 0; i < pixelCount; i++)
            {
                int offset = i * 4;
                pixels[offset] = 0x30;     // B
                pixels[offset + 1] = 0xD0; // G (vibrant green)
                pixels[offset + 2] = 0x20; // R
                pixels[offset + 3] = 0xFF; // A
            }

            var colors = AlbumColorExtractor.ExtractFromBgraPixels(pixels, 8, 8);

            Assert.NotNull(colors);
            // Color1 should be vibrant green
            Assert.True(colors.Color1.G > colors.Color1.R, "Green channel must be dominant for green artwork.");
            Assert.True(colors.Color1.G > colors.Color1.B, "Green channel must exceed blue channel.");
        }

        [Fact]
        public void ExtractFromBgraPixels_VibrantGoldPixels_ExtractsGoldTheme()
        {
            // 8x8 image of solid vibrant gold/yellow pixels (BGRA)
            int pixelCount = 64;
            byte[] pixels = new byte[pixelCount * 4];
            for (int i = 0; i < pixelCount; i++)
            {
                int offset = i * 4;
                pixels[offset] = 0x10;     // B
                pixels[offset + 1] = 0xB0; // G
                pixels[offset + 2] = 0xF0; // R (vibrant gold/amber)
                pixels[offset + 3] = 0xFF; // A
            }

            var colors = AlbumColorExtractor.ExtractFromBgraPixels(pixels, 8, 8);

            Assert.NotNull(colors);
            Assert.True(colors.Color1.R > 0xC0, "Red channel must be high for gold.");
            Assert.True(colors.Color1.G > 0x80, "Green channel must be high for gold.");
            Assert.True(colors.Color1.B < 0x80, "Blue channel must be low for gold.");
        }

        [Fact]
        public void ExtractFromBgraPixels_PureDarkGrayscale_ReturnsSlateFallback()
        {
            // 8x8 image of pure dark gray (no hue)
            int pixelCount = 64;
            byte[] pixels = new byte[pixelCount * 4];
            for (int i = 0; i < pixelCount; i++)
            {
                int offset = i * 4;
                pixels[offset] = 0x20;     // B
                pixels[offset + 1] = 0x20; // G
                pixels[offset + 2] = 0x20; // R
                pixels[offset + 3] = 0xFF; // A
            }

            var colors = AlbumColorExtractor.ExtractFromBgraPixels(pixels, 8, 8);

            Assert.Equal(MusicThemeColors.SlateFallback, colors);
        }

        [Fact]
        public void Cache_StoresAndRetrievesKeyedResults()
        {
            AlbumColorExtractor.ClearCache();

            string testKey = "TestArtist|TestTrack";
            var colors1 = AlbumColorExtractor.ExtractColors(null, testKey);

            // Directly query with same key
            var colors2 = AlbumColorExtractor.ExtractColors(null, testKey);

            Assert.Equal(colors1, colors2);
        }
    }
}
