using NUnit.Framework;
using AcesOverTheLines.AI;

namespace AcesOverTheLines.AI.Tests
{
    // Anti-windup clamp on FlightStabilizer.Pid — the integral's output
    // contribution (Ki * integral) is capped so a long saturated segment
    // unwinds promptly after the error changes sign.
    public class PidAntiWindupTests
    {
        [Test]
        public void IntegralContribution_ClampsAtLimit()
        {
            var pid = new FlightStabilizer.Pid(0.0, 0.01, 0.0) { IntegralContributionLimit = 1.0 };
            // Error 40 for 10 simulated seconds — unclamped integral would
            // be 400 (contribution 4.0). Kp = Kd = 0 isolates the term.
            double output = 0;
            for (int i = 0; i < 1000; i++) output = pid.Update(40.0, 0.01);
            Assert.AreEqual(1.0, output, 1e-6);
        }

        [Test]
        public void IntegralContribution_ClampsSymmetricallyNegative()
        {
            var pid = new FlightStabilizer.Pid(0.0, 0.01, 0.0) { IntegralContributionLimit = 1.0 };
            double output = 0;
            for (int i = 0; i < 1000; i++) output = pid.Update(-40.0, 0.01);
            Assert.AreEqual(-1.0, output, 1e-6);
        }

        [Test]
        public void ClampedIntegral_UnwindsPromptlyAfterSignFlip()
        {
            var pid = new FlightStabilizer.Pid(0.0, 0.01, 0.0) { IntegralContributionLimit = 1.0 };
            for (int i = 0; i < 1000; i++) pid.Update(40.0, 0.01);      // wind to the cap
            // With the integral capped at 100 (contribution 1.0), an
            // opposing error of -40 drains it in 2.5 s. Unclamped it held
            // 400 and would have taken 10 s.
            double output = 1.0;
            int ticks = 0;
            while (output > 0.0 && ticks < 1000)
            {
                output = pid.Update(-40.0, 0.01);
                ticks++;
            }
            Assert.Less(ticks * 0.01, 3.0, "clamped integral should drain in ~2.5s");
        }

        [Test]
        public void DefaultLimit_IsDisabled()
        {
            // No limit set — behaviour must match the pre-clamp Pid.
            var pid = new FlightStabilizer.Pid(0.0, 0.01, 0.0);
            double output = 0;
            for (int i = 0; i < 1000; i++) output = pid.Update(40.0, 0.01);
            Assert.AreEqual(4.0, output, 1e-3);
        }
    }
}
