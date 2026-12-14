using System.Globalization;
using System.Text.RegularExpressions;

namespace EchoDiar.Linux.Core.Media;

/// <summary>
/// ffmpeg's stderr, read line by line with <see cref="Options"/> (each line tagged with its level): the input's
/// <c>Duration</c> line, and the last <see cref="MaxErrorChars"/> characters of the error-level messages, for an
/// exception's message. Bounded, so a file that logs an error per packet cannot grow it. Thread-safe: lines arrive
/// from the process's reader thread.
/// </summary>
public sealed partial class FfmpegLog
{
    public const int MaxErrorChars = 4096;

    /// <summary>
    /// Appended after <see cref="FfmpegCommand"/>'s own <c>-loglevel error</c> (the last one wins): info lines, so the
    /// input's duration is known, each tagged <c>[level]</c> so the errors can be told apart; no periodic stats line.
    /// </summary>
    public static IReadOnlyList<string> Options { get; } = ["-loglevel", "level+info", "-nostats"];

    private const string Separator = "; ";

    private static readonly HashSet<string> ErrorLevels = ["panic", "fatal", "error"];

    private readonly Lock _lock = new();
    private readonly Queue<string> _errors = new();
    private readonly ManualResetEventSlim _inputKnown = new();
    private int _errorChars;
    private bool _inError;
    private double? _duration;

    /// <summary>The first input's length from its <c>Duration:</c> line; null when not seen yet or <c>N/A</c>.</summary>
    public double? Duration
    {
        get
        {
            lock (_lock) return _duration;
        }
    }

    /// <summary>The error-level messages kept, oldest first, joined by <c>"; "</c>; empty when there were none.</summary>
    public string Errors
    {
        get
        {
            lock (_lock) return string.Join(Separator, _errors);
        }
    }

    /// <summary>
    /// Waits until the input's description is complete (its <c>Stream mapping:</c> line, which ffmpeg writes before any
    /// output) or stderr has ended; false after <paramref name="timeout"/>.
    /// </summary>
    public bool WaitForInput(TimeSpan timeout) => _inputKnown.Wait(timeout);

    /// <summary>Adds one stderr line; null marks the end of the stream.</summary>
    public void Add(string? line)
    {
        if (line is null)
        {
            _inputKnown.Set();
            return;
        }
        var (level, message) = Split(line);
        lock (_lock)
        {
            // A line without a level tag continues the previous message (e.g. a hint under a fatal error).
            if (level is not null) _inError = ErrorLevels.Contains(level);
            if (_inError && message.Length > 0) KeepError(message);
            if (level == "info" && _duration is null && ParseDuration(message) is { } seconds) _duration = seconds;
        }
        if (message.StartsWith("Stream mapping:", StringComparison.Ordinal)) _inputKnown.Set();
    }

    /// <summary>
    /// Seconds in an input's <c>  Duration: HH:MM:SS.ss, ...</c> line (two-space indent, as ffmpeg prints it under
    /// <c>Input #0</c>); null for any other line, <c>N/A</c> included. Metadata values are indented deeper, so a tag
    /// that contains "Duration:" is not taken.
    /// </summary>
    public static double? ParseDuration(string message)
    {
        var match = DurationPattern().Match(message);
        if (!match.Success) return null;
        var hours = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minutes = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var seconds = double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        return hours * 3600 + minutes * 60 + seconds;
    }

    /// <summary>The line's level (null when untagged) and its message without the <c>[context]</c> and <c>[level]</c> tags.</summary>
    private static (string? Level, string Message) Split(string line)
    {
        var match = LevelPattern().Match(line);
        return match.Success ? (match.Groups[1].Value, match.Groups[2].Value) : (null, line.Trim());
    }

    /// <summary>Keeps <paramref name="message"/>, dropping the oldest so <see cref="Errors"/> (with its separators) fits.</summary>
    private void KeepError(string message)
    {
        if (message.Length > MaxErrorChars) message = message[^MaxErrorChars..];
        _errors.Enqueue(message);
        _errorChars += message.Length + Separator.Length;
        while (_errorChars - Separator.Length > MaxErrorChars) _errorChars -= _errors.Dequeue().Length + Separator.Length;
    }

    // Context tags first ("[in#0 @ 0x...] "), lazily, so the first level-named tag is the level.
    [GeneratedRegex(@"^(?:\[[^\]]*\] )*?\[(quiet|panic|fatal|error|warning|info|verbose|debug|trace)\] ?(.*)$")]
    private static partial Regex LevelPattern();

    [GeneratedRegex(@"^  Duration: (\d+):(\d{2}):(\d{2}(?:\.\d+)?),")]
    private static partial Regex DurationPattern();
}
