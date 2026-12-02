import Foundation
import AppKit
import ApplicationServices

// ============================================================
// ExpectedStateVerifier —— 「UI 变了」不等于「做对了」
//
// v0.4.2 的判据是「AX 指纹有没有变」。这条判据能抓住「没反应」，
// 但抓不住「反应了但反应错了」，也冤枉「本来就该没反应」的幂等操作。
//
// 这里把一次操作拆成五段可审计的事实：
//
//   precondition  →  操作前目标状态是什么
//   target        →  操作指向哪个元素/窗口
//   action        →  用了什么动作（ax / targeted / key）
//   expected_state→  期望变成什么
//   actual_state  →  实际变成了什么
//
// 再按这些事实给出四种结论之一：
//
//   success            确认产生了预期结果
//   already_satisfied  操作前就已经满足期望（幂等，或本来就无需操作）
//   failure            实际结果与期望不一致
//   inconclusive       证据不足（读不到状态 / 没给期望 / 事件路径不可验证）
//
// 置信度是人为定义的口径，不是统计学概率，写在这里便于第三方复核：
//   success(显式期望) .95   already_satisfied .60   failure(显式期望) .95
//   success(仅靠指纹变化) .75   inconclusive .30
//
// 为什么 already_satisfied 只有 .60：我们只能证明「最终状态符合期望」，
// 无法证明「这次点击真的被应用消费了」。要证明消费，需要事件侧证据
// （应用侧事件计数、或 UI 在点击瞬间的中间态），本层拿不到。
// ============================================================

enum VerifyResult: String {
    case success = "success"
    case alreadySatisfied = "already_satisfied"
    case failure = "failure"
    case inconclusive = "inconclusive"

    var ok: Bool { self == .success || self == .alreadySatisfied }
}

struct StateExpectation {
    /// 期望的最终值；nil 表示「没给期望」，只能做弱验证
    var value: String? = nil
    /// equals | contains | not_equals | changed | not_changed
    var match = "equals"
    /// 状态元素定位：`id:Display` / `role:AXStaticText` / `text:结果` / `path:0,1,7`
    var elementHint: String? = nil
    /// 显式声明幂等（幂等操作不把「无变化」当失败）
    var idempotent: Bool? = nil
    /// 等待期望值出现的最长时间（应用常常异步更新）
    var maxWaitMs = 600

    static func parse(match: String?, value: String?, hint: String?) -> StateExpectation {
        var e = StateExpectation()
        e.value = value
        if let m = match, !m.isEmpty { e.match = m.lowercased() }
        e.elementHint = hint
        return e
    }
}

struct ElementReadout {
    var found = false
    var path: [Int] = []
    var role = ""
    var identifier = ""
    var title = ""
    var value = ""
    var elapsedMs = 0
    var element: AXUIElement? = nil
    var hasValue = false

    /// 用于比较的「状态值」：优先 value，其次 title，再其次 desc
    var stateValue: String { hasValue || !value.isEmpty ? value : title }

    var dict: [String: Any] {
        ["found": found, "role": role, "identifier": identifier,
         "value": value, "title": title, "path": path.map { Int($0) }]
    }
}

struct VerifyReport {
    var result: VerifyResult = .inconclusive
    var verificationMethod = "none"
    var confidence = 0.0
    var precondition: ElementReadout? = nil
    var actualState: ElementReadout? = nil
    /// 点击是否被证明消费：proven / unproven / no
    var clickConsumed = "unproven"
    var notes: [String] = []
    var targetDesc = ""
    var actionDesc = ""
    var expectedDesc = ""

    var dict: [String: Any] {
        var d: [String: Any] = [
            "result": result.rawValue,
            "ok": result.ok,
            "verificationMethod": verificationMethod,
            "confidence": (confidence * 100).rounded() / 100,
            "clickConsumed": clickConsumed,
            "target": targetDesc,
            "action": actionDesc,
            "expectedState": expectedDesc,
            "note": notes.joined(separator: "; ")
        ]
        if let p = precondition { d["precondition"] = p.dict }
        if let a = actualState { d["actualState"] = a.dict }
        return d
    }
}

enum ExpectedStateVerifier {

    // MARK: - 定位状态元素

    /// 用 hint 在目标进程的 AX 树里找「状态元素」
    /// hint 形式：id:xxx / role:xxx / text:xxx / path:0,1,7（也给 index 用 idx:7）
    static func locate(pid: pid_t, hint: String?, windowID: CGWindowID? = nil) -> ElementReadout {
        guard let hint, !hint.isEmpty else { return ElementReadout() }
        let snapshot = walkAX(pid: pid, maxDepth: 16, maxNodes: 2000,
                              includeActions: false, skipMenuBar: true, windowID: windowID)
        let parts = hint.split(separator: ":", maxSplits: 1).map(String.init)
        let kind = parts.count == 2 ? parts[0] : ""
        let arg = parts.count == 2 ? parts[1] : hint

        let candidates: [AXItem]
        switch kind {
        case "id":
            candidates = snapshot.items.filter { $0.identifier == arg }
        case "role":
            if let range = arg.range(of: #"\[[0-9]+\]$"#, options: .regularExpression),
               let nth = Int(arg[range].dropFirst().dropLast()) {
                let role = String(arg[..<range.lowerBound])
                let matches = snapshot.items.filter { $0.role == role }
                candidates = matches.indices.contains(nth) ? [matches[nth]] : []
            } else {
                candidates = snapshot.items.filter { $0.role == arg }
            }
        case "text":
            candidates = snapshot.items.filter { $0.title == arg || $0.value == arg }
        case "path":
            let components = arg.split(separator: ",", omittingEmptySubsequences: false)
            let path = components.compactMap { Int($0.trimmingCharacters(in: .whitespaces)) }
            guard path.count == components.count else { return ElementReadout() }
            candidates = snapshot.items.filter { $0.path == path }
        case "idx":
            guard let index = Int(arg) else { return ElementReadout() }
            candidates = snapshot.items.filter { $0.index == index }
        default:
            candidates = snapshot.items.filter { $0.identifier == hint || $0.role == hint }
        }

        let elementByPosition = kind == "path" || kind == "idx"
        guard (!snapshot.truncated || elementByPosition), candidates.count == 1,
              let item = candidates.first else {
            return ElementReadout(elapsedMs: snapshot.elapsedMs)
        }
        var readout = readPath(pid: pid, path: item.path, windowID: windowID)
        guard readout.role == item.role, readout.identifier == item.identifier else {
            return ElementReadout(elapsedMs: snapshot.elapsedMs)
        }
        readout.elapsedMs = snapshot.elapsedMs
        return readout
    }

    static func readPath(pid: pid_t, path: [Int], windowID: CGWindowID? = nil) -> ElementReadout {
        guard let element = elementAt(pid: pid, path: path, windowID: windowID),
              let role = axStr(element, kAXRoleAttribute) else { return ElementReadout() }
        let raw = axAttr(element, kAXValueAttribute)
        let value = (raw as? String) ?? (raw as? NSNumber)?.stringValue
        let title = axStr(element, kAXTitleAttribute)
        guard value != nil || title != nil else { return ElementReadout() }
        return ElementReadout(found: true, path: path, role: role,
                              identifier: axStr(element, "AXIdentifier") ?? "",
                              title: title ?? "", value: value ?? "",
                              element: element, hasValue: value != nil)
    }

    static func sameStateElement(_ before: ElementReadout, _ after: ElementReadout) -> Bool {
        guard before.found, after.found, before.path == after.path,
              before.role == after.role, before.identifier == after.identifier,
              before.hasValue == after.hasValue else { return false }
        if let original = before.element, let current = after.element {
            return CFEqual(original, current)
        }
        return before.element == nil && after.element == nil
    }

    static func stateChanged(_ before: ElementReadout, _ after: ElementReadout,
                             mode: String) -> Bool? {
        guard sameStateElement(before, after) else { return nil }
        if mode == "strict" {
            return before.stateValue.trimmingCharacters(in: .whitespacesAndNewlines)
                != after.stateValue.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        return normalize(before.stateValue) != normalize(after.stateValue)
    }

    // MARK: - 判定

    /// 值规范化：真实应用的显示值不是干净的字符串。
    /// 实测（macOS 26.6 计算器）：显示 "7,778" 实际带着 U+200E（LRM，方向标记）和千分位逗号。
    /// 直接逐字符比较会把「正确」判成「failure」—— 而且只在这种格式出现时才复现，很难查。
    ///
    /// 去除格式控制字符和首尾空白。只有整个显示值符合千分位数字格式时才移除逗号。
    static func normalize(_ s: String) -> String {
        var out = String.UnicodeScalarView()
        for u in s.unicodeScalars {
            switch u.properties.generalCategory {
            case .format, .control: continue        // LRM / ZWSP / BOM 等不可见字符
            default: break
            }
            out.append(u)
        }
        let value = String(out).trimmingCharacters(in: .whitespacesAndNewlines)
        if value.range(of: #"^[+−-]?[0-9]{1,3}(,[0-9]{3})+(\.[0-9]+)?$"#,
                       options: .regularExpression) != nil {
            return value.replacingOccurrences(of: ",", with: "")
        }
        return value
    }

    static func matches(_ actual: String, _ expected: String, mode: String) -> Bool {
        if mode == "strict" {
            return actual.trimmingCharacters(in: .whitespacesAndNewlines)
                == expected.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        let a = normalize(actual)
        let e = normalize(expected)
        switch mode {
        case "contains": return a.contains(e)
        case "not_equals": return a != e
        case "equals": return a == e
        default: return false
        }
    }

    /// 核心：给定期望、前置状态、动作结果，给出四分类结论
    static func evaluate(expectation: StateExpectation,
                         pre: ElementReadout,
                         actual: ElementReadout,
                         changed: Bool?,
                         delivered: Bool,
                         failureReason: String,
                         targetDesc: String,
                         actionDesc: String) -> VerifyReport {
        var r = VerifyReport()
        r.precondition = pre
        r.actualState = actual
        r.targetDesc = targetDesc
        r.actionDesc = actionDesc

        guard delivered else {
            r.result = .failure
            r.verificationMethod = "dispatch_unconfirmed"
            r.clickConsumed = failureReason == "ax_press_unconfirmed" ? "unproven" : "no"
            if !failureReason.isEmpty { r.notes.append(failureReason) }
            return r
        }
        if let want = expectation.value {
            r.expectedDesc = "\(expectation.match) \"\(want)\""
            guard let stateDidChange = stateChanged(pre, actual, mode: expectation.match) else {
                r.verificationMethod = "ax_state_unreadable"
                r.confidence = 0.30
                r.notes.append("未能在同一目标控件取得可比较的前后读数")
                return r
            }

            let okNow: Bool
            let okBefore: Bool
            switch expectation.match {
            case "changed":
                okNow = stateDidChange
                okBefore = false
            case "not_changed":
                okNow = !stateDidChange
                okBefore = false
            default:
                okNow = matches(actual.stateValue, want, mode: expectation.match)
                okBefore = matches(pre.stateValue, want, mode: expectation.match)
            }
            if okNow && okBefore {
                r.result = .alreadySatisfied
                r.verificationMethod = "ax_state_pre_equals_expected"
                r.confidence = 0.60
                r.notes.append("操作前已满足期望（\(pre.stateValue)），不能据此证明点击被消费")
            } else if okNow {
                r.result = .success
                r.verificationMethod = "ax_state_matches_expected"
                r.confidence = 0.95
                r.clickConsumed = stateDidChange ? "proven" : "unproven"
                r.notes.append("状态 \(pre.stateValue) → \(actual.stateValue)")
            } else {
                r.result = .failure
                r.verificationMethod = "ax_state_mismatch"
                r.confidence = 0.95
                r.notes.append("期望 \"\(want)\", 实际 \"\(actual.stateValue)\"")
            }
            return r
        }

        // ② 没给显式期望：只能弱验证（指纹/整体变化）
        r.expectedDesc = "changed"
        if changed == true {
            r.result = expectation.match == "not_changed" ? .failure : .success
            r.verificationMethod = "ui_changed"
            r.confidence = 0.75
            r.clickConsumed = "unproven"
        } else if changed == false {
            // 关键修正：无变化 ≠ 失败。可能是幂等，也可能事件没被消费。
            if let idem = expectation.idempotent, idem {
                r.result = .alreadySatisfied
                r.verificationMethod = "declared_idempotent"
                r.confidence = 0.55
                r.clickConsumed = delivered ? "unproven" : "no"
                r.notes.append("显式声明幂等，且无可见变化")
            } else if expectation.match == "not_changed" {
                r.result = .success
                r.verificationMethod = "expected_no_change"
                r.confidence = 0.70
                r.clickConsumed = "unproven"
            } else {
                r.result = .inconclusive
                r.verificationMethod = "no_observable_change"
                r.confidence = 0.30
                r.clickConsumed = delivered ? "unproven" : "no"
                r.notes.append("UI 无可观测变化；无法区分「幂等」与「事件未被消费」")
                if !failureReason.isEmpty { r.notes.append("投递层原因=\(failureReason)") }
            }
        } else {
            r.result = .inconclusive
            r.verificationMethod = "not_verified"
            r.confidence = 0.20
            r.notes.append("未启用验证或验证路径不可用")
        }
        return r
    }

    /// 等待同一目标控件的值更新。窗口、路径或控件身份变化后，读数不能用于验证。
    static func waitFor(pid: pid_t, windowID: CGWindowID, pre: ElementReadout,
                        expected: String, mode: String, timeoutMs: Int) -> ElementReadout {
        let started = nowNs()
        let wasSatisfied = matches(pre.stateValue, expected, mode: mode)
        var last = readPath(pid: pid, path: pre.path, windowID: windowID)
        while let changed = stateChanged(pre, last, mode: mode) {
            let matched: Bool
            switch mode {
            case "changed": matched = changed
            case "not_changed": matched = changed // 观察完整时段，遇到任何可见变化便停止。
            default: matched = !wasSatisfied && matches(last.stateValue, expected, mode: mode)
            }
            if matched || msSince(started) >= Double(timeoutMs) { break }
            usleep(25_000)
            last = readPath(pid: pid, path: pre.path, windowID: windowID)
        }
        return last
    }
}
