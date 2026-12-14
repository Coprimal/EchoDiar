namespace EchoDiar.Linux.Core.Audio;

/// <summary>A Pulse sink or source as routes compare it: a remove and re-add under the same name gets a new index, and
/// the streams on the old one have ended.</summary>
public readonly record struct AudioDevice(string Name, uint Index)
{
    public override string ToString() => $"{Name} (#{Index})";
}

/// <summary>A Pulse source (an input).</summary>
/// <param name="Description">The display name (the name when the source has none).</param>
/// <param name="Muted">Muted, or its volume at 0 (<see cref="AudioRoutes.IsSilent"/>).</param>
/// <param name="IsMonitor">A sink's monitor (what it plays), not a microphone.</param>
public sealed record AudioSource(string Name, uint Index, string Description, bool Muted, bool IsMonitor)
{
    public AudioDevice Device => new(Name, Index);
}

/// <summary>The audio graph now: the server's defaults (null when none) and the sinks and sources.</summary>
public sealed record AudioGraph(
    string? DefaultSink, string? DefaultSource, IReadOnlyList<AudioDevice> Sinks, IReadOnlyList<AudioSource> Sources);

/// <summary>The input in use, the output (the default sink) and whether that input is muted.</summary>
public readonly record struct AudioRouteState(AudioDevice? Input, AudioDevice? Output, bool InputMuted)
{
    public override string ToString() =>
        $"input {Input?.ToString() ?? "none"}, output {Output?.ToString() ?? "none"}, muted {InputMuted}";
}

/// <summary>What a route evaluation raises (the IAudioRouteSource events).</summary>
[Flags]
public enum AudioRouteEvents
{
    None = 0,
    OutputChanged = 1,
    InputChanged = 2,
    InputLost = 4,
    InputMuteChanged = 8,
}

/// <summary>
/// The route rules of the Linux AudioRouteMonitor, as on Windows: the input in use is the picked source while it
/// exists, else the default source unless that is a sink's monitor (no microphone, as MicCapture refuses it); the output
/// is the default sink. Pure: the graph is read by the caller.
/// </summary>
public static class AudioRoutes
{
    /// <summary>PA_VOLUME_NORM: 100 % on Pulse's cubic volume scale, which is the slider position.</summary>
    public const uint VolumeNorm = 0x10000;

    /// <summary>A slider position at or below it counts as muted (Windows' SilentVolume).</summary>
    private const double SilentVolume = 0.001;

    /// <summary>Muted, or every channel's volume at 0 (a slider position of at most 0.1 %).</summary>
    public static bool IsSilent(bool mute, uint maxChannelVolume) => mute || maxChannelVolume <= SilentVolume * VolumeNorm;

    /// <summary>The routes of <paramref name="graph"/>; <paramref name="pinnedSource"/> is the picked mic (null: the default).</summary>
    public static AudioRouteState Resolve(AudioGraph graph, string? pinnedSource)
    {
        var input = (pinnedSource is null ? null : graph.Sources.FirstOrDefault(s => s.Name == pinnedSource))
            ?? graph.Sources.FirstOrDefault(s => s.Name == graph.DefaultSource && !s.IsMonitor);
        var output = graph.Sinks.Where(s => s.Name == graph.DefaultSink).Select(s => (AudioDevice?)s).FirstOrDefault();
        return new AudioRouteState(input?.Device, output, input?.Muted ?? false);
    }

    /// <summary>
    /// The events from <paramref name="before"/> to <paramref name="now"/>, read from <paramref name="graph"/>.
    /// <c>InputLost</c> when no source has the name of the input in use any more (the engine then opens the default
    /// mic), else <c>InputChanged</c> when another input, or the same one re-added under a new index, is in use (the
    /// engine reopens the picked mic by name). <paramref name="reconnected"/>: the server connection was replaced since
    /// <paramref name="before"/>, so every stream on it ended: an input or output that still exists is reported as
    /// changed, and the engine reopens it.
    /// </summary>
    public static AudioRouteEvents Compare(AudioRouteState before, AudioRouteState now, AudioGraph graph, bool reconnected)
    {
        var events = AudioRouteEvents.None;
        if (before.Input is { } old && !graph.Sources.Any(s => s.Name == old.Name)) events |= AudioRouteEvents.InputLost;
        else if (now.Input != before.Input || reconnected && now.Input is not null) events |= AudioRouteEvents.InputChanged;
        if (now.Output != before.Output || reconnected && now.Output is not null) events |= AudioRouteEvents.OutputChanged;
        if (now.InputMuted != before.InputMuted) events |= AudioRouteEvents.InputMuteChanged;
        return events;
    }
}
