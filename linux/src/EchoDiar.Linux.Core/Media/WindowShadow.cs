namespace EchoDiar.Linux.Core.Media;

/// <summary>
/// The shadow around a window in GNOME's window stream: its frames are the window with the transparent margins the app
/// draws its shadow in, which would be a black border in the video.
/// </summary>
public static class WindowShadow
{
    /// <summary>Pixels outside the window on each side.</summary>
    public readonly record struct Margins(int Left, int Top, int Right, int Bottom);

    /// <summary>The least alpha of the window itself: above any shadow's, under a slightly translucent window's.</summary>
    private const byte WindowAlpha = 0xC0;

    /// <summary>
    /// The margins of a BGRA frame: on each side, how far the window is from the edge on the lines at 1/4, 1/2 and 3/4
    /// (clear of rounded corners), the nearest counting. None (0) when a side's is over a quarter of the frame, which is no
    /// shadow. Null when no line meets the window: nothing is drawn yet.
    /// </summary>
    /// <param name="stride">Bytes from a row to the next.</param>
    public static Margins? Find(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        int left = width, top = height, right = width, bottom = height;
        for (var quarter = 1; quarter <= 3; quarter++)
        {
            int x = width * quarter / 4, y = height * quarter / 4;
            left = Math.Min(left, First(bgra, y * stride, 4, width));
            right = Math.Min(right, First(bgra, y * stride + (width - 1) * 4, -4, width));
            top = Math.Min(top, First(bgra, x * 4, stride, height));
            bottom = Math.Min(bottom, First(bgra, (height - 1) * stride + x * 4, -stride, height));
        }
        if (left == width || top == height) return null;
        return Math.Max(left, right) > width / 4 || Math.Max(top, bottom) > height / 4
            ? default(Margins)
            : new Margins(left, top, right, bottom);
    }

    /// <summary>How many pixels from <paramref name="start"/> on, <paramref name="step"/> bytes apart, come before the window.</summary>
    private static int First(ReadOnlySpan<byte> bgra, int start, int step, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (bgra[start + i * step + 3] >= WindowAlpha) return i;
        }
        return count;
    }
}
