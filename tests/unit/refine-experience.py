#!/usr/bin/env python3
"""Synthetic fixture checks for the optional maintenance report."""
import json
import os
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest


SCRIPT = Path(__file__).resolve().parents[2] / "scripts/refine-experience.py"


def mac_entry():
    return {"path": [0], "structure": [{"role": "AXWindow", "childCount": 1},
                                       {"role": "AXButton", "childCount": 0}],
            "successCount": 2, "failureCount": 0, "recentLatencyMs": [51], "lastVerifiedAt": 100}


def win(elements):
    return {"schema": 2, "appKey": "a" * 64, "buildKey": "b" * 64,
            "appVersion": "1.0.0", "successes": len(elements), "elements": elements}


def element(roles, latency):
    return {"path": [0], "roles": roles, "successes": 1, "lastVerifiedMs": latency}


class ReportTests(unittest.TestCase):
    def setUp(self):
        self.temp = TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)

    def write(self, name, content):
        file = self.root / name
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_text(json.dumps(content))
        return file

    def run_report(self, *args, env=None):
        result = subprocess.run([sys.executable, "-I", "-B", str(SCRIPT), *map(str, args)],
                                env=env, capture_output=True, text=True, check=False)
        return result, json.loads(result.stdout)

    def test_reports_only_evidence_from_both_schemas(self):
        mac = self.write("sensitive-filename.json", {"schemaVersion": 2, "apps": {
            "app-7": {"appVersion": "1.0(1)", "entries": {"0": mac_entry() | {
                "failureCount": 1, "recentLatencyMs": [70, 1000]
            }, "1": mac_entry() | {"path": [1]}}},
            "private.bundle.key": {"appVersion": "1", "entries": {}}
        }})
        windows = self.write("windows.json", win([element([50000], 1), element([50000, 50001], 1001)]))
        original = mac.read_bytes(), windows.read_bytes()
        result, report = self.run_report("--mac", mac, "--windows", windows)
        self.assertEqual(result.returncode, 0)
        self.assertEqual([x["counts"]["valid_entries"] for x in report["inputs"]], [1, 1])
        self.assertEqual([{f["issue"] for f in x["findings"]} for x in report["inputs"]],
                         [{"recorded_reuse_failure", "high_recent_latency", "invalid_structure",
                           "invalid_or_nonanonymous_app"},
                          {"invalid_structure", "high_last_verified_latency"}])
        for private in (mac.name, "private.bundle.key", "app-7", "AXButton", "a" * 64, "b" * 64):
            self.assertNotIn(private, result.stdout)
        self.assertEqual((mac.read_bytes(), windows.read_bytes()), original)

    def test_clean_or_empty_does_not_claim_extra_gaps(self):
        mac = self.write("empty.json", {"schemaVersion": 2, "apps": {}})
        windows = self.write("clean.json", win([element([50000, 50001], 5)]))
        result, report = self.run_report("--mac", mac, "--windows", windows, "--high-ms", 10)
        self.assertEqual(result.returncode, 0)
        self.assertTrue(all(not r["findings"] and r["validation"] is None for r in report["inputs"]))
        self.assertIn("Windows v2 has no persisted failure count.", " ".join(report["limits"]))

    def test_disallows_managed_store_and_symbolic_link(self):
        fixture = {"schemaVersion": 2, "apps": {}}
        private = self.write(".wbcu/experience/v2.json", fixture)
        allowed = self.write("external.json", fixture)
        alias = self.root / "alias.json"
        alias.symlink_to(allowed)
        result, report = self.run_report("--mac", private, "--mac", alias,
                                         env=os.environ | {"HOME": str(self.root), "USERPROFILE": str(self.root)})
        self.assertEqual(result.returncode, 2)
        self.assertTrue(all(r["findings"] == [{"issue": "input_unreadable_or_disallowed"}]
                            for r in report["inputs"]))
        self.assertNotIn(str(self.root), result.stdout)


if __name__ == "__main__":
    unittest.main()
