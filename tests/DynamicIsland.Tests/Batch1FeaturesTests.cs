using System;
using System.IO;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class Batch1FeaturesTests : IDisposable
    {
        private readonly string _tempDir;

        public Batch1FeaturesTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"lara_batch1_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void FocusTimerService_PersistsAcrossRestarts_AndSupportsListAndCancel()
        {
            string file = Path.Combine(_tempDir, "reminders.json");
            var svc1 = new FocusTimerService(file);
            svc1.StartTimer(TimeSpan.FromMinutes(20), "drink water");

            // Simulate app restart with a fresh instance reading the same file
            var svc2 = new FocusTimerService(file);
            var list = svc2.ListReminders();
            Assert.Single(list);
            Assert.Equal("drink water", list[0].Label);

            Assert.True(svc2.CancelTimer("drink water"));
            var afterCancel = new FocusTimerService(file).ListReminders();
            Assert.Empty(afterCancel);
        }

        [Fact]
        public void GreetingPolicy_ShowsOncePerMorningAfternoonEvening()
        {
            var morning = new DateTime(2026, 12, 31, 9, 0, 0);
            Assert.True(GreetingPolicy.TryGetGreeting(morning, "", out var g1, out var k1));
            Assert.Equal("Good morning", g1);
            Assert.False(GreetingPolicy.TryGetGreeting(morning.AddHours(1), k1, out _, out _));

            var afternoon = new DateTime(2026, 12, 31, 14, 0, 0);
            Assert.True(GreetingPolicy.TryGetGreeting(afternoon, k1, out var g2, out var k2));
            Assert.Equal("Good afternoon", g2);
            Assert.False(GreetingPolicy.TryGetGreeting(afternoon.AddHours(1), k2, out _, out _));

            var evening = new DateTime(2026, 12, 31, 20, 0, 0);
            Assert.True(GreetingPolicy.TryGetGreeting(evening, k2, out var g3, out var k3));
            Assert.Equal("Good evening", g3);
            Assert.False(GreetingPolicy.TryGetGreeting(evening.AddHours(1), k3, out _, out _));
        }

        [Theory]
        [InlineData("Unconfirmed 1234.crdownload", true)]
        [InlineData("movie.mp4.part", true)]
        [InlineData("setup.tmp", true)]
        [InlineData("archive.opdownload", true)]
        [InlineData("installer.exe", false)]
        [InlineData("report.pdf", false)]
        [InlineData("notes.zip", false)]
        public void DownloadMonitor_IgnoresPartialFiles_AcceptsCompletedFiles(string fileName, bool expectedPartial)
        {
            Assert.Equal(expectedPartial, SystemAlertMonitorService.IsPartialDownloadFile(fileName));
        }

        [Fact]
        public void BatteryAlert_TriggersOnceAtOrBelow30Percent_ResetsWhenPluggedIn()
        {
            bool alerted = false;

            Assert.False(SystemAlertMonitorService.ShouldTriggerBatteryAlert(isOnBattery: true, percent: 31, ref alerted));
            Assert.True(SystemAlertMonitorService.ShouldTriggerBatteryAlert(isOnBattery: true, percent: 30, ref alerted));
            Assert.False(SystemAlertMonitorService.ShouldTriggerBatteryAlert(isOnBattery: true, percent: 28, ref alerted));

            // Plugging in resets the cycle
            Assert.False(SystemAlertMonitorService.ShouldTriggerBatteryAlert(isOnBattery: false, percent: 28, ref alerted));
            Assert.False(alerted);

            // Unplugging again at <=30% alerts once more
            Assert.True(SystemAlertMonitorService.ShouldTriggerBatteryAlert(isOnBattery: true, percent: 29, ref alerted));
        }

        [Fact]
        public void TryStartTimer_DoesNotReplaceExistingWithoutConfirmation()
        {
            string file = Path.Combine(_tempDir, "replace_test.json");
            var svc = new FocusTimerService(file);

            Assert.True(svc.TryStartTimer(TimeSpan.FromMinutes(10), "tea", replaceExisting: false, out var first, out _));
            Assert.Equal("10:00", first.FormattedRemaining);

            // Second timer without replace=true must be rejected and return existing
            Assert.False(svc.TryStartTimer(TimeSpan.FromMinutes(5), "stretch", replaceExisting: false, out _, out var existing));
            Assert.NotNull(existing);
            Assert.Equal("tea", existing!.Label);

            // With replace=true it replaces cleanly
            Assert.True(svc.TryStartTimer(TimeSpan.FromMinutes(5), "stretch", replaceExisting: true, out var replaced, out _));
            Assert.Equal("stretch", replaced.Label);
            Assert.Single(svc.ListReminders());
        }

        [Fact]
        public void FocusTimerSnapshot_FormatsSecondsMinutesAndHoursCorrectly()
        {
            string file = Path.Combine(_tempDir, "format_test.json");
            var svc = new FocusTimerService(file);

            var s1 = svc.StartTimer(TimeSpan.FromSeconds(10), "s");
            Assert.Equal("00:10", s1.FormattedRemaining);

            var s2 = svc.StartTimer(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59), "m");
            Assert.Equal("04:59", s2.FormattedRemaining);

            var s3 = svc.StartTimer(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(20), "h");
            Assert.Equal("1:20:00", s3.FormattedRemaining);
            Assert.True(s3.Progress > 0.9);
        }
    }
}
