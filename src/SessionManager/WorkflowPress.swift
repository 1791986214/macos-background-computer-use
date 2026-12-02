import AppKit
import ApplicationServices
import Foundation

func sessionAppVersion(_ session: SessionState) -> (version: String, build: String)? {
    guard let app = NSRunningApplication(processIdentifier: session.pid), app.bundleIdentifier == session.bundleId,
          let url = app.bundleURL, let info = Bundle(url: url)?.infoDictionary,
          let version = info["CFBundleShortVersionString"] as? String,
          let build = info["CFBundleVersion"] as? String else { return nil }
    return (version, build)
}

// A memorised action may press exactly once after checking a pinned window and a live precondition.
func workflowPress(_ args: Args, session s: inout SessionState) -> Never {
    let start = nowNs()
    guard args.str("id") == s.id, args.str("workflow-app") == s.bundleId,
          args.int("workflow-pid") == Int(s.pid), args.int("workflow-window") == Int(s.windowId),
          args.dbl("workflow-created-at") == s.createdAt, let version = sessionAppVersion(s),
          args.str("workflow-version") == version.version, args.str("workflow-build") == version.build,
          let identifier = args.str("identifier"), !identifier.isEmpty,
          let selector = args.str("expect-el"), let before = args.str("workflow-before"),
          let after = args.str("expect"), !after.isEmpty, args.str("match") == "strict",
          !ExpectedStateVerifier.matches(before, after, mode: "strict") else {
        emitError("workflow_binding_mismatch", "工作流绑定、版本或预期状态不匹配")
    }
    enforceGuard(pid: s.pid, action: "workflow press")
    let hint = selector.split(separator: ":", maxSplits: 1)
    guard hint.count == 2, hint[0] == "id" || hint[0] == "role" else {
        emitError(CUError.badRequest, "需要唯一的 id: 或 role: 状态选择器")
    }
    let snap = walkAX(pid: s.pid, maxDepth: 40, maxNodes: 3000, includeActions: false,
                      skipMenuBar: true, windowID: s.windowId)
    let targets = snap.items.filter { $0.identifier == identifier }
    let states = snap.items.filter { hint[0] == "id" ? $0.identifier == hint[1] : $0.role == hint[1] }
    guard !snap.truncated, targets.count == 1, states.count == 1,
          let target = elementAt(pid: s.pid, path: targets[0].path, windowID: s.windowId),
          let status = elementAt(pid: s.pid, path: states[0].path, windowID: s.windowId),
          axStr(target, kAXIdentifierAttribute) == identifier,
          axActions(target).contains(kAXPressAction),
          (axAttr(target, kAXEnabledAttribute) as? Bool) != false else {
        emitError("workflow_selector_mismatch", "当前窗口中无法唯一定位动作控件及状态控件")
    }
    let pid = s.pid, wid = s.windowId, owner = GhostSessionOwner(s)
    let path = states[0].path
    func readStatus() -> ElementReadout {
        let readout = ExpectedStateVerifier.readPath(pid: pid, path: path, windowID: wid)
        guard readout.found, let live = readout.element, CFEqual(live, status),
              (hint[0] == "id" ? readout.identifier : readout.role) == hint[1] else { return ElementReadout() }
        return readout
    }
    let pre = readStatus()
    guard pre.found, ExpectedStateVerifier.matches(pre.stateValue, before, mode: "strict"),
          owner.isActive, elementBelongsToAXWindow(target, pid: pid, windowID: wid) else {
        emitError("workflow_state_mismatch", "当前状态与工作流的前置条件不同")
    }
    let dispatched = AXUIElementPerformAction(target, kAXPressAction as CFString)
    guard dispatched == .success else {
        emitError("workflow_press_unconfirmed", "AXPress 未确认，本步不会重试")
    }
    let wait = nowNs(), limit = min(5000, max(0, args.int("expect-timeout") ?? 600))
    var actual = readStatus()
    while actual.found && !ExpectedStateVerifier.matches(actual.stateValue, after, mode: "strict")
              && msSince(wait) < Double(limit) {
        usleep(20_000)
        actual = readStatus()
    }
    let report = ExpectedStateVerifier.evaluate(
        expectation: StateExpectation.parse(match: "strict", value: after, hint: selector),
        pre: pre, actual: actual, changed: actual.found && pre.stateValue != actual.stateValue,
        delivered: true, failureReason: "", targetDesc: "bound control", actionDesc: "AXPress")
    s.lastVerification = report.result.rawValue
    let saved = saveSession(s, action: true)
    let ok = saved && report.result == .success && report.clickConsumed == "proven" && sessionTargetAlive(s)
    emit(["ok": ok, "delivered": true, "session": s.id, "targetPid": Int(pid), "targetWindowId": Int(wid),
          "method": "ax", "result": report.result.rawValue, "verificationReport": report.dict,
          "timing": ["totalMs": msSince(start)]])
    exit(ok ? 0 : 3)
}
