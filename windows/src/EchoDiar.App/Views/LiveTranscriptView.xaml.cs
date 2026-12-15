using System.ComponentModel;
using EchoDiar.App.ViewModels;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Transcribe;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using VirtualKey = Windows.System.VirtualKey;

namespace EchoDiar.App.Views;

/// <summary>
/// Live captions on the recording page (macOS LiveTranscriptView.swift): <see cref="AppViewModel.RecordingCaptions"/>'s
/// state and lines, as one selectable text (macOS LiveCaptionsTextView), so a drag selects across lines and Ctrl+C
/// copies them as plain text. Each line is a paragraph ("Me" or "Others" in the speaker's color, then ": " and its
/// text), built in code once: at most <see cref="RecordingTranscriber.MaxLines"/>. The open chunks' greyed tentative
/// text follows as more paragraphs. Updates edit the text in place (new lines added, dropped lines removed from the
/// front, the tentative paragraphs replaced) and keep the selection. The newest line is scrolled into view unless the
/// user scrolled up or <see cref="ShowMoment"/> scrolled the view; then the lines in view stay still, also when the
/// oldest ones are dropped. <see cref="Accessory"/> sits under the state. Cloud realtime says when it connects,
/// reconnects or a connection stopped (a short message per failure kind); a display-only transcript says the saved one
/// is made after Stop.
/// </summary>
public sealed partial class LiveTranscriptView : UserControl
{
    /// <summary>How close to the end still counts as "at the newest line".</summary>
    private const double BottomSlack = 24;

    /// <summary>Between lines: less than the saved transcript's, as no row fill sits around them.</summary>
    private static readonly Thickness LineMargin = new(0, 0, 0, 10);

    /// <summary>The header's size, as the saved transcript's.</summary>
    private const double CaptionFontSize = 12;

    private readonly AppViewModel _model;

    /// <summary>The lines shown, oldest first, with their paragraphs: the text's first blocks.</summary>
    private readonly List<(RecordingTranscriber.Line Line, CaptionBlock Block)> _shown = [];

    /// <summary>The paragraphs of <see cref="_tentative"/>, after the lines' ones.</summary>
    private readonly List<CaptionBlock> _tentativeBlocks = [];

    /// <summary>The tentative text shown; a snapshot has a new list only on change.</summary>
    private IReadOnlyList<RecordingTranscriber.Tentative> _tentative = [];

    /// <summary>The text's context menu: Copy, Select All.</summary>
    private readonly MenuFlyout _textMenu = new();

    /// <summary>The view is at the newest line: new lines scroll it along.</summary>
    private bool _followsNewest = true;

    /// <summary>
    /// Where a scroll made here (<see cref="ScrollTo"/>) lands: the settled <see cref="ScrollViewer.ViewChanged"/> that
    /// lands there leaves <see cref="_followsNewest"/> as set, once; any other recomputes it.
    /// </summary>
    private double? _jumpTarget;

    /// <summary>
    /// One line's paragraph and its runs, in order: the start, the spacer, the dot and name, the text (a line break
    /// between the name and the text). The start's, name's and text's colors follow the theme.
    /// </summary>
    private sealed record CaptionBlock(Paragraph Paragraph, Run[] Runs, RecordingTranscriber.Speaker Speaker)
    {
        public Run Time => Runs[0];
        public Run Name => Runs[2];
        public Run Text => Runs[3];
    }

    /// <summary>
    /// A place in the text: a paragraph's index in its blocks, its run's index in <see cref="CaptionBlock.Runs"/> and a
    /// character index in that run. Run-relative: inside one run a
    /// <see cref="TextPointer.Offset"/> step is one character, while a paragraph-relative offset also counts the runs'
    /// element edges, which a pointer round trip does not keep reliably.
    /// </summary>
    private readonly record struct TextSpot(int Paragraph, int Run, int Offset);

    /// <summary>
    /// The selection this view last set and the selection's offsets the text reported right after. While the text still
    /// reports those, the user has not changed the selection: the next update keeps these spots instead of reading the
    /// selection back from pointers, so a small error of one read-back cannot add up over the updates.
    /// </summary>
    private (TextSpot Start, TextSpot End)? _keptSelection;
    private (int Start, int End) _keptOffsets;

    public LiveTranscriptView(AppViewModel model)
    {
        _model = model;
        InitializeComponent();
        AutomationProperties.SetName(Scroller, Loc.T("Live transcript"));
        DisplayOnlyText.Text = Loc.T("The saved transcript is made after Stop and can differ.");
        Scroller.ViewChanged += (_, e) =>
        {
            if (e.IsIntermediate) return;
            if (_jumpTarget is { } target)
            {
                _jumpTarget = null;
                if (Math.Abs(Scroller.VerticalOffset - target) < 1) return;
            }
            _followsNewest = Scroller.VerticalOffset >= Scroller.ScrollableHeight - BottomSlack;
        };
        // After a layout pass: the scroll range includes the new lines, or the new viewport.
        CaptionText.SizeChanged += (_, _) => FollowNewest();
        Scroller.SizeChanged += (_, _) => FollowNewest();
        CaptionText.PreviewKeyDown += OnTextPreviewKeyDown;
        CaptionText.ContextRequested += OnTextContextRequested;
        // After the theme walk, once the swatches hold the new theme's brushes.
        ActualThemeChanged += (_, _) => DispatcherQueue.TryEnqueue(ApplyColors);
        Loaded += (_, _) =>
        {
            _model.PropertyChanged += OnModelChanged;
            Show(_model.RecordingCaptions);
        };
        Unloaded += (_, _) => _model.PropertyChanged -= OnModelChanged;
    }

    /// <summary>What shows under the state, edge to edge (the recording page's moments); it spaces itself.</summary>
    public UIElement? Accessory
    {
        get => MomentsHost.Child;
        set => MomentsHost.Child = value;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppViewModel.RecordingCaptions)) Show(_model.RecordingCaptions);
    }

    private void Show(RecordingTranscriber.Snapshot? snapshot)
    {
        if (snapshot is null)
        {
            ClearText();
            Scroller.Visibility = Visibility.Collapsed;
            DisplayOnlyText.Visibility = Visibility.Collapsed;
            return;
        }
        ShowState(snapshot);
        ShowText(snapshot.Lines, snapshot.Tentative);
        Scroller.Visibility = snapshot.Lines.Count > 0 || snapshot.Tentative.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        DisplayOnlyText.Visibility = snapshot.DisplayOnly ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// The state line (how far behind decoding is when it falls behind); why the transcriber stopped as its tooltip.
    /// Cloud realtime has its own line (<see cref="RealtimeStatusText"/>), in the error color while a channel is
    /// stopped, and no tooltip.
    /// </summary>
    private void ShowState(RecordingTranscriber.Snapshot snapshot)
    {
        var realtime = snapshot.Source == RecordingTranscriber.TranscriberSource.CloudRealtime;
        var failed = snapshot.State == RecordingTranscriber.TranscriberState.Failed;
        var isError = failed || (realtime && snapshot.RealtimeFailure is not null
            && snapshot.State != RecordingTranscriber.TranscriberState.Paused);
        RecordingCard.SetText(StatusText, realtime ? RealtimeStatusText(snapshot) : snapshot.State switch
        {
            RecordingTranscriber.TranscriberState.Loading => Loc.T("Live transcript: loading the model…"),
            RecordingTranscriber.TranscriberState.Paused => Loc.T("Live transcript: paused"),
            RecordingTranscriber.TranscriberState.Listening =>
                RecordingTranscriber.BehindSeconds(snapshot) is { } behind
                    ? Loc.Format("Live transcript: %lld s behind", behind)
                    : snapshot.Lines.Count == 0 && snapshot.Tentative.Count == 0
                        ? Loc.T("Live transcript: listening…")
                        : Loc.T("Live transcript"),
            _ => Loc.T("Live transcript stopped. The transcript is made after Stop."),
        });
        var textStyle = (Style)Resources[isError ? "LiveStatusErrorText" : "LiveStatusText"];
        if (StatusText.Style != textStyle) StatusText.Style = textStyle;
        var iconStyle = (Style)Resources[isError ? "LiveStatusErrorIcon" : "LiveStatusIcon"];
        if (StatusIcon.Style != iconStyle) StatusIcon.Style = iconStyle;
        var tip = failed && !realtime ? snapshot.Error : null;
        if (!Equals(ToolTipService.GetToolTip(StatusPanel), tip)) ToolTipService.SetToolTip(StatusPanel, tip);
    }

    /// <summary>
    /// Cloud realtime (macOS <c>realtimeStatusText</c>): connecting until a channel is live, then reconnecting or why a
    /// channel stopped; never the failure's raw kind.
    /// </summary>
    private string RealtimeStatusText(RecordingTranscriber.Snapshot snapshot)
    {
        var name = _model.DefaultCloudConfig?.DisplayName ?? Loc.T("the provider");
        return snapshot.State switch
        {
            RecordingTranscriber.TranscriberState.Failed =>
                RealtimeFailureText(snapshot.RealtimeFailure, name) + " " + Loc.T("The transcript is made after Stop."),
            RecordingTranscriber.TranscriberState.Paused => Loc.T("Live transcript: paused"),
            // One channel stopped, the other is live or still connecting.
            _ when snapshot.RealtimeFailure is not null => RealtimeFailureText(snapshot.RealtimeFailure, name),
            RecordingTranscriber.TranscriberState.Loading => Loc.Format("Connecting to %@…", name),
            _ when snapshot.Reconnecting => Loc.T("Reconnecting…"),
            _ => snapshot.Lines.Count == 0 && snapshot.Tentative.Count == 0
                ? Loc.T("Live transcript: listening…")
                : Loc.T("Live transcript"),
        };
    }

    /// <summary>
    /// A short message for <see cref="RecordingTranscriber.Snapshot.RealtimeFailure"/>'s kind; other kinds (network,
    /// HTTP codes) are a lost connection.
    /// </summary>
    private static string RealtimeFailureText(string? kind, string name) => kind switch
    {
        "auth" => Loc.Format("%@ rejected the API key. Check it in Settings › AI Providers › Cloud.", name),
        "payment" => Loc.Format("%@ needs billing or credits on your account.", name),
        "plan_limit" => Loc.Format("Your %@ plan's limit on live sessions was reached.", name),
        "config" => Loc.Format("%@ doesn't support these settings or this language live.", name),
        RealtimeLiveStream.OfflineKind =>
            Loc.T("Offline mode is on: live cloud transcription stopped. The recording continues."),
        _ => Loc.Format("The connection to %@ was lost.", name),
    };

    /// <summary>
    /// Applies the snapshot to the text in place: drops the paragraphs of the lines it no longer has (the oldest), adds
    /// its new lines before the tentative paragraphs and rebuilds those when it has another tentative list (a new one
    /// only on change). The selection stays on the same text, see <see cref="RestoreSelection"/>. Another recording's
    /// transcriber numbers its lines from 0 again: its line with the last shown id is another object, so the whole text
    /// is rebuilt, without a selection. While not following, the view moves up by the height of the dropped lines, so the
    /// lines in it stay where they are (macOS <c>LiveCaptionsCoordinator.update</c>).
    /// </summary>
    private void ShowText(IReadOnlyList<RecordingTranscriber.Line> lines, IReadOnlyList<RecordingTranscriber.Tentative> tentative)
    {
        if (_shown.Count > 0 && IsAnotherTranscriber(lines)) ClearText();
        var dropped = 0;
        while (dropped < _shown.Count && lines.Count > 0 && _shown[dropped].Line.Id < lines[0].Id) dropped++;
        var lastShown = _shown.Count > 0 ? _shown[^1].Line.Id : -1;
        var added = lines.Where(line => line.Id > lastShown).ToList();
        var tentativeChanged = !ReferenceEquals(tentative, _tentative);
        if (dropped == 0 && added.Count == 0 && !tentativeChanged) return;

        // Before any edit: a pointer into a removed paragraph means nothing afterwards.
        var selection = SavedSelection();
        // Not following: the first line that stays, where it starts and the view's top, before the lines above it go.
        (Paragraph Paragraph, double Top, double Offset)? anchor = null;
        if (!_followsNewest && dropped > 0 && dropped < _shown.Count && LineTop(_shown[dropped].Block.Paragraph) is { } top)
        {
            anchor = (_shown[dropped].Block.Paragraph, top, Scroller.VerticalOffset);
        }
        _keptSelection = null;
        var shownBefore = _shown.Count;
        var blocks = CaptionText.Blocks;
        for (var i = 0; i < dropped; i++) blocks.RemoveAt(0);
        _shown.RemoveRange(0, dropped);
        foreach (var line in added)
        {
            var block = NewBlock(line.Speaker, line.Text, line.Start, tentative: false);
            blocks.Insert(_shown.Count, block.Paragraph);
            _shown.Add((line, block));
        }
        if (tentativeChanged)
        {
            _tentative = tentative;
            for (var i = 0; i < _tentativeBlocks.Count; i++) blocks.RemoveAt(blocks.Count - 1);
            _tentativeBlocks.Clear();
            foreach (var item in tentative)
            {
                var block = NewBlock(item.Speaker, item.Text, (double)item.StartSample / RecordingTranscriber.SampleRate,
                    tentative: true);
                blocks.Add(block.Paragraph);
                _tentativeBlocks.Add(block);
            }
        }
        if (selection is { } saved)
        {
            // A line's paragraph moves up by the dropped ones; an unchanged tentative one also down by the added lines.
            // Replaced tentative text keeps its place, like macOS's plain offsets: it most likely became the new lines.
            int Moved(int index) => index < shownBefore || tentativeChanged ? index - dropped : index - dropped + added.Count;
            // Laid out first: the text has taken in its new blocks before its selection is set.
            CaptionText.UpdateLayout();
            RestoreSelection(saved.Start with { Paragraph = Moved(saved.Start.Paragraph) },
                saved.End with { Paragraph = Moved(saved.End.Paragraph) });
        }
        if (anchor is { } kept && LineTop(kept.Paragraph) is { } now)
        {
            ScrollTo(Math.Clamp(kept.Offset - (kept.Top - now), 0, Scroller.ScrollableHeight));
        }
    }

    private bool IsAnotherTranscriber(IReadOnlyList<RecordingTranscriber.Line> lines)
    {
        if (lines.Count == 0) return true;
        var last = _shown[^1].Line;
        if (last.Id > lines[^1].Id) return true;
        foreach (var line in lines)
        {
            if (line.Id == last.Id) return !ReferenceEquals(line, last);
        }
        // Every shown line was dropped as the oldest: the trim in ShowText removes them.
        return false;
    }

    private void ClearText()
    {
        _keptSelection = null;
        _shown.Clear();
        _tentative = [];
        _tentativeBlocks.Clear();
        CaptionText.Blocks.Clear();
        _followsNewest = true;
        _jumpTarget = null;
    }

    /// <summary>
    /// As the saved transcript (<c>TranscriptView.NewBlock</c>): the start <paramref name="seconds"/> (caption size,
    /// secondary, tabular digits), the dot and the speaker (the macOS labels "Me" and "Others", caption size, semibold,
    /// in the transcript's color), then the text on the next line, in the body color, or the secondary one when
    /// <paramref name="tentative"/>.
    /// </summary>
    private CaptionBlock NewBlock(RecordingTranscriber.Speaker who, string lineText, double seconds, bool tentative)
    {
        var time = new Run
        {
            Text = TranscriptViewModel.Timestamp(seconds),
            FontSize = CaptionFontSize,
            Foreground = TentativeSwatch.Foreground,
        };
        Typography.SetNumeralAlignment(time, FontNumeralAlignment.Tabular);
        var spacer = new Run { Text = "  ", FontSize = CaptionFontSize };
        var name = new Run
        {
            Text = "● " + Loc.T(who == RecordingTranscriber.Speaker.Me ? "Me" : "Others"),
            FontSize = CaptionFontSize,
            FontWeight = FontWeights.SemiBold,
            Foreground = SpeakerBrush(who),
        };
        var text = new Run { Text = lineText.Trim() };
        if (tentative) text.Foreground = TentativeSwatch.Foreground;
        var paragraph = new Paragraph { Margin = LineMargin };
        paragraph.Inlines.Add(time);
        paragraph.Inlines.Add(spacer);
        paragraph.Inlines.Add(name);
        paragraph.Inlines.Add(new LineBreak());
        paragraph.Inlines.Add(text);
        return new CaptionBlock(paragraph, [time, spacer, name, text], who);
    }

    // Selection

    /// <summary>
    /// The selection's ends, first one first (the kept spots while the user has not changed it); null without a
    /// selection.
    /// </summary>
    private (TextSpot Start, TextSpot End)? SavedSelection()
    {
        if (CaptionText.SelectedText.Length == 0 || CaptionText.Blocks.Count == 0) return null;
        if (CaptionText.SelectionStart is not { } from || CaptionText.SelectionEnd is not { } to) return null;
        if (_keptSelection is { } kept && SelectionOffsets() == _keptOffsets) return kept;
        TextSpot start = Spot(from), end = Spot(to);
        return Before(end, start) ? (end, start) : (start, end);
    }

    private static bool Before(TextSpot a, TextSpot b) =>
        (a.Paragraph, a.Run, a.Offset).CompareTo((b.Paragraph, b.Run, b.Offset)) < 0;

    /// <summary>The selection's <see cref="TextPointer.Offset"/>s, smaller one first; null without its ends.</summary>
    private (int Start, int End)? SelectionOffsets()
    {
        if (CaptionText.SelectionStart is not { } from || CaptionText.SelectionEnd is not { } to) return null;
        return (Math.Min(from.Offset, to.Offset), Math.Max(from.Offset, to.Offset));
    }

    /// <summary>The paragraph <paramref name="index"/> of the text: the lines' ones, then the tentative ones.</summary>
    private CaptionBlock BlockAt(int index) => index < _shown.Count ? _shown[index].Block : _tentativeBlocks[index - _shown.Count];

    /// <summary>
    /// <paramref name="pointer"/> as the last paragraph starting at or before it, the last run starting at or before it
    /// (an edge between two runs counts as the earlier one's end, but for the line break before the text) and the
    /// characters before it in that run.
    /// </summary>
    private TextSpot Spot(TextPointer pointer)
    {
        var blocks = CaptionText.Blocks;
        var offset = pointer.Offset;
        var index = 0;
        while (index + 1 < blocks.Count && blocks[index + 1].ContentStart.Offset <= offset) index++;
        var block = BlockAt(index);
        var run = 0;
        while (run + 1 < block.Runs.Length && block.Runs[run + 1].ContentStart.Offset <= offset) run++;
        var start = block.Runs[run].ContentStart.Offset;
        return new TextSpot(index, run, Math.Clamp(offset - start, 0, block.Runs[run].Text.Length));
    }

    /// <summary>
    /// Selects from <paramref name="start"/> to <paramref name="end"/> (paragraph indices in the edited text) unless the
    /// text kept that selection itself, and keeps the spots it selected for the next update. A start before the first
    /// paragraph (dropped with its line) clamps to the text's start; a selection all in dropped lines is cleared; past
    /// the last paragraph clamps to the text's end, and an offset to its run's text (a replaced tentative line may be
    /// shorter). Kept unclamped, a later update could move them onto text the user never selected.
    /// </summary>
    private void RestoreSelection(TextSpot start, TextSpot end)
    {
        if (CaptionText.Blocks.Count == 0 || end.Paragraph < 0)
        {
            if (CaptionText.SelectedText.Length > 0) CaptionText.Select(CaptionText.ContentStart, CaptionText.ContentStart);
            return;
        }
        if (start.Paragraph < 0) start = new TextSpot(0, 0, 0);
        start = Clamped(start);
        end = Clamped(end);
        TextPointer from = Pointer(start), to = Pointer(end);
        if (SelectionOffsets() != (from.Offset, to.Offset)) CaptionText.Select(from, to);
        _keptSelection = (start, end);
        _keptOffsets = SelectionOffsets() ?? (from.Offset, to.Offset);
    }

    /// <summary>
    /// <paramref name="spot"/> in the text: past the last paragraph the text's end, its offset at most its run's text.
    /// </summary>
    private TextSpot Clamped(TextSpot spot)
    {
        var count = CaptionText.Blocks.Count;
        if (spot.Paragraph >= count)
        {
            var last = BlockAt(count - 1);
            return new TextSpot(count - 1, last.Runs.Length - 1, last.Text.Text.Length);
        }
        var run = BlockAt(spot.Paragraph).Runs[spot.Run];
        return spot with { Offset = Math.Clamp(spot.Offset, 0, run.Text.Length) };
    }

    /// <summary>
    /// The text position at <paramref name="spot"/>, a <see cref="Clamped"/> one: in its run. Only moves inside one
    /// run, where every unit is a character.
    /// </summary>
    private TextPointer Pointer(TextSpot spot)
    {
        var run = BlockAt(spot.Paragraph).Runs[spot.Run];
        if (spot.Offset <= 0) return run.ContentStart;
        if (spot.Offset >= run.Text.Length) return run.ContentEnd;
        return run.ContentStart.GetPositionAtOffset(spot.Offset, LogicalDirection.Forward) ?? run.ContentEnd;
    }

    /// <summary>
    /// Ctrl+C (and Ctrl+Insert) with a selection copies it as plain text, before the text's own copy. Not with Shift
    /// or Alt: Ctrl+Shift+C is the window's Copy as prompt.
    /// </summary>
    private void OnTextPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.C or VirtualKey.Insert) || !ConversationListView.IsKeyDown(VirtualKey.Control)
            || ConversationListView.IsKeyDown(VirtualKey.Shift) || ConversationListView.IsKeyDown(VirtualKey.Menu)) return;
        var text = CaptionText.SelectedText;
        if (text.Length == 0) return;
        e.Handled = true;
        // After the key's own handling, so a copy the text still makes cannot replace this one.
        DispatcherQueue.TryEnqueue(() => SetClipboard(text));
    }

    /// <summary>The text's menu (macOS: the standard one): Copy and Select All.</summary>
    private void OnTextContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        args.Handled = true;
        var hasPoint = args.TryGetPosition(CaptionText, out var point);
        _textMenu.Items.Clear();
        var copy = new MenuFlyoutItem { Text = Loc.T("Copy"), IsEnabled = CaptionText.SelectedText.Length > 0 };
        copy.Click += (_, _) =>
        {
            if (CaptionText.SelectedText is { Length: > 0 } text) SetClipboard(text);
        };
        _textMenu.Items.Add(copy);
        var selectAll = new MenuFlyoutItem { Text = Loc.T("Select All") };
        selectAll.Click += (_, _) => CaptionText.SelectAll();
        _textMenu.Items.Add(selectAll);
        _textMenu.ShowAt(CaptionText, hasPoint ? new FlyoutShowOptions { Position = point } : new FlyoutShowOptions());
    }

    private static void SetClipboard(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        try
        {
            Clipboard.SetContent(package);
        }
        catch (Exception e)
        {
            AppLog.Warning("transcribe", $"could not copy the live transcript: {AppLog.Describe(e)}");
        }
    }

    // Colors

    /// <summary>The speaker's color from the LiveSpeakerMe and LiveSpeakerOthers swatches, in the current theme.</summary>
    private Brush SpeakerBrush(RecordingTranscriber.Speaker who) =>
        (who == RecordingTranscriber.Speaker.Me ? MeSwatch : OthersSwatch).Foreground;

    /// <summary>Light, Dark or contrast changed: the runs' brushes from the swatches again (the body text follows by itself).</summary>
    private void ApplyColors()
    {
        if (_model.IsClosing) return;
        foreach (var (_, block) in _shown)
        {
            block.Time.Foreground = TentativeSwatch.Foreground;
            block.Name.Foreground = SpeakerBrush(block.Speaker);
        }
        foreach (var block in _tentativeBlocks)
        {
            block.Time.Foreground = TentativeSwatch.Foreground;
            block.Name.Foreground = SpeakerBrush(block.Speaker);
            block.Text.Foreground = TentativeSwatch.Foreground;
        }
    }

    private void FollowNewest()
    {
        if (!_followsNewest || (_shown.Count == 0 && _tentativeBlocks.Count == 0) || _model.IsClosing) return;
        Scroller.ChangeView(null, Scroller.ScrollableHeight, null, disableAnimation: true);
    }

    /// <summary>
    /// A moment's chip (macOS <c>LiveCaptionsCoordinator.jump</c>): scrolls the line at <paramref name="time"/>
    /// (<see cref="RecordingTranscriber.LineIndexAt"/>) to the top of the view, as far as the text goes, at once. Unless
    /// that is the bottom, following stops, so new lines no longer move the view, until the user scrolls back to the
    /// bottom. Nothing without lines.
    /// </summary>
    public void ShowMoment(double time)
    {
        if (_model.IsClosing || RecordingTranscriber.LineIndexAt(_shown.ConvertAll(shown => shown.Line), time) is not { } index
            || LineTop(_shown[index].Block.Paragraph) is not { } top) return;
        var y = Math.Clamp(top, 0, Scroller.ScrollableHeight);
        _followsNewest = y >= Scroller.ScrollableHeight;
        ScrollTo(y);
    }

    /// <summary>
    /// Where <paramref name="paragraph"/> starts in the text, laid out first: the text is the scroll viewer's whole
    /// content, so this is also the view's top that shows it first. Null before its first layout.
    /// </summary>
    private double? LineTop(Paragraph paragraph)
    {
        Scroller.UpdateLayout();
        var rect = paragraph.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        return rect.IsEmpty ? null : rect.Top;
    }

    /// <summary>
    /// The view's top to <paramref name="offset"/> at once, leaving <see cref="_followsNewest"/> as it is: the scroll's
    /// settled ViewChanged is skipped. Nothing when the view is there already, which raises none.
    /// </summary>
    private void ScrollTo(double offset)
    {
        if (Math.Abs(Scroller.VerticalOffset - offset) < 0.5) return;
        _jumpTarget = Scroller.ChangeView(null, offset, null, disableAnimation: true) ? offset : null;
    }
}
