using System.Globalization;
using EchoDiar.Linux.Core.Media;

namespace EchoDiar.Linux.Tests.Media;

// Guards how ffmpeg is found and how file names reach it: a name that splits, or that ffmpeg reads as an option or a
// protocol, would read or overwrite another file than the user picked; a missing binary must say where it looked. The
// screen video's argv (decision 1.5): the encoder must read the frame layout the recorder writes (bgr0: the alpha bytes
// are not always 255) and keep the argv free of version-specific options; the export copies both streams and cuts the
// audio at the video's end, whatever the culture; each input is opened only as a real mp4.
public sealed class FfmpegCommandTests
{
    private const string Ffmpeg = "/opt/echodiar/ffmpeg";

    [Theory]
    [InlineData("/home/me/My Recordings/call 1.m4a")]
    [InlineData("/home/me/\"quoted\" 'name'.wav")]
    [InlineData("-y.wav")]
    [InlineData("pipe:1")]
    [InlineData("concat:a.wav|b.wav")]
    public void AFilePathStaysOneRootedArgumentInEitherPosition(string path)
    {
        var info = new FfmpegCommand().Input(path, FfmpegFormats.Audio).Output(path).StartInfo(Ffmpeg);

        Assert.False(info.UseShellExecute);
        Assert.Equal(Ffmpeg, info.FileName);
        Assert.Empty(info.Arguments);
        var input = info.ArgumentList.IndexOf("-i") + 1;
        var output = info.ArgumentList.Count - 1;
        foreach (var argument in new[] { info.ArgumentList[input], info.ArgumentList[output] })
        {
            Assert.StartsWith("/", argument);
            Assert.EndsWith(path.TrimStart('/'), argument);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("a\0b.wav")]
    public void AnEmptyOrNulPathIsRejected(string path) =>
        Assert.Throws<ArgumentException>(() => new FfmpegCommand().Input(path, FfmpegFormats.Audio));

    [Fact]
    public void TheBundledBinaryIsPreferredOverPath()
    {
        var locator = new FfmpegLocator("/app", "/usr/bin", path => path is "/app/ffmpeg" or "/usr/bin/ffmpeg");
        Assert.Equal("/app/ffmpeg", locator.Locate());
    }

    [Fact]
    public void EmptyAndRelativePathEntriesAreSkipped()
    {
        var locator = new FfmpegLocator("/app", ":bin:./tools:/usr/local/bin", path => path is "ffmpeg" or "bin/ffmpeg"
            or "./tools/ffmpeg" or "/usr/local/bin/ffmpeg");
        Assert.Equal("/usr/local/bin/ffmpeg", locator.Locate());
    }

    [Fact]
    public void AMissingBinaryNamesWhereItLooked()
    {
        var locator = new FfmpegLocator("/app", "/usr/bin::relative:/bin", _ => false);

        var error = Assert.Throws<FfmpegNotFoundException>(locator.Locate);

        Assert.Equal(["/app/ffmpeg", "/usr/bin/ffmpeg", "/bin/ffmpeg"], error.Searched);
        Assert.Contains("/app/ffmpeg", error.Message);
        Assert.Contains("/bin/ffmpeg", error.Message);
    }

    [Theory]
    [InlineData(0.75, "23")]
    [InlineData(0.95, "17")]
    public void TheEncoderReadsBgr0FramesFromStdinAndWritesAnH264Mp4(double quality, string crf)
    {
        var argv = FfmpegVideo.Encode("/home/me/rec 1/screen.mp4", 1920, 1080, 30, quality).StartInfo(Ffmpeg).ArgumentList.ToList();

        var input = argv.IndexOf("-i");
        Assert.Equal(["-pix_fmt", "bgr0", "-video_size", "1920x1080", "-framerate", "30", "-protocol_whitelist", "pipe",
            "-format_whitelist", "rawvideo", "-f", "rawvideo", "-i", "pipe:0"], argv.Skip(input - 12).Take(14));
        Assert.Single(argv, "-i");
        Assert.Equal(["-map", "0:v:0", "-c:v", "libx264", "-preset", "veryfast", "-crf", crf, "-pix_fmt", "yuv420p", "-g", "60",
            "-movflags", "+faststart", "-f", "mp4", "/home/me/rec 1/screen.mp4"], argv.Skip(input + 2));
        Assert.Equal("level+info", argv[argv.LastIndexOf("-loglevel") + 1]);
        Assert.DoesNotContain("-thread_queue_size", argv);
    }

    [Fact]
    public void TheExportCopiesTheVideoAndTheAudioCutAtTheVideosEnd()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("vi-VN");
            var argv = FfmpegVideo.Mux("/rec/-screen.mp4", "/tmp/mix.m4a", 612.5, "/out/call.mp4").StartInfo(Ffmpeg)
                .ArgumentList.ToList();

            var first = argv.IndexOf("-i");
            Assert.Equal(["-protocol_whitelist", "file", "-format_whitelist", FfmpegFormats.Video, "-i", "/rec/-screen.mp4",
                "-t", "612.5", "-protocol_whitelist", "file", "-format_whitelist", FfmpegFormats.Video, "-i", "/tmp/mix.m4a",
                "-map", "0:v:0", "-map", "1:a:0", "-c", "copy", "-movflags", "+faststart", "-f", "mp4", "/out/call.mp4"],
                argv.Skip(first - 4));
            Assert.Equal("level+info", argv[argv.LastIndexOf("-loglevel") + 1]);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void AnExportWithoutAudioCopiesTheVideoOnly()
    {
        var argv = FfmpegVideo.Mux("/rec/screen.mp4", null, null, "/out/call.mp4").StartInfo(Ffmpeg).ArgumentList.ToList();

        Assert.Single(argv, "-i");
        Assert.Equal(["-i", "/rec/screen.mp4", "-map", "0:v:0", "-c", "copy", "-movflags", "+faststart", "-f", "mp4",
            "/out/call.mp4"], argv.Skip(argv.IndexOf("-i")));
    }

    [Fact]
    public void TheProbeLogsTheVideosLengthAndWritesNothing()
    {
        var argv = FfmpegVideo.Probe("/rec/screen.mp4").StartInfo(Ffmpeg).ArgumentList.ToList();

        Assert.Equal(["-protocol_whitelist", "file", "-format_whitelist", FfmpegFormats.Video, "-i", "/rec/screen.mp4",
            "-map", "0:v:0", "-c", "copy", "-t", "0", "-f", "null", "pipe:1"], argv.Skip(argv.IndexOf("-i") - 4));
        Assert.Equal("level+info", argv[argv.LastIndexOf("-loglevel") + 1]);
    }

    // Each sample becomes the frames of the 1/fps slots up to its end, counted from the file's start, so rounding never
    // adds up over a long recording and a long hold (a static screen) still lasts as long as the audio. The first sample
    // always writes a frame: a video stopped at once must still have one to play.
    [Fact]
    public void SamplesBecomeTheFramesUpToTheirEnd()
    {
        Assert.Equal(1, new ConstantFrameRate(30).Advance(0.01));
        var frames = new ConstantFrameRate(30);

        Assert.Equal(2, frames.Advance(0.05));
        Assert.Equal(1, frames.Advance(0.1));
        Assert.Equal(0, frames.Advance(0.11));
        Assert.Equal(18_001, frames.Advance(600.1 + 1.0 / 30));
        Assert.Equal(0, frames.Advance(600));
        Assert.Equal(18_004, frames.Written);
    }

    [Fact]
    public void AHoldWrittenInStepsAddsUpToTheSameFrames()
    {
        // The recorder writes a long-held picture again every second (keep-alive), then its sample ends the hold.
        var frames = new ConstantFrameRate(30);
        long written = 0;
        for (var second = 1; second <= 600; second++) written += frames.Advance(second);

        Assert.Equal(18_000, written);
        Assert.Equal(600, frames.End, 9);
        Assert.Equal(0, frames.Advance(599.7)); // an end read before the last step adds nothing
        Assert.Equal(0, frames.Advance(600.01));
        Assert.Equal(15, frames.Advance(600.5));
        Assert.Equal(18_015, frames.Written);
        Assert.Equal(600.5, frames.End, 9);
    }
}
