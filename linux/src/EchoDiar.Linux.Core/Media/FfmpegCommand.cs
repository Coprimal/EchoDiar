using System.Diagnostics;

namespace EchoDiar.Linux.Core.Media;

/// <summary>No ffmpeg in any of <see cref="Searched"/>.</summary>
public sealed class FfmpegNotFoundException(IReadOnlyList<string> searched)
    : Exception($"ffmpeg not found. Looked for: {string.Join(", ", searched)}")
{
    public IReadOnlyList<string> Searched { get; } = searched;
}

/// <summary>
/// Finds ffmpeg: the bundled one next to the app first (<c>AppContext.BaseDirectory</c>, inside the mount in an
/// AppImage), then the absolute <c>PATH</c> entries in order. Empty and relative entries are skipped, so the current
/// directory never supplies the binary.
/// </summary>
public sealed class FfmpegLocator(string baseDirectory, string? pathVariable, Func<string, bool> isExecutable)
{
    public const string FileName = "ffmpeg";

    /// <summary>The locator of this process: its base directory, its <c>PATH</c> and the real file system.</summary>
    public static FfmpegLocator ForThisProcess() =>
        new(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("PATH"), IsExecutableFile);

    /// <summary>The ffmpeg to run. Throws <see cref="FfmpegNotFoundException"/> naming every place it looked.</summary>
    public string Locate()
    {
        var candidates = Candidates();
        return candidates.FirstOrDefault(isExecutable) ?? throw new FfmpegNotFoundException(candidates);
    }

    private List<string> Candidates()
    {
        var directories = (pathVariable ?? "").Split(':').Where(Path.IsPathRooted).Prepend(baseDirectory);
        return directories.Select(d => Path.Combine(d, FileName)).Distinct().ToList();
    }

    private static bool IsExecutableFile(string path) =>
        File.Exists(path) && (OperatingSystem.IsWindows()
            || (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);
}

/// <summary>
/// One ffmpeg argv, built as a list and started without a shell (<see cref="ProcessStartInfo.ArgumentList"/>). File
/// paths go through <see cref="Input"/> and <see cref="Output"/>, which make them absolute, so a name like <c>-y.wav</c>
/// or <c>pipe:1</c> is never read as an option or a protocol. <see cref="Options"/> takes the code's own option tokens
/// only, never a path or user text. Running, redirects and cancellation belong to the caller.
/// </summary>
public sealed class FfmpegCommand
{
    private readonly List<string> _arguments = ["-hide_banner", "-nostdin", "-loglevel", "error", "-y"];

    public IReadOnlyList<string> Arguments => _arguments;

    /// <summary>Appends option tokens as they are (e.g. <c>-f</c>, <c>f32le</c>).</summary>
    public FfmpegCommand Options(params IEnumerable<string> options)
    {
        _arguments.AddRange(options);
        return this;
    }

    /// <summary>Reads the file at <paramref name="path"/> (a FIFO too).</summary>
    public FfmpegCommand Input(string path) => Options("-i", FilePath(path));

    /// <summary>Reads standard input.</summary>
    public FfmpegCommand InputPipe() => Options("-i", "pipe:0");

    /// <summary>Writes the file at <paramref name="path"/>, replacing it.</summary>
    public FfmpegCommand Output(string path) => Options(FilePath(path));

    /// <summary>Writes standard output.</summary>
    public FfmpegCommand OutputPipe() => Options("pipe:1");

    /// <summary>Starts <paramref name="ffmpegPath"/> (from <see cref="FfmpegLocator.Locate"/>) with this argv, no shell.</summary>
    public ProcessStartInfo StartInfo(string ffmpegPath)
    {
        var info = new ProcessStartInfo(ffmpegPath) { UseShellExecute = false };
        foreach (var argument in _arguments) info.ArgumentList.Add(argument);
        return info;
    }

    /// <summary>
    /// <paramref name="path"/> made absolute (relative to the current directory). A rooted path starts with <c>/</c>, so
    /// ffmpeg reads it as neither an option nor a <c>protocol:</c> URL. Empty paths and NUL characters are rejected.
    /// </summary>
    private static string FilePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\0'))
        {
            throw new ArgumentException("An ffmpeg file path must be non-empty and contain no NUL character.", nameof(path));
        }
        return Path.GetFullPath(path);
    }
}
