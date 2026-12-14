using System.Globalization;
using System.Text.RegularExpressions;

namespace EchoDiar.Linux.Core.Media;

/// <summary>
/// The video pane's poster: the frame a player shows at a position (the latest frame at or before it), extracted by
/// ffmpeg, for when libVLC shows none (6.4 D). libVLC drops the frames before a seek's target, so after a seek into a
/// stretch without frames (a macOS recording has one while the screen does not change, 15 s at its start for one) it
/// draws nothing new until the next frame, and before its first frame of a file its window is white.
/// </summary>
public static partial class PosterFrame
{
    /// <summary>
    /// How far before the position ffmpeg seeks: its seek lands on the key frame whose decode time is at or before the
    /// seek point, and a frame's decode time can be up to about a second before its presentation time (B-frames).
    /// </summary>
    public static readonly TimeSpan Lead = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How far after the position the frames are read: libVLC draws the first frame at or after the position, so a frame
    /// within this means libVLC shows the position by itself, promptly (<see cref="DrawsPromptly"/>).
    /// </summary>
    public static readonly TimeSpan Tail = TimeSpan.FromMilliseconds(250);

    /// <summary>A frame time this close to the position counts as at it (ffmpeg prints rounded times).</summary>
    private static readonly TimeSpan Tolerance = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// The argv that writes the frame shown at <paramref name="position"/> of <paramref name="videoPath"/> to
    /// <paramref name="outputPath"/> as a BMP (fast to write: every frame from the key frame on is written over the
    /// last), and logs each frame up to <see cref="Tail"/> after it (<see cref="FrameTime"/>). It seeks to
    /// <see cref="Start"/> without dropping frames, so the frame times it logs are relative to that point; frames up to
    /// the position are kept, and the decode stops after <see cref="Tail"/>. A position past the last frame gives the
    /// last frame; a position before the first gives no file.
    /// </summary>
    public static FfmpegCommand Command(string videoPath, TimeSpan position, string outputPath)
    {
        var at = Clamp(position);
        var start = Start(at);
        var relative = at - start;
        return new FfmpegCommand()
            .Options("-noaccurate_seek", "-ss", Seconds(start))
            .Input(videoPath, FfmpegFormats.Video)
            .Options("-map", "0:v:0", "-vf",
                $"trim=end={Seconds(relative + Tail)},showinfo=checksum=0,select=lte(t\\,{Seconds(relative)})",
                "-fps_mode", "passthrough", "-c:v", "bmp", "-f", "image2", "-update", "1")
            .Options(FfmpegLog.Options)
            .Output(outputPath);
    }

    /// <summary>Where <see cref="Command"/> seeks for <paramref name="position"/>; its logged frame times start there.</summary>
    public static TimeSpan Start(TimeSpan position)
    {
        var start = Clamp(position) - Lead;
        return start > TimeSpan.Zero ? start : TimeSpan.Zero;
    }

    /// <summary>
    /// The frame time in one of <see cref="Command"/>'s stderr lines (its <c>showinfo</c> line of a frame), relative to
    /// <see cref="Start"/>; null for any other line.
    /// </summary>
    public static TimeSpan? FrameTime(string line)
    {
        var match = ShowinfoFrame().Match(line);
        if (!match.Success ||
            !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
            !double.IsFinite(seconds))
        {
            return null;
        }
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// libVLC shows <paramref name="position"/> by itself, promptly: one of the frames read around it
    /// (<paramref name="frames"/>, file times) is at it or less than <see cref="Tail"/> after it.
    /// </summary>
    public static bool DrawsPromptly(IEnumerable<TimeSpan> frames, TimeSpan position)
    {
        var at = Clamp(position);
        return frames.Any(t => t >= at - Tolerance && t < at + Tail);
    }

    /// <summary>
    /// The poster covers the picture: libVLC has drawn no picture of this file yet (its window is white), or it will not
    /// draw this position promptly (<see cref="DrawsPromptly"/>).
    /// </summary>
    public static bool Needed(bool hasPicture, bool drawsPromptly) => !hasPicture || !drawsPromptly;

    private static TimeSpan Clamp(TimeSpan position) => position > TimeSpan.Zero ? position : TimeSpan.Zero;

    /// <summary>Seconds with a dot, whatever the culture: a comma would split ffmpeg's filter graph.</summary>
    private static string Seconds(TimeSpan time) =>
        Math.Round(time.TotalSeconds, 6).ToString("0.######", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\[Parsed_showinfo_\d+ @ [^\]]*\] (?:\[\w+\] )?n: *\d+ pts: *-?\d+ pts_time:(-?[0-9.eE+-]+)")]
    private static partial Regex ShowinfoFrame();
}

/// <summary>
/// When the video pane's poster may go: once libVLC has drawn pictures again. libVLC 3 has no event for a drawn picture;
/// its displayed-pictures count is the closest, read while it plays: the decoder adds the video output's count to it
/// each time it queues a picture, and the input copies it to the statistics every 250 ms while not paused. One rise can
/// still be pictures drawn before the seek (reported by the first picture decoded after it), so two rises are needed.
/// Paused, it never goes: the poster is the very frame libVLC would show, and a paused libVLC draws nothing new.
/// </summary>
public sealed class PosterGate
{
    /// <summary>Rises of the displayed-pictures count, while playing with a picture, that mean libVLC draws again.</summary>
    public const int Rises = 2;

    private long? _last;
    private int _rises;

    /// <summary>Bumped by each <see cref="Request"/>: a poster extracted for an older one is dropped.</summary>
    public int Ticket { get; private set; }

    /// <summary>libVLC has drawn pictures since the last <see cref="Request"/>: no poster is needed.</summary>
    public bool Drawn { get; private set; }

    /// <summary>A seek (or an open): libVLC has drawn nothing for it yet.</summary>
    public int Request()
    {
        Ticket++;
        Drawn = false;
        _last = null;
        _rises = 0;
        return Ticket;
    }

    /// <summary>A poster extracted for <paramref name="ticket"/> is still wanted.</summary>
    public bool Wants(int ticket) => ticket == Ticket && !Drawn;

    /// <summary>
    /// One look at libVLC: it plays, it has drawn a picture of this file (a video output exists), its displayed-pictures
    /// count. Returns true when this look makes it <see cref="Drawn"/>.
    /// </summary>
    public bool Observe(bool playing, bool hasPicture, long displayedPictures)
    {
        if (Drawn) return false;
        if (!playing || !hasPicture)
        {
            _rises = 0;
            _last = displayedPictures;
            return false;
        }
        if (_last is { } last && displayedPictures > last) _rises++;
        _last = displayedPictures;
        if (_rises < Rises) return false;
        Drawn = true;
        return true;
    }
}
