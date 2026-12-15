using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using NAudio.Wave;

namespace EchoDiar.Core.Audio;

/// <summary>
/// An AIFF or AIFF-C file as 32-bit float samples at its own rate and channels, for imports: Media Foundation reads
/// neither, and NAudio's <c>AiffFileReader</c> refuses the AIFF-C that macOS writes even for plain PCM ("twos", "sowt",
/// float). Compressed AIFF-C and malformed files throw <see cref="InvalidDataException"/>.
/// </summary>
public sealed class AiffReader : WaveStream
{
    private enum Sample { BigEndian, LittleEndian, Float32, Float64 }

    private readonly FileStream _file;
    private readonly Sample _sample;
    private readonly int _sampleBytes;
    private readonly long _start;
    private readonly long _frames;
    private byte[] _buffer = [];
    private long _frame;

    public AiffReader(string path)
    {
        _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            (WaveFormat, _sample, _sampleBytes, _start, _frames) = ReadHeader(_file);
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException)
        {
            _file.Dispose();
            throw new InvalidDataException($"{Path.GetFileName(path)}: {e.Message}", e);
        }
    }

    public override WaveFormat WaveFormat { get; }

    public override long Length => _frames * WaveFormat.BlockAlign;

    public override long Position
    {
        get => _frame * WaveFormat.BlockAlign;
        set => _frame = Math.Clamp(value / WaveFormat.BlockAlign, 0, _frames);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <summary>Whole frames only; 0 at the end.</summary>
    public override int Read(Span<byte> buffer)
    {
        var channels = WaveFormat.Channels;
        var frames = (int)Math.Min(buffer.Length / WaveFormat.BlockAlign, _frames - _frame);
        if (frames <= 0) return 0;
        var bytes = frames * channels * _sampleBytes;
        if (_buffer.Length < bytes) _buffer = new byte[bytes];
        _file.Position = _start + _frame * channels * _sampleBytes;
        _file.ReadExactly(_buffer, 0, bytes);
        var output = MemoryMarshal.Cast<byte, float>(buffer[..(frames * WaveFormat.BlockAlign)]);
        for (var i = 0; i < output.Length; i++) output[i] = Value(_buffer.AsSpan(i * _sampleBytes, _sampleBytes));
        _frame += frames;
        return frames * WaveFormat.BlockAlign;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _file.Dispose();
        base.Dispose(disposing);
    }

    private float Value(ReadOnlySpan<byte> bytes)
    {
        switch (_sample)
        {
            case Sample.Float32: return BinaryPrimitives.ReadSingleBigEndian(bytes);
            case Sample.Float64: return (float)BinaryPrimitives.ReadDoubleBigEndian(bytes);
        }
        // Integers of 1 to 4 bytes, moved to the top of an Int32: the sign comes with them.
        var value = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            value |= bytes[_sample == Sample.LittleEndian ? bytes.Length - 1 - i : i] << (24 - 8 * i);
        }
        return value / 2147483648f;
    }

    /// <summary>Finds the COMM and SSND chunks, in any order; a file cut short keeps the whole frames it has.</summary>
    private static (WaveFormat, Sample, int SampleBytes, long Start, long Frames) ReadHeader(FileStream file)
    {
        Span<byte> head = stackalloc byte[12];
        file.ReadExactly(head);
        var compressedForm = head[8..].SequenceEqual("AIFC"u8);
        if (!head[..4].SequenceEqual("FORM"u8) || !compressedForm && !head[8..].SequenceEqual("AIFF"u8))
        {
            throw new InvalidDataException("not an AIFF file");
        }

        (WaveFormat Format, Sample Sample, int Bytes, long Frames)? common = null;
        (long Start, long Length)? sound = null;
        Span<byte> comm = stackalloc byte[22];
        while ((common is null || sound is null) && file.Position + 8 <= file.Length)
        {
            file.ReadExactly(head[..8]);
            long size = BinaryPrimitives.ReadUInt32BigEndian(head[4..]);
            var body = file.Position;
            if (head[..4].SequenceEqual("COMM"u8))
            {
                comm.Clear();
                file.ReadExactly(comm[..(compressedForm ? 22 : 18)]);
                common = Common(comm, compressedForm);
            }
            else if (head[..4].SequenceEqual("SSND"u8))
            {
                file.ReadExactly(head[..8]);
                var start = file.Position + BinaryPrimitives.ReadUInt32BigEndian(head);
                sound = (start, Math.Min(body + size, file.Length) - start);
            }
            file.Position = body + size + size % 2;
        }
        if (common is not { } c || sound is not { } s) throw new InvalidDataException("no audio in the AIFF file");
        var frames = Math.Min(c.Frames, Math.Max(0, s.Length) / (c.Format.Channels * c.Bytes));
        return (c.Format, c.Sample, c.Bytes, s.Start, frames);
    }

    private static (WaveFormat, Sample, int Bytes, long Frames) Common(ReadOnlySpan<byte> comm, bool compressedForm)
    {
        int channels = BinaryPrimitives.ReadInt16BigEndian(comm);
        long frames = BinaryPrimitives.ReadUInt32BigEndian(comm[2..]);
        int bits = BinaryPrimitives.ReadInt16BigEndian(comm[6..]);
        // An 80-bit float: sign and exponent, then a 64-bit mantissa with its leading 1.
        var exponent = BinaryPrimitives.ReadUInt16BigEndian(comm[8..]) & 0x7FFF;
        var rate = Math.Round(Math.ScaleB((double)BinaryPrimitives.ReadUInt64BigEndian(comm[10..]), exponent - 16383 - 63));
        var compression = compressedForm ? Encoding.ASCII.GetString(comm[18..22]) : "NONE";
        var (sample, bytes) = compression switch
        {
            "NONE" or "twos" or "in24" or "in32" => (Sample.BigEndian, (bits + 7) / 8),
            "sowt" => (Sample.LittleEndian, (bits + 7) / 8),
            "fl32" or "FL32" => (Sample.Float32, 4),
            "fl64" or "FL64" => (Sample.Float64, 8),
            _ => throw new InvalidDataException("compressed AIFF-C is not supported"),
        };
        if (channels is < 1 or > 64 || rate is not (>= 1_000 and <= 768_000) || sample < Sample.Float32 && bits is < 1 or > 32)
        {
            throw new InvalidDataException($"unsupported AIFF format: {channels} channels, {rate} Hz, {bits}-bit");
        }
        return (WaveFormat.CreateIeeeFloatWaveFormat((int)rate, channels), sample, bytes, frames);
    }
}
