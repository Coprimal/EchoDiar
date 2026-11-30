import EchoAudio
import EchoCore

// MARK: - Web meetings from browser window titles

/// The web meeting service a detected browser meeting seems to be in, from the browser's front window title: that
/// window, not necessarily the tab using the mic, so a heuristic. Only the service is kept: the title itself is
/// matched and dropped, never stored, logged or sent anywhere.
struct WebMeetingMatch: Equatable {
    /// The detection it was read for.
    let meeting: DetectedMeeting
    let service: WebMeetingService
    /// `MeetingTitle.strictService` matched: the service's own "Always" (`perAppBehavior[settingsKey]`) applies; a
    /// match never suppresses a detection. A loose match only labels the detection.
    let strict: Bool
}

extension AppModel {
    /// Reads the browser's front window title (Accessibility, only when already trusted; off the main thread, 50 ms
    /// per call) and matches it; nil without permission, a title or a match.
    static func readWebMeetingMatch(for meeting: DetectedMeeting) async -> WebMeetingMatch? {
        guard let title = await BrowserWindowTitle.title(forBundleID: meeting.bundleID),
              let service = MeetingTitle.service(forTitle: title) else { return nil }
        return WebMeetingMatch(
            meeting: meeting, service: service, strict: MeetingTitle.strictService(forTitle: title) == service)
    }

    /// The web match of `meeting` while it is still the detected meeting; nil otherwise.
    func webMeetingMatch(for meeting: DetectedMeeting) -> WebMeetingMatch? {
        guard detectedMeeting == meeting, let match = webMatch, match.meeting == meeting else { return nil }
        return match
    }

    /// The detection prompt's name: the web service's brand name when the title matched, else the app's.
    func detectedMeetingName(_ meeting: DetectedMeeting) -> String {
        webMeetingMatch(for: meeting)?.service.displayName ?? meeting.name
    }

    /// The `perAppBehavior` key "Always for <name>" stores for `meeting`: the app's, or for a browser the web
    /// service's on a strict match only; nil for a browser otherwise (any web page using the mic would record).
    func alwaysBehaviorKey(for meeting: DetectedMeeting) -> String? {
        guard meeting.app.isBrowser else { return meeting.app.appBundleID }
        guard let match = webMeetingMatch(for: meeting), match.strict else { return nil }
        return match.service.settingsKey
    }
}
