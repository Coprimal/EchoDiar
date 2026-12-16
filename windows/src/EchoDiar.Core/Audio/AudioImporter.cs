using EchoDiar.Core.Model;

namespace EchoDiar.Core.Audio;

/// <summary>
/// Imports an audio file (anything the injected <see cref="IAudioDecoder"/> reads) as a new conversation laid
/// out like a finished recording (Swift <c>AudioImporter</c>), so compression and transcription treat it as one:
/// <c>audio.caf</c> in the recorder's format (2-channel Int16 16 kHz, see <see cref="ChannelWriter"/>) with ch0 "Me"
/// silent and ch1 every source channel averaged to mono, a <c>stopped</c> <c>session.json</c> and a <c>ready</c>
/// <c>conversation.json</c>.
/// </summary>
/// <remarks>
/// The folder is built as <c>.import-&lt;uuid&gt;</c> in the conversations root (a leading dot: the library scan and launch
/// recovery skip it) and renamed to the session's <see cref="RecordingSession.FolderName"/> once complete. On any failure,
/// including cancellation, the staging folder is deleted. Staging folders left by a crash are deleted at the start of the
/// next import; those of imports still running in this process are kept, so imports may run concurrently.
/// <para>
/// Memory: <see cref="IAudioDecoder.DecodeToMono16k"/> decodes a whole channel at once (the source is decoded once per
/// channel), so an import holds the mix plus the channel being added, and the decoder may hold its own copies while it
/// runs: three to four 16 kHz Float32 arrays of the file's length, about 230 MB per hour of audio each. The CAF is then
/// written in chunks.
/// </para>
/// </remarks>
public sealed class AudioImporter(IAudioDecoder decoder)
{
    public const string StagingPrefix = ".import-";

    private const string CafFileName = "audio.caf";
    private const int ChunkFrames = 8_192;

    /// <summary>Staging folder names of the imports running in this process.</summary>
    private static readonly HashSet<string> Running = [];
    private static readonly Lock RunningLock = new();

    /// <summary>
    /// Decodes <paramref name="path"/> off the caller's thread into a new conversation folder in
    /// <paramref name="conversationsRoot"/> and returns its conversation, with <see cref="Conversation.Folder"/> set to the
    /// final folder. Title: the file name without its extension (an empty one gives the default title).
    /// <c>createdAt</c> (and the session's <c>startedAt</c>, hence the folder name): the time of the import, so it lists
    /// as the newest conversation. <paramref name="language"/> is the session's language marker at 0, as a recording's.
    /// Decoder failures throw <see cref="IOException"/> or <see cref="InvalidDataException"/> (also for a file with no
    /// audio); cancellation throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public Task<Conversation> ImportFileAsync(
        string path, string conversationsRoot, string language = "auto", CancellationToken cancellationToken = default) =>
        Task.Run(() => ImportFile(path, conversationsRoot, language, cancellationToken), cancellationToken);

    private Conversation ImportFile(string path, string root, string language, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(root);
        var stagingName = StagingPrefix + Guid.NewGuid().ToString("D").ToLowerInvariant();
        lock (RunningLock) Running.Add(stagingName);
        try
        {
            RemoveStale(root);
            var staging = Path.Combine(root, stagingName);
            try
            {
                Directory.CreateDirectory(staging);
                var name = Path.GetFileNameWithoutExtension(path).Trim();
                var session = new RecordingSession
                {
                    State = SessionState.Stopped,
                    TapMode = TapMode.Global,
                    LanguageMarkers = [new() { FileTime = 0, Language = language }],
                    AudioFileName = CafFileName,
                    Title = name.Length == 0 ? null : name,
                };
                var duration = Decode(path, Path.Combine(staging, session.AudioFileName), cancellationToken);
                session.Write(staging);
                var conversation = Conversation.FromSession(session, staging, duration);
                // The file name is a default title, not the user's: the AI (or the first summary) may replace it.
                conversation.CustomTitle = false;
                conversation.SizeBytes = LibraryStore.SizeOnDisk(staging);
                conversation.Write();
                cancellationToken.ThrowIfCancellationRequested();
                var folder = session.Folder(root);
                Directory.Move(staging, folder);
                conversation.Folder = folder;
                return conversation;
            }
            catch
            {
                TryDelete(staging);
                throw;
            }
        }
        finally
        {
            lock (RunningLock) Running.Remove(stagingName);
        }
    }

    /// <summary>Deletes <c>.import-*</c> entries of <paramref name="root"/> that no running import owns (left by a crash).</summary>
    private static void RemoveStale(string root)
    {
        string[] live;
        lock (RunningLock) live = [.. Running];
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true };
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateDirectories(root, StagingPrefix + "*", options).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (name.StartsWith(StagingPrefix, StringComparison.Ordinal) && !live.Contains(name)) TryDelete(entry);
        }
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left behind, as Swift's `try?`; the next import deletes it.
        }
    }

    // Decoding

    /// <summary>
    /// Writes <paramref name="source"/> as a recorder-format CAF at <paramref name="destination"/>: every channel
    /// averaged to mono 16 kHz on the system channel, the mic channel silent. Returns the seconds written. The writer is
    /// closed when this returns, so the folder can be measured, moved or deleted.
    /// </summary>
    private double Decode(string source, string destination, CancellationToken cancellationToken)
    {
        var mix = Mix(source, cancellationToken);
        if (mix.Length == 0) throw new InvalidDataException($"{Path.GetFileName(source)} decodes to no audio");
        const int fileChannels = ChannelWriter.ChannelCount;
        var interleaved = new short[ChunkFrames * fileChannels];
        using (var writer = new CafFile.Writer(destination, ChannelWriter.SampleRate, fileChannels, CafFile.SampleFormat.Int16))
        {
            for (var offset = 0; offset < mix.Length; offset += ChunkFrames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var frames = Math.Min(ChunkFrames, mix.Length - offset);
                for (var i = 0; i < frames; i++)
                {
                    interleaved[i * fileChannels + RecordingSession.Channel.Mic] = 0;
                    // As ChannelWriter.WriteStaged converts.
                    interleaved[i * fileChannels + RecordingSession.Channel.System] =
                        (short)Math.Clamp(MathF.Round(mix[offset + i] * 32_767f), -32_768f, 32_767f);
                }
                writer.Append(interleaved.AsSpan(0, frames * fileChannels));
            }
        }
        return mix.Length / ChannelWriter.SampleRate;
    }

    /// <summary>The average of every channel of <paramref name="source"/>, 16 kHz mono; a shorter channel adds silence.</summary>
    private float[] Mix(string source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var channels = decoder.ChannelCount(source);
        if (channels <= 0) throw new InvalidDataException($"{Path.GetFileName(source)} has no audio channels");
        var first = decoder.DecodeToMono16k(source, 0);
        if (channels == 1) return first;
        // The decoder's arrays are not ours to change: sum into a copy.
        var mix = (float[])first.Clone();
        for (var channel = 1; channel < channels; channel++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var samples = decoder.DecodeToMono16k(source, channel);
            if (samples.Length > mix.Length) Array.Resize(ref mix, samples.Length);
            for (var i = 0; i < samples.Length; i++) mix[i] += samples[i];
        }
        var scale = 1f / channels;
        for (var i = 0; i < mix.Length; i++) mix[i] *= scale;
        return mix;
    }
}
