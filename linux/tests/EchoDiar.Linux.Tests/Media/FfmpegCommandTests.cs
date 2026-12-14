using EchoDiar.Linux.Core.Media;

namespace EchoDiar.Linux.Tests.Media;

// Guards how ffmpeg is found and how file names reach it: a name that splits, or that ffmpeg reads as an option or a
// protocol, would read or overwrite another file than the user picked; a missing binary must say where it looked.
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
}
