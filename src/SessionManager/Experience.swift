import Foundation
import AppKit
import ApplicationServices
import Darwin

let EXPERIENCE_SCHEMA_VERSION = 2

// Only fixed AX role names and numeric structure enter the database.
private let expPressRoles: Set<String> = [
    "AXButton", "AXCheckBox", "AXDisclosureTriangle", "AXMenuButton", "AXPopUpButton", "AXRadioButton"
]
private let expContainerRoles: Set<String> = [
    "AXCell", "AXDialog", "AXDocument", "AXGenericElement", "AXGroup", "AXList", "AXOutline",
    "AXRadioGroup", "AXRow", "AXScrollArea", "AXSheet", "AXSplitGroup", "AXTabGroup", "AXTable",
    "AXToolbar", "AXWebArea", "AXWindow"
]

struct ExpNode: Codable, Equatable {
    let role: String
    let childCount: Int
}

struct ExpEntry: Codable {
    let path: [Int]
    let structure: [ExpNode]
    var successCount = 0
    var failureCount = 0
    var recentLatencyMs: [Int] = []
    var lastVerifiedAt: Double = 0

    var status: String {
        if successCount >= 6 && failureCount == 0 { return "stable" }
        return successCount >= 3 ? "verified" : "candidate"
    }

    var confidence: Double {
        let total = successCount + failureCount
        guard total > 0 else { return 0 }
        return Double(successCount) / Double(total) * (0.7 + min(1, Double(successCount) / 6) * 0.3)
    }

    var medianLatencyMs: Int {
        let sorted = recentLatencyMs.sorted()
        return sorted.isEmpty ? 0 : sorted[sorted.count / 2]
    }
}

struct ExpApp: Codable {
    let appVersion: String
    var entries: [String: ExpEntry] = [:]
}

struct ExpDB: Codable {
    let schemaVersion: Int
    var apps: [String: ExpApp] = [:]
}

private func expDirectory() -> URL {
    if let path = ProcessInfo.processInfo.environment["WBCU_EXPERIENCE_DIR"], path.hasPrefix("/") {
        return URL(fileURLWithPath: path, isDirectory: true)
    }
    return stateDir().appendingPathComponent("experience", isDirectory: true)
}
private func expPath() -> URL { expDirectory().appendingPathComponent("v2.json") }

private func expLoad() -> ExpDB {
    guard let data = try? Data(contentsOf: expPath()),
          let db = try? JSONDecoder().decode(ExpDB.self, from: data),
          db.schemaVersion == EXPERIENCE_SCHEMA_VERSION else {
        return ExpDB(schemaVersion: EXPERIENCE_SCHEMA_VERSION)
    }
    return db
}

private func expWithLock(_ update: () throws -> Void) throws {
    let directory = expDirectory()
    if mkdir(directory.path, 0o700) != 0 {
        // Other sessions reuse this directory and may create it concurrently.
        // Never follow a final-component symbolic link into a different store.
        guard errno == EEXIST else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        var existing = stat()
        guard lstat(directory.path, &existing) == 0,
              existing.st_mode & mode_t(S_IFMT) == mode_t(S_IFDIR) else { throw POSIXError(.ENOTDIR) }
    }
    let lock = directory.appendingPathComponent("write.lock")
    let descriptor = open(lock.path, O_WRONLY | O_CREAT | O_NOFOLLOW, 0o600)
    guard descriptor >= 0 else { throw POSIXError(.EIO) }
    defer { close(descriptor) }
    while flock(descriptor, LOCK_EX) != 0 {
        guard errno == EINTR else { throw POSIXError(.EIO) }
    }
    try update()
}

private func expSave(_ db: ExpDB) throws {
    let encoder = JSONEncoder()
    encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
    try encoder.encode(db).write(to: expPath(), options: .atomic)
}

func expClear(app: String?) throws {
    try expWithLock {
        if let app {
            var db = expLoad()
            if db.apps.removeValue(forKey: app) != nil { try expSave(db) }
        } else if FileManager.default.fileExists(atPath: expPath().path) {
            try FileManager.default.removeItem(at: expPath())
        }
    }
}

private func expLegacyFiles() throws -> [URL] {
    let files = try FileManager.default.contentsOfDirectory(at: stateDir(),
                                                            includingPropertiesForKeys: nil)
    return files.filter {
        let name = $0.lastPathComponent
        return name == "experience.json" || name.range(of: #"^experience\.json\.v[0-9]+\.bak$"#,
                                                       options: .regularExpression) != nil
    }
}

private func expAppVersion(app: String, pid: pid_t) -> String? {
    guard let running = NSRunningApplication(processIdentifier: pid), running.bundleIdentifier == app,
          let url = running.bundleURL, let info = Bundle(url: url)?.infoDictionary else { return nil }
    let version = info["CFBundleShortVersionString"] as? String ?? ""
    let build = info["CFBundleVersion"] as? String ?? ""
    // CFBundleVersion and CFBundleShortVersionString are version strings from the app bundle.
    let versionPattern = #"^[0-9][0-9A-Za-z.\-+]{0,63}$"#
    guard !version.isEmpty || !build.isEmpty,
          [version, build].allSatisfy({ $0.isEmpty || $0.range(of: versionPattern,
                                                              options: .regularExpression) != nil }) else { return nil }
    return version.isEmpty ? build : "\(version)(\(build))"
}

struct ExpScope {
    let app: String
    let pid: pid_t
    let version: String
    let window: AXUIElement
    let windowIndex: Int
    let windowId: CGWindowID
    let frame: CGRect

    init?(_ session: SessionState) {
        guard let version = expAppVersion(app: session.bundleId, pid: session.pid) else { return nil }
        let roots = childrenForWalk(appElement(session.pid), depth: 0, skipMenuBar: true)
        guard let index = roots.firstIndex(where: {
            axStr($0, kAXRoleAttribute) == "AXWindow" && cgWindowId(of: $0) == session.windowId
        }) else { return nil }
        app = session.bundleId
        pid = session.pid
        self.version = version
        window = roots[index]
        windowIndex = index
        windowId = session.windowId
        frame = session.windowFrame
    }
}

struct ExpTarget {
    let element: AXUIElement
    let point: CGPoint
    let path: [Int]               // Window-relative path.
    let structure: [ExpNode]      // Window and the target's ancestor chain, including the target.
}

// Inspect what is present now. The identifier comes from this invocation and is never saved.
func expTarget(in scope: ExpScope, path: [Int], identifier: String) -> ExpTarget? {
    guard !path.isEmpty, !identifier.isEmpty else { return nil }
    var element = scope.window
    var structure: [ExpNode] = []
    for index in path {
        let children = axChildren(element)
        guard children.indices.contains(index) else { return nil }
        let role = axStr(element, kAXRoleAttribute) ?? ""
        structure.append(ExpNode(role: expContainerRoles.contains(role) ? role : "other",
                                 childCount: children.count))
        element = children[index]
    }
    let role = axStr(element, kAXRoleAttribute) ?? ""
    guard expPressRoles.contains(role), axStr(element, kAXIdentifierAttribute) == identifier,
          (axAttr(element, kAXEnabledAttribute) as? Bool) != false,
          axActions(element).contains(kAXPressAction),
          let position = axPoint(element, kAXPositionAttribute),
          let size = axSize(element, kAXSizeAttribute), size.width >= 1, size.height >= 1 else { return nil }
    let point = CGPoint(x: position.x + size.width / 2, y: position.y + size.height / 2)
    guard scope.frame.contains(point) else { return nil }
    structure.append(ExpNode(role: role, childCount: axChildren(element).count))
    return ExpTarget(element: element, point: point, path: path, structure: structure)
}

func expLookup(in scope: ExpScope, identifier: String) -> (target: ExpTarget?, status: String) {
    guard let app = expLoad().apps[scope.app] else { return (nil, "cold") }
    guard app.appVersion == scope.version else { return (nil, "miss") }
    for entry in app.entries.values.sorted(by: { $0.confidence > $1.confidence }) {
        if let target = expTarget(in: scope, path: entry.path, identifier: identifier),
           target.structure == entry.structure {
            return (target, "hit(\(entry.status))")
        }
    }
    return (nil, "miss")
}

// The dispatcher also reports weaker successes, including changes anywhere in the tree and
// expected values found elsewhere. A reusable target requires a direct read of the same state.
func expVerifiedResult(_ outcome: ActionOutcome, expectation: StateExpectation?) -> VerifyResult? {
    guard outcome.delivered, let expectation, let value = expectation.value, !value.isEmpty,
          ["equals", "strict", "contains", "not_equals"].contains(expectation.match),
          let report = outcome.verifyReport, let before = report.precondition, before.found,
          let after = report.actualState, after.found,
          before.path == after.path, before.role == after.role,
          before.identifier == after.identifier else { return nil }
    switch report.verificationMethod {
    case "ax_state_matches_expected" where report.result == .success && report.clickConsumed == "proven":
        return .success
    case "ax_state_mismatch" where report.result == .failure:
        return .failure
    default:
        return nil
    }
}

func expRecord(in scope: ExpScope, target: ExpTarget, reused: Bool,
               outcome: ActionOutcome, expectation: StateExpectation?) {
    guard let result = expVerifiedResult(outcome, expectation: expectation),
          result == .success || reused,
          let path = outcome.verifyReport?.actualState?.path, path.count > 1,
          path.first == scope.windowIndex,
          let liveWindow = elementAt(pid: scope.pid, path: [scope.windowIndex]),
          CFEqual(liveWindow, scope.window), cgWindowId(of: liveWindow) == scope.windowId,
          expAppVersion(app: scope.app, pid: scope.pid) == scope.version else { return }

    try? expWithLock {
        var db = expLoad()
        var app = db.apps[scope.app] ?? ExpApp(appVersion: scope.version)
        if app.appVersion != scope.version { app = ExpApp(appVersion: scope.version) }
        let key = target.path.map(String.init).joined(separator: "/")
        let existing = app.entries[key].flatMap { $0.structure == target.structure ? $0 : nil }
        if result == .success {
            var entry = existing ?? ExpEntry(path: target.path, structure: target.structure)
            entry.successCount += 1
            entry.recentLatencyMs = Array((entry.recentLatencyMs + [Int(outcome.timing.total)]).suffix(10))
            entry.lastVerifiedAt = Date().timeIntervalSince1970
            app.entries[key] = entry
        } else if var entry = existing {
            entry.failureCount += 1
            app.entries[key] = entry.failureCount >= 3 && entry.failureCount > entry.successCount ? nil : entry
        } else { return }
        db.apps[scope.app] = app.entries.isEmpty ? nil : app
        try expSave(db)
    }
}

func cmdExperience(_ args: Args) {
    gJSONMode = args.flag("json")
    gPretty = args.flag("pretty")
    let sub = args.positional.first ?? "list"
    let app = args.str("app")

    switch sub {
    case "list", "show":
        let db = expLoad()
        let legacyPresent = ((try? expLegacyFiles()) ?? []).isEmpty == false
        if gJSONMode {
            if let app {
                let record = db.apps[app]
                emit(["ok": true, "schemaVersion": db.schemaVersion, "legacyPresent": legacyPresent,
                      "app": app, "appVersion": record?.appVersion ?? "",
                      "entries": record?.entries.values.sorted { $0.path.lexicographicallyPrecedes($1.path) }
                          .map(expDict) ?? []])
            } else {
                emit(["ok": true, "schemaVersion": db.schemaVersion, "legacyPresent": legacyPresent,
                      "apps": db.apps.mapValues { ["appVersion": $0.appVersion, "count": $0.entries.count] }])
            }
        } else {
            print("经验库 schema v\(db.schemaVersion)  \(expPath().path)")
            if legacyPresent { print("  旧版文件保留。使用 experience clear --legacy 清理旧版经验。") }
            let apps = db.apps.filter { app == nil || $0.key == app }
            if apps.isEmpty { print("  （空）") }
            for (bundle, record) in apps.sorted(by: { $0.key < $1.key }) {
                print("\n\(bundle)  v\(record.appVersion)  \(record.entries.count) 条")
                for entry in record.entries.values.sorted(by: { $0.path.lexicographicallyPrecedes($1.path) }) {
                    let path = entry.path.map(String.init).joined(separator: "/")
                    print("  [\(entry.status)] \(entry.structure.last?.role ?? "") path=\(path)  "
                          + "\(entry.successCount) 成功/\(entry.failureCount) 失败  中位 \(entry.medianLatencyMs)ms")
                }
            }
        }

    case "clear":
        let legacy = args.flag("legacy")
        let all = args.flag("all")
        guard !(legacy && (all || app != nil)), !(all && app != nil) else {
            emitError(CUError.badRequest, "请选择 --app、--all 或 --legacy 中的一项")
        }
        do {
            if legacy {
                for url in try expLegacyFiles() { try FileManager.default.removeItem(at: url) }
            } else {
                try expClear(app: app)
            }
        } catch {
            fail("无法清理经验库：\(error.localizedDescription)")
        }
        if gJSONMode { emit(["ok": true, "cleared": legacy ? "legacy" : app ?? "all"]) }
        else { emitText("✅ 已清空\(legacy ? "旧版" : app.map { " \($0) 的" } ?? "当前")经验库") }

    case "stats":
        let db = expLoad()
        let entries = db.apps.filter { app == nil || $0.key == app }.values.flatMap { $0.entries.values }
        let counts = Dictionary(grouping: entries, by: \.status).mapValues(\.count)
        let latencies = entries.map(\.medianLatencyMs).sorted()
        let median = latencies.isEmpty ? 0 : latencies[latencies.count / 2]
        if gJSONMode {
            emit(["ok": true, "entries": entries.count, "stable": counts["stable", default: 0],
                  "verified": counts["verified", default: 0], "candidate": counts["candidate", default: 0],
                  "medianLatencyMs": median])
        } else {
            emitText("经验 \(entries.count) 条（stable \(counts["stable", default: 0]) / "
                     + "verified \(counts["verified", default: 0]) / candidate \(counts["candidate", default: 0])）  中位延迟 \(median)ms")
        }

    default:
        emitText("""
        wbcu experience <list|stats|clear>

          wbcu experience list [--app com.apple.calculator]
          wbcu experience stats [--app com.apple.calculator]
          wbcu experience clear [--app X | --all | --legacy]
        """)
    }
    exit(0)
}

private func expDict(_ entry: ExpEntry) -> [String: Any] {
    ["role": entry.structure.last?.role ?? "", "path": entry.path,
     "success": entry.successCount, "failure": entry.failureCount, "status": entry.status,
     "confidence": (entry.confidence * 100).rounded() / 100, "medianLatencyMs": entry.medianLatencyMs]
}
