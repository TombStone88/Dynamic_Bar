using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DynamicIsland.App.Controls;
using DynamicIsland.App.Models;
using Xunit;

namespace DynamicIsland.Tests
{
    public class VisualClippingTests
    {
        private static readonly object Lock = new();

        private static void RunInSta(Action action)
        {
            Exception? caught = null;
            var thread = new Thread(() =>
            {
                try
                {
                    lock (Lock)
                    {
                        if (Application.Current == null)
                        {
                            new Application();
                        }

                        // Ensure brushes needed by controls exist in test runner application resources
                        if (Application.Current != null && !Application.Current.Resources.Contains("SpotifyGreenBrush"))
                        {
                            Application.Current.Resources["SpotifyGreenBrush"] = new SolidColorBrush(Color.FromRgb(0x1D, 0xB9, 0x54));
                            Application.Current.Resources["PrimaryTextBrush"] = new SolidColorBrush(Color.FromRgb(0xF0, 0xF0, 0xF0));
                            Application.Current.Resources["SecondaryTextBrush"] = new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93));
                            Application.Current.Resources["MutedDividerBrush"] = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
                            Application.Current.Resources["TransportButtonStyle"] = new Style(typeof(Button));
                        }
                    }

                    action();
                }
                catch (Exception ex)
                {
                    caught = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (caught != null)
            {
                throw new AggregateException(caught);
            }
        }

        [Fact]
        public void RestingPill_HasStrictCapsuleClip()
        {
            RunInSta(() =>
            {
                var pill = new RestingPill();
                Assert.NotNull(pill.Clip);

                var rectGeom = Assert.IsType<RectangleGeometry>(pill.Clip);
                Assert.Equal(168, rectGeom.Rect.Width);
                Assert.Equal(36, rectGeom.Rect.Height);
                Assert.Equal(18, rectGeom.RadiusX);
                Assert.Equal(18, rectGeom.RadiusY);
            });
        }

        [Fact]
        public void MusicDeck_HasStrictDeckClip()
        {
            RunInSta(() =>
            {
                var deck = new MusicDeck();
                Assert.NotNull(deck.Clip);

                var rectGeom = Assert.IsType<RectangleGeometry>(deck.Clip);
                Assert.Equal(360, rectGeom.Rect.Width);
                Assert.Equal(180, rectGeom.Rect.Height);
                Assert.Equal(28, rectGeom.RadiusX);
                Assert.Equal(28, rectGeom.RadiusY);
            });
        }

        [Fact]
        public void CalendarDeck_HasStrictDeckClip()
        {
            RunInSta(() =>
            {
                var calendar = new CalendarDeck();
                Assert.NotNull(calendar.Clip);

                var rectGeom = Assert.IsType<RectangleGeometry>(calendar.Clip);
                Assert.Equal(360, rectGeom.Rect.Width);
                Assert.Equal(180, rectGeom.Rect.Height);
                Assert.Equal(28, rectGeom.RadiusX);
                Assert.Equal(28, rectGeom.RadiusY);
            });
        }

        [Fact]
        public void MusicDeck_LavaAnimationLifecycle_ExecutesCleanly()
        {
            RunInSta(() =>
            {
                var deck = new MusicDeck();
                deck.StartLavaAnimations();
                deck.StopLavaAnimations();
            });
        }
    }
}
