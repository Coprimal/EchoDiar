using System.Buffers.Binary;
using System.IO.Compression;
using Color = Windows.UI.Color;

// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

/// <summary>
/// The pixels of <see cref="NotifyIcon"/>: the logo's frames read from the .ico the App gives (windows/tools/make-icons.sh
/// writes each frame as an 8-bit RGBA PNG), the badge drawn over them, and the StatusNotifierItem <c>IconPixmap</c>
/// format. Pure functions, no I/O except <see cref="ReadIco"/>.
/// </summary>
internal static class NotifyIconPixels
{
    /// <summary>The largest frame sent to the tray host: the panel shows 16 px at 100 % up to 32 px at 200 %.</summary>
    private const int MaxSize = 64;

    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// The square frames of the .ico at <paramref name="path"/> up to 64 px, by size, as <see cref="GlyphPixels"/> takes
    /// them (0xAARRGGBB, straight alpha, rows from the top). Frames that are not 8-bit RGBA or RGB PNGs (BMP frames,
    /// palettes, interlacing) are skipped. Throws on I/O errors; a damaged file gives no frames.
    /// </summary>
    public static SortedDictionary<int, uint[]> ReadIco(string path)
    {
        var frames = new SortedDictionary<int, uint[]>();
        var data = File.ReadAllBytes(path);
        if (data.Length < 6 || BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2)) != 1) return frames;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4));
        for (var i = 0; i < count; i++)
        {
            var entry = 6 + 16 * i;
            if (entry + 16 > data.Length) break;
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(entry + 8));
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(entry + 12));
            if (offset >= data.Length || size > data.Length - offset) continue;
            if (DecodePng(data.AsSpan((int)offset, (int)size)) is not { } frame) continue;
            if (frame.Width == frame.Height && frame.Width <= MaxSize) frames[frame.Width] = frame.Pixels;
        }
        return frames;
    }

    /// <summary>
    /// <paramref name="pixels"/> (0xAARRGGBB) as the data of one <c>IconPixmap</c> image: ARGB32 in network byte order.
    /// </summary>
    public static byte[] ToNetworkArgb(uint[] pixels)
    {
        var bytes = new byte[pixels.Length * 4];
        for (var i = 0; i < pixels.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i * 4), pixels[i]);
        return bytes;
    }

    /// <summary>
    /// A copy of the Windows NotifyIcon.GlyphPixels (keep them the same): <paramref name="logo"/> with the badge of
    /// <paramref name="glyph"/> at the bottom-right (macOS logoImage): a disc of <paramref name="fill"/> about 45% of the
    /// icon, flush with the corner, white pause bars for <see cref="NotifyIconGlyph.Pause"/> or three white level bars
    /// (30%, 60% and 45% of the disc high) for <see cref="NotifyIconGlyph.Processing"/>, and a ring around it cleared from
    /// the logo so it reads on any panel. Pixels are <paramref name="size"/> square, row by row from the top, as
    /// 0xAARRGGBB with straight alpha; an empty <paramref name="logo"/> is transparent. Logo pixels away from the badge
    /// are kept.
    /// </summary>
    public static uint[] GlyphPixels(ReadOnlySpan<uint> logo, NotifyIconGlyph glyph, Color fill, int size)
    {
        var pixels = new uint[size * size];
        if (logo.Length == pixels.Length) logo.CopyTo(pixels);
        if (glyph == NotifyIconGlyph.Logo) return pixels;
        // Whole pixels keep the badge's box and bars crisp at 16 px (macOS rounds to whole points too).
        var diameter = (int)Math.Round(size * 0.45);
        var origin = size - diameter;
        var radius = diameter / 2.0;
        var center = origin + radius;
        var knockout = radius + Math.Max(1, size / 16.0);
        // macOS: 1 x 4 bars 2 apart in an 8 wide badge; gap and height snapped so the pair centres in the badge.
        var barWidth = Math.Max(1, (int)Math.Round(diameter / 8.0));
        var gap = Snap(diameter / 4.0, diameter);
        var barHeight = Snap(diameter / 2.0, diameter);
        var barLeft = origin + (diameter - 2 * barWidth - gap) / 2;
        var barTop = origin + (diameter - barHeight) / 2;
        // Processing: three bars one bar width apart, each snapped so it centres in the badge (an audio level).
        var levelLeft = origin + (diameter - 5 * barWidth) / 2;
        int[] levelHeights = [Snap(diameter * 0.3, diameter), Snap(diameter * 0.6, diameter), Snap(diameter * 0.45, diameter)];
        for (var y = Math.Max(0, (int)(center - knockout - 1)); y < size; y++)
        {
            for (var x = Math.Max(0, (int)(center - knockout - 1)); x < size; x++)
            {
                double px = x + 0.5 - center, py = y + 0.5 - center;
                var distance = Math.Sqrt(px * px + py * py);
                var cleared = Math.Clamp(knockout - distance + 0.5, 0, 1);
                if (cleared <= 0) continue;
                var under = pixels[y * size + x];
                var underAlpha = (under >> 24) / 255.0 * (1 - cleared);
                var badgeAlpha = Math.Clamp(radius - distance + 0.5, 0, 1) * fill.A / 255.0;
                var bar = glyph switch
                {
                    NotifyIconGlyph.Pause => y >= barTop && y < barTop + barHeight
                        && (x >= barLeft && x < barLeft + barWidth || x >= barLeft + barWidth + gap && x < barLeft + 2 * barWidth + gap),
                    NotifyIconGlyph.Processing => IsLevelBar(x - levelLeft, y - origin, barWidth, diameter, levelHeights),
                    _ => false,
                };
                double r = bar ? 255 : fill.R, g = bar ? 255 : fill.G, b = bar ? 255 : fill.B;
                // The badge over what is left of the logo, in straight alpha.
                var alpha = badgeAlpha + underAlpha * (1 - badgeAlpha);
                if (alpha <= 0)
                {
                    pixels[y * size + x] = 0;
                    continue;
                }
                var keep = underAlpha * (1 - badgeAlpha);
                uint Channel(double badge, int shift) =>
                    (uint)Math.Round((badge * badgeAlpha + (under >> shift & 0xFF) * keep) / alpha);
                pixels[y * size + x] = (uint)Math.Round(alpha * 255) << 24 | Channel(r, 16) << 16 | Channel(g, 8) << 8 | Channel(b, 0);
            }
        }
        return pixels;
    }

    /// <summary>
    /// Whether (<paramref name="x"/>, <paramref name="y"/>), from the left of the first bar and the badge's top, is on one
    /// of the level bars: <paramref name="width"/> wide, a width apart, each centred in <paramref name="diameter"/> rows.
    /// </summary>
    private static bool IsLevelBar(int x, int y, int width, int diameter, int[] heights)
    {
        if (x < 0 || x % (2 * width) >= width) return false;
        var index = x / (2 * width);
        if (index >= heights.Length) return false;
        var top = (diameter - heights[index]) / 2;
        return y >= top && y < top + heights[index];
    }

    /// <summary>The whole number nearest <paramref name="target"/> (at least 1) that centres in <paramref name="span"/> pixels: same parity.</summary>
    private static int Snap(double target, int span)
    {
        var n = (int)Math.Round(target);
        if ((span - n) % 2 != 0) n += target > n ? 1 : -1;
        return n >= 1 ? n : n + 2;
    }

    /// <summary>
    /// An 8-bit, non-interlaced RGBA (colour type 6) or RGB (type 2) PNG as 0xAARRGGBB pixels; null for any other PNG or
    /// a damaged one. Chunk CRCs are not checked (the file is the app's own).
    /// </summary>
    private static (int Width, int Height, uint[] Pixels)? DecodePng(ReadOnlySpan<byte> png)
    {
        if (png.Length < 33 || !png[..8].SequenceEqual(PngSignature)) return null;
        int width = 0, height = 0, channels = 0;
        using var compressed = new MemoryStream();
        var at = 8;
        while (at + 12 <= png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png[at..]);
            if (length < 0 || at + 12 + length > png.Length) return null;
            var type = png.Slice(at + 4, 4);
            var body = png.Slice(at + 8, length);
            if (type.SequenceEqual("IHDR"u8))
            {
                if (length < 13) return null;
                width = BinaryPrimitives.ReadInt32BigEndian(body);
                height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                var depth = body[8];
                var colorType = body[9];
                var interlace = body[12];
                channels = colorType switch { 6 => 4, 2 => 3, _ => 0 };
                if (depth != 8 || channels == 0 || interlace != 0 || width <= 0 || height <= 0 || width > 1024 || height > 1024)
                {
                    return null;
                }
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                compressed.Write(body);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                break;
            }
            at += 12 + length;
        }
        if (channels == 0) return null;
        var stride = width * channels;
        var raw = new byte[(stride + 1) * height];
        try
        {
            compressed.Position = 0;
            using var inflate = new ZLibStream(compressed, CompressionMode.Decompress);
            inflate.ReadExactly(raw);
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
        {
            return null;
        }
        var previous = new byte[stride];
        var line = new byte[stride];
        var pixels = new uint[width * height];
        for (var y = 0; y < height; y++)
        {
            var filter = raw[y * (stride + 1)];
            raw.AsSpan(y * (stride + 1) + 1, stride).CopyTo(line);
            if (!Unfilter(filter, line, previous, channels)) return null;
            for (var x = 0; x < width; x++)
            {
                var p = x * channels;
                uint alpha = channels == 4 ? line[p + 3] : 0xFFu;
                pixels[y * width + x] = alpha << 24 | (uint)line[p] << 16 | (uint)line[p + 1] << 8 | line[p + 2];
            }
            (previous, line) = (line, previous);
        }
        return (width, height, pixels);
    }

    /// <summary>Undoes a PNG scanline filter in place (PNG 1.2 section 6); false for an unknown filter.</summary>
    private static bool Unfilter(byte filter, byte[] line, byte[] previous, int bpp)
    {
        for (var i = 0; i < line.Length; i++)
        {
            int left = i >= bpp ? line[i - bpp] : 0;
            int up = previous[i];
            int upLeft = i >= bpp ? previous[i - bpp] : 0;
            var predictor = filter switch
            {
                0 => 0,
                1 => left,
                2 => up,
                3 => (left + up) / 2,
                4 => Paeth(left, up, upLeft),
                _ => -1,
            };
            if (predictor < 0) return false;
            line[i] = (byte)(line[i] + predictor);
        }
        return true;
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
