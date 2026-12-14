using System.Buffers.Binary;

namespace EchoDiar.Linux.Core.Media;

/// <summary>The PCM layout of a WAV stream's <c>fmt </c> chunk.</summary>
public readonly record struct WavFormat(int Channels, int SampleRate, int BitsPerSample, bool IsFloat)
{
    /// <summary>Bytes per frame (all channels).</summary>
    public int BlockAlign => Channels * (BitsPerSample / 8);
}

/// <summary>
/// Reads the header of a WAV stream as ffmpeg writes it to a pipe (<c>-f wav pipe:1</c>): forward only, chunk by chunk
/// (a <c>LIST</c> chunk may come before <c>data</c>), with the RIFF and <c>data</c> sizes left at 0xFFFFFFFF because
/// a pipe cannot be rewound. WAVE_FORMAT_EXTENSIBLE (more than 2 channels) is read through its sub-format.
/// </summary>
public static class WavHeader
{
    private const ushort FormatPcm = 1;
    private const ushort FormatFloat = 3;
    private const ushort FormatExtensible = 0xFFFE;
    private const int MaxFormatChunk = 1024;

    /// <summary>
    /// Reads up to the start of the <c>data</c> chunk's samples, where <paramref name="stream"/> is left. Throws
    /// <see cref="EndOfStreamException"/> when the stream ends first, <see cref="InvalidDataException"/> when it is not
    /// a WAV stream or has no usable <c>fmt </c> chunk before <c>data</c>.
    /// </summary>
    public static WavFormat Read(Stream stream)
    {
        Span<byte> head = stackalloc byte[12];
        stream.ReadExactly(head);
        if (!head[..4].SequenceEqual("RIFF"u8) || !head[8..].SequenceEqual("WAVE"u8)) throw new InvalidDataException("Not a WAV stream");

        WavFormat? format = null;
        Span<byte> chunk = stackalloc byte[8];
        while (true)
        {
            stream.ReadExactly(chunk);
            var id = chunk[..4];
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (id.SequenceEqual("data"u8)) return format ?? throw new InvalidDataException("WAV data before its fmt chunk");
            if (size == uint.MaxValue) throw new InvalidDataException("WAV chunk of unknown size before the data");
            // Chunks are padded to an even length.
            var padded = size + (size & 1);
            if (id.SequenceEqual("fmt "u8))
            {
                if (size < 16 || size > MaxFormatChunk) throw new InvalidDataException($"WAV fmt chunk of {size} bytes");
                var bytes = new byte[padded];
                stream.ReadExactly(bytes);
                format = Format(bytes.AsSpan(0, (int)size));
            }
            else
            {
                Skip(stream, padded);
            }
        }
    }

    private static WavFormat Format(ReadOnlySpan<byte> fmt)
    {
        var tag = BinaryPrimitives.ReadUInt16LittleEndian(fmt);
        var channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..]);
        var rate = BinaryPrimitives.ReadUInt32LittleEndian(fmt[4..]);
        var bits = BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..]);
        if (tag == FormatExtensible)
        {
            // cbSize, valid bits, channel mask, then the sub-format GUID, whose first two bytes are the format tag.
            if (fmt.Length < 40) throw new InvalidDataException("WAV extensible fmt chunk too short");
            tag = BinaryPrimitives.ReadUInt16LittleEndian(fmt[24..]);
        }
        if (tag is not (FormatPcm or FormatFloat)) throw new InvalidDataException($"WAV format tag {tag} is not PCM");
        if (channels == 0 || rate == 0 || rate > int.MaxValue || bits == 0 || bits % 8 != 0)
        {
            throw new InvalidDataException($"WAV format of {channels} channels, {rate} Hz, {bits} bits");
        }
        return new WavFormat(channels, (int)rate, bits, tag == FormatFloat);
    }

    private static void Skip(Stream stream, long bytes)
    {
        Span<byte> buffer = stackalloc byte[4096];
        while (bytes > 0)
        {
            var n = (int)Math.Min(buffer.Length, bytes);
            stream.ReadExactly(buffer[..n]);
            bytes -= n;
        }
    }
}
