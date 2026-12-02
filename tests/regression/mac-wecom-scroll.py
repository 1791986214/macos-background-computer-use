#!/usr/bin/env python3
"""Run a reversible, window-bound AX scrollbar check. Requires an explicitly approved open chat."""
import argparse
import json
from pathlib import Path
import subprocess
import time


def run(binary, *arguments):
    result = subprocess.run([str(binary), *map(str, arguments), "--json"],
                            check=False, capture_output=True, text=True, timeout=20)
    try:
        data = json.loads(result.stdout)
    except json.JSONDecodeError:
        data = {}
    return result.returncode, data


def viewport(binary, window, contact):
    code, tree = run(binary, "ax-tree", "--window", window, "--max", 2500, "--depth", 22, "--no-actions")
    if code or tree.get("truncated"):
        raise RuntimeError("bound window AX snapshot is unavailable or incomplete")
    items = tree["items"]
    tables = [item for item in items if item["role"] == "AXTable"]
    if len(tables) < 2:
        raise RuntimeError("could not separate the chat and the sidebar tables")
    messages = max(tables, key=lambda item: item.get("w", 0))
    clip = next((item for item in items if item["path"] == messages["path"][:-1]
                 and item["role"] == "AXScrollArea"), None)
    if not clip or not any(item["role"] == "AXStaticText" and item.get("value") == contact
                           and item.get("x", 0) >= clip["x"] and item.get("y", 0) < clip["y"]
                           for item in items):
        raise RuntimeError("the approved direct-chat header is not present")
    bars = [item for item in items if item["role"] == "AXScrollBar" and item["path"][:-1] == clip["path"]
            and item.get("h", 0) > item.get("w", 0)]
    if len(bars) != 1:
        raise RuntimeError("the chat viewport does not have a uniquely identified vertical AXScrollBar")
    bar = bars[0]
    rows = [item for item in items if item["role"] == "AXRow" and item["path"][:-1] == messages["path"]]
    geometry = [{"order": row["path"][-1], "y": round(row["y"] - clip["y"], 1), "height": round(row["h"], 1)}
                for row in rows if row.get("y") is not None and row.get("h", 0) > 0
                and row["y"] < clip["y"] + clip["h"] and row["y"] + row["h"] > clip["y"]]
    return bar["index"], {"position": float(bar["value"]), "rows": geometry}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--window", type=int, required=True)
    parser.add_argument("--contact", required=True)
    parser.add_argument("--binary", type=Path, default=Path.home() / ".local/bin/wbcu")
    args = parser.parse_args()

    def inspect():
        return viewport(args.binary, args.window, args.contact)

    def scroll(index, position):
        code, payload = run(args.binary, "scroll", "--window", args.window,
                            "--element", index, "--position", position)
        return {k: payload[k] for k in ("ok", "mode", "before", "after", "requested", "verification")
                if k in payload} | {"exit": code}

    index, before = inspect()
    if before["position"] != 1:
        raise RuntimeError("the approved chat must begin at its latest position")
    original_error = None
    first = movement = restore = final = None
    try:
        first = scroll(index, .7)
        time.sleep(.25)
        _, movement = inspect()
    except RuntimeError as error:
        original_error = str(error)
    finally:
        index, current = inspect()
        if current["position"] != 1:
            restore = scroll(index, 1)
            time.sleep(.25)
        _, final = inspect()
    ok = bool(not original_error and first and first.get("ok") and movement
              and abs(movement["position"] - .7) < .001 and movement["rows"] != before["rows"]
              and restore and restore.get("ok") and final == before)
    print(json.dumps({"ok": ok, "before": before, "scroll": first, "movement": movement,
                      "restore": restore, "final": final, "error": original_error}))
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
