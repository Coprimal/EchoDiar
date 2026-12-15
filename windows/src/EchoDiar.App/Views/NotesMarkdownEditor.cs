using EchoDiar.App.ViewModels;
using EchoDiar.Core.Notes;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;
using VirtualKey = Windows.System.VirtualKey;

namespace EchoDiar.App.Views;

/// <summary>
/// The Notes editor (macOS <c>NotesMarkdownTextView</c>): the plain Markdown text in a RichEditBox, shown as a live
/// preview. The text is parsed after each change (<see cref="MarkdownLivePreview"/>) and only the blocks that changed are
/// styled again, with the character and paragraph formats of the Fluent theme (all of them again when the theme
/// changes); styling never changes the characters. While the editor has the keyboard focus, the Markdown markers of the
/// blocks the selection touches show (in a secondary color), a whole table or code block at once; all others are hidden.
/// A click or drag changes what shows only once the button is up, so the text doesn't move under the pointer. While an
/// input method composes text nothing is styled and no key below acts; styling catches up when the composition ends.
/// <para>
/// RichEdit's own undo is off (it records formatting too): <see cref="NotesUndoHistory"/> keeps the text's states, with
/// the loaded text as its floor (Ctrl+Z, Ctrl+Y, Ctrl+Shift+Z). Enter (and Shift+Enter) continues a list, task or quote
/// or ends it on an empty item, Tab and Shift+Tab indent list items, Ctrl+B, Ctrl+I and Ctrl+E wrap or unwrap the
/// selection in <c>**</c>, <c>*</c> or <c>`</c>, a click on a task's box checks or unchecks it and Ctrl+click opens a web
/// link (<see cref="NotesEditing"/>), each one undo step. Paste inserts plain text only. Every line break typed is a
/// <c>\r</c> in the editor, a <c>\n</c> in <see cref="CurrentText"/>.
/// </para>
/// </summary>
public sealed partial class NotesMarkdownEditor : RichEditBox
{
    /// <summary>
    /// The font of code; RichEdit takes one face name, not a fallback list (MarkdownView's "Cascadia Mono, Consolas"):
    /// Cascadia Mono when installed for all users or for this one, else Consolas.
    /// </summary>
    // Follow-up: the Windows gate saw RichEditBox store this name on code ranges yet draw them in the body font.
    private static readonly string CodeFont =
        File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "CascadiaMono.ttf"))
        || File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "Windows", "Fonts", "CascadiaMono.ttf"))
            ? "Cascadia Mono"
            : "Consolas";

    /// <summary>A wrapped quote line's indent per quote level, in DIPs (macOS 12 pt).</summary>
    private const double QuoteIndent = 12;

    /// <summary>The '=' key (VK_OEM_PLUS).</summary>
    private const VirtualKey EqualsKey = (VirtualKey)0xBB;

    private static readonly UISettings UISettings = new();

    private readonly NotesUndoHistory _history = new();

    /// <summary>The text as last styled; null until <see cref="Load"/>.</summary>
    private ParsedNotes? _parsed;

    /// <summary>The blocks of <see cref="_parsed"/> whose markers show.</summary>
    private HashSet<int> _revealed = [];

    /// <summary>The format of unstyled text in this box (its font and size), read once before any styling.</summary>
    private ITextCharacterFormat? _defaults;

    /// <summary>Each block look's whole character format in the current theme; built on first use, again on a theme change.</summary>
    private readonly Dictionary<Look, ITextCharacterFormat> _looks = [];

    private Palette _palette;

    /// <summary>
    /// A list item's indent for its wrapped lines, in points, by the text shown before its content (a number by its digit
    /// count, at most <see cref="IndentDigits"/>); emptied on each load and theme change, and past
    /// <see cref="MaxIndents"/> entries.
    /// </summary>
    private readonly Dictionary<string, float> _indents = [];

    private const int IndentDigits = 4;
    private const int MaxIndents = 256;
#if HAS_UNO

    /// <summary>
    /// Linux: added to a bullet's left indent. Uno draws the "•" left of the paragraph's first line, so at the first level
    /// it was clipped at the editor's edge (spike 1.6).
    /// </summary>
    private const float LinuxBulletInset = 6;
#endif

    /// <summary>The caret and the look the typing format was last set for.</summary>
    private (int Caret, Look Look)? _typingFormat;

    /// <summary>The story's text ends with RichEdit's final paragraph mark (found at each load; true until then).</summary>
    private bool _finalMark = true;

    /// <summary>The editor changes its own text, selection or formats: the events that raises are not the user's.</summary>
    private bool _styling;

    /// <summary>Between TextCompositionStarted and TextCompositionEnded.</summary>
    private bool _composing;

    /// <summary>The left button went down on the editor and has not come up.</summary>
    private bool _pointerDown;

    /// <summary>Where and when the last left press was, to tell a double click (which never toggles a task).</summary>
    private (Point Position, long Time)? _lastPress;

    /// <summary>The pointer's last position over the editor, for the cursor when Ctrl goes down or up.</summary>
    private Point? _pointer;

    private bool _handCursor;

    public NotesMarkdownEditor()
    {
        // Formatting would be recorded too: the editor keeps its own undo (_history).
        Document.UndoLimit = 0;
        TextChanged += (_, _) => Sync(NotesUndoKind.Typing);
        SelectionChanged += (_, _) => Sync(NotesUndoKind.Typing);
        TextCompositionStarted += (_, _) => _composing = true;
        TextCompositionEnded += (_, _) =>
        {
            _composing = false;
            Sync(NotesUndoKind.Typing);
        };
        GotFocus += (_, _) => Sync(NotesUndoKind.Typing);
        LostFocus += (_, _) => Sync(NotesUndoKind.Typing);
        Paste += OnPaste;
        PreviewKeyDown += OnPreviewKeyDown;
#if HAS_UNO
        AddHandler(KeyDownEvent, new KeyEventHandler(OnEnterHandled), handledEventsToo: true);
#endif
        PreviewKeyUp += (_, e) =>
        {
            if (e.Key == VirtualKey.Control) UpdateCursor();
        };
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerDown), handledEventsToo: true);
        AddHandler(PointerReleasedEvent, new PointerEventHandler(OnPointerUp), handledEventsToo: true);
        AddHandler(PointerCanceledEvent, new PointerEventHandler(OnPointerUp), handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnPointerUp), handledEventsToo: true);
        AddHandler(PointerMovedEvent, new PointerEventHandler(OnPointerMoved), handledEventsToo: true);
        PointerExited += (_, _) => _pointer = null;
        ActualThemeChanged += (_, _) => RestyleAll();
    }

    /// <summary>
    /// <paramref name="text"/> (<c>\n</c> line breaks) in the editor, styled in full before it shows; the undo history
    /// starts from it.
    /// </summary>
    internal void Load(string text)
    {
        _styling = true;
        try
        {
            Document.SetText(TextSetOptions.None, text);
            // Whether the story's text ends with RichEdit's final paragraph mark, which is not the notes': reading back
            // the text just set tells, so the round trip stays byte for byte.
            _finalMark = AppViewModel.NormalizedNotes(StoryText()) != text;
            _defaults ??= Document.GetRange(0, 0).CharacterFormat.GetClone();
            Document.Selection.SetRange(0, 0);
            _parsed = null;
            _revealed = [];
            _indents.Clear();
            _typingFormat = null;
            _composing = false;
        }
        finally
        {
            _styling = false;
        }
        Sync(null);
        // UndoLimit is 0, so this keeps nothing anyway; the history below is the editor's undo.
        Document.ClearUndoRedoHistory();
        _history.Reset(Snapshot(CurrentText()));
    }

    /// <summary>
    /// The text with <c>\n</c> line breaks, without RichEdit's final paragraph mark (one extra <c>\r</c>, see
    /// <see cref="_finalMark"/>).
    /// </summary>
    internal string CurrentText()
    {
        var raw = StoryText();
        return AppViewModel.NormalizedNotes(_finalMark && raw.EndsWith('\r') ? raw[..^1] : raw);
    }

    /// <summary>
    /// The whole story's text, read through a range: the document's own GetText was reported to reset the font family
    /// of styled runs (microsoft-ui-xaml issue 9757), which would undo the code font after every read.
    /// </summary>
    private string StoryText()
    {
        var story = Document.GetRange(0, 0);
        story.Expand(TextRangeUnit.Story);
        story.GetText(TextGetOptions.None, out var raw);
        return raw;
    }

    // MARK: Sync

    /// <summary>
    /// Brings the styling and the reveal up to the text and selection as they are now; a text change is recorded for
    /// undo as <paramref name="kind"/> (null: not recorded, the load or an undo). Every event comes here: a change of
    /// formatting alone raises TextChanged too, with the same text, and changes nothing.
    /// </summary>
    private void Sync(NotesUndoKind? kind)
    {
        if (_styling || _composing || _defaults is null) return;
        var text = CurrentText();
        var (start, length) = SelectionIn(text);
        if (_parsed is { } old && old.Text == text)
        {
            // A click or drag in the editor shows its blocks once the button is up.
            if (FocusState == FocusState.Unfocused || !PointerHeld) Restyle(0, 0, _revealed, Revealing(old, start, length), start, length);
            return;
        }
        var parsed = new ParsedNotes(text);
        var (from, to, delta) = ChangedBlocks(_parsed, parsed);
        // The revealed blocks that kept their syntax, at their new index, and the edited ones, which count as revealed
        // (as the caret's): a caret in a marker being typed never moves.
        var before = new HashSet<int>(Enumerable.Range(from, to - from));
        if (_parsed is { } previous)
        {
            foreach (var i in _revealed)
            {
                if (i < from) before.Add(i);
                else if (i >= to - delta && i < previous.Result.Blocks.Count) before.Add(i + delta);
            }
        }
        _parsed = parsed;
        if (kind is { } k) _history.Record(new NotesSnapshot(text, start, length), k, Now);
        Restyle(from, to, before, Revealing(parsed, start, length), start, length);
    }

    /// <summary>The blocks whose markers show for a selection: those it touches while the editor has the focus.</summary>
    private HashSet<int> Revealing(ParsedNotes parsed, int start, int length) =>
        FocusState == FocusState.Unfocused ? [] : parsed.Touching(start, length);

    /// <summary>The left button is down on the editor (the window may give it the focus before its press reaches it).</summary>
    private bool PointerHeld => _pointerDown || ConversationListView.IsKeyDown(VirtualKey.LeftButton);

    private static TimeSpan Now => TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>The selection in <paramref name="text"/>'s offsets (RichEdit's run one past it: its final paragraph mark).</summary>
    private (int Start, int Length) SelectionIn(string text)
    {
        var selection = Document.Selection;
        var start = Math.Clamp(selection.StartPosition, 0, text.Length);
        var end = Math.Clamp(selection.EndPosition, start, text.Length);
        return (start, end - start);
    }

    private NotesSnapshot Snapshot(string text)
    {
        var (start, length) = SelectionIn(text);
        return new NotesSnapshot(text, start, length);
    }

    /// <summary>
    /// The blocks of <paramref name="now"/> that differ from <paramref name="old"/> (all of them without it): between
    /// the blocks the two share at the start and at the end, plus the block before them, whose line break an edit may
    /// have typed. Blocks before <c>From</c> keep their index; old block <c>j</c> at or after <c>To - Delta</c> is new
    /// block <c>j + Delta</c>.
    /// </summary>
    private static (int From, int To, int Delta) ChangedBlocks(ParsedNotes? old, ParsedNotes now)
    {
        var blocks = now.Result.Blocks;
        if (old is null) return (0, blocks.Count, 0);
        var oldBlocks = old.Result.Blocks;
        var count = Math.Min(oldBlocks.Count, blocks.Count);
        var prefix = 0;
        while (prefix < count && oldBlocks[prefix].Start == blocks[prefix].Start && now.Same(prefix, old, prefix)) prefix++;
        if (prefix == count && oldBlocks.Count == blocks.Count) return (blocks.Count, blocks.Count, 0);
        var shift = now.Text.Length - old.Text.Length;
        var suffix = 0;
        while (suffix < count - prefix)
        {
            int i = blocks.Count - 1 - suffix, j = oldBlocks.Count - 1 - suffix;
            if (oldBlocks[j].Start + shift != blocks[i].Start || !now.Same(i, old, j)) break;
            suffix++;
        }
        return (Math.Max(prefix - 1, 0), blocks.Count - suffix, blocks.Count - oldBlocks.Count);
    }

    // MARK: Styling

    /// <summary>Styles every block again: the theme changed.</summary>
    private void RestyleAll()
    {
        if (_parsed is not { } parsed) return;
        _looks.Clear();
        _indents.Clear();
        _typingFormat = null;
        var (start, length) = SelectionIn(parsed.Text);
        Restyle(0, parsed.Result.Blocks.Count, _revealed, Revealing(parsed, start, length), start, length);
    }

    /// <summary>
    /// Styles blocks <paramref name="from"/> to <paramref name="to"/> in full, and only the markers of the other blocks
    /// entering or leaving the revealed set (<paramref name="before"/> → <paramref name="after"/>), in one display
    /// update. A caret that ends up strictly inside a marker that just showed (an arrow key moved it among hidden
    /// characters) moves to the marker's end, after the syntax. Then the typing format is the caret block's own look,
    /// never a span's or a marker's.
    /// </summary>
    private void Restyle(int from, int to, HashSet<int> before, HashSet<int> after, int start, int length)
    {
        var parsed = _parsed!;
        var count = parsed.Result.Blocks.Count;
        var shown = new HashSet<int>(after);
        shown.ExceptWith(before);
        // The blocks whose reveal state changed, outside the edited ones.
        var toggled = new SortedSet<int>(shown);
        foreach (var i in before)
        {
            if (!after.Contains(i)) toggled.Add(i);
        }
        toggled.RemoveWhere(i => (i >= from && i < to) || i >= count || parsed.FirstMarker[i] == parsed.FirstMarker[i + 1]);
        _revealed = after;
        _styling = true;
        try
        {
            if (to > from || toggled.Count > 0)
            {
                Document.BatchDisplayUpdates();
                try
                {
                    for (var i = from; i < Math.Min(to, count); i++) StyleBlock(parsed, i);
                    foreach (var i in toggled) StyleMarkers(parsed, i);
                }
                finally
                {
                    Document.ApplyDisplayUpdates();
                }
                _typingFormat = null;
            }
            if (length == 0 && parsed.HiddenMarkerEnd(start, shown) is { } end)
            {
                Document.Selection.SetRange(end, end);
                start = end;
            }
            if (length == 0) SetTypingFormat(parsed, start);
        }
        finally
        {
            _styling = false;
        }
    }

    /// <summary>The format text typed at <paramref name="caret"/> gets: its block's look (body, heading, code…).</summary>
    private void SetTypingFormat(ParsedNotes parsed, int caret)
    {
        var look = parsed.BlockContaining(caret) is { } i ? LookOf(parsed.Result.Blocks[i]) : Look.Body;
        if (_typingFormat == (caret, look)) return;
        _typingFormat = (caret, look);
        Document.Selection.CharacterFormat.SetClone(Format(look));
    }

    private void StyleBlock(ParsedNotes parsed, int i)
    {
        var block = parsed.Result.Blocks[i];
        var end = block.Start + block.Length;
        // The block with its paragraph mark, which carries the paragraph's format; a code block's background stops at
        // its last character.
        var whole = Document.GetRange(block.Start, Math.Min(end + 1, parsed.Text.Length + 1));
        var look = LookOf(block);
        whole.CharacterFormat.SetClone(Format(look));
        if (look == Look.Code && end < parsed.Text.Length)
            Document.GetRange(end, end + 1).CharacterFormat.BackgroundColor = TextConstants.AutoColor;
        var (first, wrapped) = Indents(parsed, i);
        // A paragraph that stops being a bullet, or that Enter split from one, keeps its list format until here.
        var paragraph = whole.ParagraphFormat;
        paragraph.ListType = MarkerType.None;
        paragraph.SetIndents(first - wrapped, wrapped, 0);

        for (var s = parsed.FirstSpan[i]; s < parsed.FirstSpan[i + 1]; s++)
        {
            var span = parsed.Result.Spans[s];
            if (span.Length == 0) continue;
            var format = Document.GetRange(span.Start, span.Start + span.Length).CharacterFormat;
            switch (span.Kind)
            {
                case LiveSpanKind.Strong:
                    format.Bold = FormatEffect.On;
                    break;
                case LiveSpanKind.Emphasis:
                    format.Italic = FormatEffect.On;
                    break;
                case LiveSpanKind.Strikethrough:
                    format.Strikethrough = FormatEffect.On;
                    break;
                case LiveSpanKind.Code:
                    format.Name = CodeFont;
                    format.BackgroundColor = _palette.CodeBackground;
                    break;
                case LiveSpanKind.Link or LiveSpanKind.Autolink:
                    format.ForegroundColor = _palette.Accent;
                    break;
                case LiveSpanKind.Image:
                    format.ForegroundColor = _palette.Secondary;
                    format.Italic = FormatEffect.On;
                    break;
                case LiveSpanKind.FootnoteReference:
                    format.ForegroundColor = _palette.Accent;
                    format.Superscript = FormatEffect.On;
                    break;
            }
        }

        StyleMarkers(parsed, i);
    }

    /// <summary>
    /// Block <paramref name="i"/>'s markers: their color, and hidden off the revealed blocks. Alone for a block whose
    /// characters didn't change and whose reveal state did.
    /// </summary>
    private void StyleMarkers(ParsedNotes parsed, int i)
    {
        var revealed = _revealed.Contains(i);
        for (var m = parsed.FirstMarker[i]; m < parsed.FirstMarker[i + 1]; m++)
        {
            var marker = parsed.Result.Markers[m];
            var format = Document.GetRange(marker.Start, marker.Start + marker.Length).CharacterFormat;
            var task = marker.Display == MarkerDisplay.Task;
            format.ForegroundColor = task ? _palette.Accent : _palette.Secondary;
            if (task) format.Name = CodeFont;
            if (marker.Display == MarkerDisplay.Bullet) StyleBullet(parsed, i, marker, revealed);
            else if (marker.Display == MarkerDisplay.Hidden) format.Hidden = revealed ? FormatEffect.Off : FormatEffect.On;
        }
    }

    /// <summary>
    /// A bullet item's "•" (RichEdit has no glyph substitution): off the revealed blocks, its indentation and "- " are
    /// hidden and the paragraph is a bulleted list paragraph, indented by the hidden indentation's width, its wrapped
    /// lines lined up after the "•". On a revealed block, the raw "- " shows (dimmed) with no list format. List bullets
    /// are drawn by RichEdit and are not text: the text read back (without TextGetOptions.IncludeNumbering) has none.
    /// </summary>
    private void StyleBullet(ParsedNotes parsed, int i, LiveMarker marker, bool revealed)
    {
        var block = parsed.Result.Blocks[i];
        var leading = parsed.Text[block.Start..marker.Start];
        Document.GetRange(block.Start, marker.Start + marker.Length).CharacterFormat.Hidden =
            revealed ? FormatEffect.Off : FormatEffect.On;
        var paragraph = Document.GetRange(block.Start, Math.Min(block.Start + block.Length + 1, parsed.Text.Length + 1)).ParagraphFormat;
        if (revealed)
        {
            var width = PrefixWidth(leading, "- ", taskBox: false);
            paragraph.ListType = MarkerType.None;
            paragraph.SetIndents(-width, width, 0);
            return;
        }
        var tab = PrefixWidth("", "• ", taskBox: false);
        // The hidden indentation's width keeps nested bullets stepping in per level, as other list items do.
        var indent = PrefixWidth(leading, "", taskBox: false);
        if (indent <= 0 && leading.Length > 0) indent = (block.Depth ?? 0) * tab;
        paragraph.ListType = MarkerType.Bullet;
        paragraph.ListStyle = MarkerStyle.Plain;
        paragraph.ListTab = tab;
#if HAS_UNO
        paragraph.SetIndents(-tab, indent + tab + LinuxBulletInset, 0);
#else
        paragraph.SetIndents(-tab, indent + tab, 0);
#endif
    }

    /// <summary>A block's own look, before its spans and markers.</summary>
    private static Look LookOf(LiveBlock block) => block.Kind switch
    {
        LiveBlockKind.Heading => block.Level switch
        {
            1 => Look.Heading1,
            2 => Look.Heading2,
            _ => Look.Heading3,
        },
        LiveBlockKind.TableHeader => Look.TableHeader,
        LiveBlockKind.CodeBlock => Look.Code,
        LiveBlockKind.Quote => Look.Secondary,
        LiveBlockKind.TaskItem when block.Checked == true => Look.Secondary,
        _ => Look.Body,
    };

    /// <summary>
    /// <paramref name="look"/>'s whole character format: every property set (the box's defaults for the rest), so a
    /// stray formatting key can never leave small, raised or capital text behind. Headings are only slightly larger than
    /// body (body 14, H1 18 bold, H2 16 bold, H3–H6 14 semibold, in the box's own units).
    /// </summary>
    private ITextCharacterFormat Format(Look look)
    {
        if (_looks.Count == 0) _palette = Palette.For(ActualTheme);
        if (_looks.TryGetValue(look, out var cached)) return cached;
        var body = BodySize;
        var format = _defaults!.GetClone();
        format.Name = look == Look.Code ? CodeFont : _defaults.Name;
        format.Size = look switch
        {
            Look.Heading1 => body * 18 / 14,
            Look.Heading2 => body * 16 / 14,
            _ => body,
        };
        format.Weight = look switch
        {
            Look.Heading1 or Look.Heading2 or Look.TableHeader => FontWeights.Bold.Weight,
            Look.Heading3 => FontWeights.SemiBold.Weight,
            _ => FontWeights.Normal.Weight,
        };
        format.Italic = FormatEffect.Off;
        format.Underline = UnderlineType.None;
        format.Strikethrough = FormatEffect.Off;
        format.Subscript = FormatEffect.Off;
        format.Superscript = FormatEffect.Off;
        format.AllCaps = FormatEffect.Off;
        format.SmallCaps = FormatEffect.Off;
        format.Hidden = FormatEffect.Off;
        format.ForegroundColor = look == Look.Secondary ? _palette.Secondary : _palette.Primary;
        format.BackgroundColor = look == Look.Code ? _palette.CodeBackground : TextConstants.AutoColor;
        _looks[look] = format;
        return format;
    }

    /// <summary>The box's body size (14 DIPs, which RichEdit gives in points), as read before any styling.</summary>
    private float BodySize => _defaults!.Size is > 4 and < 100 and var size ? size : 10.5f;

    /// <summary>Points per DIP in the box's formats (RichEdit's sizes are points: 0.75).</summary>
    private float PointsPerDip => FontSize > 0 ? BodySize / (float)FontSize : 0.75f;

    /// <summary>
    /// Block <paramref name="i"/>'s first-line and wrapped-line indents, in points: a quote is indented per level, a list
    /// item's wrapped lines line up with its first line's text (macOS head indents).
    /// </summary>
    private (float First, float Wrapped) Indents(ParsedNotes parsed, int i)
    {
        var block = parsed.Result.Blocks[i];
        switch (block.Kind)
        {
            case LiveBlockKind.Quote:
                var quote = (float)(((block.Depth ?? 0) + 1) * QuoteIndent) * PointsPerDip;
                return (quote, quote);
            case LiveBlockKind.BulletItem or LiveBlockKind.OrderedItem or LiveBlockKind.TaskItem:
                return (0, ListIndent(parsed, block));
            default:
                return (0, 0);
        }
    }

    /// <summary>
    /// The width, in points, of a list item's text before its content: its indentation, then "- " (a bullet's as it
    /// shows on the caret's block; off it, <see cref="StyleBullet"/> indents the "•"), the task box or the number with
    /// its "." or ")" and space, measured as that many 9s (at most <see cref="IndentDigits"/>).
    /// </summary>
    private float ListIndent(ParsedNotes parsed, LiveBlock block)
    {
        var text = parsed.Text;
        int j = block.Start, end = block.Start + block.Length;
        while (j < end && text[j] is ' ' or '\t') j++;
        var leading = text[block.Start..j];
        string marker;
        if (block.Kind == LiveBlockKind.BulletItem) marker = "- ";
        else if (block.Kind == LiveBlockKind.TaskItem) marker = "[ ] ";
        else
        {
            var k = j;
            while (k < end && char.IsAsciiDigit(text[k])) k++;
            // The parser guarantees the "." or ")" and the space after the digits.
            marker = new string('9', Math.Min(k - j, IndentDigits)) + text[k] + " ";
        }
        return PrefixWidth(leading, marker, taskBox: block.Kind == LiveBlockKind.TaskItem);
    }

    /// <summary>
    /// The width, in points, of <paramref name="leading"/> then <paramref name="marker"/> in the body font (with
    /// <paramref name="taskBox"/>, a task box in the code font and a space instead of the marker), trailing spaces
    /// included: a TextBlock's measure leaves them out, so a "|" goes after them and its own width comes off.
    /// </summary>
    private float PrefixWidth(string leading, string marker, bool taskBox)
    {
        if (leading.Length == 0 && marker.Length == 0 && !taskBox) return 0;
        var key = (taskBox ? "task|" : "|") + leading + "|" + marker;
        if (_indents.TryGetValue(key, out var width)) return width;
        if (_indents.Count >= MaxIndents) _indents.Clear();
        var measure = new TextBlock { FontFamily = new FontFamily(_defaults!.Name), FontSize = FontSize };
        measure.Inlines.Add(new Run { Text = leading });
        if (taskBox)
        {
            measure.Inlines.Add(new Run { Text = "[ ]", FontFamily = new FontFamily(CodeFont) });
            measure.Inlines.Add(new Run { Text = " " });
        }
        else measure.Inlines.Add(new Run { Text = marker });
        measure.Inlines.Add(new Run { Text = "|" });
        var bar = new TextBlock { Text = "|", FontFamily = measure.FontFamily, FontSize = FontSize };
        width = (float)Math.Ceiling(Math.Max(MeasuredWidth(measure) - MeasuredWidth(bar), 0)) * PointsPerDip;
        _indents[key] = width;
        return width;
    }

    private static double MeasuredWidth(TextBlock text)
    {
        text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return text.DesiredSize.Width;
    }

    // MARK: Edits

    /// <summary>
    /// Replaces the text the way the user's typing would: <paramref name="edit"/>'s range with its text (line breaks as
    /// RichEdit's <c>\r</c>), then its selection; styled, and one undo step of <paramref name="kind"/> (null: none, an
    /// undo or redo).
    /// </summary>
    private void Apply(NotesEdit edit, NotesUndoKind? kind)
    {
        _styling = true;
        try
        {
            Document.GetRange(edit.Start, edit.Start + edit.Length).SetText(TextSetOptions.None, edit.Replacement.Replace('\n', '\r'));
            Document.Selection.SetRange(edit.SelectionStart, edit.SelectionStart + edit.SelectionLength);
        }
        finally
        {
            _styling = false;
        }
        Sync(kind);
    }

    /// <summary>Shows <paramref name="snapshot"/>: only the characters that differ are replaced, so the rest keeps its styling.</summary>
    private void Restore(NotesSnapshot snapshot)
    {
        var text = CurrentText();
        var target = snapshot.Text;
        var prefix = 0;
        var max = Math.Min(text.Length, target.Length);
        while (prefix < max && text[prefix] == target[prefix]) prefix++;
        var suffix = 0;
        while (suffix < max - prefix && text[^(suffix + 1)] == target[^(suffix + 1)]) suffix++;
        Apply(new NotesEdit(prefix, text.Length - prefix - suffix, target[prefix..^suffix],
            snapshot.SelectionStart, snapshot.SelectionLength), kind: null);
    }

    /// <summary>Paste inserts the clipboard's plain text only, never its formatting; one undo step.</summary>
    private async void OnPaste(object sender, TextControlPasteEventArgs e)
    {
        e.Handled = true;
        try
        {
            var content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.Text)) return;
            Insert(await content.GetTextAsync(), at: null);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"EchoDiar: could not paste into the notes: {exception.GetType().Name}");
        }
    }

    /// <summary>
    /// A drag takes only plain text (never RichEdit's own rich or object drops), copied where it is dropped as a paste
    /// would be; anything else is refused.
    /// </summary>
    protected override void OnDragEnter(DragEventArgs e) => AcceptText(e);

    protected override void OnDragOver(DragEventArgs e) => AcceptText(e);

    private void AcceptText(DragEventArgs e)
    {
        e.Handled = true;
        e.AcceptedOperation = _parsed is not null && !_composing && e.DataView.Contains(StandardDataFormats.Text)
            ? DataPackageOperation.Copy
            : DataPackageOperation.None;
    }

    protected override async void OnDrop(DragEventArgs e)
    {
        e.Handled = true;
        if (!e.DataView.Contains(StandardDataFormats.Text)) return;
#if HAS_UNO
        var at = Document.GetRangeFromPoint(DocumentPoint(e.GetPosition(this)), PointOptions.ClientCoordinates).StartPosition;
#else
        var at = Document.GetRangeFromPoint(e.GetPosition(this), PointOptions.ClientCoordinates).StartPosition;
#endif
        var deferral = e.GetDeferral();
        try
        {
            Insert(await e.DataView.GetTextAsync(), at);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"EchoDiar: could not drop into the notes: {exception.GetType().Name}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>
    /// Inserts plain text over the selection, or at <paramref name="at"/>, with the caret after it: one undo step.
    /// Nothing before the load or while an input method composes.
    /// </summary>
    private void Insert(string inserted, int? at)
    {
        if (_parsed is null || _composing) return;
        inserted = AppViewModel.NormalizedNotes(inserted);
        Sync(NotesUndoKind.Typing);
        var text = CurrentText();
        var (start, length) = SelectionIn(text);
        if (at is { } point) (start, length) = (Math.Clamp(point, 0, text.Length), 0);
        Apply(new NotesEdit(start, length, inserted, start + inserted.Length, 0), NotesUndoKind.Command);
    }

    // MARK: Keys

    /// <summary>
    /// The editor's keys, before RichEdit and the window's accelerators see them (a handled key reaches neither): see the
    /// class summary. Ctrl+= , Ctrl+Shift+= and Ctrl+Shift+A, which RichEdit still takes as subscript, superscript and
    /// all caps with its formatting keys off, do nothing. Other Ctrl chords go on to the window. Nothing while an input
    /// method composes.
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Control) UpdateCursor(control: true);
        if (_composing || _parsed is null) return;
        var ctrl = ConversationListView.IsKeyDown(VirtualKey.Control);
        var shift = ConversationListView.IsKeyDown(VirtualKey.Shift);
        // Alt too: Ctrl+Alt is AltGr, which types characters.
        var other = ConversationListView.IsKeyDown(VirtualKey.Menu) || ConversationListView.IsKeyDown(VirtualKey.LeftWindows)
            || ConversationListView.IsKeyDown(VirtualKey.RightWindows);
        if (other) return;
        if (!ctrl)
        {
            switch (e.Key)
            {
                // Shift+Enter too: RichEdit would type a vertical tab (\v).
                case VirtualKey.Enter:
                    e.Handled = true;
                    Command(NotesEditing.Enter, fallback: "\n");
                    break;
                case VirtualKey.Tab:
                    e.Handled = Command(shift ? NotesEditing.ShiftTab : NotesEditing.Tab, fallback: null);
                    break;
            }
            return;
        }
        switch (e.Key)
        {
            case VirtualKey.B or VirtualKey.I or VirtualKey.E when !shift:
                e.Handled = true;
                var marker = e.Key switch
                {
                    VirtualKey.B => "**",
                    VirtualKey.I => "*",
                    _ => "`",
                };
                Command((text, start, length) => NotesEditing.ToggleWrap(text, start, length, marker), fallback: null);
                break;
            case VirtualKey.Z when !shift:
                e.Handled = true;
                Sync(NotesUndoKind.Typing);
                if (_history.Undo() is { } undone) Restore(undone);
                break;
            case VirtualKey.Y when !shift:
            case VirtualKey.Z when shift:
                e.Handled = true;
                Sync(NotesUndoKind.Typing);
                if (_history.Redo() is { } redone) Restore(redone);
                break;
            case EqualsKey:
            case VirtualKey.A when shift:
                e.Handled = true;
                break;
        }
    }

#if HAS_UNO
    /// <summary>
    /// Linux: Uno types the newline after KeyDown even when <see cref="OnPreviewKeyDown"/> handled the Enter, so one key
    /// gave two; AcceptsReturn is off for the rest of that key (spike 1.6).
    /// </summary>
    private void OnEnterHandled(object sender, KeyRoutedEventArgs e)
    {
        if (!e.Handled || e.Key != VirtualKey.Enter || !AcceptsReturn) return;
        AcceptsReturn = false;
        DispatcherQueue.TryEnqueue(() => AcceptsReturn = true);
    }

#endif
    /// <summary>
    /// Applies <paramref name="command"/>'s edit as one undo step; without one, types <paramref name="fallback"/> over
    /// the selection as typing would. False when neither applies (the key keeps its default behaviour).
    /// </summary>
    private bool Command(Func<string, int, int, NotesEdit?> command, string? fallback)
    {
        Sync(NotesUndoKind.Typing);
        var text = CurrentText();
        var (start, length) = SelectionIn(text);
        if (command(text, start, length) is { } edit)
        {
            Apply(edit, NotesUndoKind.Command);
            return true;
        }
        if (fallback is null) return false;
        Apply(new NotesEdit(start, length, fallback, start + fallback.Length, 0), NotesUndoKind.Typing);
        return true;
    }

    // MARK: Pointer

    /// <summary>
    /// A single left click on a task's box checks or unchecks it (one undo step); with Ctrl, on a link with a web
    /// address, opens it. RichEdit has placed the caret by then; a reveal waits for the button to come up.
    /// </summary>
    private void OnPointerDown(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;
        _pointerDown = true;
        var now = Environment.TickCount64;
        var position = point.Position;
        var doubleClick = _lastPress is { } last && now - last.Time <= UISettings.DoubleClickTime
            && Math.Abs(position.X - last.Position.X) <= 4 && Math.Abs(position.Y - last.Position.Y) <= 4;
        _lastPress = doubleClick ? null : (position, now);
        if (doubleClick || _composing || _parsed is null) return;
        var ctrl = (e.KeyModifiers & Windows.System.VirtualKeyModifiers.Control) != 0;
        switch (Target(position, ctrl))
        {
            case Click.TaskBox task:
                Sync(NotesUndoKind.Typing);
                var text = CurrentText();
                var (start, length) = SelectionIn(text);
                if (NotesEditing.ToggleTask(text, task.At, start, length) is { } edit) Apply(edit, NotesUndoKind.Command);
                break;
            case Click.WebLink link:
                _ = OpenAsync(link.Url);
                break;
        }
    }

    private void OnPointerUp(object sender, PointerRoutedEventArgs e)
    {
        if (!_pointerDown) return;
        _pointerDown = false;
        // After RichEdit has finished with the release.
        DispatcherQueue.TryEnqueue(() => Sync(NotesUndoKind.Typing));
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        _pointer = e.GetCurrentPoint(this).Position;
        UpdateCursor((e.KeyModifiers & Windows.System.VirtualKeyModifiers.Control) != 0);
    }

    /// <summary>The pointing hand over a task's box, and over a link while Ctrl is held; the text cursor elsewhere.</summary>
    private void UpdateCursor(bool? control = null)
    {
        var hand = _pointer is { } point && _parsed is not null
            && Target(point, control ?? ConversationListView.IsKeyDown(VirtualKey.Control)) is not null;
        if (hand == _handCursor) return;
        _handCursor = hand;
        ProtectedCursor = InputSystemCursor.Create(hand ? InputSystemCursorShape.Hand : InputSystemCursorShape.IBeam);
    }

    /// <summary>What a click at <paramref name="point"/> (in the editor's coordinates) does instead of placing the caret.</summary>
    private abstract record Click
    {
        public sealed record TaskBox(int At) : Click;
        public sealed record WebLink(string Url) : Click;
    }

    /// <summary>
    /// The task box under <paramref name="point"/>, or with <paramref name="control"/> a link with a web address. RichEdit
    /// gives the caret position nearest the point, so the character under it is the one before or after that position
    /// whose box holds the point (a click beside the text is on none).
    /// </summary>
    private Click? Target(Point point, bool control)
    {
        var parsed = _parsed!;
#if HAS_UNO
        point = DocumentPoint(point);
#endif
        var position = Document.GetRangeFromPoint(point, PointOptions.ClientCoordinates).StartPosition;
        foreach (var index in (ReadOnlySpan<int>)[position, position - 1])
        {
            if (index < 0 || index >= parsed.Text.Length) continue;
#if HAS_UNO
            // Without these options Uno scrolls the range into view.
            Document.GetRange(index, index + 1).GetRect(
                PointOptions.ClientCoordinates | PointOptions.NoHorizontalScroll | PointOptions.NoVerticalScroll, out var rect, out _);
#else
            Document.GetRange(index, index + 1).GetRect(PointOptions.ClientCoordinates, out var rect, out _);
#endif
            if (!rect.Contains(point)) continue;
            if (parsed.TaskMarker(index) is { } box) return new Click.TaskBox(box);
            if (control && parsed.LinkUrl(index) is { } url) return new Click.WebLink(url);
            return null;
        }
        return null;
    }

#if HAS_UNO
    /// <summary>
    /// Linux: <paramref name="point"/> (in the editor's coordinates) with the scroll offset added: Uno's client
    /// coordinates include it, WinUI's do not (spike 1.6).
    /// </summary>
    private Point DocumentPoint(Point point) =>
        GetTemplateChild("ContentElement") is ScrollViewer scroller
            ? new Point(point.X + scroller.HorizontalOffset, point.Y + scroller.VerticalOffset)
            : point;

#endif
    /// <summary>Opens a web link of the notes (the parser gave it only for http(s) with a host and no user info).</summary>
    private static async Task OpenAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(uri);
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine($"EchoDiar: could not open a link: {e.GetType().Name}");
        }
    }

    // MARK: Types

    /// <summary>A block's own look: its character format before spans and markers.</summary>
    private enum Look { Body, Heading1, Heading2, Heading3, TableHeader, Code, Secondary }

    /// <summary>
    /// The theme's colors, opaque: RichEdit draws a color without its alpha, so the Fluent text and fill colors (which
    /// have one) are blended over the focused text box's background first.
    /// </summary>
    private readonly record struct Palette(Color Primary, Color Secondary, Color Accent, Color CodeBackground)
    {
        internal static Palette For(ElementTheme theme)
        {
            var background = MainWindow.ThemeColor("ControlFillColorInputActive", theme);
            // AccentTextFillColorPrimaryBrush's color, which has no Color resource of its own.
            var accentKey = theme == ElementTheme.Light ? "SystemAccentColorDark2" : "SystemAccentColorLight3";
            var accent = Application.Current.Resources.TryGetValue(accentKey, out var value) && value is Color color
                ? color
                : MainWindow.ThemeColor("TextFillColorPrimary", theme);
            return new Palette(
                Over(MainWindow.ThemeColor("TextFillColorPrimary", theme), background),
                Over(MainWindow.ThemeColor("TextFillColorSecondary", theme), background),
                Over(accent, background),
                Over(MainWindow.ThemeColor("SubtleFillColorSecondary", theme), background));
        }

        /// <summary><paramref name="color"/> drawn over <paramref name="background"/> (taken as opaque).</summary>
        private static Color Over(Color color, Color background)
        {
            static byte Mix(byte c, byte b, int a) => (byte)((c * a + b * (255 - a) + 127) / 255);
            return Color.FromArgb(255, Mix(color.R, background.R, color.A), Mix(color.G, background.G, color.A),
                Mix(color.B, background.B, color.A));
        }
    }

    /// <summary>A parse of the notes with each block's spans and markers, to tell which blocks changed.</summary>
    private sealed class ParsedNotes
    {
        internal readonly string Text;
        internal readonly MarkdownLivePreviewResult Result;
        /// <summary>Per block, the index of its first span and marker in <see cref="Result"/>; one more entry at the end.</summary>
        internal readonly int[] FirstSpan;
        internal readonly int[] FirstMarker;

        internal ParsedNotes(string text)
        {
            Text = text;
            Result = MarkdownLivePreview.Parse(text);
            var blocks = Result.Blocks;
            FirstSpan = new int[blocks.Count + 1];
            FirstMarker = new int[blocks.Count + 1];
            int s = 0, m = 0;
            // Both are sorted by start and never cross a line, so each block's are a run of them.
            for (var i = 0; i < blocks.Count; i++)
            {
                var end = blocks[i].Start + blocks[i].Length;
                FirstSpan[i] = s;
                FirstMarker[i] = m;
                while (s < Result.Spans.Count && Result.Spans[s].Start <= end) s++;
                while (m < Result.Markers.Count && Result.Markers[m].Start <= end) m++;
            }
            FirstSpan[blocks.Count] = s;
            FirstMarker[blocks.Count] = m;
        }

        /// <summary>Block <paramref name="i"/> and <paramref name="other"/>'s block <paramref name="j"/> have the same characters, kind and syntax.</summary>
        internal bool Same(int i, ParsedNotes other, int j)
        {
            LiveBlock a = Result.Blocks[i], b = other.Result.Blocks[j];
            if (a.Kind != b.Kind || a.Level != b.Level || a.Depth != b.Depth || a.Checked != b.Checked || a.Length != b.Length
                || FirstSpan[i + 1] - FirstSpan[i] != other.FirstSpan[j + 1] - other.FirstSpan[j]
                || FirstMarker[i + 1] - FirstMarker[i] != other.FirstMarker[j + 1] - other.FirstMarker[j]
                || string.CompareOrdinal(Text, a.Start, other.Text, b.Start, a.Length) != 0)
                return false;
            var shift = b.Start - a.Start;
            for (int s = FirstSpan[i], t = other.FirstSpan[j]; s < FirstSpan[i + 1]; s++, t++)
            {
                LiveSpan x = Result.Spans[s], y = other.Result.Spans[t];
                if (x.Kind != y.Kind || x.Length != y.Length || x.Start + shift != y.Start) return false;
            }
            for (int m = FirstMarker[i], n = other.FirstMarker[j]; m < FirstMarker[i + 1]; m++, n++)
            {
                LiveMarker x = Result.Markers[m], y = other.Result.Markers[n];
                if (x.Display != y.Display || x.Length != y.Length || x.Start + shift != y.Start) return false;
            }
            return true;
        }

        /// <summary>The index of the first marker ending after <paramref name="location"/> (the marker count when none does).</summary>
        private int FirstMarkerEndingAfter(int location)
        {
            var markers = Result.Markers;
            int lo = 0, hi = markers.Count;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (markers[mid].Start + markers[mid].Length <= location) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        /// <summary>The index of the first block ending at or after <paramref name="location"/> (the block count when none does).</summary>
        private int FirstBlockEndingAtOrAfter(int location)
        {
            var blocks = Result.Blocks;
            int lo = 0, hi = blocks.Count;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (blocks[mid].Start + blocks[mid].Length < location) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        /// <summary>The index of the block holding <paramref name="location"/> (a block's end included).</summary>
        internal int? BlockContaining(int location)
        {
            var i = FirstBlockEndingAtOrAfter(location);
            return i < Result.Blocks.Count && Result.Blocks[i].Start <= location ? i : null;
        }

        /// <summary>The blocks a selection touches (a caret at a block's end included), a table's blocks and a code block whole.</summary>
        internal HashSet<int> Touching(int start, int length)
        {
            var blocks = Result.Blocks;
            var set = new HashSet<int>();
            for (var i = FirstBlockEndingAtOrAfter(start);
                 i < blocks.Count && (length == 0 ? blocks[i].Start <= start : blocks[i].Start < start + length); i++)
                set.Add(i);
            foreach (var i in set.ToArray())
            {
                if (!IsTable(i)) continue;
                for (var j = i - 1; j >= 0 && IsTable(j) && set.Add(j); j--) { }
                for (var j = i + 1; j < blocks.Count && IsTable(j) && set.Add(j); j++) { }
            }
            return set;
        }

        private bool IsTable(int i) =>
            Result.Blocks[i].Kind is LiveBlockKind.TableHeader or LiveBlockKind.TableDelimiter or LiveBlockKind.TableRow;

        /// <summary>The end of the hidden marker of one of <paramref name="blocks"/> that <paramref name="location"/> lies strictly inside.</summary>
        internal int? HiddenMarkerEnd(int location, HashSet<int> blocks)
        {
            var m = FirstMarkerEndingAfter(location);
            if (m >= Result.Markers.Count) return null;
            var marker = Result.Markers[m];
            return marker.Display == MarkerDisplay.Hidden && blocks.Contains(marker.Block) && marker.Start < location
                ? marker.Start + marker.Length
                : null;
        }

        /// <summary>The start of the task box holding <paramref name="index"/>.</summary>
        internal int? TaskMarker(int index)
        {
            var m = FirstMarkerEndingAfter(index);
            return m < Result.Markers.Count && Result.Markers[m].Display == MarkerDisplay.Task && Result.Markers[m].Start <= index
                ? Result.Markers[m].Start
                : null;
        }

        /// <summary>The web address of the link or autolink whose text holds <paramref name="index"/> (null for any other destination).</summary>
        internal string? LinkUrl(int index)
        {
            if (BlockContaining(index) is not { } block) return null;
            for (var s = FirstSpan[block + 1] - 1; s >= FirstSpan[block]; s--)
            {
                var span = Result.Spans[s];
                if (span.Kind is LiveSpanKind.Link or LiveSpanKind.Autolink && index >= span.Start && index < span.Start + span.Length)
                    return span.Url;
            }
            return null;
        }
    }
}
