using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Holds the dynamic theme colors for the expanded music deck and ambient halo.
    /// Supports a rich multi-color palette (primary, secondary complementary, deep ambient, and tertiary accent).
    /// </summary>
    public record MusicThemeColors(Color Color1, Color Color2, Color DeepColor, Color? Color3 = null)
    {
        public Color TertiaryColor => Color3 ?? Color2;

        /// <summary>
        /// Neutral Obsidian fallback when no artwork or no music is playing.
        /// </summary>
        public static MusicThemeColors DefaultFallback => new(
            Color.FromRgb(0x40, 0x44, 0x54),
            Color.FromRgb(0x60, 0x66, 0x7E),
            Color.FromRgb(0x12, 0x13, 0x1A),
            Color.FromRgb(0x28, 0x2A, 0x36)
        );

        /// <summary>
        /// Dark slate fallback for monochromatic or grayscale album art.
        /// </summary>
        public static MusicThemeColors SlateFallback => new(
            Color.FromRgb(0x64, 0x74, 0x8B),
            Color.FromRgb(0x94, 0xA3, 0xB8),
            Color.FromRgb(0x0F, 0x17, 0x2A),
            Color.FromRgb(0x33, 0x41, 0x55)
        );
    }

    /// <summary>
    /// Extracts dominant vibrant colors from album artwork using HSL quantization.
    /// Results are cached by track/artist key to prevent redundant processing.
    /// </summary>
    public static class AlbumColorExtractor
    {
        private static readonly ConcurrentDictionary<string, MusicThemeColors> Cache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Extracts theme colors from the given bitmap or cache.
        /// </summary>
        public static MusicThemeColors ExtractColors(BitmapSource? bitmap, string? key = null)
        {
            if (!string.IsNullOrEmpty(key) && Cache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            if (bitmap == null || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
            {
                return MusicThemeColors.DefaultFallback;
            }

            try
            {
                // Downscale to 32x32 for sub-millisecond quantization
                int targetW = Math.Min(32, bitmap.PixelWidth);
                int targetH = Math.Min(32, bitmap.PixelHeight);

                var scaleTransform = new ScaleTransform(
                    (double)targetW / bitmap.PixelWidth,
                    (double)targetH / bitmap.PixelHeight);

                var transformed = new TransformedBitmap(bitmap, scaleTransform);
                var formatted = new FormatConvertedBitmap(transformed, PixelFormats.Bgra32, null, 0);

                int w = formatted.PixelWidth;
                int h = formatted.PixelHeight;
                int stride = w * 4;
                byte[] pixels = new byte[stride * h];
                formatted.CopyPixels(pixels, stride, 0);

                var colors = ExtractFromBgraPixels(pixels, w, h);

                if (!string.IsNullOrEmpty(key))
                {
                    Cache[key] = colors;
                }

                return colors;
            }
            catch
            {
                return MusicThemeColors.DefaultFallback;
            }
        }

        /// <summary>
        /// Pure algorithm extracting vibrant theme colors from raw BGRA pixel bytes.
        /// Supports a wide variety of hues (golds, emeralds, teals, cyans, violets, magentas, corals)
        /// with harmonic complementary and triadic color pairings.
        /// </summary>
        public static MusicThemeColors ExtractFromBgraPixels(byte[] pixels, int width, int height)
        {
            if (pixels == null || pixels.Length < 4)
            {
                return MusicThemeColors.DefaultFallback;
            }

            const int numBuckets = 24; // 15 degrees per bucket for fine-grained hue resolution
            var bucketScores = new double[numBuckets];
            var bucketHues = new List<double>[numBuckets];
            var bucketSats = new List<double>[numBuckets];
            var bucketLights = new List<double>[numBuckets];

            for (int i = 0; i < numBuckets; i++)
            {
                bucketHues[i] = new List<double>();
                bucketSats[i] = new List<double>();
                bucketLights[i] = new List<double>();
            }

            int totalPixels = Math.Min(width * height, pixels.Length / 4);
            int vibrantPixelCount = 0;

            for (int i = 0; i < totalPixels; i++)
            {
                int offset = i * 4;
                byte b = pixels[offset];
                byte g = pixels[offset + 1];
                byte r = pixels[offset + 2];
                byte a = pixels[offset + 3];

                if (a < 128) continue; // Skip transparent pixels

                var (h, s, l) = RgbToHsl(r, g, b);

                // Allow broader range of lightness and saturation so yellow/lime/gold/teal are never ignored
                if (l < 0.08 || l > 0.94 || s < 0.14)
                {
                    continue;
                }

                // Perceptual vibrancy: strongly reward saturation, gracefully support lighter hues (yellow, gold, lime)
                double satWeight = Math.Pow(s, 1.25);
                double lightDistance = Math.Abs(l - 0.52);
                double lightWeight = Math.Max(0.20, 1.0 - (lightDistance * 1.5));
                double vibrancy = satWeight * lightWeight;
                if (vibrancy <= 0) continue;

                int bucket = (int)(h / (360.0 / numBuckets)) % numBuckets;
                bucketScores[bucket] += vibrancy;
                bucketHues[bucket].Add(h);
                bucketSats[bucket].Add(s);
                bucketLights[bucket].Add(l);
                vibrantPixelCount++;
            }

            // If no vibrant colors found, return elegant slate palette
            if (vibrantPixelCount < 4)
            {
                return MusicThemeColors.SlateFallback;
            }

            // 1. Primary Vibrant Color (highest scoring hue bucket)
            int bestBucket = 0;
            double bestScore = -1;
            for (int i = 0; i < numBuckets; i++)
            {
                if (bucketScores[i] > bestScore)
                {
                    bestScore = bucketScores[i];
                    bestBucket = i;
                }
            }

            double h1 = bucketHues[bestBucket].Average();
            double s1 = Math.Clamp(bucketSats[bestBucket].Average() * 1.15, 0.55, 0.95);
            double l1 = Math.Clamp(bucketLights[bestBucket].Average(), 0.42, 0.65);
            Color c1 = HslToRgb(h1, s1, l1);

            // 2. Secondary Harmonic / Complementary Color
            // Look for a secondary vibrant peak with distinct hue (|h2 - h1| >= 30 deg)
            int secondBucket = -1;
            double secondScore = -1;
            for (int i = 0; i < numBuckets; i++)
            {
                if (i == bestBucket || bucketScores[i] <= 0) continue;

                double diff = Math.Abs(i - bestBucket);
                if (diff > numBuckets / 2) diff = numBuckets - diff;
                double degDiff = diff * (360.0 / numBuckets);

                if (degDiff >= 30 && bucketScores[i] > secondScore)
                {
                    secondScore = bucketScores[i];
                    secondBucket = i;
                }
            }

            Color c2;
            double h2;
            if (secondBucket >= 0 && bucketHues[secondBucket].Count > 0)
            {
                h2 = bucketHues[secondBucket].Average();
                double s2 = Math.Clamp(bucketSats[secondBucket].Average() * 1.05, 0.50, 0.90);
                double l2 = Math.Clamp(bucketLights[secondBucket].Average() + 0.08, 0.55, 0.82);
                c2 = HslToRgb(h2, s2, l2);
            }
            else
            {
                // Harmonious complementary/split-complementary highlight if single-hue artwork
                h2 = (h1 + 150.0) % 360.0;
                double s2 = Math.Clamp(s1 * 0.85, 0.45, 0.85);
                double l2 = 0.72;
                c2 = HslToRgb(h2, s2, l2);
            }

            // 3. Tertiary Accent Color for multi-colored depth
            int thirdBucket = -1;
            double thirdScore = -1;
            for (int i = 0; i < numBuckets; i++)
            {
                if (i == bestBucket || i == secondBucket || bucketScores[i] <= 0) continue;

                double diff1 = Math.Abs(i - bestBucket);
                if (diff1 > numBuckets / 2) diff1 = numBuckets - diff1;
                double degDiff1 = diff1 * (360.0 / numBuckets);

                double diff2 = Math.Abs(i - (secondBucket >= 0 ? secondBucket : bestBucket));
                if (diff2 > numBuckets / 2) diff2 = numBuckets - diff2;
                double degDiff2 = diff2 * (360.0 / numBuckets);

                if (degDiff1 >= 25 && degDiff2 >= 25 && bucketScores[i] > thirdScore)
                {
                    thirdScore = bucketScores[i];
                    thirdBucket = i;
                }
            }

            Color c3;
            if (thirdBucket >= 0 && bucketHues[thirdBucket].Count > 0)
            {
                double h3 = bucketHues[thirdBucket].Average();
                double s3 = Math.Clamp(bucketSats[thirdBucket].Average(), 0.40, 0.85);
                double l3 = Math.Clamp(bucketLights[thirdBucket].Average(), 0.45, 0.75);
                c3 = HslToRgb(h3, s3, l3);
            }
            else
            {
                double h3 = (h1 + 45.0) % 360.0;
                c3 = HslToRgb(h3, s1 * 0.70, 0.62);
            }

            // 4. Deep Atmospheric Background derived from the primary/secondary hue
            double sDeep = Math.Clamp(s1 * 0.75, 0.40, 0.80);
            double lDeep = 0.12; // Rich dark shade (matte obsidian tint)
            Color cDeep = HslToRgb(h1, sDeep, lDeep);

            return new MusicThemeColors(c1, c2, cDeep, c3);
        }

        public static (double H, double S, double L) RgbToHsl(byte r, byte g, byte b)
        {
            double rNorm = r / 255.0;
            double gNorm = g / 255.0;
            double bNorm = b / 255.0;

            double max = Math.Max(rNorm, Math.Max(gNorm, bNorm));
            double min = Math.Min(rNorm, Math.Min(gNorm, bNorm));
            double delta = max - min;

            double l = (max + min) / 2.0;
            double h = 0.0;
            double s = 0.0;

            if (delta > 0.00001)
            {
                s = l > 0.5 ? delta / (2.0 - max - min) : delta / (max + min);

                if (Math.Abs(max - rNorm) < 0.00001)
                {
                    h = (gNorm - bNorm) / delta + (gNorm < bNorm ? 6.0 : 0.0);
                }
                else if (Math.Abs(max - gNorm) < 0.00001)
                {
                    h = (bNorm - rNorm) / delta + 2.0;
                }
                else
                {
                    h = (rNorm - gNorm) / delta + 4.0;
                }

                h *= 60.0;
            }

            return (h, s, l);
        }

        public static Color HslToRgb(double h, double s, double l)
        {
            h = (h % 360.0 + 360.0) % 360.0;
            s = Math.Clamp(s, 0.0, 1.0);
            l = Math.Clamp(l, 0.0, 1.0);

            double r, g, b;

            if (s < 0.00001)
            {
                r = g = b = l;
            }
            else
            {
                double q = l < 0.5 ? l * (1.0 + s) : l + s - (l * s);
                double p = 2.0 * l - q;
                double hNorm = h / 360.0;

                r = HueToRgb(p, q, hNorm + 1.0 / 3.0);
                g = HueToRgb(p, q, hNorm);
                b = HueToRgb(p, q, hNorm - 1.0 / 3.0);
            }

            return Color.FromRgb(
                (byte)Math.Clamp((int)Math.Round(r * 255.0), 0, 255),
                (byte)Math.Clamp((int)Math.Round(g * 255.0), 0, 255),
                (byte)Math.Clamp((int)Math.Round(b * 255.0), 0, 255)
            );
        }

        private static double HueToRgb(double p, double q, double t)
        {
            if (t < 0.0) t += 1.0;
            if (t > 1.0) t -= 1.0;
            if (t < 1.0 / 6.0) return p + (q - p) * 6.0 * t;
            if (t < 1.0 / 2.0) return q;
            if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
            return p;
        }

        /// <summary>
        /// Clears the in-memory color cache.
        /// </summary>
        public static void ClearCache() => Cache.Clear();
    }
}
