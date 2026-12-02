import Foundation
import AppKit
import CoreGraphics
import Darwin

// ============================================================
// 进程级定向投递（Process-targeted dispatch）
//
// 与全局 HID 注入的本质区别：
//   CGEvent.post(tap:)      → 进入系统事件流，由 WindowServer 按光标位置派发
//   CGEvent.postToPid(pid)  → 直接塞进目标进程的事件队列
//
// 但裸投递对 AppKit/SwiftUI/WKWebView 都无效（本机实测 0/3）。
// 必须补上「窗口上下文」：事件字段 51（窗口号）+ 58，或窗口局部坐标。
// 51/58 未文档化，因此每次都要用「UI 是否真的变了」来验证，不能只看投递返回。
// ============================================================

typealias CGSetWindowLocFn = @convention(c) (CGEvent, CGPoint) -> Void

let cgSetWindowLocation: CGSetWindowLocFn? = {
    guard let p = dlsym(UnsafeMutableRawPointer(bitPattern: -2), "CGEventSetWindowLocation") else { return nil }
    return unsafeBitCast(p, to: CGSetWindowLocFn.self)
}()

let EVFIELD_WINDOW_NUMBER = CGEventField(rawValue: 51)!     // 未文档化：目标窗口号
let EVFIELD_WINDOW_CONTEXT = CGEventField(rawValue: 58)!     // 未文档化：窗口上下文
let EVFIELD_WIN_UNDER_PTR = CGEventField(rawValue: 91)!      // kCGMouseEventWindowUnderMousePointer
let EVFIELD_WIN_HANDLER = CGEventField(rawValue: 92)!        // ...ThatCanHandleThisEvent

/// 屏幕事件按 PID 投递，窗口字段不可作为回执。已知可能命中同一进程别的窗口时停止。
func targetedMouseWindowIsSafe(pid: pid_t, windowID: CGWindowID, frame: CGRect,
                               points: [CGPoint]) -> Bool {
    let windows = listCGWindows(onScreenOnly: true).filter { $0.pid == pid }
    let isFrontApp = NSWorkspace.shared.frontmostApplication?.processIdentifier == pid
    let focused = isFrontApp ? focusedAXWindowID(pid: pid) : nil
    return allowsTargetedMouseDispatch(windowID: windowID, frame: frame, points: points,
                                       windows: windows, isFrontApp: isFrontApp, focused: focused)
}

func allowsTargetedMouseDispatch(windowID: CGWindowID, frame: CGRect, points: [CGPoint],
                                 windows: [CGWin], isFrontApp: Bool, focused: CGWindowID?) -> Bool {
    guard let target = windows.first(where: { $0.id == windowID }), target.bounds == frame,
          points.allSatisfy(frame.contains) else { return false }
    let siblings = windows.filter {
        $0.pid == target.pid && $0.id != windowID && $0.alpha > 0.02
            && $0.bounds.width > 2 && $0.bounds.height > 2
    }
    guard !siblings.contains(where: { sibling in points.contains(where: sibling.bounds.contains) }) else {
        return false
    }
    if isFrontApp {
        if let focused { return focused == windowID }
        return siblings.isEmpty
    }
    return true
}

/// 定向点击：坐标点用「全局屏幕坐标（左上原点 point）」，内部换算成窗口局部坐标
@discardableResult
func targetedClick(at globalPoint: CGPoint,
                   pid: pid_t,
                   windowId: CGWindowID,
                   windowFrame: CGRect,
                   button: String = "left",
                   clickCount: Int = 1) -> Bool {
    guard clickCount > 0, windowFrame.contains(globalPoint),
          CGPreflightPostEventAccess() else { return false }
    let local = windowLocal(from: globalPoint, in: windowFrame)

    let (down, up, btn): (CGEventType, CGEventType, CGMouseButton) = {
        switch button.lowercased() {
        case "right", "r": return (.rightMouseDown, .rightMouseUp, .right)
        case "middle", "m": return (.otherMouseDown, .otherMouseUp, .center)
        default: return (.leftMouseDown, .leftMouseUp, .left)
        }
    }()

    func mk(_ type: CGEventType, _ state: Int64) -> CGEvent? {
        guard let e = CGEvent(mouseEventSource: nil, mouseType: type,
                              mouseCursorPosition: globalPoint, mouseButton: btn) else { return nil }
        e.setIntegerValueField(.mouseEventClickState, value: state)
        e.setIntegerValueField(EVFIELD_WINDOW_NUMBER, value: Int64(windowId))
        e.setIntegerValueField(EVFIELD_WINDOW_CONTEXT, value: 12345)
        e.setIntegerValueField(EVFIELD_WIN_UNDER_PTR, value: Int64(windowId))
        e.setIntegerValueField(EVFIELD_WIN_HANDLER, value: Int64(windowId))
        cgSetWindowLocation?(e, local)
        return e
    }

    // 在投递任何事件前构造所有按下和抬起事件，避免分配失败留下半个点击。
    var pairs: [(down: CGEvent, up: CGEvent)] = []
    for i in 1...clickCount {
        guard let downEvent = mk(down, Int64(i)), let upEvent = mk(up, Int64(i)) else { return false }
        pairs.append((downEvent, upEvent))
    }
    guard let primer = mk(.mouseMoved, 0),
          targetedMouseWindowIsSafe(pid: pid, windowID: windowId, frame: windowFrame,
                                    points: [globalPoint]) else { return false }

    // 非激活窗口使用带窗口上下文的 mouseMoved 预热。
    primer.postToPid(pid)
    usleep(35_000)
    for (index, pair) in pairs.enumerated() {
        guard targetedMouseWindowIsSafe(pid: pid, windowID: windowId, frame: windowFrame,
                                        points: [globalPoint]) else { return false }
        pair.down.postToPid(pid)
        usleep(28_000)
        pair.up.postToPid(pid)
        if index + 1 < pairs.count { usleep(80_000) }
    }
    return true
}

/// 定向拖拽：Down → 若干 Dragged → Up，全部带窗口上下文
@discardableResult
func targetedDrag(from a: CGPoint, to b: CGPoint,
                  pid: pid_t, windowId: CGWindowID, windowFrame: CGRect) -> Bool {
    guard windowFrame.contains(a), windowFrame.contains(b),
          CGPreflightPostEventAccess() else { return false }
    func mk(_ type: CGEventType, _ p: CGPoint) -> CGEvent? {
        guard let e = CGEvent(mouseEventSource: nil, mouseType: type,
                              mouseCursorPosition: p, mouseButton: .left) else { return nil }
        e.setIntegerValueField(.mouseEventClickState, value: 1)
        e.setIntegerValueField(EVFIELD_WINDOW_NUMBER, value: Int64(windowId))
        e.setIntegerValueField(EVFIELD_WINDOW_CONTEXT, value: 12345)
        e.setIntegerValueField(EVFIELD_WIN_UNDER_PTR, value: Int64(windowId))
        e.setIntegerValueField(EVFIELD_WIN_HANDLER, value: Int64(windowId))
        cgSetWindowLocation?(e, windowLocal(from: p, in: windowFrame))
        return e
    }
    guard let down = mk(.leftMouseDown, a), let up = mk(.leftMouseUp, b) else { return false }
    var dragged: [CGEvent] = []
    var points = [a]
    let steps = 16
    for i in 1...steps {
        let t = Double(i) / Double(steps)
        let p = CGPoint(x: a.x + (b.x - a.x) * t, y: a.y + (b.y - a.y) * t)
        guard let move = mk(.leftMouseDragged, p) else { return false }
        dragged.append(move)
        points.append(p)
    }
    guard targetedMouseWindowIsSafe(pid: pid, windowID: windowId, frame: windowFrame,
                                    points: points) else { return false }
    down.postToPid(pid)
    for move in dragged {
        move.postToPid(pid)
        usleep(11_000)
    }
    up.postToPid(pid)
    return true
}

// MARK: - 结果验证器
//
// 投递成功 ≠ 操作成功。必须观察目标 UI 真的变了。
// 这里用「AX 树指纹」做前后对比：对同一 pid 取 (role|title|value|enabled) 的稳定摘要。

func axFingerprint(pid: pid_t, windowID: CGWindowID? = nil, maxNodes: Int = 600) -> (hash: String, nodes: Int) {
    let snap = walkAX(pid: pid, maxDepth: 14, maxNodes: maxNodes,
                      includeActions: false, skipMenuBar: true, windowID: windowID)
    guard let root = snap.items.first, root.role != "?" else { return ("", 0) }
    var h = 5381
    for it in snap.items {
        for ch in (it.role + "|" + it.title + "|" + it.value + "|" + it.desc + "|" + String(it.enabled)) .unicodeScalars {
            h = (h &* 33) &+ Int(ch.value & 0xFFFF)
        }
    }
    return (String(format: "%08x", h & 0xFFFFFFF), snap.items.count)
}

// MARK: - Agent Cursor 客户端（三层中的「可视化」层）
//
// 注意：这里只发命令、读状态，不参与投递。可视化层挂掉，投递照常。

private func sendGhostAction(_ message: [String: Any], action: GhostAction?) -> [String: Any]? {
    ghostCall(action?.payload(message) ?? message)
}

func ghostGoto(window: CGWindowID, local: CGPoint, animated: Bool = true,
               label: String = "", pid: pid_t = 0, action: GhostAction? = nil) -> [String: Any]? {
    guard ensureGhostDaemon(owner: action?.owner) else { return nil }
    return sendGhostAction(["op": "goto", "windowId": Int(window), "localX": local.x, "localY": local.y,
                            "animate": animated, "label": label, "pid": Int(pid)], action: action)
}

func ghostGoto(global p: CGPoint, animated: Bool = false, label: String = "",
               action: GhostAction? = nil) -> [String: Any]? {
    guard ensureGhostDaemon(owner: action?.owner) else { return nil }
    return sendGhostAction(["op": "goto", "x": p.x, "y": p.y, "animate": animated, "label": label],
                           action: action)
}

func ghostPress(_ label: String = "", action: GhostAction? = nil) -> [String: Any]? {
    sendGhostAction(["op": "press", "label": label], action: action)
}

func ghostFeedback(_ ok: Bool, _ label: String = "", action: GhostAction? = nil) -> [String: Any]? {
    sendGhostAction(["op": "feedback", "ok": ok, "label": label], action: action)
}

// MARK: - 一站式动作：光标 → 投递 → 观察 → 反馈
//
// 三层协同的唯一入口。任何一层不可用都降级而不是失败：
//   光标不可用 → 照常投递（只是看不见）
//   观察不可用 → 照常投递（只是无法验证）
// MARK: - 动作执行（v2：可控光标模式 + 事件驱动验证 + 分阶段计时）

struct ActionOptions {
    var showCursor = true
    var ghostOwner: GhostSessionOwner?
    /// fast  = 输入优先，动画并行（默认，延迟最低）
    /// normal= 短动画后投递，兼顾观感
    /// demo  = 完整动画后再投递，适合录屏/演示
    var cursorMode = "fast"
    var verify = true
    var allowAX = true
    var preResolved: AXUIElement? = nil      // 经验命中，跳过定位
    var observeElement: AXUIElement? = nil   // 已知「会变的元素」，走事件驱动验证
    /// 观测超时。UI 更新通常在 100ms 内；给 400ms 足够，
    /// 再长就变成「用固定睡眠换安心」，反而不如直接退回指纹对比。
    var observeTimeoutMs = 400
    /// v0.4.3：显式期望。「做对了没有」由它裁决，而不是靠「UI 变没变」猜。
    var expectation: StateExpectation? = nil
    /// 目标应用的 bundleId（兼容层按应用退让，需要它）
    var appBundle = ""
    /// 是否做焦点取证。每次 AX IPC 实测 ~27ms，两次就是 54ms，
    /// 属于诊断而非必需 —— 默认关闭，并发/隔离类测试用 `--focus-check` 打开。
    var trackFocus = false
}

struct ActionOutcome {
    var mode = "targeted"
    var escalated = false
    var axErr = ""
    var changed: Bool? = nil
    var verification = "not_requested"
    var via = ""
    var timing = StageTiming()
    var cursorInfo: [String: Any] = ["used": false]
    /// 本次动作后的整树指纹；调用方存回会话，供下一次做基线
    var fingerprintAfter: String? = nil
    /// 观测元素超时（说明这条经验不可靠），调用方应把它从经验里剔掉
    var observeStale = false

    // ── v0.4.2 新增：把「投递」和「成功」彻底分开 ──────────────
    /// 事件的最终裁决。false 表示「我不认为这件事做成了」，调用方必须如实上报。
    var ok = true
    /// 窗口检查后已提交事件，或 AXPress 确认返回成功。
    var delivered = false
    /// 没做成的具体原因；空串表示没有失败
    var failureReason = ""
    /// 动手之前目标窗口处于什么状态
    var visibility = VisibilityReport()
    /// 用户的当前前台 App 有没有被顶掉。
    /// nil = 动作期间检测到真实硬件输入 → 变化归属不明，不做断言（不是失败）
    var frontAppPreserved: Bool? = true
    /// 物理鼠标有没有被挪动。nil 同上
    var physicalCursorPreserved: Bool? = true
    /// 动作窗口内是否有真实硬件输入（用于解释上面两个 nil）
    var userInputDuringAction = false
    var frontBefore = ""
    var frontAfter = ""

    // ── v0.4.3：期望状态验证 + 焦点取证 ──────────────────────
    /// 四分类结论：success / already_satisfied / failure / inconclusive
    var verifyReport: VerifyReport? = nil
    /// 与 verifyReport.result 同义的短名，便于 CLI 直接打
    var result = "inconclusive"
    var focusBefore: FocusState? = nil
    var focusAfter: FocusState? = nil
    /// 目标应用的 keyWindow 有没有被我们改掉
    /// 目标 keyWindow/第一响应者是否保持。nil = 未做焦点取证（不宣称）
    var targetFocusPreserved: Bool? = nil
}

func performAgentAction(global point: CGPoint,
                        pid: pid_t,
                        windowId: CGWindowID,
                        windowFrame: CGRect,
                        label: String,
                        options: ActionOptions) -> ActionOutcome {
    let tStart = nowNs()
    let ghostAction = options.showCursor ? GhostAction(owner: options.ghostOwner) : nil
    var out = ActionOutcome()
    let local = windowLocal(from: point, in: windowFrame)

    // ---- ⓪ 先记录「不该被我改变的东西」----
    // 这两条是硬约束：用户的物理鼠标、用户的当前前台 App。
    // 任何一个被动过，都要在结果里如实标出来，而不是让它悄悄发生。
    let frontAppBefore = NSWorkspace.shared.frontmostApplication
    let mouseBefore = CGEvent(source: nil)?.location
    out.frontBefore = frontAppBefore?.bundleIdentifier ?? ""

    // ---- ① 目标窗口现在是什么状态 ----
    // 只做一次窗口列表快照（O(n)），不做高频轮询。
    let tVis = nowNs()
    out.visibility = TargetWindowVisibilityManager.report(
        pid: pid, windowId: windowId, point: point,
        frontPid: frontAppBefore?.processIdentifier)
    out.timing.visibility = msSince(tVis)

    // ---- ①b 焦点取证：用户的键盘焦点有没有被动过 ----
    // 只看 frontmostApp 不够：应用还在前台，但 key window / 第一响应者被换掉，
    // 用户立刻就能感觉到（打字跑进别的窗口）。
    let tFocus = nowNs()
    if options.trackFocus { out.focusBefore = FocusProbe.read(pid: pid) }

    let shouldVerify = options.verify || options.expectation != nil
    let exp = options.expectation ?? StateExpectation()
    let hasExplicitExpect = exp.value != nil
    let preState = hasExplicitExpect
        ? ExpectedStateVerifier.locate(pid: pid, hint: exp.elementHint, windowID: windowId)
        : ElementReadout()
    out.timing.focus = msSince(tFocus)

    var tMark = nowNs()
    var element: AXUIElement?
    if options.allowAX {
        if let candidate = options.preResolved,
           isPressableElement(candidate, at: point),
           elementBelongsToAXWindow(candidate, pid: pid, windowID: windowId) {
            element = candidate
        } else if options.preResolved == nil {
            element = findPressableElement(pid: pid, at: point, windowId: windowId)
        }
    }
    out.timing.resolve = msSince(tMark)

    // ---- ② 光标动画（与输入解耦）----
    // 关键改动：旧实现先等 260ms 动画再发点击，把「给人看」的成本压进了关键路径。
    // 现在 fast 模式先投递、动画并行跑，视觉层永远不阻塞执行层。
    if let ghostAction,
       let st = ghostGoto(window: windowId, local: local, animated: true, label: label,
                         pid: pid, action: ghostAction), st["ok"] as? Bool == true {
        out.cursorInfo = ["used": true, "anchored": st["anchored"] ?? false,
                          "windowId": st["windowId"] ?? 0, "phase": st["phase"] ?? "",
                          "suppressed": st["suppressed"] ?? false,
                          "winW": st["winW"] ?? 0, "winH": st["winH"] ?? 0]
        tMark = nowNs()
        switch options.cursorMode {
        case "demo":   usleep(260_000)      // 完整动画
        case "normal": usleep(90_000)       // 只等个起势
        default:       break                // fast：不等
        }
        out.timing.cursor = msSince(tMark)
    }

    // 使用动作前的同一目标窗口快照，避免把前次动作后发生的变化算成本次效果。
    let fpBefore = shouldVerify && !hasExplicitExpect
        ? axFingerprint(pid: pid, windowID: windowId) : nil
    tMark = nowNs()
    let currentWindows = listCGWindows(onScreenOnly: false)
    if let liveWindow = currentWindows.first(where: { $0.id == windowId && $0.pid == pid }),
       liveWindow.bounds == windowFrame, liveWindow.bounds.contains(point) {
        if let element {
            out.mode = "ax"
            if elementBelongsToAXWindow(element, pid: pid, windowID: windowId),
               isPressableElement(element, at: point) {
                let result = AXUIElementPerformAction(element, kAXPressAction as CFString)
                out.delivered = result == .success
                if !out.delivered {
                    out.axErr = axErrorName(result)
                    out.failureReason = result == .cannotComplete ? "ax_press_unconfirmed" : "ax_press_failed"
                    // cannotComplete 等错误不能确定请求是否已执行，避免再点一次。
                    if result == .actionUnsupported {
                        out.escalated = true
                    }
                }
            } else {
                out.failureReason = "ax_target_changed"
            }
        } else if options.allowAX && options.preResolved != nil {
            out.failureReason = "ax_target_changed"
        }
        if (element == nil && out.failureReason.isEmpty) || out.escalated {
            out.mode = "targeted"
            out.delivered = targetedClick(at: point, pid: pid, windowId: windowId,
                                          windowFrame: liveWindow.bounds)
            out.failureReason = out.delivered ? "" : "targeted_dispatch_unavailable"
        }
    } else {
        out.failureReason = "target_window_changed"
    }
    out.timing.dispatch = msSince(tMark)
    if out.delivered, let ghostAction, out.cursorInfo["used"] as? Bool == true {
        _ = ghostPress(label, action: ghostAction)
    }

    tMark = nowNs()
    if shouldVerify {
        var actual = ElementReadout()
        if let expected = exp.value, out.delivered, preState.found {
            actual = ExpectedStateVerifier.waitFor(pid: pid, windowID: windowId, pre: preState,
                                                   expected: expected, mode: exp.match,
                                                   timeoutMs: exp.maxWaitMs)
            out.changed = ExpectedStateVerifier.stateChanged(preState, actual, mode: exp.match)
            out.via = "ax-state"
        } else if let before = fpBefore, out.delivered, before.nodes > 0 {
            if let observer = options.observeElement,
               elementBelongsToAXWindow(observer, pid: pid, windowID: windowId) {
                let observation = waitForElementChange(pid: pid, element: observer,
                                                       timeoutMs: options.observeTimeoutMs)
                out.observeStale = !observation.changed
            }
            var after = axFingerprint(pid: pid, windowID: windowId)
            if after.nodes > 0 && after.hash == before.hash {
                usleep(75_000)
                after = axFingerprint(pid: pid, windowID: windowId)
            }
            if after.nodes > 0 {
                out.fingerprintAfter = after.hash
                out.changed = after.hash != before.hash
                out.via = "fingerprint"
            }
        }
        out.verification = out.changed.map { $0 ? "changed" : "no_observable_change" } ?? "inconclusive"
        let report = ExpectedStateVerifier.evaluate(
            expectation: exp, pre: preState, actual: actual,
            changed: out.changed, delivered: out.delivered, failureReason: out.failureReason,
            targetDesc: "\(options.appBundle)#\(windowId)@\(point)",
            actionDesc: "\(out.mode)\(out.escalated ? "(escalated)" : "")")
        out.verifyReport = report
        out.result = report.result.rawValue
        out.ok = report.result.ok
    } else {
        out.ok = out.delivered
        out.result = out.delivered ? "inconclusive" : "failure"
    }
    out.timing.verify = msSince(tMark)
    if !out.ok && out.failureReason.isEmpty {
        out.failureReason = out.changed == false ? failureReasonFor(out) : "verification_inconclusive"
    }

    // ---- ⑥ 焦点自检：目标的 keyWindow 有没有被我们改掉 ----
    if options.trackFocus {
        out.focusAfter = FocusProbe.read(pid: pid)
        if let before = out.focusBefore, let after = out.focusAfter,
           before.readable, after.readable, before.keyWindowId != nil, after.keyWindowId != nil {
            out.targetFocusPreserved = before.sameFocus(as: after)
                && (!before.focusedIdentifier.isEmpty || before.focusedTitle == after.focusedTitle)
        }
    }

    // ---- ⑦ 兼容层记账：坐标投递到底靠不靠得住 ----
    if out.mode == "targeted", !options.appBundle.isEmpty {
        let good = (out.result == "success")
        EventFieldCompat.record(app: options.appBundle, targetedVerified: good)
    }

    // ---- ⑥ 硬约束自检：有没有动到不该动的东西 ----
    let frontAppAfter = NSWorkspace.shared.frontmostApplication
    out.frontAfter = frontAppAfter?.bundleIdentifier ?? ""
    let frontUnchanged = frontAppBefore.flatMap { before in
        frontAppAfter.map { before.processIdentifier == $0.processIdentifier }
    }
    let mouseAfter = CGEvent(source: nil)?.location
    let pointerUnchanged = mouseBefore.flatMap { before in
        mouseAfter.map { hypot($0.x - before.x, $0.y - before.y) < 1.5 }
    }
    let elapsedSec = msSince(tStart) / 1000

    // 动作窗口内有没有**真实硬件**输入？
    // 有的话，「鼠标动了」「前台变了」都可能只是用户自己在动/在切 ——
    // 这时候断言「是我动的」是错的，断言「不是我动的」也无从证明。
    // 我们的合成事件走 postToPid，不进 HID 流，所以这个探针只统计真实输入。
    let sinceMove = CGEventSource.secondsSinceLastEventType(.hidSystemState, eventType: .mouseMoved)
    let sinceClick = CGEventSource.secondsSinceLastEventType(.hidSystemState, eventType: .leftMouseDown)
    let sinceKey = CGEventSource.secondsSinceLastEventType(.hidSystemState, eventType: .keyDown)
    let userBusy = min(sinceMove, sinceClick, sinceKey) < elapsedSec + 0.05
    out.userInputDuringAction = userBusy

    if userBusy {
        // 归属不明：不宣称「保持」，也不宣称「破坏」
        out.frontAppPreserved = frontUnchanged == true ? true : nil
        out.physicalCursorPreserved = pointerUnchanged == true ? true : nil
    } else {
        out.frontAppPreserved = frontUnchanged
        out.physicalCursorPreserved = pointerUnchanged
    }

    if let ghostAction, out.cursorInfo["used"] as? Bool == true {
        _ = ghostFeedback(out.ok, out.ok ? label : out.failureReason,
                          action: ghostAction)
    }
    out.timing.total = msSince(tStart)
    return out
}

/// 没做成的时候把「为什么」说清楚，而不是返回一个含糊的 ok
func failureReasonFor(_ out: ActionOutcome) -> String {
    let v = out.visibility
    if v.state == .minimized { return "target_minimized" }
    if v.state == .offScreen { return "target_off_screen" }
    if v.state == .unknown { return "target_window_gone" }
    if out.mode == "ax" { return "ax_press_no_observable_change" }
    if !v.targetIsAppFrontWindow { return "targeted_window_not_key_no_effect" }
    if !v.targetIsFrontApp { return "targeted_background_no_effect" }
    return "targeted_no_observable_change"
}

// MARK: - 统一结果报告
//
// 一次动作的输出必须是「可审计的事实」，而不是一句 ok。
// 字段语义：
//   delivered              事件已提交给目标 PID，或 AXPress 返回成功
//   verified               UI 有没有真的变（null = 没要求验证）
//   ok                     我的最终裁决 = verified，未验证时退化为 delivered
//   method                 ax / targeted
//   failureReason          没做成的原因（ok=false 时非空）
//   frontAppPreserved      用户前台有没有被顶掉
//   physicalCursorPreserved 物理鼠标有没有被挪动
func actionReport(_ o: ActionOutcome, windowId: CGWindowID, pid: pid_t,
                  point: CGPoint, frame: CGRect) -> [String: Any] {
    let loc = windowLocal(from: point, in: frame)
    var r: [String: Any] = [
        "ok": o.ok,
        "delivered": o.delivered,
        "verified": o.changed.map { $0 as Any } ?? NSNull(),
        "method": o.mode,
        "mode": o.mode,                       // 兼容旧字段名
        "failureReason": o.failureReason,
        "targetWindowId": Int(windowId),
        "targetPid": Int(pid),
        "windowId": Int(windowId),            // 兼容旧字段名
        "pid": Int(pid),                      // 兼容旧字段名
        "escalatedFromAX": o.escalated,
        "axError": o.axErr,
        "global": ["x": point.x, "y": point.y],
        "windowLocal": ["x": loc.x, "y": loc.y],
        "cursor": o.cursorInfo,
        "verification": o.verification,
        "verifyVia": o.via,
        "visibility": o.visibility.dict,
        "frontBefore": o.frontBefore,
        "frontAfter": o.frontAfter,
        "physicalCursorPreserved": o.physicalCursorPreserved.map { $0 as Any } ?? NSNull(),
        "frontAppPreserved": o.frontAppPreserved.map { $0 as Any } ?? NSNull(),
        "userInputDuringAction": o.userInputDuringAction,
        "pointerMoved": o.physicalCursorPreserved.map { !$0 as Any } ?? NSNull(),
        "result": o.result,                   // success / already_satisfied / failure / inconclusive
        "targetFocusPreserved": o.targetFocusPreserved.map { $0 as Any } ?? NSNull(),
        "timing": o.timing.dict()
    ]
    if let c = o.changed { r["uiChanged"] = c }
    if let f = o.focusBefore { r["focusBefore"] = f.dict }
    if let f = o.focusAfter { r["focusAfter"] = f.dict }
    if let rep = o.verifyReport { r["verificationReport"] = rep.dict }
    return r
}

// MARK: - 兼容别名（旧命令名）
func ghostMove(_ p: CGPoint) { _ = ghostGoto(global: p, animated: false, action: GhostAction()) }
func ghostClick(_ p: CGPoint, _ label: String) {
    let action = GhostAction()
    if ghostGoto(global: p, animated: false, label: label, action: action)?["ok"] as? Bool == true {
        _ = ghostPress(label, action: action)
    }
}

// MARK: - 按坐标在目标应用内找可 AX 按下的元素
//
// 系统级 hit-test 返回「该点最上层」的元素，遮挡时会返回遮挡者的元素。
// 后台点击必须**在目标应用自己的树里**找。
private func pressableArea(_ element: AXUIElement, at point: CGPoint) -> CGFloat? {
    guard let position = axPoint(element, kAXPositionAttribute),
          let size = axSize(element, kAXSizeAttribute),
          size.width > 0, size.height > 0, CGRect(origin: position, size: size).contains(point),
          (axAttr(element, kAXEnabledAttribute) as? Bool) != false,
          axActions(element).contains(kAXPressAction as String) else { return nil }
    return size.width * size.height
}

private func isPressableElement(_ element: AXUIElement, at point: CGPoint) -> Bool {
    pressableArea(element, at: point) != nil
}

func findPressableElement(pid: pid_t, at point: CGPoint, windowId: CGWindowID) -> AXUIElement? {
    guard let root = axWindowElement(pid: pid, windowID: windowId) else { return nil }
    var best: (element: AXUIElement, area: CGFloat)?
    var visited = 0
    func visit(_ element: AXUIElement, depth: Int) {
        guard visited < 4000, depth <= 16, axPid(element) == pid else { return }
        visited += 1
        if depth > 0, axStr(element, kAXRoleAttribute) == (kAXWindowRole as String) { return }
        if let area = pressableArea(element, at: point),
           area < (best?.area ?? .infinity),
           elementBelongsToAXWindow(element, pid: pid, windowID: windowId) {
            best = (element, area)
        }
        for child in axChildren(element) { visit(child, depth: depth + 1) }
    }
    visit(root, depth: 0)
    return best?.element
}

// MARK: - 可见性查询命令（`wbcu vis`）
//
// 单独暴露出来，是为了让回归测试能直接问「这个点现在归谁」，
// 而不必通过一次真实点击去反推。它只读，不做任何改变。
func cmdVis(_ args: Args) {
    gJSONMode = args.flag("json")
    var (pid, wid) = inputTarget(args)
    let x = args.dbl("x"), y = args.dbl("y")
    guard let w = wid else { fail("需要 --window <id>", code: 5) }
    let all = listCGWindows(onScreenOnly: false)
    guard let rec = all.first(where: { $0.id == w }) else { fail("找不到窗口 \(w)", code: 5) }
    if pid == nil { pid = rec.pid }
    guard let pd = pid else { fail("无法确定目标 pid", code: 5) }
    let pt: CGPoint? = (x != nil && y != nil) ? CGPoint(x: x!, y: y!) : nil
    let r = TargetWindowVisibilityManager.report(pid: pd, windowId: w, point: pt)
    var res = r.dict
    res["ok"] = true
    res["windowId"] = Int(w)
    res["pid"] = Int(pd)
    res["human"] = TargetWindowVisibilityManager.humanNote(r)
    res["windowFrame"] = ["x": rec.bounds.minX, "y": rec.bounds.minY,
                          "w": rec.bounds.width, "h": rec.bounds.height]
    if gJSONMode { emit(res) } else {
        emitText("窗口 \(w) (\(rec.owner)) → \(r.state.rawValue)：\(res["human"] ?? "")"
                 + (pt != nil ? "  点(\(Int(x!)),\(Int(y!))) 可见=\(r.pointVisible)" : ""))
    }
    exit(0)
}

// MARK: - ghost 子命令
func cmdGhost(_ args: Args) {
    gJSONMode = args.flag("json")
    let sub = args.positional.first ?? "status"
    let socket = GhostEndpoint.current.socketPath
    switch sub {
    case "daemon":
        exit(runGhostDaemon())
    case "start":
        guard ensureGhostDaemon() else { emitError("ghost_unavailable", "无法启动非激活光标辅助程序") }
        if gJSONMode { emit(["ok": true, "alive": true, "socket": socket]) }
        else { emitText("✅ Agent Cursor 已就绪 (\(socket))") }
    case "move", "goto":
        let response: [String: Any]?
        if let wid = args.int("window"), let window = CGWindowID(exactly: wid), window > 0,
           let x = args.dbl("localX"), let y = args.dbl("localY") {
            response = ghostGoto(window: window, local: CGPoint(x: x, y: y),
                                 animated: args.flag("animate"), label: args.str("label") ?? "",
                                 pid: pidForWindow(window) ?? 0)
        } else {
            response = ghostGoto(global: CGPoint(x: args.dbl("x") ?? 0, y: args.dbl("y") ?? 0),
                                 animated: args.flag("animate"), label: args.str("label") ?? "")
        }
        guard let response, response["ok"] as? Bool == true else {
            emitError("ghost_unavailable", "光标移动未完成")
        }
        if gJSONMode { emit(response) } else { emitText("✅ cursor moved") }
    case "click", "feedback":
        let ok = args.str("ok") != "0" && !args.flag("fail")
        let response = sub == "click" ? ghostPress(args.str("label") ?? "click")
            : ghostFeedback(ok, args.str("label") ?? "")
        guard response?["ok"] as? Bool == true else {
            emitError("ghost_unavailable", "没有可接收该动作的手动光标")
        }
        if gJSONMode { emit(["ok": true]) }
        else { emitText(sub == "click" ? "✅ cursor press" : "✅ feedback \(ok ? "ok" : "fail")") }
    case "hide":
        let hidden = ghostCall(["op": "hide"])?["shown"] as? Bool == false
            || withGhostLaunchLock { ghostDaemonStopped($0, wait: false) } == true
        if gJSONMode { emit(["ok": hidden, "cursorHidden": hidden]) }
        else { emitText(hidden ? "✅ cursor hidden" : "❌ 无法确认光标已隐藏") }
        exit(hidden ? 0 : 1)
    case "stop":
        let result = stopGhostDaemon()
        let stopped = result["stopped"] as? Bool == true
        if gJSONMode { emit(result) }
        else { emitText(stopped ? "✅ Agent Cursor daemon 已停止" : "❌ 无法确认光标辅助程序已退出") }
        exit(stopped ? 0 : 1)
    default:
        if var state = ghostCall(["op": "state"], timeoutMs: 400) {
            state["alive"] = true
            state["socket"] = socket
            if gJSONMode { emit(state) } else { emitText("cursor: \(state)") }
        } else {
            if gJSONMode { emit(["ok": true, "alive": false, "socket": socket]) }
            else { emitText("Agent Cursor daemon: 无应答") }
        }
    }
    exit(0)
}

// MARK: - 一站式动作命令
func cmdAct(_ args: Args) {
    gJSONMode = args.flag("json")
    gPretty = args.flag("pretty")
    let p = mousePointFromArgs(args)
    let (pid, wid) = inputTarget(args)
    let label = args.str("label") ?? "click"
    let showCursor = !args.flag("no-ghost")
    let verify = !args.flag("no-verify")
    let allowAX = (args.str("mode") ?? "auto") != "targeted"

    guard let window = inputWindow(pid: pid, windowId: wid, containing: p) else {
        fail("找不到目标窗口：用 --window <id> 或 --app <bundleId>", code: 5)
    }
    let (pd, w, f) = (window.pid, window.id, window.bounds)
    enforceGuard(pid: pd, action: "act")

    var opts = ActionOptions()
    opts.showCursor = showCursor
    opts.verify = verify
    opts.allowAX = allowAX
    opts.cursorMode = (args.str("ghost-mode") ?? "fast").lowercased()
    opts.appBundle = NSRunningApplication(processIdentifier: pd)?.bundleIdentifier ?? ""
    opts.trackFocus = args.flag("focus-check")
    // 显式期望：`--expect 7 --expect-el role:AXStaticText`
    // 给了它，「成功」就是「真的变成 7」，而不是「有东西变了」
    if let ev = args.str("expect") {
        var e = StateExpectation.parse(match: args.str("match"), value: ev,
                                       hint: args.str("expect-el"))
        e.idempotent = args.flag("idempotent") ? true : nil
        e.maxWaitMs = args.int("expect-timeout") ?? 600
        opts.expectation = e
    }
    let outcome = performAgentAction(global: p, pid: pd, windowId: w, windowFrame: f,
                                     label: label, options: opts)
    let res = actionReport(outcome, windowId: w, pid: pd, point: p, frame: f)
    if gJSONMode { emit(res) }
    else {
        let cur = (outcome.cursorInfo["used"] as? Bool) ?? false
        let mark = outcome.ok ? "✅" : "❌"
        emitText("\(mark) \(outcome.mode) @(\(Int(p.x)),\(Int(p.y)))  cursor=\(cur ? "shown" : "off")  "
                 + "result=\(outcome.result)  verify=\(outcome.verification)  \(Int(outcome.timing.total))ms"
                 + (outcome.failureReason.isEmpty ? "" : "  原因=\(outcome.failureReason)"))
        if let rep = outcome.verifyReport, !rep.notes.isEmpty {
            emitText("   期望=\(rep.expectedDesc)  \(rep.notes.joined(separator: "；"))")
        }
        if !outcome.visibility.note.isEmpty {
            emitText("   窗口状态：\(TargetWindowVisibilityManager.humanNote(outcome.visibility))")
        }
    }
    // 没做成就不返回 0：让调用方（脚本 / Skill / 上层 Agent）无法把失败当成功
    exit(outcome.ok ? 0 : 3)
}
