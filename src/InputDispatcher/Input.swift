import Foundation
import AppKit
import CoreGraphics
import ApplicationServices

// MARK: - 键码表（US 布局物理键位）
let keyCodes: [String: CGKeyCode] = [
    "a": 0, "s": 1, "d": 2, "f": 3, "h": 4, "g": 5, "z": 6, "x": 7, "c": 8, "v": 9,
    "b": 11, "q": 12, "w": 13, "e": 14, "r": 15, "y": 16, "t": 17,
    "1": 18, "2": 19, "3": 20, "4": 21, "6": 22, "5": 23, "equal": 24, "=": 24,
    "9": 25, "7": 26, "minus": 27, "-": 27, "8": 28, "0": 29, "rightbracket": 30, "]": 30,
    "o": 31, "u": 32, "leftbracket": 33, "[": 33, "i": 34, "p": 35,
    "Return": 36, "return": 36, "Enter": 36, "enter": 36,
    "l": 37, "j": 38, "quote": 39, "'": 39, "k": 40, "semicolon": 41, ";": 41,
    "backslash": 42, "\\": 42, "comma": 43, ",": 43, "slash": 44, "/": 44,
    "n": 45, "m": 46, "period": 47, ".": 47,
    "Tab": 48, "tab": 48, "Space": 49, "space": 49, "grave": 50, "`": 50,
    "BackSpace": 51, "backspace": 51, "Escape": 53, "esc": 53,
    "Right": 124, "Left": 123, "Down": 125, "Up": 126,
    "Home": 115, "End": 119, "Page_Up": 116, "PageUp": 116, "Page_Down": 121, "PageDown": 121,
    "Delete": 117, "ForwardDelete": 117,
    "F1": 122, "F2": 120, "F3": 99, "F4": 118, "F5": 96, "F6": 97,
    "F7": 98, "F8": 100, "F9": 101, "F10": 109, "F11": 103, "F12": 111,
    "KP_0": 82, "KP_1": 83, "KP_2": 84, "KP_3": 85, "KP_4": 86,
    "KP_5": 87, "KP_6": 88, "KP_7": 89, "KP_8": 91, "KP_9": 92,
    "KP_Enter": 76, "KP_Decimal": 65, "KP_Add": 69, "KP_Subtract": 78,
    "KP_Multiply": 67, "KP_Divide": 75
]

struct KeyCombo {
    var flags: CGEventFlags
    var keyCode: CGKeyCode
}

func parseKeyCombo(_ spec: String) -> KeyCombo? {
    let parts = spec.split(separator: "+").map { String($0).trimmingCharacters(in: .whitespaces) }
    guard !parts.isEmpty else { return nil }
    var flags: CGEventFlags = []
    for p in parts.dropLast() {
        switch p.lowercased() {
        case "cmd", "command", "super", "meta", "⌘": flags.insert(.maskCommand)
        case "shift", "⇧": flags.insert(.maskShift)
        case "alt", "opt", "option", "⌥": flags.insert(.maskAlternate)
        case "ctrl", "control", "⌃": flags.insert(.maskControl)
        case "fn": flags.insert(.maskSecondaryFn)
        default: return nil
        }
    }
    var last = parts.last!
    // 支持 "super+shift+A" 这种大写字母
    if last.count == 1 { last = last.lowercased() }
    guard let code = keyCodes[last] else { return nil }
    return KeyCombo(flags: flags, keyCode: code)
}

// MARK: - 事件源
let hidSource = CGEventSource(stateID: .hidSystemState)
let combinedSource = CGEventSource(stateID: .combinedSessionState)

/// 零干扰护栏：设置 WBCU_NO_HID_MOUSE=1 后，任何真实鼠标注入都会直接失败。
/// 用来在「不许碰用户鼠标」的任务里做结构性保证 —— 不是靠自觉，是代码路径被切断。
let hidMouseForbidden = ProcessInfo.processInfo.environment["WBCU_NO_HID_MOUSE"] == "1"

func assertHIDMouseAllowed(_ what: String) {
    if hidMouseForbidden {
        fail("本会话已禁用 HID 鼠标事件（WBCU_NO_HID_MOUSE=1），拒绝执行：\(what)。请改用 ax-act / ax-set / key / type 等后台通道。", code: 4)
    }
}

func postEvent(_ e: CGEvent, pid: pid_t?) {
    if let p = pid {
        e.postToPid(p)
    } else {
        e.post(tap: .cghidEventTap)
    }
}

// MARK: - 鼠标
func mousePointFromArgs(_ args: Args) -> CGPoint {
    guard let x = args.dbl("x"), let y = args.dbl("y"), x.isFinite, y.isFinite else {
        // 支持 --at "12,34"
        if let at = args.str("at") {
            let p = at.split(separator: ",").compactMap { Double($0.trimmingCharacters(in: .whitespaces)) }
            if p.count == 2, p.allSatisfy({ $0.isFinite }) { return CGPoint(x: p[0], y: p[1]) }
        }
        fail("需要 --x --y（屏幕坐标，左上原点，单位 point）")
    }
    return CGPoint(x: x, y: y)
}

func mouseEvent(_ type: CGEventType, _ p: CGPoint, button: CGMouseButton, clickState: Int64 = 1, windowId: CGWindowID? = nil) -> CGEvent? {
    guard let e = CGEvent(mouseEventSource: windowId == nil ? hidSource : combinedSource, mouseType: type, mouseCursorPosition: p, mouseButton: button) else { return nil }
    e.setIntegerValueField(.mouseEventClickState, value: clickState)
    if let w = windowId {
        e.setIntegerValueField(.mouseEventWindowUnderMousePointer, value: Int64(w))
        e.setIntegerValueField(.mouseEventWindowUnderMousePointerThatCanHandleThisEvent, value: Int64(w))
    }
    return e
}

func applyWindowContext(_ event: CGEvent, window: CGWin, at point: CGPoint) {
    event.setIntegerValueField(EVFIELD_WINDOW_NUMBER, value: Int64(window.id))
    event.setIntegerValueField(EVFIELD_WINDOW_CONTEXT, value: 12345)
    event.setIntegerValueField(EVFIELD_WIN_UNDER_PTR, value: Int64(window.id))
    event.setIntegerValueField(EVFIELD_WIN_HANDLER, value: Int64(window.id))
    cgSetWindowLocation?(event, windowLocal(from: point, in: window.bounds))
}

func moveMouse(_ p: CGPoint, pid: pid_t?, window: CGWin? = nil) {
    if pid == nil { assertHIDMouseAllowed("moveMouse") }
    guard let event = mouseEvent(.mouseMoved, p, button: .left, windowId: window?.id) else { fail("无法构造鼠标移动事件") }
    if let window, let pid {
        guard targetedMouseWindowIsSafe(pid: pid, windowID: window.id, frame: window.bounds, points: [p]) else {
            fail("目标窗口不可定向投递移动事件", code: 5)
        }
        applyWindowContext(event, window: window, at: p)
    }
    postEvent(event, pid: pid)
}

func clickMouse(at p: CGPoint, button: String, count: Int, pid: pid_t?, windowId: CGWindowID?) {
    assertHIDMouseAllowed("clickMouse")
    let (down, up, btn): (CGEventType, CGEventType, CGMouseButton) = {
        switch button.lowercased() {
        case "right", "r": return (.rightMouseDown, .rightMouseUp, .right)
        case "middle", "m": return (.otherMouseDown, .otherMouseUp, .center)
        default: return (.leftMouseDown, .leftMouseUp, .left)
        }
    }()
    // 先把指针移过去（真实 HID 移动，便于视觉/悬停效果）
    if pid == nil { moveMouse(p, pid: nil) }
    for i in 1...max(1, count) {
        if let d = mouseEvent(down, p, button: btn, clickState: Int64(i), windowId: windowId) { postEvent(d, pid: pid) }
        usleep(12_000)
        if let u = mouseEvent(up, p, button: btn, clickState: Int64(i), windowId: windowId) { postEvent(u, pid: pid) }
        if i < count { usleep(45_000) }
    }
}

func dragMouse(from a: CGPoint, to b: CGPoint, pid: pid_t?, windowId: CGWindowID?) {
    assertHIDMouseAllowed("dragMouse")
    moveMouse(a, pid: pid)
    usleep(60_000)
    if let d = mouseEvent(.leftMouseDown, a, button: .left, windowId: windowId) { postEvent(d, pid: pid) }
    let steps = 18
    for i in 1...steps {
        let t = Double(i) / Double(steps)
        let p = CGPoint(x: a.x + (b.x - a.x) * t, y: a.y + (b.y - a.y) * t)
        if let m = mouseEvent(.leftMouseDragged, p, button: .left, windowId: windowId) { postEvent(m, pid: pid) }
        usleep(9_000)
    }
    if let u = mouseEvent(.leftMouseUp, b, button: .left, windowId: windowId) { postEvent(u, pid: pid) }
}

func scrollMouse(dx: Int32, dy: Int32, at point: CGPoint?, pid: pid_t?, window: CGWin?) {
    if pid == nil {
        assertHIDMouseAllowed("scrollMouse")
        if let point { moveMouse(point, pid: nil); usleep(20_000) }
    }
    guard let event = CGEvent(scrollWheelEvent2Source: pid == nil ? hidSource : combinedSource, units: .line, wheelCount: 2,
                              wheel1: dy, wheel2: dx, wheel3: 0) else { fail("无法构造滚动事件") }
    if let point { event.location = point }
    if let window, let pid {
        guard targetedMouseWindowIsSafe(pid: pid, windowID: window.id, frame: window.bounds,
                                        points: [event.location]) else {
            fail("目标窗口不可定向投递滚动事件", code: 5)
        }
        applyWindowContext(event, window: window, at: event.location)
    }
    postEvent(event, pid: pid)
}

// MARK: - 键盘
@discardableResult
func pressKeyCombo(_ combo: KeyCombo, pid: pid_t?, windowID: CGWindowID? = nil) -> Bool {
    guard CGPreflightPostEventAccess() else { return false }
    let source = pid == nil ? hidSource : combinedSource
    guard let down = CGEvent(keyboardEventSource: source, virtualKey: combo.keyCode, keyDown: true),
          let up = CGEvent(keyboardEventSource: source, virtualKey: combo.keyCode, keyDown: false) else { return false }
    down.flags = combo.flags
    up.flags = combo.flags
    if let windowID {
        guard let pid, focusedAXWindowMatches(pid: pid, windowID: windowID) else { return false }
    }
    postEvent(down, pid: pid)
    if windowID == nil { usleep(8_000) }
    postEvent(up, pid: pid)
    return true
}

@discardableResult
func typeText(_ text: String, pid: pid_t?, perCharDelayUs: UInt32 = 3_000,
              windowID: CGWindowID? = nil, expectedElement: AXUIElement? = nil) -> Bool {
    guard CGPreflightPostEventAccess() else { return false }
    let pinnedElement: AXUIElement?
    if let windowID {
        guard let pid,
              let element = expectedElement ?? focusedAXElement(pid: pid),
              elementBelongsToAXWindow(element, pid: pid, windowID: windowID) else { return false }
        pinnedElement = element
    } else {
        guard expectedElement == nil else { return false }
        pinnedElement = nil
    }
    let source = pid == nil ? hidSource : combinedSource
    let chars = Array(text.utf16)
    var pairs: [(down: CGEvent, up: CGEvent)] = []
    var offset = 0
    while offset < chars.count {
        var end = min(offset + 16, chars.count)
        if end < chars.count && UTF16.isTrailSurrogate(chars[end]) { end -= 1 }
        var chunk = Array(chars[offset..<end])
        guard let down = CGEvent(keyboardEventSource: source, virtualKey: 0, keyDown: true),
              let up = CGEvent(keyboardEventSource: source, virtualKey: 0, keyDown: false) else { return false }
        down.keyboardSetUnicodeString(stringLength: chunk.count, unicodeString: &chunk)
        up.keyboardSetUnicodeString(stringLength: chunk.count, unicodeString: &chunk)
        pairs.append((down, up))
        offset = end
    }
    for pair in pairs {
        if let windowID, let pinnedElement {
            guard let pid, focusedAXWindowMatches(pid: pid, windowID: windowID),
                  let focused = focusedAXElement(pid: pid), CFEqual(pinnedElement, focused) else { return false }
        }
        postEvent(pair.down, pid: pid)
        postEvent(pair.up, pid: pid)
        usleep(perCharDelayUs)
    }
    return true
}

// MARK: - 命令
func inputTarget(_ args: Args) -> (pid: pid_t?, windowId: CGWindowID?) {
    var pid: pid_t?
    if args.str("pid") != nil || args.flag("pid") {
        guard let value = args.int("pid"), let target = pid_t(exactly: value), target > 0 else {
            fail("--pid 需要有效的进程号")
        }
        pid = target
    }
    if args.str("app") != nil || args.flag("app") {
        guard let token = args.str("app"), !token.isEmpty,
              let app = findRunningApp(token) else { fail("找不到应用: \(args.str("app") ?? "")", code: 5) }
        if let pid, pid != app.processIdentifier { fail("--app 与 --pid 指向不同进程", code: 5) }
        pid = app.processIdentifier
    }
    if args.str("window") != nil || args.flag("window") {
        guard let value = args.int("window"), let wid = CGWindowID(exactly: value), wid != 0 else {
            fail("--window 需要有效的窗口号")
        }
        guard let owner = pidForWindow(wid), owner > 0 else { fail("找不到窗口 \(wid)", code: 5) }
        if let pid, pid != owner { fail("窗口 \(wid) 不属于进程 \(pid)", code: 5) }
        return (owner, wid)
    }
    if let pid, kill(pid, 0) != 0 && errno != EPERM {
        fail("找不到进程 \(pid)", code: 5)
    }
    return (pid, nil)
}

func inputWindow(pid: pid_t?, windowId: CGWindowID?, containing point: CGPoint?) -> CGWin? {
    guard let pid else { return nil }
    let all = listCGWindows(onScreenOnly: false)
    if let windowId {
        guard let window = all.first(where: { $0.id == windowId && $0.pid == pid }) else {
            fail("目标窗口 \(windowId) 已丢失", code: 5)
        }
        if let point, !window.bounds.contains(point) { fail("坐标不在窗口 \(windowId) 内", code: 5) }
        return window
    }
    guard let point else { return nil }
    let matches = all.filter { $0.pid == pid && $0.bounds.contains(point) }
    guard matches.count <= 1 else { fail("坐标命中多个目标应用窗口，请用 --window 指定窗口", code: 5) }
    return matches.first
}

func requireEventAccess() {
    guard CGPreflightPostEventAccess() else { fail("当前进程没有事件投递权限", code: 4) }
}

func eventInputTarget(_ args: Args, action: String) -> (pid: pid_t?, windowId: CGWindowID?) {
    let target = inputTarget(args)
    if let pid = target.pid {
        enforceGuard(pid: pid, action: action)
    } else if !args.flag("allow-global") {
        fail("缺少输入目标；请用 --app、--pid 或 --window 指定，或显式加 --allow-global", code: 6)
    }
    requireEventAccess()
    return target
}

func cmdClick(_ args: Args) {
    gJSONMode = args.flag("json")
    gPretty = args.flag("pretty")
    let p = mousePointFromArgs(args)
    let (pid, wid) = inputTarget(args)
    let button = (args.str("button") ?? "left").lowercased()
    let count = args.int("count") ?? 1
    guard ["left", "l", "right", "r", "middle", "m"].contains(button) else {
        fail("--button 需要 left、right 或 middle")
    }
    guard count > 0, args.str("count") == nil || args.int("count") != nil, !args.flag("count") else {
        fail("--count 需要正整数")
    }
    let mode = (args.str("mode") ?? (pid == nil && args.flag("allow-global") ? "global" : "auto")).lowercased()
    guard ["auto", "ax", "targeted", "global"].contains(mode) else { fail("不支持的点击模式: \(mode)") }
    let axCompatible = (button == "left" || button == "l") && count == 1
    if mode == "ax", !axCompatible { fail("AXPress 只支持左键单击") }
    if mode == "global", !args.flag("allow-global") {
        fail("全局鼠标注入会移动用户真实指针，需 --allow-global", code: 6)
    }
    let window = mode == "global" && wid == nil ? nil : inputWindow(pid: pid, windowId: wid, containing: p)
    if mode != "global", window == nil { fail("找不到包含该点的目标窗口；请使用 --window <id>", code: 5) }
    enforceGuard(pid: pid ?? 0, action: "click")
    let verify = args.flag("verify")
    let fpBefore = verify ? pid.map { axFingerprint(pid: $0, windowID: window?.id) } : nil
    let cursorBefore = CGEvent(source: nil)?.location
    let wantGhost = args.flag("ghost") || ProcessInfo.processInfo.environment["WBCU_GHOST"] == "1"

    var usedMode = mode
    var axAction = ""
    var axAttempted = false
    if mode == "global" {
        requireEventAccess()
        clickMouse(at: p, button: button, count: count, pid: nil, windowId: window?.id)
    } else if let window {
        if axCompatible, mode != "targeted",
           let element = findPressableElement(pid: window.pid, at: p, windowId: window.id) {
            axAttempted = true
            guard let liveWindow = inputWindow(pid: window.pid, windowId: window.id, containing: p),
                  liveWindow.bounds == window.bounds,
                  elementBelongsToAXWindow(element, pid: window.pid, windowID: window.id) else {
                fail("点击前目标窗口已变化", code: 5)
            }
            let result = AXUIElementPerformAction(element, kAXPressAction as CFString)
            if result == .success {
                usedMode = "ax"
                axAction = kAXPressAction as String
            } else if mode == "ax" || result != .actionUnsupported {
                fail("AXPress 失败: \(axErrorName(result))", code: 3)
            }
        }
        if axAction.isEmpty {
            if mode == "ax" { fail("目标窗口内找不到可 AXPress 的控件", code: 5) }
            requireEventAccess()
            guard let liveWindow = inputWindow(pid: window.pid, windowId: window.id, containing: p),
                  liveWindow.bounds == window.bounds else { fail("点击前目标窗口已变化", code: 5) }
            guard targetedClick(at: p, pid: window.pid, windowId: window.id, windowFrame: liveWindow.bounds,
                                button: button, clickCount: count) else {
                fail("无法向目标窗口投递定向点击", code: 3)
            }
            usedMode = "targeted"
        }
    }

    var changed: Bool?
    if let before = fpBefore, before.nodes > 1, let pid {
        usleep(260_000)
        let after = axFingerprint(pid: pid, windowID: window?.id)
        if after.nodes > 1 { changed = after.hash != before.hash }
    }
    let verification = verify ? changed.map { $0 ? "changed" : "no_observable_change" } ?? "inconclusive"
        : "not_requested"
    let ok = !verify || changed == true
    let pointerMoved = cursorBefore.flatMap { before in
        CGEvent(source: nil).map { hypot($0.location.x - before.x, $0.location.y - before.y) >= 1.5 }
    }
    if wantGhost { ghostClick(p, usedMode) }

    if gJSONMode {
        emit(["ok": ok, "action": "click", "mode": usedMode, "escalatedFromAX": axAttempted && usedMode == "targeted",
              "x": p.x, "y": p.y, "button": button, "count": count, "pid": pid ?? 0,
              "windowId": window?.id ?? 0, "axAction": axAction, "uiChanged": changed as Any? ?? NSNull(),
              "verification": verification, "pointerMoved": pointerMoved as Any? ?? NSNull()])
    } else {
        emitText("\(ok ? "✅" : "❌") \(usedMode) click \(button)x\(count) @\(p): \(verification)")
    }
    exit(ok ? 0 : 3)
}

func cmdMove(_ args: Args) {
    gJSONMode = args.flag("json")
    let p = mousePointFromArgs(args)
    let (pid, wid) = eventInputTarget(args, action: "move")
    let window = inputWindow(pid: pid, windowId: wid, containing: p)
    if pid != nil, window == nil { fail("找不到目标窗口；请用 --window 指定", code: 5) }
    moveMouse(p, pid: pid, window: window)
    if gJSONMode { emit(["ok": true, "x": p.x, "y": p.y, "target": pid ?? 0, "windowId": window?.id ?? 0]) }
    else { emitText("✅ move @\(p)") }
    exit(0)
}

func cmdDrag(_ args: Args) {
    gJSONMode = args.flag("json")
    guard let x1 = args.dbl("x1"), let y1 = args.dbl("y1"),
          let x2 = args.dbl("x2"), let y2 = args.dbl("y2") else { fail("需要 --x1 --y1 --x2 --y2") }
    let (pid, wid) = inputTarget(args)
    let mode = (args.str("mode") ?? "targeted").lowercased()
    let a = CGPoint(x: x1, y: y1), b = CGPoint(x: x2, y: y2)
    guard [x1, y1, x2, y2].allSatisfy({ $0.isFinite }) else { fail("拖拽坐标必须是有限数值") }
    guard mode == "targeted" || mode == "global" else { fail("不支持的拖拽模式: \(mode)") }
    let window = mode == "global" && wid == nil ? nil : inputWindow(pid: pid, windowId: wid, containing: a)
    enforceGuard(pid: pid ?? 0, action: "drag")
    let wantGhost = args.flag("ghost") || ProcessInfo.processInfo.environment["WBCU_GHOST"] == "1"
    if wantGhost { ghostMove(a); usleep(100_000) }

    var used = "targeted"
    if mode == "global" {
        guard args.flag("allow-global") else { fail("全局拖拽会移动真实指针，需 --allow-global", code: 6) }
        requireEventAccess()
        dragMouse(from: a, to: b, pid: nil, windowId: window?.id); used = "global"
    } else if let window {
        requireEventAccess()
        guard window.bounds.contains(b) else { fail("拖拽终点不在窗口 \(window.id) 内", code: 5) }
        guard targetedDrag(from: a, to: b, pid: window.pid, windowId: window.id,
                           windowFrame: window.bounds) else { fail("无法投递定向拖拽", code: 3) }
    } else {
        fail("找不到目标窗口；用 --window <id> 指定，或加 --allow-global", code: 5)
    }
    if wantGhost { ghostClick(b, "drag") }
    if gJSONMode { emit(["ok": true, "mode": used, "from": [x1, y1], "to": [x2, y2]]) }
    else { emitText("✅ \(used) drag (\(Int(x1)),\(Int(y1))) → (\(Int(x2)),\(Int(y2)))") }
    exit(0)
}

private func cmdAXScroll(_ args: Args) -> Never {
    guard let index = args.int("element"), index >= 0,
          let position = args.dbl("position"), position.isFinite, (0...1).contains(position),
          !["dx", "dy", "pages", "allow-global"].contains(where: { args.str($0) != nil || args.flag($0) }) else {
        fail("语义滚动使用 --window <id> --element <index> --position <0..1>")
    }
    let (pid, windowID) = inputTarget(args)
    guard let pid, let windowID else { fail("语义滚动需要显式绑定 --window", code: 5) }
    enforceGuard(pid: pid, action: "scroll AX")
    guard let paths = loadSnapshotPaths(pid, windowID: windowID), paths.indices.contains(index),
          let element = elementAt(pid: pid, path: paths[index], windowID: windowID) else {
        fail("请先对同一窗口运行 ax-tree，取得有效元素 index", code: 5)
    }

    let scrollBar: AXUIElement
    let role = axStr(element, kAXRoleAttribute)
    if role == (kAXScrollBarRole as String) {
        scrollBar = element
    } else if role == (kAXScrollAreaRole as String) {
        guard let bar = axAttr(element, kAXVerticalScrollBarAttribute),
              CFGetTypeID(bar) == AXUIElementGetTypeID() else {
            fail("目标区域未公开垂直滚动条，请指定窗口内的 AXScrollBar", code: 5)
        }
        scrollBar = bar as! AXUIElement
    } else {
        fail("目标元素应为 AXScrollBar 或 AXScrollArea", code: 5)
    }
    guard axStr(scrollBar, kAXRoleAttribute) == (kAXScrollBarRole as String),
          elementBelongsToAXWindow(scrollBar, pid: pid, windowID: windowID) else {
        fail("滚动条不属于目标窗口", code: 5)
    }

    let tolerance = 0.0001
    func readPosition() -> Double? {
        guard elementBelongsToAXWindow(scrollBar, pid: pid, windowID: windowID),
              let value = (axAttr(scrollBar, kAXValueAttribute) as? NSNumber)?.doubleValue,
              value.isFinite, (0...1).contains(value) else { return nil }
        return value
    }
    guard let before = readPosition() else { fail("滚动条没有可读的 0..1 AXValue", code: 5) }
    let alreadySatisfied = abs(before - position) <= tolerance
    var after: Double? = before
    if !alreadySatisfied {
        var settable = DarwinBoolean(false)
        guard AXUIElementIsAttributeSettable(scrollBar, kAXValueAttribute as CFString, &settable) == .success,
              settable.boolValue,
              elementBelongsToAXWindow(scrollBar, pid: pid, windowID: windowID) else {
            fail("目标滚动条 AXValue 不可写", code: 5)
        }
        let result = AXUIElementSetAttributeValue(scrollBar, kAXValueAttribute as CFString, NSNumber(value: position))
        guard result == .success else { fail("滚动位置未确认: \(axErrorName(result))", code: 3) }
        let started = nowNs()
        repeat {
            after = readPosition()
            if let after, abs(after - position) <= tolerance { break }
            usleep(20_000)
        } while after != nil && msSince(started) < 350
    }
    let verified = after.map { abs($0 - position) <= tolerance } ?? false
    if gJSONMode {
        emit(["ok": verified, "mode": "ax-scrollbar", "target": Int(pid), "windowId": Int(windowID),
              "element": index, "before": before, "after": after as Any? ?? NSNull(), "requested": position,
              "verification": verified ? (alreadySatisfied ? "already_satisfied" : "ax_value_matches") : "ax_value_unconfirmed"])
    } else {
        emitText(verified ? "滚动位置已确认：\(position)" : "滚动位置未确认")
    }
    exit(verified ? 0 : 3)
}

func cmdScroll(_ args: Args) {
    gJSONMode = args.flag("json")
    if ["element", "position"].contains(where: { args.str($0) != nil || args.flag($0) }) {
        cmdAXScroll(args)
    }
    let dx = args.str("dx").map { Int32($0) } ?? 0
    let dy = args.str("dy").map { Int32($0) }
        ?? args.str("pages").map { raw in
            Int32(raw).flatMap { value in
                let (product, overflow) = value.multipliedReportingOverflow(by: 5)
                return overflow ? nil : product
            }
        } ?? -3
    guard let dx, let dy else { fail("--dx、--dy 和 --pages 需要有效的滚动量") }
    let (pid, wid) = eventInputTarget(args, action: "scroll")
    let point = args.str("x") != nil || args.str("y") != nil ? mousePointFromArgs(args) : nil
    let window = inputWindow(pid: pid, windowId: wid, containing: point)
    if pid != nil, window == nil { fail("找不到滚动目标窗口；请用 --window 指定", code: 5) }
    let location = point ?? window.map { CGPoint(x: $0.bounds.midX, y: $0.bounds.midY) }
    scrollMouse(dx: dx, dy: dy, at: location, pid: pid, window: window)
    if gJSONMode {
        emit(["ok": true, "mode": pid == nil ? "global" : "targeted", "verification": "not_requested",
              "dx": dx, "dy": dy, "target": pid ?? 0, "windowId": window?.id ?? 0])
    }
    else { emitText("✅ scroll dx=\(dx) dy=\(dy)") }
    exit(0)
}

func cmdKey(_ args: Args) {
    gJSONMode = args.flag("json")
    let spec = args.str("combo") ?? args.str("key") ?? args.positional.first ?? ""
    guard let combo = parseKeyCombo(spec) else { fail("无法解析按键: \(spec)（示例: cmd+shift+g / Return / super+c）") }
    let (pid, windowID) = eventInputTarget(args, action: "key \(spec)")
    let repeatCount = args.int("repeat") ?? 1
    for _ in 0..<max(1, repeatCount) {
        guard pressKeyCombo(combo, pid: pid, windowID: windowID) else {
            fail("目标窗口没有键盘焦点，或无法构造按键事件", code: 3)
        }
        usleep(30_000)
    }
    if gJSONMode { emit(["ok": true, "combo": spec, "target": pid.map { Int($0) } ?? 0, "repeat": repeatCount]) }
    else { emitText("✅ key \(spec)\(pid != nil ? " → pid \(pid!)" : " (前台)")") }
    exit(0)
}

func cmdType(_ args: Args) {
    gJSONMode = args.flag("json")
    let text = args.str("text") ?? args.positional.joined(separator: " ")
    guard !text.isEmpty else { fail("需要 --text") }
    let (pid, windowID) = eventInputTarget(args, action: "type")
    guard typeText(text, pid: pid, windowID: windowID) else {
        fail("目标窗口没有键盘焦点，或文本事件未完整投递", code: 3)
    }
    if gJSONMode { emit(["ok": true, "chars": text.count, "target": pid.map { Int($0) } ?? 0]) }
    else { emitText("✅ typed \(text.count) chars\(pid != nil ? " → pid \(pid!)" : "")") }
    exit(0)
}

// MARK: - 启动应用（不抢前台）

/// `wbcu launch --app <bundleId|名称>`
///
/// 存在的理由只有一个：**首次打开目标应用时不要抢用户的前台**。
/// Agent 最自然的行为是 `open -a Calculator` —— 那条命令必然把 Calculator 顶到最前。
/// 这里用 NSWorkspace.OpenConfiguration.activates = false，从 API 层面就说清楚
/// 「我要它启动，但不要它上前台」，不是启动完再偷偷切回去。
///
/// 已经在运行 → 直接返回，不做任何激活。
func cmdLaunch(_ args: Args) {
    gJSONMode = args.flag("json")
    guard let token = args.str("app") else { fail("需要 --app <bundleId|名称>") }

    // 已在运行：什么都不做。这一步是「避免重复启动」的关键，
    // 因为重复 `open -a` 会把窗口重新带到前台。
    if let running = findRunningApp(token) {
        let out: [String: Any] = ["ok": true, "launched": false, "alreadyRunning": true,
                                  "pid": Int(running.processIdentifier),
                                  "name": running.localizedName ?? "",
                                  "bundleId": running.bundleIdentifier ?? "",
                                  "activated": false]
        if gJSONMode { emit(out) }
        else { emitText("· \(running.localizedName ?? token) 已在运行（pid \(running.processIdentifier)），未激活") }
        exit(0)
    }

    var url: URL? = NSWorkspace.shared.urlForApplication(withBundleIdentifier: token)
    if url == nil {
        // 允许传应用名
        let candidates = ["/System/Applications/\(token).app",
                          "/Applications/\(token).app",
                          NSHomeDirectory() + "/Applications/\(token).app"]
        url = candidates.map { URL(fileURLWithPath: $0) }
            .first { FileManager.default.fileExists(atPath: $0.path) }
    }
    if url == nil { url = NSWorkspace.shared.urlForApplication(toOpen: URL(fileURLWithPath: token)) }
    guard let appURL = url else { fail("找不到应用: \(token)") }

    let cfg = NSWorkspace.OpenConfiguration()
    // 核心：不激活。用户说的「首次可以显示，但别抢前台」就落在这个开关上。
    cfg.activates = args.flag("foreground")
    cfg.addsToRecentItems = false
    cfg.createsNewApplicationInstance = false

    var resultPid: pid_t = 0
    var errMsg = ""
    let sem = DispatchSemaphore(value: 0)
    NSWorkspace.shared.openApplication(at: appURL, configuration: cfg) { app, err in
        if let app { resultPid = app.processIdentifier }
        if let err { errMsg = err.localizedDescription }
        sem.signal()
    }
    _ = sem.wait(timeout: .now() + 8)

    let out: [String: Any] = ["ok": resultPid > 0, "launched": resultPid > 0,
                              "alreadyRunning": false, "pid": Int(resultPid),
                              "name": appURL.deletingPathExtension().lastPathComponent,
                              "activated": args.flag("foreground"),
                              "error": errMsg]
    if gJSONMode { emit(out) }
    else if resultPid > 0 {
        emitText(args.flag("foreground")
                 ? "✅ 已启动并激活 \(out["name"] ?? "")（pid \(resultPid)）"
                 : "✅ 已后台启动 \(out["name"] ?? "")（pid \(resultPid)），未抢前台")
    } else {
        emitText("❌ 启动失败: \(errMsg)")
    }
    exit(resultPid > 0 ? 0 : 1)
}

// MARK: - 应用激活 / 窗口移动
func cmdActivate(_ args: Args) {
    gJSONMode = args.flag("json")
    guard let t = args.str("app") ?? args.str("pid") else { fail("需要 --app 或 --pid") }
    guard let app = findRunningApp(t) else { fail("找不到应用: \(t)") }
    let ok = app.activate(options: [.activateAllWindows])
    if gJSONMode { emit(["ok": ok, "pid": Int(app.processIdentifier), "name": app.localizedName ?? ""]) }
    else { emitText(ok ? "✅ 已激活 \(app.localizedName ?? "")" : "❌ 激活失败") }
    exit(ok ? 0 : 1)
}

func cmdWindowMove(_ args: Args) {
    gJSONMode = args.flag("json")
    let pid = resolvePid(args)
    guard let win = windowsOf(pid).first else { fail("应用没有窗口") }
    if let x = args.dbl("x"), let y = args.dbl("y") {
        var p = CGPoint(x: x, y: y)
        if let v = AXValueCreate(.cgPoint, &p) {
            let e = AXUIElementSetAttributeValue(win, kAXPositionAttribute as CFString, v)
            if e != .success { fail("设置位置失败: \(axErrorName(e))") }
        }
    }
    if let w = args.dbl("w"), let h = args.dbl("h") {
        var s = CGSize(width: w, height: h)
        if let v = AXValueCreate(.cgSize, &s) {
            let e = AXUIElementSetAttributeValue(win, kAXSizeAttribute as CFString, v)
            if e != .success { fail("设置尺寸失败: \(axErrorName(e))") }
        }
    }
    let pos = axPoint(win, kAXPositionAttribute) ?? .zero
    let size = axSize(win, kAXSizeAttribute) ?? .zero
    if gJSONMode { emit(["ok": true, "x": pos.x, "y": pos.y, "w": size.width, "h": size.height]) }
    else { emitText("✅ 窗口 @(\(Int(pos.x)),\(Int(pos.y))) \(Int(size.width))x\(Int(size.height)))") }
    exit(0)
}
