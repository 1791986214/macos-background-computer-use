"""Exercise the workflow CLI without sending input events or requiring macOS permissions."""

from contextlib import redirect_stdout
from io import BytesIO, StringIO
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "harnesses"))
from workflow import MacEngine, locked_store, main


SESSION = "s00000000-0000-0000-0000-000000000000"
APP = "example.workflow.fixture"
PRIVATE = "unpersisted-customer-reference"
LEARN = [
    "learn", "fixture", "--session", SESSION, "--app", APP, "--version", "1.0", "--build", "2",
    "--step", "button,indicator,zero,one", "--step", "button,indicator,one,two",
]
REPLAY = ["replay", "fixture", "--session", SESSION]
VALUES = {
    "button": "--app=other.bundle",
    "indicator": "id:status",
    "zero": f"{PRIVATE} 0",
    "one": f"{PRIVATE} 1",
    "two": f"{PRIVATE} 2",
}


class FakeMac:
    def __init__(self):
        self.permissions = True
        self.actual = VALUES["zero"]
        self.version = "1.0"
        self.build = "2"
        self.pid = 17
        self.window = 23
        self.app = APP
        self.attempts = []
        self.presses = []
        self.denial = None
        self.mangle = None
        self.bindings = 0
        self.calls = []

    def run(self, arguments, **kwargs):
        self.calls.append(arguments[1:])
        self.kwargs = kwargs
        subcommand = tuple(arguments[1:3])
        self.assert_json(arguments)
        if arguments[1] == "perm":
            return self.result({"ok": True, "accessibility": self.permissions})
        if subcommand == ("session", "state"):
            self.bindings += 1
            fields = {
                "id": SESSION, "bundleId": self.app, "createdAt": 100.2468,
                "appVersion": self.version, "appBuild": self.build, "pid": self.pid,
                "windowId": self.window, "appName": PRIVATE,
            }
            return self.result({"ok": True, "session": fields, "targetAlive": True})
        if subcommand == ("session", "click"):
            return self.click(arguments[3:])
        raise AssertionError("unexpected command")

    @staticmethod
    def assert_json(arguments):
        assert arguments[-1] == "--json"

    @staticmethod
    def result(data):
        return subprocess.CompletedProcess([], 0 if data["ok"] else 1, json.dumps(data).encode(),
                                           PRIVATE.encode())

    def click(self, arguments):
        fields = dict(item[2:].split("=", 1) for item in arguments if "=" in item)
        self.attempts.append(fields)
        assert "--no-ghost" in arguments and "--no-experience" in arguments
        assert fields["id"] == SESSION and fields["identifier"] == VALUES["button"]
        assert fields["expect-el"] == VALUES["indicator"] and fields["match"] == "strict"
        assert fields["workflow-app"] == APP and fields["workflow-version"] == "1.0"
        assert fields["workflow-build"] == "2" and fields["workflow-created-at"] == "100.2468"
        if self.denial == len(self.attempts):
            return self.result({"ok": False, "error": "permission_denied", "message": PRIVATE})
        if (fields["workflow-before"] != self.actual or fields["workflow-pid"] != str(self.pid)
                or fields["workflow-window"] != str(self.window)):
            return self.result({"ok": False, "error": "workflow_state_mismatch", "message": PRIVATE})
        self.presses.append(fields["expect"])
        readout = {"found": True, "role": "AXStaticText", "path": [0, 1],
                   "identifier": "status", "title": PRIVATE}
        data = {
            "ok": True, "method": "ax", "delivered": True, "session": SESSION,
            "targetPid": self.pid, "targetWindowId": self.window, "timing": {"totalMs": 5.45},
            "verificationReport": {
                "result": "success", "verificationMethod": "ax_state_matches_expected",
                "clickConsumed": "proven", "precondition": dict(readout, value=self.actual),
                "actualState": dict(readout, value=fields["expect"]),
            },
        }
        self.actual = fields["expect"]
        if self.mangle is not None:
            self.mangle(self, data)
        return self.result(data)


class WorkflowTests(unittest.TestCase):
    def setUp(self):
        self.tempdir = tempfile.TemporaryDirectory()
        self.addCleanup(self.tempdir.cleanup)
        self.root = Path(self.tempdir.name).resolve() / "workflows"
        env = patch.dict(os.environ, {"WBCU_WORKFLOW_DIR": str(self.root)})
        env.start()
        self.addCleanup(env.stop)
        self.fake = FakeMac()

    def cli(self, args, values=VALUES):
        def fake_engine():
            with patch("workflow.shutil.which", return_value="/fake/wbcu"):
                return MacEngine(run=self.fake.run)

        output = StringIO()
        with redirect_stdout(output):
            code = main(args, BytesIO(json.dumps(values).encode()), fake_engine)
        self.assertNotIn(PRIVATE, output.getvalue())
        response = json.loads(output.getvalue())
        self.assertEqual(response["ok"], code == 0)
        return response

    def test_learn_replay_and_private_record(self):
        self.assertEqual(self.cli(LEARN)["step_ms"], [5.45, 5.45])
        record_file = self.root / "fixture.json"
        record = record_file.read_text()
        self.assertEqual(self.root.stat().st_mode & 0o777, 0o700)
        self.assertEqual(record_file.stat().st_mode & 0o777, 0o600)
        for secret in (PRIVATE, SESSION, VALUES["button"], VALUES["indicator"], "created_at"):
            self.assertNotIn(secret, record)
        self.assertEqual(json.loads(record)["steps"][0]["postcondition"], "ax_state_matches_expected")
        self.fake.actual = VALUES["zero"]
        self.assertEqual(self.cli(REPLAY)["verified_runs"], 2)
        self.assertEqual(self.fake.presses, [VALUES["one"], VALUES["two"]] * 2)
        self.assertFalse(self.cli(LEARN)["ok"])
        self.assertEqual(len(self.fake.presses), 4)
        self.assertEqual(self.fake.kwargs["stdin"], subprocess.DEVNULL)

    def test_first_step_must_start_in_expected_state(self):
        self.fake.actual = VALUES["one"]
        result = self.cli(LEARN)
        self.assertFalse(result["ok"])
        self.assertEqual(result["verified_steps"], 0)
        self.assertEqual(self.fake.presses, [])
        self.assertFalse((self.root / "fixture.json").exists())

    def test_partial_failure_does_not_replay_prefix_or_publish(self):
        self.fake.denial = 2
        response = self.cli(LEARN)
        self.assertEqual((response["verified_steps"], response["attempted_step"]), (1, 2))
        self.assertIn("permission", response["error"])
        self.assertEqual(self.fake.presses, [VALUES["one"]])
        self.assertFalse((self.root / "fixture.json").exists())
        self.assertFalse(self.cli(LEARN)["ok"])
        self.assertEqual(self.fake.presses, [VALUES["one"]])

    def test_failed_replay_leaves_record_unchanged(self):
        self.assertTrue(self.cli(LEARN)["ok"])
        record_file = self.root / "fixture.json"
        before = record_file.read_bytes()
        self.fake = FakeMac()
        self.fake.denial = 2
        self.assertFalse(self.cli(REPLAY)["ok"])
        self.assertEqual(record_file.read_bytes(), before)

    def test_wrong_app_version_or_build_aborts_before_click(self):
        for attr, value in (("app", "other.test"), ("version", "1.1"), ("build", "3")):
            with self.subTest(attr=attr):
                self.fake = FakeMac()
                setattr(self.fake, attr, value)
                self.assertFalse(self.cli(LEARN)["ok"])
                self.assertEqual(self.fake.attempts, [])

    def test_window_change_after_last_action_prevents_recording(self):
        self.fake.mangle = lambda engine, report: setattr(
            engine, "window", engine.window + (len(engine.presses) == 2))
        result = self.cli(LEARN)
        self.assertFalse(result["ok"])
        self.assertEqual(result["verified_steps"], 2)
        self.assertFalse((self.root / "fixture.json").exists())

    def test_permission_preflight_does_not_attempt_action(self):
        self.fake.permissions = False
        self.assertIn("permission", self.cli(LEARN)["error"])
        self.assertEqual(len(self.fake.calls), 1)

    def test_weak_or_different_element_verification_is_rejected(self):
        def wrong_method(engine, report):
            report["verificationReport"]["verificationMethod"] = "ax_value_found_elsewhere"

        def wrong_path(engine, report):
            report["verificationReport"]["actualState"]["path"] = [1, 2]

        def targeted(engine, report):
            report["method"] = "targeted"

        for change in (wrong_method, wrong_path, targeted):
            with self.subTest(change=change):
                self.fake = FakeMac()
                self.fake.mangle = change
                result = self.cli(LEARN)
                self.assertFalse(result["ok"])
                self.assertEqual(result["verified_steps"], 0)
                self.assertEqual(len(self.fake.presses), 1)
                self.assertFalse((self.root / "fixture.json").exists())

    def test_traversal_unknown_slots_and_injected_record_rejected(self):
        for args, values in (([LEARN[0], "../outside", *LEARN[2:]], VALUES),
                             (LEARN, dict(VALUES, script="/bin/sh")),
                             (LEARN, dict(VALUES, indicator="text:status"))):
            self.assertFalse(self.cli(args, values)["ok"])
        self.assertEqual(self.fake.calls, [])
        self.assertTrue(self.cli(LEARN)["ok"])
        record_path = self.root / "fixture.json"
        record = json.loads(record_path.read_text())
        record["steps"][0]["operation"] = "/bin/sh"
        record_path.write_text(json.dumps(record))
        self.fake.calls.clear()
        self.assertFalse(self.cli(REPLAY)["ok"])
        self.assertEqual(self.fake.calls, [])

    def test_concurrent_workflow_is_rejected_before_action(self):
        with locked_store(self.root):
            self.assertIn("another workflow", self.cli(LEARN)["error"])
        self.assertEqual(self.fake.calls, [])

    def test_record_publication_never_overwrites_new_name(self):
        record_file = self.root / "fixture.json"

        def competing_writer(engine, report):
            if len(engine.presses) == 2:
                with record_file.open("x") as stream:
                    stream.write("competing record")

        self.fake.mangle = competing_writer
        response = self.cli(LEARN)
        self.assertIn("exists", response["error"])
        self.assertEqual(response["verified_steps"], 2)
        self.assertEqual(record_file.read_text(), "competing record")

    def test_recovers_staging_link_left_after_publication(self):
        self.assertTrue(self.cli(LEARN)["ok"])
        abandoned = self.root / (".staged-" + "0" * 32)
        os.link(self.root / "fixture.json", abandoned)
        self.fake = FakeMac()
        self.assertTrue(self.cli(REPLAY)["ok"])
        self.assertFalse(abandoned.exists())

    def test_insecure_directory_and_record_link_rejected(self):
        self.root.mkdir(mode=0o755)
        self.assertFalse(self.cli(LEARN)["ok"])
        self.root.chmod(0o700)
        outsider = self.root.parent / "other.json"
        outsider.write_text(PRIVATE)
        (self.root / "fixture.json").symlink_to(outsider)
        self.assertFalse(self.cli(LEARN)["ok"])
        self.assertEqual(outsider.read_text(), PRIVATE)
        self.assertEqual(self.fake.calls, [])


if __name__ == "__main__":
    unittest.main()
