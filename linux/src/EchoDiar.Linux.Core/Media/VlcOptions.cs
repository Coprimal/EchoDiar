namespace EchoDiar.Linux.Core.Media;

/// <summary>
/// The arguments and the identity of EchoDiar's libVLC instances: the audio player's, and the one Uno's
/// MediaPlayerElement uses for the video pane. EchoDiar never sets the mute or the volume of a libVLC stream:
/// WirePlumber saves both per stream key and restores them on every later stream with that key, also in other apps.
/// </summary>
public static class VlcOptions
{
    /// <summary>PulseAudio/PipeWire <c>application.name</c> (libVLC's user agent): what GNOME's sound settings show.</summary>
    public const string Name = "EchoDiar";

    /// <summary><c>application.id</c> and <c>application.icon_name</c>: the app id of the .desktop entry.</summary>
    public const string AppId = "dinh.thi.EchoDiar";

    /// <summary>
    /// A <c>--role</c> value libVLC's pulse output does not map, so its stream gets no <c>media.role</c> (pulse.c
    /// <c>str_map</c>). WirePlumber's stream-restore keys a stream by <c>media.role</c> before <c>application.id</c>:
    /// libVLC's default role (video, PipeWire "Movie") or any other mapped role (music: "Music") shares its saved volume
    /// and mute with every other app of that role. Without a role the key is EchoDiar's own app id.
    /// </summary>
    public const string NoRole = "--role=none";

    /// <summary>The audio player's instance: audio only, starting in <paramref name="stereoMode"/> (libVLC's <c>AOUT_VAR_CHAN_*</c>).</summary>
    public static string[] AudioPlayer(int stereoMode) => ["--no-video", $"--stereo-mode={stereoMode}", NoRole];

    /// <summary>
    /// The video pane's instance: Uno's own arguments (<paramref name="unoArguments"/>), then no audio at all (the
    /// pane's picture is silent by design, the conversation's audio plays from <c>AudioPlayer</c>), so no audio stream
    /// exists to mute and nothing is saved for it; its audio output is the dummy one (no PulseAudio client).
    /// </summary>
    public static string[] VideoPane(IEnumerable<string> unoArguments) =>
        [.. unoArguments.Where(argument => !IsAudioArgument(argument)), "--no-audio", "--aout=adummy", NoRole];

    /// <summary>An argument that would give the video instance audio back, or pick an output: dropped.</summary>
    private static bool IsAudioArgument(string argument) =>
        argument is "--audio" or "--no-audio" || argument.StartsWith("--aout=", StringComparison.Ordinal) ||
        argument.StartsWith("--role=", StringComparison.Ordinal);
}
