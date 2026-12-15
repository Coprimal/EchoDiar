using System.Text.RegularExpressions;

namespace EchoDiar.Core.Calendar;

/// <summary>A video-call link in a calendar event (port of macOS MeetingLink). Event content is untrusted: only
/// <c>https</c> links on allowlisted hosts count, without credentials or a non-default port.</summary>
/// <param name="ServiceName">Brand name, not localized.</param>
public sealed partial record MeetingLink(string ServiceName, Uri Url)
{
    /// <summary>Host (or parent domain) → service.</summary>
    private static readonly (string Host, string Name)[] Services =
    [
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
    ];

    private const string TrailingPunctuation = ".,;:!?)]}'";

    /// <summary>The first allowlisted link in the event URL, then its online meeting link, then its location, then
    /// its notes.</summary>
    public static MeetingLink? Find(Uri? uri, string? onlineMeetingLink, string? location, string? notes)
    {
        IEnumerable<Uri> candidates = new[] { uri, Parse(onlineMeetingLink?.Trim()) }.OfType<Uri>()
            .Concat(Links(location))
            .Concat(Links(notes));
        return candidates.Select(ForUri).FirstOrDefault(link => link is not null);
    }

    private static MeetingLink? ForUri(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps) return null;
        if (url.UserInfo.Length > 0 || !url.IsDefaultPort) return null;
        // Only plain ASCII hosts, compared in their DNS (IdnHost) form, so no Unicode look-alike or IDNA mapping can
        // reach the suffix check.
        if (url.Host.Any(c => c > 127)) return null;
        var host = url.IdnHost.ToLowerInvariant();
        foreach (var (serviceHost, name) in Services)
            if (host == serviceHost || host.EndsWith("." + serviceHost, StringComparison.Ordinal))
                return new MeetingLink(name, url);
        return null;
    }

    private static IEnumerable<Uri> Links(string? text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        foreach (Match match in HttpsUrl().Matches(text))
            if (Parse(match.Value.TrimEnd(TrailingPunctuation.ToCharArray())) is { } url)
                yield return url;
    }

    private static Uri? Parse(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var url) ? url : null;

    /// <summary>An https link up to whitespace, <c>&lt;&gt;"</c> or the first non-ASCII character, so full-width
    /// punctuation or Chinese text right after a link is not part of it (allowlisted hosts are ASCII anyway). Only
    /// the scheme ignores case: a case-insensitive class would also refuse "k", which folds with the Kelvin sign.</summary>
    [GeneratedRegex("""(?i:https)://[^\s<>"\u0080-\uFFFF]+""", RegexOptions.CultureInvariant)]
    private static partial Regex HttpsUrl();
}
