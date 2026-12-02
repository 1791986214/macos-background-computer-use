#!/usr/bin/env python3
"""Extract local document text or verify and publish a new RTF file."""

import argparse
import json
import os
from pathlib import Path
import stat
import subprocess
import sys
import tempfile


TEXTUTIL = "/usr/bin/textutil"


class HarnessError(Exception):
    pass


def run_textutil(tool_calls, flags, content):
    tool_calls.append(TEXTUTIL)
    result = subprocess.run(
        [TEXTUTIL, *flags], input=content, capture_output=True, timeout=30, check=False
    )
    # textutil can send an error to stderr and still exit with status 0.
    if result.returncode or result.stderr:
        raise HarnessError(
            result.stderr.decode("utf-8", errors="replace").strip()
            or f"textutil exited with status {result.returncode}"
        )
    return result.stdout


def extract(tool_calls, content, document_format):
    return run_textutil(
        tool_calls,
        ["-convert", "txt", "-format", document_format, "-encoding", "UTF-8",
         "-noload", "-nostore", "-stdin", "-stdout"],
        content,
    ).decode("utf-8")


def convert(tool_calls, content, output):
    if output.suffix.lower() != ".rtf":
        raise HarnessError("output must have an .rtf extension")
    if os.path.lexists(output):
        raise FileExistsError(f"output already exists: {output}")

    # Plain text input is UTF-8. RTF represents paragraph endings as LF on readback.
    expected = content.decode("utf-8-sig").replace("\r\n", "\n").replace("\r", "\n")
    rtf = run_textutil(
        tool_calls,
        ["-convert", "rtf", "-format", "txt", "-inputencoding", "UTF-8",
         "-strip", "-stdin", "-stdout"],
        content,
    )
    with tempfile.TemporaryDirectory(prefix=".textutil-", dir=output.parent) as staging:
        staged = Path(staging) / "verified.rtf"
        staged.write_bytes(rtf)
        saved = staged.read_bytes()
        if not saved.startswith(b"{\\rtf1") or not saved.rstrip().endswith(b"}"):
            raise HarnessError("conversion output lacks an RTF header or closing brace")
        if extract(tool_calls, saved, "rtf") != expected:
            raise HarnessError("RTF readback differs from the UTF-8 source")
        # Atomic publication of the verified file fails if another writer won the name.
        os.link(staged, output)
    return {"output": str(output), "verification": "textutil_round_trip"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    actions = parser.add_subparsers(dest="action", required=True)
    read = actions.add_parser("extract")
    write = actions.add_parser("txt-to-rtf")
    for action in (read, write):
        action.add_argument("input", type=Path)
        action.add_argument("--json", action="store_true")
    write.add_argument("output", type=Path)
    args = parser.parse_args()

    tool_calls = []
    response = {"action": args.action}
    try:
        if not stat.S_ISREG(args.input.stat().st_mode):
            raise HarnessError("input must be a regular file")
        document_format = args.input.suffix.lower().removeprefix(".")
        if document_format not in {"txt", "rtf", "doc", "docx", "odt", "html", "wordml"}:
            raise HarnessError("unsupported input extension")
        content = args.input.read_bytes()
        if args.action == "extract":
            response["text"] = extract(tool_calls, content, document_format)
        else:
            if document_format != "txt":
                raise HarnessError("conversion input must have a .txt extension")
            response.update(convert(tool_calls, content, args.output))
        response["ok"] = True
    except (HarnessError, OSError, UnicodeError, subprocess.TimeoutExpired) as error:
        response.update(ok=False, error=str(error))
    response["tool_calls"] = len(tool_calls)

    if args.json:
        print(json.dumps(response))
    elif not response["ok"]:
        print(response["error"], file=sys.stderr)
    elif args.action == "extract":
        sys.stdout.buffer.write(response["text"].encode("utf-8"))
    else:
        print(response["output"])
    return 0 if response["ok"] else 1


if __name__ == "__main__":
    sys.exit(main())
