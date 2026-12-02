import Foundation
import AppKit
import CoreGraphics
import ApplicationServices

// MARK: - 会话层（MacBackgroundSession）
//
// 目标：把「窗口捕获 / UI 识别 / 后台投递 / 虚拟光标 / 结果验证」串成一个
// 可复用、可持久、可断言的会话对象，任何 WorkBuddy 工作流都通过同一套入口调用，
// 不必各自重写后台点击逻辑。
//
// 设计取舍：
//   * 不常驻 daemon —— 状态落盘到 ~/.wbcu/sessions/<id>.json，
//     每次子命令重新加载。崩溃/超时不会留下半死进程，也不会丢会话。
//   * 每个命令独立进程 → 天然具备错误隔离，单条命令挂掉不影响会话。
//   * Ghost Cursor 仍是独立 daemon（可视化层），会话只负责通知它去哪。

struct CUError {
    static let permissionDenied = "permission_denied"
    static let windowNotFound = "window_not_found"
    static let targetGone = "target_gone"
    static let noPressableElement = "no_pressable_element"
    static let unsupportedBackgroundClick = "unsupported_background_click"
    static let noObservableChange = "no_observable_change"
    static let sessionNotFound = "session_not_found"
    static let badRequest = "bad_request"
}

// MARK: - 会话状态

struct SessionState {
    var id: String
    var bundleId: String
    var appName: String
    var pid: pid_t
    var windowId: CGWindowID
    var windowFrame: CGRect
    var createdAt: Double
    var ghostEnabled: Bool
    var captureCount: Int
    var actionCount: Int
    var lastFingerprint: String
    var lastVerification: String

    func toDict() -> [String: Any] {
        [
            "id": id,
            "bundleId": bundleId,
            "appName": appName,
            "pid": Int(pid),
            "windowId": Int(windowId),
            "windowFrame": ["x": windowFrame.minX, "y": windowFrame.minY,
                            "w": windowFrame.width, "h": windowFrame.height],
            "createdAt": createdAt,
            "ageSeconds": Int(Date().timeIntervalSince1970 - createdAt),
            "ghostEnabled": ghostEnabled,
            "captureCount": captureCount,
            "actionCount": actionCount,
            "lastFingerprint": lastFingerprint,
            "lastVerification": lastVerification
        ]
    }

    static func from(_ d: [String: Any]) -> SessionState? {
        guard let id = d["id"] as? String,
              let bid = d["bundleId"] as? String,
              let pidValue = d["pid"] as? Int, let pid = pid_t(exactly: pidValue), pid > 0,
              let winValue = d["windowId"] as? Int, let wid = CGWindowID(exactly: winValue), wid > 0,
              let created = d["createdAt"] as? Double, created.isFinite, validSessionID(id),
              let f = d["windowFrame"] as? [String: Any] else { return nil }
        let frame = CGRect(x: (f["x"] as? Double) ?? 0, y: (f["y"] as? Double) ?? 0,
                           width: (f["w"] as? Double) ?? 0, height: (f["h"] as? Double) ?? 0)
        return SessionState(
            id: id, bundleId: bid,
            appName: (d["appName"] as? String) ?? bid,
            pid: pid_t(pid), windowId: CGWindowID(wid), windowFrame: frame,
            createdAt: created,
            ghostEnabled: (d["ghostEnabled"] as? Bool) ?? true,
            captureCount: (d["captureCount"] as? Int) ?? 0,
            actionCount: (d["actionCount"] as? Int) ?? 0,
            lastFingerprint: (d["lastFingerprint"] as? String) ?? "",
            lastVerification: (d["lastVerification"] as? String) ?? "not_requested"
        )
    }
}

struct GhostSessionOwner: Equatable {
    let id: String
    let createdAt: Double

    init(_ session: SessionState) {
        id = session.id
        createdAt = session.createdAt
    }

    init?(_ value: Any) {
        guard let fields = value as? [String: Any], let id = fields["id"] as? String,
              validSessionID(id),
              let createdAt = fields["createdAt"] as? Double, createdAt.isFinite else { return nil }
        self.id = id
        self.createdAt = createdAt
    }

    var dict: [String: Any] { ["id": id, "createdAt": createdAt] }

    var isActive: Bool { loadSession(id)?.createdAt == createdAt }

    func matches(window: CGWindowID?, pid: pid_t) -> Bool {
        guard let session = loadSession(id), session.createdAt == createdAt else { return false }
        return session.windowId == window && session.pid == pid
    }
}

func sessionsDir() -> URL {
    let override = ProcessInfo.processInfo.environment["WBCU_SESSION_DIR"]
    let d = override.map { URL(fileURLWithPath: $0) } ?? stateDir().appendingPathComponent("sessions")
    try? FileManager.default.createDirectory(at: d, withIntermediateDirectories: true)
    return d
}

func validSessionID(_ value: String) -> Bool {
    !value.isEmpty && value.utf8.count <= 128 && value.utf8.allSatisfy {
        (65...90).contains($0) || (97...122).contains($0) || (48...57).contains($0) || $0 == 45 || $0 == 95
    }
}

func sessionPath(_ id: String) -> URL { sessionsDir().appendingPathComponent("\(id).json") }

private func withSessionLock<T>(_ body: () -> T) -> T? {
    let path = sessionsDir().appendingPathComponent(".sessions.lock").path
    let fd = open(path, O_CREAT | O_RDWR | O_NOFOLLOW | O_CLOEXEC, 0o600)
    guard fd >= 0 else { return nil }
    defer { close(fd) }
    guard flock(fd, LOCK_EX) == 0 else { return nil }
    return body()
}

@discardableResult
func saveSession(_ session: SessionState, creating: Bool = false, action: Bool = false, capture: Bool = false) -> Bool {
    withSessionLock {
        let previous = loadSession(session.id)
        if creating {
            guard previous == nil else { return false }
        } else {
            // An action that began before session end cannot recreate the deleted owner.
            guard previous?.createdAt == session.createdAt else { return false }
        }
        var next = previous ?? session
        next.windowFrame = session.windowFrame
        if action {
            next.actionCount += 1
            next.lastVerification = session.lastVerification
            next.lastFingerprint = session.lastFingerprint
        }
        if capture { next.captureCount += 1 }
        return writeSession(next)
    } ?? false
}

private func writeSession(_ session: SessionState) -> Bool {
    do {
        let data = try JSONSerialization.data(withJSONObject: session.toDict(), options: [.prettyPrinted, .sortedKeys])
        try data.write(to: sessionPath(session.id), options: .atomic)
        return true
    } catch { return false }
}

func loadSession(_ id: String) -> SessionState? {
    guard validSessionID(id), let d = try? Data(contentsOf: sessionPath(id)),
          let o = try? JSONSerialization.jsonObject(with: d) as? [String: Any] else { return nil }
    return SessionState.from(o)
}

func allSessions() -> [SessionState] {
    let urls = (try? FileManager.default.contentsOfDirectory(at: sessionsDir(),
                includingPropertiesForKeys: nil)) ?? []
    return urls.filter { $0.pathExtension == "json" }.compactMap { u -> SessionState? in
        guard let d = try? Data(contentsOf: u),
              let o = try? JSONSerialization.jsonObject(with: d) as? [String: Any] else { return nil }
        return SessionState.from(o)
    }.sorted { $0.createdAt < $1.createdAt }
}

/// 清理失效会话文件。
///
/// 为什么需要：`session end` 只在正常收尾时调用；测试中断、进程被杀、任务半途放弃
/// 都会留下状态文件。实测一周下来堆了 15 个，全指向已经关掉的计算器窗口。
/// 它们不影响功能（`--app` 寻址只看存活会话），但会让 `session list` 变脏，
/// 也会让「复用」逻辑每次多读几份 JSON。
///
/// 规则：目标进程/窗口已消失 → 删；或者年龄超过 24h → 删（哪怕还活着，也早就不该复用了）。
func pruneSessions(maxAgeSeconds: Int = 24 * 3600, dryRun: Bool = false) -> (removed: Int, kept: Int) {
    var removed = 0, kept = 0
    for s in allSessions() {
        let age = Int(Date().timeIntervalSince1970 - s.createdAt)
        let deadTarget = !sessionTargetAlive(s)
        if deadTarget || age > maxAgeSeconds {
            if dryRun || withSessionLock({
                guard GhostSessionOwner(s).isActive else { return false }
                return (try? FileManager.default.removeItem(at: sessionPath(s.id))) != nil
            }) == true {
                removed += 1
            } else {
                kept += 1
            }
        } else {
            kept += 1
        }
    }
    return (removed, kept)
}

/// 找出「同一个 App 还活着的会话」，新的优先。
///
/// 为什么需要它：Agent 每做一步就可能重新 `session start` 一次。以前每次都新建 id、
/// 重算整树指纹、重新拉 ghost daemon —— 每一步都在重复初始化，还容易把
/// 「打开应用」这一步重跑一遍（那是真正抢前台的动作）。
/// 有了复用，一个任务全程只有一个会话，初始化只做一次。
func liveSession(forBundleId bid: String, pid: pid_t? = nil, window: Int? = nil, noGhost: Bool = false) -> SessionState? {
    allSessions()
        .filter { $0.bundleId == bid && (pid == nil || $0.pid == pid) && (window == nil || Int($0.windowId) == window) && (!noGhost || !$0.ghostEnabled) && sessionTargetAlive($0) }
        .max { $0.createdAt < $1.createdAt }
}

// MARK: - 目标解析与存活检查

/// 目标进程是否还活着、窗口是否还在（决定 target_gone）
func sessionTargetAlive(_ s: SessionState) -> Bool {
    guard let app = NSRunningApplication(processIdentifier: s.pid), !app.isTerminated,
          (app.bundleIdentifier ?? s.bundleId) == s.bundleId else { return false }
    let wins = listCGWindows(onScreenOnly: false)
    return wins.contains { $0.id == s.windowId && $0.pid == s.pid }
}

/// 窗口移动/缩放后刷新 frame（Ghost 跟随与坐标换算都依赖它）
func refreshSessionWindow(_ s: inout SessionState) -> Bool {
    guard let app = NSRunningApplication(processIdentifier: s.pid), !app.isTerminated,
          (app.bundleIdentifier ?? s.bundleId) == s.bundleId,
          let rec = listCGWindows(onScreenOnly: false).first(where: { $0.id == s.windowId && $0.pid == s.pid }) else { return false }
    s.windowFrame = rec.bounds
    return true
}

/// 找到某 app 的主窗口（排除共享指示器那种 AXDialog 附属窗）
func resolveMainWindow(pid: pid_t) -> (CGWindowID, CGRect)? {
    if let wid = mainWindowId(for: pid),
       let rec = listCGWindows(onScreenOnly: false).first(where: { $0.id == wid }) {
        return (wid, rec.bounds)
    }
    guard let best = pickMainWindowRecord(listCGWindows(onScreenOnly: false), pid: pid)
    else { return nil }
    return (best.id, best.bounds)
}

/// 会话内按 index 取元素：必须复用与 ax-tree 相同的快照路径
func sessionElement(_ s: SessionState, index: Int) -> AXUIElement? {
    guard let paths = loadSnapshotPaths(s.pid, windowID: s.windowId), index >= 0, index < paths.count else { return nil }
    return elementAt(pid: s.pid, path: paths[index], windowID: s.windowId)
}

/// 读取整个 AX 树里的所有非空文本值（用于 --expect 断言）
func sessionTextValues(_ s: SessionState, maxNodes: Int = 800) -> [String] {
    let snap = walkAX(pid: s.pid, maxDepth: 12, maxNodes: maxNodes, includeActions: false, skipMenuBar: true, windowID: s.windowId)
    return snap.items.compactMap { it in
        let v = it.value.trimmingCharacters(in: .whitespacesAndNewlines)
        return v.isEmpty ? nil : v
    }
}

// MARK: - 会话命令

func cmdSession(_ args: Args) {
    gJSONMode = args.flag("json")
    gPretty = args.flag("pretty")
    let sub = args.positional.first ?? "list"

    switch sub {
    case "start": sessionStart(args)
    case "list":  sessionList()
    case "state": sessionState(args)
    case "capture": sessionCapture(args)
    case "inspect": sessionInspect(args)
    case "click": sessionClick(args)
    case "type":  sessionType(args)
    case "key":   sessionKey(args)
    case "cursor": sessionCursor(args)
    case "verify": sessionVerify(args)
    case "end":   sessionEnd(args)
    case "prune": sessionPrune(args)
    case "rebind": sessionRebind(args)
    default:
        emitText("""
        wbcu session <start|list|state|capture|inspect|click|type|key|cursor|verify|end|prune|rebind>

        示例：
          wbcu session start --app com.apple.calculator
          wbcu session capture --id s1 --out /tmp/w.png
          wbcu session inspect --id s1 --max 40
          wbcu session click   --id s1 --x 300 --y 400 --label "7"
          wbcu session click   --id s1 --text "全部清除" --exact
          wbcu session verify  --id s1 --expect 15
          wbcu session end     --id s1
        """)
        exit(0)
    }
}

private func needSession(_ args: Args) -> SessionState {
    // 允许用 --app 直接寻址：命中活着的会话就复用，否则现建一个。
    // 这样 Agent 不必记住 id，也就不容易「忘了 id → 重新 start → 重新拉窗口」。
    if args.str("id") == nil, let token = args.str("app") {
        guard let app = findRunningApp(token) else {
            emitError(CUError.windowNotFound, "应用未运行: \(token)")
        }
        let bid = app.bundleIdentifier ?? token
        if var live = liveSession(forBundleId: bid, pid: app.processIdentifier, window: args.int("window"), noGhost: args.flag("no-ghost")) {
            _ = refreshSessionWindow(&live)
            return live
        }
        return createSession(app: app, bundleId: bid, args: args)
    }
    guard let id = args.str("id") else {
        emitError(CUError.badRequest, "缺少 --id（先用 wbcu session start）")
    }
    guard var s = loadSession(id) else {
        emitError(CUError.sessionNotFound, "会话不存在: \(id)")
    }
    guard refreshSessionWindow(&s) else {
        emitError(CUError.targetGone, "绑定的目标进程或窗口已关闭")
    }
    return s
}

// Only an explicit, same-application window may become the new generation of a session.
private func sessionRebind(_ args: Args) {
    guard let id = args.str("id"), let original = loadSession(id),
          let text = args.str("window"), let wid = CGWindowID(text), wid > 0 else {
        emitError(CUError.badRequest, "需要原会话 --id 和新的明确窗口 --window")
    }
    guard let win = listCGWindows(onScreenOnly: false).first(where: { $0.id == wid && $0.layer == 0 }),
          let app = NSRunningApplication(processIdentifier: win.pid), app.bundleIdentifier == original.bundleId,
          axWindowElement(pid: win.pid, windowID: wid) != nil else {
        emitError(CUError.windowNotFound, "目标窗口不属于原应用或已关闭")
    }
    enforceGuard(pid: win.pid, action: "session rebind")
    let old = GhostSessionOwner(original)
    var updated = original
    let changed = original.pid != win.pid || original.windowId != wid
    if changed {
        updated.pid = win.pid
        updated.windowId = wid
        updated.windowFrame = win.bounds
        updated.createdAt = Date().timeIntervalSince1970
        updated.lastFingerprint = ""
        updated.lastVerification = "not_requested"
        guard withSessionLock({ old.isActive && writeSession(updated) }) == true else {
            emitError("session_changed", "会话已结束或被另一操作重新绑定")
        }
        _ = cleanUpSessionGhosts([old], remaining: 1)
    }
    if gJSONMode { emit(["ok": true, "rebound": changed, "session": updated.toDict()]) }
    else { emitText("会话 \\(id) 绑定窗口 \\(wid)") }
    exit(0)
}

private func sessionPrune(_ args: Args) {
    let maxAge = args.int("max-age") ?? (24 * 3600)
    let dry = args.flag("dry-run")
    let r = pruneSessions(maxAgeSeconds: maxAge, dryRun: dry)
    if gJSONMode {
        emit(["ok": true, "removed": r.removed, "kept": r.kept, "dryRun": dry])
    } else {
        emitText("\(dry ? "试运行：" : "")清理了 \(r.removed) 个失效会话，保留 \(r.kept) 个")
    }
    exit(0)
}

func emitError(_ code: String, _ msg: String, extra: [String: Any] = [:]) -> Never {
    var out: [String: Any] = ["ok": false, "error": code, "message": msg]
    for (k, v) in extra { out[k] = v }
    if gJSONMode { emit(out) } else { emitText("❌ [\(code)] \(msg)") }
    exit(code == CUError.permissionDenied ? 3 : 1)
}

// MARK: start

private func sessionStart(_ args: Args) {
    let p = currentPermissions()
    guard p.accessibility else {
        emitError(CUError.permissionDenied,
                  "辅助功能（Accessibility）未授权，无法读取/操作目标应用。请先 wbcu perm --prompt 并在系统设置中允许。")
    }
    // 只做 UI 读取不需要屏幕录制；要 capture 才需要。这里不强制，但记入 ableToCapture。
    guard let token = args.str("app") ?? args.str("pid") else {
        emitError(CUError.badRequest, "需要 --app <bundleId|名称|pid>")
    }
    guard let app = findRunningApp(token) else {
        emitError(CUError.windowNotFound, "应用未运行: \(token)")
    }
    let bid = app.bundleIdentifier ?? token

    // 顺手清理：只在文件明显偏多时才扫，避免每次 start 都读一堆 JSON
    let sessDirPath = sessionsDir().path
    let fileCount = ((try? FileManager.default.contentsOfDirectory(atPath: sessDirPath)) ?? []).count
    if fileCount > 20 {
        let r = pruneSessions()
        if !gJSONMode, r.removed > 0 { emitText("· 已清理 \(r.removed) 个失效会话文件") }
    }

    // 复用优先：同一个 App 已有活着的会话就直接还它。
    // 这一步省掉的是重复的窗口发现 + 整树指纹（60~90ms）+ ghost daemon 拉起，
    // 更重要的是让「一个任务 = 一个会话」，从结构上消除「每步重新初始化」。
    if !args.flag("new") {
        if var live = liveSession(forBundleId: bid, pid: app.processIdentifier, window: args.int("window"), noGhost: args.flag("no-ghost")) {
            let before = live.windowId
            _ = refreshSessionWindow(&live)
            guard saveSession(live) else {
                emitError("session_storage_failed", "无法更新会话 \(live.id)")
            }
            let out: [String: Any] = [
                "ok": true, "reused": true, "session": live.toDict(),
                "permissions": ["accessibility": p.accessibility, "screenRecording": p.screenRecording,
                                "postEvent": p.postEvent],
                "ableToCapture": p.screenRecording,
                "note": "复用了活着的会话，没有重新初始化窗口（id 与 \(before == live.windowId ? "窗口" : "窗口已刷新") 保持一致）"
            ]
            if gJSONMode { emit(out) } else {
                emitText("♻️ 复用会话 \(live.id) → \(live.appName) pid \(live.pid) window \(live.windowId)"
                         + "（没有重新初始化）")
            }
            exit(0)
        }
    }

    let s = createSession(app: app, bundleId: bid, args: args)
    let out: [String: Any] = [
        "ok": true, "reused": false, "session": s.toDict(),
        "permissions": ["accessibility": p.accessibility, "screenRecording": p.screenRecording,
                        "postEvent": p.postEvent],
        "ableToCapture": p.screenRecording,
        "note": "会话已建立；后续用 --id \(s.id) 或 --app \(bid) 复用同一引擎，不必重复解析窗口。"
    ]
    if gJSONMode { emit(out) } else {
        emitText("✅ 会话 \(s.id) → \(s.appName) (\(s.bundleId)) pid \(s.pid) window \(s.windowId) \(Int(s.windowFrame.width))x\(Int(s.windowFrame.height))")
        emitText("   后续：wbcu session inspect --id \(s.id)（或直接用 --app \(bid)）")
        if !p.screenRecording { emitText("   ⚠️ 屏幕录制未授权：capture 会失败，但 AX 操作仍可用") }
    }
    exit(0)
}

/// 真正建会话。sessionStart 与 `--app` 寻址共用这一条路径。
func createSession(app: NSRunningApplication, bundleId bid: String, args: Args) -> SessionState {
    let pid = app.processIdentifier
    enforceGuard(pid: pid, action: "session start")

    var wid: CGWindowID
    var frame: CGRect
    if let raw = args.str("window") {
        guard let explicit = UInt32(raw), explicit > 0, let rec = listCGWindows(onScreenOnly: false).first(where: { $0.id == CGWindowID(explicit) }) else {
            emitError(CUError.windowNotFound, "窗口不存在: \(raw)")
        }
        wid = CGWindowID(explicit); frame = rec.bounds
        if rec.pid != pid { emitError(CUError.badRequest, "窗口 \(explicit) 不属于 pid \(pid)") }
    } else {
        guard let r = resolveMainWindow(pid: pid) else {
            emitError(CUError.windowNotFound, "pid \(pid) 没有可用主窗口（可能全是 AXDialog / 未上屏）")
        }
        wid = r.0; frame = r.1
    }

    let id = "s" + UUID().uuidString.lowercased()
    let ghost = !args.flag("no-ghost")
    let s = SessionState(id: id, bundleId: bid,
                         appName: app.localizedName ?? bid,
                         pid: pid, windowId: wid, windowFrame: frame,
                         createdAt: Date().timeIntervalSince1970,
                         ghostEnabled: ghost, captureCount: 0, actionCount: 0,
                         lastFingerprint: axFingerprint(pid: pid, windowID: wid).hash,
                         lastVerification: "not_requested")
    // The helper is launched by the first cursor action.
    guard saveSession(s, creating: true) else {
        emitError("session_storage_failed", "无法保存新会话")
    }
    return s
}

// MARK: list / state

private func sessionList() {
    let list = allSessions()
    let out: [String: Any] = ["ok": true, "count": list.count, "sessions": list.map { $0.toDict() }]
    if gJSONMode { emit(out) } else if list.isEmpty { emitText("（无活动会话）") }
    else {
        for s in list {
            let alive = sessionTargetAlive(s) ? "alive" : "gone"
            emitText("\(s.id)  \(s.appName)  pid \(s.pid)  win \(s.windowId)  \(alive)  age \(Int(Date().timeIntervalSince1970 - s.createdAt))s")
        }
    }
    exit(0)
}

private func sessionState(_ args: Args) {
    var s = needSession(args)
    _ = refreshSessionWindow(&s)
    var details = s.toDict()
    if let v = sessionAppVersion(s) { details["appVersion"] = v.version; details["appBuild"] = v.build }
    let out: [String: Any] = [
        "ok": true, "session": details,
        "targetAlive": sessionTargetAlive(s),
        "targetActive": NSRunningApplication(processIdentifier: s.pid)?.isActive ?? false,
        "fingerprint": axFingerprint(pid: s.pid, windowID: s.windowId).hash,
        "cursorDaemon": ghostDaemonAlive()
    ]
    if gJSONMode { emit(out) } else {
        emitText("会话 \(s.id)  \(s.appName)  pid \(s.pid)  win \(s.windowId)")
        emitText("  窗口 \(Int(s.windowFrame.minX)),\(Int(s.windowFrame.minY)) \(Int(s.windowFrame.width))x\(Int(s.windowFrame.height))")
        emitText("  操作 \(s.actionCount) 次  截图 \(s.captureCount) 次  最近验证 \(s.lastVerification)")
    }
    exit(0)
}

// MARK: capture

private func sessionCapture(_ args: Args) {
    var s = needSession(args)
    let perms = currentPermissions()
    guard perms.screenRecording else {
        emitError(CUError.permissionDenied, "屏幕录制未授权，无法捕获窗口画面")
    }
    _ = refreshSessionWindow(&s)
    let outPath = args.str("out") ?? tmpDir().appendingPathComponent("cap-\(s.id).png").path
    let url = URL(fileURLWithPath: outPath)
    guard captureWindowOnce(windowId: s.windowId, maxWidth: args.int("max-width"), to: url) else {
        emitError("capture_failed", "窗口捕获失败（window \(s.windowId)），可能窗口已关闭或权限不足")
    }
    saveSession(s, capture: true)
    var size = ""
    if let src = CGImageSourceCreateWithURL(url as CFURL, nil),
       let img = CGImageSourceCreateImageAtIndex(src, 0, nil) {
        size = "\(img.width)x\(img.height)"
    }
    let out: [String: Any] = ["ok": true, "path": outPath, "pixels": size,
                              "windowLocalOrigin": ["x": s.windowFrame.minX, "y": s.windowFrame.minY],
                              "session": s.id]
    if gJSONMode { emit(out) } else { emitText("✅ 捕获 \(s.windowId) → \(outPath)  \(size)") }
    exit(0)
}

// MARK: inspect

private func sessionInspect(_ args: Args) {
    let s = needSession(args)
    let depth = args.int("depth") ?? 12
    let maxN = args.int("max") ?? 200
    let snap = walkAX(pid: s.pid, maxDepth: depth, maxNodes: maxN * 2,
                      includeActions: true, skipMenuBar: true, windowID: s.windowId)
    saveSnapshot(snap)
    if gJSONMode {
        let items = snap.items.prefix(maxN).map { it -> [String: Any] in
            var d: [String: Any] = ["index": it.index, "role": it.role, "path": it.path]
            if !it.title.isEmpty { d["title"] = it.title }
            if !it.value.isEmpty { d["value"] = it.value }
            if !it.desc.isEmpty { d["desc"] = it.desc }
            if !it.identifier.isEmpty { d["identifier"] = it.identifier }
            if let p = it.pos, let sz = it.size {
                d["x"] = p.x; d["y"] = p.y; d["w"] = sz.width; d["h"] = sz.height
            }
            if !it.actions.isEmpty { d["actions"] = it.actions }
            return d
        }
        emit(["ok": true, "session": s.id, "count": snap.items.count, "items": Array(items)])
    } else {
        emitText(renderAX(snap, maxNodes: maxN, showActions: true))
    }
    exit(0)
}

// MARK: click

private func sessionClick(_ args: Args) {
    var s = needSession(args)
    _ = refreshSessionWindow(&s)

    if args.opts.keys.contains(where: { $0.hasPrefix("workflow-") })
        || args.flags.contains(where: { $0.hasPrefix("workflow-") }) {
        workflowPress(args, session: &s)
    }
    let showCursor = !args.flag("no-ghost") && s.ghostEnabled
    let verify = !args.flag("no-verify")
    let label = args.str("label") ?? "click"
    let cursorMode = (args.str("ghost-mode") ?? "fast").lowercased()
    let useExperience = !args.flag("no-experience")
    let tStart = nowNs()

    var point: CGPoint
    var targetDesc: [String: Any] = [:]
    var preResolved: AXUIElement? = nil
    var experienceScope: ExpScope? = nil
    var experienceTarget: ExpTarget? = nil
    var reusedExperience = false
    var expStatus = "disabled"

    // ---------- 1) 定位目标 ----------
    let tResolve = nowNs()
    if let idx = args.int("element") {
        guard let el = sessionElement(s, index: idx) else {
            emitError(CUError.noPressableElement, "index \(idx) 无效：先跑 wbcu session inspect 重新取快照")
        }
        preResolved = el
        expStatus = "explicit"
        if let p = axPoint(el, kAXPositionAttribute), let sz = axSize(el, kAXSizeAttribute) {
            point = CGPoint(x: p.x + sz.width / 2, y: p.y + sz.height / 2)
        } else {
            emitError(CUError.noPressableElement, "元素 \(idx) 没有坐标")
        }
        targetDesc = ["element": idx]

    } else if let ident = args.str("identifier") {
        let scope = ExpScope(s)
        experienceScope = useExperience ? scope : nil
        let lookup = experienceScope.map { expLookup(in: $0, identifier: ident) }
        if let hit = lookup?.target {
            point = hit.point
            preResolved = hit.element
            experienceTarget = hit
            reusedExperience = true
            expStatus = lookup?.status ?? "miss"
        } else {
            expStatus = lookup?.status ?? (useExperience ? "miss" : "disabled")
            let snap = walkAX(pid: s.pid, maxDepth: 14, maxNodes: 2000,
                              includeActions: true, skipMenuBar: true, windowID: s.windowId)
            saveSnapshot(snap)
            let matches = snap.items.filter {
                $0.identifier == ident && (scope == nil || $0.path.first == scope?.windowIndex)
            }
            guard let target = matches.first else {
                emitError(CUError.noPressableElement, "没找到 identifier 为「\(ident)」的元素")
            }
            preResolved = elementAt(pid: s.pid, path: target.path, windowID: s.windowId)
            guard let position = target.pos, let size = target.size else {
                emitError(CUError.noPressableElement, "元素没有坐标")
            }
            point = CGPoint(x: position.x + size.width / 2, y: position.y + size.height / 2)
            if verify, args.str("expect")?.isEmpty == false, !snap.truncated,
               let scope = experienceScope, matches.count == 1, let preResolved,
               let evidence = expTarget(in: scope, path: Array(target.path.dropFirst()), identifier: ident),
               CFEqual(preResolved, evidence.element) {
                experienceTarget = evidence
            }
        }
        targetDesc = ["identifier": ident, "experience": expStatus]

    } else if let text = args.str("text") {
        let snap = walkAX(pid: s.pid, maxDepth: 14, maxNodes: 2000,
                          includeActions: true, skipMenuBar: true, windowID: s.windowId)
        saveSnapshot(snap)
        let exact = args.flag("exact")
        let needle = text.lowercased()
        let hit = snap.items.first { item in
            let candidates = [item.title, item.value, item.desc, item.identifier].map { $0.lowercased() }
            return exact ? candidates.contains(needle) : candidates.joined(separator: " ").contains(needle)
        }
        guard let target = hit else {
            emitError(CUError.noPressableElement, "没找到文本为「\(text)」的元素")
        }
        preResolved = elementAt(pid: s.pid, path: target.path, windowID: s.windowId)
        guard let position = target.pos, let size = target.size else {
            emitError(CUError.noPressableElement, "元素没有坐标")
        }
        point = CGPoint(x: position.x + size.width / 2, y: position.y + size.height / 2)
        targetDesc = ["matchedText": text, "experience": expStatus]
    } else {
        point = mousePointFromArgs(args)
        targetDesc = ["x": point.x, "y": point.y]
        expStatus = "coords"
    }
    guard point.x.isFinite, point.y.isFinite, s.windowFrame.contains(point) else { emitError(CUError.badRequest, "点击位置超出绑定窗口") }
    let resolveMs = msSince(tResolve)

    enforceGuard(pid: s.pid, action: "session click")

    // ---------- 2) 执行 ----------
    var opts = ActionOptions()
    opts.trackFocus = args.flag("focus-check")
    opts.showCursor = showCursor
    opts.ghostOwner = GhostSessionOwner(s)
    opts.cursorMode = cursorMode
    opts.verify = verify
    opts.allowAX = (args.str("mode") ?? "auto") != "targeted"
    opts.preResolved = preResolved
    opts.appBundle = s.bundleId
    // 显式期望（v0.4.3）：`--expect 7 --expect-el role:AXStaticText`
    // 有它就按「结果对不对」裁决；没有才退回「UI 变没变」的弱判据。
    if let ev = args.str("expect") {
        var e = StateExpectation.parse(match: args.str("match"), value: ev,
                                       hint: args.str("expect-el"))
        e.idempotent = args.flag("idempotent") ? true : nil
        e.maxWaitMs = args.int("expect-timeout") ?? 600
        opts.expectation = e
    }
    let outcome = performAgentAction(global: point, pid: s.pid, windowId: s.windowId,
                                     windowFrame: s.windowFrame, label: label, options: opts)

    if verify, let scope = experienceScope, let target = experienceTarget {
        expRecord(in: scope, target: target, reused: reusedExperience,
                  outcome: outcome, expectation: opts.expectation)
    }

    if let fp = outcome.fingerprintAfter { s.lastFingerprint = fp }
    s.lastVerification = outcome.verification
    saveSession(s, action: true)

    var timing = outcome.timing
    timing.resolve = resolveMs
    timing.total = msSince(tStart)

    perfLog(["app": s.bundleId, "intent": "click",
             "experience": expStatus, "mode": outcome.mode,
             "verification": outcome.verification, "via": outcome.via,
             "resolveMs": timing.resolve, "dispatchMs": timing.dispatch,
             "verifyMs": timing.verify, "cursorMs": timing.cursor,
             "totalMs": timing.total])

    var out = actionReport(outcome, windowId: s.windowId, pid: s.pid,
                           point: point, frame: s.windowFrame)
    // 会话层保留自己的上下文字段
    out["session"] = s.id
    out["target"] = targetDesc
    out["experience"] = expStatus
    out["timing"] = timing.dict()
    out["targetActivated"] = NSRunningApplication(processIdentifier: s.pid)?.isActive ?? false
    if !gJSONMode {
        let mark = outcome.ok ? "✅" : "❌"
        emitText(String(format: "%@ %@ exp=%@ verify=%@ via=%@  %.0fms (定位 %.0f / 投递 %.0f / 验证 %.0f)",
                        mark as NSString, outcome.mode as NSString, expStatus as NSString,
                        outcome.verification as NSString, outcome.via as NSString,
                        timing.total, timing.resolve, timing.dispatch, timing.verify))
        if !outcome.failureReason.isEmpty {
            emitText("   原因=\(outcome.failureReason)  窗口状态=\(TargetWindowVisibilityManager.humanNote(outcome.visibility))")
        }
    } else { emit(out) }
    // 没做成就不返回 0
    exit(outcome.ok ? 0 : 3)
}

// MARK: type（AXValue 优先，键盘兜底）

private func sessionType(_ args: Args) {
    var s = needSession(args)
    _ = refreshSessionWindow(&s)
    guard let text = args.str("text") else { emitError(CUError.badRequest, "需要 --text") }
    enforceGuard(pid: s.pid, action: "session type")
    var element: AXUIElement?
    if let index = args.int("element") {
        element = sessionElement(s, index: index)
    } else {
        let snap = walkAX(pid: s.pid, maxDepth: 16, maxNodes: 1200, includeActions: false,
                          skipMenuBar: true, windowID: s.windowId)
        let roles: Set<String> = ["AXTextArea", "AXTextField", "AXComboBox", "AXSearchField"]
        let editable = snap.items.filter { roles.contains($0.role) && $0.enabled }
        if editable.count == 1 {
            element = elementAt(pid: s.pid, path: editable[0].path, windowID: s.windowId)
        } else if let value = axAttr(appElement(s.pid), kAXFocusedUIElementAttribute),
                  CFGetTypeID(value) == AXUIElementGetTypeID() {
            let focus = value as! AXUIElement
            if roles.contains(axStr(focus, kAXRoleAttribute) ?? ""),
               elementBelongsToAXWindow(focus, pid: s.pid, windowID: s.windowId) { element = focus }
        }
    }
    guard let target = element, (axStr(target, kAXSubroleAttribute) ?? "") != "AXSecureTextField",
          elementBelongsToAXWindow(target, pid: s.pid, windowID: s.windowId) else {
        emitError(CUError.noPressableElement, "请先检查目标窗口并指定可写控件")
    }
    let previous = (axAttr(target, kAXValueAttribute) as? String)
    var mode = "axvalue"
    if previous != text {
        var settable = DarwinBoolean(false)
        if AXUIElementIsAttributeSettable(target, kAXValueAttribute as CFString, &settable) == .success && settable.boolValue {
            guard AXUIElementSetAttributeValue(target, kAXValueAttribute as CFString, text as CFString) == .success else {
                emitError("input_unconfirmed", "设置文本未确认，已停止以免重复输入")
            }
        } else {
            guard let focused = axAttr(appElement(s.pid), kAXFocusedUIElementAttribute),
                  CFGetTypeID(focused) == AXUIElementGetTypeID(), CFEqual(focused, target),
                  focusedAXWindowMatches(pid: s.pid, windowID: s.windowId),
                  typeText(text, pid: s.pid, windowID: s.windowId, expectedElement: target) else {
                emitError("input_unavailable", "无法定向输入到绑定控件")
            }
            mode = "targeted-keys"
        }
    }
    let start = nowNs()
    var matched = false
    repeat {
        matched = elementBelongsToAXWindow(target, pid: s.pid, windowID: s.windowId)
            && (axAttr(target, kAXValueAttribute) as? String) == text
        if matched { break }
        usleep(20_000)
    } while msSince(start) < 500
    s.lastVerification = matched ? (previous == text ? "already_satisfied" : "value_matches") : "value_mismatch"
    saveSession(s, action: true)
    if gJSONMode { emit(["ok": matched, "session": s.id, "mode": mode, "chars": text.count,
                         "verification": s.lastVerification, "targetActivated": NSRunningApplication(processIdentifier: s.pid)?.isActive ?? false]) }
    else { emitText("输入核验 \\(s.lastVerification)") }
    exit(matched ? 0 : 3)
}

// MARK: key

private func sessionKey(_ args: Args) {
    var s = needSession(args)
    let spec = args.str("combo") ?? args.str("key") ?? ""
    guard let combo = parseKeyCombo(spec) else { emitError(CUError.badRequest, "无法解析按键: \(spec)") }
    enforceGuard(pid: s.pid, action: "session key \(spec)")
    let fpBefore = axFingerprint(pid: s.pid, windowID: s.windowId)
    guard focusedAXWindowMatches(pid: s.pid, windowID: s.windowId),
          pressKeyCombo(combo, pid: s.pid, windowID: s.windowId) else {
        emitError("target_window_not_focused", "无法将该组合键限定在所选窗口")
    }
    usleep(200_000)
    let fpAfter = axFingerprint(pid: s.pid, windowID: s.windowId)
    let changed = fpBefore.nodes > 0 && fpAfter.nodes > 0 && fpAfter.hash != fpBefore.hash
    s.lastVerification = changed ? "changed" : "no_observable_change"
    saveSession(s, action: true)
    var out: [String: Any] = ["ok": changed, "delivered": true, "session": s.id, "combo": spec, "mode": "targeted-keys",
                              "verification": s.lastVerification,
                              "targetActivated": NSRunningApplication(processIdentifier: s.pid)?.isActive ?? false]
    if !changed {
        out["warning"] = "按键已投递但 UI 未变化：非激活窗口通常没有 field editor，依赖 key window 的快捷键不会触发；改用 ax-act / session type"
    }
    if gJSONMode { emit(out) } else { emitText("✅ key \(spec)  verify=\(s.lastVerification)") }
    exit(changed ? 0 : 3)
}

// MARK: cursor

private func sessionCursor(_ args: Args) {
    let s = needSession(args)
    guard let x = args.dbl("x"), let y = args.dbl("y"), x.isFinite, y.isFinite,
          x >= 0, y >= 0, x < s.windowFrame.width, y < s.windowFrame.height else {
        emitError(CUError.badRequest, "需要 --x --y（窗口局部坐标）")
    }
    // 局部坐标 → 屏幕坐标 → 再由 ghost 内部转回局部，保证窗口移动后一致
    let global = windowGlobal(from: CGPoint(x: x, y: y), in: s.windowFrame)
    guard s.ghostEnabled else { emitError(CUError.badRequest, "会话已禁用光标") }
    let st = ghostGoto(window: s.windowId,
                       local: CGPoint(x: x, y: y),
                       animated: args.flag("animate"),
                       label: args.str("label") ?? "", pid: s.pid,
                       action: GhostAction(owner: GhostSessionOwner(s)))
    let moved = st?["ok"] as? Bool == true
    let out: [String: Any] = ["ok": moved, "session": s.id,
                              "global": ["x": global.x, "y": global.y],
                              "windowLocal": ["x": x, "y": y],
                              "cursor": st ?? ["used": false]]
    if gJSONMode { emit(out) }
    else { emitText(moved ? "✅ cursor → 局部(\(x),\(y))" : "❌ 光标移动未完成") }
    exit(moved ? 0 : 1)
}

// MARK: verify

private func sessionVerify(_ args: Args) {
    let s = needSession(args)
    if let selector = args.str("expect-el"), let expected = args.str("expect"), !expected.isEmpty {
        let state = ExpectedStateVerifier.locate(pid: s.pid, hint: selector, windowID: s.windowId)
        let match = args.str("match") ?? "equals"
        guard ["equals", "strict", "contains", "not_equals"].contains(match) else {
            emitError(CUError.badRequest, "未知校验方式")
        }
        let ok = state.found && ExpectedStateVerifier.matches(state.stateValue, expected, mode: match)
        if gJSONMode { emit(["ok": ok, "matched": ok, "session": s.id, "state": state.dict]) }
        else { emitText(ok ? "预期状态已确认" : "绑定控件的值未达到预期") }
        exit(ok ? 0 : 3)
    }
    let values = sessionTextValues(s)
    var out: [String: Any] = ["ok": true, "session": s.id, "values": values]
    if let expect = args.str("expect") {
        let hit = values.contains { $0.contains(expect) }
        out["expect"] = expect
        out["matched"] = hit
        out["ok"] = hit
        if !gJSONMode {
            emitText(hit ? "✅ 期望值「\(expect)」已出现" : "❌ 未找到期望值「\(expect)」，当前值: \(values.prefix(6))")
        }
        if !hit { if gJSONMode { emit(out) }; exit(1) }
    } else if !gJSONMode {
        emitText("当前可见文本值: \(values.prefix(10))")
    }
    emit(out)
    exit(0)
}

// MARK: end

private func cleanUpSessionGhosts(_ owners: [GhostSessionOwner], remaining: Int) -> [String: Bool] {
    withGhostLaunchLock { endpoint in
        let reply = ghostCall(["op": "end", "owners": owners.map(\.dict), "quitIfIdle": remaining == 0],
                              timeoutMs: 450)
        let stopped = ghostDaemonStopped(endpoint, wait: reply?["stopping"] as? Bool == true)
        let current = reply?["owner"].flatMap(GhostSessionOwner.init)
        let cleared = stopped || (reply?["ok"] as? Bool == true && current.map { !owners.contains($0) } ?? true)
        return ["cursorCleared": cleared, "cursorHidden": stopped || reply?["shown"] as? Bool == false,
                "cursorDaemonStopped": stopped]
    } ?? ["cursorCleared": false, "cursorHidden": false, "cursorDaemonStopped": false]
}

private func sessionEnd(_ args: Args) {
    let endingAll = args.flag("all")
    let id = args.str("id")
    guard endingAll || id != nil else { emitError(CUError.badRequest, "需要 --id（或 --all）") }

    guard let result = withSessionLock({ () -> (found: Bool, ended: [SessionState], failed: [String], remaining: Int) in
        let list = allSessions()
        let requested = endingAll ? list : list.filter { $0.id == id }
        var ended: [SessionState] = []
        var failed: [String] = []
        for session in requested {
            do {
                try FileManager.default.removeItem(at: sessionPath(session.id))
                ended.append(session)
            } catch {
                failed.append(session.id)
            }
        }
        return (endingAll || !requested.isEmpty, ended, failed, list.count - ended.count)
    }) else {
        emitError("session_storage_failed", "无法获取会话锁")
    }
    guard result.found else { emitError(CUError.sessionNotFound, "会话不存在: \(id ?? "")") }
    let cleanup = cleanUpSessionGhosts(result.ended.map(GhostSessionOwner.init), remaining: result.remaining)
    if endingAll && ProcessInfo.processInfo.environment["WBCU_SESSION_DIR"] == nil { _ = pruneStaleSnapshots() }
    let success = result.failed.isEmpty && cleanup["cursorCleared"] == true
    if gJSONMode {
        var output: [String: Any] = ["ok": success, "remaining": result.remaining]
        output["ended"] = endingAll ? result.ended.map(\.id) as Any : result.ended.first?.id as Any
        if !result.failed.isEmpty { output["failed"] = result.failed }
        for (key, value) in cleanup { output[key] = value }
        emit(output)
    } else {
        let description = endingAll ? "\(result.ended.count) 个会话" : (result.ended.first?.id ?? "0 个会话")
        let cursor = cleanup["cursorDaemonStopped"] == true ? "，光标辅助程序已退出"
            : cleanup["cursorHidden"] == true ? "，光标已隐藏" : ""
        emitText("已结束 \(description)（剩余 \(result.remaining)）\(cursor)")
        if !result.failed.isEmpty { emitText("❌ 无法删除会话: \(result.failed.joined(separator: ", "))") }
        if cleanup["cursorCleared"] != true { emitText("❌ 无法确认会话光标已清理") }
    }
    exit(success ? 0 : 1)
}

// MARK: - 能力探测（给上层做路由决策）

func cmdCapabilities(_ args: Args) {
    gJSONMode = args.flag("json")
    let p = currentPermissions()
    var caps: [String: Any] = [
        "product": "WorkBuddy Third Hand",
        "component": "native engine (wbcu)",
        "version": VERSION,
        "macOS": ProcessInfo.processInfo.operatingSystemVersionString,
        "permissions": ["accessibility": p.accessibility, "screenRecording": p.screenRecording,
                        "postEvent": p.postEvent, "listenEvent": p.listenEvent],
        "features": [
            "ax_tree": p.accessibility,
            "ax_action": p.accessibility,
            "ax_set_value": p.accessibility,
            "window_capture_oneshot": p.screenRecording,
            "window_capture_stream": p.screenRecording,
            "targeted_click": p.accessibility,
            "targeted_key": p.accessibility,
            "ghost_cursor": true,
            "global_hid_click": p.postEvent
        ],
        "defaults": [
            "click_mode": "auto (AX → targeted)",
            "global_hid_requires_flag": "--allow-global",
            "text_input_preferred": "AXValue",
            "no_disturb": ProcessInfo.processInfo.environment["WBCU_NO_HID_MOUSE"] == "1"
        ],
        "errorCodes": [CUError.permissionDenied, CUError.windowNotFound, CUError.targetGone,
                       CUError.noPressableElement, CUError.unsupportedBackgroundClick,
                       CUError.noObservableChange, CUError.sessionNotFound, CUError.badRequest]
    ]
    caps["ghostDaemon"] = ghostDaemonAlive()
    if gJSONMode { emit(caps) } else {
        emitText("WorkBuddy Third Hand — 引擎 wbcu \(VERSION)  \(ProcessInfo.processInfo.operatingSystemVersionString)")
        emitText("AX=\(p.accessibility ? "✅" : "❌")  屏幕录制=\(p.screenRecording ? "✅" : "❌")  输入注入=\(p.postEvent ? "✅" : "❌")")
        emitText("后台点击=\(p.accessibility ? "可用" : "不可用")  窗口捕获=\(p.screenRecording ? "可用" : "不可用")")
    }
    exit(0)
}
