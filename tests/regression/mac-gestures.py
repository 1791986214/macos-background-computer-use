#!/usr/bin/env python3
"""Exercise real AppKit events without accessing any existing app or fixture windows."""

import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import plistlib
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import uuid

ROOT = Path(__file__).resolve().parents[2]
SOURCE = ROOT / "tests/fixtures/mac-gestures/Gestures.swift"
LEGACY_SDK = Path("/Library/Developer/CommandLineTools/SDKs/MacOSX26.5.sdk")
FIXTURE_PREFIX = "com.thirdhand.tests.gestures."


def until(probe, timeout=5):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        value = probe()
        if value:
            return value
        time.sleep(.035)
    return None


def hardware_idle():
    try:
        registry = subprocess.check_output(
            ["/usr/sbin/ioreg", "-r", "-c", "IOHIDSystem", "-d", "1", "-a"], timeout=2)
        times = [node["HIDIdleTime"] for node in plistlib.loads(registry) if "HIDIdleTime" in node]
        return min(times) / 1e9 if times else None
    except (OSError, ValueError, subprocess.SubprocessError, plistlib.InvalidFileException):
        return None


def decoded(result):
    try:
        payload = json.loads(result.stdout)
    except json.JSONDecodeError:
        payload = {"stdout": result.stdout, "stderr": result.stderr}
    return {"code": result.returncode, "response": payload}


def passed(result):
    return result["code"] == 0 and result["response"].get("ok") is True


class Fixture:
    def __init__(self, work, role, executable, run_id):
        self.bundle = f"{FIXTURE_PREFIX}{role}.{run_id}"
        self.state_dir = work / role
        self.state_dir.mkdir()
        self.app = work / f"{role}.app"
        contents = self.app / "Contents"
        binary = contents / "MacOS" / "Gestures"
        binary.parent.mkdir(parents=True)
        shutil.copy2(executable, binary)
        (contents / "Info.plist").write_bytes(plistlib.dumps({
            "CFBundleIdentifier": self.bundle, "CFBundleExecutable": "Gestures",
            "CFBundleName": f"Third Hand Gesture Test ({role})",
            "CFBundlePackageType": "APPL", "CFBundleShortVersionString": "1.0",
            "CFBundleVersion": "1", "LSUIElement": True,
        }))
        subprocess.run(["codesign", "--force", "--sign", "-", str(self.app)],
                       check=True, capture_output=True)
        self.executable = binary
        self.pid = None

    def launch(self, role):
        subprocess.run(["open", "-g", "-n", str(self.app), "--args", role, str(self.state_dir)],
                       check=True, capture_output=True, timeout=5)
        if not until(lambda: (self.state_dir / "state.json").exists()):
            raise RuntimeError(f"{role} window did not initialise")
        state = self.state()
        if state["bundle"] != self.bundle or state["window"] <= 0 or not self.owns_pid(state["pid"]):
            raise RuntimeError(f"{role} fixture identity mismatch: {state}")
        self.pid = state["pid"]

    def owns_pid(self, pid):
        process = subprocess.run(["ps", "-p", str(pid), "-o", "comm="], capture_output=True, text=True)
        return process.returncode == 0 and Path(process.stdout.strip()).resolve() == self.executable.resolve()

    def state(self):
        return json.loads((self.state_dir / "state.json").read_text())

    def request(self, command):
        path = self.state_dir / "command"
        temp = path.with_suffix(".tmp")
        temp.write_text(command)
        temp.replace(path)
        if not until(lambda: not path.exists(), timeout=2):
            raise RuntimeError(f"fixture did not handle {command}")

    def close(self):
        if self.pid is None and (self.state_dir / "state.json").exists():
            self.pid = self.state()["pid"]
        if self.pid is None:
            table = subprocess.check_output(["ps", "-ax", "-o", "pid=", "-o", "comm="], text=True)
            for line in table.splitlines():
                columns = line.split(None, 1)
                if len(columns) == 2 and columns[0].isdigit() and Path(columns[1]).resolve() == self.executable.resolve():
                    self.pid = int(columns[0])
                    break
        if self.pid is None or not self.owns_pid(self.pid):
            return
        try:
            self.request("stop")
        except RuntimeError:
            pass
        if not until(lambda: not self.owns_pid(self.pid), timeout=2) and self.owns_pid(self.pid):
            os.kill(self.pid, signal.SIGTERM)
            if not until(lambda: not self.owns_pid(self.pid), timeout=2) and self.owns_pid(self.pid):
                os.kill(self.pid, signal.SIGKILL)


def gestures(args, work, binary):
    sdk = str(LEGACY_SDK) if LEGACY_SDK.exists() else subprocess.check_output(
        ["xcrun", "--show-sdk-path"], text=True).strip()
    fixture_tool = work / "Gestures"
    subprocess.run(["swiftc", "-sdk", sdk, str(SOURCE), "-o", str(fixture_tool)], check=True)
    isolated_home = work / "home"
    isolated_home.mkdir()
    env = dict(os.environ, CFFIXED_USER_HOME=str(isolated_home),
               WBCU_SESSION_DIR=str(work / "sessions"), WBCU_EXPERIENCE_DIR=str(work / "elements"),
               WBCU_WORKFLOW_DIR=str(work / "flows"), WBCU_NO_HID_MOUSE="1", WBCU_GHOST="0")

    def cli(*argv):
        return decoded(subprocess.run([str(binary), *[str(value) for value in argv], "--json"],
                                      capture_output=True, text=True, timeout=15, env=env))

    def desktop():
        return cli("idle")["response"]

    def front():
        return desktop()["frontmost"]["pid"]

    def probe():
        return json.loads(subprocess.check_output([str(fixture_tool), "probe"], text=True))

    report = {"version": subprocess.check_output([str(binary), "version"], text=True, env=env).strip(),
              "binary": str(binary), "binary_sha256": hashlib.sha256(binary.read_bytes()).hexdigest(),
              "cases": {}, "real_human_concurrency": "not_exercised"}
    cases = report["cases"]
    run_id = uuid.uuid4().hex[:12]
    target = Fixture(work, "target", fixture_tool, run_id)
    foreground = Fixture(work, "foreground", fixture_tool, run_id)
    sessions = []
    attempted_activation = False
    try:
        control_before = probe()
        time.sleep(.38)
        control_after = probe()
        report["passive_input_control"] = {"before": control_before, "after": control_after}
        initial = desktop()
        initial_front, initial_mouse = initial["frontmost"]["pid"], initial["mouse"]
        target.launch("target")
        foreground.launch("foreground")
        t, f = target.state(), foreground.state()
        report["fixture"] = {role: {k: state[k] for k in ("bundle", "pid", "window")}
                             for role, state in (("target", t), ("foreground", f))}
        foreground_after_launch = front()
        fixture_pids = {t["pid"], f["pid"]}
        cases["nonactivating_launch"] = {
            "ok": foreground_after_launch not in fixture_pids and not t["active"] and not f["active"],
            "external_foreground_changed": foreground_after_launch != initial_front,
        }
        if not cases["nonactivating_launch"]["ok"]:
            return report
        initial = desktop()
        initial_front, initial_mouse = initial["frontmost"]["pid"], initial["mouse"]
        initial_hid_idle = hardware_idle()
        for fixture in (target, foreground):
            grant = cli("guard", "--app", fixture.bundle, "--allow")
            if not passed(grant):
                raise RuntimeError(f"isolated fixture consent failed: {grant}")
            if not (isolated_home / ".wbcu" / "allowlist.json").exists():
                raise RuntimeError("engine did not use the isolated consent store")
        opened = cli("session", "start", "--app", target.bundle, "--window", t["window"], "--no-ghost")
        if not passed(opened):
            raise RuntimeError(f"cannot bind isolated session: {opened}")
        sessions.append(opened["response"]["session"]["id"])

        def wheel():
            return cli("scroll", "--window", t["window"], "--x", t["scroll"][0],
                       "--y", t["scroll"][1], "--dy", -12)

        def right():
            return cli("click", "--window", t["window"], "--x", t["right"][0],
                       "--y", t["right"][1], "--button", "right", "--mode", "targeted")

        def drag():
            return cli("drag", "--window", t["window"], "--x1", t["start"][0], "--y1", t["start"][1],
                       "--x2", t["end"][0], "--y2", t["end"][1])

        def observe(command):
            before, cover_before = target.state(), foreground.state()
            input_before = probe()
            result = command()
            input_after = probe()
            time.sleep(.38)
            after, cover_after = target.state(), foreground.state()
            return (result, before, after, cover_after["events"][len(cover_before["events"]):],
                    cover_after["scrollEvents"][len(cover_before["scrollEvents"]):],
                    {"before": input_before, "after": input_after})

        def right_button(cover_keys=False):
            result, before, after, cover_events, cover_scroll, inputs = observe(right)
            if cover_keys:
                cover_events = [event for event in cover_events if event["kind"] != "key"]
            events = after["events"][len(before["events"]):]
            valid = ([event["kind"] for event in events] == ["rightDown", "rightUp"]
                     and all(math.dist((event["x"], event["y"]), (95, 105)) < 4 for event in events))
            return {"ok": passed(result) and valid and not cover_events and not cover_scroll,
                    "cli": result, "target_events": events, "cover_events": cover_events, "input_probe": inputs}

        cover = cli("vis", "--window", t["window"], "--x", t["right"][0], "--y", t["right"][1])
        cover_id = next((item for item in cover["response"].get("covering", [])
                         if item.get("pid") == f["pid"]), None)
        cases["own_cover"] = {"ok": bool(cover_id and cover_id["coversPoint"]), "cli": cover}
        cases["right_button"] = right_button()

        result, before, after, cover_events, cover_scroll, inputs = observe(wheel)
        wheel_events = after["scrollEvents"][len(before["scrollEvents"]):]
        cases["wheel"] = {"ok": passed(result) and bool(wheel_events) and abs(after["scrollY"] - before["scrollY"]) > 1
                          and not cover_events and not cover_scroll,
                          "cli": result, "target_events": wheel_events, "cover_scroll_events": cover_scroll,
                          "scroll_y_before": before["scrollY"], "scroll_y_after": after["scrollY"], "input_probe": inputs}

        result, before, after, cover_events, cover_scroll, inputs = observe(drag)
        events = after["events"][len(before["events"]):]
        drag_samples = [event for event in events if event["kind"] == "drag"]
        valid_drag = (len(events) > 2 and [event["kind"] for event in events if event["kind"] != "drag"]
                      == ["leftDown", "leftUp"] and bool(drag_samples)
                      and math.dist((events[0]["x"], events[0]["y"]), (65, 165)) < 4
                      and math.dist((events[-1]["x"], events[-1]["y"]), (185, 250)) < 4)
        cases["drag"] = {"ok": passed(result) and valid_drag and not cover_events and not cover_scroll,
                         "cli": result, "target_events": events, "cover_events": cover_events, "input_probe": inputs}

        def capture(fixture, filename, channel):
            image = work / filename
            result = cli("shot", "--window", fixture.state()["window"], "--out", image)
            sample = None
            if passed(result) and image.is_file():
                read = subprocess.run([str(fixture_tool), "pixel", str(image)], capture_output=True, text=True)
                if not read.returncode:
                    sample = [float(value) for value in read.stdout.split()]
            return {"ok": bool(sample and sample[channel] > .65 and all(
                value < .38 for i, value in enumerate(sample) if i != channel)), "cli": result, "rgb": sample}

        cases["capture_target_while_covered"] = capture(target, "covered.png", 0)
        cases["capture_cover"] = capture(foreground, "cover.png", 2)
        result = desktop()
        front_preserved = result["frontmost"]["pid"] == initial_front
        pointer_preserved = result["mouse"] == initial_mouse
        cases["background_preservation"] = {
            "ok": front_preserved and pointer_preserved, "foreground_preserved": front_preserved,
            "pointer_preserved": pointer_preserved, "pointer_before": initial_mouse, "pointer_after": result["mouse"]}
        idle_seconds = hardware_idle()
        report["before_foreground_phase"] = {"probe": probe(), "kernel_hid_idle_seconds": idle_seconds,
                                             "cli_idle_seconds": result["secondsSinceLastInput"]}
        cases["background_preservation"]["hardware_idle_before"] = initial_hid_idle
        cases["background_preservation"]["hardware_idle_after"] = idle_seconds
        skip_reason = "foreground activation was not enabled"
        if args.fixture_activation and result["frontmost"]["pid"] == initial_front:
            def safe_activation_idle():
                elapsed = hardware_idle()
                if elapsed is not None and elapsed >= args.idle_seconds and probe()["frontPid"] == initial_front:
                    return elapsed
                return None
            idle_seconds = until(safe_activation_idle, timeout=args.idle_seconds + 3)
        if (args.fixture_activation and idle_seconds is not None and idle_seconds >= args.idle_seconds
                and result["frontmost"]["pid"] == initial_front):
            attempted_activation = True
            activ = cli("activate", "--pid", t["pid"])
            target_front = bool(until(lambda: target.state()["active"] and target.state()["frontPid"] == t["pid"], timeout=2))
            target_key = bool(until(lambda: target.state()["keyWindow"], timeout=1)) if target_front else False
            target_capture = capture(target, "active.png", 0) if target_front else {"ok": False}
            cases["activate_target_and_capture"] = {
                "ok": passed(activ) and target_key and target_capture["ok"],
                "cli": activ, "frontmost_target": target_front, "target_key_window": target_key, "capture": target_capture}
            next_idle = hardware_idle()
            if probe()["frontPid"] in (t["pid"], initial_front) and next_idle is not None and next_idle >= 2:
                activ_cover = cli("activate", "--pid", f["pid"])
                cover_key = bool(until(lambda: foreground.state()["active"] and foreground.state()["frontPid"] == f["pid"], timeout=2))
                if cover_key:
                    foreground.request("key")
                    cover_key = bool(until(lambda: foreground.state()["keyWindow"], timeout=2))
                if cover_key:
                    prior = len(foreground.state()["events"])
                    # The helper itself checks bundle identity and active state before each event.
                    keys = subprocess.Popen([str(fixture_tool), "keys", str(f["pid"]), foreground.bundle])
                    try:
                        first = until(lambda: len(foreground.state()["events"]) > prior, timeout=2)
                        begun = time.time()
                        parallel = right_button(cover_keys=True) if first else {"ok": False}
                        ended = time.time()
                        key_exit = keys.wait(timeout=4)
                    finally:
                        if keys.poll() is None:
                            keys.terminate()
                            keys.wait()
                    observed = foreground.state()["events"][prior:]
                    key_events = [event for event in observed if event["kind"] == "key" and event["key"] == 0]
                    non_keys = [event for event in observed if event["kind"] != "key"]
                    overlap = sum(begun <= event["at"] <= ended for event in key_events)
                    cases["concurrent_synthetic_foreground_keys"] = {
                        "ok": passed(activ_cover) and key_exit == 0 and len(key_events) == 40 and overlap > 0
                              and not non_keys and parallel["ok"] and front() == f["pid"],
                        "activation": activ_cover, "key_exit": key_exit, "key_count": len(key_events),
                        "overlapping_keys": overlap, "target": parallel, "unexpected_cover_events": non_keys,
                        "foreground_preserved": front() == f["pid"],
                    }
                else:
                    cases["concurrent_synthetic_foreground_keys"] = {"ok": False, "activation": activ_cover}
            else:
                cases["concurrent_synthetic_foreground_keys"] = {
                    "skipped": "the user resumed input or changed the foreground before activation"}
        else:
            if args.fixture_activation:
                skip_reason = "current user input idle time is below the safety threshold or foreground changed"
            for name in ("activate_target_and_capture", "concurrent_synthetic_foreground_keys"):
                cases[name] = {"skipped": skip_reason, "idle_seconds": idle_seconds}
    finally:
        try:
            for sid in sessions:
                cli("session", "end", "--id", sid)
        finally:
            try:
                foreground.close()
            finally:
                target.close()
        if attempted_activation:
            recovered = bool(until(lambda: front() == initial_front, timeout=2))
            cases["initial_foreground_recovery"] = {"ok": recovered, "observed_after_fixture_exit": True}
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--binary", type=Path, default=Path(os.environ.get("WBCU_BIN", ROOT / "bin/wbcu")))
    parser.add_argument("--fixture-activation", action="store_true",
                        help="allow temporary activation of the two fixtures after the idle precondition")
    parser.add_argument("--idle-seconds", type=float, default=15)
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()
    if args.idle_seconds < 10:
        parser.error("--idle-seconds must be at least 10")

    def stop(*_):
        raise SystemExit(130)

    signal.signal(signal.SIGTERM, stop)
    with tempfile.TemporaryDirectory(prefix="wbcu-mac-gestures-") as directory:
        report = gestures(args, Path(directory), args.binary.resolve(strict=True))
    failed = any(case.get("ok") is False for case in report["cases"].values())
    skipped = any("skipped" in case for case in report["cases"].values())
    report["status"] = "failed" if failed else "partial" if skipped else "passed"
    data = json.dumps(report, indent=2, ensure_ascii=False)
    if args.report:
        args.report.write_text(data + "\n")
    print(data)
    return 1 if failed else 2 if skipped and args.fixture_activation else 0


if __name__ == "__main__":
    sys.exit(main())
