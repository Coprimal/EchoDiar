namespace EchoDiar.Core;

/// <summary>
/// Swift <c>NetworkPolicy</c>: Offline mode, one process-wide switch plus a pure host check that every HTTP / WebSocket
/// request point runs before it connects. Offline, only loopback hosts pass (<c>localhost</c>, 127.0.0.0/8, <c>::1</c>),
/// so local servers such as Ollama keep working while nothing leaves the machine.
/// </summary>
public static class NetworkPolicy
{
    private static bool _offline;

    /// <summary>
    /// Whether Offline mode is on, process-wide. Request points read it; tests call <see cref="Allows"/> instead.
    /// </summary>
    public static bool Offline
    {
        get => Volatile.Read(ref _offline);
        set => Volatile.Write(ref _offline, value);
    }

    /// <summary>
    /// Whether a request to <paramref name="uri"/> may go out. Online, every URI may. Offline, only an exact loopback host
    /// may: <c>localhost</c>, a dotted-decimal IPv4 address in 127.0.0.0/8 or <c>::1</c>. Never a suffix or prefix match
    /// (<c>localhost.evil.com</c> is refused), and a relative URI or one without a host is refused.
    /// <para>
    /// <see cref="Uri.Host"/> (like <c>IdnHost</c> and <c>Authority</c>) is normalised: <c>127.1</c>, <c>0177.0.0.1</c>,
    /// <c>0x7f.0.0.1</c> and <c>2130706433</c> all read <c>127.0.0.1</c>. So the host is allowed only when it passes the
    /// check and the host as written in <see cref="Uri.OriginalString"/> is that same text, which refuses every form
    /// <c>Uri</c> rewrote, as the Swift check does. A URI combined from a base (<c>new Uri(base, "chat")</c>) carries the
    /// base's normalised host in its <c>OriginalString</c>; that host is still loopback.
    /// </para>
    /// </summary>
    public static bool Allows(Uri uri, bool offline)
    {
        if (!offline) return true;
        if (!uri.IsAbsoluteUri) return false;
        var host = uri.Host.ToLowerInvariant();
        if (host.Length == 0) return false;
        if (host != "localhost" && host != "[::1]" && !IsLoopbackIPv4(host)) return false;
        return string.Equals(WrittenHost(uri.OriginalString), host, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Exactly four decimal parts, each 0-255 without a sign or leading zero, the first 127. Stricter than the system
    /// resolver on purpose: shorthand (<c>127.1</c>) and octal-looking (<c>0127.0.0.1</c>) forms are refused.
    /// </summary>
    private static bool IsLoopbackIPv4(string host)
    {
        var parts = host.Split('.');
        if (parts.Length != 4) return false;
        foreach (var part in parts)
        {
            if (part.Length is < 1 or > 3 || !part.All(char.IsAsciiDigit) || (part.Length > 1 && part[0] == '0')
                || int.Parse(part) > 255)
                return false;
        }
        return parts[0] == "127";
    }

    /// <summary>
    /// The host as written: after <c>://</c>, up to the first <c>/ \ ? #</c>, without the user info and the port (an IPv6
    /// host keeps its brackets). Null when the text has no <c>://</c>; any other surprise yields text that does not
    /// match <see cref="Uri.Host"/>, so it can only refuse, never allow.
    /// </summary>
    private static string? WrittenHost(string text)
    {
        text = text.Trim();
        var start = text.IndexOf("://", StringComparison.Ordinal);
        if (start < 0) return null;
        var authority = text[(start + 3)..];
        var end = authority.IndexOfAny(['/', '\\', '?', '#']);
        if (end >= 0) authority = authority[..end];
        authority = authority[(authority.LastIndexOf('@') + 1)..];
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']');
            return close < 0 ? null : authority[..(close + 1)];
        }
        var colon = authority.LastIndexOf(':');
        return colon < 0 ? authority : authority[..colon];
    }
}

/// <summary>
/// A request to <see cref="Host"/> was refused because Offline mode is on. For egress without a URI (a CLI provider, a
/// system asset download), <see cref="Host"/> names what was refused instead.
/// </summary>
public sealed class NetworkPolicyException(string host)
    : Exception($"Offline mode is on: EchoDiar did not connect to {host}.")
{
    public string Host { get; } = host;
}
