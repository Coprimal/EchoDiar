using System.Globalization;
using System.Text;
using EchoDiar.Core;
using EchoDiar.Core.Diagnostics;

namespace EchoDiar.App.Services;

/// <summary>
/// The <c>echodiar://</c> activations and what came of them, appended to <c>Logs\url.log</c> under the library root, one
/// line per event: <c>&lt;ISO time&gt; received "&lt;redacted URL&gt;" parsed: &lt;route&gt;|rejected</c>, then a line
/// for an outcome that drops the URL (no such conversation, recording commands off, launch failed). Always on, in
/// Release too (unlike <c>StartupTrace</c>). Any web page can open such a URL, so the text is redacted
/// (<see cref="Redactor"/>: no query, fragment or credentials), capped and its control characters escaped; past about
/// 64 KB the file is renamed <c>url.log.1</c> (replacing the older one) and a new one starts. The line is stamped by the
/// caller and written off its thread, in order. Never throws.
/// </summary>
internal static class UrlLog
{
    private const long MaxBytes = 64 * 1024;
    private const int MaxUrlLength = 2048;
    private static readonly Lock Gate = new();

    /// <summary>The previous write: each one runs after it, so the lines keep their order.</summary>
    private static Task _tail = Task.CompletedTask;

    public static string PathIn(string root) => Path.Combine(root, "Logs", "url.log");

    /// <summary>
    /// An activation: <paramref name="text"/> as received (null when it could not be read), written redacted, and its
    /// route, if any.
    /// </summary>
    public static void Received(string root, string? text, AppUrl? url)
    {
        try
        {
            // Redacted before the cap: a cut could split a registered secret so it no longer matches.
            var received = text is null ? "(no URL)" : $"\"{Escape(Redactor.Shared.Redact(text))}\"";
            Write(root, $"received {received} {(url is null ? "rejected" : $"parsed: {Route(url)}")}");
        }
        catch
        {
            // A log line is never worth a failure.
        }
    }

    /// <summary>An outcome of a routed URL, e.g. <c>no conversation &lt;id&gt;</c>.</summary>
    public static void Write(string root, string message)
    {
        try
        {
            var line = string.Create(CultureInfo.InvariantCulture, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
            var path = PathIn(root);
            lock (Gate) _tail = _tail.ContinueWith(_ => Append(path, line), TaskScheduler.Default);
        }
        catch
        {
            // As above.
        }
    }

    public static string Route(AppUrl url) => url switch
    {
        AppUrl.StartRecording => "record/start",
        AppUrl.StopRecording => "record/stop",
        AppUrl.ToggleRecording => "record/toggle",
        AppUrl.Open open => $"open {open.Id}",
        _ => "unknown",
    };

    /// <summary>The text on one line: control characters as <c>\xNN</c>, cut after <see cref="MaxUrlLength"/> characters.</summary>
    private static string Escape(string text)
    {
        var builder = new StringBuilder();
        foreach (var c in text.Length > MaxUrlLength ? text[..MaxUrlLength] : text)
        {
            if (char.IsControl(c)) builder.Append(CultureInfo.InvariantCulture, $"\\x{(int)c:X2}");
            else builder.Append(c);
        }
        if (text.Length > MaxUrlLength) builder.Append(CultureInfo.InvariantCulture, $"... ({text.Length} characters)");
        return builder.ToString();
    }

    private static void Append(string path, string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var file = new FileInfo(path);
            if (file.Exists && file.Length > MaxBytes) File.Move(path, path + ".1", overwrite: true);
            File.AppendAllText(path, line);
        }
        catch
        {
            // As above: the next line tries again.
        }
    }
}
