import importlib.util
from pathlib import Path
import unittest


SPEC = importlib.util.spec_from_file_location(
    "script_axis_assembly", Path(__file__).resolve().parents[1] / "check-script-axis-assembly.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class ScriptAxisAssemblyTests(unittest.TestCase):
    def test_wire_comparison_checks_axis_set_and_encoded_value(self):
        expected = {"L0": 20, "R2": 70}
        self.assertTrue(MODULE.matches({"L0": 2000, "R2": 6999}, expected))
        self.assertFalse(MODULE.matches({"L0": 2000}, expected))
        self.assertFalse(MODULE.matches({"L0": 2000, "R1": 5000, "R2": 6999}, expected))
        self.assertFalse(MODULE.matches({"L0": 2000, "R2": 4299}, expected))
