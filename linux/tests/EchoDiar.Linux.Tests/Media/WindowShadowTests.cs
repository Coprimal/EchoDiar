using EchoDiar.Linux.Core.Media;

namespace EchoDiar.Linux.Tests.Media;

// Guards the size of a window video: GNOME's window stream includes the window's transparent shadow, which became a black
// border in the video.
public sealed class WindowShadowTests
{
    private const int Width = 200;
    private const int Height = 160;
    private const int Stride = Width * 4 + 16;

    /// <summary>A frame with a faint shadow everywhere and a window of <paramref name="alpha"/> inside the margins.</summary>
    private static byte[] Frame(WindowShadow.Margins margins, byte alpha = 255, int corner = 0)
    {
        var frame = new byte[Stride * Height];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                int left = x - margins.Left, top = y - margins.Top;
                int right = Width - margins.Right - 1 - x, bottom = Height - margins.Bottom - 1 - y;
                var inside = left >= 0 && top >= 0 && right >= 0 && bottom >= 0
                    && Math.Min(left, right) + Math.Min(top, bottom) >= corner;
                frame[y * Stride + x * 4 + 3] = inside ? alpha : (byte)90;
            }
        }
        return frame;
    }

    [Fact]
    public void FindsTheShadowOnEachSideBehindRoundedCorners()
    {
        var margins = new WindowShadow.Margins(12, 10, 14, 20);

        Assert.Equal(margins, WindowShadow.Find(Frame(margins, corner: 8), Width, Height, Stride));
    }

    [Fact]
    public void AWindowWithoutAShadowKeepsItsWholeFrame() =>
        Assert.Equal(default(WindowShadow.Margins), WindowShadow.Find(Frame(default), Width, Height, Stride));

    [Fact]
    public void ASlightlyTranslucentWindowIsStillFound()
    {
        var margins = new WindowShadow.Margins(12, 12, 12, 12);

        Assert.Equal(margins, WindowShadow.Find(Frame(margins, alpha: 217), Width, Height, Stride));
    }

    [Fact]
    public void AFrameNotDrawnYetGivesNoAnswer() =>
        Assert.Null(WindowShadow.Find(new byte[Stride * Height], Width, Height, Stride));

    [Fact]
    public void AMarginTooLargeForAShadowIsNotCut() =>
        Assert.Equal(default(WindowShadow.Margins),
            WindowShadow.Find(Frame(new WindowShadow.Margins(90, 10, 10, 10)), Width, Height, Stride));
}
