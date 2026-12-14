using System.Text;
using System.Text.Json;

namespace EchoDiar.Linux.Core.Shell;

/// <summary>A request the app sends to the shell helper.</summary>
public enum ShellHelperMethod
{
    ListWindows,
    GetPointer,
}

/// <summary>A mouse button in a <see cref="ShellButtonPressed"/> event.</summary>
public enum ShellButton
{
    Left,
    Right,
    Middle,
}

/// <summary>How a window talks to the shell.</summary>
public enum ShellClient
{
    Wayland,
    X11,
}

/// <summary>An error line's code; <c>Unknown</c> for a code this app does not know yet.</summary>
public enum ShellHelperError
{
    Unknown,
    AccessDenied,
    BadRequest,
    UnknownMethod,
    Failed,
}

/// <summary>A window's frame, in logical pixels.</summary>
public readonly record struct ShellRect(int X, int Y, int Width, int Height);

/// <summary>A window as the helper describes it. <paramref name="Title"/> and <paramref name="WmClass"/> are sanitized
/// (no control characters, at most <see cref="ShellHelperContract.MaxTitleLength"/> chars; empty when the window has
/// none). <paramref name="Pid"/> is 0 and <paramref name="Monitor"/> -1 when the shell doesn't know them.</summary>
public sealed record ShellWindow(
    ulong Id, string Title, string WmClass, int Pid, ShellRect Rect, int Monitor, ShellClient Client, bool Minimized,
    bool Focused);

/// <summary>The pointer in logical pixels and the topmost window under it (null over the desktop or a panel).</summary>
public sealed record ShellPointer(int X, int Y, int Monitor, ShellWindow? Window);

/// <summary>One line from the helper. <c>T</c> values are the helper's CLOCK_MONOTONIC time in microseconds.</summary>
public abstract record ShellHelperMessage;

/// <summary>The first line once the helper accepted the app.</summary>
public sealed record ShellHello(int Version, long T) : ShellHelperMessage;

/// <summary>An error line: <c>AccessDenied</c> (then the helper closes), or a request's error (<paramref name="Id"/>
/// null for <c>BadRequest</c>).</summary>
public sealed record ShellErrorReply(long? Id, ShellHelperError Error) : ShellHelperMessage;

/// <summary>The reply to <see cref="ShellHelperMethod.ListWindows"/>.</summary>
public sealed record ShellWindowsReply(long Id, IReadOnlyList<ShellWindow> Windows, long T) : ShellHelperMessage;

/// <summary>The reply to <see cref="ShellHelperMethod.GetPointer"/>.</summary>
public sealed record ShellPointerReply(long Id, ShellPointer Pointer, long T) : ShellHelperMessage;

/// <summary>A button went down anywhere on the desktop; <paramref name="WindowId"/> is the window under it, if any.</summary>
public sealed record ShellButtonPressed(ShellButton Button, int X, int Y, ulong? WindowId, long T) : ShellHelperMessage;

/// <summary>A normal or dialog window moved, was resized, or was minimized or restored.</summary>
public sealed record ShellWindowGeometryChanged(ShellWindow Window, long T) : ShellHelperMessage;

/// <summary>A normal or dialog window was closed (unmanaged); <paramref name="WindowId"/> is its <see cref="ShellWindow.Id"/>.</summary>
public sealed record ShellWindowClosed(ulong WindowId, long T) : ShellHelperMessage;

/// <summary>A line that is not one of the above: malformed, oversize, or of a shape this app does not know.</summary>
public sealed record ShellParseFailure(string Reason) : ShellHelperMessage;

/// <summary>
/// The app's side of the GNOME Shell helper's unix-socket protocol (header of
/// linux/gnome-extension/echodiar-helper@coprimal.dev/extension.js): one JSON object per line. Every line is untrusted
/// input: <see cref="Parse"/> never throws, and window titles come out sanitized.
/// </summary>
public static class ShellHelperContract
{
    /// <summary>The protocol version this app speaks (the hello's <c>version</c>).</summary>
    public const int ProtocolVersion = 1;

    /// <summary>The longest line accepted, in UTF-8 bytes without its newline. The reader must stop buffering a line at
    /// this size; <see cref="Parse"/> rejects a longer one.</summary>
    public const int MaxLineBytes = 1 << 20;

    /// <summary>Titles and WM classes are cut to this many UTF-16 chars.</summary>
    public const int MaxTitleLength = 256;

    /// <summary>
    /// Whether the socket's server is gnome-shell: the server's <c>SO_PEERCRED</c> pid equals the pid owning
    /// <c>org.gnome.Shell</c> on the session bus (<c>GetConnectionUnixProcessID</c>). A pid of 0 or less (a lookup that
    /// failed) never matches.
    /// </summary>
    public static bool IsTrustedServer(long socketPeerPid, long shellOwnerPid) =>
        socketPeerPid > 0 && socketPeerPid == shellOwnerPid;

    /// <summary>The request line for <paramref name="method"/>, newline included.</summary>
    public static string Request(long id, ShellHelperMethod method) =>
        $"{{\"id\":{id},\"method\":\"{method}\"}}\n";

    /// <summary>Parses one line (UTF-8, with or without its newline). Never throws: anything unexpected is a
    /// <see cref="ShellParseFailure"/>. Unknown fields are ignored.</summary>
    public static ShellHelperMessage Parse(ReadOnlyMemory<byte> line)
    {
        if (line.Length > MaxLineBytes) return new ShellParseFailure("line too long");
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new ShellParseFailure("not an object");
            return ParseObject(root) ?? new ShellParseFailure("unexpected shape");
        }
        catch (Exception e) // JsonException, or a wrong-kind read: a bad line must never end the reader loop
        {
            return new ShellParseFailure(e.GetType().Name);
        }
    }

    private static ShellHelperMessage? ParseObject(JsonElement o)
    {
        if (o.TryGetProperty("signal", out var signal))
            return signal.ValueKind == JsonValueKind.String ? ParseSignal(signal.GetString(), o) : null;
        if (o.TryGetProperty("hello", out var hello))
            return hello.ValueKind == JsonValueKind.String && Int(o, "version") is { } version && Long(o, "t") is { } t
                ? new ShellHello(version, t)
                : null;
        if (o.TryGetProperty("error", out var error))
            return error.ValueKind == JsonValueKind.String && OptionalId(o, out var errorId)
                ? new ShellErrorReply(errorId, ErrorCode(error.GetString()))
                : null;
        if (o.TryGetProperty("result", out var result) && Long(o, "id") is { } id && Long(o, "t") is { } replyT)
        {
            return result.ValueKind switch
            {
                JsonValueKind.Array => Windows(result) is { } windows ? new ShellWindowsReply(id, windows, replyT) : null,
                JsonValueKind.Object => Pointer(result) is { } pointer ? new ShellPointerReply(id, pointer, replyT) : null,
                _ => null,
            };
        }
        return null;
    }

    private static ShellHelperMessage? ParseSignal(string? signal, JsonElement o)
    {
        if (Long(o, "t") is not { } t) return null;
        switch (signal)
        {
            case "ButtonPressed":
                if (Button(o) is not { } button || Int(o, "x") is not { } x || Int(o, "y") is not { } y) return null;
                if (!o.TryGetProperty("window", out var w)) return null;
                ulong? windowId = null;
                if (w.ValueKind != JsonValueKind.Null)
                {
                    if (w.ValueKind != JsonValueKind.Number || !w.TryGetUInt64(out var value)) return null;
                    windowId = value;
                }
                return new ShellButtonPressed(button, x, y, windowId, t);
            case "WindowGeometryChanged":
                return o.TryGetProperty("window", out var window) && Window(window) is { } changed
                    ? new ShellWindowGeometryChanged(changed, t)
                    : null;
            case "WindowClosed":
                return o.TryGetProperty("window", out var closed) && closed.ValueKind == JsonValueKind.Number
                    && closed.TryGetUInt64(out var closedId)
                    ? new ShellWindowClosed(closedId, t)
                    : null;
            default:
                return null;
        }
    }

    private static ShellButton? Button(JsonElement o) =>
        o.TryGetProperty("button", out var b) && b.ValueKind == JsonValueKind.String
            ? b.GetString() switch
            {
                "left" => ShellButton.Left,
                "right" => ShellButton.Right,
                "middle" => ShellButton.Middle,
                _ => null,
            }
            : null;

    private static ShellHelperError ErrorCode(string? code) => code switch
    {
        "AccessDenied" => ShellHelperError.AccessDenied,
        "BadRequest" => ShellHelperError.BadRequest,
        "UnknownMethod" => ShellHelperError.UnknownMethod,
        "Failed" => ShellHelperError.Failed,
        _ => ShellHelperError.Unknown,
    };

    // An error's id: a number, or null / missing (AccessDenied, BadRequest).
    private static bool OptionalId(JsonElement o, out long? id)
    {
        id = null;
        if (!o.TryGetProperty("id", out var e) || e.ValueKind == JsonValueKind.Null) return true;
        if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt64(out var value)) return false;
        id = value;
        return true;
    }

    private static List<ShellWindow>? Windows(JsonElement array)
    {
        var windows = new List<ShellWindow>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            if (Window(item) is not { } window) return null;
            windows.Add(window);
        }
        return windows;
    }

    private static ShellPointer? Pointer(JsonElement o)
    {
        if (Int(o, "x") is not { } x || Int(o, "y") is not { } y || Int(o, "monitor") is not { } monitor) return null;
        if (!o.TryGetProperty("window", out var w)) return null;
        if (w.ValueKind == JsonValueKind.Null) return new ShellPointer(x, y, monitor, null);
        return Window(w) is { } window ? new ShellPointer(x, y, monitor, window) : null;
    }

    private static ShellWindow? Window(JsonElement o)
    {
        if (o.ValueKind != JsonValueKind.Object) return null;
        if (!o.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number
            || !idElement.TryGetUInt64(out var id)) return null;
        if (Text(o, "title") is not { } title || Text(o, "wmClass") is not { } wmClass) return null;
        if (Int(o, "pid") is not { } pid || Int(o, "monitor") is not { } monitor || Rect(o) is not { } rect) return null;
        if (Bool(o, "minimized") is not { } minimized || Bool(o, "focused") is not { } focused) return null;
        ShellClient? client = o.TryGetProperty("client", out var c) && c.ValueKind == JsonValueKind.String
            ? c.GetString() switch
            {
                "wayland" => ShellClient.Wayland,
                "x11" => ShellClient.X11,
                _ => null,
            }
            : null;
        return client is { } kind ? new ShellWindow(id, title, wmClass, pid, rect, monitor, kind, minimized, focused) : null;
    }

    private static ShellRect? Rect(JsonElement o)
    {
        if (!o.TryGetProperty("rect", out var r) || r.ValueKind != JsonValueKind.Array || r.GetArrayLength() != 4)
            return null;
        Span<int> v = stackalloc int[4];
        for (var i = 0; i < 4; i++)
        {
            if (r[i].ValueKind != JsonValueKind.Number || !r[i].TryGetInt32(out v[i])) return null;
        }
        return new ShellRect(v[0], v[1], v[2], v[3]);
    }

    private static int? Int(JsonElement o, string name) =>
        o.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var v) ? v : null;

    private static long? Long(JsonElement o, string name) =>
        o.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var v) ? v : null;

    private static bool? Bool(JsonElement o, string name) =>
        o.TryGetProperty(name, out var e) && e.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? e.GetBoolean()
            : null;

    // A window's title or WM class: sanitized, "" for null (a window without one). Not a string: null (a bad line).
    private static string? Text(JsonElement o, string name)
    {
        if (!o.TryGetProperty(name, out var e)) return null;
        if (e.ValueKind == JsonValueKind.Null) return "";
        if (e.ValueKind != JsonValueKind.String) return null;
        string? raw;
        try
        {
            raw = e.GetString();
        }
        catch (InvalidOperationException)
        {
            return ""; // not valid UTF-16 (a lone surrogate escape): drop it, keep the rest of the line
        }
        return Sanitize(raw);
    }

    // Strips control characters and the line/paragraph separators (which char.IsControl misses), then caps the length
    // without cutting a surrogate pair. Stripping first: control characters never push real text past the cap.
    private static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, MaxTitleLength));
        foreach (var ch in text)
        {
            if (char.IsControl(ch) || ch is '\u2028' or '\u2029') continue;
            sb.Append(ch);
            if (sb.Length == MaxTitleLength) break;
        }
        if (sb.Length > 0 && char.IsHighSurrogate(sb[^1])) sb.Length--;
        return sb.ToString();
    }
}
