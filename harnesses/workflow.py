#!/usr/bin/env python3
"""Learn or replay a verified macOS AXPress workflow."""

import argparse
from contextlib import contextmanager
from dataclasses import dataclass
import fcntl
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import stat
import subprocess
import sys


TOKEN = re.compile(r"[a-z][a-z0-9_]{0,31}")
BUNDLE = re.compile(r"[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+")
VERSION = re.compile(r"[0-9][0-9A-Za-z.\-+]{0,63}")
SESSION = re.compile(r"s[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}")
STAGED = re.compile(r"\.staged-[0-9a-f]{32}")
SELECTOR = re.compile(r"(?:id:.+|role:AX[A-Za-z]+)")
STEP_FIELDS = ("identifier", "selector", "before", "after")
SCHEMA = 1
MAX_STEPS = 20
MAX_BYTES = 64 * 1024
POSTCONDITION = "ax_state_matches_expected"


class WorkflowError(Exception):
    """An error message containing only fixed, non-sensitive diagnostic text."""


def matches(pattern, value):
    return isinstance(value, str) and pattern.fullmatch(value) is not None


def finite_number(value):
    return type(value) in (int, float) and 0 <= value <= 10**12


def object_pairs(pairs):
    obj = {}
    for key, value in pairs:
        if key in obj:
            raise WorkflowError("duplicate JSON field")
        obj[key] = value
    return obj


def decode(data):
    if len(data) > MAX_BYTES:
        raise WorkflowError("JSON input is too large")
    return json.loads(data, object_pairs_hook=object_pairs)


def validate_record(record):
    fields = {"schema", "app", "version", "build", "steps", "verified_runs", "step_ms"}
    if (not isinstance(record, dict) or set(record) != fields
            or type(record["schema"]) is not int or record["schema"] != SCHEMA
            or not matches(BUNDLE, record["app"]) or len(record["app"]) > 255
            or not matches(VERSION, record["version"]) or not matches(VERSION, record["build"])
            or type(record["verified_runs"]) is not int or not 0 <= record["verified_runs"] <= 10**9):
        raise WorkflowError("invalid workflow metadata")
    steps = record["steps"]
    if not isinstance(steps, list) or not 1 <= len(steps) <= MAX_STEPS:
        raise WorkflowError("invalid workflow step count")
    for step in steps:
        if (not isinstance(step, dict)
                or set(step) != {*STEP_FIELDS, "operation", "postcondition"}
                or step["operation"] != "AXPress" or step["postcondition"] != POSTCONDITION
                or not all(matches(TOKEN, step[field]) for field in STEP_FIELDS)
                or step["before"] == step["after"]):
            raise WorkflowError("invalid workflow step")
    timings = record["step_ms"]
    if (not isinstance(timings, list) or len(timings) != len(steps)
            or not all(finite_number(ms) for ms in timings)):
        raise WorkflowError("invalid workflow timings")


def resolve_steps(record, values):
    required = {step[field] for step in record["steps"] for field in STEP_FIELDS}
    if not isinstance(values, dict) or set(values) != required:
        raise WorkflowError("stdin must provide exactly the workflow's slots")
    for value in values.values():
        if (not isinstance(value, str) or not value.strip() or len(value.encode("utf-8")) > 1024
                or any(ord(char) < 32 or ord(char) == 127 for char in value)):
            raise WorkflowError("invalid slot value")
    steps = []
    for step in record["steps"]:
        resolved = {field: values[step[field]] for field in STEP_FIELDS}
        if (not matches(SELECTOR, resolved["selector"])
                or resolved["before"].strip() == resolved["after"].strip()):
            raise WorkflowError("invalid selector or identical precondition and postcondition")
        steps.append(resolved)
    return steps


def state_directory():
    default = Path.home() / ".wbcu" / "workflows"
    path = Path(os.environ.get("WBCU_WORKFLOW_DIR", default))
    if not path.is_absolute() or ".." in path.parts or path == path.parent:
        raise WorkflowError("workflow directory must be an absolute path without parent traversal")
    if path == default:
        path.parent.mkdir(mode=0o700, exist_ok=True)
    return path


def assert_private(info, directory=False):
    valid_type = stat.S_ISDIR(info.st_mode) if directory else stat.S_ISREG(info.st_mode)
    if (not valid_type or info.st_uid != os.getuid() or info.st_mode & 0o077
            or (not directory and info.st_nlink != 1)):
        raise WorkflowError("workflow storage must be private and owned by the current user")


@contextmanager
def locked_store(path):
    path.mkdir(mode=0o700, exist_ok=True)
    directory = os.open(path, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        assert_private(os.fstat(directory), directory=True)
        lock = os.open(".lock", os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW | os.O_NONBLOCK,
                       0o600, dir_fd=directory)
        try:
            assert_private(os.fstat(lock))
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                raise WorkflowError("another workflow is running in this store") from None
            for name in os.listdir(directory):
                if STAGED.fullmatch(name):
                    os.unlink(name, dir_fd=directory)
            yield directory
        finally:
            os.close(lock)
    finally:
        os.close(directory)


def load_record(directory, filename):
    try:
        fd = os.open(filename, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=directory)
    except FileNotFoundError:
        return None
    with os.fdopen(fd, "rb") as stream:
        assert_private(os.fstat(fd))
        data = decode(stream.read(MAX_BYTES + 1))
    validate_record(data)
    if data["verified_runs"] < 1:
        raise WorkflowError("workflow has no verified runs")
    return data


def save_record(directory, filename, record, *, create):
    staged = f".staged-{secrets.token_hex(16)}"
    fd = os.open(staged, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600, dir_fd=directory)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as stream:
            json.dump(record, stream, sort_keys=True)
            stream.write("\n")
            stream.flush()
            os.fsync(stream.fileno())
        if create:
            try:
                os.link(staged, filename, src_dir_fd=directory, dst_dir_fd=directory)
            except FileExistsError:
                raise WorkflowError("workflow already exists") from None
        else:
            os.replace(staged, filename, src_dir_fd=directory, dst_dir_fd=directory)
    finally:
        try:
            os.unlink(staged, dir_fd=directory)
        except FileNotFoundError:
            pass


@dataclass(frozen=True)
class Binding:
    pid: int
    window: int
    created_at: float


class MacEngine:
    def __init__(self, run=subprocess.run):
        local = Path.home() / ".local" / "bin" / "wbcu"
        bundled = Path(__file__).resolve().parent.parent / "bin" / "wbcu"
        self.executable = next(
            (str(path) for path in (bundled, local) if path.is_file() and os.access(path, os.X_OK)),
            shutil.which("wbcu"),
        )
        if not self.executable:
            raise WorkflowError("wbcu executable unavailable")
        self.run = run

    def call(self, *arguments):
        try:
            result = self.run([self.executable, *arguments, "--json"], stdin=subprocess.DEVNULL,
                              capture_output=True, timeout=15, check=False)
            data = json.loads(result.stdout)
        except (OSError, ValueError, subprocess.TimeoutExpired):
            raise WorkflowError("wbcu did not return a usable result") from None
        if isinstance(data, dict):
            if data.get("error") == "permission_denied":
                raise WorkflowError("wbcu denied permission")
            if data.get("error") == "workflow_state_mismatch":
                raise WorkflowError("precondition differs from the current state")
        if not isinstance(data, dict) or result.returncode or data.get("ok") is not True:
            raise WorkflowError("wbcu rejected the operation or did not verify success")
        return data

    def check_permissions(self):
        if self.call("perm").get("accessibility") is not True:
            raise WorkflowError("Accessibility permission required")

    def bind(self, session, record):
        report = self.call("session", "state", f"--id={session}")
        current = report.get("session")
        if report.get("targetAlive") is not True or not isinstance(current, dict):
            raise WorkflowError("session target is unavailable")
        pid, window, created = (current.get(key) for key in ("pid", "windowId", "createdAt"))
        if (current.get("id") != session or current.get("bundleId") != record["app"]
                or type(pid) is not int or pid <= 0 or type(window) is not int or window <= 0
                or not finite_number(created) or not created):
            raise WorkflowError("session target differs from the workflow binding")
        if current.get("appVersion") != record["version"] or current.get("appBuild") != record["build"]:
            raise WorkflowError("application version or build differs from the workflow")
        return Binding(pid, window, created)

    def press(self, session, binding, record, step):
        arguments = {
            "id": session,
            "identifier": step["identifier"],
            "expect-el": step["selector"],
            "expect": step["after"],
            "match": "strict",
            "workflow-before": step["before"],
            "workflow-pid": binding.pid,
            "workflow-window": binding.window,
            "workflow-created-at": binding.created_at,
            "workflow-app": record["app"],
            "workflow-version": record["version"],
            "workflow-build": record["build"],
        }
        return self.call("session", "click", "--no-ghost", "--no-experience",
                         *(f"--{key}={value}" for key, value in arguments.items()))


def readout_value(readout):
    if not isinstance(readout, dict) or readout.get("found") is not True:
        raise WorkflowError("semantic readout unavailable")
    value = readout.get("value") or readout.get("title")
    path = readout.get("path")
    if (not isinstance(value, str) or not isinstance(path, list) or len(path) < 2
            or any(type(item) is not int or item < 0 for item in path)
            or not isinstance(readout.get("role"), str)
            or not isinstance(readout.get("identifier"), str)):
        raise WorkflowError("semantic readout incomplete")
    return value.strip(), (path, readout["role"], readout["identifier"])


def verified_step(report, session, binding, step):
    verification = report.get("verificationReport")
    timing = report.get("timing")
    if (report.get("ok") is not True or report.get("delivered") is not True
            or report.get("session") != session or report.get("targetPid") != binding.pid
            or report.get("targetWindowId") != binding.window or report.get("method") != "ax"
            or not isinstance(verification, dict) or verification.get("result") != "success"
            or verification.get("verificationMethod") != POSTCONDITION
            or verification.get("clickConsumed") != "proven"
            or not isinstance(timing, dict) or not finite_number(timing.get("totalMs"))):
        raise WorkflowError("step lacks direct AXPress verification")
    before, initial_element = readout_value(verification.get("precondition"))
    after, final_element = readout_value(verification.get("actualState"))
    kind, selector_value = step["selector"].split(":", 1)
    _, role, identifier = initial_element
    if ((identifier if kind == "id" else role) != selector_value
            or initial_element != final_element or before != step["before"].strip()
            or after != step["after"].strip()):
        raise WorkflowError("verified state differs from the requested transition")
    return round(timing["totalMs"], 3)


def learning_record(args):
    steps = []
    for spec in args.step:
        slots = spec.split(",")
        if len(slots) != len(STEP_FIELDS):
            raise WorkflowError("each step must name four slots")
        steps.append(dict(zip(STEP_FIELDS, slots), operation="AXPress", postcondition=POSTCONDITION))
    record = {"schema": SCHEMA, "app": args.app, "version": args.version, "build": args.build,
              "steps": steps, "verified_runs": 0, "step_ms": [0] * len(steps)}
    validate_record(record)
    return record


def main(argv=None, input_stream=None, engine_factory=MacEngine):
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    commands = parser.add_subparsers(dest="action", required=True)
    learn = commands.add_parser("learn", allow_abbrev=False)
    replay = commands.add_parser("replay", allow_abbrev=False)
    for command in (learn, replay):
        command.add_argument("name")
        command.add_argument("--session", required=True)
    learn.add_argument("--app", required=True)
    learn.add_argument("--version", required=True)
    learn.add_argument("--build", required=True)
    learn.add_argument("--step", required=True, action="append")
    args = parser.parse_args(argv)
    verified = 0
    attempted = 0
    response = {"ok": False, "action": args.action}
    try:
        if not matches(TOKEN, args.name) or not matches(SESSION, args.session):
            raise WorkflowError("invalid workflow name or session ID")
        values = decode((input_stream or sys.stdin.buffer).read(MAX_BYTES + 1))
        with locked_store(state_directory()) as directory:
            filename = f"{args.name}.json"
            stored = load_record(directory, filename)
            if args.action == "learn":
                if stored is not None:
                    raise WorkflowError("workflow already exists")
                record = learning_record(args)
            else:
                if stored is None:
                    raise WorkflowError("workflow does not exist")
                record = stored
            steps = resolve_steps(record, values)
            engine = engine_factory()
            engine.check_permissions()
            binding = engine.bind(args.session, record)
            timings = []
            for index, step in enumerate(steps, 1):
                attempted = index
                report = engine.press(args.session, binding, record, step)
                timings.append(verified_step(report, args.session, binding, step))
                verified = index
            if engine.bind(args.session, record) != binding:
                raise WorkflowError("session target changed")
            record["verified_runs"] = min(record["verified_runs"] + 1, 10**9)
            record["step_ms"] = timings
            save_record(directory, filename, record, create=args.action == "learn")
        response.update(ok=True, verified_runs=record["verified_runs"], step_ms=timings)
    except WorkflowError as error:
        response["error"] = str(error)
    except OSError:
        response["error"] = "workflow storage is unavailable"
    except (ValueError, RecursionError):
        response["error"] = "invalid workflow JSON"
    response.update(verified_steps=verified, attempted_step=attempted)
    print(json.dumps(response))
    return 0 if response["ok"] else 1


if __name__ == "__main__":
    sys.exit(main())
