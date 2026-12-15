using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using EchoDiar.Core;
using EchoDiar.Core.Json;
using HarfBuzzSharp;
using SkiaSharp;
using Buffer = HarfBuzzSharp.Buffer;

namespace EchoDiar.Platform.SystemServices;

/// <summary>
/// The PDF of a conversation on Linux, which has no WebView2 to print one: draws the document
/// <see cref="ConversationExport.Html"/> makes (its own fixed tags only, with the sizes of its style) on pages of the
/// region's paper size. The text stays text: it can be searched and copied. Letters the sans-serif font lacks come from
/// the font fontconfig picks for them; HarfBuzz shapes them, and Arabic and Hebrew run right to left in a left to right
/// paragraph, as in the other apps' PDFs. No process, no network.
/// </summary>
public static class PdfDocumentWriter
{
    private const float Margin = 54; // macOS's
    private const float BodySize = 11;
    private const float LineHeight = 1.5f;
    private static readonly SKColor TextColor = new(0x1d, 0x1d, 0x1f), DateColor = new(0x6e, 0x6e, 0x73);

    /// <summary>Writes the PDF of <paramref name="html"/> to <paramref name="path"/>, whole or not at all.</summary>
    public static void Write(string html, string path)
    {
        using var stream = new MemoryStream();
        Render(html, stream);
        AtomicFile.Write(path, stream.ToArray());
    }

    private static void Render(string html, Stream stream)
    {
        var (title, blocks) = Parse(html);
        var metadata = SKDocumentPdfMetadata.Default;
        metadata.Title = title;
        metadata.Creator = "EchoDiar";
        metadata.Creation = DateTime.Now;
        using var document = SKDocument.CreatePdf(stream, metadata) ?? throw new InvalidOperationException("Skia could not start a PDF.");
        using var fonts = new Fonts();
        new Pages(document, fonts).Draw(blocks);
        document.Close();
    }

    // The document

    /// <summary>
    /// One heading, paragraph or list item. <paramref name="Bold"/> is how many of the first characters are bold;
    /// <paramref name="Marker"/> hangs before the indent.
    /// </summary>
    private sealed record Block(string Text, int Bold, float Size, float Before, float After, float Indent = 0,
        string? Marker = null, bool IsHeading = false, bool IsDate = false);

    private static (string Title, List<Block> Blocks) Parse(string html)
    {
        // The body is well-formed XML with every text escaped; the head is not (doctype, meta).
        var start = html.IndexOf("<body>", StringComparison.Ordinal);
        var end = html.LastIndexOf("</body>", StringComparison.Ordinal);
        if (start < 0 || end < start) throw new InvalidDataException("The document has no body.");
        var xml = WithoutControlCharacters(html[start..(end + "</body>".Length)]);
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        var body = XElement.Load(reader);

        var title = "";
        var blocks = new List<Block>();
        foreach (var element in body.Elements())
        {
            switch (element.Name.LocalName)
            {
                case "h1":
                    title = Text(element);
                    blocks.Add(Heading(title, 20, 0, 0.25f));
                    break;
                case "h2": blocks.Add(Heading(Text(element), 15, 1.5f, 0.5f)); break;
                case "h3": blocks.Add(Heading(Text(element), 13, 1.2f, 0.4f)); break;
                case "h4" or "h5": blocks.Add(Heading(Text(element), BodySize, 1, 0.3f)); break;
                case "ul":
                    var items = element.Elements().ToList();
                    for (var i = 0; i < items.Count; i++) blocks.Add(Item(items[i], i == 0, i == items.Count - 1));
                    break;
                default:
                    var isDate = (string?)element.Attribute("class") == "date";
                    var bold = element.Element("strong") is { } strong ? Text(strong).Length : 0;
                    blocks.Add(new Block(Text(element), bold, BodySize, isDate ? 0 : BodySize, isDate ? 0 : BodySize, IsDate: isDate));
                    break;
            }
        }
        return (title, blocks);
    }

    private static Block Heading(string text, float size, float before, float after) =>
        new(text, text.Length, size, before * size, after * size, IsHeading: true);

    private static Block Item(XElement item, bool first, bool last)
    {
        var text = Text(item);
        var marker = "•";
        // A task's box ("☐ text") takes the bullet's place, as on macOS.
        if ((string?)item.Attribute("class") == "task" && text.Length > 1) (marker, text) = (text[..1], text[2..]);
        return new Block(text, 0, BodySize, first ? BodySize : 0, last ? BodySize : 0, 1.4f * BodySize, marker);
    }

    /// <summary>The element's text with each run of white space as one space, as a browser shows it.</summary>
    private static string Text(XElement element) =>
        string.Join(' ', element.Value.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Without the characters XML refuses; a lone surrogate becomes U+FFFD.</summary>
    private static string WithoutControlCharacters(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value >= 0x10000 || XmlConvert.IsXmlChar((char)rune.Value)) result.Append(rune);
        }
        return result.ToString();
    }

    // Layout

    /// <summary>Draws blocks down the pages, breaking between lines; a heading stays with what follows it.</summary>
    private sealed class Pages(SKDocument document, Fonts fonts)
    {
        private readonly SKSize _size = PaperSize();
        private SKCanvas? _canvas;
        private float _y;

        public void Draw(IReadOnlyList<Block> blocks)
        {
            NewPage();
            float after = 0;
            foreach (var block in blocks)
            {
                // Vertical margins collapse, and none shows at the top of a page.
                if (_y > Margin) _y += Math.Max(after, block.Before);
                after = block.After;
                var paragraph = new Paragraph(block, fonts);
                var lines = paragraph.Lines(_size.Width - 2 * Margin - block.Indent);
                var height = block.Size * LineHeight;
                if (block.IsHeading) Reserve(height * lines.Count + block.After + 2 * BodySize * LineHeight);
                using var paint = new SKPaint { Color = block.IsDate ? DateColor : TextColor, IsAntialias = true };
                for (var i = 0; i < lines.Count; i++)
                {
                    Reserve(height);
                    var baseline = _y + fonts.Baseline(block.Size, height);
                    if (i == 0 && block.Marker is { } marker)
                    {
                        var hanging = new Paragraph(new Block(marker, 0, block.Size, 0, 0), fonts);
                        hanging.Draw(_canvas!, paint, 0, marker.Length, Margin, baseline);
                    }
                    paragraph.Draw(_canvas!, paint, lines[i].Start, lines[i].End, Margin + block.Indent, baseline);
                    _y += height;
                }
            }
            document.EndPage();
        }

        /// <summary>Starts a new page when <paramref name="height"/> does not fit on this one.</summary>
        private void Reserve(float height)
        {
            if (_y <= Margin || _y + height <= _size.Height - Margin) return;
            document.EndPage();
            NewPage();
        }

        private void NewPage()
        {
            _canvas = document.BeginPage(_size.Width, _size.Height);
            _y = Margin;
        }

        /// <summary>US Letter where it is the common paper, else A4, in points.</summary>
        private static SKSize PaperSize() =>
            RegionInfo.CurrentRegion.TwoLetterISORegionName is "US" or "CA" or "MX" or "PH" or "CL" or "CO" or "VE"
                ? new SKSize(612, 792)
                : new SKSize(595.28f, 841.89f);
    }

    /// <summary>One block's text: where its lines break, and each line's glyphs.</summary>
    private sealed class Paragraph(Block block, Fonts fonts)
    {
        /// <summary>Beside East Asian letters: closing marks and small kana that may not start a line, and opening marks that may not end one.</summary>
        private const string NotFirst = ",.!?:;)]}%、。，．！？：；）」』】〉》〕］｝’”…‥・ー々ぁぃぅぇぉっゃゅょァィゥェォッャュョ";
        private const string NotLast = "([{（「『【〈《〔［｛‘“";

        private readonly string _text = block.Text;
        private readonly byte[] _levels = Levels(block.Text);

        /// <summary>The lines' ranges in the text, without the space a line breaks at. One empty line for an empty text.</summary>
        public List<(int Start, int End)> Lines(float width)
        {
            var lines = new List<(int, int)>();
            int start = 0, end = 0;
            float used = 0;
            for (var at = 0; at < _text.Length;)
            {
                var next = NextBreak(at);
                var wordEnd = _text[next - 1] == ' ' ? next - 1 : next;
                var word = Width(at, wordEnd);
                if (used + word > width && end > start)
                {
                    lines.Add((start, end));
                    (start, used) = (at, 0);
                }
                // Wider than a line by itself (a long link, or Thai, which has no spaces): broken between letters.
                if (word > width)
                {
                    int fit;
                    while ((fit = Fit(at, wordEnd, width)) < wordEnd)
                    {
                        lines.Add((at, fit));
                        start = at = fit;
                    }
                    word = Width(at, wordEnd);
                }
                end = wordEnd;
                used += word + (next > wordEnd ? Width(wordEnd, next) : 0);
                at = next;
            }
            lines.Add((start, end));
            return lines;
        }

        /// <summary>Where the next word starts: after a space, or between East Asian letters, which have none.</summary>
        private int NextBreak(int at)
        {
            for (var i = at; i < _text.Length;)
            {
                if (_text[i] == ' ') return i + 1;
                var last = i;
                i += StringInfo.GetNextTextElementLength(_text, i);
                if (i < _text.Length && _text[i] != ' ' && (IsEastAsian(last) || IsEastAsian(i))
                    && !NotFirst.Contains(_text[i]) && !NotLast.Contains(_text[last]))
                {
                    return i;
                }
            }
            return _text.Length;
        }

        private bool IsEastAsian(int at) =>
            Rune.TryGetRuneAt(_text, at, out var rune) && rune.Value is >= 0x2E80 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF
                or >= 0xFF00 and <= 0xFFEF or >= 0x20000 and <= 0x3FFFF;

        /// <summary>The end of the letters from <paramref name="at"/> that fit <paramref name="width"/>; at least one.</summary>
        private int Fit(int at, int end, float width)
        {
            var fit = at + StringInfo.GetNextTextElementLength(_text, at);
            var used = Width(at, fit);
            while (fit < end)
            {
                var next = fit + StringInfo.GetNextTextElementLength(_text, fit);
                used += Width(fit, next);
                if (used > width) break;
                fit = next;
            }
            return fit;
        }

        private float Width(int start, int end) => Runs(start, end).Sum(r => fonts.Width(_text[r.Start..r.End], r.Face, r.Level % 2 == 1, block.Size));

        public void Draw(SKCanvas canvas, SKPaint paint, int start, int end, float x, float baseline)
        {
            foreach (var run in InVisualOrder(Runs(start, end)))
            {
                x += fonts.Draw(canvas, paint, _text[run.Start..run.End], run.Face, run.Level % 2 == 1, block.Size, x, baseline);
            }
        }

        private readonly record struct Run(int Start, int End, Face Face, byte Level);

        /// <summary>The range in runs of one font and one direction, in reading order.</summary>
        private List<Run> Runs(int start, int end)
        {
            var runs = new List<Run>();
            for (var at = start; at < end;)
            {
                var next = Math.Min(end, at + StringInfo.GetNextTextElementLength(_text, at));
                var face = fonts.FaceFor(_text[at..next], at < block.Bold);
                if (runs.Count > 0 && runs[^1] is var last && last.Face == face && last.Level == _levels[at]) runs[^1] = last with { End = next };
                else runs.Add(new Run(at, next, face, _levels[at]));
                at = next;
            }
            return runs;
        }

        /// <summary>Unicode's rule L2: from the highest level down to 1, each stretch at or above it is reversed.</summary>
        private static List<Run> InVisualOrder(List<Run> runs)
        {
            for (var level = 2; level >= 1; level--)
            {
                for (var i = 0; i < runs.Count; i++)
                {
                    var first = i;
                    while (i < runs.Count && runs[i].Level >= level) i++;
                    runs.Reverse(first, i - first);
                }
            }
            return runs;
        }

        /// <summary>
        /// Each character's direction level in a left to right paragraph: 1 for right to left letters, 2 for numbers
        /// after them, 0 for the rest. Spaces and marks between two of the first kinds go with them, and so does the
        /// bracket that closes one of theirs. A short form of Unicode's bidirectional algorithm, without its explicit
        /// embedding characters.
        /// </summary>
        private static byte[] Levels(string text)
        {
            var levels = new byte[text.Length];
            var rightToLeft = false; // the last letter's direction
            var neutral = -1; // where the marks after a right to left letter or its number started
            var brackets = new Stack<int>(); // the open ones' places
            for (var i = 0; i < text.Length;)
            {
                Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var length);
                var isDigit = Rune.IsDigit(rune) || IsInNumber(text, i);
                var isLetter = Rune.IsLetter(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark && neutral < 0;
                if (isLetter) rightToLeft = IsRightToLeft(rune.Value);
                if (text[i] is '(' or '[' or '{') brackets.Push(i);
                var closes = text[i] is ')' or ']' or '}' && brackets.TryPop(out var opening) && levels[opening] == 1;
                var level = (byte)(!rightToLeft ? 0 : isDigit ? 2 : isLetter || closes ? 1 : 0);
                if (level > 0)
                {
                    if (neutral >= 0) levels.AsSpan(neutral, i - neutral).Fill(1);
                    levels.AsSpan(i, length).Fill(level);
                    neutral = -1;
                }
                else if (!rightToLeft)
                {
                    neutral = -1;
                }
                else if (neutral < 0)
                {
                    neutral = i;
                }
                i += length;
            }
            return levels;
        }

        /// <summary>A single separator between two digits (10:30, 1,000, 3.5) is part of the number, or its parts would swap.</summary>
        private static bool IsInNumber(string text, int at) =>
            text[at] is '.' or ',' or ':' or '/' or '\u066B' or '\u066C'
            && at > 0 && at + 1 < text.Length && char.IsDigit(text[at - 1]) && char.IsDigit(text[at + 1]);

        private static bool IsRightToLeft(int rune) =>
            rune is >= 0x0590 and <= 0x08FF or >= 0xFB1D and <= 0xFDFF or >= 0xFE70 and <= 0xFEFF or >= 0x10800 and <= 0x10FFF
                or >= 0x1E800 and <= 0x1EFFF;
    }

    // Fonts

    /// <summary>A typeface as Skia draws it and as HarfBuzz shapes it.</summary>
    private sealed class Face : IDisposable
    {
        private readonly HarfBuzzSharp.Face _face;

        public Face(SKTypeface typeface, bool bold)
        {
            Typeface = typeface;
            // A fallback font without a bold face is thickened.
            Embolden = bold && typeface.FontWeight < (int)SKFontStyleWeight.SemiBold;
            _face = new HarfBuzzSharp.Face((_, tag) => Table(typeface, tag)) { UnitsPerEm = typeface.UnitsPerEm };
            Shaper = new Font(_face);
            Shaper.SetScale(typeface.UnitsPerEm, typeface.UnitsPerEm);
            var position = typeface.VariationDesignPosition;
            if (position is { Length: > 0 })
            {
                // A bold face of a variable font: HarfBuzz must space the bold letters, not the default ones.
                Shaper.SetVariations([.. position.Select(p => new Variation { Tag = (uint)p.Axis, Value = p.Value })]);
            }
        }

        public SKTypeface Typeface { get; }

        public bool Embolden { get; }

        public Font Shaper { get; }

        private static Blob? Table(SKTypeface typeface, Tag tag)
        {
            if (!typeface.TryGetTableData(tag, out var data) || data is null) return null;
            var memory = Marshal.AllocHGlobal(data.Length);
            Marshal.Copy(data, 0, memory, data.Length);
            return new Blob(memory, data.Length, MemoryMode.ReadOnly, () => Marshal.FreeHGlobal(memory));
        }

        /// <summary>The typeface stays: SkiaSharp shares one managed typeface per native one, which Uno may hold too.</summary>
        public void Dispose()
        {
            Shaper.Dispose();
            _face.Dispose();
        }
    }

    /// <summary>The fonts of one document: the sans-serif one, and those picked for letters it lacks.</summary>
    private sealed class Fonts : IDisposable
    {
        private const string Family = "sans-serif"; // fontconfig's default sans face

        private readonly Dictionary<(nint Typeface, bool Bold), Face> _faces = [];
        private readonly Dictionary<(string Letter, bool Bold), Face> _picked = [];
        private readonly Dictionary<(string Text, Face Face, bool RightToLeft), float> _widths = [];
        private readonly Face _regular, _bold;

        public Fonts()
        {
            _regular = FaceOf(SKTypeface.FromFamilyName(Family, SKFontStyle.Normal), false);
            _bold = FaceOf(SKTypeface.FromFamilyName(Family, SKFontStyle.Bold), true);
        }

        public void Dispose()
        {
            foreach (var face in _faces.Values) face.Dispose();
        }

        private Face FaceOf(SKTypeface typeface, bool bold)
        {
            if (!_faces.TryGetValue((typeface.Handle, bold), out var face)) _faces[(typeface.Handle, bold)] = face = new Face(typeface, bold);
            return face;
        }

        /// <summary>The face for one letter with its marks: the sans-serif one when it has them all.</summary>
        public Face FaceFor(string letter, bool bold)
        {
            var main = bold ? _bold : _regular;
            if (letter is [< '\u0080']) return main;
            if (_picked.TryGetValue((letter, bold), out var face)) return face;
            using var font = new SKFont(main.Typeface);
            var missing = letter.EnumerateRunes().FirstOrDefault(r => !IsInvisible(r) && !font.ContainsGlyph(r.Value));
            if (missing != default)
            {
                var locale = CultureInfo.CurrentUICulture.Name;
                string[] languages = locale.Length > 0 ? [locale] : [];
                // By the letter itself when its mark is missing, so both come from one font.
                var first = letter.EnumerateRunes().First();
                face = SKFontManager.Default.MatchCharacter(Family, bold ? SKFontStyle.Bold : SKFontStyle.Normal, languages,
                    IsInvisible(first) ? missing.Value : first.Value) is { } typeface ? FaceOf(typeface, bold) : null;
            }
            return _picked[(letter, bold)] = face ?? main;
        }

        /// <summary>Joiners, variation selectors and other characters no font needs to draw.</summary>
        private static bool IsInvisible(Rune rune) =>
            Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.Control
            || rune.Value is >= 0xFE00 and <= 0xFE0F;

        /// <summary>From a line's top to its baseline, with the letters in the middle of <paramref name="height"/>.</summary>
        public float Baseline(float size, float height)
        {
            using var font = FontOf(_regular, size);
            var metrics = font.Metrics;
            return (height - metrics.Ascent - metrics.Descent) / 2;
        }

        private static SKFont FontOf(Face face, float size) =>
            new(face.Typeface, size) { Embolden = face.Embolden, Subpixel = true, LinearMetrics = true, Hinting = SKFontHinting.None };

        public float Width(string text, Face face, bool rightToLeft, float size)
        {
            var key = (text, face, rightToLeft);
            if (!_widths.TryGetValue(key, out var width))
            {
                using var buffer = Shaped(text, face, rightToLeft);
                foreach (var position in buffer.GetGlyphPositionSpan()) width += position.XAdvance;
                _widths[key] = width /= face.Typeface.UnitsPerEm;
            }
            return width * size;
        }

        /// <summary>Draws one run from <paramref name="x"/>; its width.</summary>
        public float Draw(SKCanvas canvas, SKPaint paint, string text, Face face, bool rightToLeft, float size, float x, float baseline)
        {
            using var buffer = Shaped(text, face, rightToLeft);
            var glyphs = buffer.GetGlyphInfoSpan();
            var positions = buffer.GetGlyphPositionSpan();
            if (glyphs.Length == 0) return 0;
            var scale = size / face.Typeface.UnitsPerEm;
            var bytes = Encoding.UTF8.GetBytes(text);
            using var font = FontOf(face, size);
            using var builder = new SKTextBlobBuilder();
            // With the text and each glyph's place in it, so ligatures and joined letters are copied as their letters.
            var run = builder.AllocateRawPositionedTextRun(font, glyphs.Length, bytes.Length, null);
            bytes.CopyTo(run.Text);
            float advance = 0;
            for (var i = 0; i < glyphs.Length; i++)
            {
                run.Glyphs[i] = (ushort)glyphs[i].Codepoint;
                run.Clusters[i] = glyphs[i].Cluster;
                run.Positions[i] = new SKPoint(advance + positions[i].XOffset * scale, -positions[i].YOffset * scale);
                advance += positions[i].XAdvance * scale;
            }
            using var blob = builder.Build();
            if (blob is not null) canvas.DrawText(blob, x, baseline, paint);
            return advance;
        }

        private static Buffer Shaped(string text, Face face, bool rightToLeft)
        {
            var buffer = new Buffer();
            buffer.AddUtf8(text);
            buffer.GuessSegmentProperties();
            buffer.Direction = rightToLeft ? Direction.RightToLeft : Direction.LeftToRight;
            face.Shaper.Shape(buffer);
            return buffer;
        }
    }
}
