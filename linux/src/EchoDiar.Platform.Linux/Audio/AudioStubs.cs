using EchoDiar.AI.Cloud;
using EchoDiar.Core;
using EchoDiar.Core.Audio;
using EchoDiar.Core.Settings;

// Linux twins of windows/src/EchoDiar.Platform/Audio (AudioCompressor.cs is linked). Same public API; until each owner
// task lands, queries report "unavailable" (false, empty, null) and starts or encodes fail the way their contract
// documents, with a "not available on Linux yet" message. Nothing here throws on the startup path.
namespace EchoDiar.Platform.Audio;

// LINUX-STUB: 5.2
public sealed class MicCapture : ICaptureSource
{
    public MicCapture(string? endpointId = null)
    {
    }

    public event Action<Exception>? Failed { add { } remove { } }

    public string Name => "";

    public int SampleRate => 0;

    public string? Format => null;

    /// <summary>Opening errors are thrown here (<see cref="ICaptureSource.Start"/>): no microphone capture yet.</summary>
    public void Start(Action<ReadOnlySpan<float>, long, int> onSamples) =>
        throw new PlatformNotSupportedException("Microphone capture is not available on Linux yet.");

    public void Stop()
    {
    }

    public void Dispose()
    {
    }
}

// LINUX-STUB: 5.2
public sealed class LoopbackCapture : ICaptureSource
{
    private LoopbackCapture(string name) => Name = name;

    public static LoopbackCapture ForProcessTree(int pid, string? name = null) => new(name ?? "");

    public static LoopbackCapture AllExcept(int ownPid) => new("");

    public static LoopbackCapture Endpoint() => new("");

    public string Name { get; }

    public event Action<Exception>? Failed { add { } remove { } }

    public int SampleRate => 0;

    /// <summary>Opening errors are thrown here (<see cref="ICaptureSource.Start"/>): no system audio capture yet.</summary>
    public void Start(Action<ReadOnlySpan<float>, long, int> onSamples) =>
        throw new PlatformNotSupportedException("System audio capture is not available on Linux yet.");

    public void Stop()
    {
    }

    public void Dispose()
    {
    }
}

public readonly record struct AudioInputDevice(string Id, string Name);

// LINUX-STUB: 5.3
public sealed class AudioRouteMonitor : IAudioRouteSource, IDisposable
{
    public event Action? OutputChanged { add { } remove { } }

    public event Action? InputChanged { add { } remove { } }

    public event Action? InputLost { add { } remove { } }

    public event Action? InputMuteChanged { add { } remove { } }

    public bool InputMuted => false;

    public Action<string>? Log { get; set; }

    /// <summary>False: not listening for route changes.</summary>
    public bool Start(string? inputEndpointId) => false;

    public void Stop()
    {
    }

    public void Dispose()
    {
    }

    public static IReadOnlyList<AudioInputDevice> ListInputDevices() => [];
}

// LINUX-STUB: 5.3
public static class AudioSessions
{
    public static IReadOnlyList<AudioProcessGroup> Groups() => [];

    public static bool IsPlayingOutput(int rootPid) => false;
}

// LINUX-STUB: 5.3
public sealed class ProcessActivityWatch : IDisposable
{
    public ProcessActivityWatch(int rootPid) => RootPid = rootPid;

    public int RootPid { get; }

    public bool IsRunningInput => false;

    public bool IsRunningOutput => false;

    public bool IsRunning => IsRunningInput || IsRunningOutput;

    public event Action<ProcessActivityWatch>? Changed { add { } remove { } }

    public Action<string>? Log { get; set; }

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
