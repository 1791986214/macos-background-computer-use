#!/usr/bin/env python3
"""Show locally detected executable paths without invoking the tools."""

import json
import os
from pathlib import Path
import shutil


def locate(candidates):
    for location, path in candidates:
        if path and Path(path).is_file() and os.access(path, os.X_OK):
            return {"path": os.path.abspath(path), "detection": location}
    return {"path": None, "detection": "not_found"}


def main():
    home = Path.home()
    installations = sorted(
        (home / ".workbuddy/binaries/node/versions").glob("*/bin/agent-browser"),
        reverse=True,
    )
    print(json.dumps({
        "textutil": locate([("system", "/usr/bin/textutil")]),
        "soffice": locate([
            ("path", shutil.which("soffice")),
            ("app_bundle", "/Applications/LibreOffice.app/Contents/MacOS/soffice"),
            ("app_bundle", home / "Applications/LibreOffice.app/Contents/MacOS/soffice"),
        ]),
        "agent-browser": locate([
            ("path", shutil.which("agent-browser")),
            *(("workbuddy_installation", path) for path in installations),
        ]),
    }))


if __name__ == "__main__":
    main()
