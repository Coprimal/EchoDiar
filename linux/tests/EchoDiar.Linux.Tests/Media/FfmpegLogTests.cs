using EchoDiar.Linux.Core.Media;

namespace EchoDiar.Linux.Tests.Media;

// The length drives the video export's progress, and the kept errors are what a failed import or compression reports;
// a metadata tag or a flood of decode errors must not change either.
public sealed class FfmpegLogTests
{
    [Fact]
    public void TheInputDurationIsTakenFromItsOwnLineOnly()
    {
        var log = new FfmpegLog();
        log.Add("[info] Input #0, mov,mp4,m4a,3gp,3g2,mj2, from '/home/me/a.m4a':");
        log.Add("[info]   Metadata:");
        log.Add("[info]     comment         : Duration: 09:00:00.00, fake");
        log.Add("[info]   Duration: 01:02:03.50, start: 0.000000, bitrate: 131 kb/s");
        log.Add("[info]   Duration: 00:00:01.00, start: 0.000000, bitrate: 1 kb/s");

        Assert.Equal(3723.5, log.Duration);
    }

    [Fact]
    public void AnUnknownDurationStaysUnknown()
    {
        var log = new FfmpegLog();
        log.Add("[info]   Duration: N/A, bitrate: N/A");

        Assert.Null(log.Duration);
    }

    [Fact]
    public void OnlyErrorMessagesAreKeptWithoutTheirTags()
    {
        var log = new FfmpegLog();
        log.Add("[info] Stream mapping:");
        log.Add("[aist#0:0/pcm_s16le @ 0x7896c0c180] [warning] Guessed Channel Layout: mono");
        log.Add("[in#0 @ 0x791ec10000] [error] Error opening input: Invalid data found when processing input");
        log.Add("[fatal] Stream map '' matches no streams.");
        log.Add("To ignore this, add a trailing '?' to the map.");
        log.Add("[info] Conversion failed!");
        log.Add("an untagged line after info");

        Assert.Equal(
            "Error opening input: Invalid data found when processing input; Stream map '' matches no streams.; "
            + "To ignore this, add a trailing '?' to the map.",
            log.Errors);
    }

    [Fact]
    public void ALevelNameInsideTheMessageIsNotTheLevel()
    {
        var log = new FfmpegLog();
        log.Add("[info] [error] is part of this message");

        Assert.Empty(log.Errors);
    }

    [Fact]
    public void TheErrorsAreBoundedToTheLatest()
    {
        var log = new FfmpegLog();
        for (var i = 0; i < 10_000; i++) log.Add($"[aac @ 0x1] [error] decode error {i}");

        Assert.InRange(log.Errors.Length, FfmpegLog.MaxErrorChars - 40, FfmpegLog.MaxErrorChars);
        Assert.EndsWith("decode error 9999", log.Errors);
        Assert.DoesNotContain("decode error 0;", log.Errors);

        log.Add("[error] " + new string('x', FfmpegLog.MaxErrorChars * 2));
        Assert.Equal(new string('x', FfmpegLog.MaxErrorChars), log.Errors);
    }

    [Fact]
    public void TheInputIsKnownAtTheStreamMappingOrTheEnd()
    {
        var mapped = new FfmpegLog();
        Assert.False(mapped.WaitForInput(TimeSpan.Zero));
        mapped.Add("[info] Stream mapping:");
        Assert.True(mapped.WaitForInput(TimeSpan.Zero));

        var ended = new FfmpegLog();
        ended.Add(null);
        Assert.True(ended.WaitForInput(TimeSpan.Zero));
    }
}
