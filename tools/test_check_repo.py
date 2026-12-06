#!/usr/bin/env python3
"""Mutation tests for check_repo.py: break the repo one way at a time in a
scratch copy and confirm the check goes red.  python3 tools/test_check_repo.py

Mutations match on names, not on current tuning values, so retuning the AI
does not require editing this file.
"""
import re
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

sys.dont_write_bytecode = True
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

    def edit(self, rel, pattern, repl):
        path = self.tmp / rel
        text = path.read_text(encoding="utf-8-sig")
        new, n = re.subn(pattern, repl, text)
        self.assertGreater(n, 0, f"mutation anchor missing in {rel}: {pattern!r}")
        path.write_text(new, encoding="utf-8")

    def set_code_default(self, field, value):
        self.edit(AI, rf"(\b{field}\s*=\s*)-?[\d.]+f", rf"\g<1>{value}f")

    def set_scene_value(self, field, value):
        self.edit(SCENE, rf"(?m)^(  {field}: ).*$", rf"\g<1>{value}")

    def code_default(self, field):
        return check_repo.code_defaults(self.tmp)[field]

    def errors(self):
        return check_repo.run(self.tmp)[0]

    def warnings(self):
        return check_repo.run(self.tmp)[1]

    def assertFlags(self, needle):
        errs = self.errors()
        self.assertTrue(any(needle in e for e in errs), f"expected an error mentioning {needle!r}, got {errs}")

    def test_clean_repo_passes(self):
        self.assertEqual(self.errors(), [])

    def test_renamed_private_field_reflected_by_harness(self):
        self.edit(AC, r"\binitialSpeedMs\b", "initialAirspeedMs")
        self.assertFlags("AircraftController.initialSpeedMs")

    def test_renamed_diag_field_reflected_by_harness(self):
        self.edit(AI, r"\b_diagPursuitMode\b", "_diagMode")
        self.assertFlags("AIController._diagPursuitMode")

    def test_renamed_lifecycle_method(self):
        self.edit(AC, r"void FixedUpdate\(\)", "void Tick()")
        self.assertFlags("AircraftController.FixedUpdate")

    def test_code_default_changed_without_scene(self):
        self.set_code_default("climbAirspeedMs", self.code_default("climbAirspeedMs") + 7)
        self.assertFlags("AIController.climbAirspeedMs")

    def test_scene_changed_without_code_default(self):
        self.set_scene_value("patrolAirspeedMs", self.code_default("patrolAirspeedMs") + 7)
        self.assertFlags("AIController.patrolAirspeedMs")

    def test_public_field_drift_is_seen(self):
        self.edit(AI, r"public bool logStateTransitions = false;", "public float logStateTransitions = 3f;")
        saved = dict(check_repo.INTENTIONAL_AI_OVERRIDES)
        check_repo.INTENTIONAL_AI_OVERRIDES.clear()
        try:
            self.assertFlags("AIController.logStateTransitions")
        finally:
            check_repo.INTENTIONAL_AI_OVERRIDES.update(saved)

    def test_engage_bank_clamp_past_recover_trigger(self):
        past = self.code_default("recoverBankTriggerRad") + 0.1
        self.edit(AI, r"(bank = Mathf\.Clamp\(signedAngleOffDeg / 30f, )-[\w.]+, [\w.]+\)", rf"\g<1>-{past}f, {past}f)")
        self.assertFlags("DoEngageBoomZoom clamps bank")

    def test_recover_trigger_lowered_onto_engage_clamp(self):
        self.set_code_default("recoverBankTriggerRad", 0.5)
        self.set_scene_value("recoverBankTriggerRad", 0.5)
        self.assertFlags("not inside recoverBankTriggerRad")

    def test_engage_clamp_refactored_out_of_sight(self):
        self.edit(AI, r"bank = Mathf\.Clamp\(signedAngleOffDeg", "bank = Limit(signedAngleOffDeg")
        self.assertFlags("cannot find the Engage bank clamp")

    def test_unread_tunable_is_reported(self):
        self.edit(AI, r"(\[SerializeField\] float perchAdvantageM)", r"[SerializeField] float neverReadM = 1f;\n        \g<1>")
        self.assertTrue(any("neverReadM is declared but never read" in w for w in self.warnings()))


if __name__ == "__main__":
    unittest.main(verbosity=2)
