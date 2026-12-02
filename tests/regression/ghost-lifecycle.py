"""Exercise the native Ghost v2 CLI and daemon without dispatching any input."""

import ctypes as ct
import json
import os
import plistlib
import signal
import socket
import subprocess
import sys
import tempfile
import time
import uuid
from pathlib import Path


class Rect(ct.Structure):
    _fields_ = [(name, ct.c_double) for name in ("x", "y", "width", "height")]


class WindowServer:
    """Inspect only the overlay window number and PID returned by this daemon."""

    def __init__(self):
        cg = ct.CDLL("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")
        cf = ct.CDLL("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")
        imageio = ct.CDLL("/System/Library/Frameworks/ImageIO.framework/ImageIO")
        self.url = self.bind(cf, "CFURLCreateFromFileSystemRepresentation", ct.c_void_p,
                             ct.c_void_p, ct.c_char_p, ct.c_long, ct.c_bool)
        self.image_source = self.bind(imageio, "CGImageSourceCreateWithURL", ct.c_void_p,
                                      ct.c_void_p, ct.c_void_p)
        self.image = self.bind(imageio, "CGImageSourceCreateImageAtIndex", ct.c_void_p,
                               ct.c_void_p, ct.c_size_t, ct.c_void_p)
        self.width = self.bind(cg, "CGImageGetWidth", ct.c_size_t, ct.c_void_p)
        self.height = self.bind(cg, "CGImageGetHeight", ct.c_size_t, ct.c_void_p)
        self.colorspace = self.bind(cg, "CGColorSpaceCreateDeviceRGB", ct.c_void_p)
        self.bitmap = self.bind(cg, "CGBitmapContextCreate", ct.c_void_p,
                                ct.c_void_p, ct.c_size_t, ct.c_size_t, ct.c_size_t,
                                ct.c_size_t, ct.c_void_p, ct.c_uint32)
        self.draw_image = self.bind(cg, "CGContextDrawImage", None, ct.c_void_p, Rect, ct.c_void_p)
        self.window_info = self.bind(cg, "CGWindowListCopyWindowInfo", ct.c_void_p, ct.c_uint32, ct.c_uint32)
        self.display = self.bind(cg, "CGMainDisplayID", ct.c_uint32)
        self.bounds = self.bind(cg, "CGDisplayBounds", Rect, ct.c_uint32)
        self.serialize = self.bind(cf, "CFPropertyListCreateData", ct.c_void_p,
                                   ct.c_void_p, ct.c_void_p, ct.c_long, ct.c_ulong, ct.c_void_p)
        self.length = self.bind(cf, "CFDataGetLength", ct.c_long, ct.c_void_p)
        self.bytes = self.bind(cf, "CFDataGetBytePtr", ct.c_void_p, ct.c_void_p)
        self.release = self.bind(cf, "CFRelease", None, ct.c_void_p)

    @staticmethod
    def bind(library, name, result, *args):
        fn = getattr(library, name)
        fn.restype = result
        fn.argtypes = args
        return fn

    def overlay(self, state):
        number = state.get("windowNumber", 0)
        if not isinstance(number, int) or number <= 0:
            return None
        # kCGWindowListOptionIncludingWindow. It queries exactly one window.
        windows = self.window_info(1 << 3, number)
        if not windows:
            return None
        try:
            data = self.serialize(None, windows, 100, 0, None)
            assert data, "WindowServer metadata could not be decoded"
            try:
                rows = plistlib.loads(ct.string_at(self.bytes(data), self.length(data)))
            finally:
                self.release(data)
        finally:
            self.release(windows)
        return next((row for row in rows if row.get("kCGWindowOwnerPID") == state["pid"]
                     and row.get("kCGWindowNumber") == number), None)

    def shown(self, state):
        return bool((self.overlay(state) or {}).get("kCGWindowIsOnscreen"))

    def drawing(self, path):
        name = os.fsencode(path)
        resources = []

        def retain(pointer):
            assert pointer, f"could not read overlay image {path.name}"
            resources.append(pointer)
            return pointer

        try:
            url = retain(self.url(None, name, len(name), False))
            source = retain(self.image_source(url, None))
            img = retain(self.image(source, 0, None))
            width, height = self.width(img), self.height(img)
            buf = (ct.c_uint8 * (width * height * 4))()
            colorspace = retain(self.colorspace())
            # 32-bit big-endian, premultiplied alpha last, giving explicit RGBA bytes.
            context = retain(self.bitmap(buf, width, height, 8, width * 4, colorspace, (4 << 12) | 1))
            self.draw_image(context, Rect(0, 0, width, height), img)
            colored = purple = 0
            for r, g, b, a in zip(buf[0::4], buf[1::4], buf[2::4], buf[3::4]):
                if a > 40 and max(r, g, b) > 40:
                    colored += 1
                    purple += r > g + 20 and b > g + 20
            return colored, purple
        finally:
            for resource in reversed(resources):
                self.release(resource)

    def center(self):
        rect = self.bounds(self.display())
        return {"x": rect.x + rect.width / 2, "y": rect.y + rect.height / 2}


def wait_for(description, predicate, timeout=5):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        item = predicate()
        if item:
            return item
        time.sleep(0.04)
    raise AssertionError(description)


def live_process(pid):
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    return True


class Regression:
    def __init__(self, binary, overlay, app, version, state):
        self.binary = binary
        self.state = state
        self.app = app
        self.version = version
        self.overlay_binary = overlay / "Contents/MacOS/wbcu"
        self.socket_path = state / "ghost/cursor.sock"
        self.sessions = state / "sessions"
        self.env = {**os.environ, "WBCU_GHOST_DIR": str(self.socket_path.parent),
                    "WBCU_SESSION_DIR": str(self.sessions), "WBCU_GHOST_EXIT_AFTER": "4",
                    "WBCU_GHOST_OVERLAY_BUNDLE": str(overlay)}
        self.ws = WindowServer()
        self.daemon = None
        self.skipped = 0

    def cli(self, *args, expected_ok=True):
        completed = subprocess.run([self.binary, *args, "--json"], env=self.env, timeout=8,
                                   capture_output=True, text=True)
        try:
            report = json.loads(completed.stdout)
        except ValueError as error:
            raise AssertionError(f"Invalid native reply for {args}: {completed.stderr!r}") from error
        assert (completed.returncode == 0) == expected_ok, (args, completed.returncode, report)
        assert report.get("ok") is expected_ok, (args, report)
        return report

    def connect(self):
        stream = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        stream.settimeout(2)
        try:
            stream.connect(str(self.socket_path))
        except OSError:
            stream.close()
            raise
        return stream

    @staticmethod
    def frame(op, **fields):
        return (json.dumps({"protocol": 2, "op": op, **fields}) + "\n").encode()

    def ipc(self, op, **fields):
        with self.connect() as stream:
            stream.sendall(self.frame(op, **fields))
            with stream.makefile("rb") as reader:
                reply = json.loads(reader.readline())
        assert reply.get("protocol") == 2 and reply.get("pid") == self.daemon, reply
        return reply

    def start(self):
        start = self.cli("ghost", "start")
        assert start.get("alive") is True and start.get("socket") == str(self.socket_path), start
        with self.connect() as stream:
            stream.sendall(self.frame("ping"))
            with stream.makefile("rb") as reader:
                reply = json.loads(reader.readline())
        assert reply.get("protocol") == 2 and reply.get("ok") is True, reply
        self.daemon = reply["pid"]
        assert self.daemon > 1 and live_process(self.daemon)
        assert (self.socket_path.stat().st_mode & 0o777) == 0o600
        return self.daemon

    def stop(self):
        pid = self.daemon
        report = self.cli("ghost", "stop")
        assert report.get("stopped") is True and report.get("socketRemoved") is True, report
        assert not self.socket_path.exists()
        if pid is not None:
            wait_for("daemon still exists after stop", lambda: not live_process(pid))
        self.daemon = None

    def expect_hidden(self, state):
        assert state.get("shown") is False, state
        wait_for("an owned Ghost window remained onscreen", lambda: not self.ws.shown(state), timeout=2)

    def expect_shown(self, state):
        assert state.get("shown") is True and state.get("suppressed") is False, state
        def settled_panel():
            current = self.ipc("state")
            if current.get("phase") == "moving":
                return None
            panel = self.ws.overlay(current)
            if not panel or not panel.get("kCGWindowIsOnscreen"):
                return None
            return panel, current

        window, state = wait_for("Ghost claimed shown but no settled WindowServer overlay was onscreen",
                                 settled_panel, timeout=1.5)
        assert window["kCGWindowLayer"] == 102, window["kCGWindowLayer"]
        bounds = window["kCGWindowBounds"]
        assert (bounds["Width"], bounds["Height"]) == (126, 126), bounds
        assert (bounds["X"], bounds["Y"]) == (state["winCGX"], state["winCGY"]), (bounds, state)

    def check(self, label):
        print(f"PASS {label}")

    def skip(self, reason):
        self.skipped += 1
        print(f"SKIP {reason}")

    def session(self):
        report = self.cli("session", "start", "--new", f"--app={self.app}")
        assert report.get("reused") is False, report
        return report["session"]

    @staticmethod
    def owner(session):
        return {key: session[key] for key in ("id", "createdAt")}

    def token(self, session):
        return {"action": str(uuid.uuid4()).upper(), "actionStartedAt": time.monotonic_ns(),
                "owner": self.owner(session)}

    def anchor(self, session, token, local_x, local_y):
        state = self.ipc("goto", **token, windowId=session["windowId"], pid=session["pid"],
                         localX=local_x, localY=local_y, label="Ghost regression")
        assert state["ok"] and state["anchored"] and state["windowId"] == session["windowId"], state
        assert state["action"] == token["action"] and state["owner"] == token["owner"], state
        assert (state["localX"], state["localY"]) == (local_x, local_y), state
        return state

    def transport_and_render(self, can_capture):
        pid = self.start()
        self.expect_hidden(self.ipc("state"))

        # A visual-only move is not input injection. WindowServer confirms the
        # actual owned panel rather than relying on the daemon's own `shown`.
        visual = self.ipc("goto", **self.ws.center(), label="Ghost regression")
        assert visual.get("visible") is True and visual.get("anchored") is False, visual
        self.expect_shown(visual)
        if can_capture:
            # A WindowServer surface can be transparent. Capture only this verified
            # owned window and check that the real drawing contains purple pixels.
            number = visual["windowNumber"]
            png = self.state / "overlay.png"
            self.cli("shot", f"--window={number}", f"--out={png}")
            colored, purple = self.ws.drawing(png)
            assert colored > 10 and purple > 10, ("owned overlay capture lacks drawn purple pixels", colored, purple)
            self.check(f"isolated overlay capture contains {purple} purple pixels")
        else:
            self.skip("overlay pixel check requires Screen Recording permission")
        self.expect_hidden(self.ipc("hide"))
        self.check("WindowServer confirmed an actual layer-102, 126×126 private overlay and its removal")

        with self.connect() as stream:
            stream.sendall(b'{"protocol":2,"op":"qu')
        with self.connect() as stream:
            stream.sendall(self.frame("ping"))
        assert self.ipc("ping")["ok"]
        self.check("partial-client disconnect and reply-side disconnect leave the daemon healthy")

        with self.connect() as stream:
            stream.sendall(b'{"protocol":2')
            started = time.monotonic()
            assert stream.recv(1) == b""
            elapsed = time.monotonic() - started
            assert 0.2 < elapsed < 1.5, elapsed
        assert self.ipc("ping")["ok"]
        self.check(f"incomplete IPC frame expired in {elapsed:.2f}s without stopping the daemon")

        # Only the PID attested by our private socket is ever signalled.
        visual = self.ipc("goto", **self.ws.center())
        self.expect_shown(visual)
        assert self.ipc("ping")["pid"] == pid
        os.kill(pid, signal.SIGKILL)
        wait_for("SIGKILL did not terminate the private daemon", lambda: not live_process(pid))
        wait_for("overlay remained after SIGKILL", lambda: not self.ws.shown(visual))
        assert self.socket_path.is_socket(), "SIGKILL did not leave an actual stale socket"
        assert self.start() != pid
        self.expect_hidden(self.ipc("state"))
        self.stop()
        self.check("SIGKILL left a stale socket, restart replaced it, and scoped stop reaped the daemon")

    def lifecycle(self):
        a = self.session()
        b = self.session()
        assert a["id"] != b["id"] and a["windowId"] == b["windowId"] and a["pid"] == b["pid"]

        # Exercise public CLI cursor and end. Whether the panel is orderable
        # depends on the user's existing window layout. No window is focused/moved.
        width = int(a["windowFrame"]["w"])
        height = int(a["windowFrame"]["h"])
        cli_cursor = self.cli("session", "cursor", f"--id={a['id']}", f"--x={width // 2}", f"--y={height // 2}")
        assert cli_cursor["session"] == a["id"] and cli_cursor["cursor"]["owner"] == self.owner(a)
        self.daemon = cli_cursor["cursor"]["pid"]
        anchored = self.ipc("state")
        if anchored["suppressed"]:
            self.expect_hidden(anchored)
            for x, y in ((width // 4, height // 4), (width * 3 // 4, height // 4),
                         (width // 4, height * 3 // 4), (width * 3 // 4, height * 3 // 4)):
                anchored = self.anchor(a, self.token(a), x, y)
                if not anchored["suppressed"]:
                    break
        if anchored["suppressed"]:
            self.skip("anchored on-screen rendering because the current layout suppresses all sampled target points")
        else:
            self.expect_shown(anchored)
            self.check("anchored target panel is onscreen when the target point is exposed")

        token_a, token_b = self.token(a), self.token(b)
        # A known out-of-window point must be suppressed independently of desktop arrangement.
        suppressed = self.anchor(a, token_a, -20, -20)
        assert suppressed["visible"] is True and suppressed["suppressed"] is True, suppressed
        self.expect_hidden(suppressed)
        self.anchor(b, token_b, -20, -20)
        current = self.ipc("press", **token_b, label="B")
        assert current["ok"] is True and current["phase"] == "pressing", current
        for op in ("press", "feedback", "hide"):
            stale = self.ipc(op, **token_a, label="stale A")
            assert stale.get("ok") is False and stale.get("error") == "stale_action", stale
        stale_replay = self.ipc("goto", **token_a, windowId=a["windowId"], pid=a["pid"], localX=-20, localY=-20)
        assert stale_replay.get("error") == "stale_action", stale_replay
        current = self.ipc("state")
        assert current["owner"] == self.owner(b) and current["label"] == "B", current
        ended = self.cli("session", "end", f"--id={a['id']}")
        assert ended["remaining"] == 1 and ended["cursorCleared"] is True and not ended["cursorDaemonStopped"], ended
        assert self.ipc("state")["owner"] == self.owner(b)
        deleted = self.token(a)
        replay = self.ipc("goto", **deleted, windowId=a["windowId"], pid=a["pid"], localX=-20, localY=-20)
        assert replay.get("error") == "stale_action", replay
        self.check("same-target A/B ownership, suppression, rejected stale feedback/replay and ending A leaves B intact")

        # Cancel the active owner after press, without sending feedback.
        current_token = self.token(b)
        self.anchor(b, current_token, width // 2, height // 2)
        previous = self.ipc("press", **current_token)
        assert previous.get("phase") == "pressing", previous
        pid = self.daemon
        ended = self.cli("session", "end", f"--id={b['id']}")
        assert ended.get("ended") == b["id"] and ended.get("remaining") == 0, ended
        assert all(ended.get(field) is True for field in
                   ("cursorCleared", "cursorHidden", "cursorDaemonStopped")), ended
        assert not self.socket_path.exists()
        wait_for("last-session daemon did not exit", lambda: not live_process(pid))
        wait_for("last-session overlay not removed", lambda: not self.ws.shown(previous))
        self.daemon = None
        self.check("normal last-session end clears and stops the owned overlay, including cancellation before feedback")

    def abandoned_action(self):
        session = self.session()
        pid = self.start()
        token = self.token(session)
        self.anchor(session, token, -20, -20)
        started = time.monotonic()
        # Simulate a client lost after a complete command but before reading its reply.
        with self.connect() as stream:
            stream.sendall(self.frame("press", **token))
        assert self.ipc("state").get("phase") == "pressing"
        hidden = wait_for("abandoned pressing action did not time out", self.idle_state, timeout=3.5)
        elapsed = time.monotonic() - started
        assert elapsed > 1.0 and hidden.get("owner") is None
        self.expect_hidden(hidden)
        wait_for("idle daemon watchdog did not exit", lambda: not live_process(pid), timeout=6)
        assert not self.socket_path.exists()
        self.daemon = None
        ended = self.cli("session", "end", f"--id={session['id']}")
        assert ended["cursorCleared"] and ended["cursorDaemonStopped"], ended
        self.check(f"lost client after press timed out in {elapsed:.2f}s, retired its owner, and watchdog exited")

    def idle_state(self):
        state = self.ipc("state")
        return state if state.get("visible") is False else None

    def unresponsive_end(self):
        session = self.session()
        pid = self.start()
        token = self.token(session)
        self.anchor(session, token, -20, -20)
        assert self.ipc("ping")["pid"] == pid
        os.kill(pid, signal.SIGSTOP)
        try:
            ended = self.cli("session", "end", f"--id={session['id']}", expected_ok=False)
            assert ended.get("ended") == session["id"] and ended.get("remaining") == 0, ended
            assert ended.get("cursorCleared") is False and ended.get("cursorDaemonStopped") is False, ended
        finally:
            os.kill(pid, signal.SIGCONT)
        assert not (self.sessions / f"{session['id']}.json").exists()
        wait_for("delayed scoped cleanup did not retire the daemon", lambda: not live_process(pid), timeout=6)
        assert not self.socket_path.exists()
        self.daemon = None
        self.check("unresponsive daemon makes end report failure; the queued cleanup completes after resume")

    def run(self):
        expected = self.version
        for executable in (self.binary, self.overlay_binary):
            actual = subprocess.check_output([executable, "version"], env=self.env, text=True, timeout=5).strip()
            expected = expected or actual
            assert actual == expected, f"{executable} version {actual!r}, expected {expected!r}"
        print(f"Ghost v2 candidate {expected} with target {self.app}")
        permissions = self.cli("perm")
        self.transport_and_render(permissions.get("screenRecording") is True)
        if permissions.get("accessibility") is not True:
            self.skip("session lifecycle requires Accessibility permission for the candidate")
            return
        apps = self.cli("apps")
        if not any(self.app in (app.get("bundleId"), app.get("name"), str(app.get("pid"))) for app in apps["apps"]):
            self.skip(f"session lifecycle requires the already-open test target {self.app}")
            return
        self.lifecycle()
        self.abandoned_action()
        self.unresponsive_end()


def main():
    binary, overlay = map(lambda value: Path(value).resolve(), sys.argv[1:3])
    with tempfile.TemporaryDirectory(prefix="wbcu-gtest-", dir="/tmp") as tmp:
        suite = Regression(binary, overlay, *sys.argv[3:5], Path(tmp))
        try:
            suite.run()
        finally:
            if suite.daemon is not None or suite.socket_path.exists():
                suite.stop()
        if suite.skipped:
            print(f"INCOMPLETE {suite.skipped} check(s) skipped")


if __name__ == "__main__":
    main()
