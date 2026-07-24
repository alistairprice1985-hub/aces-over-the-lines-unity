using NUnit.Framework;
using AcesOverTheLines.Game;

namespace AcesOverTheLines.Flight.Tests
{
    // Pure-logic tests for the GameManager outcome resolution. The
    // MonoBehaviour plumbing (ground-contact polling, wreck freeze, input
    // lockout, scene reload) is exercised in PlayMode; these pin the
    // decision rules it feeds.
    public class GameManagerTests
    {
        // ---- IsDowned ----

        [Test]
        public void IsDowned_HealthyAircraft_IsNotDown()
        {
            Assert.IsFalse(GameManager.IsDowned(
                crashed: false, pilotOut: false, bothWingsOut: false,
                engineOut: false, engineOutCounts: true));
        }

        [TestCase(true, false, false, false)]
        [TestCase(false, true, false, false)]
        [TestCase(false, false, true, false)]
        public void IsDowned_CrashPilotOrWings_DownRegardlessOfEngineRule(
            bool crashed, bool pilotOut, bool bothWingsOut, bool engineOut)
        {
            Assert.IsTrue(GameManager.IsDowned(crashed, pilotOut, bothWingsOut, engineOut, engineOutCounts: false));
            Assert.IsTrue(GameManager.IsDowned(crashed, pilotOut, bothWingsOut, engineOut, engineOutCounts: true));
        }

        [Test]
        public void IsDowned_EngineOut_OnlyCountsForTheEnemyRule()
        {
            // Player rule: an engine-out aircraft keeps gliding.
            Assert.IsFalse(GameManager.IsDowned(
                crashed: false, pilotOut: false, bothWingsOut: false,
                engineOut: true, engineOutCounts: false));
            // Enemy rule: engine-out is "driven down" — a credited victory.
            Assert.IsTrue(GameManager.IsDowned(
                crashed: false, pilotOut: false, bothWingsOut: false,
                engineOut: true, engineOutCounts: true));
        }

        // ---- ResolveOutcome ----

        [Test]
        public void ResolveOutcome_NobodyDown_Undecided()
        {
            Assert.AreEqual(GameManager.Outcome.Undecided, GameManager.ResolveOutcome(false, false));
        }

        [Test]
        public void ResolveOutcome_EnemyDown_Victory()
        {
            Assert.AreEqual(GameManager.Outcome.Victory, GameManager.ResolveOutcome(false, true));
        }

        [Test]
        public void ResolveOutcome_PlayerDown_Defeat()
        {
            Assert.AreEqual(GameManager.Outcome.Defeat, GameManager.ResolveOutcome(true, false));
        }

        [Test]
        public void ResolveOutcome_BothDownSameTick_Draw()
        {
            Assert.AreEqual(GameManager.Outcome.Draw, GameManager.ResolveOutcome(true, true));
        }

        // ---- DownReason ----

        [Test]
        public void DownReason_PrefersRootCauseOverCrash()
        {
            // A pilot kill or wing loss usually precedes the crash that
            // follows it — the banner should report the cause, not the
            // terminal symptom.
            Assert.AreEqual("pilot killed",
                GameManager.DownReason(crashed: true, pilotOut: true, bothWingsOut: false, engineOut: false));
            Assert.AreEqual("wings sheared off",
                GameManager.DownReason(crashed: true, pilotOut: false, bothWingsOut: true, engineOut: true));
        }

        [Test]
        public void DownReason_PlainCrash_ReportsCrash()
        {
            Assert.AreEqual("crashed",
                GameManager.DownReason(crashed: true, pilotOut: false, bothWingsOut: false, engineOut: false));
        }

        [Test]
        public void DownReason_EngineOnly_ReportsEngine()
        {
            Assert.AreEqual("engine destroyed",
                GameManager.DownReason(crashed: false, pilotOut: false, bothWingsOut: false, engineOut: true));
        }
    }
}
