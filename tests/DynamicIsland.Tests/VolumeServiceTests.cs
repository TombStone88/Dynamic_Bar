using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class VolumeServiceTests
    {
        [Fact]
        public void VolumeService_InitializesGracefully()
        {
            using var service = new VolumeService();
            // Should not throw even in test runners without audio hardware
            int vol = service.GetVolume();
            Assert.InRange(vol, 0, 100);
        }

        [Fact]
        public void VolumeService_StepVolume_ClampsBetween0And100()
        {
            using var service = new VolumeService();

            // Set to 50
            service.SetVolume(50);
            int stepUp = service.StepVolume(10);
            Assert.InRange(stepUp, 0, 100);

            // Large overshoot
            service.SetVolume(150);
            int clampedHigh = service.GetVolume();
            Assert.InRange(clampedHigh, 0, 100);

            // Large undershoot
            service.SetVolume(-50);
            int clampedLow = service.GetVolume();
            Assert.InRange(clampedLow, 0, 100);
        }
    }
}
