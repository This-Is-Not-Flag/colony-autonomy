from __future__ import annotations

import json
import subprocess
import sys
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT))

from tools.check_env import collect_environment_report  # noqa: E402


class TestCheckEnv(unittest.TestCase):
    def test_public_safe_report_contains_required_sections_and_omits_paths(self) -> None:
        report = collect_environment_report(mode="remote", public_safe=True)
        self.assertEqual(report["checker_version"], "1.0.0")
        self.assertEqual(report["mode"], "remote")
        self.assertTrue(report["public_safe"])
        self.assertNotIn("local_paths_debug", report)
        self.assertIn("os", report)
        self.assertIn("resources", report)
        self.assertIn("toolchains", report)
        self.assertIn("capability_classifications", report)
        self.assertEqual(
            report["capability_classifications"]["repo_validation_and_unit_tests"],
            "REMOTE_VERIFIED",
        )
        self.assertEqual(
            report["capability_classifications"]["physical_android_qualification"],
            "LOCAL_REQUIRED",
        )

    def test_cli_json_invocation_exits_zero(self) -> None:
        proc = subprocess.run(
            [sys.executable, str(REPO_ROOT / "tools" / "check_env.py"), "--mode", "auto", "--json"],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(proc.returncode, 0, msg=proc.stderr)
        parsed = json.loads(proc.stdout)
        self.assertTrue(parsed["toolchains"]["python"]["present"])
        self.assertGreaterEqual(parsed["resources"]["logical_cpus"], 1)


if __name__ == "__main__":
    unittest.main()
