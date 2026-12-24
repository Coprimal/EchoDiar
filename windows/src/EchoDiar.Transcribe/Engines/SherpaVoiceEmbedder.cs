using System.Reflection;
using System.Runtime.InteropServices;
using EchoDiar.Core;
using EchoDiar.Core.Models;
using SherpaOnnx;

namespace EchoDiar.Transcribe.Engines;

public enum ClipVoiceKind
{
    /// <summary>The clip has one voice.</summary>
    Vector,
    /// <summary>More than one speaker is heard, so the clip stands for nobody.</summary>
    SeveralVoices,
    NoVoice,
}

/// <summary>What a voice embedder heard in one clip (Swift <c>ClipVoice</c>).</summary>
/// <param name="Vector">Finite, not zero, not normalized; null unless <see cref="ClipVoiceKind.Vector"/>.</param>
public sealed record ClipVoice(ClipVoiceKind Kind, float[]? Vector = null);

/// <summary>Turns clips of speech into vectors that are alike when the voice is the same (Swift <c>VoiceEmbedder</c>).</summary>
public interface IVoiceEmbedder
{
    /// <summary>Vectors are compared only when their embedder ids are equal.</summary>
    string Id { get; }

    /// <summary>
    /// One result per clip (16 kHz mono samples), in order. Loads the model once for all clips and frees it before
    /// returning. Runs outside <see cref="ModelLoadGate"/> (see its remarks), so the app makes one call at a time.
    /// </summary>
    /// <param name="clips">Enumerated once, on a background thread, holding one clip at a time: a meeting's clips together
    /// take up to 80 MB.</param>
    Task<IReadOnlyList<ClipVoice>> EmbedAsync(IEnumerable<float[]> clips, CancellationToken cancellationToken);
}

/// <summary>Why a speaker of a recording has no voice (Swift <c>MissingVoice</c>).</summary>
public enum MissingVoice
{
    /// <summary>The speaker's clips miss the clip limits, so none was embedded.</summary>
    TooLittleSpeech,
    /// <summary>The clips left after the embedder miss them, and it dropped at least one for several voices.</summary>
    SeveralVoices,
    NoVoice,
}

/// <summary>One speaker of a recording (Swift <c>HeardSpeaker</c>).</summary>
/// <param name="Clips">The clips that stand for them, also those the embedder then dropped.</param>
/// <param name="Voice">Null when <paramref name="Missing"/> says why there is none.</param>
public sealed record HeardSpeaker(
    IReadOnlyList<VoiceMatching.Clip> Clips, VoiceMatching.SpeakerVoice? Voice, MissingVoice? Missing);

public static class VoiceEmbedderExtensions
{
    /// <summary>
    /// The voices of the speakers <paramref name="labels"/> of a recording (null = all), in one
    /// <see cref="IVoiceEmbedder.EmbedAsync"/> call for all their clips, or none when nobody has enough speech (Swift
    /// <c>VoiceEmbedder.voices</c>).
    /// </summary>
    /// <param name="segments">The system segments of every speaker by label, also of those not in
    /// <paramref name="labels"/>: a clip must not overlap them.</param>
    /// <param name="channelPath">The system channel (mono 16 kHz CAF), of which only the clips are read.</param>
    public static async Task<Dictionary<string, HeardSpeaker>> VoicesAsync(
        this IVoiceEmbedder embedder, IReadOnlyDictionary<string, List<VoiceMatching.Clip>> segments,
        string channelPath, double duration, CancellationToken cancellationToken, IReadOnlySet<string>? labels = null)
    {
        var speakers = await Task.Run(() => (labels ?? segments.Keys).Order(StringComparer.Ordinal)
            .Select(label => (Label: label, Clips: VoiceMatching.SelectClips(
                segments.GetValueOrDefault(label) ?? [],
                segments.Where(s => s.Key != label).SelectMany(s => s.Value).ToList(), duration)))
            .ToList(), cancellationToken).ConfigureAwait(false);
        var enough = speakers.Where(s => VoiceMatching.IsEnoughSpeech(s.Clips)).SelectMany(s => s.Clips).ToList();
        var heard = enough.Count == 0 ? [] : await embedder.EmbedAsync(
            enough.Select(clip => MonoAudio.Read(channelPath, clip.Start, clip.End)), cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<string, HeardSpeaker>();
        var next = 0;
        foreach (var (label, clips) in speakers)
        {
            if (!VoiceMatching.IsEnoughSpeech(clips))
            {
                result[label] = new HeardSpeaker(clips, null, MissingVoice.TooLittleSpeech);
                continue;
            }
            result[label] = Heard(clips, heard.Skip(next).Take(clips.Count).ToList());
            next += clips.Count;
        }
        return result;
    }

    private static HeardSpeaker Heard(List<VoiceMatching.Clip> clips, List<ClipVoice> heard)
    {
        var left = clips.Where((_, i) => heard[i].Kind == ClipVoiceKind.Vector).ToList();
        if (!VoiceMatching.IsEnoughSpeech(left))
        {
            var several = heard.Any(h => h.Kind == ClipVoiceKind.SeveralVoices);
            return new HeardSpeaker(clips, null, several ? MissingVoice.SeveralVoices : MissingVoice.NoVoice);
        }
        var voice = VoiceMatching.Combine(heard.Select(h => h.Vector).OfType<float[]>().ToList());
        return new HeardSpeaker(clips, voice, voice is null ? MissingVoice.NoVoice : null);
    }
}

/// <summary>
/// The CAM++ speaker embedding of the installed diarizer (<see cref="ModelEntry.ExtraFiles"/>) through sherpa-onnx.
/// It cannot tell that a clip holds several voices, so it never gives <see cref="ClipVoiceKind.SeveralVoices"/>, unlike
/// macOS: only the agreement of a speaker's clips (<see cref="VoiceMatching.Combine"/>) can show it. Nor does it look for
/// speech: a silent clip gives a vector too.
/// </summary>
/// <param name="entry">The <c>sherpa-pyannote-3</c> catalog entry.</param>
/// <param name="folder"><c>Models/&lt;id&gt;/</c>.</param>
public sealed class SherpaVoiceEmbedder(ModelEntry entry, string folder) : IVoiceEmbedder
{
    /// <summary>
    /// Raise it by hand whenever the clip selection (<see cref="VoiceMatching.SelectClips"/>), what is done to a clip
    /// here or the averaging (<see cref="VoiceMatching.Combine"/>) changes: vectors from before are then never compared
    /// with new ones.
    /// </summary>
    private const int Processing = 2;

    private readonly ModelExtraFiles _model = entry.ExtraFiles
        ?? throw new ArgumentException($"{entry.Id} has no speaker embedding", nameof(entry));

    public string Id => $"{Path.GetFileNameWithoutExtension(_model.Files[0])}@{_model.Revision}#{Processing}";

    public Task<IReadOnlyList<ClipVoice>> EmbedAsync(IEnumerable<float[]> clips, CancellationToken cancellationToken) =>
        Task.Run<IReadOnlyList<ClipVoice>>(() =>
        {
            using var extractor = Load(Path.Combine(folder, _model.Files[0]));
            var voices = new List<ClipVoice>();
            foreach (var clip in clips)
            {
                cancellationToken.ThrowIfCancellationRequested();
                voices.Add(Voice(extractor, clip));
            }
            return voices;
        }, cancellationToken);

    /// <summary>The checks of <see cref="SpeechGate.TryLoad(int)"/>, but a model that cannot be loaded throws.</summary>
    private static SpeakerEmbeddingExtractor Load(string modelPath)
    {
        // A model sherpa cannot read aborts the process in onnxruntime: open it here first (throws when missing too).
        using (File.OpenRead(modelPath)) { }
        // sherpa's C# API passes the path in the ANSI code page and its native side reads it as UTF-8.
        if (OperatingSystem.IsWindows() && modelPath.Any(c => c > 127))
        {
            throw new IOException($"sherpa-onnx cannot open a non-ASCII path: {modelPath}");
        }
        // One thread (sherpa's default), as it can run beside a live recording.
        var extractor = new SpeakerEmbeddingExtractor(new SpeakerEmbeddingExtractorConfig { Model = modelPath });
        // sherpa does not throw for a config it rejects: it gives an extractor without a handle, and using it crashes.
        if (IsOpen(extractor)) return extractor;
        extractor.Dispose();
        throw new IOException($"sherpa-onnx could not open the speaker embedding model: {modelPath}");
    }

    /// <summary>As <see cref="SpeechGate.IsOpen"/>: the handle is private, and a missing field counts as not open.</summary>
    private static bool IsOpen(SpeakerEmbeddingExtractor extractor) =>
        typeof(SpeakerEmbeddingExtractor).GetField("_handle", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(extractor)
            is HandleRef handle && handle.Handle != IntPtr.Zero;

    private static ClipVoice Voice(SpeakerEmbeddingExtractor extractor, float[] clip)
    {
        using var stream = extractor.CreateStream();
        stream.AcceptWaveform((int)MonoAudio.SampleRate, clip);
        stream.InputFinished();
        // Compute reads past its buffer when no frame is ready.
        if (!extractor.IsReady(stream)) return new ClipVoice(ClipVoiceKind.NoVoice);
        var vector = extractor.Compute(stream);
        return vector.All(float.IsFinite) && vector.Any(v => v != 0)
            ? new ClipVoice(ClipVoiceKind.Vector, vector)
            : new ClipVoice(ClipVoiceKind.NoVoice);
    }
}
