using System.Globalization;
using System.Text.RegularExpressions;
using EchoDiar.Core.Calendar;

namespace EchoDiar.Core;

/// <summary>A web meeting service a browser tab can be in.</summary>
public enum WebMeetingService { Meet, Teams, Zoom }

public static class WebMeetingServiceExtensions
{
    /// <summary>Brand name, not localized.</summary>
    public static string DisplayName(this WebMeetingService service) => service switch
    {
        WebMeetingService.Meet => "Google Meet",
        WebMeetingService.Teams => "Microsoft Teams",
        WebMeetingService.Zoom => "Zoom",
        _ => throw new ArgumentOutOfRangeException(nameof(service), service, null),
    };

    /// <summary>Key in <c>perAppBehavior</c>, beside the apps' exe names.</summary>
    public static string SettingsKey(this WebMeetingService service) =>
        "web:" + service.ToString().ToLowerInvariant();
}

/// <summary>Matches a browser's focused window title against web meeting services (port of Swift
/// <c>MeetingTitle</c>). Titles are untrusted: they are only matched, and only the first <see cref="MaxLength"/>
/// characters (text elements) are read.</summary>
public static partial class MeetingTitle
{
    /// <summary>Characters read from a title; the rest is ignored.</summary>
    internal const int MaxLength = 300;

    /// <summary>Loose match, only to label a detected meeting: the strict match, else an allowlisted https meeting
    /// link, else the leftmost whole word "meet", "teams" or "zoom".</summary>
    public static WebMeetingService? Service(string title)
    {
        title = Capped(title);
        if ((Strict(title) ?? Link(title)) is { } service) return service;
        var word = ServiceWord().Match(title);
        if (!word.Success) return null;
        return word.Value.ToLowerInvariant() switch
        {
            "meet" => WebMeetingService.Meet,
            "teams" => WebMeetingService.Teams,
            "zoom" => WebMeetingService.Zoom,
            _ => null,
        };
    }

    /// <summary>Strict match, the only one that may start an "Always record" recording. It models the call tab's own
    /// title shape, from the title start (after leading whitespace), so a page that only mentions a meeting (a search,
    /// a mail invite) never matches: a Meet call with its meeting code, a Teams meeting or call, a Zoom meeting or
    /// webinar window, or a Zoom join link. Case-sensitive, as the services write their titles.</summary>
    public static WebMeetingService? StrictService(string title) => Strict(Capped(title));

    private static WebMeetingService? Strict(string title)
    {
        title = title.TrimStart();
        if (MeetCall().IsMatch(title)) return WebMeetingService.Meet;
        if (TeamsCall().IsMatch(title)) return WebMeetingService.Teams;
        if (ZoomWindow().IsMatch(title) || StartsWithZoomJoinLink(title)) return WebMeetingService.Zoom;
        return null;
    }

    /// <summary>The title's first whitespace-separated token is a Zoom join link (path "/j/" or "/wc/"), as a browser
    /// shows a page's URL when it has no title. A token without a scheme reads as https (browsers hide it); the host
    /// goes through <see cref="MeetingLink"/>'s https allow-list, so plain http, a host in the user info or the
    /// fragment is refused.</summary>
    private static bool StartsWithZoomJoinLink(string title)
    {
        var end = 0;
        while (end < title.Length && !char.IsWhiteSpace(title[end])) end++;
        var token = title[..end];
        if (!token.Contains("://", StringComparison.Ordinal)) token = "https://" + token;
        if (!Uri.TryCreate(token, UriKind.Absolute, out var url)
            || MeetingLink.Find(url, null, null, null) is not { ServiceName: "Zoom" } link) return false;
        var path = Uri.UnescapeDataString(link.Url.AbsolutePath);
        return path.StartsWith("/j/", StringComparison.Ordinal) || path.StartsWith("/wc/", StringComparison.Ordinal);
    }

    private static string Capped(string title)
    {
        if (title.Length <= MaxLength) return title;
        var info = new StringInfo(title);
        return info.LengthInTextElements <= MaxLength ? title : info.SubstringByTextElements(0, MaxLength);
    }

    private const string TrimStart = "([{'";
    private const string TrimEnd = ".,;:!?)]}'";

    /// <summary>The first allowlisted meeting link in the title, through <see cref="MeetingLink"/>'s https host
    /// allow-list (Webex has no web service); only labels a meeting. macOS finds links with NSDataDetector; Windows
    /// reads whole whitespace-separated tokens instead: a token with a scheme is taken as is, a bare host as https,
    /// and a host is never matched inside a token, so a link glued to other text is refused.</summary>
    private static WebMeetingService? Link(string title)
    {
        foreach (Match match in Token().Matches(title))
        {
            var token = match.Value.TrimStart(TrimStart.ToCharArray()).TrimEnd(TrimEnd.ToCharArray());
            if (token.Length == 0) continue;
            if (!token.Contains("://", StringComparison.Ordinal)) token = "https://" + token;
            if (!Uri.TryCreate(token, UriKind.Absolute, out var url)) continue;
            if (MeetingLink.Find(url, null, null, null) is not { } link) continue;
            return link.ServiceName switch
            {
                "Google Meet" => WebMeetingService.Meet,
                "Microsoft Teams" => WebMeetingService.Teams,
                "Zoom" => WebMeetingService.Zoom,
                _ => null,
            };
        }
        return null;
    }

    /// <summary>Google Meet's call tab, "Meet – abc-defg-hij": "Meet", a dash, then the lowercase meeting code.
    /// </summary>
    [GeneratedRegex(@"^Meet\s*[\u2013\u2014-]\s*[a-z]{3}-[a-z]{4}-[a-z]{3}(?![\w-])", RegexOptions.CultureInvariant)]
    private static partial Regex MeetCall();

    /// <summary>Teams on the web in a meeting or call, "Meeting with Alex | Microsoft Teams": a first segment with the
    /// word "Meeting" or "Call", right before "| Microsoft Teams", which ends the title or comes before a separator.
    /// </summary>
    [GeneratedRegex(@"^[^|]*\b(?:Meeting|Call)\b[^|]*\|\s*Microsoft Teams(?:\s+[\u2013\u2014|-]\s|\s*$)",
        RegexOptions.CultureInvariant)]
    private static partial Regex TeamsCall();

    /// <summary>Zoom's web client, "Zoom Meeting" or "Zoom Webinar", which ends the title or comes before a
    /// separator.</summary>
    [GeneratedRegex(@"^Zoom\s+(?:Meeting|Webinar)(?:\s+[\u2013\u2014|-]\s|\s*$)", RegexOptions.CultureInvariant)]
    private static partial Regex ZoomWindow();

    [GeneratedRegex(@"(?i)\b(?:meet|teams|zoom)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ServiceWord();

    [GeneratedRegex(@"[^\s<>""]+", RegexOptions.CultureInvariant)]
    private static partial Regex Token();
}
