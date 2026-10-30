"""CA-001.3: the SDK reports exactly what the core reports (golden files written by the C# tests)."""

import json
import unittest
from dataclasses import asdict
from pathlib import Path

from automatrpa_poc import validate

ROOT = Path(__file__).resolve().parents[2]
SAMPLES = ROOT / "samples"
CATALOG = ROOT / "catalog"


class ValidateTest(unittest.TestCase):
    def test_valid_samples_have_no_diagnostics(self):
        files = sorted((SAMPLES / "valid").glob("*.yaml"))
        self.assertEqual(validate(files, CATALOG), [])
        self.assertEqual(validate(files, CATALOG, CATALOG / "environment.json"), [])

    def test_invalid_samples_match_core_diagnostics(self):
        files = sorted((SAMPLES / "invalid").glob("*.yaml"))
        self.assertGreaterEqual(len(files), 30)
        for f in files:
            with self.subTest(file=f.name):
                expected = json.loads((SAMPLES / "golden" / (f.name + ".json")).read_text(encoding="utf-8"))
                self.assertEqual([asdict(d) for d in validate([f], CATALOG)], expected)


if __name__ == "__main__":
    unittest.main()
