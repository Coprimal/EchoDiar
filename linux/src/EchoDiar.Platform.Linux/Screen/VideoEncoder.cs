using System.ComponentModel;
using EchoDiar.Linux.Core.Media;

namespace EchoDiar.Platform.Screen;

public enum VideoCodec
{
    H264,
    Hevc,
}

/// <summary>
/// The video encoders found (the probe's <c>encodersFound</c>, "H.264: name"), and whether an HEVC encoder and an HEVC
/// decoder exist.
/// </summary>
public sealed record VideoCodecSupport(IReadOnlyList<string> EncodersFound, bool HevcEncoderFound, bool HevcDecoderFound)
{
    /// <summary>HEVC only when it can be both written and played back here, else H.264.</summary>
    public VideoCodec Codec => HevcEncoderFound && HevcDecoderFound ? VideoCodec.Hevc : VideoCodec.H264;
}

/// <summary>
/// Linux twin of the Windows Media Foundation encoder, same API: writes a video-only H.264 mp4 through ffmpeg as a
/// child process (<see cref="FfmpegVideo.Encode"/>, decision 1.5). Frames of a fixed even size go to ffmpeg's standard
/// input as raw <c>bgr0</c>, which has no times: each sample's (time, duration) becomes the constant-frame-rate frames up
/// to its end (<see cref="ConstantFrameRate"/>), so a long sample (a static screen, the placeholder) is written as many
/// copies; the recorder writes a long-held picture a little at a time (<see cref="WrittenEnd"/>), so no call writes many.
/// Errors are <see cref="IOException"/>s carrying ffmpeg's own messages.
/// </summary>
/// <remarks>
/// Not thread-safe: create and use it from one thread at a time, off the UI thread. A write blocks while ffmpeg is
/// behind (the pipe is full). ffmpeg's stderr is read on its own thread (<see cref="FfmpegProcess"/>), so it never
/// blocks. A file that is disposed without <see cref="Finish"/> is not playable: ffmpeg is killed.
/// </remarks>
public sealed class VideoEncoder : IDisposable
{
    private const string Encoder = "libx264 (ffmpeg)";

    private readonly int _width;
    private readonly int _height;
    private readonly string _name;
    private readonly ConstantFrameRate _frames;
    private byte[]? _packed; // one frame without row padding, for a padded stride
    private FfmpegProcess? _ffmpeg;
    private bool _finished;
    private IOException? _failure;

    /// <param name="path">The mp4 to write (replaced when it exists).</param>
    /// <param name="width">Even, in pixels.</param>
    /// <param name="height">Even, in pixels.</param>
    /// <param name="quality">0..1, as macOS <c>AVVideoQualityKey</c>: the x264 CRF (<see cref="FfmpegVideo.Encode"/>).</param>
    /// <param name="codec">H.264 only: <see cref="Detect"/> finds no HEVC encoder.</param>
    public VideoEncoder(string path, int width, int height, int fps, double quality, VideoCodec codec)
    {
        if (width <= 0 || height <= 0 || width % 2 != 0 || height % 2 != 0)
        {
            throw new ArgumentException($"The video size must be even and positive: {width}x{height}");
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fps);
        if (codec != VideoCodec.H264) throw new ArgumentException("Only H.264 is encoded on Linux", nameof(codec));
        _width = width;
        _height = height;
        _name = Path.GetFileName(path);
        _frames = new ConstantFrameRate(fps);
        try
        {
            var info = FfmpegVideo.Encode(path, width, height, fps, quality).StartInfo(FfmpegLocator.ForThisProcess().Locate());
            _ffmpeg = FfmpegProcess.Start(info, writesInput: true, readsOutput: false);
        }
        catch (Exception e) when (e is FfmpegNotFoundException or Win32Exception)
        {
            throw new IOException($"{_name}: {e.Message}", e);
        }
    }

    public VideoCodec Codec => VideoCodec.H264;

    /// <summary>
    /// Where the frames written so far end, in file seconds. A later write of the same picture up to a later end only adds
    /// the frames after it, so a held picture can be written in steps and its sample still adds up to the same frames.
    /// </summary>
    public double WrittenEnd => _frames.End;

    /// <summary>Always null: the CRF is an x264 setting, never refused.</summary>
    public string? QualityError => null;

    /// <summary>
    /// The H.264 encoder when ffmpeg is found (bundled or on <c>PATH</c>; not run). No HEVC: the recorder always writes
    /// H.264, and nothing on Linux asks for an HEVC decoder.
    /// </summary>
    public static VideoCodecSupport Detect()
    {
        try
        {
            FfmpegLocator.ForThisProcess().Locate();
            return new(["H.264: " + Encoder], false, false);
        }
        catch (FfmpegNotFoundException)
        {
            return new([], false, false);
        }
    }

    /// <summary>
    /// Writes one sample: <paramref name="bgra"/> holds the rows top-down, <paramref name="stride"/> bytes apart
    /// (at least width * 4); <paramref name="time"/> and <paramref name="duration"/> in file seconds. Its picture fills
    /// the frames from the last one written up to <c>time + duration</c>; none when that is within the same frame.
    /// </summary>
    public void WriteFrame(ReadOnlySpan<byte> bgra, int stride, double time, double duration)
    {
        var ffmpeg = _ffmpeg ?? throw new ObjectDisposedException(nameof(VideoEncoder));
        if (_finished) throw new InvalidOperationException("The video is finished");
        if (_failure is not null) throw _failure;
        var row = _width * 4;
        if (stride < row || bgra.Length < (long)stride * (_height - 1) + row)
        {
            throw new ArgumentException($"A {_width}x{_height} frame needs rows of {row} bytes: stride {stride}, {bgra.Length} bytes");
        }

        var count = _frames.Advance(time + duration);
        if (count == 0) return;
        ReadOnlySpan<byte> frame;
        if (stride == row)
        {
            frame = bgra[..(row * _height)];
        }
        else
        {
            var packed = _packed ??= new byte[row * _height];
            for (var y = 0; y < _height; y++) bgra.Slice(y * stride, row).CopyTo(packed.AsSpan(y * row, row));
            frame = packed;
        }
        try
        {
            for (var i = 0; i < count; i++) ffmpeg.Input.Write(frame);
        }
        catch (IOException)
        {
            // ffmpeg stopped reading (it failed or was killed): its exit code and errors say why.
            throw Fail(ffmpeg);
        }
    }

    /// <summary>
    /// Finalizes the file (it ends where the last frame ends): closes ffmpeg's input and waits for it to write the end.
    /// Frames cannot be written after it.
    /// </summary>
    public void Finish()
    {
        var ffmpeg = _ffmpeg ?? throw new ObjectDisposedException(nameof(VideoEncoder));
        if (_finished) return;
        _finished = true;
        if (_failure is not null) throw _failure;
        try
        {
            ffmpeg.CloseInput();
        }
        catch (IOException)
        {
            throw Fail(ffmpeg);
        }
        if (ffmpeg.WaitForExit() != 0) throw Fail(ffmpeg);
    }

    /// <summary>Kills ffmpeg when it still runs (no <see cref="Finish"/>, or a failure) and waits for it.</summary>
    public void Dispose()
    {
        _ffmpeg?.Dispose();
        _ffmpeg = null;
    }

    /// <summary>
    /// The encoder's failure, kept for later calls: ffmpeg's exit code and error messages once it has ended (a broken
    /// pipe means it is ending or gone).
    /// </summary>
    private IOException Fail(FfmpegProcess ffmpeg)
    {
        var failure = new FfmpegFailedException(ffmpeg.WaitForExit(), ffmpeg.Log.Errors);
        _failure = new IOException($"{_name}: {failure.Message}", failure);
        return _failure;
    }
}
