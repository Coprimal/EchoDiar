import Foundation

/// A web meeting service a browser tab can be in.
public enum WebMeetingService: String, Sendable, CaseIterable {
    case meet, teams, zoom

    /// Brand name, not localized.
    public var displayName: String {
        switch self {
        case .meet: "Google Meet"
        case .teams: "Microsoft Teams"
        case .zoom: "Zoom"
        }
    }

    /// Key in `AppSettings.perAppBehavior`, beside the apps' bundle IDs.
    public var settingsKey: String { "web:" + rawValue }

    /// True when `url` is an https page of this service's web client: its host is one of the service's hosts, or (Zoom
    /// only) a subdomain of zoom.us. Whole hosts or dot-boundary suffixes only, never a substring; nil is refused.
    public func isCallPage(_ url: URL?) -> Bool {
        guard let url, url.scheme?.lowercased() == "https", let host = url.host()?.lowercased() else { return false }
        switch self {
        case .meet: return host == "meet.google.com"
        case .teams: return ["teams.microsoft.com", "teams.live.com", "teams.cloud.microsoft"].contains(host)
        case .zoom: return host == "zoom.us" || host.hasSuffix(".zoom.us")
        }
    }
}

/// Matches a browser's focused window title against web meeting services. Titles are untrusted: they are only matched,
/// and only the first `maxLength` characters are read.
public enum MeetingTitle {
    /// Characters read from a title; the rest is ignored.
    static let maxLength = 300

    /// Loose match, only to label a detected meeting: the strict match, else an allowlisted https meeting link,
    /// else the leftmost whole word "meet", "teams" or "zoom".
    public static func service(forTitle title: String) -> WebMeetingService? {
        let title = String(title.prefix(maxLength))
        if let service = strict(title) ?? link(in: title) { return service }
        guard let range = title.range(of: #"(?i)\b(?:meet|teams|zoom)\b"#, options: .regularExpression)
        else { return nil }
        return WebMeetingService(rawValue: title[range].lowercased())
    }

    /// Strict match, the only one that may start an "Always record" recording. It models the call tab's own title
    /// shape, from the title start (after leading whitespace), so a page that only mentions a meeting (a search, a
    /// mail invite) never matches: a Meet call with its meeting code, a Teams meeting or call, a Zoom meeting or
    /// webinar window, or a Zoom join link. Case-sensitive, as the services write their titles.
    public static func strictService(forTitle title: String) -> WebMeetingService? {
        strict(String(title.prefix(maxLength)))
    }

    /// Google Meet's call tab, "Meet – abc-defg-hij": "Meet", a dash, then the lowercase meeting code.
    private static let meetCall = #"^Meet\s*[\u2013\u2014-]\s*[a-z]{3}-[a-z]{4}-[a-z]{3}(?![\w-])"#
    /// Teams on the web in a meeting or call, "Meeting with Alex | Microsoft Teams": a first segment with the word
    /// "Meeting" or "Call", right before "| Microsoft Teams", which ends the title or comes before a separator.
    private static let teamsCall =
        #"^[^|]*\b(?:Meeting|Call)\b[^|]*\|\s*Microsoft Teams(?:\s+[\u2013\u2014|-]\s|\s*$)"#
    /// Zoom's web client, "Zoom Meeting" or "Zoom Webinar", which ends the title or comes before a separator.
    private static let zoomWindow = #"^Zoom\s+(?:Meeting|Webinar)(?:\s+[\u2013\u2014|-]\s|\s*$)"#

    private static func strict(_ title: String) -> WebMeetingService? {
        let title = String(title.drop(while: \.isWhitespace))
        if matches(title, meetCall) { return .meet }
        if matches(title, teamsCall) { return .teams }
        if matches(title, zoomWindow) || startsWithZoomJoinLink(title) { return .zoom }
        return nil
    }

    /// The title's first whitespace-separated token is a Zoom join link (path "/j/" or "/wc/"), as a browser shows a
    /// page's URL when it has no title. A token without a scheme reads as https (browsers hide it); the host goes
    /// through `MeetingLink`'s https allow-list, so plain http, a host in the user info or the fragment is refused.
    /// User info or a non-default port is refused too, as on Windows.
    private static func startsWithZoomJoinLink(_ title: String) -> Bool {
        var token = String(title.prefix { !$0.isWhitespace })
        if !token.contains("://") { token = "https://" + token }
        guard let url = URL(string: token), url.user == nil, url.password == nil, url.port == nil || url.port == 443,
              let link = MeetingLink.find(url: url, location: nil, notes: nil),
              link.serviceName == WebMeetingService.zoom.displayName else { return false }
        let path = link.url.path(percentEncoded: false)
        return path.hasPrefix("/j/") || path.hasPrefix("/wc/")
    }

    /// The first meeting link in the title, through `MeetingLink`'s https host allow-list (Webex has no web service).
    private static func link(in title: String) -> WebMeetingService? {
        guard let link = MeetingLink.find(url: nil, location: title, notes: nil) else { return nil }
        return WebMeetingService.allCases.first(where: { $0.displayName == link.serviceName })
    }

    private static func matches(_ title: String, _ pattern: String) -> Bool {
        title.range(of: pattern, options: .regularExpression) != nil
    }
}
