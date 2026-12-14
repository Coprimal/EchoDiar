using EchoDiar.AI.Cloud;
using EchoDiar.Core;
using EchoDiar.Core.Audio;
using EchoDiar.Core.Settings;

// Linux twins of windows/src/EchoDiar.Platform/Audio (AudioCompressor.cs is linked). Same public API; until each owner
// task lands, queries report "unavailable" (false, empty, null) and starts or encodes fail the way their contract
// documents, with a "not available on Linux yet" message. Nothing here throws on the startup path.
namespace EchoDiar.Platform.Audio;

public enum AudioEncodeFailure
{
    SourceUnreadable,
    SettingRejected,
    Encode,
}

public sealed class AudioEncodeException(AudioEncodeFailure failure, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public AudioEncodeFailure Failure { get; } = failure;
}

// LINUX-STUB: 6.2
/// <summary>
/// Decoding fails with an <see cref="IOException"/> (the <see cref="IAudioDecoder"/> contract), encoding with an
/// <see cref="AudioEncodeException"/>, so the linked <see cref="AudioCompressor"/> keeps the CAF.
/// </summary>
public sealed class MediaFoundationAudio : IAudioDecoder, IAudioExporter
{
    public const int EncodeSampleRate = 48_000;

    public static readonly IReadOnlyList<int> BitratesKbps = [96, 128, 160, 192];

    private const string DecodeUnavailable = "Audio decoding is not available on Linux yet.";
    private const string EncodeUnavailable = "AAC encoding is not available on Linux yet.";

    public static void EncodeAac(string cafPath, string outPath, int? channel, int kbps) =>
        throw new AudioEncodeException(AudioEncodeFailure.Encode, EncodeUnavailable);

    public static IReadOnlyList<int> AacBytesPerSecond(int sampleRate, int channels) => [];

    /// <summary>The nearest of <see cref="BitratesKbps"/>; a tie takes the higher one.</summary>
    public static int SnapKbps(int kbps) =>
        BitratesKbps.OrderBy(rate => Math.Abs((long)rate - kbps)).ThenByDescending(rate => rate).First();

    public int ChannelCount(string path) => throw new IOException(DecodeUnavailable);

    public double Duration(string path) => throw new IOException(DecodeUnavailable);

    public float[] DecodeToMono16k(string path, int channel) => throw new IOException(DecodeUnavailable);

    public double ExportMonoAac(string source, int channel, TimeRange? range, string destination, CancellationToken cancellationToken) =>
        throw new AudioEncodeException(AudioEncodeFailure.Encode, EncodeUnavailable);

    public static double EncodeMonoAacMix(
        IReadOnlyList<(string Path, int Channel)> sources, string destination, Action<double>? progress,
        CancellationToken cancellationToken) =>
        throw new AudioEncodeException(AudioEncodeFailure.Encode, EncodeUnavailable);

    /// <summary>No levels: no waveform.</summary>
    public float[] Levels(string source, int channel, double window, CancellationToken cancellationToken) => [];
}

// LINUX-STUB: 6.3
public sealed class AudioPlayer : IDisposable
{
    /// <summary>Throws: the App's playback shows "Could not open the audio" with this message.</summary>
    public AudioPlayer(string path, PlaybackChannels channels) =>
        throw new PlatformNotSupportedException("Audio playback is not available on Linux yet.");

    public event Action<Exception?>? Ended { add { } remove { } }

    public double Duration => 0;

    public double Position => 0;

    public bool IsPlaying => false;

    public void Play()
    {
    }

    public void Pause()
    {
    }

    public void Seek(double seconds)
    {
    }

    public void SetChannels(PlaybackChannels channels)
    {
    }

    public void Dispose()
    {
    }
}

// LINUX-STUB: 7.3
public static class BrowserWindowTitle
{
    public static Task<string?> TitleAsync(AudioProcessGroup group) => Task.FromResult<string?>(null);
}

public sealed record DetectedMeeting(MeetingApp App, AudioProcessGroup Group, int Pid)
{
    public string Name => App.Name;

    public string Exe => Group.Exe;

    public int RootPid => Group.RootPid;
}

// LINUX-STUB: 12.4
/// <summary>Detects nothing: no meeting is ever reported.</summary>
public sealed class MeetingDetector : IDisposable
{
    public MeetingDetector(IReadOnlyList<MeetingApp>? apps = null) => Apps = apps ?? MeetingApps.Known;

    public event Action<DetectedMeeting>? Detected { add { } remove { } }

    public event Action<DetectedMeeting>? Ended { add { } remove { } }

    public Action<string>? Log { get; set; }

    public IReadOnlyList<MeetingApp> Apps { get; }

    public void Start()
    {
    }

    public void Stop()
    {
    }

    public void Dispose()
    {
    }
}
