using System.ComponentModel;
using EchoDiar.Core;
using EchoDiar.Core.Audio;
using EchoDiar.Core.Model;
using EchoDiar.Linux.Core.Media;
using EchoDiar.Platform.Audio;

namespace EchoDiar.Platform.Screen;

/// <summary>Which audio goes into a video export (macOS <c>VideoExporter.Channels</c>).</summary>
public enum VideoExportChannels
{
    Both,
    Mic,
    System,
    None,
}

/// <summary>One channel of an audio file.</summary>
public sealed record VideoExportSource(string Path, int Channel);

/// <summary>
/// A conversation's audio, found on disk (macOS <c>VideoExporter.Audio</c>): the microphone and the system audio, either
/// may be missing.
/// </summary>
public sealed record VideoExportAudio(VideoExportSource? Mic, VideoExportSource? System)
{
    /// <summary>The channels <paramref name="choice"/> takes; null when one of them is missing. Empty for None.</summary>
    public IReadOnlyList<VideoExportSource>? Sources(VideoExportChannels choice) => choice switch
    {
        VideoExportChannels.Both => Mic is not null && System is not null ? [Mic, System] : null,
        VideoExportChannels.Mic => Mic is not null ? [Mic] : null,
        VideoExportChannels.System => System is not null ? [System] : null,
        _ => [],
    };

    /// <summary>
    /// The folder's audio as the transcription finds it (macOS <c>VideoExporter.Audio.find</c>): the session's
    /// <c>audioFileName</c> (<c>audio.caf</c> while not compressed, <c>audio.m4a</c> after); with
    /// <c>audio-mic.m4a</c>, its <c>audio-system.m4a</c> beside it; a stereo file holds ch0 mic and ch1 system, a mono
    /// one is the system audio. Null when there is no audio. Reads the file's header (an m4a through ffmpeg): call off
    /// the UI thread.
    /// </summary>
    public static VideoExportAudio? Find(string folder)
    {
        try
        {
            var name = RecordingSession.Read(folder).AudioFileName;
            if (Existing(folder, name) is not { } path) return null;
            if (name == AudioCompressor.MicFileName)
            {
                var system = Existing(folder, AudioCompressor.SystemFileName);
                return new(new(path, 0), system is null ? null : new(system, 0));
            }
            return ChannelCount(path) switch
            {
                0 => null,
                1 => new(null, new(path, 0)),
                _ => new(new(path, RecordingSession.Channel.Mic), new(path, RecordingSession.Channel.System)),
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
            or global::System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static string? Existing(string folder, string name) =>
        ConversationFiles.AudioPath(folder, name) is { } path && File.Exists(path) ? path : null;

    private static int ChannelCount(string path)
    {
        if (!Path.GetExtension(path).Equals(".caf", StringComparison.OrdinalIgnoreCase)) return new MediaFoundationAudio().ChannelCount(path);
        using var caf = new CafFile.Reader(path);
        return caf.Channels;
    }
}

/// <summary>
/// Linux twin of the Windows exporter, same API: writes a conversation's screen recording with its audio into one mp4
/// (macOS <c>VideoExporter</c>): the video track copied as it is (no re-encoding: same codec, same frames and times, so a
/// video that started late still starts late), plus one mono AAC-LC 48 kHz track of the microphone, the system audio,
/// both mixed, or no audio track. Video time is audio-file time, so both tracks start at zero; audio past the video's end
/// is left out, so the export lasts as long as the video. ffmpeg does the copy (<see cref="FfmpegVideo.Mux"/>); errors
/// are <see cref="IOException"/>s carrying ffmpeg's messages, or <see cref="AudioEncodeException"/>s from the audio.
/// </summary>
/// <remarks>
/// The audio is first encoded to a temp m4a (<see cref="MediaFoundationAudio.EncodeMonoAacMix"/>). The video's length
/// comes from ffmpeg (<see cref="FfmpegVideo.Probe"/>); then one ffmpeg run copies both streams.
/// </remarks>
public static class VideoExporter
{
    /// <summary>
    /// Writes <paramref name="video"/> plus the <paramref name="channels"/> of <paramref name="audio"/> to
    /// <paramref name="destination"/> (an mp4, replaced when it exists, but never one of the files read:
    /// <see cref="ArgumentException"/>), off the calling thread. Works in a hidden temp file next to the destination
    /// (and a temp m4a in the temp folder) that is moved into place at the end and removed on failure or cancellation;
    /// a cancellation stops ffmpeg. <paramref name="progress"/> gets 0..1 from a worker thread.
    /// </summary>
    public static Task ExportAsync(
        string video, VideoExportAudio? audio, VideoExportChannels channels, string destination,
        Action<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var target = Path.GetFullPath(destination);
        string?[] inputs = [video, audio?.Mic?.Path, audio?.System?.Path];
        if (inputs.OfType<string>().Any(input => string.Equals(Path.GetFullPath(input), target, StringComparison.Ordinal)))
        {
            throw new ArgumentException("The destination is one of the files being read", nameof(destination));
        }
        var sources = audio is null ? channels == VideoExportChannels.None ? [] : null : audio.Sources(channels);
        if (sources is null) throw new ArgumentException($"The conversation has no {channels} audio", nameof(channels));
        return Task.Run(() => Export(video, sources, target, progress, cancellationToken), cancellationToken);
    }

    private static void Export(
        string video, IReadOnlyList<VideoExportSource> sources, string destination, Action<double>? progress,
        CancellationToken cancellationToken)
    {
        var folder = Path.GetDirectoryName(destination) ?? throw new ArgumentException("No folder", nameof(destination));
        var temp = Path.Combine(folder, $".{Path.GetFileNameWithoutExtension(destination)}-{Guid.NewGuid():N}.mp4");
        var tempAudio = sources.Count == 0 ? null : Path.Combine(Path.GetTempPath(), $"EchoDiar-export-{Guid.NewGuid():N}.m4a");
        try
        {
            // The audio first (half the progress), then the copy.
            if (tempAudio is not null)
            {
                MediaFoundationAudio.EncodeMonoAacMix(
                    [.. sources.Select(s => (s.Path, s.Channel))], tempAudio, done => progress?.Invoke(done * 0.5),
                    cancellationToken);
            }
            var seconds = tempAudio is null ? null : Run(FfmpegVideo.Probe(video), "video length", cancellationToken).Duration;
            Run(FfmpegVideo.Mux(video, tempAudio, seconds, temp), "copy", cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
            progress?.Invoke(1);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
        finally
        {
            if (tempAudio is not null) TryDelete(tempAudio);
        }
    }

    /// <summary>
    /// Runs <paramref name="command"/> to its end and returns its log; a cancellation stops it and throws
    /// <see cref="OperationCanceledException"/>. ffmpeg missing or failing throws <see cref="IOException"/> naming
    /// <paramref name="step"/>. No process outlives the call.
    /// </summary>
    private static FfmpegLog Run(FfmpegCommand command, string step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FfmpegProcess ffmpeg;
        try
        {
            ffmpeg = FfmpegProcess.Start(command.StartInfo(FfmpegLocator.ForThisProcess().Locate()), writesInput: false,
                readsOutput: false);
        }
        catch (Exception e) when (e is FfmpegNotFoundException or Win32Exception)
        {
            throw new IOException($"{step}: {e.Message}", e);
        }
        using (ffmpeg)
        {
            int code;
            using (cancellationToken.Register(ffmpeg.Stop))
            {
                code = ffmpeg.WaitForExit();
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (code == 0) return ffmpeg.Log;
            var failure = new FfmpegFailedException(code, ffmpeg.Log.Errors);
            throw new IOException($"{step}: {failure.Message}", failure);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A leftover temp file is harmless.
        }
    }
}
