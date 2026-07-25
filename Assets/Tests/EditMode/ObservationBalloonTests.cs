using NUnit.Framework;
using UnityEngine;
using AcesOverTheLines.Game;

namespace AcesOverTheLines.Flight.Tests
{
    // Damage-state contract of the balloon objective, driven through the
    // public idempotent Initialize() (same pattern as DroneTests — Awake
    // doesn't run on AddComponent in EditMode).
    public class ObservationBalloonTests
    {
        GameObject _go;
        ObservationBalloon _balloon;

        [SetUp]
        public void SetUp()
        {
            _go = new GameObject("BalloonUnderTest");
            _balloon = _go.AddComponent<ObservationBalloon>();
            _balloon.Initialize();
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(_go);
        }

        [Test]
        public void FreshBalloon_IsNotDestroyed()
        {
            Assert.IsFalse(_balloon.Destroyed);
            Assert.Greater(_balloon.Hp, 0.0);
        }

        [Test]
        public void PartialDamage_AppliesFullyWithoutDestroying()
        {
            double before = _balloon.Hp;
            var info = _balloon.TakeDamage(30.0);
            Assert.AreEqual(30.0, info.Applied, 1e-9);
            Assert.IsFalse(info.Destroyed);
            Assert.AreEqual(before - 30.0, _balloon.Hp, 1e-9);
        }

        [Test]
        public void OverkillDamage_ClampsToRemainingHpAndDestroysOnce()
        {
            double before = _balloon.Hp;
            var info = _balloon.TakeDamage(before + 500.0);
            Assert.AreEqual(before, info.Applied, 1e-9);
            Assert.IsTrue(info.Destroyed, "Destroyed flag fires on the transition hit");
            Assert.IsTrue(_balloon.Destroyed);

            // Further hits are inert and never re-report the transition.
            var again = _balloon.TakeDamage(50.0);
            Assert.AreEqual(0.0, again.Applied, 1e-9);
            Assert.IsFalse(again.Destroyed);
        }

        [Test]
        public void EnvelopeRelay_RoutesDamageToOwner()
        {
            // The bullet system resolves IDamageReceiver on the HIT
            // collider's GameObject — that's the envelope child, not the
            // balloon root. The relay must forward to the same state.
            var relay = _go.GetComponentInChildren<BalloonHitboxRelay>();
            Assert.IsNotNull(relay, "envelope child should carry the relay");
            double before = _balloon.Hp;
            var info = relay.TakeDamage(25.0);
            Assert.AreEqual(25.0, info.Applied, 1e-9);
            Assert.AreEqual(before - 25.0, _balloon.Hp, 1e-9);
            Assert.AreEqual("balloon_envelope", relay.ComponentName);
        }
    }
}
