import EchoCore
import Foundation
import Testing

/// Guards browser-call detection from window titles: titles are untrusted, a loose match only labels the meeting,
/// and only a strict match may start an "Always record" recording.
struct MeetingTitleTests {
    @Test(arguments: [
        // A Meet call tab with its meeting code, at the title start: both.
        ("Meet – abc-defg-hij - Google Chrome", WebMeetingService.meet, WebMeetingService.meet),
        ("Meet - abc-defg-hij", .meet, .meet),
        // The Meet landing page: a label, never a recording.
        ("Google Meet - Google Chrome", .meet, nil),
        // A meeting-code look-alike not right after a leading "Meet", or not lowercase, is no call.
        ("Meet me - the-best-way to plan", .meet, nil),
        ("Meet - ABC-DEFG-HIJ", .meet, nil),
        ("foo Meet abc-defg-hij", .meet, nil),
        // Words that only contain a service name are not a match.
        ("Meeting notes", nil, nil),
        ("zoomed in", nil, nil),
        // Teams needs a "Meeting" or "Call" segment right before "| Microsoft Teams" for the strict path.
        ("Microsoft Teams", .teams, nil),
        ("Meeting | Microsoft Teams", .teams, .teams),
        ("Meeting with Alex | Microsoft Teams", .teams, .teams),
        ("Calendar | Microsoft Teams", .teams, nil),
        ("Calls | Microsoft Teams", .teams, nil),
        // "Microsoft Teams" must end the title or come before a separator, as a browser adds its own name.
        ("Meeting with Alex | Microsoft Teams - Google Chrome", .teams, .teams),
        ("Meeting notes | Microsoft Teams Blog", .teams, nil),
        // Pages that only mention a Teams meeting or call (a search, a mail invite) are no call.
        ("Microsoft Teams call quality tips - Google Search", .teams, nil),
        ("Fwd: Microsoft Teams meeting invite - Gmail", .teams, nil),
        // Zoom: the meeting window, or a join link, at the title start.
        ("Zoom Meeting", .zoom, .zoom),
        ("Zoom Meeting - Google Chrome", .zoom, .zoom),
        ("https://us02web.zoom.us/j/123", .zoom, .zoom),
        ("https://us02web.zoom.us/j/123 - Google Chrome", .zoom, .zoom),
        // Pages that only mention a Zoom meeting, or a join link later in the title, are no call.
        ("how to start a zoom meeting - Google Search", .zoom, nil),
        ("Zoom meeting tips", .zoom, nil),
        ("Zoom Meetings", .zoom, nil),
        ("Zoom Meeting Tips - YouTube", .zoom, nil),
        ("Zoom Webinar pricing - Google Search", .zoom, nil),
        ("Notes https://zoom.us/j/1", .zoom, nil),
        // A join path on another host is not a Zoom link, nor is a Zoom host in the user info or the fragment.
        ("https://evil.com/zoom.us/j/1", .zoom, nil),
        ("https://zoom.us@evil.com/j/1", .zoom, nil),
        ("https://evil.com#@zoom.us/j/1", .zoom, nil),
        // A join link with user info or a non-default port is refused.
        ("user@zoom.us/j/1", .zoom, nil),
        ("zoom.us:8443/j/1", .zoom, nil),
        // A bare host (a browser showing the URL as the title) reads as https; plain http is refused, leaving
        // only the loose word.
        ("us02web.zoom.us/j/123 - Google Chrome", .zoom, .zoom),
        ("http://zoom.us/j/1", .zoom, nil),
        // Only the first meeting link counts: a Meet link ahead of a Zoom join link.
        ("https://meet.google.com/landing https://zoom.us/j/1", .meet, nil),
        // An allowlisted link of another service (Webex) is no web meeting service.
        ("https://acme.webex.com/join/bob", nil, nil),
    ] as [(String, WebMeetingService?, WebMeetingService?)])
    func service(title: String, loose: WebMeetingService?, strict: WebMeetingService?) {
        #expect(MeetingTitle.service(forTitle: title) == loose)
        #expect(MeetingTitle.strictService(forTitle: title) == strict)
    }

    /// Only the first 300 characters are read: a service name past the cap is ignored.
    @Test func longTitleIsCapped() {
        let padding = String(repeating: "a ", count: 500)
        #expect(MeetingTitle.service(forTitle: "Zoom Meeting " + padding) == .zoom)
        #expect(MeetingTitle.service(forTitle: padding + "Zoom Meeting") == nil)
        #expect(MeetingTitle.strictService(forTitle: padding + "Zoom Meeting") == nil)
    }

    /// A call page is read only on its service's own https hosts: whole hosts, or dot-boundary subdomains of zoom.us.
    @Test(arguments: [
        ("https://meet.google.com/abc-defg-hij", WebMeetingService.meet, true),
        ("https://MEET.google.com/abc-defg-hij", .meet, true),
        ("https://teams.microsoft.com/v2/", .teams, true),
        ("https://teams.live.com/v2/", .teams, true),
        ("https://teams.cloud.microsoft/", .teams, true),
        ("https://zoom.us/wc/123/join", .zoom, true),
        ("https://app.zoom.us/wc/123/join", .zoom, true),
        ("https://us02web.zoom.us/wc/123/join", .zoom, true),
        // Look-alike hosts: a suffix past the allowed host, or no dot boundary.
        ("https://meet.google.com.evil.com/abc-defg-hij", .meet, false),
        ("https://evilzoom.us/wc/123/join", .zoom, false),
        ("https://evil.com/meet.google.com", .meet, false),
        ("https://meet.google.com@evil.com/", .meet, false),
        ("https://sub.meet.google.com/", .meet, false),
        ("https://teams.microsoft.com.evil.com/", .teams, false),
        // Another service's host.
        ("https://zoom.us/wc/123/join", .meet, false),
        // Plain http, or another scheme.
        ("http://meet.google.com/abc-defg-hij", .meet, false),
        ("http://app.zoom.us/wc/123/join", .zoom, false),
        ("file:///meet.google.com", .meet, false),
    ] as [(String, WebMeetingService, Bool)])
    func callPage(url: String, service: WebMeetingService, allowed: Bool) {
        #expect(service.isCallPage(URL(string: url)) == allowed)
    }

    /// A web area without a URL is never read.
    @Test func callPageNeedsURL() {
        for service in WebMeetingService.allCases {
            #expect(!service.isCallPage(nil))
        }
    }
}
