namespace EchoDiar.Core;

/// <summary>
/// A route of the <c>echodiar://</c> URL scheme (macOS <c>AppURL</c>, the same rules). Any web page or app can open such
/// a URL, so only these exact forms route:
/// <list type="bullet">
/// <item><c>echodiar://record/start</c>, <c>echodiar://record/stop</c>, <c>echodiar://record/toggle</c>: no query, no fragment.</item>
/// <item><c>echodiar://open?id=&lt;uuid&gt;</c>: exactly one query item, <c>id</c>, holding a UUID in its 36-character
/// form (any case); no path, or the path <c>/</c> alone (<c>echodiar://open/?id=&lt;uuid&gt;</c>: Windows protocol
/// activation canonicalizes an empty path to <c>/</c>, so both apps take that form too), no fragment.</item>
/// </list>
/// The scheme is matched case-insensitively (RFC 3986); the host and path are compared exactly, as written
/// (percent-encoded, case-sensitive). No user, password or port (an empty port, <c>record:</c>, is none, as on macOS).
/// Anything else is null. Whether a recording route may act is the caller's decision
/// (<see cref="Settings.AppSettings.UrlRecordingCommandsEnabled"/>).
/// </summary>
public abstract record AppUrl
{
    private AppUrl() { }

    public sealed record StartRecording : AppUrl;
    public sealed record StopRecording : AppUrl;
    public sealed record ToggleRecording : AppUrl;
    public sealed record Open(Guid Id) : AppUrl;

    /// <summary>
    /// The route of <paramref name="url"/>, the URL string as received. Parsed by hand (RFC 3986 components), not with
    /// <see cref="Uri"/>, which lowercases the host and normalizes the path.
    /// </summary>
    public static AppUrl? Parse(string url)
    {
        var colon = url.IndexOf(':');
        if (colon < 1 || !IsScheme(url[..colon]) || !url[..colon].Equals("echodiar", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = url[(colon + 1)..];
        // A fragment, even an empty one, never routes.
        if (rest.Contains('#') || !rest.StartsWith("//", StringComparison.Ordinal)) return null;
        rest = rest[2..];
        var question = rest.IndexOf('?');
        var query = question < 0 ? null : rest[(question + 1)..];
        var beforeQuery = question < 0 ? rest : rest[..question];
        var slash = beforeQuery.IndexOf('/');
        var authority = slash < 0 ? beforeQuery : beforeQuery[..slash];
        var path = slash < 0 ? "" : beforeQuery[slash..];
        switch (Host(authority))
        {
            case "record" when query is null:
                return path switch
                {
                    "/start" => new StartRecording(),
                    "/stop" => new StopRecording(),
                    "/toggle" => new ToggleRecording(),
                    _ => null,
                };
            case "open" when (path is "" or "/") && query is not null:
                var items = query.Split('&');
                if (items.Length != 1 || !items[0].StartsWith("id=", StringComparison.Ordinal)) return null;
                return ParseUuid(items[0][3..]) is { } id ? new Open(id) : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// A UUID in its 36-character form, any case: hex digits with hyphens at 8, 13, 18 and 23, as Swift's
    /// <c>UUID(uuidString:)</c> takes it (checked here, as <see cref="Guid.TryParseExact(string, string, out Guid)"/>
    /// also takes a <c>+</c> at the start of a group).
    /// </summary>
    internal static Guid? ParseUuid(string text)
    {
        if (text.Length != 36) return null;
        for (var i = 0; i < text.Length; i++)
        {
            var valid = i is 8 or 13 or 18 or 23 ? text[i] == '-' : char.IsAsciiHexDigit(text[i]);
            if (!valid) return null;
        }
        return Guid.TryParseExact(text, "D", out var id) ? id : null;
    }

    /// <summary>ALPHA *( ALPHA / DIGIT / "+" / "-" / "." ).</summary>
    private static bool IsScheme(string scheme) =>
        char.IsAsciiLetter(scheme[0]) && scheme.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.');

    /// <summary>
    /// The host of <paramref name="authority"/> as written; null with a user or password (any <c>@</c>) or a port. A
    /// colon followed by nothing is no port (as on macOS); one followed by anything else is refused.
    /// </summary>
    private static string? Host(string authority)
    {
        if (authority.Contains('@')) return null;
        var colon = authority.LastIndexOf(':');
        if (colon < 0 || authority.LastIndexOf(']') > colon) return authority;
        return colon == authority.Length - 1 ? authority[..colon] : null;
    }
}
