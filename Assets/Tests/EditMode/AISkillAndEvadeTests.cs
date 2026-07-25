using NUnit.Framework;
using UnityEngine;
using AcesOverTheLines.AI;

namespace AcesOverTheLines.AI.Tests
{
    // Phase 3 static helpers: skill-tier parameter scaling and the
    // head-on-merge predicate that drives the Engage → Evade entry.
    public class AISkillAndEvadeTests
    {
        // ---- Skill tiers ----

        [Test]
        public void SkillTier_VeteranIsIdentity()
        {
            // The harness and every existing scene rely on Veteran being a
            // byte-identical pass-through of the serialized defaults.
            var p = AIController.GetSkillTierParams(AIController.SkillTier.Veteran,
                decisionRateHz: 5f, entryConeDeg: 2f, holdConeDeg: 4.5f,
                maxFireRangeM: 250f, burstMinDuration: 0.4f);
            Assert.AreEqual(5f, p.DecisionRateHz, 1e-6f);
            Assert.AreEqual(2f, p.EntryConeDeg, 1e-6f);
            Assert.AreEqual(4.5f, p.HoldConeDeg, 1e-6f);
            Assert.AreEqual(250f, p.MaxFireRangeM, 1e-6f);
            Assert.AreEqual(0.4f, p.BurstMinDuration, 1e-6f);
        }

        [Test]
        public void SkillTier_RookieReactsSlowerAndFiresSloppier()
        {
            var vet = AIController.GetSkillTierParams(AIController.SkillTier.Veteran, 5f, 2f, 4.5f, 250f, 0.4f);
            var rk  = AIController.GetSkillTierParams(AIController.SkillTier.Rookie,  5f, 2f, 4.5f, 250f, 0.4f);
            Assert.Less(rk.DecisionRateHz, vet.DecisionRateHz);       // reaction lag
            Assert.Greater(rk.EntryConeDeg, vet.EntryConeDeg);        // fires at bad geometry
            Assert.Greater(rk.MaxFireRangeM, vet.MaxFireRangeM);      // sprays from too far
            Assert.Greater(rk.BurstMinDuration, vet.BurstMinDuration);// wastes ammo
        }

        [Test]
        public void SkillTier_AceReactsFasterAndHoldsFireForCloseSolutions()
        {
            var vet = AIController.GetSkillTierParams(AIController.SkillTier.Veteran, 5f, 2f, 4.5f, 250f, 0.4f);
            var ace = AIController.GetSkillTierParams(AIController.SkillTier.Ace,     5f, 2f, 4.5f, 250f, 0.4f);
            Assert.Greater(ace.DecisionRateHz, vet.DecisionRateHz);
            Assert.Less(ace.EntryConeDeg, vet.EntryConeDeg);          // firm solutions only
            Assert.Less(ace.MaxFireRangeM, vet.MaxFireRangeM);        // Boelcke Dictum #3
        }

        // ---- Effective climb floor (first-live-playtest fix) ----

        [Test]
        public void ClimbFloor_TargetAboveFloor_UsesAbsoluteFloor()
        {
            // Every harness scenario (targets at 1000m+) must see the
            // absolute floor unchanged.
            Assert.AreEqual(700f,
                AIController.EffectiveClimbFloor(700f, targetAltM: 1000f, belowTargetM: 150f, hardDeckM: 250f), 1e-4f);
            Assert.AreEqual(700f,
                AIController.EffectiveClimbFloor(700f, targetAltM: 1500f, belowTargetM: 150f, hardDeckM: 250f), 1e-4f);
        }

        [Test]
        public void ClimbFloor_LowTarget_FollowsTargetDown()
        {
            // Player at 500m (the scene spawn that exposed the bug): the
            // floor must drop below the target so pursuit can commit.
            float floor = AIController.EffectiveClimbFloor(700f, targetAltM: 500f, belowTargetM: 150f, hardDeckM: 250f);
            Assert.AreEqual(350f, floor, 1e-4f);
            Assert.Less(floor, 500f);
        }

        [Test]
        public void ClimbFloor_VeryLowTarget_ClampsToHardDeck()
        {
            Assert.AreEqual(250f,
                AIController.EffectiveClimbFloor(700f, targetAltM: 300f, belowTargetM: 150f, hardDeckM: 250f), 1e-4f);
            Assert.AreEqual(250f,
                AIController.EffectiveClimbFloor(700f, targetAltM: 50f, belowTargetM: 150f, hardDeckM: 250f), 1e-4f);
        }

        // ---- Effective descent floor (second-live-playtest fix) ----

        [Test]
        public void DescentFloor_NearTargetAltitude_UsesShallowFloor()
        {
            // Co-altitude and perch-band geometry (all five harness
            // scenarios, incl. the 60m perch) keep the -20 m/s floor.
            Assert.AreEqual(-20f, AIController.EffectiveDescentFloor(
                selfAltM: 1000f, targetAltM: 1000f, commitAboveM: 100f,
                shallowVy: -20f, steepVy: -45f), 1e-4f);
            Assert.AreEqual(-20f, AIController.EffectiveDescentFloor(
                selfAltM: 1060f, targetAltM: 1000f, commitAboveM: 100f,
                shallowVy: -20f, steepVy: -45f), 1e-4f);
            Assert.AreEqual(-20f, AIController.EffectiveDescentFloor(
                selfAltM: 900f, targetAltM: 1000f, commitAboveM: 100f,
                shallowVy: -20f, steepVy: -45f), 1e-4f);
        }

        [Test]
        public void DescentFloor_WellAboveTarget_AllowsCommittedDive()
        {
            // The live-playtest geometry: AI at 1000m diving on a player
            // at 500m must be allowed a real attacking dive.
            Assert.AreEqual(-45f, AIController.EffectiveDescentFloor(
                selfAltM: 1000f, targetAltM: 500f, commitAboveM: 100f,
                shallowVy: -20f, steepVy: -45f), 1e-4f);
        }

        // ---- Closing speed ----

        [Test]
        public void ClosingSpeed_HeadOn_SumsBothSpeeds()
        {
            // Self at origin flying +x at 50; target 300m ahead flying -x
            // at 40 → mutual closure 90 m/s.
            float closing = AIController.ComputeClosingSpeed(
                Vector3.zero, new Vector3(50f, 0f, 0f),
                new Vector3(300f, 0f, 0f), new Vector3(-40f, 0f, 0f));
            Assert.AreEqual(90f, closing, 1e-3f);
        }

        [Test]
        public void ClosingSpeed_TailChase_IsSpeedDifference()
        {
            float closing = AIController.ComputeClosingSpeed(
                Vector3.zero, new Vector3(50f, 0f, 0f),
                new Vector3(300f, 0f, 0f), new Vector3(40f, 0f, 0f));
            Assert.AreEqual(10f, closing, 1e-3f);
        }

        [Test]
        public void ClosingSpeed_Opening_IsNegative()
        {
            float closing = AIController.ComputeClosingSpeed(
                Vector3.zero, new Vector3(-50f, 0f, 0f),
                new Vector3(300f, 0f, 0f), new Vector3(40f, 0f, 0f));
            Assert.Less(closing, 0f);
        }

        // ---- Head-on merge predicate ----
        // ComputeAspectAngleDeg uses the GEOMETRIC convention pinned by
        // AIControllerTests.ComputeAspectAngleDeg_HeadOn_ReturnsZero:
        // 0° = self on the target's nose line (head-on), 180° = astern.

        [Test]
        public void HeadOnMerge_TrueOnlyForGenuineMerge()
        {
            Assert.IsTrue(AIController.IsHeadOnMerge(aspectDeg: 10f, rangeM: 300f, closingSpeedMs: 90f));
        }

        [TestCase(60f, 300f, 90f, TestName = "HeadOnMerge_OffTheNoseLine_False")]
        [TestCase(10f, 600f, 90f, TestName = "HeadOnMerge_TooFar_False")]
        [TestCase(170f, 300f, 25f, TestName = "HeadOnMerge_TailChase_False")]
        [TestCase(90f, 200f, 50f, TestName = "HeadOnMerge_BeamCrossing_False")]
        public void HeadOnMerge_NonMergeGeometry_False(float aspect, float range, float closing)
        {
            Assert.IsFalse(AIController.IsHeadOnMerge(aspect, range, closing));
        }

        [Test]
        public void HeadOnMerge_GeometricConventionSanity()
        {
            // End-to-end sanity: build a literal head-on geometry and check
            // that the aspect fed to IsHeadOnMerge lands in its trigger
            // band. Self ahead of the target, on its nose line, mutually
            // closing.
            Vector3 targetPos = Vector3.zero;
            Vector3 targetForward = new Vector3(1f, 0f, 0f);
            Vector3 selfPos = new Vector3(300f, 0f, 0f);          // on the nose line
            float aspect = AIController.ComputeAspectAngleDeg(targetForward, selfPos - targetPos);
            float closing = AIController.ComputeClosingSpeed(
                selfPos, new Vector3(-50f, 0f, 0f), targetPos, new Vector3(40f, 0f, 0f));
            Assert.IsTrue(AIController.IsHeadOnMerge(aspect, 300f, closing));
        }
    }
}
