using System.Linq;
using FireDetectionLayout.Core.Models;
using FireDetectionLayout.Core.Solver;
using Xunit;

namespace FireDetectionLayout.Tests
{
    public class DeviceSwapTests
    {
        [Fact]
        public void SwapOneMember_KeepsPositionAndUpdatesOnlyThatRole()
        {
            var profile = RuleProfile.CreateAs1670Default();
            profile.Layout.PlaceSpeakers = true;
            var snapshot = new SnapshotBuilder().AddRoom("01", "Office", 0, 0, 5000, 4000).Snapshot;
            var session = new LayoutSession(snapshot, profile);
            var detector = session.Plan.Devices.Single(d => d.Role.IsDetector());
            var speaker = session.Plan.Devices.Single(d => !d.Role.IsDetector());
            var point = new Point2D(detector.Location.X, detector.Location.Y);
            var pair = detector.PairId;
            Assert.NotNull(pair);
            Assert.True(session.SwapDeviceRole(detector.DeviceId, DeviceRole.HeatDetector));
            Assert.Equal(pair, detector.PairId);
            Assert.Equal(1, session.Plan.Summary.TotalHeatDetectors);
            Assert.True(session.SwapDeviceRole(detector.DeviceId, DeviceRole.EwisSpeaker));
            Assert.Equal(2, session.Plan.Devices.Count);
            Assert.Equal(0, detector.Location.DistanceTo(point));
            Assert.Null(detector.PairId);
            Assert.Null(speaker.PairId);
            Assert.Equal(2, session.Plan.Summary.TotalEwisSpeakers);
            Assert.False(speaker.IsManual);
            Assert.DoesNotContain(session.Plan.Compartments.Single().Notes, n => n.Contains("No valid detector"));

            var imported = new LayoutSession(snapshot, profile);
            imported.ImportDevices(session.Plan);
            Assert.All(imported.Plan.Devices, d => Assert.Equal(DeviceRole.EwisSpeaker, d.Role));
            Assert.True(session.SwapDeviceRole(detector.DeviceId, DeviceRole.SmokeDetector));
            Assert.Equal(1, session.Plan.Summary.TotalSmokeDetectors);
        }

        [Fact]
        public void MixedDetectors_VerifyEachDevicesActualReach()
        {
            var session = new LayoutSession(new SnapshotBuilder().AddRoom("01", "Office", 0, 0, 18000, 4000).Snapshot);
            var room = Assert.Single(session.Plan.Compartments);
            Assert.Equal(CompartmentStatus.Green, room.Status);
            Assert.Equal(2, room.ProposedDetectorCount);
            var devices = session.Plan.Devices.OrderBy(d => d.Location.X).ToArray();
            session.SwapDeviceRole(devices[0].DeviceId, DeviceRole.HeatDetector);
            Assert.Equal(DeviceRole.SmokeDetector, devices[1].Role);
            Assert.Equal(CompartmentStatus.Red, room.Status);
            Assert.Contains(room.Notes, n => n.Contains("coverage is incomplete"));
            session.SwapDeviceRole(devices[0].DeviceId, DeviceRole.SmokeDetector);
            Assert.Equal(CompartmentStatus.Green, room.Status);
        }
    }
}
