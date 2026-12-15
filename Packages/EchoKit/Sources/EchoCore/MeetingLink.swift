import Foundation

/// A video-call link in a calendar event. Event content is untrusted: only `https` links on allowlisted hosts count,
/// without credentials or a non-default port, with a host written in ASCII in location and notes text (an event URL is
/// already IDNA-mapped), as the Windows `MeetingLink`.
public struct MeetingLink: Sendable, Hashable {
    /// Brand name, not localized.
    public let serviceName: String
    public let url: URL

    /// The first allowlisted link in the event URL, then its location, then its notes.
    public static func find(url: URL?, location: String?, notes: String?) -> MeetingLink? {
        let candidates = [url].compactMap { $0 } + links(in: location) + links(in: notes)
        return candidates.lazy.compactMap(meetingLink(for:)).first
    }

    /// Host (or parent domain) → service.
    private static let services = [
        ("zoom.us", "Zoom"),
        ("meet.google.com", "Google Meet"),
        ("teams.microsoft.com", "Microsoft Teams"),
        ("teams.live.com", "Microsoft Teams"),
        ("webex.com", "Webex"),
        // Only the meeting hosts: feishu.cn, larksuite.com and dingtalk.com also serve documents.
        ("meeting.tencent.com", "Tencent Meeting"),
        ("voovmeeting.com", "VooV Meeting"),
        ("vc.feishu.cn", "Feishu"),
        ("vc.larksuite.com", "Lark"),
        ("meeting.dingtalk.com", "DingTalk"),
    ]

    private static func meetingLink(for url: URL) -> MeetingLink? {
        guard url.scheme?.lowercased() == "https", let host = url.host()?.lowercased() else { return nil }
        guard url.user() == nil, url.password() == nil, url.port == nil || url.port == 443 else { return nil }
        guard let service = services.first(where: { host == $0.0 || host.hasSuffix("." + $0.0) }) else { return nil }
        return MeetingLink(serviceName: service.1, url: url)
    }

    private static func links(in text: String?) -> [URL] {
        guard let text, let detector = try? NSDataDetector(types: NSTextCheckingResult.CheckingType.link.rawValue)
        else { return [] }
        return detector.matches(in: text, range: NSRange(text.startIndex..., in: text)).compactMap { match in
            guard let url = match.url, let range = Range(match.range, in: text), isASCIIHost(text[range]) else { return nil }
            return url
        }
    }

    /// Whether the host of a link as written in the text is ASCII. `URL` maps a full-width host onto its ASCII form
    /// (IDNA), so only the original text shows it; a non-ASCII host that maps elsewhere becomes punycode, which no
    /// allowlisted host matches.
    private static func isASCIIHost(_ link: Substring) -> Bool {
        let afterScheme = link.range(of: "://").map { link[$0.upperBound...] } ?? link
        return afterScheme.prefix { !"/?#".contains($0) }.unicodeScalars.allSatisfy(\.isASCII)
    }
}
