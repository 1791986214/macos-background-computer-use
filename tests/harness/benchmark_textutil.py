#!/usr/bin/env python3
"""Exercise document conversion on synthetic files and report wall-clock latency."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import math
from pathlib import Path
import platform
import subprocess
import sys
import tempfile
import time


ROOT = Path(__file__).resolve().parents[2]
HARNESS = ROOT / "harnesses" / "textutil.py"
TEXTUTIL = "/usr/bin/textutil"


def invoke(action, *paths, json_output=True):
    command = [sys.executable, str(HARNESS), action, *(str(path) for path in paths)]
    if json_output:
        command.append("--json")
    process = subprocess.run(command, capture_output=True, check=False, timeout=65)
    return process, json.loads(process.stdout) if json_output else process.stdout


def verify_behavior(directory):
    source = directory / "-中文 input.txt"
    source.write_bytes("\ufeffFirst line\r\n第二行 😊\r结尾\n".encode("utf-8"))
    expected = "First line\n第二行 😊\n结尾\n".encode("utf-8")
    output = directory / "new file.rtf"
    process, result = invoke("txt-to-rtf", source, output)
    assert process.returncode == 0 and result["ok"] and result["tool_calls"] == 2, result
    original = output.read_bytes()
    assert original.startswith(b"{\\rtf1") and original.rstrip().endswith(b"}")
    process, body = invoke("extract", output, json_output=False)
    assert process.returncode == 0 and body == expected
    process, result = invoke("extract", output)
    assert process.returncode == 0 and result["text"].encode("utf-8") == expected, result
    assert result["tool_calls"] == 1

    linked = directory / "dangling.rtf"
    linked.symlink_to(directory / "missing")
    for existing in (output, linked):
        process, result = invoke("txt-to-rtf", source, existing)
        assert process.returncode != 0 and not result["ok"] and result["tool_calls"] == 0, result
    assert output.read_bytes() == original and linked.is_symlink()

    empty = directory / "empty.txt"
    empty.touch()
    empty_rtf = directory / "empty.rtf"
    process, result = invoke("txt-to-rtf", empty, empty_rtf)
    assert process.returncode == 0 and result["ok"], result
    process, body = invoke("extract", empty_rtf, json_output=False)
    assert process.returncode == 0 and body == b""

    malformed = directory / "malformed.rtf"
    malformed.write_text("invalid RTF", encoding="utf-8")
    process, result = invoke("extract", malformed)
    assert process.returncode != 0 and not result["ok"] and result["tool_calls"] == 1, result

    concurrent = directory / "concurrent.rtf"
    with ThreadPoolExecutor(max_workers=2) as executor:
        attempts = list(executor.map(
            lambda _: invoke("txt-to-rtf", source, concurrent), range(2)
        ))
    assert sorted(process.returncode for process, _ in attempts) == [0, 1], attempts
    assert concurrent.read_bytes().startswith(b"{\\rtf1")
    assert list(directory.glob(".textutil-*")) == []


def benchmark(directory, repetitions):
    latencies = []
    tool_calls = 0
    failures = []
    for index in range(repetitions):
        source = directory / f"sample-{index}.txt"
        output = directory / f"sample-{index}.rtf"
        source.write_text(f"Sample {index} 中文文本\nSecond line 第二行 😊\n", encoding="utf-8")
        start = time.perf_counter()
        process, result = invoke("txt-to-rtf", source, output)
        latencies.append((time.perf_counter() - start) * 1000)
        tool_calls += result["tool_calls"]
        if not (
            process.returncode == 0 and result["ok"]
            and result["verification"] == "textutil_round_trip"
            and result["tool_calls"] == 2 and output.is_file()
        ):
            failures.append({"sample": index, "result": result})
    latencies.sort()
    return {
        "platform": platform.platform(),
        "repetitions": repetitions,
        "p50_ms": round(latencies[math.ceil(0.50 * repetitions) - 1], 2),
        "p95_ms": round(latencies[math.ceil(0.95 * repetitions) - 1], 2),
        "p99_ms": round(latencies[math.ceil(0.99 * repetitions) - 1], 2),
        "max_ms": round(latencies[-1], 2),
        "failure_rate": len(failures) / repetitions,
        "harness_calls": repetitions,
        "textutil_calls": tool_calls,
        "failures": failures,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repetitions", type=int, default=100)
    args = parser.parse_args()
    if args.repetitions < 100:
        parser.error("--repetitions must be at least 100")
    if not Path(TEXTUTIL).is_file():
        print(f"BLOCKED: {TEXTUTIL} is unavailable", file=sys.stderr)
        return 1
    with tempfile.TemporaryDirectory(prefix="third-hand-harness-") as temp:
        directory = Path(temp)
        verify_behavior(directory)
        result = benchmark(directory, args.repetitions)
    print(json.dumps(result, indent=2))
    return 1 if result["failures"] else 0


if __name__ == "__main__":
    sys.exit(main())
