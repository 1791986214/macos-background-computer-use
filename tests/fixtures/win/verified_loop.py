"""Exercise the built CLI against a disposable native counter window on Windows."""
import argparse
import ctypes
import json
import os
from pathlib import Path
import statistics
import subprocess
import tempfile
import time
import uuid


def run(cli, *args):
    start = time.perf_counter()
    p = subprocess.run([cli, *map(str, args), "--json"], capture_output=True,
                       timeout=20, creationflags=subprocess.CREATE_NO_WINDOW)
    reply = json.loads(p.stdout)
    if p.returncode or not reply["ok"]:
        raise RuntimeError(reply.get("failureReason") or reply)
    return reply, 1000 * (time.perf_counter() - start)


def stream_request(client, *args):
    started = time.perf_counter()
    client.stdin.write(json.dumps(list(map(str, args))) + "\n")
    client.stdin.flush()
    reply = json.loads(client.stdout.readline())
    return reply, 1000 * (time.perf_counter() - started)


def title(hwnd):
    buf = ctypes.create_unicode_buffer(512)
    ctypes.windll.user32.GetWindowTextW(ctypes.c_void_p(hwnd), buf, len(buf))
    return buf.value


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cli", required=True)
    parser.add_argument("--stdio", action="store_true", help="Keep the fast client running")
    parser.add_argument("--fast", help="Test wbcuf screenshot-bound clicks")
    parser.add_argument("--fixture", required=True)
    parser.add_argument("--rounds", type=int, default=100)
    args = parser.parse_args()
    if args.stdio and not args.fast:
        parser.error("--stdio requires --fast")
    if args.rounds < 1:
        parser.error("rounds must be positive")
    task = uuid.uuid4().hex
    pipe = "wbcu-test-" + task
    os.environ["WBCU_WORKER_PIPE"] = pipe
    cli = Path(args.cli).resolve()
    fixture = subprocess.Popen([args.fixture])
    client = None
    worker = None
    sid = None
    times = {"capture": [], "click": []}
    ids = set()
    prior_frame = None
    try:
        worker = subprocess.Popen([cli, "__worker", "--pipe", pipe],
                                  creationflags=subprocess.CREATE_NO_WINDOW)
        time.sleep(1)
        attach, _ = run(cli, "attach", "--app", fixture.pid, "--new", "--no-ghost")
        session = attach["data"]["session"]
        sid = session["id"]
        hwnd = int(session["hwnd"], 16)
        if args.stdio:
            client = subprocess.Popen([args.fast, "stdio"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                      text=True, encoding="utf-8", creationflags=subprocess.CREATE_NO_WINDOW)
        def action(*argv):
            if client is None:
                return run(args.fast or cli, *argv)
            reply, elapsed = stream_request(client, *argv)
            if not reply["ok"]:
                raise RuntimeError(reply)
            return reply, elapsed

        with tempfile.TemporaryDirectory() as tmp:
            output = Path(tmp) / "frame.png"
            for count in range(1, args.rounds + 1):
                shot, elapsed = action("capture", "--id", sid, "--out", output)
                data = shot["data"]
                if (data["targetPid"] != fixture.pid or int(data["targetHwnd"], 16) != hwnd
                    or (not args.fast and not data.get("worker")) or data["width"] <= 0 or data["height"] <= 0
                    or data["isStale"] or output.read_bytes()[:8] != b"\x89PNG\r\n\x1a\n"):
                    raise RuntimeError(f"invalid capture at round {count}: {data}")
                frame = (data["captureGeneration"], data["frameId"])
                if args.fast and data["method"] == "graphics_capture_live" and frame == prior_frame:
                    raise RuntimeError(f"reused pre-click frame at round {count}")
                prior_frame = frame
                times["capture"].append(elapsed)
                if args.fast:
                    token = data.get("screenshotId")
                    if not token:
                        raise RuntimeError(f"no actionable screenshot: {data}")
                    click_args = ["click", "--id", sid, "--screenshot-id", token,
                                  "--x", 82, "--y", 70, "--task-id", task]
                    click, elapsed = action(*click_args)
                    if count == 1:
                        replay = subprocess.run([args.fast, *map(str, click_args)], capture_output=True,
                                                timeout=10, creationflags=subprocess.CREATE_NO_WINDOW)
                        if replay.returncode == 0 or json.loads(replay.stdout)["errorCode"] != "stale_screenshot":
                            raise RuntimeError("used screenshot accepted twice")
                else:
                    click, elapsed = run(cli, "click", "--id", sid, "--coord-space", "client",
                                         "--x", 60, "--y", 34, "--task-id", task)
                operation = click["data"]["operationId"]
                if (not click["frontAppPreserved"] or not click["physicalCursorPreserved"]
                    or click["data"]["taskId"] != task or operation in ids):
                    raise RuntimeError(f"input observation failed at round {count}: {click}")
                ids.add(operation)
                expected = f"按钮={count} "
                deadline = time.perf_counter() + 2
                while expected not in title(hwnd):
                    if time.perf_counter() >= deadline:
                        raise RuntimeError(f"round {count}, unexpected target title {title(hwnd)}")
                    time.sleep(.02)
                times["click"].append(elapsed)
        print(json.dumps({"rounds": len(ids), "latencyMs": {
            name: {"median": round(statistics.median(values), 1),
                   "p95": round(sorted(values)[(95 * len(values) - 1) // 100], 1)}
            for name, values in times.items()}}, indent=2))
    finally:
        try:
            if sid:
                run(cli, "session", "end", "--id", sid)
        finally:
            if client is not None:
                client.stdin.close()
                client.wait(timeout=5)
            for process in (fixture, worker):
                if process is not None and process.poll() is None:
                    process.terminate()
                    process.wait(timeout=5)


if __name__ == "__main__":
    main()
