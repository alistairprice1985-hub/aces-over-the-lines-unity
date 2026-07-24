using NUnit.Framework;
using AcesOverTheLines.Audio;

namespace AcesOverTheLines.Flight.Tests
{
    // Pins the pure throttle→pitch/volume and airspeed→wind mappings that
    // AircraftAudio drives its AudioSources with. Clip synthesis and the
    // AudioSource plumbing are PlayMode territory.
    public class AircraftAudioTests
    {
        [Test]
        public void EnginePitch_IdleToFullThrottle_RisesMonotonically()
        {
            Assert.AreEqual(0.75f, AircraftAudio.EnginePitch(0f), 1e-5f);
            Assert.AreEqual(1.25f, AircraftAudio.EnginePitch(1f), 1e-5f);
            Assert.Less(AircraftAudio.EnginePitch(0.3f), AircraftAudio.EnginePitch(0.7f));
        }

        [Test]
        public void EnginePitch_ClampsOutOfRangeThrottle()
        {
            Assert.AreEqual(AircraftAudio.EnginePitch(0f), AircraftAudio.EnginePitch(-1f), 1e-5f);
            Assert.AreEqual(AircraftAudio.EnginePitch(1f), AircraftAudio.EnginePitch(2f), 1e-5f);
        }

        [Test]
        public void EngineVolume_NeverSilentWhileRunning()
        {
            // An idling rotary is loud — zero throttle must not mean zero
            // volume; the engine-dead fade is handled separately.
            Assert.Greater(AircraftAudio.EngineVolume01(0f), 0.2f);
            Assert.AreEqual(1f, AircraftAudio.EngineVolume01(1f), 1e-5f);
        }

        [Test]
        public void WindVolume_SilentNearStall_FullInDive()
        {
            Assert.AreEqual(0f, AircraftAudio.WindVolume01(10f), 1e-5f);
            Assert.AreEqual(0f, AircraftAudio.WindVolume01(15f), 1e-5f);
            Assert.AreEqual(1f, AircraftAudio.WindVolume01(85f), 1e-5f);
            Assert.AreEqual(1f, AircraftAudio.WindVolume01(120f), 1e-5f);
        }

        [Test]
        public void WindVolume_CruiseSitsMidRange()
        {
            // ~50 m/s cruise should be clearly audible but not maxed, so
            // both accelerating and slowing remain audible as change.
            float cruise = AircraftAudio.WindVolume01(50f);
            Assert.Greater(cruise, 0.3f);
            Assert.Less(cruise, 0.8f);
        }

        [Test]
        public void WindPitch_RisesWithSpeedAndClamps()
        {
            Assert.Less(AircraftAudio.WindPitch(30f), AircraftAudio.WindPitch(90f));
            Assert.AreEqual(AircraftAudio.WindPitch(120f), AircraftAudio.WindPitch(200f), 1e-5f);
        }
    }
}
