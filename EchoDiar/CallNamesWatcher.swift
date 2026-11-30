import AppKit
import ApplicationServices
import EchoCore

/// Reads who talks in the recorded call app (Zoom, Teams, or Meet, Teams or Zoom in a Chromium browser or Safari)
/// through Accessibility while recording, into the conversation folder's `call-names.json` (`CallNames`), which the
/// pipeline applies after diarization. Created by `AppModel` only with the setting on, Accessibility trusted and the
/// app's `CallAppMarkers` not empty (`Target`): with empty markers nothing is read, flipped or written.
///
/// Every 400 ms, on its own queue (never the main thread): a desktop app's windows are copied into an `AXSnapshot`
/// within 50 ms and the `maxDepth`/`maxNodes` bounds, then read by `CallRosterParsers`. In a browser only the web
/// content is copied: the `AXWebArea` elements of its call windows (by their strict title) whose `AXURL` is an https
/// page on the service's hosts (`WebMeetingService.isCallPage`); the tab strip and toolbar are walked through to find
/// them, never copied, and a refused page (an embedded frame's too) is not entered. A read cut short (budget, bound,
/// AX error, no window or allowed page) is a failed sample: a partial tree is never parsed, so a cut-off roster never
/// passes for the whole call. Samples carry the audio file time, taken before the read; none is taken while paused (the file time is nil
/// then). A good sample equal to the last good one is kept only once `repeatHold` has passed, below the 2 s
/// `CallNames.maxHold`. The samples stay in memory and the whole (compact) file is saved about every 5 s, on pause and
/// at the end.
///
/// Chromium browsers and Teams build their web content tree only once asked: `AXManualAccessibility` (else
/// `AXEnhancedUserInterface`) is turned on and, when it was read as off, turned off again at the end (stop or app
/// quit; a crash leaves it on). In a browser the flip stays gated on the window's strict title (there is no web area to
/// read a URL from before it), while the read is gated on the page's URL. Names, titles and URLs are never logged:
/// only the app kind and error types.
///
/// `@unchecked Sendable`: state is owned by `queue`.
final class CallNamesWatcher: @unchecked Sendable {
    /// Which call app's markers are used; logged.
    enum Kind: String, Sendable {
        case zoom, teams, meet

        init(_ service: WebMeetingService) {
            self = switch service {
            case .meet: .meet
            case .teams: .teams
            case .zoom: .zoom
            }
        }

        var markers: CallAppMarkers {
            switch self {
            case .zoom: .zoom
            case .teams: .teams
            case .meet: .meet
            }
        }
    }

    /// The call app to watch, from the recorded app and (for a browser) the detected web service.
    struct Target: Sendable {
        /// A desktop app's call app, whose windows are all read; nil for a browser.
        let kind: Kind?
        /// A browser's web services whose call windows (`MeetingTitle.strictService`) and pages
        /// (`WebMeetingService.isCallPage`) are read: the detected one, else (meeting detection off, a recording from
        /// the source picker, a title not read yet) every service with markers, each tick taking the first window's.
        /// Empty for a desktop app.
        let services: [WebMeetingService]
        /// Tried in order for the app's main process (the recorded audio processes may be helpers without windows).
        let bundleIDs: [String]
        /// Chromium browsers and Teams: their tree is built only once asked for.
        let turnsOnAccessibility: Bool
        /// Web content: `AXDOMClassList` is read.
        let readsClasses: Bool

        private static let zoomBundleID = "us.zoom.xos"
        private static let teamsBundleIDs: Set<String> = ["com.microsoft.teams2", "com.microsoft.teams"]
        private static let safariBundleID = "com.apple.Safari"
        private static let firefoxBundleID = "org.mozilla.firefox"

        /// For logs: the kind, and whether it is read in a browser.
        let label: String

        /// Nil unless `app` is Zoom or Teams with its markers not empty, or a Chromium browser or Safari with
        /// `service`'s markers (any service's when `service` is nil) not empty. `bundleID`: the recorded group's.
        init?(app: MeetingApp, bundleID: String, service: WebMeetingService?) {
            if app.isBrowser {
                // Firefox is not read; every other known browser but Safari is Chromium-based.
                guard app.appBundleID != Self.firefoxBundleID else { return nil }
                services = (service.map { [$0] } ?? WebMeetingService.allCases)
                    .filter { Kind($0).markers != CallAppMarkers() }
                guard !services.isEmpty else { return nil }
                kind = nil
                bundleIDs = [app.appBundleID]
                turnsOnAccessibility = app.appBundleID != Self.safariBundleID
                readsClasses = true
                label = (service.map { Kind($0).rawValue } ?? "any service") + " web"
            } else if app.appBundleID == Self.zoomBundleID {
                kind = .zoom
                services = []
                bundleIDs = Self.unique([bundleID] + app.bundleIDs)
                turnsOnAccessibility = false
                readsClasses = false
                label = "zoom app"
            } else if Self.teamsBundleIDs.contains(app.appBundleID) {
                kind = .teams
                services = []
                bundleIDs = Self.unique([bundleID] + app.bundleIDs)
                turnsOnAccessibility = true
                readsClasses = true
                label = "teams app"
            } else {
                return nil
            }
            if let kind, kind.markers == CallAppMarkers() { return nil }
        }

        private static func unique(_ ids: [String]) -> [String] {
            var seen: Set<String> = []
            return ids.filter { seen.insert($0).inserted }
        }
    }

    private static let interval = DispatchTimeInterval.milliseconds(400)
    /// Wall-clock budget of one read, nanoseconds; each AX call's timeout is what is left of it.
    private static let budget: UInt64 = 50_000_000
    private static let flushInterval: UInt64 = 5_000_000_000
    /// File seconds after which a good sample equal to the last good one is appended again; below `CallNames.maxHold`,
    /// so the reading keeps holding.
    private static let repeatHold = 1.5
    /// Timeout of the attribute flips.
    private static let attributeTimeout: Float = 0.05
    private static let manualAccessibility = "AXManualAccessibility"
    private static let enhancedUserInterface = "AXEnhancedUserInterface"

    private let target: Target
    /// The conversation folder `call-names.json` is saved in.
    let folder: URL
    /// The audio file time now; nil while paused or idle.
    private let fileTime: @Sendable () -> Double?
    private let queue = DispatchQueue(label: "EchoDiar.CallNamesWatcher", qos: .utility)
    private var timer: DispatchSourceTimer?
    private var terminateObserver: (any NSObjectProtocol)?
    private var names = CallNames()
    /// The last good sample appended.
    private var lastGood: CallSample?
    /// The latest good sample dropped as a repeat: appended before the next different or failed sample (and at a
    /// save), so a failed run after repeats starts where the repeats ended, as without the dedup.
    private var lastRepeat: CallSample?
    /// Samples appended since the last save.
    private var dirty = false
    private var lastFlush = DispatchTime.now().uptimeNanoseconds
    private var finished = false
    /// The call app's main process, resolved on the first tick it runs, and its application element.
    private var running: NSRunningApplication?
    private var app: AXUIElement?
    /// The attributes were asked for on `app` (once a window is read: a browser's once a call window is).
    private var accessibilityAsked = false
    /// Attributes read as off and set here on `app` (whatever the set call returned), turned off at the end.
    private var turnedOn: [String] = []
    private var loggedReadFailure = false
    private var loggedSaveFailure = false

    init(target: Target, folder: URL, fileTime: @escaping @Sendable () -> Double?) {
        self.target = target
        self.folder = folder
        self.fileTime = fileTime
        // The `.idle` snapshot that stops the watcher is never handled once the app quits.
        terminateObserver = NotificationCenter.default.addObserver(
            forName: NSApplication.willTerminateNotification, object: nil, queue: nil
        ) { [weak self] _ in
            self?.finishNow()
        }
        queue.async { self.begin() }
    }

    /// Saves the samples now. Reads stop by themselves while paused: the file time is nil then, whatever paused it.
    func pause() {
        queue.async { self.flush() }
    }

    /// Ends the watch: the last save, then the attributes turned on are turned off. Safe to call repeatedly.
    func stop() async {
        await withCheckedContinuation { continuation in
            queue.async {
                self.finish()
                continuation.resume()
            }
        }
    }

    /// `stop()` at app quit, waiting for it (one read at most, then two AX calls and a save).
    private func finishNow() {
        queue.sync { finish() }
    }

    // MARK: - Queue

    private func begin() {
        guard !finished else { return }
        NSLog("EchoDiar: call names: watching \(target.label)")
        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + Self.interval, repeating: Self.interval, leeway: .milliseconds(50))
        timer.setEventHandler { [weak self] in self?.tick() }
        timer.resume()
        self.timer = timer
    }

    private func finish() {
        guard !finished else { return }
        finished = true
        timer?.cancel()
        timer = nil
        flush()
        turnOffAccessibility()
        if let terminateObserver { NotificationCenter.default.removeObserver(terminateObserver) }
        terminateObserver = nil
        NSLog("EchoDiar: call names: stopped watching \(target.label)")
    }

    private func tick() {
        // Taken before the read: the reading is of that moment.
        guard !finished, let start = fileTime() else { return }
        let reading = readTree()
        // Paused or stopped during the read.
        guard fileTime() != nil else { return }
        let sample = reading.map { CallRosterParsers.read($0.root, markers: $0.markers).sample(fileTime: start) }
            ?? CallSample(fileTime: start, speaking: [], participants: [], ok: false)
        append(sample)
        if DispatchTime.now().uptimeNanoseconds - lastFlush >= Self.flushInterval { flush() }
    }

    /// A failed sample right after another is dropped: failed readings hold nothing, so one marks the run. A good
    /// sample that reads as the last good one is dropped within `repeatHold` of it, as that one still holds; the
    /// latest dropped one is kept back (`lastRepeat`) and appended before the next sample that differs.
    private func append(_ sample: CallSample) {
        if !sample.ok, names.samples.last?.ok == false, lastRepeat == nil { return }
        if sample.ok, var held = lastGood, sample.fileTime - held.fileTime < Self.repeatHold {
            held.fileTime = sample.fileTime
            if held == sample {
                lastRepeat = sample
                return
            }
        }
        appendRepeat()
        names.samples.append(sample)
        if sample.ok { lastGood = sample }
        dirty = true
    }

    private func appendRepeat() {
        guard let repeated = lastRepeat else { return }
        lastRepeat = nil
        names.samples.append(repeated)
        lastGood = repeated
        dirty = true
    }

    /// Saves the whole file when samples were added; never writes a file without samples.
    private func flush() {
        lastFlush = DispatchTime.now().uptimeNanoseconds
        appendRepeat()
        guard dirty else { return }
        do {
            try names.save(to: folder)
            dirty = false
        } catch {
            if !loggedSaveFailure {
                loggedSaveFailure = true
                let error = error as NSError
                NSLog("EchoDiar: call names: could not save (\(error.domain) \(error.code))")
            }
        }
    }

    // MARK: - Accessibility

    /// The call app's windows (a browser's allowed call pages) as one tree, and the markers to read it with; nil when
    /// the read is cut short or finds nothing to read.
    private func readTree() -> (root: AXSnapshot, markers: CallAppMarkers)? {
        guard let app = application() else { return failed("not running") }
        var reader = TreeReader(deadline: DispatchTime.now().uptimeNanoseconds + Self.budget, readsClasses: target.readsClasses)
        guard let windows = reader.windows(of: app) else {
            if reader.appGone { forgetApplication() }
            return failed(reader.failure)
        }
        guard let kind = target.kind else { return readPages(windows, app: app, reader: &reader) }
        var children: [AXSnapshot] = []
        for window in windows {
            guard let node = reader.node(window) else { return failed(reader.failure) }
            turnOnAccessibility(app)
            guard let snapshot = reader.snapshot(node, depth: 1) else { return failed(reader.failure) }
            children.append(snapshot)
        }
        guard !children.isEmpty else { return failed("no window") }
        return (AXSnapshot(role: kAXApplicationRole, children: children), kind.markers)
    }

    /// A browser's call pages: the web areas, on an allowed https host, of its windows whose strict title names one of
    /// `target.services`; one service per reading (the first window's with an allowed page), as its markers read it.
    private func readPages(
        _ windows: [AXUIElement], app: AXUIElement, reader: inout TreeReader
    ) -> (root: AXSnapshot, markers: CallAppMarkers)? {
        var service: WebMeetingService?
        var pages: [AXSnapshot] = []
        for window in windows {
            guard let node = reader.node(window) else { return failed(reader.failure) }
            // The title gates the flip (no web area before it); the page's URL gates the read.
            guard let titled = MeetingTitle.strictService(forTitle: node.title ?? ""), target.services.contains(titled),
                  service == nil || titled == service else { continue }
            turnOnAccessibility(app)
            let found = pages.count
            guard reader.webAreas(under: node, depth: 1, allowed: titled.isCallPage, into: &pages) else {
                return failed(reader.failure)
            }
            if pages.count > found { service = titled }
        }
        guard let service, !pages.isEmpty else { return failed("no allowed page") }
        return (AXSnapshot(role: kAXApplicationRole, children: pages), Kind(service).markers)
    }

    /// Logs the first failure of the watch (its type only).
    private func failed<T>(_ reason: String) -> T? {
        if !loggedReadFailure {
            loggedReadFailure = true
            NSLog("EchoDiar: call names: \(target.label) read failed: \(reason)")
        }
        return nil
    }

    /// The call app's application element, resolved again once its process quit (a relaunch).
    private func application() -> AXUIElement? {
        if let app, running?.isTerminated == false { return app }
        forgetApplication()
        for bundleID in target.bundleIDs {
            let instances = NSRunningApplication.runningApplications(withBundleIdentifier: bundleID)
                .filter { !$0.isTerminated }
            guard let main = instances.first(where: \.isActive) ?? instances.first else { continue }
            running = main
            app = AXUIElementCreateApplication(main.processIdentifier)
            return app
        }
        return nil
    }

    /// Its attributes went with its process.
    private func forgetApplication() {
        running = nil
        app = nil
        accessibilityAsked = false
        turnedOn = []
    }

    /// Once per application element.
    private func turnOnAccessibility(_ app: AXUIElement) {
        guard target.turnsOnAccessibility, !accessibilityAsked else { return }
        accessibilityAsked = true
        AXUIElementSetMessagingTimeout(app, Self.attributeTimeout)
        if !turnOn(Self.manualAccessibility, app) { _ = turnOn(Self.enhancedUserInterface, app) }
    }

    /// True when `attribute` is on already or the set call succeeded. Only an attribute read as a Bool false is set and
    /// recorded: one already on (a screen reader's own `AXEnhancedUserInterface`) stays on at the end, and a read error
    /// or a value of another type leaves it untouched (false). It is recorded even when the set call fails, as an app
    /// may apply it and still return an error; turning it off then puts back what was read.
    private func turnOn(_ attribute: String, _ app: AXUIElement) -> Bool {
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(app, attribute as CFString, &value) == .success, let value,
              CFGetTypeID(value) == CFBooleanGetTypeID() else { return false }
        if (value as? Bool) == true { return true }
        turnedOn.append(attribute)
        return AXUIElementSetAttributeValue(app, attribute as CFString, kCFBooleanTrue) == .success
    }

    /// Errors are ignored: the app may have quit.
    private func turnOffAccessibility() {
        guard let app, !turnedOn.isEmpty else { return }
        AXUIElementSetMessagingTimeout(app, Self.attributeTimeout)
        for attribute in turnedOn {
            _ = AXUIElementSetAttributeValue(app, attribute as CFString, kCFBooleanFalse)
        }
        turnedOn = []
    }
}

/// One bounded read of an app's tree: each element's attributes in one AX call, each call's timeout what is left of
/// the budget. Any bound, the budget or an AX error ends the read (`failure`).
private struct TreeReader {
    /// Levels below the windows; tighter than or equal to the parser's.
    static let maxDepth = 64
    /// Elements read in all; far below the parser's bound.
    static let maxNodes = 2_000

    struct Node {
        var role: String
        var title: String?
        var description: String?
        var identifier: String?
        var classes: [String]
        var children: [AXUIElement]
    }

    private static let baseAttributes = [
        kAXRoleAttribute, kAXTitleAttribute, kAXDescriptionAttribute, kAXValueAttribute, kAXIdentifierAttribute,
        kAXChildrenAttribute,
    ]
    private static let domClassList = "AXDOMClassList"
    private static let webAreaRole = "AXWebArea"
    private static let urlAttribute = "AXURL"

    private let deadline: UInt64
    private let attributes: [String]
    private var nodes = 0
    /// Why the read ended; an error type, never a value.
    private(set) var failure = "unknown"
    /// The application element is no longer valid.
    private(set) var appGone = false

    init(deadline: UInt64, readsClasses: Bool) {
        self.deadline = deadline
        attributes = Self.baseAttributes + (readsClasses ? [Self.domClassList] : [])
    }

    mutating func windows(of app: AXUIElement) -> [AXUIElement]? {
        guard let timeout = remaining() else { return nil }
        AXUIElementSetMessagingTimeout(app, timeout)
        var value: CFTypeRef?
        let error = AXUIElementCopyAttributeValue(app, kAXWindowsAttribute as CFString, &value)
        guard error == .success, let list = value as? [AnyObject] else {
            if error == .invalidUIElement { appGone = true }
            return fail(error == .success ? "windows type" : "ax \(error.rawValue)")
        }
        return Self.elements(list)
    }

    /// One element's attributes; nil once a bound or the budget is hit, or on an error. A static text's value is its
    /// title when it has no label (`AXSnapshot` has no value).
    mutating func node(_ element: AXUIElement) -> Node? {
        guard nodes < Self.maxNodes else { return fail("max nodes") }
        guard let timeout = remaining() else { return nil }
        nodes += 1
        // Copied elements keep the default timeout (6 s).
        AXUIElementSetMessagingTimeout(element, timeout)
        var values: CFArray?
        let error = AXUIElementCopyMultipleAttributeValues(
            element, attributes as CFArray, AXCopyMultipleAttributeOptions(rawValue: 0), &values)
        guard error == .success, let list = values as? [AnyObject], list.count == attributes.count else {
            return fail(error == .success ? "attributes type" : "ax \(error.rawValue)")
        }
        // Unsupported attributes come back as AXValue errors, which fail these casts.
        var node = Node(
            role: list[0] as? String ?? "", title: Self.text(list[1]), description: Self.text(list[2]),
            identifier: Self.text(list[4]), classes: list.count > 6 ? (list[6] as? [String] ?? []) : [],
            children: (list[5] as? [AnyObject]).map(Self.elements) ?? [])
        if node.role == kAXStaticTextRole, node.title == nil, node.description == nil, let value = Self.text(list[3]) {
            node.title = value
        }
        return node
    }

    /// `node` and its subtree; nil when the read ends before the whole subtree is copied. With `allowed`, a nested web
    /// area (an embedded frame) whose `AXURL` it refuses is left out, not entered.
    mutating func snapshot(_ node: Node, depth: Int, allowed: ((URL?) -> Bool)? = nil) -> AXSnapshot? {
        var children: [AXSnapshot] = []
        if !node.children.isEmpty {
            guard depth < Self.maxDepth else { return fail("max depth") }
            children.reserveCapacity(node.children.count)
            for element in node.children {
                guard let child = self.node(element) else { return nil }
                if let allowed, child.role == Self.webAreaRole {
                    guard let pass = isAllowed(element, allowed) else { return nil }
                    guard pass else { continue }
                }
                guard let snapshot = snapshot(child, depth: depth + 1, allowed: allowed) else { return nil }
                children.append(snapshot)
            }
        }
        return AXSnapshot(
            role: node.role, title: node.title, description: node.description, identifier: node.identifier,
            domClassList: node.classes, children: children)
    }

    /// Appends to `pages` each `AXWebArea` under `node` whose `AXURL` passes `allowed`, with its subtree (nested web
    /// areas gated the same way). Any other element (a tab strip, a toolbar) is only walked through to find them, never
    /// copied, and a refused web area is not entered. False when the read ends before the walk does.
    mutating func webAreas(
        under node: Node, depth: Int, allowed: @escaping (URL?) -> Bool, into pages: inout [AXSnapshot]
    ) -> Bool {
        guard !node.children.isEmpty else { return true }
        guard depth < Self.maxDepth else {
            failure = "max depth"
            return false
        }
        for element in node.children {
            guard let child = self.node(element) else { return false }
            guard child.role == Self.webAreaRole else {
                guard webAreas(under: child, depth: depth + 1, allowed: allowed, into: &pages) else { return false }
                continue
            }
            guard let pass = isAllowed(element, allowed) else { return false }
            guard pass else { continue }
            guard let page = snapshot(child, depth: depth + 1, allowed: allowed) else { return false }
            pages.append(page)
        }
        return true
    }

    /// Whether a web area's `AXURL` passes `allowed` (a web area without one is refused); nil when the read ends
    /// (budget, AX error).
    private mutating func isAllowed(_ element: AXUIElement, _ allowed: (URL?) -> Bool) -> Bool? {
        guard let timeout = remaining() else { return nil }
        AXUIElementSetMessagingTimeout(element, timeout)
        var value: CFTypeRef?
        switch AXUIElementCopyAttributeValue(element, Self.urlAttribute as CFString, &value) {
        case .success: return allowed(value as? URL)
        case .noValue, .attributeUnsupported: return allowed(nil)
        case let error: return fail("ax \(error.rawValue)")
        }
    }

    /// Seconds left of the budget; nil (and failed) once it is spent. Never 0, which would mean the default timeout.
    private mutating func remaining() -> Float? {
        let now = DispatchTime.now().uptimeNanoseconds
        guard now < deadline else { return fail("budget") }
        return Float(deadline - now) / 1_000_000_000
    }

    private mutating func fail<T>(_ reason: String) -> T? {
        failure = reason
        return nil
    }

    /// A non-blank string attribute.
    private static func text(_ value: AnyObject) -> String? {
        guard let string = value as? String, !string.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            return nil
        }
        return string
    }

    private static func elements(_ list: [AnyObject]) -> [AXUIElement] {
        list.compactMap { CFGetTypeID($0) == AXUIElementGetTypeID() ? ($0 as! AXUIElement) : nil }
    }
}
