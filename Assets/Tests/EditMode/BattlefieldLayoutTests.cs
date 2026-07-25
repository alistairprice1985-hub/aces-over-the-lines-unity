using NUnit.Framework;
using AcesOverTheLines.Game;

namespace AcesOverTheLines.Flight.Tests
{
    // Pins the deterministic layout maths behind BattlefieldBuilder. The
    // GameObject construction itself is PlayMode territory; these ensure
    // two machines (or two runs) generate the identical front.
    public class BattlefieldLayoutTests
    {
        [Test]
        public void TrenchSegments_SameSeed_IdenticalLayout()
        {
            var a = BattlefieldBuilder.TrenchSegments(123, 4000f, 180f);
            var b = BattlefieldBuilder.TrenchSegments(123, 4000f, 180f);
            Assert.AreEqual(a.Count, b.Count);
            for (int i = 0; i < a.Count; i++) Assert.AreEqual(a[i], b[i]);
        }

        [Test]
        public void TrenchSegments_StayWithinExtentAndNearBaseline()
        {
            var segments = BattlefieldBuilder.TrenchSegments(7, 4000f, 180f);
            Assert.Greater(segments.Count, 50);   // a real front, not a stub
            foreach (var seg in segments)
            {
                // seg = (centreX, length, z)
                Assert.LessOrEqual(seg.x + seg.y * 0.5f, 4000f + 1e-3f);
                Assert.GreaterOrEqual(seg.x - seg.y * 0.5f, -4000f - 1e-3f);
                Assert.LessOrEqual(UnityEngine.Mathf.Abs(seg.z - 180f), 12f + 1e-3f);
            }
        }

        [Test]
        public void CraterLayout_AllCratersInsideNoMansLand()
        {
            var craters = BattlefieldBuilder.CraterLayout(1916, 70, 4000f, 180f);
            Assert.AreEqual(70, craters.Count);
            foreach (var c in craters)
            {
                // c = (x, diameter, z)
                Assert.LessOrEqual(UnityEngine.Mathf.Abs(c.x), 4000f);
                Assert.Less(UnityEngine.Mathf.Abs(c.z), 180f);   // strictly between the front trenches
                Assert.GreaterOrEqual(c.y, 8f);
                Assert.LessOrEqual(c.y, 24f);
            }
        }

        [Test]
        public void CraterLayout_DifferentSeeds_DifferentFields()
        {
            var a = BattlefieldBuilder.CraterLayout(1, 20, 4000f, 180f);
            var b = BattlefieldBuilder.CraterLayout(2, 20, 4000f, 180f);
            bool anyDifferent = false;
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i] != b[i]) { anyDifferent = true; break; }
            }
            Assert.IsTrue(anyDifferent);
        }
    }
}
