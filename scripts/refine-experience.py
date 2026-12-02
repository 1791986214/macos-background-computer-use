#!/usr/bin/env python3
"""Inspect explicitly supplied, detached schema-v2 experience fixtures without changing them."""

import argparse
from collections import Counter
import json
import math
import os
from pathlib import Path
import re
import stat

LIMIT = 1024 * 1024
KEY = re.compile(r"[0-9a-f]{64}")
MAC_ALIAS = re.compile(r"app-[1-9][0-9]{0,8}|[0-9a-f]{64}")
MAC_VERSION = re.compile(r"[0-9][0-9A-Za-z.+-]{0,63}(?:\((?:[0-9][0-9A-Za-z.+-]{0,63})?\))?")
WIN_VERSION = re.compile(r"(?:0|[1-9][0-9]{0,9})(?:\.(?:0|[1-9][0-9]{0,9})){1,3}")
MAC_CONTAINERS = set("""
AXCell AXDialog AXDocument AXGenericElement AXGroup AXList AXOutline AXRadioGroup AXRow
AXScrollArea AXSheet AXSplitGroup AXTabGroup AXTable AXToolbar AXWebArea AXWindow other
""".split())
MAC_TARGETS = set("AXButton AXCheckBox AXDisclosureTriangle AXMenuButton AXPopUpButton AXRadioButton".split())
ENTRY_FIELDS = {"path", "structure", "successCount", "failureCount", "recentLatencyMs", "lastVerifiedAt"}
VALIDATE = {
    "mac": {"static": "tests/run-all.sh unit", "desktop": "tests/run-all.sh bound",
            "prerequisite": "Use the pre-opened synthetic TestTarget on a dedicated Mac desktop."},
    "windows": {"static": "dotnet test src-windows/Wbcu.Tests/Wbcu.Tests.csproj -c Release",
                "desktop": r'.\wbcu-guitests.exe --wbcu ..\wbcu.exe --json gui-report.json',
                "prerequisite": "Use the packaged testapps on a dedicated Windows desktop."},
}


def fields(value, names):
    return isinstance(value, dict) and value.keys() == names


def integer(value, minimum=0):
    return type(value) is int and value >= minimum


def nonnegative(value):
    return integer(value) or type(value) is float and math.isfinite(value) and value >= 0


def token(value, pattern):
    return isinstance(value, str) and pattern.fullmatch(value) is not None


def path(value):
    return isinstance(value, list) and bool(value) and all(integer(n) for n in value)


def mac_shape(entry, index_key):
    indexes, structure = entry["path"], entry["structure"]
    if (not path(indexes) or index_key != "/".join(map(str, indexes)) or not isinstance(structure, list)
            or len(structure) != len(indexes) + 1):
        return False
    for offset, node in enumerate(structure):
        roles = MAC_CONTAINERS if offset < len(indexes) else MAC_TARGETS
        if (not fields(node, {"role", "childCount"}) or not isinstance(node["role"], str)
                or node["role"] not in roles or not integer(node["childCount"])
                or (offset < len(indexes) and indexes[offset] >= node["childCount"])):
            return False
    return True


def windows_shape(entry):
    indexes, roles = entry["path"], entry["roles"]
    return (path(indexes) and len(indexes) <= 16 and all(n < 2000 for n in indexes)
            and isinstance(roles, list) and len(roles) == len(indexes) + 1
            and all(integer(n, 50000) and n <= 50040 for n in roles))


def inspect_mac(data, findings, counters, high_ms):
    if (not fields(data, {"schemaVersion", "apps"}) or not integer(data["schemaVersion"])
            or data["schemaVersion"] != 2 or not isinstance(data["apps"], dict)):
        findings.append({"issue": "invalid_schema"})
        return
    for app_number, (alias, app) in enumerate(data["apps"].items(), 1):
        if (not token(alias, MAC_ALIAS) or not fields(app, {"appVersion", "entries"})
                or not token(app["appVersion"], MAC_VERSION) or not isinstance(app["entries"], dict)):
            findings.append({"app": app_number, "issue": "invalid_or_nonanonymous_app"})
            continue
        for entry_number, (key, entry) in enumerate(app["entries"].items(), 1):
            ref = {"app": app_number, "entry": entry_number}
            counters["entries"] += 1
            if not fields(entry, ENTRY_FIELDS) or not mac_shape(entry, key):
                findings.append(ref | {"issue": "invalid_structure"})
                continue
            history = entry["recentLatencyMs"]
            if (not integer(entry["successCount"], 1) or not integer(entry["failureCount"])
                    or not isinstance(history, list) or len(history) > 10 or not all(integer(t) for t in history)
                    or not nonnegative(entry["lastVerifiedAt"])):
                findings.append(ref | {"issue": "invalid_statistics"})
                continue
            counters["valid_entries"] += 1
            counters["observed_latency_samples"] += len(history)
            if entry["failureCount"] > 0:
                findings.append(ref | {"issue": "recorded_reuse_failure"})
            slow = sum(t >= high_ms for t in history)
            if slow:
                findings.append(ref | {"issue": "high_recent_latency", "samples": len(history), "above_threshold": slow})


def inspect_windows(data, findings, counters, high_ms):
    expected = {"schema", "appKey", "buildKey", "appVersion", "successes", "elements"}
    if (not fields(data, expected) or not integer(data["schema"]) or data["schema"] != 2
            or not token(data["appKey"], KEY)
            or not token(data["buildKey"], KEY) or not token(data["appVersion"], WIN_VERSION)
            or not integer(data["successes"], 1) or not isinstance(data["elements"], list)
            or not 1 <= len(data["elements"]) <= 256):
        findings.append({"issue": "invalid_schema"})
        return
    for number, entry in enumerate(data["elements"], 1):
        ref = {"entry": number}
        counters["entries"] += 1
        if not fields(entry, {"path", "roles", "successes", "lastVerifiedMs"}) or not windows_shape(entry):
            findings.append(ref | {"issue": "invalid_structure"})
        elif not integer(entry["successes"], 1) or not nonnegative(entry["lastVerifiedMs"]):
            findings.append(ref | {"issue": "invalid_statistics"})
        else:
            counters["valid_entries"] += 1
            counters["observed_latency_samples"] += 1
            if entry["lastVerifiedMs"] >= high_ms:
                findings.append(ref | {"issue": "high_last_verified_latency"})


def load(source):
    resolved = source.resolve(strict=True)
    macros = [Path.home() / ".wbcu", Path.home() / "AppData/Local/wbcu"]
    if os.environ.get("LOCALAPPDATA"):
        macros.append(Path(os.environ["LOCALAPPDATA"]) / "wbcu")
    if source.is_symlink() or any(root.resolve() in resolved.parents for root in macros):
        raise ValueError()
    if not stat.S_ISREG(resolved.stat().st_mode):
        raise ValueError()
    with resolved.open("rb") as stream:
        raw = stream.read(LIMIT + 1)
    if len(raw) > LIMIT:
        raise ValueError()
    return json.loads(raw, object_pairs_hook=unique_fields)


def unique_fields(pairs):
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError()
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mac", type=Path, action="append", default=[])
    parser.add_argument("--windows", type=Path, action="append", default=[])
    parser.add_argument("--high-ms", type=float, default=1000, help="inclusive review threshold in milliseconds")
    args = parser.parse_args()
    if not args.mac and not args.windows:
        parser.error("provide explicit detached --mac or --windows exports")
    if not math.isfinite(args.high_ms) or args.high_ms <= 0:
        parser.error("high-ms must be finite and positive")

    results = []
    unreadable = False
    for platform, files, inspect in (("mac", args.mac, inspect_mac), ("windows", args.windows, inspect_windows)):
        for number, source in enumerate(files, 1):
            findings = []
            counters = Counter(entries=0, valid_entries=0, observed_latency_samples=0)
            try:
                inspect(load(source), findings, counters, args.high_ms)
            except (OSError, ValueError, RuntimeError):
                findings.append({"issue": "input_unreadable_or_disallowed"})
                unreadable = True
            results.append({"platform": platform, "input": number, "counts": dict(counters), "findings": findings,
                            "validation": VALIDATE[platform] if findings else None})
    print(json.dumps({
        "high_ms": args.high_ms, "inputs": results,
        "limits": [
            "No commands were run. Findings are regression leads, not capability verdicts.",
            "No findings means no supported signal in these inputs, not that coverage or performance is complete.",
            "Mac tracks failures on reused entries; Windows v2 has no persisted failure count.",
            "Mac latency is a rolling window; Windows includes only the last verified latency per valid element.",
        ],
    }, indent=2))
    return 2 if unreadable else 0


if __name__ == "__main__":
    raise SystemExit(main())
