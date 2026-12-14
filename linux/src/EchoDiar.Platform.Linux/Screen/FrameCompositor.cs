using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using EchoDiar.Core.Screen;
using SkiaSharp;

// Linux twin of windows/src/EchoDiar.Platform/Screen/FrameCompositor.cs: the same frames drawn with SkiaSharp on the CPU
// (raster surfaces over two native buffers) instead of Direct2D on the capture device.
namespace EchoDiar.Platform.Screen;

/// <summary>
/// Draws one video frame of a fixed, even output size with SkiaSharp on the CPU: black, then a captured BGRx frame
/// cropped and aspect-fitted (black bars) or the placeholder (macOS <c>ScreenPlaceholder</c>: the localized text in
/// bold white letters of about height / 12, centred, wrapped to 80 % of the width), then <see cref="Overlay"/>. The last
/// captured picture is kept without overlays, so <see cref="Recompose"/> draws new overlays on it (a moving camera
/// bubble, fading click rings) when no new capture frame came. <see cref="ReadPixels"/> copies the last drawn frame as
/// top-down BGRA rows.
/// </summary>
/// <remarks>
/// Not thread-safe. Two buffers of the output size are allocated once: the kept picture and the output. A frame with
/// no overlay drawn is read from the kept picture directly; the first overlay drawing copies it to the output first.
/// The alpha bytes of the output are not guaranteed to be 255 (a captured frame's x bytes may come through): read it as
/// BGRx.
/// </remarks>
internal sealed unsafe class FrameCompositor : IDisposable
{
    private const string FontFamily = "sans-serif"; // fontconfig's default sans face

    private static readonly SKColor BubblePlaceholder = new(0x3B, 0x3B, 0x3B); // CameraBubbleWindow's placeholder grey
    private static readonly SKColor RingColor = new(0xFF, 0xD6, 0x0A); // yellow
    private static readonly SKSamplingOptions Linear = new(SKFilterMode.Linear, SKMipmapMode.None);

    private readonly string _placeholderText;
    private readonly int _bytes;
    private readonly byte* _base; // the last captured picture, aspect-fitted, without overlays
    private readonly byte* _output; // the placeholder, or the kept picture with overlays
    private readonly SKSurface _baseSurface;
    private readonly SKSurface _outputSurface;
    private readonly SKPaint _sourcePaint = new() { BlendMode = SKBlendMode.Src };
    private readonly SKPaint _fillPaint = new() { IsAntialias = true };
    private readonly SKPaint _strokePaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke };
    private byte* _frame; // the buffer holding the last composed frame: _output, or _base when no overlay drew on it
    private bool _hasBase;
    private bool _disposed;

    // The camera bubble's latest frame, copied into a buffer of its size (replaced when the size changes).
    private byte* _camera;
    private SKImage? _cameraImage;
    private int _cameraWidth;
    private int _cameraHeight;

    /// <param name="size">The output size, even and positive.</param>
    /// <param name="placeholderText">Already localized ("Screen recording off").</param>
    public FrameCompositor(ScreenGeometry.Size size, string placeholderText)
    {
        if (size.Width <= 0 || size.Height <= 0 || size.Width % 2 != 0 || size.Height % 2 != 0)
        {
            throw new ArgumentException($"The output size must be even and positive: {size.Width}x{size.Height}");
        }
        if ((long)size.Width * 4 * size.Height > int.MaxValue)
        {
            throw new ArgumentException($"The output size is too large: {size.Width}x{size.Height}");
        }
        Size = size;
        _placeholderText = placeholderText;
        _bytes = size.Width * 4 * size.Height;
        try
        {
            _base = (byte*)NativeMemory.AllocZeroed((nuint)_bytes);
            _output = (byte*)NativeMemory.AllocZeroed((nuint)_bytes);
            _frame = _output;
            var info = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            _baseSurface = SKSurface.Create(info, (nint)_base, size.Width * 4)
                ?? throw new InvalidOperationException($"Could not create a {size.Width}x{size.Height} Skia surface");
            _outputSurface = SKSurface.Create(info, (nint)_output, size.Width * 4)
                ?? throw new InvalidOperationException($"Could not create a {size.Width}x{size.Height} Skia surface");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The output size, in pixels.</summary>
    public ScreenGeometry.Size Size { get; }

    /// <summary>Drawn on top of every captured picture (camera bubble, click rings), with the output size. Null: nothing.</summary>
    public Action<ScreenGeometry.Size>? Overlay { get; set; }

    /// <summary>
    /// Draws <paramref name="bgrx"/> (top-down, <paramref name="stride"/> bytes a row; the x bytes are ignored) cropped
    /// to <paramref name="crop"/> (its pixels, clipped to the frame) and aspect-fitted, then <see cref="Overlay"/>. An
    /// empty crop draws black (the stream before its first frame), which counts as a captured picture for
    /// <see cref="Recompose"/>.
    /// </summary>
    public void Compose(ReadOnlySpan<byte> bgrx, int width, int height, int stride, ScreenGeometry.Rect crop)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var canvas = _baseSurface.Canvas;
        canvas.Clear(SKColors.Black);
        int left = Math.Clamp(crop.X, 0, Math.Max(width, 0)), top = Math.Clamp(crop.Y, 0, Math.Max(height, 0));
        int right = Math.Clamp(crop.X + crop.Width, left, Math.Max(width, 0));
        int bottom = Math.Clamp(crop.Y + crop.Height, top, Math.Max(height, 0));
        if (right - left > 0 && bottom - top > 0)
        {
            if (stride < width * 4 || bgrx.Length < (long)stride * (height - 1) + width * 4)
            {
                throw new ArgumentException($"A {width}x{height} frame needs rows of {width * 4} bytes: stride {stride}, {bgrx.Length} bytes");
            }
            fixed (byte* pixels = bgrx)
            {
                // Captured frames are opaque screen content: their x byte is not a coverage, so it is ignored.
                using var image = SKImage.FromPixels(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque),
                    (nint)pixels, stride) ?? throw new InvalidOperationException($"Could not wrap a {width}x{height} frame");
                var fit = ScreenGeometry.AspectFit(new ScreenGeometry.Size(right - left, bottom - top), Size);
                canvas.DrawImage(image, SKRect.Create(left, top, right - left, bottom - top),
                    SKRect.Create(fit.X, fit.Y, fit.Width, fit.Height), Linear, _sourcePaint);
            }
        }
        _hasBase = true;
        DrawOverlay();
    }

    /// <summary>Draws the placeholder (no overlay).</summary>
    public void ComposePlaceholder()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var canvas = _outputSurface.Canvas;
        canvas.Clear(SKColors.Black);
        DrawPlaceholder(canvas);
        _frame = _output;
        _hasBase = false;
    }

    /// <summary>The last captured picture again with <see cref="Overlay"/>; false, nothing drawn, when there is none.</summary>
    public bool Recompose()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_hasBase) return false;
        DrawOverlay();
        return true;
    }

    /// <summary>
    /// Keeps <paramref name="bgra"/> (top-down, <paramref name="stride"/> bytes a row, drawn as opaque) as the camera
    /// frame <see cref="DrawBubble"/> draws.
    /// </summary>
    public void SetCameraFrame(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (width <= 0 || height <= 0 || stride < width * 4 || bgra.Length < (long)stride * (height - 1) + width * 4)
        {
            throw new ArgumentException($"A {width}x{height} camera frame needs rows of {width * 4} bytes: stride {stride}, {bgra.Length} bytes");
        }
        _cameraImage?.Dispose(); // it wraps the buffer, rewritten below
        _cameraImage = null;
        var row = width * 4;
        if (_camera is null || width != _cameraWidth || height != _cameraHeight)
        {
            ReleaseCamera();
            _camera = (byte*)NativeMemory.Alloc((nuint)row * (nuint)height);
            _cameraWidth = width;
            _cameraHeight = height;
        }
        for (var y = 0; y < height; y++)
        {
            bgra.Slice(y * stride, row).CopyTo(new Span<byte>(_camera + (long)y * row, row));
        }
        _cameraImage = SKImage.FromPixels(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque),
            (nint)_camera, row);
    }

    /// <summary>Clips the next drawings to <paramref name="clip"/> (output pixels) until <see cref="PopClip"/>. In <see cref="Overlay"/> only.</summary>
    public void PushClip(ScreenGeometry.Rect clip)
    {
        var canvas = _outputSurface.Canvas;
        canvas.Save();
        canvas.ClipRect(SKRect.Create(clip.X, clip.Y, clip.Width, clip.Height));
    }

    public void PopClip() => _outputSurface.Canvas.Restore();

    /// <summary>
    /// The camera bubble in <paramref name="bounds"/> (output pixels): the camera frame's centred square in a circle,
    /// or the grey placeholder without <paramref name="camera"/> or a frame. In <see cref="Overlay"/> only.
    /// </summary>
    public void DrawBubble(ScreenGeometry.Rect bounds, bool camera)
    {
        var canvas = OverlayCanvas();
        var oval = SKRect.Create(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        if (!camera || _cameraImage is null)
        {
            _fillPaint.Color = BubblePlaceholder;
            canvas.DrawOval(oval, _fillPaint);
            return;
        }
        // The shader maps the frame's centred square onto the bubble.
        float side = Math.Min(_cameraWidth, _cameraHeight);
        float scaleX = bounds.Width / side, scaleY = bounds.Height / side;
        var matrix = SKMatrix.CreateScaleTranslation(scaleX, scaleY,
            bounds.X - (_cameraWidth - side) / 2 * scaleX, bounds.Y - (_cameraHeight - side) / 2 * scaleY);
        using var shader = SKShader.CreateImage(_cameraImage, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Linear, matrix);
        _fillPaint.Color = SKColors.White; // the shader's colours at full opacity
        _fillPaint.Shader = shader;
        try
        {
            canvas.DrawOval(oval, _fillPaint);
        }
        finally
        {
            _fillPaint.Shader = null;
        }
    }

    /// <summary>
    /// A click ring at (<paramref name="x"/>, <paramref name="y"/>), output pixels: yellow, with a dark edge on both
    /// sides so it reads on any background. In <see cref="Overlay"/> only.
    /// </summary>
    public void DrawRing(float x, float y, float radius, float stroke, float opacity)
    {
        var canvas = OverlayCanvas();
        _strokePaint.Color = SKColors.Black.WithAlpha(Alpha(0.55f * opacity));
        _strokePaint.StrokeWidth = stroke * 2;
        canvas.DrawCircle(x, y, radius, _strokePaint);
        _strokePaint.Color = RingColor.WithAlpha(Alpha(0.95f * opacity));
        _strokePaint.StrokeWidth = stroke;
        canvas.DrawCircle(x, y, radius, _strokePaint);
    }

    /// <summary>
    /// Copies the last composed frame into <paramref name="destination"/> (at least width * 4 * height bytes): BGRA rows
    /// top-down, width * 4 bytes apart.
    /// </summary>
    public void ReadPixels(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (destination.Length < _bytes)
        {
            throw new ArgumentException($"A {Size.Width}x{Size.Height} frame needs {_bytes} bytes", nameof(destination));
        }
        new ReadOnlySpan<byte>(_frame, _bytes).CopyTo(destination);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseCamera();
        _baseSurface?.Dispose();
        _outputSurface?.Dispose();
        _sourcePaint.Dispose();
        _fillPaint.Dispose();
        _strokePaint.Dispose();
        NativeMemory.Free(_base);
        NativeMemory.Free(_output);
        _frame = null;
    }

    /// <summary>
    /// <see cref="Overlay"/> on the kept picture. Until an overlay draws, the frame is the kept picture itself; any clip
    /// the overlay leaves pushed is dropped.
    /// </summary>
    private void DrawOverlay()
    {
        _frame = _base;
        if (Overlay is not { } overlay) return;
        var canvas = _outputSurface.Canvas;
        var saved = canvas.SaveCount;
        try
        {
            overlay(Size);
        }
        finally
        {
            canvas.RestoreToCount(saved);
        }
    }

    /// <summary>The output canvas, holding the kept picture (copied there on the first overlay drawing of a frame).</summary>
    private SKCanvas OverlayCanvas()
    {
        if (_frame != _output)
        {
            new ReadOnlySpan<byte>(_base, _bytes).CopyTo(new Span<byte>(_output, _bytes));
            _frame = _output;
        }
        return _outputSurface.Canvas;
    }

    private void ReleaseCamera()
    {
        _cameraImage?.Dispose();
        _cameraImage = null;
        if (_camera is not null) NativeMemory.Free(_camera);
        _camera = null;
        _cameraWidth = 0;
        _cameraHeight = 0;
    }

    /// <summary>The placeholder text, bold white, centred, wrapped to 80 % of the width (drawn once per recording).</summary>
    private void DrawPlaceholder(SKCanvas canvas)
    {
        if (_placeholderText.Length == 0) return;
        var text = _placeholderText.Normalize(NormalizationForm.FormC); // precomposed letters: no shaping here
        using var font = new SKFont(PlaceholderTypeface(text), Size.Height / 12f)
        {
            Edging = SKFontEdging.Antialias,
            Subpixel = true,
        };
        using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        var lines = Wrap(text, font, Size.Width * 0.8f);
        var lineHeight = font.Spacing;
        var top = (Size.Height - lineHeight * lines.Count) / 2;
        var ascent = -font.Metrics.Ascent;
        for (var i = 0; i < lines.Count; i++)
        {
            canvas.DrawText(lines[i], Size.Width / 2f, top + i * lineHeight + ascent, SKTextAlign.Center, font, paint);
        }
    }

    /// <summary>
    /// The bold sans face, or, when it lacks a letter of <paramref name="text"/> (Chinese), the face fontconfig picks
    /// for that letter. Typefaces are not disposed: SkiaSharp shares one managed typeface per native one, which Uno's
    /// text rendering may hold too.
    /// </summary>
    private static SKTypeface? PlaceholderTypeface(string text)
    {
        var typeface = SKTypeface.FromFamilyName(FontFamily, SKFontStyle.Bold);
        using var font = new SKFont(typeface);
        foreach (var rune in text.EnumerateRunes())
        {
            ReadOnlySpan<int> codepoint = [rune.Value];
            if (Rune.IsWhiteSpace(rune) || font.ContainsGlyphs(codepoint)) continue;
            var locale = CultureInfo.CurrentUICulture.Name;
            string[] languages = locale.Length > 0 ? [locale] : [];
            return SKFontManager.Default.MatchCharacter(FontFamily, SKFontStyle.Bold, languages, rune.Value) ?? typeface;
        }
        return typeface;
    }

    /// <summary>
    /// <paramref name="text"/> in lines no wider than <paramref name="width"/>: broken at spaces, and between letters
    /// inside a word wider than a line (or a text without spaces).
    /// </summary>
    private static List<string> Wrap(string text, SKFont font, float width)
    {
        var lines = new List<string>();
        var line = new StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = line.Length == 0 ? word : $"{line} {word}";
            if (font.MeasureText(candidate) <= width)
            {
                line.Clear().Append(candidate);
                continue;
            }
            if (line.Length > 0)
            {
                lines.Add(line.ToString());
                line.Clear();
            }
            var letters = StringInfo.GetTextElementEnumerator(word);
            while (letters.MoveNext())
            {
                var letter = letters.GetTextElement();
                if (line.Length > 0 && font.MeasureText($"{line}{letter}") > width)
                {
                    lines.Add(line.ToString());
                    line.Clear();
                }
                line.Append(letter);
            }
        }
        if (line.Length > 0) lines.Add(line.ToString());
        return lines;
    }

    private static byte Alpha(float alpha) => (byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255);
}
