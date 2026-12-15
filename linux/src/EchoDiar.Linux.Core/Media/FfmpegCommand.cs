using System.Diagnostics;
using System.Globalization;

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
    /// <summary>What <c>FfmpegAudio.Decode</c> reads: imports (mp3, m4a, wav, aiff) and the library's audio and video files.</summary>
    public const string Audio = "mov,mp4,m4a,3gp,3g2,mj2,wav,aiff,mp3,caf,aac,flac,ogg,matroska,webm";

    /// <summary>
    /// What <c>PosterFrame</c> and <see cref="FfmpegVideo"/> read: the library's screen recordings (mp4, mov), and the
    /// export's mixed audio (an m4a).
    /// </summary>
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

/// <summary>
/// The ffmpeg commands of the Linux screen video (decision 1.5): the recorder's encoder, and the export's probe and mux.
/// Video is never re-encoded by the export and no filter string is ever built.
/// </summary>
public static class FfmpegVideo
{
    /// <summary>The CRF of the default quality (0.75), measured in spike 1.5.</summary>
    private const int DefaultCrf = 23;

    /// <summary>
    /// Encodes raw frames from standard input to H.264 (libx264 <c>veryfast</c>, yuv420p, a key frame every 2 s) in an
    /// mp4 at <paramref name="destination"/> (replaced when it exists; its moov atom moved to the front at the end).
    /// Each frame is <paramref name="width"/> x <paramref name="height"/> 4-byte pixels in B, G, R, unused order with
    /// top-down rows and no padding; they play at <paramref name="fps"/>. <paramref name="quality"/> (0..1, as the
    /// Windows encoder's) sets the CRF: 0.75 gives 23, each 0.1 more takes 3 off.
    /// </summary>
    public static FfmpegCommand Encode(string destination, int width, int height, int fps, double quality) =>
        new FfmpegCommand().Options(FfmpegLog.Options)
            .Options("-pix_fmt", "bgr0", "-video_size", $"{Number(width)}x{Number(height)}", "-framerate", Number(fps))
            .InputPipe("rawvideo")
            .Options("-map", "0:v:0", "-c:v", "libx264", "-preset", "veryfast", "-crf", Number(Crf(quality)),
                "-pix_fmt", "yuv420p", "-g", Number(fps * 2), "-movflags", "+faststart", "-f", "mp4")
            .Output(destination);

    /// <summary>
    /// Opens <paramref name="video"/> and writes nothing, so its stderr holds the input's <c>Duration</c> line
    /// (<see cref="FfmpegLog.Duration"/>); fails when it has no video stream.
    /// </summary>
    public static FfmpegCommand Probe(string video) =>
        new FfmpegCommand().Options(FfmpegLog.Options).Input(video, FfmpegFormats.Video)
            .Options("-map", "0:v:0", "-c", "copy", "-t", "0", "-f", "null").OutputPipe();

    /// <summary>
    /// Copies the first video stream of <paramref name="video"/> and, when given, the first audio stream of
    /// <paramref name="audio"/> (an m4a) into an mp4 at <paramref name="destination"/>, without re-encoding either. The
    /// audio from <paramref name="audioSeconds"/> on (the video's length, when known) is left out.
    /// </summary>
    public static FfmpegCommand Mux(string video, string? audio, double? audioSeconds, string destination)
    {
        var command = new FfmpegCommand().Options(FfmpegLog.Options).Input(video, FfmpegFormats.Video);
        if (audio is not null)
        {
            if (audioSeconds is { } seconds) command.Options("-t", seconds.ToString("0.###", CultureInfo.InvariantCulture));
            command.Input(audio, FfmpegFormats.Video);
        }
        command.Options("-map", "0:v:0");
        if (audio is not null) command.Options("-map", "1:a:0");
        return command.Options("-c", "copy", "-movflags", "+faststart", "-f", "mp4").Output(destination);
    }

    private static int Crf(double quality) =>
        Math.Clamp((int)Math.Round(DefaultCrf + (0.75 - Math.Clamp(quality, 0, 1)) * 30), 0, 51);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Turns timed samples into constant-frame-rate frames for a raw video stream, which has no times of its own: a sample
/// ending at <c>end</c> seconds fills the 1/fps slots from the last frame written up to <c>round(end * fps)</c>. Counted
/// from the file's start, so rounding never adds up; a sample shorter than a slot may write no frame, a long one (a
/// static screen, the placeholder) writes many copies. The first sample always writes one, so a file is never empty.
/// </summary>
public sealed class ConstantFrameRate(int fps)
{
    private readonly int _fps = fps > 0 ? fps : throw new ArgumentOutOfRangeException(nameof(fps));

    /// <summary>The frames written so far.</summary>
    public long Written { get; private set; }

    /// <summary>Where the frames written so far end, in seconds from the file start.</summary>
    public double End => (double)Written / _fps;

    /// <summary>How many frames a sample ending at <paramref name="end"/> seconds writes; counts them as written.</summary>
    public long Advance(double end)
    {
        var due = Math.Max(Written == 0 ? 1 : 0, (long)Math.Round(end * _fps) - Written);
        Written += due;
        return due;
    }
}
