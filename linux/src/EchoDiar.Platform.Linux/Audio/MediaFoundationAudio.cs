using System.ComponentModel;
using System.Runtime.InteropServices;
using EchoDiar.AI.Cloud;
using EchoDiar.Core.Audio;
using EchoDiar.Linux.Core.Media;
using NAudio.Dsp;
using NAudio.Wave;

namespace EchoDiar.Platform.Audio;

/// <summary>Why <see cref="MediaFoundationAudio.EncodeAac"/> failed (Swift <c>AudioCompressorError</c>).</summary>
public enum AudioEncodeFailure
{
    /// <summary>The CAF is missing or unreadable, or has no such channel.</summary>
    SourceUnreadable,

    /// <summary>The AAC encoder refused the format or bitrate: the compressor falls back to two mono files.</summary>
    SettingRejected,

    /// <summary>ffmpeg could not be started, or failed while writing the m4a.</summary>
    Encode,
}

public sealed class AudioEncodeException(AudioEncodeFailure failure, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public AudioEncodeFailure Failure { get; } = failure;
}

/// <summary>
/// Linux twin of the Windows Media Foundation class, same name and API, with ffmpeg as a child process for the codec
/// at each end (<see cref="FfmpegAudio"/>): AAC-LC m4a encoding of a recording's CAF, decoding of any file ffmpeg
/// reads to 16 kHz mono for transcription, and the mono uploads of cloud transcription (<see cref="IAudioExporter"/>).
/// Everything between the codecs is the Windows code: CAF reading, channel picking, ranges, mixing and the same
/// windowed-sinc resampler, so frame counts, mix gains and progress steps match. ffmpeg is found by
/// <see cref="FfmpegLocator"/> (the bundled one first). Call from a background thread, as encoding and decoding take
/// seconds.
/// </summary>
public sealed class MediaFoundationAudio : IAudioDecoder, IAudioExporter
{
    /// <summary>The m4a rate (decision 6), as on Windows.</summary>
    public const int EncodeSampleRate = 48_000;

    /// <summary>Total bitrates offered at 48 kHz, the Windows encoder's (12000/16000/20000/24000 bytes per second).</summary>
    public static readonly IReadOnlyList<int> BitratesKbps = [96, 128, 160, 192];

    private const int TargetRate = 16_000;
    private const int ChunkFrames = 16_384; // per CafFile.Reader.Read call, under its 2^20 cap

    /// <summary>How long a decoder waits for ffmpeg's description of the input (its length) once audio flows.</summary>
    private static readonly TimeSpan InputInfoTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Encodes <paramref name="cafPath"/> to an AAC-LC m4a at <paramref name="outPath"/>, 48 kHz. <paramref name="channel"/>
    /// null keeps every CAF channel (stereo); otherwise only that channel is written, as mono (0 mic, 1 system).
    /// <paramref name="kbps"/> (total) snaps to <see cref="BitratesKbps"/>. Throws <see cref="AudioEncodeException"/>;
    /// a partial output may be left behind on failure.
    /// </summary>
    public static void EncodeAac(string cafPath, string outPath, int? channel, int kbps)
    {
        CafFile.Reader caf;
        try
        {
            caf = new CafFile.Reader(cafPath);
        }
        catch (Exception e) when (IsSourceFailure(e))
        {
            throw new AudioEncodeException(AudioEncodeFailure.SourceUnreadable, $"{Path.GetFileName(cafPath)}: {e.Message}", e);
        }

        using (caf)
        {
            if (channel is { } c && (c < 0 || c >= caf.Channels))
            {
                throw new AudioEncodeException(AudioEncodeFailure.SourceUnreadable, $"{Path.GetFileName(cafPath)} has no channel {c}");
            }
            var channels = channel is null ? caf.Channels : 1;
            var bitrate = SnapKbps(kbps);
            RequireAac(channels, bitrate);
            try
            {
                Encode(outPath, new CafPcm16Source(caf, channel), bitrate);
            }
            catch (Exception e) when (IsSourceFailure(e))
            {
                throw new AudioEncodeException(AudioEncodeFailure.SourceUnreadable, $"{Path.GetFileName(cafPath)}: {e.Message}", e);
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException)
            {
                throw new AudioEncodeException(AudioEncodeFailure.Encode, e.Message, e);
            }
        }
    }

    /// <summary>
    /// Average bytes per second offered for PCM at <paramref name="sampleRate"/> and <paramref name="channels"/>; empty
    /// for any other input. This twin encodes mono and stereo at <see cref="EncodeSampleRate"/>, at the Windows
    /// encoder's rates, so a CAF of another layout gets <see cref="AudioEncodeFailure.SettingRejected"/> as there.
    /// </summary>
    public static IReadOnlyList<int> AacBytesPerSecond(int sampleRate, int channels) =>
        sampleRate == EncodeSampleRate && channels is 1 or 2 ? [.. BitratesKbps.Select(kbps => kbps * 1000 / 8)] : [];

    /// <summary>The nearest of <see cref="BitratesKbps"/>; a tie takes the higher one.</summary>
    public static int SnapKbps(int kbps) =>
        BitratesKbps.OrderBy(rate => Math.Abs((long)rate - kbps)).ThenByDescending(rate => rate).First();

    public int ChannelCount(string path) => Decoding(path, () =>
    {
        using var reader = Open(path);
        return reader.Format.Channels;
    });

    public double Duration(string path) => Decoding(path, () =>
    {
        using var reader = Open(path);
        var format = reader.Format;
        var bytes = new byte[ChunkFrames * format.BlockAlign];
        long total = 0;
        int read;
        while ((read = reader.Read(bytes)) > 0) total += read;
        return (double)(total / format.BlockAlign) / format.SampleRate;
    });

    public float[] DecodeToMono16k(string path, int channel, CancellationToken cancellationToken = default) => Decoding(path, () =>
    {
        using var reader = Open(path);
        var format = reader.Format;
        if (channel < 0 || channel >= format.Channels) throw new InvalidDataException($"{Path.GetFileName(path)} has no channel {channel}");

        var resampler = new Resampler(format.SampleRate, TargetRate, 1, ChunkFrames);
        var result = new List<float>((int)Math.Min(int.MaxValue / 2, reader.TotalSeconds * TargetRate) + TargetRate);
        var bytes = new byte[ChunkFrames * format.BlockAlign];
        var mono = new float[ChunkFrames];
        int read;
        while ((read = reader.Read(bytes)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frames = read / format.BlockAlign;
            var samples = MemoryMarshal.Cast<byte, float>(bytes.AsSpan(0, frames * format.BlockAlign));
            for (var i = 0; i < frames; i++) mono[i] = samples[i * format.Channels + channel];
            result.AddRange(resampler.Process(mono.AsSpan(0, frames)));
        }
        result.AddRange(resampler.Flush());
        return result.ToArray();
    });

    /// <summary>
    /// Cloud upload (Swift <c>exportM4A</c>): <paramref name="channel"/> of <paramref name="source"/> (a CAF, or an m4a
    /// the compressor wrote), from <paramref name="range"/> (null = all), as mono AAC-LC at 48 kHz and
    /// <see cref="CloudTranscription.ExportBitRate"/>. Returns the written length in seconds (the source frames sent).
    /// Throws <see cref="AudioEncodeException"/>, or <see cref="OperationCanceledException"/> (ffmpeg is stopped); a
    /// partial output may be left behind.
    /// </summary>
    public double ExportMonoAac(string source, int channel, TimeRange? range, string destination, CancellationToken cancellationToken)
    {
        var kbps = CloudTranscription.ExportBitRate / 1000;
        try
        {
            using var input = OpenMono(source, channel, range);
            RequireAac(1, kbps);
            var pcm = new MonoPcm16Source(input, cancellationToken);
            Encode(destination, pcm, kbps);
            cancellationToken.ThrowIfCancellationRequested();
            return (double)pcm.SourceFrames / input.SampleRate;
        }
        catch (Exception e) when (e is AudioEncodeException or OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (IsSourceFailure(e))
        {
            throw new AudioEncodeException(AudioEncodeFailure.SourceUnreadable, $"{Path.GetFileName(source)}: {e.Message}", e);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            throw new AudioEncodeException(AudioEncodeFailure.Encode, e.Message, e);
        }
    }

    /// <summary>
    /// The sound of a video export (macOS VideoExporter <c>AudioMixer</c>): the <paramref name="sources"/> (each a CAF
    /// or an m4a, and its channel) mixed to mono as mono AAC-LC at 48 kHz and 96 kbps: one channel as it is, two at half
    /// gain each, which cannot clip; a shorter file is padded with silence. They must share one sample rate.
    /// <paramref name="progress"/> gets 0..1 from the encoding thread. Returns the seconds written. Throws
    /// <see cref="AudioEncodeException"/>, or <see cref="OperationCanceledException"/> (ffmpeg is stopped); a partial
    /// output may be left behind.
    /// </summary>
    public static double EncodeMonoAacMix(
        IReadOnlyList<(string Path, int Channel)> sources, string destination, Action<double>? progress,
        CancellationToken cancellationToken)
    {
        if (sources.Count == 0) throw new ArgumentException("No audio to mix", nameof(sources));
        var kbps = BitratesKbps[0];
        List<MonoReader> readers = [];
        try
        {
            foreach (var (path, channel) in sources) readers.Add(OpenMono(path, channel, null));
            if (readers.Any(r => r.SampleRate != readers[0].SampleRate))
            {
                throw new AudioEncodeException(AudioEncodeFailure.SourceUnreadable, "The audio files have different sample rates");
            }
            using var mix = new MixReader(readers, progress);
            RequireAac(1, kbps);
            var pcm = new MonoPcm16Source(mix, cancellationToken);
            Encode(destination, pcm, kbps);
            cancellationToken.ThrowIfCancellationRequested();
            return (double)pcm.SourceFrames / mix.SampleRate;
        }
        catch (Exception e) when (e is AudioEncodeException or OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (IsSourceFailure(e))
        {
            throw new AudioEncodeException(AudioEncodeFailure.SourceUnreadable, e.Message, e);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            throw new AudioEncodeException(AudioEncodeFailure.Encode, e.Message, e);
        }
        finally
        {
            // MixReader does not own them: each is disposed once, here.
            foreach (var reader in readers) reader.Dispose();
        }
    }

    /// <summary>
    /// The RMS of <paramref name="channel"/> of <paramref name="source"/> per <paramref name="window"/>-second slot from
    /// the start (Swift <c>levels(of:channel:)</c>; the last slot may be shorter), for the quietest cut of a long upload.
    /// </summary>
    public float[] Levels(string source, int channel, double window, CancellationToken cancellationToken)
    {
        try
        {
            using var input = OpenMono(source, channel, null);
            var slot = (int)Math.Max(1, Math.Round(input.SampleRate * window));
            var buffer = new float[slot];
            var levels = new List<float>();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var filled = 0;
                int read;
                while (filled < slot && (read = input.Read(buffer.AsSpan(filled))) > 0) filled += read;
                if (filled == 0) break;
                double sum = 0;
                for (var i = 0; i < filled; i++) sum += (double)buffer[i] * buffer[i];
                levels.Add((float)Math.Sqrt(sum / filled));
                if (filled < slot) break;
            }
            return [.. levels];
        }
        catch (Exception e) when (IsSourceFailure(e) || e is InvalidOperationException or ArgumentException)
        {
            throw new AudioEncodeException(AudioEncodeFailure.SourceUnreadable, $"{Path.GetFileName(source)}: {e.Message}", e);
        }
    }

    /// <summary>One channel of a CAF (by extension) or of any file ffmpeg decodes, from <paramref name="range"/>.</summary>
    private static MonoReader OpenMono(string path, int channel, TimeRange? range) =>
        Path.GetExtension(path).Equals(".caf", StringComparison.OrdinalIgnoreCase)
            ? new CafMonoReader(path, channel, range)
            : new FfmpegMonoReader(path, channel, range);

    /// <summary>Throws <see cref="AudioEncodeFailure.SettingRejected"/> when <see cref="AacBytesPerSecond"/> does not offer the setting.</summary>
    private static void RequireAac(int channels, int kbps)
    {
        if (!AacBytesPerSecond(EncodeSampleRate, channels).Contains(kbps * 1000 / 8))
        {
            throw new AudioEncodeException(
                AudioEncodeFailure.SettingRejected, $"No AAC encoder output for {EncodeSampleRate} Hz, {channels} ch, {kbps} kbps");
        }
    }

    /// <summary>
    /// Writes <paramref name="source"/> (48 kHz PCM16) to <paramref name="destination"/> as AAC at <paramref name="kbps"/>
    /// through ffmpeg's standard input. ffmpeg failing (not found, a write error, a non-zero exit) throws
    /// <see cref="AudioEncodeFailure.Encode"/>; what <paramref name="source"/> throws (a read error, a cancellation)
    /// passes through, after ffmpeg is stopped.
    /// </summary>
    private static void Encode(string destination, IWaveProvider source, int kbps)
    {
        var format = source.WaveFormat;
        var command = FfmpegAudio.EncodeAac(destination, format.SampleRate, format.Channels, kbps);
        FfmpegProcess ffmpeg;
        try
        {
            ffmpeg = StartFfmpeg(command, writesInput: true, readsOutput: false);
        }
        catch (Exception e) when (e is FfmpegNotFoundException or Win32Exception)
        {
            throw new AudioEncodeException(AudioEncodeFailure.Encode, e.Message, e);
        }

        using (ffmpeg)
        {
            var bytes = new byte[ChunkFrames * format.BlockAlign];
            var broken = false;
            int read;
            while (!broken && (read = source.Read(bytes)) > 0)
            {
                try
                {
                    ffmpeg.Input.Write(bytes, 0, read);
                }
                catch (IOException)
                {
                    // ffmpeg stopped reading (it failed): its exit code and errors say why.
                    broken = true;
                }
            }
            try
            {
                ffmpeg.CloseInput();
            }
            catch (IOException)
            {
                broken = true;
            }
            var code = ffmpeg.WaitForExit();
            if (code != 0 || broken)
            {
                var failure = new FfmpegFailedException(code, ffmpeg.Log.Errors);
                throw new AudioEncodeException(AudioEncodeFailure.Encode, $"{Path.GetFileName(destination)}: {failure.Message}", failure);
            }
        }
    }

    private static FfmpegProcess StartFfmpeg(FfmpegCommand command, bool writesInput, bool readsOutput) =>
        FfmpegProcess.Start(command.StartInfo(FfmpegLocator.ForThisProcess().Locate()), writesInput, readsOutput);

    /// <summary>A decoder with 32-bit float output at the file's rate and channels.</summary>
    private static FfmpegReader Open(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"{Path.GetFileName(path)} is missing", path);
        return new FfmpegReader(path);
    }

    /// <summary>Runs <paramref name="decode"/>, turning unexpected process errors into <see cref="InvalidDataException"/>.</summary>
    private static T Decoding<T>(string path, Func<T> decode)
    {
        try
        {
            return decode();
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)}: {e.Message}", e);
        }
    }

    private static bool IsSourceFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException;

    /// <summary>
    /// ffmpeg decoding a file to standard output (the Media Foundation source reader's role): <see cref="Format"/> from
    /// the WAV header, then whole frames. A file ffmpeg cannot read throws <see cref="InvalidDataException"/> whose inner
    /// exception is the <see cref="FfmpegFailedException"/> (the import's "could not be read as audio"); ffmpeg missing
    /// or not runnable throws <see cref="IOException"/>. Disposing stops ffmpeg when it still runs.
    /// </summary>
    private sealed class FfmpegReader : IDisposable
    {
        private readonly FfmpegProcess _ffmpeg;
        private readonly string _name;
        private bool _ended;

        public FfmpegReader(string path)
        {
            _name = Path.GetFileName(path);
            try
            {
                _ffmpeg = StartFfmpeg(FfmpegAudio.Decode(path), writesInput: false, readsOutput: true);
            }
            catch (Exception e) when (e is FfmpegNotFoundException or Win32Exception)
            {
                throw new IOException($"{_name}: {e.Message}", e);
            }
            try
            {
                Format = ReadFormat();
            }
            catch
            {
                _ffmpeg.Dispose();
                throw;
            }
        }

        public WavFormat Format { get; }

        /// <summary>The length ffmpeg reports for the input, 0 when unknown (for estimates only).</summary>
        public double TotalSeconds
        {
            get
            {
                _ffmpeg.Log.WaitForInput(InputInfoTimeout);
                return _ffmpeg.Log.Duration ?? 0;
            }
        }

        /// <summary>
        /// Fills <paramref name="buffer"/> (a whole number of frames long) with whole frames; returns the bytes read, 0 only
        /// at the end, where a failed decode throws.
        /// </summary>
        public int Read(Span<byte> buffer)
        {
            if (_ended) return 0;
            var read = _ffmpeg.Output.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            read -= read % Format.BlockAlign;
            if (read == 0)
            {
                _ended = true;
                Finish();
            }
            return read;
        }

        public void Dispose() => _ffmpeg.Dispose();

        private WavFormat ReadFormat()
        {
            WavFormat format;
            try
            {
                format = WavHeader.Read(_ffmpeg.Output);
            }
            catch (EndOfStreamException e)
            {
                // ffmpeg ended before any audio: not a media file, no audio stream. Its own error says which.
                Finish();
                throw new InvalidDataException($"{_name}: no audio was decoded", e);
            }
            if (!format.IsFloat || format.BitsPerSample != 32)
            {
                throw new InvalidDataException($"{_name} decodes to {format.BitsPerSample}-bit {(format.IsFloat ? "float" : "integer")} samples");
            }
            return format;
        }

        /// <summary>After the end of the output: throws when ffmpeg failed.</summary>
        private void Finish()
        {
            var code = _ffmpeg.WaitForExit();
            if (code == 0) return;
            var failure = new FfmpegFailedException(code, _ffmpeg.Log.Errors);
            throw new InvalidDataException($"{_name}: {failure.Message}", failure);
        }
    }

    /// <summary>
    /// Windowed-sinc resampling in <see cref="ChannelWriter"/>'s mode (linear phase, no IIR stages), fed in chunks of
    /// at most <c>maxInputFrames</c> interleaved frames.
    /// </summary>
    private sealed class Resampler
    {
        private readonly WdlResampler _wdl = new();
        private readonly int _channels;
        private readonly float[] _output;

        public Resampler(double from, double to, int channels, int maxInputFrames)
        {
            _channels = channels;
            _wdl.SetMode(false, 0, true);
            _wdl.SetFeedMode(true);
            _wdl.SetRates(from, to);
            _output = new float[((int)Math.Ceiling(maxInputFrames * to / from) + 256) * channels];
        }

        /// <summary>Resampled frames for <paramref name="input"/>; valid until the next call.</summary>
        public ReadOnlySpan<float> Process(ReadOnlySpan<float> input)
        {
            var frames = input.Length / _channels;
            _wdl.ResamplePrepare(frames, _channels, out var buffer);
            input[..(frames * _channels)].CopyTo(buffer);
            var produced = _wdl.ResampleOut(_output, frames, _output.Length / _channels, _channels);
            return _output.AsSpan(0, produced * _channels);
        }

        /// <summary>The filter's tail, once the input has ended.</summary>
        public ReadOnlySpan<float> Flush()
        {
            _wdl.ResamplePrepare(1, _channels, out _);
            var produced = _wdl.ResampleOut(_output, 0, _output.Length / _channels, _channels);
            return _output.AsSpan(0, produced * _channels);
        }
    }

    /// <summary>
    /// One channel of a file as Float32 frames at its own rate, from a start frame to an end frame (Swift: the range's
    /// bounds times the rate, truncated, capped at the file's length).
    /// </summary>
    private abstract class MonoReader : IDisposable
    {
        public abstract double SampleRate { get; }

        /// <summary>About how many frames <see cref="Read"/> gives in all, for progress; 0 when unknown.</summary>
        public virtual long EstimatedFrames => 0;

        /// <summary>Fills the start of <paramref name="output"/>; returns the frames written, 0 only at the end.</summary>
        public abstract int Read(Span<float> output);

        public abstract void Dispose();

        /// <summary>The first frame and the frame after the last of <paramref name="range"/> in a file of <paramref name="frames"/> frames.</summary>
        protected static (long First, long Last) Frames(TimeRange? range, double rate, long frames)
        {
            if (range is not { } r) return (0, frames);
            var first = Math.Min(frames, (long)(Math.Max(0, r.Start) * rate));
            var last = Math.Min(frames, (long)(Math.Max(0, r.End) * rate));
            return (first, Math.Max(first, last));
        }
    }

    private sealed class CafMonoReader : MonoReader
    {
        private readonly CafFile.Reader _caf;
        private readonly int _channel;
        private readonly long _first;
        private readonly long _last;
        private long _frame;

        public CafMonoReader(string path, int channel, TimeRange? range)
        {
            _caf = new CafFile.Reader(path);
            if (channel < 0 || channel >= _caf.Channels)
            {
                _caf.Dispose();
                throw new InvalidDataException($"{Path.GetFileName(path)} has no channel {channel}");
            }
            _channel = channel;
            (_first, _last) = Frames(range, _caf.SampleRate, _caf.Frames);
            _frame = _first;
        }

        public override double SampleRate => _caf.SampleRate;

        public override long EstimatedFrames => _last - _first;

        public override int Read(Span<float> output)
        {
            var count = (int)Math.Min(Math.Min(output.Length, ChunkFrames), _last - _frame);
            if (count <= 0) return 0;
            var chunk = _caf.Read(_frame, count);
            var frames = chunk.Length / _caf.Channels;
            for (var i = 0; i < frames; i++) output[i] = chunk[i * _caf.Channels + _channel];
            _frame += frames;
            return frames;
        }

        public override void Dispose() => _caf.Dispose();
    }

    /// <summary>
    /// Decodes from the start (exact, unlike an AAC seek) and drops the frames before the range. Stops ffmpeg at the
    /// range's end (disposal) instead of decoding the rest.
    /// </summary>
    private sealed class FfmpegMonoReader : MonoReader
    {
        private readonly FfmpegReader _reader;
        private readonly WavFormat _format;
        private readonly int _channel;
        private readonly long _first;
        private readonly long _last;
        private readonly byte[] _bytes;
        private long _frame;

        public FfmpegMonoReader(string path, int channel, TimeRange? range)
        {
            _reader = Open(path);
            _format = _reader.Format;
            if (channel < 0 || channel >= _format.Channels)
            {
                _reader.Dispose();
                throw new InvalidDataException($"{Path.GetFileName(path)} has no channel {channel} as 16- or 32-bit samples");
            }
            _channel = channel;
            // The end is only known by decoding, so the range is not capped here: reading stops at the end anyway.
            (_first, _last) = Frames(range, _format.SampleRate, long.MaxValue);
            _bytes = new byte[ChunkFrames * _format.BlockAlign];
        }

        public override double SampleRate => _format.SampleRate;

        /// <summary>From the length ffmpeg reports, not the range.</summary>
        public override long EstimatedFrames => (long)(_reader.TotalSeconds * _format.SampleRate);

        public override int Read(Span<float> output)
        {
            while (_frame < _last)
            {
                var wanted = (int)Math.Min(Math.Min(output.Length, ChunkFrames), _last - _frame);
                var read = _reader.Read(_bytes.AsSpan(0, wanted * _format.BlockAlign)) / _format.BlockAlign;
                if (read == 0) return 0;
                var skip = (int)Math.Clamp(_first - _frame, 0, read);
                _frame += read;
                if (skip == read) continue;
                var frames = read - skip;
                var samples = MemoryMarshal.Cast<byte, float>(_bytes.AsSpan(0, read * _format.BlockAlign));
                for (var i = 0; i < frames; i++) output[i] = samples[(skip + i) * _format.Channels + _channel];
                return frames;
            }
            return 0;
        }

        public override void Dispose() => _reader.Dispose();
    }

    /// <summary>
    /// Several <see cref="MonoReader"/>s of one rate as their average (gain 1 / count), as long as the longest (the
    /// others padded with silence); reports the frames read against the longest estimate. Does not own the readers.
    /// </summary>
    private sealed class MixReader : MonoReader
    {
        private readonly IReadOnlyList<MonoReader> _inputs;
        private readonly Action<double>? _progress;
        private readonly float[] _buffer = new float[ChunkFrames];
        private readonly float _gain;
        private readonly long _total;
        private long _read;
        private double _reported = -1;

        public MixReader(IReadOnlyList<MonoReader> inputs, Action<double>? progress)
        {
            _inputs = inputs;
            _progress = progress;
            _gain = 1f / inputs.Count;
            _total = inputs.Max(input => input.EstimatedFrames);
        }

        public override double SampleRate => _inputs[0].SampleRate;

        public override long EstimatedFrames => _total;

        public override int Read(Span<float> output)
        {
            var count = Math.Min(output.Length, ChunkFrames);
            output[..count].Clear();
            var frames = 0;
            foreach (var input in _inputs)
            {
                // Each input fills the whole chunk unless it ended, so the inputs stay frame-aligned.
                var filled = 0;
                int n;
                while (filled < count && (n = input.Read(_buffer.AsSpan(filled, count - filled))) > 0) filled += n;
                for (var i = 0; i < filled; i++) output[i] += _buffer[i] * _gain;
                frames = Math.Max(frames, filled);
            }
            _read += frames;
            if (_progress is not null && _total > 0)
            {
                var done = Math.Min(1, (double)_read / _total);
                if (done - _reported >= 0.01 || frames == 0)
                {
                    _reported = done;
                    _progress(done);
                }
            }
            return frames;
        }

        public override void Dispose()
        {
        }
    }

    /// <summary>
    /// A <see cref="MonoReader"/> as 48 kHz mono PCM16 for the encoder, resampled a chunk at a time (only when its rate
    /// differs). Counts the source frames it sent; a cancellation stops the encode at the next read.
    /// </summary>
    private sealed class MonoPcm16Source : IWaveProvider
    {
        private readonly MonoReader _input;
        private readonly CancellationToken _cancellation;
        private readonly Resampler? _resampler;
        private readonly float[] _chunk = new float[ChunkFrames];
        private byte[] _pending = [];
        private int _offset;
        private int _count;
        private bool _ended;

        public MonoPcm16Source(MonoReader input, CancellationToken cancellation)
        {
            _input = input;
            _cancellation = cancellation;
            if (input.SampleRate != EncodeSampleRate) _resampler = new Resampler(input.SampleRate, EncodeSampleRate, 1, ChunkFrames);
            WaveFormat = new WaveFormat(EncodeSampleRate, 16, 1);
        }

        public WaveFormat WaveFormat { get; }

        public long SourceFrames { get; private set; }

        public int Read(Span<byte> buffer)
        {
            var written = 0;
            while (written < buffer.Length)
            {
                if (_count == 0 && !Fill()) break;
                var n = Math.Min(_count, buffer.Length - written);
                _pending.AsSpan(_offset, n).CopyTo(buffer[written..]);
                _offset += n;
                _count -= n;
                written += n;
            }
            return written;
        }

        private bool Fill()
        {
            if (_ended) return false;
            _cancellation.ThrowIfCancellationRequested();
            var frames = _input.Read(_chunk);
            if (frames == 0)
            {
                _ended = true;
                Stage(_resampler is null ? [] : _resampler.Flush());
                return true;
            }
            SourceFrames += frames;
            ReadOnlySpan<float> samples = _chunk.AsSpan(0, frames);
            Stage(_resampler is null ? samples : _resampler.Process(samples));
            return true;
        }

        private void Stage(ReadOnlySpan<float> samples)
        {
            if (_pending.Length < samples.Length * 2) _pending = new byte[samples.Length * 2];
            var pcm = MemoryMarshal.Cast<byte, short>(_pending.AsSpan(0, samples.Length * 2));
            for (var i = 0; i < samples.Length; i++) pcm[i] = (short)Math.Clamp(MathF.Round(samples[i] * 32768f), short.MinValue, short.MaxValue);
            _offset = 0;
            _count = samples.Length * 2;
        }
    }

    /// <summary>
    /// A CAF's channels (or one of them) as 48 kHz interleaved PCM16, read and resampled a chunk at a time, so a long
    /// recording never sits in memory. <see cref="Read"/> returns 0 only at the end.
    /// </summary>
    private sealed class CafPcm16Source : IWaveProvider
    {
        private readonly CafFile.Reader _caf;
        private readonly int? _channel;
        private readonly Resampler _resampler;
        private readonly float[] _picked = new float[ChunkFrames];
        private byte[] _pending = [];
        private int _offset;
        private int _count;
        private long _frame;
        private bool _ended;

        public CafPcm16Source(CafFile.Reader caf, int? channel)
        {
            _caf = caf;
            _channel = channel;
            var channels = channel is null ? caf.Channels : 1;
            _resampler = new Resampler(caf.SampleRate, EncodeSampleRate, channels, ChunkFrames);
            WaveFormat = new WaveFormat(EncodeSampleRate, 16, channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<byte> buffer)
        {
            var written = 0;
            while (written < buffer.Length)
            {
                if (_count == 0 && !Fill()) break;
                var n = Math.Min(_count, buffer.Length - written);
                _pending.AsSpan(_offset, n).CopyTo(buffer[written..]);
                _offset += n;
                _count -= n;
                written += n;
            }
            return written;
        }

        /// <summary>Stages the next chunk's PCM16 bytes (possibly none); false once everything was staged.</summary>
        private bool Fill()
        {
            if (_ended) return false;
            var chunk = _frame < _caf.Frames ? _caf.Read(_frame, ChunkFrames) : [];
            if (chunk.Length == 0)
            {
                _ended = true;
                Stage(_resampler.Flush());
                return true;
            }

            var frames = chunk.Length / _caf.Channels;
            _frame += frames;
            ReadOnlySpan<float> input = chunk;
            if (_channel is { } c)
            {
                for (var i = 0; i < frames; i++) _picked[i] = chunk[i * _caf.Channels + c];
                input = _picked.AsSpan(0, frames);
            }
            Stage(_resampler.Process(input));
            return true;
        }

        private void Stage(ReadOnlySpan<float> samples)
        {
            if (_pending.Length < samples.Length * 2) _pending = new byte[samples.Length * 2];
            var pcm = MemoryMarshal.Cast<byte, short>(_pending.AsSpan(0, samples.Length * 2));
            for (var i = 0; i < samples.Length; i++) pcm[i] = (short)Math.Clamp(MathF.Round(samples[i] * 32768f), short.MinValue, short.MaxValue);
            _offset = 0;
            _count = samples.Length * 2;
        }
    }
}
