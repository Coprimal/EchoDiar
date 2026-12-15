using EchoDiar.Linux.Core.Media;

namespace EchoDiar.Linux.Tests.Media;

// The decode and encode argv the audio twin runs: the decoder must emit the float WAV stream the reader parses, from
// the first audio stream only; the encoder must read the PCM layout the twin writes and replace the destination. Each
// input may only be opened as a real audio container (or the raw PCM pipe) over its own protocol: a playlist or concat
// list named .mp3/.wav would otherwise make ffmpeg read other local files or URLs.
public sealed class FfmpegAudioTests
{
    private const string Ffmpeg = "/opt/echodiar/ffmpeg";

    [Fact]
    public void DecodeWritesTheFirstAudioStreamAsFloatWavToStdout()
    {
        var argv = FfmpegAudio.Decode("/home/me/-call.mp4").StartInfo(Ffmpeg).ArgumentList.ToList();

        Assert.Equal(["-protocol_whitelist", "file", "-format_whitelist",
            "mov,mp4,m4a,3gp,3g2,mj2,wav,aiff,mp3,caf,aac,flac,ogg,matroska,webm", "-i", "/home/me/-call.mp4"],
            argv.Skip(argv.IndexOf("-i") - 4).Take(6));
        Assert.Single(argv, "-i");
        Assert.Equal(["-map", "0:a:0", "-c:a", "pcm_f32le", "-f", "wav", "pipe:1"], argv.Skip(argv.IndexOf("-map")));
        Assert.Equal("level+info", argv[argv.LastIndexOf("-loglevel") + 1]);
        Assert.Contains("-nostdin", argv);
    }

    [Fact]
    public void EncodeReadsPcm16FromStdinAndReplacesTheDestination()
    {
        var argv = FfmpegAudio.EncodeAac("/tmp/out dir/audio.m4a", 48_000, 2, 128).StartInfo(Ffmpeg).ArgumentList.ToList();

        var input = argv.IndexOf("-i");
        Assert.Equal(["-ar", "48000", "-ac", "2", "-protocol_whitelist", "pipe", "-format_whitelist", "s16le", "-f", "s16le",
            "-i", "pipe:0"], argv.Skip(input - 10).Take(12));
        Assert.Single(argv, "-i");
        Assert.Equal("128k", argv[argv.IndexOf("-b:a") + 1]);
        Assert.Equal("aac", argv[argv.IndexOf("-c:a") + 1]);
        Assert.Equal("ipod", argv[argv.LastIndexOf("-f") + 1]);
        Assert.Equal("/tmp/out dir/audio.m4a", argv[^1]);
        Assert.Contains("-y", argv);
    }

    [Theory]
    [InlineData(0, 2, 96)]
    [InlineData(48_000, 0, 96)]
    [InlineData(48_000, 2, 0)]
    public void EncodeRejectsAnEmptyLayout(int rate, int channels, int kbps) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => FfmpegAudio.EncodeAac("/tmp/a.m4a", rate, channels, kbps));
}
