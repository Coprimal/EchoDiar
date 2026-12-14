using System.Globalization;

namespace EchoDiar.Linux.Core.Media;

/// <summary>
/// The two ffmpeg commands of the Linux <c>MediaFoundationAudio</c>: ffmpeg is only the codec at each end. Channel
/// picking, ranges, mixing and resampling stay in managed code, as on Windows, so no filter string is ever built.
/// </summary>
public static class FfmpegAudio
{
    /// <summary>
    /// Decodes the first audio stream of <paramref name="path"/> (any container of <see cref="FfmpegFormats.Audio"/>; an
    /// mp4's video is ignored) to standard output as a 32-bit float WAV stream at the file's own rate and channels.
    /// </summary>
    public static FfmpegCommand Decode(string path) =>
        new FfmpegCommand().Options(FfmpegLog.Options).Input(path, FfmpegFormats.Audio)
            .Options("-map", "0:a:0", "-c:a", "pcm_f32le", "-f", "wav").OutputPipe();

    /// <summary>
    /// Encodes interleaved 16-bit little-endian PCM at <paramref name="sampleRate"/> and <paramref name="channels"/>
    /// from standard input to AAC-LC at <paramref name="kbps"/> (total) in an MPEG-4 audio file at
    /// <paramref name="destination"/> (replaced when it exists), whatever its extension.
    /// </summary>
    public static FfmpegCommand EncodeAac(string destination, int sampleRate, int channels, int kbps)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(kbps);
        return new FfmpegCommand().Options(FfmpegLog.Options)
            .Options("-ar", Number(sampleRate), "-ac", Number(channels)).InputPipe("s16le")
            .Options("-map", "0:a", "-c:a", "aac", "-profile:a", "aac_low", "-b:a", $"{Number(kbps)}k", "-f", "ipod")
            .Output(destination);
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
