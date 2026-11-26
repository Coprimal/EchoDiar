import AppKit
import ApplicationServices

/// Reads a browser's focused window title through Accessibility, to tell which web meeting a detected browser
/// meeting is. The detected pids are the browser's audio helpers, which have no windows, so the title is read
/// from the browser's main app process (the bundle ID of `DetectedMeeting.bundleID`, e.g. `com.google.Chrome`,
/// `com.apple.Safari`, `org.mozilla.firefox`). Window titles come from the system's window attributes, so
/// Chromium browsers, Safari and Firefox need no browser-specific code. It is the browser's front window, not
/// necessarily the tab or window using the microphone: a match is a heuristic.
///
/// Only when EchoDiar is already trusted for Accessibility: it never prompts. Titles are untrusted; callers only
/// match them (`MeetingTitle`) and never log them.
enum BrowserWindowTitle {
    /// Characters kept from a title.
    private static let maxLength = 1_000
    /// Per AX call, so a hung browser cannot stall the read (the default is 6 s).
    private static let timeout: Float = 0.05

    /// The focused window's title (else the first window's) of the running app with `bundleID`; nil when not
    /// trusted, the app is not running, or on any AX error.
    static func title(forBundleID bundleID: String) async -> String? {
        guard AXIsProcessTrusted() else { return nil }
        // AX calls are synchronous and can block on a hung app: keep them off the main thread.
        return await Task.detached(priority: .utility) {
            guard let pid = mainPID(bundleID) else { return nil }
            return read(pid: pid)
        }.value
    }

    /// First non-terminated instance, preferring the active one.
    private static func mainPID(_ bundleID: String) -> pid_t? {
        let apps = NSRunningApplication.runningApplications(withBundleIdentifier: bundleID).filter { !$0.isTerminated }
        return (apps.first(where: \.isActive) ?? apps.first)?.processIdentifier
    }

    private static func read(pid: pid_t) -> String? {
        let app = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(app, timeout)
        var hung = false
        var title = element(app, kAXFocusedWindowAttribute, &hung).flatMap { self.title(of: $0, &hung) }
        // A timed-out call means a hung browser: no window-list fallback, so it costs at most one timeout.
        if title == nil, !hung {
            title = firstWindow(of: app, &hung).flatMap { self.title(of: $0, &hung) }
        }
        return title.map { String($0.prefix(maxLength)) }
    }

    /// Copied elements keep the default timeout, so it is set again before reading.
    private static func title(of window: AXUIElement, _ hung: inout Bool) -> String? {
        AXUIElementSetMessagingTimeout(window, timeout)
        guard let title = value(window, kAXTitleAttribute, &hung) as? String, !title.isEmpty else { return nil }
        return title
    }

    private static func element(_ element: AXUIElement, _ attribute: String, _ hung: inout Bool) -> AXUIElement? {
        guard let value = value(element, attribute, &hung), CFGetTypeID(value) == AXUIElementGetTypeID() else {
            return nil
        }
        return (value as! AXUIElement)
    }

    private static func firstWindow(of app: AXUIElement, _ hung: inout Bool) -> AXUIElement? {
        guard let windows = value(app, kAXWindowsAttribute, &hung) as? [AnyObject], let first = windows.first,
              CFGetTypeID(first) == AXUIElementGetTypeID() else { return nil }
        return (first as! AXUIElement)
    }

    /// One attribute's value; sets `hung` when the call timed out (`kAXErrorCannotComplete`).
    private static func value(_ element: AXUIElement, _ attribute: String, _ hung: inout Bool) -> CFTypeRef? {
        var value: CFTypeRef?
        let error = AXUIElementCopyAttributeValue(element, attribute as CFString, &value)
        if error == .cannotComplete { hung = true }
        return error == .success ? value : nil
    }
}
