"""Exercise the changed-line gate boundary of RNF-009/DEC-111 without product fixtures."""
import contextlib
import io
import unittest
from unittest.mock import patch

import coverage_gate


class ChangedCoverageTests(unittest.TestCase):
    def run_gate(self, covered):
        path = "src/AutomatRpa.Core.Host/Example.cs"
        hits = {(path, line): int(line <= covered) for line in range(1, 1001)}
        output = io.StringIO()
        with patch.object(coverage_gate, "merge", return_value=(hits, {})), \
                patch.object(coverage_gate, "changed_lines", return_value={path: set(range(1, 1001))}), \
                patch.object(coverage_gate, "kinds", return_value={"AutomatRpa.Core.Host": "host"}), \
                patch("sys.argv", ["coverage_gate.py", "--base", "baseline", "report.xml"]), \
                contextlib.redirect_stdout(output):
            result = coverage_gate.main()
        return result, output.getvalue()

    def test_dec_111_exact_m2_floor_passes(self):
        code, output = self.run_gate(882)
        self.assertEqual(0, code)
        self.assertIn("minimum 88.2%", output)

    def test_dec_111_just_below_m2_floor_fails_despite_passing_module_floor(self):
        code, output = self.run_gate(881)
        self.assertEqual(1, code)
        self.assertIn("changed lines covered 88.1% < 88.2%", output)


if __name__ == "__main__":
    unittest.main()
