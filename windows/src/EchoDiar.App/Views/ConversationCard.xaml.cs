using System.Globalization;
using EchoDiar.AI;
using EchoDiar.App.Services;
using EchoDiar.App.ViewModels;
using EchoDiar.Core.Model;
using EchoDiar.Core.Screen;
using EchoDiar.Transcribe;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;
using Windows.ApplicationModel.DataTransfer;

namespace EchoDiar.App.Views;

/// <summary>
/// One conversation of the library (macOS ConversationCard.swift, with its DeleteMenuItems, TranscriptionStatus,
/// TranscriptionFailureReason and StatusBadge). A click opens it; Ctrl-click and Shift-click select it instead
/// (<see cref="ConversationListView"/> keeps the selection). The list sets its state with <see cref="Update"/>: cards
/// do not follow the model themselves, so a card that left the list holds no subscription.
/// </summary>
public sealed partial class ConversationCard : UserControl
{
    private readonly AppViewModel _model;
    private readonly ConversationListView _list;

    private bool _editing;

    /// <summary>Rename was picked in the context menu: the field opens once the menu has closed and given focus back.</summary>
    private bool _renameAfterMenu;

    /// <summary>The tooltips as last set: one set again while shown closes under the pointer (Update runs at each job percent).</summary>
    private string? _titleTip;
    private string? _failureTip;
    private string? _stepTip;
    private string? _retryTip;
    private string? _transcribeTip;
    private string? _badgeTip;

    /// <summary>The size's tint as last set (null: no size), so Update re-tints only when it changes.</summary>
    private SizeLevel.Level? _sizeLevel;

    /// <summary>The tags the badge row was last built for (ids, names, colors), so Update rebuilds it only when they change.</summary>
    private string _shownTags = "";

    /// <summary>A badge's widest, so three long names (up to 32 characters) still fit with "+N" in the 360 px sidebar.</summary>
    private const double TagBadgeMaxWidth = 72;

    /// <summary>The organize submenus of the menu's last opening, replaced at the next (new items each time, as other dynamic submenus).</summary>
    private IReadOnlyList<MenuFlyoutSubItem> _organizeItems = [];

    /// <summary>How many tags the badge row shows before "+N" (macOS tagLine).</summary>
    private const int ShownTagCount = 3;

    internal ConversationCard(AppViewModel model, ConversationListView list, Conversation conversation)
    {
        _model = model;
        _list = list;
        Conversation = conversation;
        InitializeComponent();
        RevealItem.Text = Loc.T("Reveal in Explorer");
        RevealItem.Click += (_, _) => AppViewModel.RevealInExplorer(Conversation);
        RenameItem.Click += (_, _) => _renameAfterMenu = true;
        ExportMarkdownItem.Click += OnExportMarkdown;
        ExportPdfItem.Click += OnExportPdf;
        ExportSrtItem.Click += OnExportSrt;
        ShareItem.Click += OnShare;
#if HAS_UNO
        // LINUX-PERMANENT: no share sheet.
        ShareItem.Visibility = Visibility.Collapsed;
#endif
        CardMenu.Opening += (_, _) =>
        {
            StopTranscriptionItem.Visibility = Shown(_model.CanStopTranscription(Conversation.Id));
            UpdateExportItems();
            UpdateDeleteItems();
            UpdateOrganizeItems();
        };
        StopTranscriptionItem.Click += (_, _) => _model.StopTranscription(Conversation.Id);
        CardMenu.Closed += (_, _) =>
        {
            if (!_renameAfterMenu) return;
            _renameAfterMenu = false;
            BeginEditing();
        };
        MenuDeleteAudioItem.Click += (_, _) => _ = _list.DeleteAsync([Conversation], DeletePart.Audio);
        MenuDeleteVideoItem.Click += (_, _) => _ = _list.DeleteAsync([Conversation], DeletePart.Video);
        MenuDeleteConversationItem.Click += (_, _) => _ = _list.DeleteAsync([Conversation], DeletePart.Conversation);
        RetryButton.Click += (_, _) => _ = _model.TranscribeAsync(Conversation.Id);
        TranscribeButton.Click += (_, _) => _ = _model.TranscribeAsync(Conversation.Id);
        NeedsModelBadge.Click += (_, _) => _model.OpenLocalAI(ProvidersSettingsPage.TranscriptionGroup);
        TranscribeNowButton.Click += (_, _) =>
        {
            if (!_model.IsClosing) _model.TranscribeNow(Conversation.Id);
        };
        EngineMenu.Opening += (_, _) => BuildEngineMenu();
        var video = Loc.T("Screen recording");
        ToolTipService.SetToolTip(VideoBadge, video);
        AutomationProperties.SetName(VideoBadge, video);
        // After the theme walk, once the swatches hold the new theme's brushes; and once in the tree, in its theme.
        ActualThemeChanged += (_, _) => DispatcherQueue.TryEnqueue(ApplySizeTint);
        Loaded += (_, _) => ApplySizeTint();

        Tapped += OnTapped;
        // Dragged onto a folder row or "No Folder" (FoldersListView.AcceptDrops); a click without movement stays a click.
        CanDrag = true;
        DragStarting += OnDragStarting;
        // However the drag ends: a row it passed over can miss its DragLeave and keep the highlight.
        DropCompleted += (_, _) => _list.DragEnded();
        TitleText.DoubleTapped += OnTitleDoubleTapped;
        TitleBox.KeyDown += OnTitleBoxKeyDown;
        // Clicking elsewhere cancels, like Esc; only Enter saves.
        TitleBox.LostFocus += (_, _) => EndEditing();
        // Leaving the page or closing the window mid-rename never ends the edit.
        Unloaded += (_, _) => EndRenamingFlag();
    }

    /// <summary>The conversation as last listed. Internal: the XAML type info would try to create a public property's type.</summary>
    internal Conversation Conversation { get; private set; }

    /// <summary>
    /// The card's context menu, also its list item's (<see cref="ConversationListView"/>): Shift+F10 and the menu key come
    /// from the focused item, above the card, and must open this menu, not the list's own.
    /// </summary>
    internal MenuFlyout Menu => CardMenu;

    /// <summary>Shows <paramref name="conversation"/>; selected adds the accent fill and edge.</summary>
    internal void Update(Conversation conversation, bool selected)
    {
        Conversation = conversation;
        SelectionFill.Visibility = Shown(selected);
        SelectionStroke.Visibility = Shown(selected);
        VideoBadgeSelection.Visibility = Shown(selected);

        RecordingCard.SetText(TitleText, conversation.Title);
        SetTip(TitleText, conversation.Title, ref _titleTip);
        UpdateDetails(conversation);
        UpdateTags(conversation);
        UpdateStatus(conversation);
        UpdateBadge(conversation);
        // An empty row would only add space.
        ActionRow.Visibility = Shown(ProgressPanel.Visibility == Visibility.Visible
            || TranscribeNowButton.Visibility == Visibility.Visible
            || NeedsModelBadge.Visibility == Visibility.Visible || RetryButton.Visibility == Visibility.Visible
            || TranscribeButton.Visibility == Visibility.Visible);
    }

    /// <summary>
    /// The source app's name when known, "date time · duration · size" (no duration while it is 0, no size while
    /// unknown; a plain string, as macOS, so no localization key) with the size tinted by its <see cref="SizeLevel"/>,
    /// the status badge, and whether the audio was removed.
    /// </summary>
    private void UpdateDetails(Conversation c)
    {
        SourceAppText.Visibility = Shown(!string.IsNullOrWhiteSpace(c.SourceAppName));
        RecordingCard.SetText(SourceAppText, c.SourceAppName ?? "");
        var date = c.CreatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        var detail = c.Duration > 0 ? $"{date} · {ConversationText.Clock(c.Duration)}" : date;
        // Set only when they change (Update runs at each job percent).
        SetText(DateRun, c.SizeBytes > 0 ? detail + " · " : detail);
        SetText(SizeRun, c.SizeBytes > 0 ? FileSize(c.SizeBytes) : "");
        SizeLevel.Level? level = c.SizeBytes > 0 ? SizeLevel.For(c.SizeBytes) : null;
        if (level != _sizeLevel)
        {
            _sizeLevel = level;
            ApplySizeTint();
        }

        // macOS StatusBadge: red, orange or blue, here the theme's critical, caution and attention colors.
        (string Text, Border Badge, TextBlock Label)? badge = c.Status switch
        {
            ConversationStatus.Recording => (Loc.T("Recording"), CriticalBadge, CriticalBadgeText),
            ConversationStatus.Recovered => (Loc.T("Recovered"), CautionBadge, CautionBadgeText),
            ConversationStatus.Compressing => (Loc.T("Compressing…"), AttentionBadge, AttentionBadgeText),
            ConversationStatus.CompressionFailed => (Loc.T("Compression failed"), CriticalBadge, CriticalBadgeText),
            ConversationStatus.Failed => (Loc.T("Failed"), CriticalBadge, CriticalBadgeText),
            _ => null,
        };
        foreach (var each in new[] { CriticalBadge, CautionBadge, AttentionBadge })
        {
            each.Visibility = Shown(badge is { } b && b.Badge == each);
        }
        if (badge is { } shown) RecordingCard.SetText(shown.Label, shown.Text);

        // A failed recording may never have had audio: its badge says so. With a video, only the audio is gone.
        var removed = !c.HasAudio && c.Status is not (ConversationStatus.Recording or ConversationStatus.Failed);
        if (removed)
        {
            var text = Loc.T(c.HasVideo ? "Audio has been removed; the screen recording stays" : "Audio has been removed");
            if (AutomationProperties.GetName(NoAudioIcon) != text)
            {
                ToolTipService.SetToolTip(NoAudioIcon, text);
                AutomationProperties.SetName(NoAudioIcon, text);
            }
        }
        NoAudioIcon.Visibility = Shown(removed);
    }

    /// <summary>
    /// macOS tagLine: up to <see cref="ShownTagCount"/> of the meeting's tags by name (<see cref="TagColors.Badge"/>),
    /// then "+N" for the rest (verbatim, as macOS); collapsed without tags. Read from the current
    /// <see cref="AppViewModel.Organize"/> snapshot, whose changes list the rows again.
    /// </summary>
    private void UpdateTags(Conversation c)
    {
        var tags = _model.Organize.Tags.Tags
            .Where(t => t.ConversationIDs.Contains(c.Id))
            .OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var key = string.Join("\n", tags.Select(t => $"{t.Id}\t{t.Name}\t{t.Color}"));
        if (key == _shownTags) return;
        _shownTags = key;
        TagBadges.Children.Clear();
        foreach (var tag in tags.Take(ShownTagCount))
        {
            var badge = TagColors.Badge(tag);
            badge.MaxWidth = TagBadgeMaxWidth;
            ToolTipService.SetToolTip(badge, tag.Name);
            TagBadges.Children.Add(badge);
        }
        var more = tags.Count - ShownTagCount;
        MoreTagsText.Text = more > 0 ? $"+{more}" : "";
        MoreTagsText.Visibility = Shown(more > 0);
        TagRow.Visibility = Shown(tags.Count > 0);
    }

    /// <summary>
    /// macOS TranscriptionStatus: progress first (a queued job's conversation is still ready), with "Transcribe now" while
    /// it waits for energy saver; "Needs model"; Retry and its engine menu after a failed transcription, with the reason
    /// above; Transcribe for a ready conversation without a transcript (a Transcribing status without a job was left by a
    /// quit or crash). A failed recording offers nothing.
    /// </summary>
    private void UpdateStatus(Conversation c)
    {
        _model.TranscriptionProgress.TryGetValue(c.Id, out var progress);
        var running = progress is not null && progress.Step != JobStep.NeedsModel;
        var failed = progress is null && c.Status == ConversationStatus.TranscriptionFailed;
        // After the failure, as macOS: Retry stays.
        var aboutToTranscribe = !failed && IsAboutToTranscribe(c);
        var transcribe = progress is null && !failed && !aboutToTranscribe && !c.HasTranscript
            && c.Status is ConversationStatus.Ready or ConversationStatus.Transcribing;
        // The transcription's state first; else the Stop sequence's "Transcribing…", else the AI job's.
        Activity? waiting = running ? null : aboutToTranscribe ? Activity.Transcribing : AIJobActivity(c.Id);

        ProgressPanel.Visibility = Shown(running || waiting is not null);
        // Off with its panel: Uno (Linux) keeps redrawing an active ring in a collapsed one.
        JobRing.IsActive = running || waiting is not null;
        TranscribeNowButton.Visibility = Shown(running && progress!.Step == JobStep.Deferred);
        NeedsModelBadge.Visibility = Shown(progress is not null && !running);
        RetryButton.Visibility = Shown(failed);
        TranscribeButton.Visibility = Shown(transcribe);
        FailureText.Visibility = Shown(failed);

        if (running)
        {
            var queued = progress!.Step is JobStep.Queued or JobStep.Deferred;
            JobRing.IsIndeterminate = queued;
            JobRing.Value = queued ? 0 : progress.Fraction;
            // "Stopping…" from the Stop click until the job ends (macOS ProgressLabel).
            var title = _model.IsStopping(c.Id) ? Loc.T("Stopping…") : StepTitle(progress.Step);
            RecordingCard.SetText(StepText, title);
            // Waiting has no percent: the step says why.
            SetTip(ProgressPanel, progress.Step == JobStep.Deferred
                ? title
                : progress.Fraction.ToString("P0", CultureInfo.CurrentCulture), ref _stepTip);
        }
        else if (waiting is { } activity)
        {
            JobRing.IsIndeterminate = true;
            JobRing.Value = 0;
            var text = ActivityText(activity);
            RecordingCard.SetText(StepText, text);
            SetTip(ProgressPanel, text, ref _stepTip);
        }
        if (failed)
        {
            var reason = _model.TranscriptionErrors.GetValueOrDefault(c.Id) ?? Loc.T("Transcription failed");
            RecordingCard.SetText(FailureText, reason);
            SetTip(FailureText, reason, ref _failureTip);
            RetryButton.IsEnabled = c.HasAudio;
            SetTip(RetryButton, Loc.T(c.HasAudio ? "Transcription failed — transcribe this conversation again" : "Audio has been removed"), ref _retryTip);
        }
        if (transcribe)
        {
            TranscribeButton.IsEnabled = c.HasAudio;
            SetTip(TranscribeButton, Loc.T(c.HasAudio ? "Transcribe this conversation" : "Audio has been removed"), ref _transcribeTip);
        }
    }

    /// <summary>
    /// macOS CardActivity, most important first: a transcription (queued, running or in the Stop sequence), then the AI
    /// job. Read from <see cref="AppViewModel.AIJobs"/> only, never the streamed text, so answers do not redraw the cards.
    /// </summary>
    private enum Activity { Transcribing, Summarizing, Answering, Organizing, Queued }

    /// <summary>The activity on the icon's corner, its text as tooltip and name; hidden without one.</summary>
    private void UpdateBadge(Conversation c)
    {
        Activity? activity = _model.TranscriptionProgress.TryGetValue(c.Id, out var progress) && progress.Step != JobStep.NeedsModel
            || IsAboutToTranscribe(c)
            ? Activity.Transcribing
            : AIJobActivity(c.Id);
        ActivityBadge.Visibility = Shown(activity is not null);
        // macOS: the video badge only while nothing runs (a general feature, not behind Features.ScreenRecording).
        VideoBadge.Visibility = Shown(activity is null && c.HasVideo);
        if (activity is not { } shown) return;
        ActivityGlyph.Glyph = shown switch
        {
            Activity.Transcribing => "\uE720",
            Activity.Summarizing => "\uE945",
            Activity.Answering => "\uE8BD",
            Activity.Organizing => "\uE8B7",
            _ => "\uE823",
        };
        var text = ActivityText(shown);
        if (text == _badgeTip) return;
        SetTip(ActivityBadge, text, ref _badgeTip);
        AutomationProperties.SetName(ActivityBadge, text);
        AutomationProperties.SetName(ActivityGlyph, text);
    }

    /// <summary>
    /// macOS isAboutToTranscribe: still in the Stop sequence with no job yet, and an automatic transcription about to
    /// run; not compressing (the badge says so), nor a failed recording (never transcribed), nor transcribed already.
    /// </summary>
    private bool IsAboutToTranscribe(Conversation c) =>
        !_model.TranscriptionProgress.ContainsKey(c.Id) && _model.IsTranscribing(c.Id) && _model.Settings.AutoTranscribe
        && c.Status is not (ConversationStatus.Compressing or ConversationStatus.Failed) && !c.HasTranscript;

    /// <summary>The conversation's summary, question or organize job: "Queued" behind another in-app job first; null without one.</summary>
    private Activity? AIJobActivity(Guid id)
    {
        if (_model.AIJobs.EntryFor(id) is not { } entry) return null;
        if (_model.AIJobs.IsQueued(id)) return Activity.Queued;
        return entry.Kind switch
        {
            AIJobTable.Kind.Summary => Activity.Summarizing,
            AIJobTable.Kind.Question => Activity.Answering,
            AIJobTable.Kind.Title => Activity.Organizing,
            _ => null,
        };
    }

    private static string ActivityText(Activity activity) => activity switch
    {
        Activity.Transcribing => Loc.T("Transcribing…"),
        Activity.Summarizing => Loc.T("Summarizing…"),
        Activity.Answering => Loc.T("Answering…"),
        Activity.Organizing => Loc.T("Organizing…"),
        _ => Loc.T("Queued"),
    };

    internal static string StepTitle(JobStep step) => step switch
    {
        JobStep.Queued => Loc.T("Queued"),
        JobStep.Deferred => Loc.T("Waiting: energy saver is on"),
        JobStep.Extracting => Loc.T("Preparing audio…"),
        JobStep.TranscribingMic or JobStep.TranscribingSystem => Loc.T("Transcribing…"),
        JobStep.Diarizing => Loc.T("Identifying speakers…"),
        JobStep.Merging or JobStep.Finished => Loc.T("Finishing…"),
        _ => "",
    };

    /// <summary>
    /// macOS EngineMenuItems: the installed local and configured cloud engines under "Retry with another engine", the
    /// default one first, marked "(default)" (<see cref="AppViewModel.InstalledBatchEngines"/>), or, when there is
    /// none, "Download a model…", which opens AI Providers › Local AI › Transcription (macOS
    /// <c>openLocalAI(.transcription)</c>).
    /// </summary>
    private void BuildEngineMenu()
    {
        EngineMenu.Items.Clear();
        var engines = _model.InstalledBatchEngines;
        if (engines.Count == 0)
        {
            var download = new MenuFlyoutItem { Text = Loc.T("Download a model…") };
            download.Click += (_, _) => _model.OpenLocalAI(ProvidersSettingsPage.TranscriptionGroup);
            EngineMenu.Items.Add(download);
            return;
        }
        EngineMenu.Items.Add(new MenuFlyoutItem { Text = Loc.T("Retry with another engine"), IsEnabled = false });
        foreach (var engine in engines)
        {
            var item = new MenuFlyoutItem { Text = engine.MenuText };
            var id = engine.Id;
            item.Click += (_, _) => _ = _model.TranscribeAsync(Conversation.Id, id);
            EngineMenu.Items.Add(item);
        }
    }

    /// <summary>
    /// macOS OrganizeMenuItems for this card's meeting, after Rename: "Organize with AI", "Tags" and "Move to Folder"
    /// (<see cref="ConversationListView.OrganizeItems"/>), made again from the current snapshot at each opening.
    /// </summary>
    private void UpdateOrganizeItems()
    {
        foreach (var old in _organizeItems) CardMenu.Items.Remove(old);
        _organizeItems = _list.OrganizeItems([Conversation], XamlRoot);
        var index = CardMenu.Items.IndexOf(RenameItem) + 1;
        foreach (var item in _organizeItems) CardMenu.Items.Insert(index++, item);
    }

    /// <summary>macOS: the PDF and the subtitles are made of the transcript, so they need one.</summary>
    private void UpdateExportItems()
    {
        ExportPdfItem.IsEnabled = Conversation.HasTranscript;
        ExportSrtItem.IsEnabled = Conversation.HasTranscript;
    }

    // Export and Share: the save dialog or share sheet opens at once, the files are read off the UI thread.

    private void OnExportMarkdown(object sender, RoutedEventArgs e) => _ = ConversationExporter.ExportMarkdownAsync(Conversation, XamlRoot);

    private void OnExportPdf(object sender, RoutedEventArgs e) => _ = ConversationExporter.ExportPdfAsync(Conversation, XamlRoot);

    private void OnExportSrt(object sender, RoutedEventArgs e) => _ = ConversationExporter.ExportSrtAsync(Conversation, XamlRoot);

    private void OnShare(object sender, RoutedEventArgs e) => _ = ConversationExporter.ShareAsync(Conversation, XamlRoot);

    /// <summary>
    /// macOS DeleteMenuItems: the audio only (or "Audio has been removed", disabled), the video (when there is one) and the
    /// whole conversation, each with "…" when it is asked first; disabled while it cannot be deleted.
    /// </summary>
    private void UpdateDeleteItems()
    {
        var asks = !_model.Settings.DeleteWithoutConfirmation;
        var hasAudio = Conversation.HasAudio;
        var deletable = _model.CanDelete(Conversation);
        MenuDeleteAudioItem.Text = hasAudio ? Loc.T(asks ? "Delete audio only…" : "Delete audio only") : Loc.T("Audio has been removed");
        MenuDeleteAudioItem.IsEnabled = hasAudio && deletable;
        MenuDeleteVideoItem.Text = Loc.T(asks ? "Delete video…" : "Delete video");
        MenuDeleteVideoItem.Visibility = Shown(Conversation.HasVideo);
        MenuDeleteVideoItem.IsEnabled = deletable;
        MenuDeleteConversationItem.Text = Loc.T(asks ? "Delete conversation…" : "Delete conversation");
        MenuDeleteConversationItem.IsEnabled = deletable;
    }

    // Clicks and rename

    /// <summary>
    /// Ctrl-click toggles the card, Shift-click adds the span from the anchor; a click opens it at once, also on the
    /// title, whose double click then renames the opened conversation (macOS c45b593). Buttons and the title field take
    /// their own clicks.
    /// </summary>
    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        for (var element = e.OriginalSource as DependencyObject; element is not null && element != this; element = VisualTreeHelper.GetParent(element))
        {
            if (element is ButtonBase or SplitButton or TextBox) return;
        }
        if (ConversationListView.IsKeyDown(VirtualKey.Control) || ConversationListView.IsKeyDown(VirtualKey.Shift))
        {
            _list.Select(this, extend: ConversationListView.IsKeyDown(VirtualKey.Shift));
            return;
        }
        Open();
    }

    /// <summary>
    /// macOS <c>.draggable(ConversationIDs)</c>: the drag carries the selection when this card is in it, else this card
    /// (<see cref="ConversationListView.DragIds"/>, read now), as <see cref="FoldersListView.ConversationIdsFormat"/>, to
    /// move. Not while the title is edited: a drag in its field selects text.
    /// </summary>
    private void OnDragStarting(UIElement sender, DragStartingEventArgs e)
    {
        if (_editing)
        {
            e.Cancel = true;
            return;
        }
        e.Data.SetData(FoldersListView.ConversationIdsFormat, FoldersListView.JoinIds(_list.DragIds(Conversation.Id)));
        e.Data.RequestedOperation = DataPackageOperation.Move;
        e.AllowedOperations = DataPackageOperation.Move;
    }

    private void OnTitleDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ConversationListView.IsKeyDown(VirtualKey.Control) || ConversationListView.IsKeyDown(VirtualKey.Shift)) return;
        e.Handled = true;
        BeginEditing();
    }

    /// <summary>Not while the title is edited: clicks in its field must not open the conversation.</summary>
    private void Open()
    {
        if (!_editing) _list.Open(this);
    }

    private void BeginEditing()
    {
        if (_editing) return;
        _editing = true;
        _model.RenamingConversation = Conversation.Id;
        TitleBox.Text = Conversation.Title;
        TitleText.Visibility = Visibility.Collapsed;
        TitleBox.Visibility = Visibility.Visible;
        // Once the field is laid out, so it can take the focus.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_editing) return;
            TitleBox.Focus(FocusState.Programmatic);
            TitleBox.SelectAll();
        });
    }

    private void EndEditing()
    {
        if (!_editing) return;
        _editing = false;
        EndRenamingFlag();
        TitleBox.Visibility = Visibility.Collapsed;
        TitleText.Visibility = Visibility.Visible;
    }

    /// <summary>Only if it is still this card's: another card's rename may have started since.</summary>
    private void EndRenamingFlag()
    {
        if (_model.RenamingConversation == Conversation.Id) _model.RenamingConversation = null;
    }

    /// <summary>Enter saves a changed title, Esc cancels; neither reaches the list (Enter would open the card).</summary>
    private void OnTitleBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter:
                e.Handled = true;
                var draft = TitleBox.Text;
                var id = Conversation.Id;
                var changed = draft != Conversation.Title;
                EndEditing();
                if (changed) _ = _model.RenameConversationAsync(id, draft);
                break;
            case VirtualKey.Escape:
                e.Handled = true;
                EndEditing();
                break;
        }
    }

    // Helpers

    private static Visibility Shown(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private static void SetText(Run run, string text)
    {
        if (run.Text != text) run.Text = text;
    }

    /// <summary>
    /// macOS sizeStyle: the details' secondary color at the normal level, else yellow, orange or red from the swatches;
    /// again after a Light, Dark or contrast change.
    /// </summary>
    private void ApplySizeTint()
    {
        TextBlock? swatch = _sizeLevel switch
        {
            SizeLevel.Level.Large => SizeLargeSwatch,
            SizeLevel.Level.Larger => SizeLargerSwatch,
            SizeLevel.Level.Huge => SizeHugeSwatch,
            _ => null,
        };
        if (swatch is null) SizeRun.ClearValue(TextElement.ForegroundProperty);
        else SizeRun.Foreground = swatch.Foreground;
    }

    private static void SetTip(DependencyObject element, string text, ref string? shown)
    {
        if (text == shown) return;
        shown = text;
        ToolTipService.SetToolTip(element, text);
    }

    /// <summary>Like ByteCountFormatter's file style: decimal units, "12 KB", "3.4 MB", "1.23 GB".</summary>
    internal static string FileSize(long bytes)
    {
        var culture = CultureInfo.CurrentCulture;
        if (bytes < 1_000) return Loc.Plural("%lld bytes", bytes);
        if (bytes < 1_000_000) return string.Format(culture, "{0:0} KB", bytes / 1e3);
        if (bytes < 1_000_000_000) return string.Format(culture, "{0:0.#} MB", bytes / 1e6);
        return string.Format(culture, "{0:0.##} GB", bytes / 1e9);
    }
}
