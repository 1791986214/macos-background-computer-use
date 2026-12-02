#!/usr/bin/env python3
"""Exercise the real synthetic AppKit fixture, with independent state and isolated memory."""
import json
import math
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[2]
BINARY = Path(os.environ.get("WBCU_BIN", ROOT / "bin/wbcu"))
APP = "com.tencent.wbcu.lab"
LAB = Path("/tmp/wbcu-lab")


def run(argv, env, data=None, ok=True):
    result = subprocess.run(argv, input=data, env=env, capture_output=True, text=True, timeout=15)
    payload = json.loads(result.stdout)
    if ok and (result.returncode or not payload.get("ok")):
        raise RuntimeError(f"{argv[1:3]} {result.returncode}: {payload}")
    return payload


def quantiles(values):
    ordered = sorted(values)
    return {str(p): round(ordered[math.ceil(len(ordered) * p / 100) - 1], 2) for p in (50, 95, 99, 100)}


def main():
    with tempfile.TemporaryDirectory(prefix="wbcu-bind-") as directory:
        env = dict(os.environ, WBCU_SESSION_DIR=directory + "/sessions", WBCU_EXPERIENCE_DIR=directory + "/elements",
                   WBCU_WORKFLOW_DIR=directory + "/flows", WBCU_BIN=str(BINARY))
        def cli(*args, ok=True):
            return run([str(BINARY), *args, "--json"], env, ok=ok)
        def fixture_command(command):
            (LAB / "cmd").write_text(command)
            until = time.monotonic() + 5
            while (LAB / "cmd").exists() and time.monotonic() < until:
                time.sleep(.05)
            assert not (LAB / "cmd").exists(), command
        def event_count():
            return sum(json.loads(line).get("kind") == "btnCount.click" for line in (LAB / "events.jsonl").read_text().splitlines())
        def front():
            return next((a["bundleId"] for a in cli("apps")["apps"] if a.get("frontmost") or a.get("active")), None)
        def point():
            pos = cli("mouse-pos")
            return pos["x"], pos["y"]
        def begin():
            return cli("session","start","--app",APP,"--no-ghost","--new")["session"]["id"]
        def inspect(sid):
            return cli("session","inspect","--id",sid,"--max","300")["items"]
        def count(sid):
            item = next(x for x in inspect(sid) if x.get("identifier") == "countLabel")
            return int((item.get("value") or item.get("title")).split(" = ")[1])
        def experience_counts():
            database = json.loads(Path(env["WBCU_EXPERIENCE_DIR"], "v2.json").read_text())
            entries = list(database["apps"][APP]["entries"].values())
            assert len(entries) == 1, entries
            entry = entries[0]
            return entry["successCount"], entry["failureCount"]
        def click(sid, n):
            return cli("session","click","--id",sid,"--identifier","btnCount","--expect-el","id:countLabel",
                       "--expect",f"count = {n}","--match","strict","--focus-check")
        def workflow(command, sid):
            flags = ["--app",APP,"--version","1.0","--build","1","--step","button,status,zero,one",
                     "--step","button,status,one,two"] if command == "learn" else []
            return run([sys.executable,str(ROOT/"harnesses/workflow.py"),command,"increment","--session",sid,*flags],env,
                       data=json.dumps({"button":"btnCount","status":"id:countLabel","zero":"count = 0","one":"count = 1","two":"count = 2"}))
        sessions = []
        try:
            foreground, mouse = front(), point()
            assert foreground and foreground != APP
            sid = begin(); sessions.append(sid)
            fixture_command("reset-count"); assert count(sid) == 0
            events = event_count()
            first = click(sid,1)
            assert count(sid) == 1 and event_count() == events + 1 and first["method"] == "ax"
            assert experience_counts() == (1, 0)
            other = begin(); sessions.append(other)
            second = click(other,2)
            assert second["experience"].startswith("hit") and count(other) == 2 and event_count() == events+2, second
            assert experience_counts() == (2, 0), "candidate hit must persist the second verified success"
            fixture_command("secondWindow")
            assert not any(item.get("identifier") == "secondaryState" for item in inspect(sid))
            bad = cli("session","click","--id",sid,"--identifier","secondaryState",ok=False)
            assert not bad["ok"] and count(sid) == 2
            fixture_command("closeSecond")
            field = next(x["index"] for x in inspect(sid) if x.get("identifier") == "field")
            typed = cli("session","type","--id",sid,"--element",str(field),"--text","WBCU fixture")
            assert typed["mode"] == "axvalue" and next(x.get("value") for x in inspect(sid) if x.get("identifier") == "field") == "WBCU fixture"
            fixture_command("reset-count"); assert count(sid) == 0
            learned = workflow("learn",sid); assert count(sid) == 2
            fixture_command("reset-count"); assert count(other) == 0
            replay = workflow("replay",other); assert count(other) == 2
            assert event_count() == events + 6
            memory = Path(env["WBCU_EXPERIENCE_DIR"],"v2.json").read_text()
            serialized = memory + "".join(p.read_text() for p in Path(env["WBCU_WORKFLOW_DIR"]).glob("*.json"))
            assert not any(token in serialized for token in ("btnCount","countLabel","count = ","WBCU fixture"))
            sample_ms=[]; engine_ms=[]; hits=0
            for n in range(3,103):
                start=time.perf_counter(); result=click(other,n); sample_ms.append((time.perf_counter()-start)*1000)
                engine_ms.append(result["timing"]["totalMs"]); hits+=int(result["experience"].startswith("hit"))
                assert result["result"]=="success" and result["verificationReport"]["clickConsumed"]=="proven"
            assert count(other)==102 and event_count()==events+106
            assert experience_counts() == (102, 0)
            assert front()==foreground and point()==mouse
            print(json.dumps({"status":"PASS","direct_samples":100,"failures":0,"repeat_hits":hits,
                "engine_ms":quantiles(engine_ms),"cli_e2e_ms":quantiles(sample_ms),"cold_lookup":first["experience"],
                "repeat_lookup":second["experience"],"workflow_learn":learned,"workflow_replay":replay,
                "window_isolation":True,"physical_pointer_unchanged":True,"foreground_unchanged":True,
                "target_activated":second["targetActivated"],"fixture_clicks":106},ensure_ascii=False))
        finally:
            for sid in sessions:
                cli("session","end","--id",sid,ok=False)

if __name__=="__main__":
    main()
