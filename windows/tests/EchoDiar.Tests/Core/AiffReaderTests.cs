using System.Buffers.Binary;
using System.Text;
using EchoDiar.Core.Audio;

namespace EchoDiar.Tests.Core;

// An imported AIFF must sound as it does on macOS: the layouts Apple's tools write (big-endian PCM, "sowt"
// little-endian, float) decode to the same samples, and a compressed or broken file is refused as unreadable, never read
// as noise. The files are built here.
public sealed class AiffReaderTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"EchoDiarTests-{Guid.NewGuid():N}.aiff");

    public void Dispose() => File.Delete(_path);

    [Theory]
    [InlineData(null, 16)]
    [InlineData(null, 24)]
    [InlineData(null, 32)]
    [InlineData(null, 8)]
    [InlineData("NONE", 16)]
    [InlineData("twos", 16)]
    [InlineData("sowt", 16)]
    [InlineData("fl32", 32)]
    [InlineData("FL64", 64)]
    public void ReadsEachLayoutAsFloat(string? compression, int bits)
    {
        float[] samples = [0f, 0.5f, -0.5f, -1f, 0.25f, -0.25f]; // 3 stereo frames
        File.WriteAllBytes(_path, Aiff(compression, bits, 2, samples));

        using var reader = new AiffReader(_path);

        Assert.Equal((44_100, 2, 32), (reader.WaveFormat.SampleRate, reader.WaveFormat.Channels, reader.WaveFormat.BitsPerSample));
        Assert.Equal(3.0 / 44_100, reader.TotalTime.TotalSeconds, 1e-6);
        Assert.Equal(samples, ReadAll(reader));
    }

    [Fact]
    public void ATruncatedFileGivesTheFramesItHas()
    {
        var bytes = Aiff(null, 16, 1, [0.5f, 0.5f, 0.5f, 0.5f]);
        File.WriteAllBytes(_path, bytes[..^4]);

        using var reader = new AiffReader(_path);

        Assert.Equal([0.5f, 0.5f], ReadAll(reader));
    }

    [Fact]
    public void CompressedOrBrokenFilesAreRefused()
    {
        byte[][] files =
        [
            Aiff("ima4", 16, 1, [0f]),
            Encoding.ASCII.GetBytes("#EXTM3U\n/etc/passwd\n"),
            [],
            Aiff(null, 16, 1, [0f])[..20],
            Aiff(null, 16, 0, []),
        ];
        foreach (var file in files)
        {
            File.WriteAllBytes(_path, file);
            Assert.Throws<InvalidDataException>(() => new AiffReader(_path));
        }
    }

    private static float[] ReadAll(AiffReader reader)
    {
        var bytes = new byte[16]; // smaller than the file: more than one read
        List<float> samples = [];
        int read;
        while ((read = reader.Read(bytes, 0, bytes.Length)) > 0)
        {
            for (var i = 0; i < read; i += 4) samples.Add(BitConverter.ToSingle(bytes, i));
        }
        return [.. samples];
    }

    /// <summary>An AIFF (<paramref name="compression"/> null) or AIFF-C file at 44.1 kHz, with an odd-sized chunk first.</summary>
    private static byte[] Aiff(string? compression, int bits, int channels, float[] samples)
    {
        var size = bits / 8;
        var data = new byte[8 + samples.Length * size]; // offset and block size, both 0
        Span<byte> word = stackalloc byte[4];
        for (var i = 0; i < samples.Length; i++)
        {
            var at = data.AsSpan(8 + i * size, size);
            if (compression == "fl32") BinaryPrimitives.WriteSingleBigEndian(at, samples[i]);
            else if (compression == "FL64") BinaryPrimitives.WriteDoubleBigEndian(at, samples[i]);
            else
            {
                BinaryPrimitives.WriteInt32BigEndian(word, (int)(samples[i] * 2147483648.0));
                word[..size].CopyTo(at);
                if (compression == "sowt") at.Reverse();
            }
        }
        List<byte> common = [0, (byte)channels, 0, 0, 0, (byte)(channels == 0 ? 0 : samples.Length / channels), 0, (byte)bits];
        common.AddRange([0x40, 0x0E, 0xAC, 0x44, 0, 0, 0, 0, 0, 0]); // 44100 as an 80-bit float
        if (compression is not null) common.AddRange([.. Encoding.ASCII.GetBytes(compression), 0, 0]);
        List<byte> file = [.. Encoding.ASCII.GetBytes(compression is null ? "AIFF" : "AIFC")];
        foreach (var (id, body) in new[] { ("NAME", "abc"u8.ToArray()), ("COMM", [.. common]), ("SSND", data) })
        {
            file.AddRange(Encoding.ASCII.GetBytes(id));
            file.AddRange(BigEndian(body.Length));
            file.AddRange(body);
            if (body.Length % 2 == 1) file.Add(0);
        }
        return [.. "FORM"u8, .. BigEndian(file.Count), .. file];
    }

    private static byte[] BigEndian(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }
}
