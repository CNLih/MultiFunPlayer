import importlib.util
from pathlib import Path
import unittest


SPEC = importlib.util.spec_from_file_location(
    "route_lifecycle", Path(__file__).resolve().parents[1] / "check-route-lifecycle.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class RouteLifecycleTests(unittest.TestCase):
    def test_require_correct_mode_script_and_output_for_each_source(self):
        good = [{"sourceId": key, "scriptMatchMode": mode, "scriptId": script, "outputIds": [f"target-{key}"]}
                for key, (mode, script, _) in MODULE.CASES.items()]
        self.assertTrue(MODULE.binding_matches(good, True))
        self.assertFalse(MODULE.binding_matches(good, False))
        self.assertFalse(MODULE.binding_matches(good[:1], True))
        self.assertFalse(MODULE.binding_matches(good[:1] * 2, True))
        wrong = [good[0], good[1] | {"scriptMatchMode": "exact"}]
        self.assertFalse(MODULE.binding_matches(wrong, True))
        wrong = [good[0], good[1] | {"outputIds": ["target-a"]}]
        self.assertFalse(MODULE.binding_matches(wrong, True))
        self.assertTrue(MODULE.binding_matches([r | {"scriptId": None} for r in good], False))
