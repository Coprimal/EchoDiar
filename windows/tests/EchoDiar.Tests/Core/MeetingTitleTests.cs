using EchoDiar.Core;

namespace EchoDiar.Tests.Core;

// Port of macOS MeetingTitleTests: guards browser-call detection from window titles. Titles are untrusted, a loose
// match only labels the meeting, and only a strict match may start an "Always record" recording.
public sealed class MeetingTitleTests
{
    [Theory]
    // A Meet call tab with its meeting code, at the title start: both.
    [InlineData("Meet – abc-defg-hij - Google Chrome", WebMeetingService.Meet, WebMeetingService.Meet)]
    [InlineData("Meet - abc-defg-hij", WebMeetingService.Meet, WebMeetingService.Meet)]
    // The Meet landing page: a label, never a recording.
    [InlineData("Google Meet - Google Chrome", WebMeetingService.Meet, null)]
    // A meeting-code look-alike not right after a leading "Meet", or not lowercase, is no call.
    [InlineData("Meet me - the-best-way to plan", WebMeetingService.Meet, null)]
    [InlineData("Meet - ABC-DEFG-HIJ", WebMeetingService.Meet, null)]
    [InlineData("foo Meet abc-defg-hij", WebMeetingService.Meet, null)]
    // Words that only contain a service name are not a match.
    [InlineData("Meeting notes", null, null)]
    [InlineData("zoomed in", null, null)]
    // Teams needs a "Meeting" or "Call" segment right before "| Microsoft Teams" for the strict path.
    [InlineData("Microsoft Teams", WebMeetingService.Teams, null)]
    [InlineData("Meeting | Microsoft Teams", WebMeetingService.Teams, WebMeetingService.Teams)]
    [InlineData("Meeting with Alex | Microsoft Teams", WebMeetingService.Teams, WebMeetingService.Teams)]
    [InlineData("Calendar | Microsoft Teams", WebMeetingService.Teams, null)]
    [InlineData("Calls | Microsoft Teams", WebMeetingService.Teams, null)]
    // "Microsoft Teams" must end the title or come before a separator, as a browser adds its own name.
    [InlineData("Meeting with Alex | Microsoft Teams - Google Chrome", WebMeetingService.Teams, WebMeetingService.Teams)]
    [InlineData("Meeting notes | Microsoft Teams Blog", WebMeetingService.Teams, null)]
    // Pages that only mention a Teams meeting or call (a search, a mail invite) are no call.
    [InlineData("Microsoft Teams call quality tips - Google Search", WebMeetingService.Teams, null)]
    [InlineData("Fwd: Microsoft Teams meeting invite - Gmail", WebMeetingService.Teams, null)]
    // Zoom: the meeting window, or a join link, at the title start.
    [InlineData("Zoom Meeting", WebMeetingService.Zoom, WebMeetingService.Zoom)]
    [InlineData("Zoom Meeting - Google Chrome", WebMeetingService.Zoom, WebMeetingService.Zoom)]
    [InlineData("https://us02web.zoom.us/j/123", WebMeetingService.Zoom, WebMeetingService.Zoom)]
    [InlineData("https://us02web.zoom.us/j/123 - Google Chrome", WebMeetingService.Zoom, WebMeetingService.Zoom)]
    // Pages that only mention a Zoom meeting, or a join link later in the title, are no call.
    [InlineData("how to start a zoom meeting - Google Search", WebMeetingService.Zoom, null)]
    [InlineData("Zoom meeting tips", WebMeetingService.Zoom, null)]
    [InlineData("Zoom Meetings", WebMeetingService.Zoom, null)]
    [InlineData("Zoom Meeting Tips - YouTube", WebMeetingService.Zoom, null)]
    [InlineData("Zoom Webinar pricing - Google Search", WebMeetingService.Zoom, null)]
    [InlineData("Notes https://zoom.us/j/1", WebMeetingService.Zoom, null)]
    // A join path on another host is not a Zoom link, nor is a Zoom host in the user info or the fragment.
    [InlineData("https://evil.com/zoom.us/j/1", WebMeetingService.Zoom, null)]
    [InlineData("https://zoom.us@evil.com/j/1", WebMeetingService.Zoom, null)]
    [InlineData("https://evil.com#@zoom.us/j/1", WebMeetingService.Zoom, null)]
    // A join link with user info or a non-default port is refused.
    [InlineData("user@zoom.us/j/1", WebMeetingService.Zoom, null)]
    [InlineData("zoom.us:8443/j/1", WebMeetingService.Zoom, null)]
    // A bare host (a browser showing the URL as the title) reads as https; plain http is refused, leaving
    // only the loose word.
    [InlineData("us02web.zoom.us/j/123 - Google Chrome", WebMeetingService.Zoom, WebMeetingService.Zoom)]
    [InlineData("http://zoom.us/j/1", WebMeetingService.Zoom, null)]
    // Only the first meeting link counts: a Meet link ahead of a Zoom join link.
    [InlineData("https://meet.google.com/landing https://zoom.us/j/1", WebMeetingService.Meet, null)]
    // An allowlisted link of another service (Webex) is no web meeting service.
    [InlineData("https://acme.webex.com/join/bob", null, null)]
    public void Service(string title, WebMeetingService? loose, WebMeetingService? strict)
    {
        Assert.Equal(loose, MeetingTitle.Service(title));
        Assert.Equal(strict, MeetingTitle.StrictService(title));
    }

    // Only the first 300 characters are read: a service name past the cap is ignored.
    [Fact]
    public void LongTitleIsCapped()
    {
        var padding = string.Concat(Enumerable.Repeat("a ", 500));

        Assert.Equal(WebMeetingService.Zoom, MeetingTitle.Service("Zoom Meeting " + padding));
        Assert.Null(MeetingTitle.Service(padding + "Zoom Meeting"));
        Assert.Null(MeetingTitle.StrictService(padding + "Zoom Meeting"));
    }
}
