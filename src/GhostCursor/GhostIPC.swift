import Foundation
import Darwin

let ghostProtocol = 2
private let maxGhostMessage = 64 * 1024

struct GhostEndpoint {
    let directory: String

    static var current: GhostEndpoint {
        let override = ProcessInfo.processInfo.environment["WBCU_GHOST_DIR"]
        return GhostEndpoint(directory: override ?? "/tmp/wbcu-ghost-v2-\(getuid())")
    }

    var socketPath: String { directory + "/cursor.sock" }

    func prepare() -> Bool {
        guard directory.hasPrefix("/"), socketAddress() != nil else { return false }
        if mkdir(directory, 0o700) == -1, errno != EEXIST { return false }
        var info = stat()
        return lstat(directory, &info) == 0 && info.st_uid == getuid()
            && (info.st_mode & S_IFMT) == S_IFDIR && (info.st_mode & 0o777) == 0o700
    }

    func lock(_ name: String, blocking: Bool) -> Int32? {
        let fd = open(directory + "/" + name, O_CREAT | O_RDWR | O_NOFOLLOW | O_CLOEXEC, 0o600)
        guard fd >= 0 else { return nil }
        var info = stat()
        guard fstat(fd, &info) == 0, info.st_uid == getuid(), (info.st_mode & S_IFMT) == S_IFREG,
              flock(fd, LOCK_EX | (blocking ? 0 : LOCK_NB)) == 0 else {
            close(fd)
            return nil
        }
        return fd
    }

    func socketAddress() -> sockaddr_un? {
        var addr = sockaddr_un()
        let bytes = Array(socketPath.utf8)
        guard bytes.count < MemoryLayout.size(ofValue: addr.sun_path) else { return nil }
        addr.sun_family = sa_family_t(AF_UNIX)
        addr.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
        withUnsafeMutableBytes(of: &addr.sun_path) { $0.copyBytes(from: bytes) }
        return addr
    }

    /// Only call while holding the daemon lock. Leave live sockets and non-socket files alone.
    func removeStaleSocket() -> Bool {
        var info = stat()
        guard lstat(socketPath, &info) == 0 else { return errno == ENOENT }
        guard info.st_uid == getuid(), (info.st_mode & S_IFMT) == S_IFSOCK,
              var addr = socketAddress() else { return false }
        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        guard fd >= 0 else { return false }
        defer { close(fd) }
        guard fcntl(fd, F_SETFL, O_NONBLOCK) == 0 else { return false }
        let result = withGhostAddress(&addr) { connect(fd, $0, $1) }
        guard result == -1, errno == ECONNREFUSED else { return false }
        return unlink(socketPath) == 0 || errno == ENOENT
    }
}

func withGhostAddress<T>(_ addr: inout sockaddr_un, _ body: (UnsafePointer<sockaddr>, socklen_t) -> T) -> T {
    withUnsafePointer(to: &addr) {
        $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
            body($0, socklen_t(MemoryLayout<sockaddr_un>.size))
        }
    }
}

func configureGhostSocket(_ fd: Int32, timeoutMs: Int) -> Bool {
    var enabled: Int32 = 1
    var timeout = timeval(tv_sec: timeoutMs / 1000, tv_usec: Int32((timeoutMs % 1000) * 1000))
    let timeoutSize = socklen_t(MemoryLayout<timeval>.size)
    return setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &enabled, socklen_t(MemoryLayout<Int32>.size)) == 0
        && setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, timeoutSize) == 0
        && setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, timeoutSize) == 0
}

func ghostPeerIsCurrentUser(_ fd: Int32) -> Bool {
    var uid: uid_t = 0
    var gid: gid_t = 0
    return getpeereid(fd, &uid, &gid) == 0 && uid == getuid()
}

func writeGhostMessage(_ message: [String: Any], to fd: Int32) -> Bool {
    guard var data = try? JSONSerialization.data(withJSONObject: message, options: [.sortedKeys]),
          data.count < maxGhostMessage else { return false }
    data.append(0x0A)
    return data.withUnsafeBytes { bytes in
        guard let base = bytes.baseAddress else { return false }
        var offset = 0
        while offset < bytes.count {
            let n = write(fd, base.advanced(by: offset), bytes.count - offset)
            if n == -1, errno == EINTR { continue }
            guard n > 0 else { return false }
            offset += n
        }
        return true
    }
}

func readGhostMessage(from fd: Int32) -> [String: Any]? {
    var data = Data()
    var buffer = [UInt8](repeating: 0, count: 4096)
    while data.count < maxGhostMessage {
        let n = read(fd, &buffer, buffer.count)
        if n == -1, errno == EINTR { continue }
        guard n > 0 else { return nil }
        let batch = buffer[..<n]
        if let newline = batch.firstIndex(of: 0x0A) {
            guard data.count + newline < maxGhostMessage else { return nil }
            data.append(contentsOf: batch[..<newline])
            return (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
        }
        data.append(contentsOf: batch)
    }
    return nil
}

@discardableResult
func ghostCall(_ payload: [String: Any], timeoutMs: Int = 900) -> [String: Any]? {
    let endpoint = GhostEndpoint.current
    // Connection alone does not create the state directory or a socket.
    guard var addr = endpoint.socketAddress(), endpoint.prepare() else { return nil }
    let fd = socket(AF_UNIX, SOCK_STREAM, 0)
    guard fd >= 0 else { return nil }
    defer { close(fd) }
    guard configureGhostSocket(fd, timeoutMs: timeoutMs),
          withGhostAddress(&addr, { connect(fd, $0, $1) }) == 0,
          ghostPeerIsCurrentUser(fd) else { return nil }
    var request = payload
    request["protocol"] = ghostProtocol
    guard writeGhostMessage(request, to: fd),
          let response = readGhostMessage(from: fd), response["protocol"] as? Int == ghostProtocol else {
        return nil
    }
    return response
}

func ghostDaemonAlive() -> Bool {
    ghostCall(["op": "ping"], timeoutMs: 120)?["ok"] as? Bool == true
}

private func ghostOverlayBundle() -> Bundle? {
    let fm = FileManager.default
    let binary = URL(fileURLWithPath: CommandLine.arguments[0]).resolvingSymlinksInPath()
    let besideBinary = binary.deletingLastPathComponent().appendingPathComponent("ThirdHandOverlay.app")
    let repoBuild = binary.deletingLastPathComponent().deletingLastPathComponent()
        .appendingPathComponent("build/ThirdHandOverlay.app")
    let installed = URL(fileURLWithPath: NSHomeDirectory())
        .appendingPathComponent(".local/share/wbcu/ThirdHandOverlay.app")
    let override = ProcessInfo.processInfo.environment["WBCU_GHOST_OVERLAY_BUNDLE"]
    let candidates = override.map { [URL(fileURLWithPath: $0)] } ?? [besideBinary, repoBuild, installed]
    for candidate in candidates {
        if let bundle = Bundle(url: candidate), ghostIsOverlayBundle(bundle),
           let executable = bundle.executableURL, fm.isExecutableFile(atPath: executable.path) {
            return bundle
        }
    }
    return nil
}

func ghostIsOverlayBundle(_ bundle: Bundle) -> Bool {
    bundle.bundleIdentifier == "com.workbuddy.thirdhand.overlay"
        && bundle.object(forInfoDictionaryKey: "LSUIElement") as? Bool == true
        && bundle.object(forInfoDictionaryKey: "WBCUGhostProtocol") as? Int == ghostProtocol
}

func withGhostLaunchLock<T>(_ body: (GhostEndpoint) -> T) -> T? {
    let endpoint = GhostEndpoint.current
    guard endpoint.prepare(), let fd = endpoint.lock("launch.lock", blocking: true) else { return nil }
    defer { close(fd) }
    return body(endpoint)
}

func ensureGhostDaemon(owner: GhostSessionOwner? = nil) -> Bool {
    guard owner?.isActive != false else { return false }
    if ghostDaemonAlive() { return true }
    return withGhostLaunchLock { endpoint in
        guard owner?.isActive != false else { return false }
        if ghostDaemonAlive() { return true }
        // An existing daemon owns cleanup even when its main thread is unresponsive.
        guard let fd = endpoint.lock("daemon.lock", blocking: false) else { return false }
        close(fd)
        guard let executable = ghostOverlayBundle()?.executableURL else { return false }
        let helper = Process()
        helper.executableURL = executable
        helper.arguments = ["ghost", "daemon"]
        helper.standardInput = FileHandle.nullDevice
        helper.standardOutput = FileHandle.nullDevice
        helper.standardError = FileHandle.nullDevice
        do { try helper.run() } catch { return false }
        for _ in 0..<40 {
            if ghostDaemonAlive() { return true }
            if !helper.isRunning { return ghostDaemonAlive() }
            usleep(50_000)
        }
        return false
    } ?? false
}

/// The daemon releases its lifetime lock only after removing its listener and window.
/// A stale socket can also be recovered while the same lock is held.
func ghostDaemonStopped(_ endpoint: GhostEndpoint, wait: Bool) -> Bool {
    for attempt in 0..<(wait ? 30 : 1) {
        if let fd = endpoint.lock("daemon.lock", blocking: false) {
            defer { close(fd) }
            return endpoint.removeStaleSocket()
        }
        if attempt < 29 && wait { usleep(50_000) }
    }
    return false
}

func stopGhostDaemon() -> [String: Any] {
    let socket = GhostEndpoint.current.socketPath
    return withGhostLaunchLock { endpoint in
        let reply = ghostCall(["op": "quit"], timeoutMs: 400)
        let stopped = ghostDaemonStopped(endpoint, wait: true)
        return ["ok": stopped, "pid": reply?["pid"] ?? 0, "stopped": stopped,
                "escalated": "", "socket": socket, "socketRemoved": stopped]
    } ?? ["ok": false, "pid": 0, "stopped": false, "escalated": "",
          "socket": socket, "socketRemoved": false]
}
