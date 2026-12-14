using System.Reflection;
using EchoDiar.Linux.Core.Media;
using LibVLCSharp.Shared;

namespace EchoDiar.Platform.Interop;

/// <summary>
/// The libVLC instances of the Linux platform code (the audio player and the video probe), each created on first use
/// and never disposed. libVLC itself is found through <c>LD_LIBRARY_PATH</c>: the bundle's <c>vlc/lib</c> (Program.cs
/// restarts the app with it), else the system's. Uno's MediaPlayerElement gets its instance from <see cref="Create"/>
/// too (the app seeds it). A failed load is kept: libVLC does not appear while the app runs.
/// </summary>
/// <remarks>
/// One instance per stereo mode: libVLC 3 resets an output stream's stereo mode to the instance's <c>--stereo-mode</c>
/// whenever a stream starts (src/audio_output/dec.c), so a mode set on a stopped player is lost; set on a playing one it
/// applies (checked in the build VM, task 6.3).
/// </remarks>
public static class LibVlc
{
    /// <summary>libVLC's stereo modes (vlc_aout.h <c>AOUT_VAR_CHAN_*</c>, 3.0); Mono is not in LibVLCSharp's enum.</summary>
    public const AudioOutputChannel Stereo = AudioOutputChannel.Stereo;

    /// <summary>All channels mixed, (L + R) / 2, in both ears.</summary>
    public const AudioOutputChannel Mono = (AudioOutputChannel)7;

    private static readonly Lazy<LibVLC> MonoInstance = new(() => Create(Mono));
    private static readonly Lazy<LibVLC> StereoInstance = new(() => Create(Stereo));

    /// <summary>An instance whose players start in <paramref name="mode"/> (<see cref="Mono"/> or <see cref="Stereo"/>).</summary>
    public static LibVLC WithStereoMode(AudioOutputChannel mode) => mode == Mono ? MonoInstance.Value : StereoInstance.Value;

    /// <summary>
    /// A new instance with <paramref name="arguments"/>, named EchoDiar for PulseAudio/PipeWire (<see cref="VlcOptions"/>)
    /// before it makes any player: a player opens its audio output, which reads the name, when it is created.
    /// </summary>
    public static LibVLC Create(string[] arguments)
    {
        LibVLCSharp.Shared.Core.Initialize();
        var vlc = new LibVLC(arguments);
        vlc.SetUserAgent(VlcOptions.Name, VlcOptions.Name);
        var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "";
        vlc.SetAppId(VlcOptions.AppId, version, VlcOptions.AppId);
        return vlc;
    }

    private static LibVLC Create(AudioOutputChannel mode) => Create(VlcOptions.AudioPlayer((int)mode));
}
