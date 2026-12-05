#!/usr/bin/env python3
"""Mutation tests for check_repo.py: break the repo one way at a time in a
scratch copy and confirm the check goes red.  python3 tools/test_check_repo.py
"""
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_repo  # noqa: E402

ROOT = Path(__file__).resolve().parent.parent
AI = "Assets/Scripts/AI/AIController.cs"
AC = "Assets/Scripts/Flight/AircraftController.cs"
SCENE = "Assets/Scenes/SampleScene.unity"


class Mutations(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp())
        shutil.copytree(ROOT / "Assets", self.tmp / "Assets",
                        ignore=shutil.ignore_patterns("*.glb", "*.png", "Models"))

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def edit(self, rel, old, new, count=-1):
        path = self.tmp / rel
        text = path.read_text(encoding="utf-8-sig")
        self.assertIn(old, text, f"mutation anchor missing in {rel}: {old!r}")
        path.write_text(text.replace(old, new, count), encoding="utf-8")

    def errors(self):
        return check_repo.run(self.tmp)[0]

    def assertFlags(self, needle):
        errs = self.errors()
        self.assertTrue(any(needle in e for e in errs), f"expected an error mentioning {needle!r}, got {errs}")

    def test_clean_repo_passes(self):
        self.assertEqual(self.errors(), [])

    def test_renamed_private_field_reflected_by_harness(self):
        self.edit(AC, "initialSpeedMs", "initialAirspeedMs")
        self.assertFlags("AircraftController.initialSpeedMs")

    def test_renamed_diag_field_reflected_by_harness(self):
        self.edit(AI, "_diagPursuitMode", "_diagMode")
        self.assertFlags("AIController._diagPursuitMode")

    def test_renamed_lifecycle_method(self):
        self.edit(AC, "void FixedUpdate()", "void Tick()")
        self.assertFlags("AircraftController.FixedUpdate")

    def test_code_default_changed_without_scene(self):
        self.edit(AI, "float climbAirspeedMs     = 60f", "float climbAirspeedMs     = 50f")
        self.assertFlags("AIController.climbAirspeedMs")

    def test_scene_changed_without_code_default(self):
        self.edit(SCENE, "  engageAirspeedMs: 55", "  engageAirspeedMs: 65")
        self.assertFlags("AIController.engageAirspeedMs")

    def test_engage_bank_clamp_past_recover_trigger(self):
        self.edit(AI, "engageBankClampRad  = 0.7f", "engageBankClampRad  = 1.13f")
        self.edit(SCENE, "  engageBankClampRad: 0.7", "  engageBankClampRad: 1.13")
        self.assertFlags("engageBankClampRad=1.13 is not inside recoverBankTriggerRad")

    def test_engage_pitch_clamp_past_recover_trigger(self):
        self.edit(AI, "engagePitchClampRad = 0.50f", "engagePitchClampRad = 0.80f")
        self.edit(SCENE, "  engagePitchClampRad: 0.5", "  engagePitchClampRad: 0.8")
        self.assertFlags("engagePitchClampRad=0.8 is not inside recoverPitchTriggerRad")


if __name__ == "__main__":
    unittest.main(verbosity=2)
