import AppKit
import CoreGraphics

let arguments = Array(CommandLine.arguments.dropFirst())

if arguments.first == "probe" {
    let observed: [(String, CGEventType)] = [
        ("move", .mouseMoved), ("leftDown", .leftMouseDown), ("rightDown", .rightMouseDown),
        ("scroll", .scrollWheel), ("keyDown", .keyDown)
    ]
    let idle = Dictionary(uniqueKeysWithValues: observed.map { name, type in
        let elapsed = CGEventSource.secondsSinceLastEventType(.hidSystemState, eventType: type)
        return (name, elapsed.isFinite ? elapsed : -1)
    })
    let point = CGEvent(source: nil)?.location ?? .zero
    let state: [String: Any] = ["idle": idle, "mouse": ["x": point.x, "y": point.y],
                                "frontPid": NSWorkspace.shared.frontmostApplication?.processIdentifier ?? 0]
    if let data = try? JSONSerialization.data(withJSONObject: state), let line = String(data: data, encoding: .utf8) {
        print(line)
        exit(0)
    }
    exit(1)
}

if arguments.first == "pixel" {
    guard arguments.count == 2, let data = try? Data(contentsOf: URL(fileURLWithPath: arguments[1])),
          let image = NSBitmapImageRep(data: data),
          let sample = image.colorAt(x: image.pixelsWide / 4, y: image.pixelsHigh / 2)?.usingColorSpace(.sRGB) else {
        exit(1)
    }
    print([sample.redComponent, sample.greenComponent, sample.blueComponent].map { String(Double($0)) }.joined(separator: " "))
    exit(0)
}

if arguments.first == "keys" {
    // This synthetic source targets only an explicitly named, currently active fixture.
    guard arguments.count == 3, let pid = Int32(arguments[1]),
          let app = NSRunningApplication(processIdentifier: pid),
          app.bundleIdentifier == arguments[2], arguments[2].hasPrefix("com.thirdhand.tests.gestures."),
          app.isActive, CGPreflightPostEventAccess() else { exit(2) }
    let source = CGEventSource(stateID: .combinedSessionState)
    for _ in 0..<40 {
        guard app.isActive,
              let down = CGEvent(keyboardEventSource: source, virtualKey: 0, keyDown: true),
              let up = CGEvent(keyboardEventSource: source, virtualKey: 0, keyDown: false) else { exit(2) }
        down.postToPid(pid)
        up.postToPid(pid)
        usleep(35_000)
    }
    exit(0)
}

guard arguments.count == 2, ["target", "foreground"].contains(arguments[0]) else { exit(2) }
let role = arguments[0]
let directory = URL(fileURLWithPath: arguments[1])
let color = role == "target"
    ? NSColor(srgbRed: 0.87, green: 0.13, blue: 0.18, alpha: 1)
    : NSColor(srgbRed: 0.12, green: 0.20, blue: 0.87, alpha: 1)

final class GestureView: NSView {
    var events: [[String: Any]] = []
    var save: @MainActor () -> Void = {}
    override var isFlipped: Bool { true }
    override var acceptsFirstResponder: Bool { true }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
    override func draw(_ dirtyRect: NSRect) {
        color.setFill()
        dirtyRect.fill()
    }

    private func record(_ kind: String, _ event: NSEvent) {
        let point = convert(event.locationInWindow, from: nil)
        events.append(["kind": kind, "x": point.x, "y": point.y,
                       "at": Date().timeIntervalSince1970, "key": event.type == .keyDown ? event.keyCode : 0])
        save()
    }
    override func rightMouseDown(with event: NSEvent) { record("rightDown", event) }
    override func rightMouseUp(with event: NSEvent) { record("rightUp", event) }
    override func mouseDown(with event: NSEvent) { record("leftDown", event) }
    override func mouseDragged(with event: NSEvent) { record("drag", event) }
    override func mouseUp(with event: NSEvent) { record("leftUp", event) }
    override func keyDown(with event: NSEvent) { record("key", event) }
}

final class ScrollView: NSScrollView {
    var events: [[String: Any]] = []
    var save: @MainActor () -> Void = {}
    override func scrollWheel(with event: NSEvent) {
        events.append(["dx": event.scrollingDeltaX, "dy": event.scrollingDeltaY,
                       "at": Date().timeIntervalSince1970])
        super.scrollWheel(with: event)
        save()
    }
}

@MainActor
func runFixture() {
    let application = NSApplication.shared
    guard let screen = NSScreen.main, let primaryScreen = NSScreen.screens.first else { exit(2) }
    let area = screen.visibleFrame
    let window = NSWindow(contentRect: CGRect(x: area.midX - 230, y: area.midY - 170, width: 460, height: 340),
                          styleMask: [.titled, .closable], backing: .buffered, defer: false)
    window.title = role == "target" ? "Gesture Target" : "Gesture Foreground"
    window.isReleasedWhenClosed = false
    let view = GestureView(frame: CGRect(origin: .zero, size: CGSize(width: 460, height: 340)))
    window.contentView = view
    window.initialFirstResponder = view
    window.makeFirstResponder(view)

    let scroll = ScrollView(frame: CGRect(x: 250, y: 55, width: 170, height: 235))
    scroll.hasVerticalScroller = true
    scroll.drawsBackground = true
    scroll.backgroundColor = .white
    scroll.documentView = NSView(frame: CGRect(x: 0, y: 0, width: 150, height: 1200))
    view.addSubview(scroll)
    scroll.contentView.scroll(to: CGPoint(x: 0, y: 400))
    scroll.reflectScrolledClipView(scroll.contentView)

    func screenPoint(x: CGFloat, y: CGFloat) -> [Double] {
        let point = window.convertPoint(toScreen: view.convert(CGPoint(x: x, y: y), to: nil))
        return [point.x, primaryScreen.frame.maxY - point.y]
    }

    func saveState() {
        let state: [String: Any] = [
            "pid": getpid(), "bundle": Bundle.main.bundleIdentifier ?? "", "window": window.windowNumber,
            "active": application.isActive, "keyWindow": window.isKeyWindow,
            "events": view.events, "scrollEvents": scroll.events, "scrollY": scroll.contentView.bounds.minY,
            "right": screenPoint(x: 95, y: 105), "start": screenPoint(x: 65, y: 165),
            "end": screenPoint(x: 185, y: 250), "scroll": screenPoint(x: 320, y: 175),
            "frontPid": NSWorkspace.shared.frontmostApplication?.processIdentifier ?? 0,
        ]
        if let data = try? JSONSerialization.data(withJSONObject: state) {
            try? data.write(to: directory.appendingPathComponent("state.json"), options: .atomic)
        }
    }

    view.save = saveState
    scroll.save = saveState
    if role == "foreground" { window.level = .floating }
    window.orderFrontRegardless()
    saveState()
    let timer = Timer.scheduledTimer(withTimeInterval: 0.05, repeats: true) { _ in
        MainActor.assumeIsolated {
            let command = directory.appendingPathComponent("command")
            if let operation = try? String(contentsOf: command, encoding: .utf8) {
                try? FileManager.default.removeItem(at: command)
                switch operation {
                case "hide": window.orderOut(nil)
                case "show": window.orderFrontRegardless()
                case "key": window.makeKeyAndOrderFront(nil); window.makeFirstResponder(view)
                case "stop": application.terminate(nil)
                default: break
                }
            }
            saveState()
        }
    }
    application.run()
    timer.invalidate()
}
MainActor.assumeIsolated { runFixture() }
