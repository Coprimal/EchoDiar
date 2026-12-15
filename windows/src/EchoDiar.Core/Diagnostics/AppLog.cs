using System.Globalization;
using System.Text;
using EchoDiar.Core.Json;

namespace EchoDiar.Core.Diagnostics;

/// <summary>The start of a session that did not end with <see cref="AppLog.EndSession"/>: a crash, a kill or a power cut.</summary>
/// <param name="StartedAt">From <c>Logs\session.open</c>; its last write time when the content does not parse.</param>
public sealed record PreviousSession(DateTimeOffset StartedAt);

/// <summary>
/// An exception whose message can quote a provider's answer or the user's content (a question, a title, a path):
/// <see cref="AppLog.Describe"/> logs its <see cref="LogDescription"/> instead of its message.
/// </summary>
public interface ILogSafeError
{
    /// <summary>Fixed text for app.log, the same on macOS: no response body, provider name, path or user content.</summary>
    string LogDescription { get; }
}

/// <summary>
/// The diagnostic log: <c>Logs\app.log</c> under the library root (rotated past 2 MB to <c>app.log.1</c>,
/// <c>app.log.2</c>), one line per call: <c>2026-12-14T10:31:02.417+01:00 ERROR [transcribe] …</c>. Every message goes
/// through <see cref="Redactor.Shared"/>, then is escaped onto one line and capped at 4000 characters, before it is
/// written and before it is forwarded to <c>Debug.WriteLine("EchoDiar: …")</c>. Calls never block and never throw;
/// until <see cref="Configure"/> (tests, probes, <c>EchoDiar.Mcp</c>) the log only forwards to <c>Debug.WriteLine</c>.
/// Debug lines exist only in Debug builds. Errors are logged only through <see cref="Describe"/>. A port of the macOS
/// <c>AppLog</c>.
/// </summary>
public static class AppLog
{
    /// <summary>A debug line: compiled in Debug builds of EchoDiar.Core only.</summary>
    public static void Debug(string category, string message)
    {
#if DEBUG
        AppLogger.Shared.Log(AppLogger.Level.Debug, category, message);
#endif
    }

    public static void Info(string category, string message) => AppLogger.Shared.Log(AppLogger.Level.Info, category, message);

    public static void Warning(string category, string message) => AppLogger.Shared.Log(AppLogger.Level.Warning, category, message);

    public static void Error(string category, string message) => AppLogger.Shared.Log(AppLogger.Level.Error, category, message);

    /// <summary>An error line written before it returns, after every pending line: for crash paths.</summary>
    public static void ErrorSync(string category, string message) => AppLogger.Shared.ErrorSync(category, message);

    /// <summary>Waits until every pending line is written.</summary>
    public static void Flush() => AppLogger.Shared.Flush();

    /// <summary>
    /// Starts writing <c>app.log</c> in <c>&lt;root&gt;\Logs</c> (created when missing) and sets the redactor's library
    /// root to <paramref name="root"/> (<see cref="AppPaths.Root"/>).
    /// </summary>
    public static void Configure(string root) => AppLogger.Shared.Configure(Path.Combine(root, "Logs"));

    /// <summary>Writes <c>Logs\session.open</c> and returns the previous session when its marker was still there. Null when unconfigured.</summary>
    public static PreviousSession? BeginSession() => AppLogger.Shared.BeginSession();

    /// <summary>Removes <c>Logs\session.open</c>: the session ended cleanly.</summary>
    public static void EndSession() => AppLogger.Shared.EndSession();

    /// <summary>
    /// The only way to log an exception. A file-system exception (<see cref="IOException"/> and its subclasses, or
    /// <see cref="UnauthorizedAccessException"/>), found on the exception itself or down its inner exceptions, gives
    /// only that exception's <c>&lt;type&gt; 0x&lt;HResult&gt;</c> (its message quotes file names); an
    /// <see cref="ILogSafeError"/>, found the same way, gives <c>&lt;type&gt;: &lt;redacted LogDescription&gt;</c>; any
    /// other gives <c>&lt;type&gt;: &lt;redacted message&gt;</c>; both at most 300 characters.
    /// </summary>
    public static string Describe(Exception error) => AppLogger.Shared.Describe(error);
}

/// <summary>
/// The logger behind <see cref="AppLog"/>; tests make their own in temp folders. Lines are queued on a tail task under a
/// lock (the <c>UrlLog</c> pattern), so they keep their order; mutable state is touched only by queued work.
/// </summary>
internal sealed class AppLogger
{
    public enum Level { Debug, Info, Warning, Error }

    public static AppLogger Shared { get; } = new(Redactor.Shared);

    public const string FileName = "app.log";
    public const string MarkerName = "session.open";
    /// <summary><see cref="Describe"/> cap, type name included.</summary>
    public const int MaxDescription = 300;
    /// <summary>Message cap in app.log, counted after escaping.</summary>
    public const int MaxMessage = 4000;
    public const long DefaultMaxFileSize = 2 * 1024 * 1024;
    private const int MaxInnerDepth = 8;

    /// <summary>The logger whose queued work runs on this thread: sync calls from inside it run in place (a crash while writing).</summary>
    [ThreadStatic] private static AppLogger? _running;

    private readonly Lock _gate = new();
    private Task _tail = Task.CompletedTask;
    private string? _directory;
    /// <summary>Size of <c>app.log</c>, read once after <see cref="Configure"/>.</summary>
    private long? _fileSize;

    public AppLogger(Redactor? redactor = null, long maxFileSize = DefaultMaxFileSize)
    {
        Redactor = redactor ?? new Redactor();
        MaxFileSize = maxFileSize;
    }

    public Redactor Redactor { get; }
    public long MaxFileSize { get; }

    /// <summary>Starts writing <c>app.log</c> in <paramref name="logsDirectory"/>; the library root is its parent folder.</summary>
    public void Configure(string logsDirectory)
    {
        try
        {
            Redactor.SetLibrary(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(logsDirectory)));
            Enqueue(() =>
            {
                _directory = logsDirectory;
                _fileSize = null;
                Directory.CreateDirectory(logsDirectory);
            });
        }
        catch
        {
            // A log call is never worth a failure.
        }
    }

    public void Log(Level level, string category, string message)
    {
        try
        {
            var now = DateTimeOffset.Now;
            Enqueue(() => Emit(level, category, message, now));
        }
        catch
        {
            // As above.
        }
    }

    public void ErrorSync(string category, string message)
    {
        var now = DateTimeOffset.Now;
        Run(() =>
        {
            Emit(Level.Error, category, message, now);
            return true;
        });
    }

    public void Flush() => Run(() => true);

    public PreviousSession? BeginSession() => Run(() =>
    {
        if (_directory is not { } directory) return null;
        var marker = Path.Combine(directory, MarkerName);
        var previous = ReadMarker(marker);
        try
        {
            Directory.CreateDirectory(directory);
            var stamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            AtomicFile.Write(marker, Encoding.UTF8.GetBytes(stamp));
        }
        catch
        {
            // The previous session is still worth reporting.
        }
        return previous;
    });

    public void EndSession() => Run(() =>
    {
        if (_directory is { } directory) File.Delete(Path.Combine(directory, MarkerName));
        return true;
    });

    public string Describe(Exception error)
    {
        try
        {
            if (FileSystemError(error) is { } file)
                return string.Create(CultureInfo.InvariantCulture, $"{file.GetType().Name} 0x{file.HResult:X8}");
            var text = LogSafeError(error) is { } safe
                ? $"{safe.GetType().Name}: {Redactor.Redact(((ILogSafeError)safe).LogDescription)}"
                : $"{error.GetType().Name}: {Redactor.Redact(error.Message)}";
            // Counted in text elements, as Swift counts Characters, so a cut never splits a surrogate pair.
            var info = new StringInfo(text);
            return info.LengthInTextElements > MaxDescription ? info.SubstringByTextElements(0, MaxDescription - 1) + "…" : text;
        }
        catch
        {
            return error.GetType().Name;
        }
    }

    // Queued work

    private void Enqueue(Action work)
    {
        lock (_gate) _tail = _tail.ContinueWith(_ => RunGuarded(work), TaskScheduler.Default);
    }

    /// <summary>Runs <paramref name="work"/> after every pending line and waits; in place when already on the tail.</summary>
    private T? Run<T>(Func<T?> work)
    {
        try
        {
            if (_running == this) return work();
            Task<T?> task;
            lock (_gate)
            {
                task = _tail.ContinueWith(_ =>
                {
                    T? result = default;
                    RunGuarded(() => result = work());
                    return result;
                }, TaskScheduler.Default);
                _tail = task;
            }
            return task.GetAwaiter().GetResult();
        }
        catch
        {
            return default;
        }
    }

    private void RunGuarded(Action work)
    {
        var outer = _running;
        _running = this;
        try
        {
            work();
        }
        catch
        {
            // The next line tries again.
        }
        finally
        {
            _running = outer;
        }
    }

    private static string Label(Level level) => level switch
    {
        Level.Debug => "DEBUG",
        Level.Info => "INFO ",
        Level.Warning => "WARN ",
        _ => "ERROR",
    };

    private void Emit(Level level, string category, string message, DateTimeOffset date)
    {
        var text = $"{Label(level)} [{category}] {OneLine(Redactor.Redact(message))}";
        System.Diagnostics.Debug.WriteLine("EchoDiar: " + text);
        if (_directory is null) return;
        // "\n", not Environment.NewLine: the same bytes as the macOS file.
        Append(date.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture) + " " + text + "\n");
    }

    /// <summary>
    /// The message on one line, as on macOS (web text and exception messages can't forge or split a line): U+0000–U+001F
    /// and U+007F as <c>\xNN</c>, U+0085, U+2028 and U+2029 as <c>\uNNNN</c>; then past <see cref="MaxMessage"/> text
    /// elements (Swift Characters) the first <see cref="MaxMessage"/> and <c>… (&lt;count&gt; characters)</c>.
    /// </summary>
    private static string OneLine(string message)
    {
        var builder = new StringBuilder(message.Length);
        foreach (var c in message)
        {
            if (c <= '\u001F' || c == '\u007F') builder.Append(CultureInfo.InvariantCulture, $"\\x{(int)c:X2}");
            else if (c is '\u0085' or '\u2028' or '\u2029') builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
            else builder.Append(c);
        }
        var text = builder.ToString();
        // A text element is at least one UTF-16 unit: short text needs no count.
        if (text.Length <= MaxMessage) return text;
        var info = new StringInfo(text);
        return info.LengthInTextElements > MaxMessage
            ? string.Create(CultureInfo.InvariantCulture,
                $"{info.SubstringByTextElements(0, MaxMessage)}… ({info.LengthInTextElements} characters)")
            : text;
    }

    private void Append(string line)
    {
        if (_directory is not { } directory) return;
        var path = Path.Combine(directory, FileName);
        var data = Encoding.UTF8.GetBytes(line);
        var size = _fileSize ?? SizeOf(path);
        if (size > 0 && size + data.Length > MaxFileSize)
        {
            Rotate(directory);
            size = 0;
        }
        Directory.CreateDirectory(directory);
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            stream.Write(data);
        _fileSize = size + data.Length;
    }

    /// <summary>app.log → app.log.1 → app.log.2; the old app.log.2 is dropped.</summary>
    private static void Rotate(string directory)
    {
        string Named(string suffix) => Path.Combine(directory, FileName + suffix);
        try { File.Delete(Named(".2")); } catch { }
        try { File.Move(Named(".1"), Named(".2")); } catch { }
        try { File.Move(Named(""), Named(".1")); } catch { }
    }

    private static long SizeOf(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? file.Length : 0;
    }

    private static PreviousSession? ReadMarker(string path)
    {
        string text;
        try
        {
            text = Encoding.UTF8.GetString(File.ReadAllBytes(path)).Trim();
        }
        catch
        {
            // Missing or unreadable: no previous session, and the new marker is still written.
            return null;
        }
        if (DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var date))
            return new PreviousSession(date);
        return new PreviousSession(new DateTimeOffset(File.GetLastWriteTimeUtc(path)));
    }

    /// <summary>The exception itself or the first one down its inner exceptions (at most 8) that is a file-system exception.</summary>
    private static Exception? FileSystemError(Exception error) =>
        FirstInChain(error, e => e is IOException or UnauthorizedAccessException);

    /// <summary>
    /// The exception itself or the first one down its inner exceptions (at most 8) that is an <see cref="ILogSafeError"/>:
    /// a wrapper's message can quote it (<see cref="AggregateException"/> does).
    /// </summary>
    private static Exception? LogSafeError(Exception error) => FirstInChain(error, e => e is ILogSafeError);

    private static Exception? FirstInChain(Exception error, Func<Exception, bool> match)
    {
        Exception? current = error;
        for (var depth = 0; depth < MaxInnerDepth && current is not null; depth++)
        {
            if (match(current)) return current;
            current = current is AggregateException { InnerExceptions.Count: > 0 } aggregate
                ? aggregate.InnerExceptions[0]
                : current.InnerException;
        }
        return null;
    }
}
