using System.Buffers.Binary;
using System.Text;
using EchoDiar.Linux.Core.Media;

namespace EchoDiar.Linux.Tests.Media;

// The decoder takes the channel count and rate from this header: a misread would pick the wrong channel or play at the
// wrong speed, and a stream that ends before its data must not be taken for an empty file.
public sealed class WavHeaderTests
{
    [Fact]
    public void AnFfmpegPipeHeaderWithListChunkAndUnknownSizesIsRead()
    {
        var bytes = Wav(Fmt(tag: 3, channels: 2, rate: 44_100, bits: 32), list: true, samples: [1, 2, 3, 4]);
        using var stream = new MemoryStream(bytes);

        var format = WavHeader.Read(stream);

        Assert.Equal(new WavFormat(2, 44_100, 32, IsFloat: true), format);
        Assert.Equal(8, format.BlockAlign);
        Assert.Equal(bytes.Length - 4, stream.Position);
    }

    [Fact]
    public void ExtensibleFloatForMoreThanTwoChannelsIsRead()
    {
        using var stream = new MemoryStream(Wav(Fmt(tag: 0xFFFE, channels: 6, rate: 48_000, bits: 32, subFormat: 3)));

        Assert.Equal(new WavFormat(6, 48_000, 32, IsFloat: true), WavHeader.Read(stream));
    }

    [Fact]
    public void AStreamThatEndsBeforeItsDataIsTruncatedNotEmpty()
    {
        var bytes = Wav(Fmt(tag: 3, channels: 1, rate: 16_000, bits: 32));

        Assert.Throws<EndOfStreamException>(() => WavHeader.Read(new MemoryStream(bytes[..20])));
        Assert.Throws<EndOfStreamException>(() => WavHeader.Read(new MemoryStream([])));
    }

    [Theory]
    [InlineData("RIFX")]
    [InlineData("data-before-fmt")]
    [InlineData("compressed")]
    public void ANonPcmOrMalformedStreamIsInvalid(string kind)
    {
        byte[] bytes = kind switch
        {
            "RIFX" => [.. "RIFX"u8, .. Wav(Fmt(tag: 3, channels: 1, rate: 16_000, bits: 32))[4..]],
            "data-before-fmt" => [.. "RIFF"u8, 0xFF, 0xFF, 0xFF, 0xFF, .. "WAVE"u8, .. "data"u8, 0xFF, 0xFF, 0xFF, 0xFF],
            _ => Wav(Fmt(tag: 0x55, channels: 2, rate: 44_100, bits: 0)),
        };

        Assert.Throws<InvalidDataException>(() => WavHeader.Read(new MemoryStream(bytes)));
    }

    private static byte[] Fmt(ushort tag, ushort channels, uint rate, ushort bits, ushort? subFormat = null)
    {
        var fmt = new byte[subFormat is null ? 18 : 40];
        BinaryPrimitives.WriteUInt16LittleEndian(fmt, tag);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2), channels);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4), rate);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8), rate * channels * bits / 8u);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12), (ushort)(channels * bits / 8));
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14), bits);
        if (subFormat is { } sub)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16), 22);
            BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(24), sub);
        }
        return fmt;
    }

    /// <summary>A WAV stream as ffmpeg pipes it: RIFF and data sizes 0xFFFFFFFF, optionally an odd-sized LIST chunk.</summary>
    private static byte[] Wav(byte[] fmt, bool list = false, byte[]? samples = null)
    {
        var stream = new MemoryStream();
        void Chunk(string id, byte[] body, uint? size = null)
        {
            stream.Write(Encoding.ASCII.GetBytes(id));
            var length = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(length, size ?? (uint)body.Length);
            stream.Write(length);
            stream.Write(body);
            if (size is null && body.Length % 2 == 1) stream.WriteByte(0);
        }
        stream.Write("RIFF"u8);
        stream.Write([0xFF, 0xFF, 0xFF, 0xFF]);
        stream.Write("WAVE"u8);
        Chunk("fmt ", fmt);
        if (list) Chunk("LIST", Encoding.ASCII.GetBytes("INFOISFT\x0d\0\0\0Lavf63.1.102\0"));
        Chunk("data", samples ?? [], uint.MaxValue);
        return stream.ToArray();
    }
}
