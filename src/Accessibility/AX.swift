import Foundation
import AppKit
import ApplicationServices
import CoreGraphics

// MARK: - AX 快照模型
struct AXItem {
    var index: Int
    var path: [Int]
    var depth: Int
    var role: String
    var subrole: String
    var title: String
    var desc: String
    var value: String
    var identifier: String
    var pos: CGPoint?
    var size: CGSize?
    var enabled: Bool
    var actions: [String]
    var childCount: Int
}

struct AXSnapshot {
    var pid: pid_t
    var items: [AXItem]
    var truncated: Bool
    var elapsedMs: Int
    var windowID: CGWindowID? = nil
}

let ignoreAttrValueRoles: Set<String> = [
    "AXScrollBar", "AXSplitter", "AXMenuBar", "AXMenuBarItem", "AXStaticText"
]

/// 去掉值里的零宽/方向控制符（Calculator 等 App 会在数字里插 U+200E）
func cleanText(_ s: String) -> String {
    let junk: Set<Unicode.Scalar> = ["\u{200E}", "\u{200F}", "\u{200B}", "\u{202A}", "\u{202C}", "\u{00A0}"]
    var out = String.UnicodeScalarView()
    for u in s.unicodeScalars where !junk.contains(u) { out.append(u) }
    return String(out).trimmingCharacters(in: .whitespaces)
}

/// 统一的子节点枚举顺序（walk 与 index→element 回查必须共用，否则索引错位）
func childrenForWalk(_ el: AXUIElement, depth: Int, skipMenuBar: Bool) -> [AXUIElement] {
    var kids = axChildren(el)
    if skipMenuBar && depth == 0 {
        kids = kids.filter { (axStr($0, kAXRoleAttribute) ?? "") != "AXMenuBar" }
        kids.sort { a, b in
            (axStr(a, kAXRoleAttribute) == "AXWindow" ? 0 : 1) < (axStr(b, kAXRoleAttribute) == "AXWindow" ? 0 : 1)
        }
    }
    return kids
}

func walkAX(pid: pid_t, maxDepth: Int, maxNodes: Int, includeActions: Bool,
            skipMenuBar: Bool = true, windowID: CGWindowID? = nil) -> AXSnapshot {
    let t0 = Date()
    var items: [AXItem] = []
    var truncated = false
    let root = appElement(pid)

    func visit(_ el: AXUIElement, path: [Int], depth: Int) {
        if items.count >= maxNodes { truncated = true; return }
        let role = axStr(el, kAXRoleAttribute) ?? "?"
        if let windowID, depth > 0 {
            guard role != (kAXWindowRole as String), axPid(el) == pid else { return }
            if let window = axAttr(el, kAXWindowAttribute), CFGetTypeID(window) == AXUIElementGetTypeID(),
               !isAXWindow(window as! AXUIElement, pid: pid, windowID: windowID) { return }
        }
        let subrole = axStr(el, kAXSubroleAttribute) ?? ""
        var valueStr = ""
        if let v = axAttr(el, kAXValueAttribute) {
            if let s = v as? String { valueStr = cleanText(s) }
            else if let n = v as? NSNumber { valueStr = n.stringValue }
        }
        let item = AXItem(
            index: items.count,
            path: path,
            depth: depth,
            role: role,
            subrole: subrole,
            title: axStr(el, kAXTitleAttribute) ?? "",
            desc: axStr(el, kAXDescriptionAttribute) ?? axStr(el, "AXRoleDescription") ?? "",
            value: valueStr.count > 300 ? String(valueStr.prefix(300)) + "…" : valueStr,
            identifier: axStr(el, "AXIdentifier") ?? "",
            pos: axPoint(el, kAXPositionAttribute),
            size: axSize(el, kAXSizeAttribute),
            enabled: (axAttr(el, kAXEnabledAttribute) as? Bool) ?? true,
            actions: includeActions ? axActions(el) : [],
            childCount: 0
        )
        items.append(item)
        let kids = childrenForWalk(el, depth: path.count, skipMenuBar: skipMenuBar)
        items[items.count - 1].childCount = kids.count
        guard depth < maxDepth else {
            if !kids.isEmpty { truncated = true }
            return
        }
        for (i, k) in kids.enumerated() {
            if items.count >= maxNodes { truncated = true; break }
            visit(k, path: path + [i], depth: depth + 1)
        }
    }

    if let windowID {
        if let match = childrenForWalk(root, depth: 0, skipMenuBar: skipMenuBar).enumerated().first(where: {
            isAXWindow($0.element, pid: pid, windowID: windowID)
        }) {
            visit(match.element, path: [match.offset], depth: 0)
        }
    } else {
        visit(root, path: [], depth: 0)
    }
    return AXSnapshot(pid: pid, items: items, truncated: truncated,
                      elapsedMs: Int(Date().timeIntervalSince(t0) * 1000), windowID: windowID)
}

func renderAX(_ snap: AXSnapshot, maxNodes: Int, showActions: Bool) -> String {
    var lines: [String] = []
    for it in snap.items.prefix(maxNodes) {
        let indent = String(repeating: "  ", count: it.depth)
        var parts: [String] = ["\(it.index)", it.role]
        if !it.subrole.isEmpty { parts.append("(\(it.subrole))") }
        if !it.title.isEmpty { parts.append("\"\(it.title)\"") }
        if !it.value.isEmpty { parts.append("value=\"\(it.value)\"") }
        if !it.desc.isEmpty { parts.append("desc=\"\(it.desc)\"") }
        if !it.identifier.isEmpty { parts.append("id=\(it.identifier)") }
        if let p = it.pos, let s = it.size {
            parts.append(String(format: "@(%.0f,%.0f %.0fx%.0f)", p.x, p.y, s.width, s.height))
        }
        if !it.enabled { parts.append("disabled") }
        if showActions && !it.actions.isEmpty { parts.append("[\(it.actions.joined(separator: ","))]") }
        lines.append(indent + parts.joined(separator: " "))
    }
    if snap.truncated { lines.append("… (已截断)") }
    return lines.joined(separator: "\n")
}

func snapshotFile(_ pid: pid_t, windowID: CGWindowID? = nil) -> URL {
    let suffix = windowID.map { "-\($0)" } ?? ""
    return stateDir().appendingPathComponent("snap-\(pid)\(suffix).json")
}

/// 清理已退出进程留下的快照缓存（snap-<pid>.json）。
/// 以前只写不删：实测一台机器跑几周能堆到几十个文件，全是死进程的墓碑。
@discardableResult
func pruneStaleSnapshots() -> Int {
    let fm = FileManager.default
    guard let files = try? fm.contentsOfDirectory(atPath: stateDir().path) else { return 0 }
    var removed = 0
    var liveWindows: [CGWindowID: pid_t]?
    for name in files where name.hasPrefix("snap-") && name.hasSuffix(".json") {
        let components = name.dropFirst(5).dropLast(5).split(separator: "-")
        guard let first = components.first, let pid = pid_t(first), pid > 0 else { continue }
        if kill(pid, 0) == 0 || errno == EPERM {
            guard components.count == 2, let windowID = CGWindowID(components[1]) else { continue }
            if liveWindows == nil {
                liveWindows = Dictionary(uniqueKeysWithValues: listCGWindows(onScreenOnly: false).map { ($0.id, $0.pid) })
            }
            if liveWindows?[windowID] == pid { continue }
        }
        if (try? fm.removeItem(atPath: stateDir().appendingPathComponent(name).path)) != nil { removed += 1 }
    }
    return removed
}

func saveSnapshot(_ snap: AXSnapshot) {
    let arr: [[String: Any]] = snap.items.map { it in
        ["index": it.index, "path": it.path]
    }
    if let data = try? JSONSerialization.data(withJSONObject: arr) {
        try? data.write(to: snapshotFile(snap.pid, windowID: snap.windowID), options: .atomic)
    }
}

func loadSnapshotPaths(_ pid: pid_t, windowID: CGWindowID? = nil) -> [[Int]]? {
    guard let data = try? Data(contentsOf: snapshotFile(pid, windowID: windowID)),
          let arr = try? JSONSerialization.jsonObject(with: data) as? [[String: Any]] else { return nil }
    return arr.compactMap { d -> [Int]? in
        guard let p = d["path"] as? [Int] else { return nil }
        return p
    }
}

private func isAXWindow(_ element: AXUIElement, pid: pid_t, windowID: CGWindowID) -> Bool {
    axPid(element) == pid && axStr(element, kAXRoleAttribute) == (kAXWindowRole as String)
        && cgWindowId(of: element) == windowID
}

func axWindowElement(pid: pid_t, windowID: CGWindowID) -> AXUIElement? {
    windowsOf(pid).first { isAXWindow($0, pid: pid, windowID: windowID) }
}

func elementBelongsToAXWindow(_ element: AXUIElement, pid: pid_t, windowID: CGWindowID) -> Bool {
    guard axPid(element) == pid else { return false }
    if isAXWindow(element, pid: pid, windowID: windowID) { return true }
    if let window = axAttr(element, kAXWindowAttribute), CFGetTypeID(window) == AXUIElementGetTypeID() {
        return isAXWindow(window as! AXUIElement, pid: pid, windowID: windowID)
    }
    var current = element
    // Some providers expose parent links only, including document descendants.
    for _ in 0..<32 {
        guard let value = axAttr(current, kAXParentAttribute),
              CFGetTypeID(value) == AXUIElementGetTypeID() else { return false }
        let parent = value as! AXUIElement
        guard axPid(parent) == pid, !CFEqual(current, parent) else { return false }
        let role = axStr(parent, kAXRoleAttribute)
        if role == (kAXWindowRole as String) { return cgWindowId(of: parent) == windowID }
        if role == (kAXApplicationRole as String) { return false }
        current = parent
    }
    return false
}

func focusedAXElement(pid: pid_t) -> AXUIElement? {
    guard let value = axAttr(appElement(pid), kAXFocusedUIElementAttribute),
          CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
    let element = value as! AXUIElement
    return axPid(element) == pid ? element : nil
}

func focusedAXWindowID(pid: pid_t) -> CGWindowID? {
    guard let value = axAttr(appElement(pid), kAXFocusedWindowAttribute),
          CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
    let window = value as! AXUIElement
    guard axPid(window) == pid, axStr(window, kAXRoleAttribute) == (kAXWindowRole as String) else { return nil }
    return cgWindowId(of: window)
}

func focusedAXWindowMatches(pid: pid_t, windowID: CGWindowID) -> Bool {
    focusedAXWindowID(pid: pid) == windowID
}

func elementAt(pid: pid_t, path: [Int], skipMenuBar: Bool = true,
               windowID: CGWindowID? = nil) -> AXUIElement? {
    var el = appElement(pid)
    if windowID != nil && path.isEmpty { return nil }
    for (depth, idx) in path.enumerated() {
        let kids = childrenForWalk(el, depth: depth, skipMenuBar: skipMenuBar)
        guard idx >= 0, idx < kids.count else { return nil }
        el = kids[idx]
        if let windowID, depth == 0, !isAXWindow(el, pid: pid, windowID: windowID) { return nil }
    }
    if let windowID, !elementBelongsToAXWindow(el, pid: pid, windowID: windowID) { return nil }
    return el
}

// MARK: - 命令：tree
func cmdAXTree(_ args: Args) {
    gJSONMode = args.flag("json")
    gPretty = args.flag("pretty")
    let target = inputTarget(args)
    let pid = target.pid ?? resolvePid(args)
    let maxDepth = args.int("depth") ?? 12
    let maxNodes = args.int("max") ?? 2000
    let snap = walkAX(pid: pid, maxDepth: maxDepth, maxNodes: maxNodes, includeActions: !args.flag("no-actions"),
                      skipMenuBar: !args.flag("menubar"), windowID: target.windowId)
    if target.windowId != nil, snap.items.isEmpty { fail("无法读取目标窗口的辅助功能树", code: 5) }
    saveSnapshot(snap)
    if gJSONMode {
        emit(["ok": true, "pid": Int(pid), "count": snap.items.count, "truncated": snap.truncated,
              "elapsedMs": snap.elapsedMs,
              "items": snap.items.map { it -> [String: Any] in
                  var d: [String: Any] = ["index": it.index, "depth": it.depth, "role": it.role,
                                          "path": it.path.map { $0 }]
                  if !it.subrole.isEmpty { d["subrole"] = it.subrole }
                  if !it.title.isEmpty { d["title"] = it.title }
                  if !it.value.isEmpty { d["value"] = it.value }
                  if !it.desc.isEmpty { d["desc"] = it.desc }
                  if !it.identifier.isEmpty { d["identifier"] = it.identifier }
                  if let p = it.pos { d["x"] = p.x; d["y"] = p.y }
                  if let s = it.size { d["w"] = s.width; d["h"] = s.height }
                  if !it.enabled { d["enabled"] = false }
                  if !it.actions.isEmpty { d["actions"] = it.actions }
                  d["children"] = it.childCount
                  return d
              }])
    } else {
        emitText(renderAX(snap, maxNodes: maxNodes, showActions: !args.flag("no-actions")))
        if args.flag("verbose") {
            FileHandle.standardError.write("nodes=\(snap.items.count) elapsed=\(snap.elapsedMs)ms\n".data(using: .utf8)!)
        }
    }
    exit(0)
}

// MARK: - 命令：find
func cmdAXFind(_ args: Args) {
    gJSONMode = args.flag("json")
    gPretty = args.flag("pretty")
    let target = inputTarget(args)
    let pid = target.pid ?? resolvePid(args)
    let text = (args.str("text") ?? "").lowercased()
    let roleFilter = args.str("role")?.lowercased()
    let actionFilter = args.str("action")?.lowercased()
    let exact = args.flag("exact")
    guard !text.isEmpty || roleFilter != nil || actionFilter != nil else { fail("至少给 --text / --role / --action 之一") }
    let snap = walkAX(pid: pid, maxDepth: args.int("depth") ?? 15, maxNodes: args.int("max") ?? 4000, includeActions: true,
                      skipMenuBar: !args.flag("menubar"), windowID: target.windowId)
    if target.windowId != nil, snap.items.isEmpty { fail("无法读取目标窗口的辅助功能树", code: 5) }
    saveSnapshot(snap)  // find 也写快照，保证后续 --index 与本次结果同源
    let hits = snap.items.filter { it in
        if let r = roleFilter, !it.role.lowercased().contains(r) && !it.subrole.lowercased().contains(r) { return false }
        if let a = actionFilter, !it.actions.contains(where: { $0.lowercased().contains(a) }) { return false }
        if !text.isEmpty {
            if exact {
                // 精确模式：identifier / desc / title 任一完全相等才算命中，避免 "9" 撞 "99"
                let cands = [it.identifier, it.desc, it.title, it.value].map { $0.lowercased() }
                if !cands.contains(text) { return false }
            } else {
                let hay = [it.title, it.value, it.desc, it.identifier, it.role, it.subrole].joined(separator: " ").lowercased()
                if !hay.contains(text) { return false }
            }
        }
        return true
    }
    if gJSONMode {
        emit(["ok": true, "count": hits.count, "hits": hits.map { it -> [String: Any] in
            ["index": it.index, "path": it.path, "role": it.role, "subrole": it.subrole,
             "title": it.title, "value": it.value, "desc": it.desc, "actions": it.actions]
        }])
    } else {
        if hits.isEmpty { emitText("(无匹配)") }
        for it in hits.prefix(80) {
            let posStr = it.pos.map { String(format: "@(%.0f,%.0f)", $0.x, $0.y) } ?? ""
            let v = it.value.isEmpty ? "" : " value=\"\(it.value)\""
            emitText("[\(it.index)] path=\(it.path.map(String.init).joined(separator: "/")) \(it.role) \"\(it.title)\"\(v) \(posStr) \(it.actions.isEmpty ? "" : "actions=\(it.actions)")")
        }
    }
    exit(0)
}

// MARK: - 命令：act / set
func resolveElement(_ args: Args, pid: pid_t, windowID: CGWindowID? = nil) -> AXUIElement {
    let skipMenuBar = !args.flag("menubar")
    let hasIndex = args.str("index") != nil || args.flag("index")
    let hasPath = args.str("path") != nil || args.flag("path")
    guard !hasIndex || !hasPath else { fail("--index 和 --path 只能选一个") }
    if hasIndex {
        guard let idx = args.int("index"), idx >= 0 else { fail("--index 需要非负整数") }
        guard let paths = loadSnapshotPaths(pid, windowID: windowID), idx < paths.count,
              let element = elementAt(pid: pid, path: paths[idx], skipMenuBar: skipMenuBar,
                                      windowID: windowID) else {
            fail("index=\(idx) 对应元素已失效，请对同一目标重新运行 ax-tree")
        }
        return element
    }
    if hasPath {
        guard let rawPath = args.str("path"), !rawPath.isEmpty else { fail("--path 需要有效的 AX 路径") }
        let components = rawPath.split(separator: "/", omittingEmptySubsequences: false)
        let path = components.compactMap { Int($0) }
        guard path.count == components.count,
              let element = elementAt(pid: pid, path: path, skipMenuBar: skipMenuBar, windowID: windowID) else {
            fail("path 无效: \(rawPath)")
        }
        return element
    }
    if let windowID {
        guard let element = axWindowElement(pid: pid, windowID: windowID) else {
            fail("找不到窗口 \(windowID)")
        }
        return element
    }
    return windowsOf(pid).first ?? appElement(pid)
}

func cmdAXAct(_ args: Args) {
    gJSONMode = args.flag("json")
    let target = inputTarget(args)
    let pid = target.pid ?? resolvePid(args)
    let el = resolveElement(args, pid: pid, windowID: target.windowId)
    let action = args.str("action") ?? kAXPressAction as String
    enforceGuard(pid: pid, action: "ax-act \(action)")
    let err = AXUIElementPerformAction(el, action as CFString)
    let role = axStr(el, kAXRoleAttribute) ?? "?"
    let available = axActions(el)
    if gJSONMode {
        emit(["ok": err == .success, "action": action, "role": role,
              "error": err == .success ? "" : axErrorName(err), "availableActions": available])
    } else {
        emitText(err == .success ? "✅ \(action) on \(role)"
                 : "❌ \(action) 失败: \(axErrorName(err))  可用: \(available)")
    }
    exit(err == .success ? 0 : 1)
}

func cmdAXSet(_ args: Args) {
    gJSONMode = args.flag("json")
    let target = inputTarget(args)
    let pid = target.pid ?? resolvePid(args)
    let el = resolveElement(args, pid: pid, windowID: target.windowId)
    let attr = args.str("attr") ?? kAXValueAttribute as String
    enforceGuard(pid: pid, action: "ax-set \(attr)")
    let value = args.str("value") ?? ""
    var err: AXError
    if attr == kAXValueAttribute as String {
        // 先试 String，失败再试 数字
        err = AXUIElementSetAttributeValue(el, attr as CFString, value as CFString)
        if err == .illegalArgument || err == .failure, let d = Double(value) {
            err = AXUIElementSetAttributeValue(el, attr as CFString, NSNumber(value: d))
        }
    } else if attr == kAXPositionAttribute as String || attr == kAXSizeAttribute as String {
        fail("位置/尺寸请用 ax-move / ax-resize")
    } else {
        err = AXUIElementSetAttributeValue(el, attr as CFString, value as CFString)
    }
    if gJSONMode {
        emit(["ok": err == .success, "attr": attr, "error": err == .success ? "" : axErrorName(err)])
    } else {
        emitText(err == .success ? "✅ \(attr) = \(value)" : "❌ 设置失败: \(axErrorName(err))")
    }
    exit(err == .success ? 0 : 1)
}

func axErrorName(_ e: AXError) -> String {
    switch e {
    case .success: return "success"
    case .failure: return "failure"
    case .illegalArgument: return "illegalArgument"
    case .invalidUIElement: return "invalidUIElement"
    case .invalidUIElementObserver: return "invalidUIElementObserver"
    case .cannotComplete: return "cannotComplete"
    case .attributeUnsupported: return "attributeUnsupported"
    case .actionUnsupported: return "actionUnsupported"
    case .notificationUnsupported: return "notificationUnsupported"
    case .notImplemented: return "notImplemented"
    case .notificationAlreadyRegistered: return "notificationAlreadyRegistered"
    case .notificationNotRegistered: return "notificationNotRegistered"
    case .apiDisabled: return "apiDisabled(未授权辅助功能)"
    case .noValue: return "noValue"
    case .parameterizedAttributeUnsupported: return "parameterizedAttributeUnsupported"
    case .notEnoughPrecision: return "notEnoughPrecision"
    @unknown default: return "unknown(\(e.rawValue))"
    }
}

/// 命中测试：屏幕点 → UI 元素
func cmdAXHit(_ args: Args) {
    gJSONMode = args.flag("json")
    let x = args.dbl("x") ?? 0
    let y = args.dbl("y") ?? 0
    let sys = AXUIElementCreateSystemWide()
    var el: AXUIElement?
    let err = AXUIElementCopyElementAtPosition(sys, Float(x), Float(y), &el)
    guard err == .success, let e = el else {
        if gJSONMode { emit(["ok": false, "error": axErrorName(err)]) } else { emitText("无元素: \(axErrorName(err))") }
        exit(1)
    }
    let info: [String: Any] = [
        "ok": true, "role": axStr(e, kAXRoleAttribute) ?? "", "subrole": axStr(e, kAXSubroleAttribute) ?? "",
        "title": axStr(e, kAXTitleAttribute) ?? "", "desc": axStr(e, kAXDescriptionAttribute) ?? "",
        "value": (axAttr(e, kAXValueAttribute) as? String) ?? "",
        "pid": Int(axPid(e)), "actions": axActions(e)
    ]
    if gJSONMode { emit(info) } else {
        emitText("\(info["role"] ?? "") \"\(info["title"] ?? "")\" pid=\(info["pid"] ?? 0) actions=\(info["actions"] ?? [])")
    }
    exit(0)
}

func resolvePid(_ args: Args) -> pid_t {
    if let p = args.int("pid") { return pid_t(p) }
    if let t = args.str("app") {
        guard let app = findRunningApp(t) else { fail("找不到应用: \(t)") }
        return app.processIdentifier
    }
    // 前台 App
    if let front = NSWorkspace.shared.frontmostApplication { return front.processIdentifier }
    fail("需要 --pid 或 --app")
}

// MARK: - 命令：app-state（Codex 风格：截图 + AX 文本摘要）
func cmdAppState(_ args: Args) {
    gJSONMode = args.flag("json")
    gPretty = args.flag("pretty")
    let target = inputTarget(args)
    let pid = target.pid ?? resolvePid(args)
    let maxNodes = args.int("max") ?? 900
    let snap = walkAX(pid: pid, maxDepth: args.int("depth") ?? 14, maxNodes: maxNodes, includeActions: true,
                      skipMenuBar: !args.flag("menubar"), windowID: target.windowId)
    if target.windowId != nil, snap.items.isEmpty { fail("无法读取目标窗口的辅助功能树", code: 5) }
    saveSnapshot(snap)
    let text = renderAX(snap, maxNodes: maxNodes, showActions: true)

    if let wid = target.windowId ?? mainWindowId(for: pid) {
        let fm = FileManager.default
        let outURL = tmpDir().appendingPathComponent("appstate-\(pid)-\(Int(Date().timeIntervalSince1970)).png")
        if captureWindowOnce(windowId: wid, maxWidth: args.int("max-width"), to: outURL) {
            let size = (try? fm.attributesOfItem(atPath: outURL.path)[.size] as? Int) ?? 0
            if gJSONMode {
                emit(["ok": true, "pid": Int(pid), "app": findRunningApp("\(pid)")?.localizedName ?? "",
                      "windowId": wid, "screenshot": outURL.path, "screenshotBytes": size,
                      "axText": text, "nodeCount": snap.items.count])
            } else {
                emitText(text)
                emitText("\n[截图] \(outURL.path)")
            }
            exit(0)
        }
    }
    if gJSONMode {
        emit(["ok": true, "pid": Int(pid), "axText": text, "nodeCount": snap.items.count, "screenshot": NSNull()])
    } else {
        emitText(text)
    }
    exit(0)
}
