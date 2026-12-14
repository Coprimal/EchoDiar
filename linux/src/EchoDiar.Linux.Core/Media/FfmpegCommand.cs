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
/// The demuxers (ffmpeg's <c>-format_whitelist</c>) an input may be opened with: real containers only, never a playlist
/// or reference format (hls, concat, dash, image2, ...) whose file names other local files or URLs for ffmpeg to open.
/// A demuxer matches when any of its comma-separated names is listed (<c>mov</c> is the whole
/// <c>mov,mp4,m4a,3gp,3g2,mj2</c> demuxer; all its names are listed to make that plain).
/// </summary>
public static class FfmpegFormats
{
    /// <summary>What <c>FfmpegAudio.Decode</c> reads: imports (mp3, m4a, wav) and the library's audio and video files.</summary>
    public const string Audio = "mov,mp4,m4a,3gp,3g2,mj2,wav,mp3,caf,aac,flac,ogg,matroska,webm";

    /// <summary>What <c>PosterFrame</c> reads: the library's screen recordings (mp4, mov).</summary>
    public const string Video = "mov,mp4,m4a,3gp,3g2,mj2";
}

/// <summary>
/// One ffmpeg argv, built as a list and started without a shell (<see cref="ProcessStartInfo.ArgumentList"/>). File
/// paths go through <see cref="Input"/> and <see cref="Output"/>, which make them absolute, so a name like <c>-y.wav</c>
/// or <c>pipe:1</c> is never read as an option or a protocol. Each input is restricted to one protocol and the
/// demuxers it names (<see cref="FfmpegFormats"/>), so a crafted file (a playlist or concat list under an audio name)
/// cannot make ffmpeg open other files or URLs. <see cref="Options"/> takes the code's own option tokens only, never a
/// path or user text. Running, redirects and cancellation belong to the caller.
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

    /// <summary>
    /// Reads the file at <paramref name="path"/> (a FIFO too) with one of the demuxers in <paramref name="formats"/>
    /// (<see cref="FfmpegFormats"/>), opening nothing but local files. The whitelists are per-input options: they apply
    /// to the <c>-i</c> they precede only.
    /// </summary>
    public FfmpegCommand Input(string path, string formats) =>
        Options("-protocol_whitelist", "file", "-format_whitelist", formats, "-i", FilePath(path));

    /// <summary>Reads standard input as raw <paramref name="format"/> (e.g. <c>s16le</c>), opening nothing else.</summary>
    public FfmpegCommand InputPipe(string format) =>
        Options("-protocol_whitelist", "pipe", "-format_whitelist", format, "-f", format, "-i", "pipe:0");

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
