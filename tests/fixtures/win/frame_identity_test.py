"""Verify live pass-through against an explicitly selected synthetic Tk fixture.

Start capture_fixture.py and the candidate Worker first. Pass the exact fixture
PID and HWND. This test owns one --new session and removes its scratch PNGs.
"""

import argparse
from collections import Counter
import ctypes
import ctypes.wintypes as wt
from datetime import datetime
import json
from pathlib import Path
import re
import struct
import subprocess
import sys
import tempfile
import time
import zlib

PALETTE = (
    (0x1E, 0x3A, 0x5F), (0x2D, 0x5A, 0x3D), (0x5F, 0x1E, 0x3A),
    (0x4A, 0x3F, 0x1E), (0x1E, 0x4F, 0x5F), (0x3F, 0x1E, 0x5F),
)


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def run(*args):
    completed = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", timeout=20)
    try:
        result = json.loads(completed.stdout)
    except ValueError as error:
        raise RuntimeError(f"{Path(args[0]).name} returned invalid JSON, exit={completed.returncode}") from error
    require(completed.returncode == 0 and result.get("ok") is True,
            f"{Path(args[0]).name} {args[1]} failed, exit={completed.returncode}, "
            f"error={result.get('errorCode', 'unknown')}")
    return result


def fixture_counter(hwnd, pid):
    user32 = ctypes.windll.user32
    owner = wt.DWORD()
    # Never read a window title until the supplied handle is confirmed to be
    # owned by the explicitly selected fixture PID.
    thread = user32.GetWindowThreadProcessId(wt.HWND(hwnd), ctypes.byref(owner))
    require(thread > 0 and owner.value == pid, "the exact fixture HWND/PID is no longer available")
    title = ctypes.create_unicode_buffer(70)
    user32.GetWindowTextW(wt.HWND(hwnd), title, len(title))
    match = re.fullmatch(r"WBCU-CAPTURE-FIXTURE #(\d+)", title.value)
    require(match, "supplied HWND is not the changing synthetic capture fixture")
    return int(match[1])


def png_color(path, width, height):
    require(0 < width <= 4096 and 0 < height <= 4096 and path.stat().st_size <= 32 * 1024 * 1024,
            "fixture PNG dimensions or size out of range")
    data = path.read_bytes()
    require(data[:8] == b"\x89PNG\r\n\x1a\n" and data[12:16] == b"IHDR"
            and data[16:29] == struct.pack(">II5B", width, height, 8, 6, 0, 0, 0)
            and data[37:41] == b"IDAT", "unexpected fixture PNG structure")
    stride = width * 4 + 1
    length = struct.unpack_from(">I", data, 33)[0]
    require(0 < length <= len(data) - 45, "invalid fixture PNG IDAT size")
    decoder = zlib.decompressobj()
    pixels = decoder.decompress(data[41:41 + length], height * stride + 1)
    require(decoder.eof and len(pixels) == height * stride, "fixture PNG pixel data invalid")
    counts = Counter()
    # Sample the inside region, where the fixture's six fixed background
    # colors occupy most pixels independently of window chrome and text.
    for y in range(height // 4, 3 * height // 4, 4):
        require(pixels[y * stride] == 0, "unexpected PNG row filter")
        for x in range(width // 4, 3 * width // 4, 4):
            start = y * stride + 1 + x * 4
            color = pixels[start:start + 3]
            if pixels[start + 3] == 255:
                counts.update([color])
    require(counts, "fixture capture has no opaque color samples")
    color, amount = counts.most_common(1)[0]
    closest = min(range(len(PALETTE)), key=lambda i: sum(abs(a - b) for a, b in zip(color, PALETTE[i])))
    require(amount >= 20 and max(abs(a - b) for a, b in zip(color, PALETTE[closest])) <= 7,
            "capture does not contain the synthetic fixture's expected background colors")
    return closest


def args():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--wbcu", required=True)
    parser.add_argument("--fast", required=True)
    parser.add_argument("--pid", type=int, required=True)
    parser.add_argument("--hwnd", type=lambda value: int(value, 0), required=True)
    return parser.parse_args()


def main():
    opts = args()
    fixture_counter(opts.hwnd, opts.pid)
    worker = run(opts.fast, "status")["data"]["pid"]
    hwnd_hex = f"0x{opts.hwnd:X}"
    attach = run(opts.wbcu, "attach", "--app", str(opts.pid), "--hwnd", hwnd_hex, "--new", "--no-ghost", "--json")
    session = attach["data"]["session"]
    require(attach.get("method") != "reuse" and session.get("hwnd") == hwnd_hex and session.get("pid") == opts.pid,
            "attach did not bind a new session to the synthetic fixture")
    sid = session["id"]
    require(re.fullmatch(r"s\d{15}[0-9a-f]{4,16}", sid), "invalid newly created session ID")
    rows = []
    try:
        with tempfile.TemporaryDirectory(prefix="wbcu-fid-") as scratch:
            for index in range(4):
                title_before = fixture_counter(opts.hwnd, opts.pid)
                output = Path(scratch) / f"frame-{index}.png"
                result = run(opts.fast, "capture", "--id", sid, "--out", str(output))
                title_after = fixture_counter(opts.hwnd, opts.pid)
                data = result["data"]
                require(result.get("method") == "graphics_capture_live" and data.get("isStale") is False
                        and data.get("targetHwnd") == hwnd_hex and data.get("targetPid") == opts.pid
                        and type(data.get("frameAgeMs")) is int and 0 <= data["frameAgeMs"] <= 600
                        and data["dpi"] > 0 and data["captureGeneration"] > 0 and data["frameId"] > 0
                        and datetime.fromisoformat(data["frameTimestamp"]).tzinfo is not None,
                        f"capture {index} lacked valid fresh WGC identity")
                color = png_color(output, data["width"], data["height"])
                plausible = {(counter - 1) % len(PALETTE)
                             for counter in range(max(1, title_before - 2), title_after + 1)}
                require(color in plausible, f"fixture color in capture {index} does not match the observed counter interval")
                rows.append((data["frameId"], data["captureGeneration"], title_after, color))
                time.sleep(0.55)
        require(run(opts.fast, "status")["data"]["pid"] == worker, "worker changed during capture")
        require(len({row[1] for row in rows}) == 1 and len({row[3] for row in rows}) > 1
                and all(b[0] > a[0] and b[2] > a[2] for a, b in zip(rows, rows[1:])),
                "fixture pixels, counter and frame sequence did not progress together on one WGC stream")
    finally:
        ended = run(opts.wbcu, "session", "end", "--id", sid, "--json")
        require(ended.get("endedSession") == sid and ended.get("ghostStopped") is True,
                "this test's session cleanup was not confirmed")
    print(json.dumps({"ok": True, "samples": len(rows), "targetHwnd": hwnd_hex, "targetPid": opts.pid,
                      "workerPid": worker, "frames": rows}))


if __name__ == "__main__":
    try:
        main()
    except (RuntimeError, OSError, ValueError, KeyError, subprocess.TimeoutExpired) as exc:
        print(f"FAIL {exc}", file=sys.stderr)
        sys.exit(1)
