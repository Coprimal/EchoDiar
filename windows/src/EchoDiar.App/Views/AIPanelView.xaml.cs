using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using EchoDiar.AI;
using EchoDiar.App.ViewModels;
using EchoDiar.Core;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Model;
using EchoDiar.Core.Settings;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using VirtualKey = Windows.System.VirtualKey;

namespace EchoDiar.App.Views;

/// <summary>
/// The open conversation's AI panel beside its transcript, with its Summary | Catch-up | Chat | Notes tabs in the header inside its card,
/// above a line (macOS AIPanelView.swift, with its AIModelMenu, AILanguageMenu, AISetupHints and WebLinkConfirmation);
/// the tab is <see cref="AppViewModel.DetailTab"/>. The state is <see cref="AIPanelViewModel"/>; the jobs run in
/// <see cref="AppViewModel"/>, one per conversation, so one goes on when the page changes and the conversation's other
/// tab shows it as busy, with Stop. Answers are Markdown rendered by <see cref="MarkdownView"/> (at most every 120 ms
/// while streaming, as the model batches the text, and once more when saved); <c>[mm:ss]</c> citations call the seek
/// action <see cref="ConversationView"/> passes, web links open once their destination is confirmed. The Catch-up
/// tab, there only with catch-ups, shows those written while recording (<see cref="CatchUpCard"/>, read-only). The Notes
/// tab, the last, is the user's own notes (<see cref="NotesView"/>), with no footer, menus or search. With Notes position
/// Panel (<see cref="AppSettings.NotesPosition"/>), Notes is no tab: a Notes button after the tabs shows the notes in a
/// card of their own below the panel, right of it when stacked (<see cref="NotesSplit"/>), one <see cref="NotesView"/>
/// for both places.
/// Chat's footer has the saved prompts (<see cref="AppSettings.SavedPrompts"/>, after the built-ins) as chips above the question.
/// The header's Search finds the query in the shown tab's texts (macOS <c>FindBar</c>). Attach when the page shows,
/// Detach when it goes.
/// </summary>
public sealed partial class AIPanelView : UserControl
{
    /// <summary>How long the loading state shows without its ring: a ring shown for a frame or two reads as a flicker.</summary>
    private static readonly TimeSpan SpinnerDelay = TimeSpan.FromMilliseconds(150);

    private static readonly UISettings UISettings = new();

    /// <summary>
    /// The tabs' icons in a narrow header (macOS <c>tabIcon</c>): left-aligned lines, a bulleted list (as the
    /// recording's Catch-up tab), a chat bubble and a note (QuickNote, macOS <c>note.text</c>).
    /// </summary>
    private const string SummaryTabGlyph = "\uE8E4";
    private const string CatchUpTabGlyph = "\uE8FD";
    private const string ChatTabGlyph = "\uE8BD";
    private const string NotesTabGlyph = "\uE70B";

    /// <summary>The collapse button's chevron (macOS <c>PanelCollapseButton</c>): right beside the transcript, down under it.</summary>
    private const string CollapseGlyph = "\uE76C";
    private const string CollapseStackedGlyph = "\uE70D";

    private readonly DispatcherQueueTimer _toastTimer;
    private readonly DispatcherQueueTimer _focusTimer;

    /// <summary>Fades the loading ring in after <see cref="SpinnerDelay"/>.</summary>
    private readonly DispatcherQueueTimer _spinnerTimer;

    private AppViewModel? _model;
    private AIPanelViewModel? _panel;
    private Action<double>? _seek;
    private DetailTab _tab = DetailTab.Summary;

    /// <summary>
    /// What was rendered last, so an update that changes nothing renders nothing: the summary's text with the version
    /// and checks its glyphs toggle (none for a summary being written, or with unreadable checks).
    /// </summary>
    private (string Text, int? Version, IReadOnlySet<int>? Checks)? _summaryRendered;
    private (IReadOnlyList<ChatLog.Message> Chat, bool HasJob, string? Question)? _chatRendered;
    private string? _streamRendered;
    private string? _historyKey;
    /// <summary>The template button's tooltip last set, so an unchanged one is not set again (an open tooltip stays).</summary>
    private string? _templateTip;
    /// <summary>Each earlier chat's messages by id, read while the History search shows; null until read.</summary>
    private Dictionary<Guid, string>? _archiveTexts;
    /// <summary>The earlier chats <see cref="_archiveTexts"/> is (being) read for: other chats are read again.</summary>
    private IReadOnlyList<ChatArchive.Entry>? _archiveTextsFor;

    /// <summary>The streamed answer at the end of the messages: its status row, or its text once the first arrives.</summary>
    private StackPanel? _streamSlot;

    /// <summary>The saved prompts the chips show (the built-ins then the user's own), rebuilt only when these change.</summary>
    private List<SavedPrompt> _promptChips = [];

    /// <summary><see cref="HasLoaded"/> as last shown: the tab's pane and footer instead of the loading ring.</summary>
    private bool _loadedSeen;

    /// <summary>
    /// An explicit switch to Chat (a tab click, Ctrl+I) before the files were read: the question takes the cursor once
    /// they are. Never set merely because the panel opens on Chat: ↑/↓ through the cards and Space must keep working.
    /// </summary>
    private bool _focusPending;

    /// <summary>The catch-up cards by id, kept while shown, so a card's Markdown is not rendered again.</summary>
    private readonly Dictionary<Guid, CatchUpCard> _catchUpCards = [];

    /// <summary>The open state the user gave cards with a click; the others: the newest open, the older ones collapsed.</summary>
    private readonly Dictionary<Guid, bool> _catchUpOpenStates = [];

    /// <summary>Whether the rail's tabs as last set include Catch-up; null before they are set.</summary>
    private bool? _railCatchUp;

    /// <summary>The Notes card's layout as last arranged (<see cref="NotesSplit"/>): shown, stacked; null before.</summary>
    private (bool Shown, bool Stacked)? _notesLayout;

    /// <summary>The saved chat's messages as shown, by index in the chat: where the search marks its matches.</summary>
    private readonly List<RichTextBlock> _messageBlocks = [];

    /// <summary>
    /// Where the query is found in <see cref="_searchedTab"/>'s texts (<see cref="SearchSources"/>, which were
    /// <see cref="_searchedTexts"/>), in order, and the current match.
    /// </summary>
    private List<(int Text, int Start, int Length)> _searchMatches = [];
    private int _searchIndex;
    private string _searchedQuery = "";
    private DetailTab? _searchedTab;
    private List<string> _searchedTexts = [];

    public AIPanelView()
    {
        InitializeComponent();
        _toastTimer = DispatcherQueue.CreateTimer();
        _toastTimer.Interval = TimeSpan.FromSeconds(2);
        _toastTimer.IsRepeating = false;
        _toastTimer.Tick += (_, _) => Toast.Visibility = Visibility.Collapsed;
        _focusTimer = DispatcherQueue.CreateTimer();
        _focusTimer.Interval = TimeSpan.FromMilliseconds(50);
        _focusTimer.IsRepeating = false;
        _focusTimer.Tick += (_, _) =>
        {
            // Not while a sidebar card is being renamed: its field keeps the cursor (macOS c45b593).
            if (_model is { RenamingConversation: null } && _tab == DetailTab.Chat && QuestionBox.IsEnabled)
            {
                QuestionBox.Focus(FocusState.Programmatic);
            }
        };
        _spinnerTimer = DispatcherQueue.CreateTimer();
        _spinnerTimer.Interval = SpinnerDelay;
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (t, _) =>
        {
            t.Stop();
            LoadingRing.OpacityTransition = UISettings.AnimationsEnabled ? new ScalarTransition() : null;
            LoadingRing.IsActive = true;
            LoadingRing.Opacity = 1;
        };

        ToolTipService.SetToolTip(LanguageButton,
            Loc.T("Language of summaries and answers (Auto = the transcript's language for summaries and suggested prompts, the question's language for typed questions)"));
        HeaderRow.SizeChanged += (_, _) => FitHeader();
        // The menus and buttons exactly as tall as the tabs' track (macOS MainView.headerHeight), again when the tabs
        // change to their icons; their icons and names stay centred.
        PanelTabsTrack.SizeChanged += (_, _) =>
        {
            foreach (var child in HeaderMenus.Children)
                if (child is FrameworkElement element) element.Height = PanelTabsTrack.ActualHeight;
            NotesToggleButton.Height = PanelTabsTrack.ActualHeight;
        };
        PanelTabsBar.SelectionChanged += (_, _) => OnPanelTabSelected();
        VersionMenu.Opening += (_, _) => BuildVersionMenu();
        TemplateMenu.Opening += (_, _) => BuildTemplateMenu();
        ModelMenu.Opening += (_, _) => BuildModelMenu();
        LanguageMenu.Opening += (_, _) => BuildLanguageMenu();
        MoreMenu.Opening += (_, _) => BuildMoreMenu();
        DataNotesFlyout.Opening += (_, _) => BuildDataNotes();
        BusyStopButton.Click += (_, _) => _panel?.Stop();
        SummaryStopButton.Click += (_, _) => _panel?.Stop();
        AskStopButton.Click += (_, _) => _panel?.Stop();
        SummarizeButton.Click += (_, _) => _panel?.Summarize();
        SendButton.Click += (_, _) => Ask();
        SummaryCopyButton.Click += (_, _) => CopyPrompt();
        FreshChatButton.Click += (_, _) => _panel?.StartFreshChat();
        HistoryButton.Click += (_, _) => ShowHistory(HistoryButton.IsChecked == true);
        CollapseButton.Click += (_, _) =>
        {
            if (_model is { IsClosing: false } model) model.AIPanelCollapsed = true;
        };
        CollapsedRail.TabInvoked += OnRailTabInvoked;
        CollapsedRail.ExpandInvoked += OnRailExpandInvoked;
        NotesToggleButton.Click += (_, _) =>
        {
            if (_model is { IsClosing: false } model) model.SetNotesPanelShown(NotesToggleButton.IsChecked == true);
        };
        NotesSplitter.Resized += fraction =>
        {
            if (_model is { IsClosing: false } model) model.SetNotesPanelFraction(fraction);
        };
        CloseHistoryButton.Click += (_, _) => ShowHistory(false);
        ClearHistoryButton.Click += (_, _) => _ = ClearHistoryAsync();
        HistorySearchButton.Click += (_, _) => SetHistorySearch(!SearchingHistory);
        HistorySearchBox.TextChanged += (_, _) => UpdateHistory();
        HistorySearchBox.AddHandler(KeyDownEvent, new KeyEventHandler(OnHistorySearchKeyDown), handledEventsToo: true);
        QuestionBox.PreviewKeyDown += OnQuestionKeyDown;
        QuestionBox.TextChanged += (_, _) => UpdateActions();
        SearchButton.Click += (_, _) => SetSearch(!Searching);
        SearchBox.TextChanged += (_, _) => UpdateSearch();
        SearchBox.QuerySubmitted += (_, _) => StepSearch(1);
        SearchBox.PreviewKeyDown += OnSearchKeyDown;
        PreviousMatchButton.Click += (_, _) => StepSearch(-1);
        NextMatchButton.Click += (_, _) => StepSearch(1);
        CloseSearchButton.Click += (_, _) => SetSearch(false);
    }

    /// <summary>The first read of the conversation's files has returned; until then the header shows over the loading ring.</summary>
    private bool HasLoaded => _panel?.HasLoaded == true;

    /// <summary>
    /// The rail in place of the card while <paramref name="collapsed"/> (the card only hides: the chat, the question and
    /// the loads stay), a row along the bottom when <paramref name="stacked"/>, the Notes card hidden too; the collapse
    /// button's chevron toward where the panel folds. Set by <see cref="ConversationView"/>, which folds the pane's column
    /// (row) too.
    /// </summary>
    public void ShowCollapsed(bool collapsed, bool stacked)
    {
        PanelCard.Visibility = Shown(!collapsed);
        CollapsedRail.Visibility = Shown(collapsed);
        CollapsedRail.Vertical = stacked;
        CollapseIcon.Glyph = stacked ? CollapseStackedGlyph : CollapseGlyph;
        ApplyNotes();
    }

    /// <summary>
    /// A tab of the rail: the panel opens on it (macOS <c>expand</c>); Chat as Ctrl+I, with the cursor in the question.
    /// Notes in Panel mode opens it on the tab it had, with the Notes card shown.
    /// </summary>
    private void OnRailTabInvoked(object tab)
    {
        if (_model is not { IsClosing: false } model || tab is not DetailTab picked) return;
        if (picked == DetailTab.Notes && NotesInPanel(model))
        {
            model.SetNotesPanelShown(true);
            model.AIPanelCollapsed = false;
            return;
        }
        if (picked == DetailTab.Chat)
        {
            model.RequestChat();
            return;
        }
        model.DetailTab = picked;
        model.AIPanelCollapsed = false;
    }

    /// <summary>The rail's chevron: the panel opens on its first tab, Summary.</summary>
    private void OnRailExpandInvoked() => OnRailTabInvoked(DetailTab.Summary);

    /// <summary>Shows conversation <paramref name="id"/>; <paramref name="seek"/> opens the transcript at a citation's time.</summary>
    public void Attach(AppViewModel model, Guid id, Action<double> seek)
    {
        Detach();
        _model = model;
        _seek = seek;
        _panel = new AIPanelViewModel(model, id);
        _panel.Changed += Update;
        _model.PropertyChanged += OnModelChanged;
        _model.AIJobTextChanged += OnJobTextChanged;
        _panel.Attach();
        _tab = PaneTab(model);
        UpdateTab();
        ShowLoading(true);
        Update();
        ApplyNotes();
    }

    public void Detach()
    {
        _toastTimer.Stop();
        _focusTimer.Stop();
        _spinnerTimer.Stop();
        // Another conversation (or none): the notes typed here are written now, into this conversation's folder.
        DetachNotes();
        if (_model is not null)
        {
            _model.PropertyChanged -= OnModelChanged;
            _model.AIJobTextChanged -= OnJobTextChanged;
        }
        if (_panel is not null)
        {
            _panel.Changed -= Update;
            _panel.Detach();
        }
        _model = null;
        _panel = null;
        _seek = null;
        _summaryRendered = null;
        _chatRendered = null;
        _streamRendered = null;
        _historyKey = null;
        _archiveTexts = null;
        _archiveTextsFor = null;
        _streamSlot = null;
        _loadedSeen = false;
        _focusPending = false;
        _catchUpCards.Clear();
        _catchUpOpenStates.Clear();
        CatchUpCards.Children.Clear();
        _messageBlocks.Clear();
        SetSearch(false);
        _searchMatches = [];
        _searchIndex = 0;
        _searchedQuery = "";
        _searchedTab = null;
        _searchedTexts = [];
        _notesLayout = null;
    }

    /// <summary>
    /// A switch to Chat while the panel shows, or Ctrl+I on Chat (<see cref="AppViewModel.ChatFocusRequests"/>), puts the
    /// cursor in the question once the files are read (macOS: on a change of the tab only, never when it opens on Chat).
    /// A change of the settings may show or hide the Notes card, or turn the split (<see cref="ApplyNotes"/>).
    /// </summary>
    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_model is not { IsClosing: false } model) return;
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.Settings):
                ApplyNotes();
                break;
            case nameof(AppViewModel.DetailTab) when PaneTab(model) != _tab:
                _tab = PaneTab(model);
                UpdateTab();
                if (_tab == DetailTab.Chat) FocusQuestionOnceLoaded();
                Update();
                break;
            case nameof(AppViewModel.ChatFocusRequests) when _tab == DetailTab.Chat:
                FocusQuestionOnceLoaded();
                break;
        }
    }

    /// <summary>The streamed text or status of a job changed: this conversation's only redraws its answer.</summary>
    private void OnJobTextChanged(Guid? key)
    {
        if (_model is not { IsClosing: false } || _panel is null || key != _panel.ConversationId) return;
        UpdateSummary();
        UpdateChat();
    }

    /// <summary>
    /// The tab selected in the header, its pane and footer: Summary's actions, Catch-up's cards without a footer (the
    /// header's menus hidden but keeping their room), Chat's question row with a fresh chat and History in the
    /// header, or the notes without a footer (the menus and Search hidden but keeping their room, an open search
    /// closed). Leaving Chat closes the History panel.
    /// </summary>
    private void UpdateTab()
    {
        var chat = _tab == DetailTab.Chat;
        var catchUp = _tab == DetailTab.CatchUp;
        var notes = _tab == DetailTab.Notes;
        var item = _tab switch
        {
            DetailTab.Chat => ChatPanelTab,
            DetailTab.CatchUp => CatchUpPanelTab,
            DetailTab.Notes => NotesPanelTab,
            _ => SummaryPanelTab,
        };
        if (PanelTabsBar.SelectedItem != item) PanelTabsBar.SelectedItem = item;
        SummaryPane.Visibility = Shown(_tab == DetailTab.Summary);
        CatchUpPane.Visibility = Shown(catchUp);
        ChatPane.Visibility = Shown(chat);
        NotesHost.Visibility = Shown(notes);
        // The catch-ups are read-only and the notes have nothing to run: no footer.
        Footer.Visibility = Shown(ContentHost.Visibility == Visibility.Visible && !catchUp && !notes);
        SummaryActions.Visibility = Shown(!chat);
        QuestionRow.Visibility = Shown(chat);
        PromptChipsScroller.Visibility = Shown(chat);
        FreshChatButton.Visibility = Shown(chat && !_overflow);
        HistoryButton.Visibility = Shown(chat && !_overflow);
        foreach (var control in new Control[] { ModelButton, LanguageButton, DataNotesButton, MoreButton }) Reserve(control, hidden: catchUp || notes);
        // Notes have no search: its button keeps its room, and an open search closes.
        Reserve(SearchButton, hidden: notes);
        if (notes && Searching) SetSearch(false);
        var searchLabel = SearchLabel;
        AutomationProperties.SetName(SearchButton, searchLabel);
        ToolTipService.SetToolTip(SearchButton, searchLabel);
        AutomationProperties.SetName(SearchBox, searchLabel);
        SearchBox.PlaceholderText = searchLabel;
        if (!chat) ShowHistory(false);
        UpdateCatchUps();
        UpdateNotes();
        FitHeader();
    }

    /// <summary>
    /// The notes' editor while Notes shows (macOS: only the selected tab's view): in the Notes tab in Tab mode, in the
    /// Notes card in Panel mode while it shows; never in both. Made for this conversation's folder when it shows (the
    /// conversation known); detached, its notes written, when it hides or moves to the other place, where it shows them
    /// again, read anew after that write.
    /// </summary>
    private void UpdateNotes()
    {
        Border? host = null;
        if (_model is { IsClosing: false } model)
        {
            if (NotesInPanel(model)) host = NotesCardShown(model) ? NotesPanelHost : null;
            else if (_tab == DetailTab.Notes) host = NotesHost;
        }
        var notes = NotesHost.Child as NotesView ?? NotesPanelHost.Child as NotesView;
        if (notes?.Parent == host) return;
        DetachNotes();
        if (host is null || _model is not { } shownModel || _panel?.Conversation is not { } conversation) return;
        notes ??= new NotesView();
        host.Child = notes;
        notes.ShowConversation(shownModel, conversation.Folder);
    }

    /// <summary>The notes' editor goes from the Notes tab or the Notes card, what was typed in it written now.</summary>
    private void DetachNotes()
    {
        foreach (var host in new[] { NotesHost, NotesPanelHost })
        {
            if (host.Child is NotesView notes) notes.Detach();
            host.Child = null;
        }
    }

    /// <summary>Notes position Panel: Notes is no tab but a card of its own (<see cref="NotesSplit"/>).</summary>
    private static bool NotesInPanel(AppViewModel model) => model.Settings.NotesPosition == NotesPosition.Panel;

    /// <summary>The Notes card shows: Panel mode, its button on, the panel not collapsed to its rail.</summary>
    private static bool NotesCardShown(AppViewModel model) =>
        NotesInPanel(model) && model.Settings.NotesPanelShown && !model.AIPanelCollapsed;

    /// <summary>
    /// The pane shown (macOS <c>paneTab</c>): <see cref="AppViewModel.DetailTab"/>, but Summary for a Notes tab left over
    /// in Panel mode, which has none.
    /// </summary>
    private static DetailTab PaneTab(AppViewModel model) =>
        NotesInPanel(model) && model.DetailTab == DetailTab.Notes ? DetailTab.Summary : model.DetailTab;

    /// <summary>
    /// Notes as the settings and the panel say: in Panel mode the Notes tab hidden, the Notes button shown (checked
    /// while the card shows), the card below the panel (right of it when stacked) while shown and the panel not collapsed;
    /// in Tab mode the tab, as before. A stray Notes tab shows Summary, selected before the Notes tab hides. The cards
    /// are arranged again only when shown or stacked changed, so the panel's card stays as it is (its chat's scroll and
    /// question) and a dragged split stays; the header is fitted again.
    /// </summary>
    private void ApplyNotes()
    {
        if (_model is not { IsClosing: false } model) return;
        var panel = NotesInPanel(model);
        var tab = PaneTab(model);
        if (tab != _tab)
        {
            _tab = tab;
            UpdateTab();
            Update();
        }
        NotesPanelTab.Visibility = Shown(!panel);
        NotesToggleButton.Visibility = Shown(panel);
        NotesToggleButton.IsChecked = model.Settings.NotesPanelShown;
        var layout = (Shown: NotesCardShown(model), Stacked: model.Settings.StackedPanes);
        if (layout != _notesLayout)
        {
            _notesLayout = layout;
            NotesSplit.Arrange(NotesSplitGrid, PanelCard, NotesSplitter, NotesCard, layout.Shown, layout.Stacked,
                model.Settings.NotesPanelFraction);
        }
        UpdateNotes();
        FitHeader();
    }

    /// <summary>
    /// The rail's tabs, the header's: Summary, Catch-up with catch-ups, Chat, Notes. Set again only when that changes, as
    /// the rail builds its buttons again.
    /// </summary>
    private void UpdateRailTabs(bool catchUp)
    {
        if (catchUp == _railCatchUp) return;
        _railCatchUp = catchUp;
        List<(object Tab, string Glyph, string Title)> tabs = [(DetailTab.Summary, SummaryTabGlyph, Loc.T("Summary"))];
        if (catchUp) tabs.Add((DetailTab.CatchUp, CatchUpTabGlyph, Loc.T("Catch-up")));
        tabs.Add((DetailTab.Chat, ChatTabGlyph, Loc.T("Chat")));
        tabs.Add((DetailTab.Notes, NotesTabGlyph, Loc.T("Notes")));
        CollapsedRail.SetTabs(tabs);
    }

    /// <summary>
    /// Hidden but keeping its room (macOS <c>hidden()</c>), so the header's step does not change with the tab: not
    /// drawn, clicked, tabbed to or read out.
    /// </summary>
    private static void Reserve(Control control, bool hidden)
    {
        control.Opacity = hidden ? 0 : 1;
        control.IsHitTestVisible = !hidden;
        control.IsTabStop = !hidden;
        AutomationProperties.SetAccessibilityView(control, hidden ? Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw : Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content);
    }

    /// <summary>A tab picked in the header; only a pick that differs from the model's tab is written.</summary>
    private void OnPanelTabSelected()
    {
        if (_model is not { IsClosing: false } model || PanelTabsBar.SelectedItem is not { } item) return;
        var picked = item == ChatPanelTab ? DetailTab.Chat
            : item == CatchUpPanelTab ? DetailTab.CatchUp
            : item == NotesPanelTab ? DetailTab.Notes
            : DetailTab.Summary;
        if (picked != model.DetailTab) model.DetailTab = picked;
    }

    /// <summary>
    /// The header at once; until the files are read, the loading ring in place of the tab's pane and footer, faded in
    /// only after <see cref="SpinnerDelay"/> (macOS <c>DetailLoadingPane(framed: false)</c>).
    /// </summary>
    private void ShowLoading(bool loading)
    {
        _spinnerTimer.Stop();
        LoadingRing.IsActive = false;
        LoadingRing.Opacity = 0;
        LoadingRing.Visibility = Shown(loading);
        ContentHost.Visibility = Shown(!loading);
        Footer.Visibility = Shown(!loading && _tab is not (DetailTab.CatchUp or DetailTab.Notes));
        if (loading) _spinnerTimer.Start();
        Services.StartupTrace.Write($"conversation {_panel?.ConversationId} AI panel: {(loading ? "loading ring" : "content")} shown");
    }

    /// <summary>The question takes the cursor now if the files are read, else once they are (macOS: once loaded).</summary>
    private void FocusQuestionOnceLoaded()
    {
        _focusPending = !HasLoaded;
        if (!_focusPending) _focusTimer.Start();
    }

    /// <summary>Everything from the state: the panes, the error, the header's menus, the footer.</summary>
    private void Update()
    {
        if (_model is not { IsClosing: false } || _panel is null) return;
        if (_panel.HasLoaded && !_loadedSeen)
        {
            _loadedSeen = true;
            ShowLoading(false);
            if (_focusPending && _tab == DetailTab.Chat) FocusQuestionOnceLoaded();
        }
        // Without catch-ups there is no Catch-up tab: opened on it (the list's arrows keep the tab), it shows Summary
        // (macOS leaveEmptyCatchUpTab); the model's change updates everything.
        if (_panel.HasLoaded && _panel.CatchUps.Count == 0 && _model.DetailTab == DetailTab.CatchUp)
        {
            _model.DetailTab = DetailTab.Summary;
            return;
        }
        UpdateSummary();
        UpdateCatchUps();
        UpdateChat();
        UpdateHistory();
        UpdateNotes();
        var error = _panel.Error;
        ErrorText.Text = error ?? "";
        ToolTipService.SetToolTip(ErrorText, error);
        ErrorText.Visibility = Shown(error is not null);
        UpdateMenus();
        UpdateActions();
        UpdateSearch();
    }

    // Summary

    /// <summary>The summary being written, else the shown version with its menu; a note in the middle while there is none.</summary>
    private void UpdateSummary()
    {
        if (_panel is null) return;
        var job = _panel.SummaryJob;
        var shown = _panel.ShownSummary;
        var none = job is null && shown is null;
        SummaryEmptyText.Text = _panel.EmptyNote ?? Loc.T("No summary yet.");
        SummaryEmptyText.Visibility = Shown(none);
        SummaryContent.Visibility = Shown(!none);
        VersionButton.Visibility = Shown(job is null && shown is not null);
        if (shown is not null)
        {
            var label = _panel.VersionLabel(shown);
            VersionText.Text = label;
            AutomationProperties.SetName(VersionButton, label);
        }
        // Until the first text: a remote provider sends no status before it.
        var waiting = job is { Text.Length: 0 };
        SummaryStatusPanel.Visibility = Shown(waiting);
        // Off with its panel, as the BusyRing: Uno (Linux) keeps redrawing an active ring in a collapsed one.
        SummaryStatusRing.IsActive = waiting;
        SummaryStatusText.Text = _panel.JobStatus ?? Loc.T("Writing the summary…");
        var text = job is not null ? job.Text : shown?.Text ?? "";
        SummaryText.Visibility = Shown(!waiting && !none);
        // Only the saved summary's glyphs are links, for its version (macOS: the saved summary's MarkdownText).
        var checklist = job is null && shown is not null && _panel.Checks.TryGetValue(shown.Number, out var checks)
            ? new MarkdownChecklist(shown.Number, checks, (version, ordinal) => _panel?.ToggleCheck(version, ordinal))
            : null;
        var rendered = (text, checklist?.Version, checklist?.Checked);
        if (rendered != _summaryRendered)
        {
            _summaryRendered = rendered;
            MarkdownView.Render(SummaryText, text, Links(), checklist: checklist);
            MarkdownView.Mark(SummaryText, Marks(DetailTab.Summary, 0));
        }
    }

    /// <summary>
    /// The Catch-up tab, there only while the conversation has catch-ups, and its cards (macOS <c>catchUpPane</c>):
    /// newest first, the newest open and the others collapsed unless clicked otherwise, each with Copy; each kept by id.
    /// Built only while the tab shows, as macOS.
    /// </summary>
    private void UpdateCatchUps()
    {
        if (_panel is null) return;
        var catchUps = _panel.CatchUps;
        CatchUpPanelTab.Visibility = Shown(catchUps.Count > 0);
        UpdateRailTabs(catchUps.Count > 0);
        if (_tab != DetailTab.CatchUp) return;
        var providers = _panel.Providers.AIProviders;
        List<CatchUpCard> cards = [];
        for (var i = catchUps.Count - 1; i >= 0; i--)
        {
            var state = CatchUpCardState.From(catchUps[i], providers);
            if (!_catchUpCards.TryGetValue(state.Id, out var card))
            {
                card = new CatchUpCard(Links());
                var id = state.Id;
                card.ToggleRequested += () => ToggleCatchUp(id);
                _catchUpCards[id] = card;
            }
            // The current search match's card opens too.
            card.IsOpen = (_catchUpOpenStates.TryGetValue(state.Id, out var open) ? open : cards.Count == 0)
                || CurrentMatch(DetailTab.CatchUp)?.Text == cards.Count;
            card.Marks = Marks(DetailTab.CatchUp, cards.Count);
            card.Show(state);
            cards.Add(card);
        }
        foreach (var gone in _catchUpCards.Keys.Where(key => !catchUps.Any(c => c.Id == key)).ToList())
        {
            _catchUpCards.Remove(gone);
            _catchUpOpenStates.Remove(gone);
        }
        if (!CatchUpCards.Children.SequenceEqual<UIElement>(cards))
        {
            CatchUpCards.Children.Clear();
            foreach (var card in cards) CatchUpCards.Children.Add(card);
        }
    }

    private void ToggleCatchUp(Guid id)
    {
        if (!_catchUpCards.TryGetValue(id, out var card)) return;
        card.IsOpen = !card.IsOpen;
        _catchUpOpenStates[id] = card.IsOpen;
    }

    /// <summary>The kept summaries, newest first, each with its template, model, date and whether it was stopped.</summary>
    private void BuildVersionMenu()
    {
        VersionMenu.Items.Clear();
        if (_panel is null) return;
        var shown = _panel.ShownSummary;
        foreach (var version in _panel.Summaries.Reverse())
        {
            var details = _panel.VersionDetails(version);
            var title = Loc.Format("Version %lld", version.Number);
            var item = new RadioMenuFlyoutItem
            {
                Text = details.Length == 0 ? title : $"{title} · {details}",
                GroupName = "SummaryVersion",
                IsChecked = version.Number == shown?.Number,
            };
            var number = version.Number;
            item.Click += (_, _) => _panel?.ShowVersion(number);
            VersionMenu.Items.Add(item);
        }
    }

    // Chat

    /// <summary>
    /// The messages and the answer being written, rebuilt when the chat or the question changes; the streamed answer
    /// alone follows the job's updates. A note while there are none.
    /// </summary>
    private void UpdateChat()
    {
        if (_panel is null) return;
        var job = _panel.QuestionJob;
        var empty = _panel.Chat.Count == 0 && job is null;
        ChatEmptyText.Text = _panel.EmptyNote ?? Loc.T("Ask a question about this conversation below.");
        ChatEmptyText.Visibility = Shown(empty);
        ChatScroller.Visibility = Shown(!empty);
        var key = (_panel.Chat, job is not null, job?.Question);
        if (_chatRendered != key)
        {
            _chatRendered = key;
            _streamRendered = null;
            _streamSlot = null;
            MessagesPanel.Children.Clear();
            _messageBlocks.Clear();
            foreach (var message in _panel.Chat)
            {
                MessagesPanel.Children.Add(MessageView(message.Role, message.Text, message.Model, out var block, live: message.Live == true));
                MarkdownView.Mark(block, Marks(DetailTab.Chat, _messageBlocks.Count));
                _messageBlocks.Add(block);
            }
            if (job is not null)
            {
                MessagesPanel.Children.Add(MessageView(ChatRole.User, job.Question ?? "", null, out _));
                _streamSlot = new StackPanel();
                MessagesPanel.Children.Add(_streamSlot);
            }
            ScrollChatToEnd();
        }
        if (job is not null) UpdateStream(job);
    }

    /// <summary>
    /// A spinner with the status ("Queued" behind another in-app job) until the first text, then the answer so far with
    /// the model's badge.
    /// </summary>
    private void UpdateStream(AIJob job)
    {
        if (_streamSlot is null) return;
        var jobStatus = _panel?.JobStatus;
        var key = job.Text.Length == 0 ? "\u0001" + jobStatus : job.Text;
        if (key == _streamRendered) return;
        _streamRendered = key;
        _streamSlot.Children.Clear();
        if (job.Text.Length == 0)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row.Children.Add(new ProgressRing { Width = 16, Height = 16, MinWidth = 0, MinHeight = 0, IsActive = true });
            if (jobStatus is { } status)
            {
                row.Children.Add(new TextBlock
                {
                    Text = status, VerticalAlignment = VerticalAlignment.Center, Style = (Style)Resources["CaptionStyle"],
                });
            }
            _streamSlot.Children.Add(row);
        }
        else
        {
            _streamSlot.Children.Add(MessageView(ChatRole.Assistant, job.Text, _panel?.CurrentModel, out _, streaming: true));
        }
        ScrollChatToEnd();
    }

    /// <summary>
    /// A question in a bubble at the trailing edge; an answer's Markdown with its model's badge and Copy. A message of
    /// the live chat (asked while recording) shows a "Live" badge: under the question, before the answer's model badge.
    /// <paramref name="textBlock"/> is its text as shown, where the search marks its matches.
    /// </summary>
    private UIElement MessageView(ChatRole role, string text, string? model, out RichTextBlock textBlock, bool streaming = false, bool live = false)
    {
        if (role == ChatRole.User)
        {
            // One run of the question as written, so the search marks it as it does an answer.
            var paragraph = new Paragraph();
            paragraph.Inlines.Add(new Run { Text = text });
            textBlock = new RichTextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            textBlock.Blocks.Add(paragraph);
            var bubble = new Border
            {
                Style = (Style)Resources["UserBubbleStyle"],
                Child = textBlock,
            };
            if (!live) return bubble;
            var question = new StackPanel { Spacing = 6 };
            question.Children.Add(bubble);
            var liveBadge = Badge(Loc.T("Live"));
            liveBadge.HorizontalAlignment = HorizontalAlignment.Right;
            question.Children.Add(liveBadge);
            return question;
        }
        var answer = new StackPanel { Spacing = 6 };
        var markdown = new RichTextBlock();
        MarkdownView.Render(markdown, text, Links());
        answer.Children.Add(markdown);
        textBlock = markdown;
        var footer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (live) footer.Children.Add(Badge(Loc.T("Live")));
        if (model is { Length: > 0 }) footer.Children.Add(Badge(model));
        if (!streaming)
        {
            var copy = new Button
            {
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Padding = new Thickness(6, 2, 6, 2),
                Content = new FontIcon { FontFamily = (Microsoft.UI.Xaml.Media.FontFamily)Application.Current.Resources["SymbolThemeFontFamily"], FontSize = 12, Glyph = "" },
            };
            AutomationProperties.SetName(copy, Loc.T("Copy"));
            ToolTipService.SetToolTip(copy, Loc.T("Copy the answer"));
            copy.Click += (_, _) => CopyText(text, Loc.T("Copied"));
            footer.Children.Add(copy);
        }
        if (footer.Children.Count > 0) answer.Children.Add(footer);
        return answer;
    }

    /// <summary>A caption in a capsule: an answer's model, or "Live" on a message of the live chat.</summary>
    private Border Badge(string text) => new()
    {
        Style = (Style)Resources["BadgeStyle"],
        Child = new TextBlock
        {
            Text = text, VerticalAlignment = VerticalAlignment.Center, Style = (Style)Resources["CaptionStyle"],
        },
    };

    /// <summary>Once laid out, so the new height is known.</summary>
    private void ScrollChatToEnd() => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
    {
        if (_model is { IsClosing: false }) ChatScroller.ChangeView(null, ChatScroller.ScrollableHeight, null, disableAnimation: true);
    });

    /// <summary>Enter sends; Shift+Enter starts a new line (the box accepts returns).</summary>
    private void OnQuestionKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || ConversationListView.IsKeyDown(VirtualKey.Shift)) return;
        e.Handled = true;
        Ask();
    }

    private void Ask()
    {
        if (_panel is not null && _panel.Ask(QuestionBox.Text)) QuestionBox.Text = "";
    }

    /// <summary>
    /// The chat chips always shown before the user's saved prompts (macOS <c>SavedPrompt.builtIns</c>); their names and
    /// prompts follow the app's language.
    /// </summary>
    private static List<SavedPrompt> BuiltInPrompts() =>
    [
        new()
        {
            Id = "follow-up-email",
            Name = Loc.T("Follow-up email"),
            Prompt = Loc.T("Write a short follow-up email to the participants: thank them, list the decisions and the action items with owners and dates, and the next steps."),
        },
        new()
        {
            Id = "recap-for-absentees",
            Name = Loc.T("Recap for absentees"),
            Prompt = Loc.T("Write a short recap of this meeting for someone who missed it: what was discussed, what was decided, and what they need to do."),
        },
        new()
        {
            Id = "next-meeting-agenda",
            Name = Loc.T("Next meeting agenda"),
            Prompt = Loc.T("Draft the agenda for the next meeting from the open questions, the action items and the topics left unfinished."),
        },
    ];

    /// <summary>
    /// A mouse wheel scrolls the chip row sideways: a horizontal ScrollViewer ignores the vertical wheel, so chips past the
    /// panel's edge could not be reached with a mouse. A horizontal wheel or tilt keeps the ScrollViewer's own handling.
    /// </summary>
    private void OnPromptChipsWheel(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(PromptChipsScroller);
        if (point.Properties.IsHorizontalMouseWheel || PromptChipsScroller.ScrollableWidth <= 0) return;
        var offset = PromptChipsScroller.HorizontalOffset - point.Properties.MouseWheelDelta;
        PromptChipsScroller.ChangeView(Math.Clamp(offset, 0, PromptChipsScroller.ScrollableWidth), null, null);
        e.Handled = true;
    }

    /// <summary>
    /// The saved prompt chips (macOS <c>promptChips</c>): the built-ins then the user's own, each sending its prompt as a
    /// question at once; off whenever Send would be (<paramref name="canRun"/>: an answer streams, no transcript or
    /// provider). The chips are made again only when the prompts change.
    /// </summary>
    private void UpdatePromptChips(bool canRun)
    {
        if (_model is null) return;
        List<SavedPrompt> prompts = [.. BuiltInPrompts(), .. _model.Settings.SavedPrompts];
        if (!prompts.SequenceEqual(_promptChips))
        {
            _promptChips = prompts;
            PromptChipsPanel.Children.Clear();
            foreach (var prompt in prompts)
            {
                var chip = new Button
                {
                    Content = new TextBlock { Text = prompt.Name, MaxLines = 1, TextWrapping = TextWrapping.NoWrap },
                };
                AutomationProperties.SetName(chip, prompt.Name);
                ToolTipService.SetToolTip(chip, prompt.Prompt);
                chip.Click += (_, _) => SendPrompt(prompt);
                PromptChipsPanel.Children.Add(chip);
            }
        }
        foreach (var child in PromptChipsPanel.Children)
            if (child is Button chip) chip.IsEnabled = canRun;
    }

    /// <summary>Sends a saved prompt as the question, through the same path as <see cref="Ask()"/>; the typed question stays as it is.</summary>
    private void SendPrompt(SavedPrompt prompt) => _panel?.Ask(prompt.Prompt, followsTranscript: true);

    // Search

    /// <summary>The search field shows under the tab.</summary>
    private bool Searching => SearchBar.Visibility == Visibility.Visible;

    /// <summary>The search button's and field's name, the shown tab's (macOS <c>searchLabel</c>).</summary>
    private string SearchLabel => _tab switch
    {
        DetailTab.Summary => Loc.T("Search summary"),
        DetailTab.CatchUp => Loc.T("Search catch-ups"),
        // No search on Notes: its button is hidden there.
        DetailTab.Notes => "",
        _ => Loc.T("Search chat"),
    };

    /// <summary>
    /// What the shown tab's search looks in, as shown (macOS <c>searchSources</c>): the shown summary (not one being
    /// written), the catch-ups newest first, or the saved chat's questions as written and answers rendered; their order
    /// is the matches' order.
    /// </summary>
    private List<string> SearchSources()
    {
        if (_panel is null) return [];
        return _tab switch
        {
            DetailTab.Summary => _panel.SummaryJob is null && _panel.ShownSummary is { } shown ? [MarkdownParser.Plain(shown.Text)] : [],
            DetailTab.CatchUp => _panel.CatchUps.Reverse().Select(c => MarkdownParser.Plain(c.Text)).ToList(),
            DetailTab.Notes => [],
            _ => _panel.Chat.Select(m => m.Role == ChatRole.User ? m.Text : MarkdownParser.Plain(m.Text)).ToList(),
        };
    }

    /// <summary>The current match, when it is in <paramref name="tab"/>'s texts.</summary>
    private (int Text, int Start, int Length)? CurrentMatch(DetailTab tab) =>
        tab == _searchedTab && _searchIndex < _searchMatches.Count ? _searchMatches[_searchIndex] : null;

    /// <summary>The matches in text <paramref name="index"/> of <paramref name="tab"/>'s, the current one marked.</summary>
    private MatchMarks Marks(DetailTab tab, int index)
    {
        if (tab != _searchedTab) return MatchMarks.None;
        List<(int Start, int Length)> ranges = [];
        int? current = null;
        for (var i = 0; i < _searchMatches.Count; i++)
        {
            if (_searchMatches[i].Text != index) continue;
            if (i == _searchIndex) current = ranges.Count;
            ranges.Add((_searchMatches[i].Start, _searchMatches[i].Length));
        }
        return ranges.Count == 0 ? MatchMarks.None : new MatchMarks(ranges, current);
    }

    /// <summary>
    /// Shows the search field, sliding up from under the tab's pane, focused, or hides it and clears the query (and so
    /// the marks) (macOS <c>setSearch</c>); the search button is accent-colored while it shows.
    /// </summary>
    private void SetSearch(bool shown)
    {
        if (!shown)
        {
            SearchBar.Visibility = Visibility.Collapsed;
            SearchIcon.ClearValue(IconElement.ForegroundProperty);
            SearchBox.Text = "";
            UpdateSearch();
            return;
        }
        SearchIcon.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
        SearchBar.TranslationTransition = null;
        SearchBar.OpacityTransition = null;
        if (UISettings.AnimationsEnabled)
        {
            SearchBar.Translation = new Vector3(0, 12, 0);
            SearchBar.Opacity = 0;
        }
        SearchBar.Visibility = Visibility.Visible;
        DispatcherQueue.TryEnqueue(() =>
        {
            SearchBar.TranslationTransition = new Vector3Transition();
            SearchBar.OpacityTransition = new ScalarTransition();
            SearchBar.Translation = Vector3.Zero;
            SearchBar.Opacity = 1;
            SearchBox.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>Enter goes to the next match, Shift+Enter to the previous one; Esc clears the query, then hides the field.</summary>
    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter:
                e.Handled = true;
                StepSearch(ConversationListView.IsKeyDown(VirtualKey.Shift) ? -1 : 1);
                break;
            case VirtualKey.Escape:
                e.Handled = true;
                if (SearchBox.Text.Length > 0) SearchBox.Text = "";
                else SetSearch(false);
                break;
        }
    }

    /// <summary>The next (1) or previous (-1) match, round from the last to the first.</summary>
    private void StepSearch(int step)
    {
        if (_searchMatches.Count == 0) return;
        _searchIndex = (_searchIndex + step + _searchMatches.Count) % _searchMatches.Count;
        ShowSearch(scroll: true);
    }

    /// <summary>
    /// Finds the query in the shown tab's texts again when the query, the tab or the texts changed (macOS
    /// <c>search</c>): a new query or tab starts at the first match, changed texts keep the current one's place.
    /// </summary>
    private void UpdateSearch()
    {
        if (_panel is null) return;
        var query = Searching ? SearchBox.Text : "";
        var texts = string.IsNullOrWhiteSpace(query) ? [] : SearchSources();
        DetailTab? tab = texts.Count == 0 ? null : _tab;
        if (query == _searchedQuery && tab == _searchedTab && texts.SequenceEqual(_searchedTexts)) return;
        var previous = CurrentMatch(_tab);
        var matches = texts.Count == 0 ? [] : SearchText.Find(query, texts);
        var same = query == _searchedQuery && tab == _searchedTab;
        _searchIndex = same ? Math.Clamp(_searchIndex, 0, Math.Max(matches.Count - 1, 0)) : 0;
        _searchMatches = matches;
        _searchedQuery = query;
        _searchedTab = tab;
        _searchedTexts = texts;
        ShowSearch(scroll: !same || CurrentMatch(_tab) != previous);
    }

    /// <summary>
    /// "n/m" or No results beside the field, the marks in the summary, the catch-ups (the current match's opened) and
    /// the messages, and, when <paramref name="scroll"/>, the current match scrolled into view.
    /// </summary>
    private void ShowSearch(bool scroll)
    {
        SearchCountText.Text = string.IsNullOrWhiteSpace(_searchedQuery) ? ""
            : _searchMatches.Count == 0 ? Loc.T("No results") : $"{_searchIndex + 1}/{_searchMatches.Count}";
        PreviousMatchButton.IsEnabled = NextMatchButton.IsEnabled = _searchMatches.Count > 0;
        MarkdownView.Mark(SummaryText, Marks(DetailTab.Summary, 0));
        for (var i = 0; i < _messageBlocks.Count; i++) MarkdownView.Mark(_messageBlocks[i], Marks(DetailTab.Chat, i));
        foreach (var card in CatchUpCards.Children.OfType<CatchUpCard>()) card.Marks = MatchMarks.None;
        UpdateCatchUps();
        if (scroll) ScrollToCurrentMatch();
    }

    /// <summary>Once laid out (a catch-up just opened), the current match to the middle of its pane unless it is in view.</summary>
    private void ScrollToCurrentMatch()
    {
        if (CurrentMatch(_tab) is not { } match) return;
        var tab = _tab;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_model is not { IsClosing: false } || CurrentMatch(_tab) != match || _tab != tab) return;
            (RichTextBlock? Block, ScrollViewer Scroller) target = tab switch
            {
                DetailTab.Summary => (SummaryText, SummaryScroller),
                DetailTab.CatchUp => ((CatchUpCards.Children.ElementAtOrDefault(match.Text) as CatchUpCard)?.MarkdownBlock, CatchUpPane),
                // No search on Notes (no texts, so no match): nothing to scroll.
                DetailTab.Notes => (null, SummaryScroller),
                _ => (_messageBlocks.ElementAtOrDefault(match.Text), ChatScroller),
            };
            if (target is not ({ } block, var scroller)) return;
            scroller.UpdateLayout();
            if (MarkdownView.Position(block, match.Start) is not { } position) return;
            var rect = position.GetCharacterRect(LogicalDirection.Forward);
            if (rect.IsEmpty) return;
            var top = block.TransformToVisual(scroller).TransformPoint(new Point(rect.Left, rect.Top)).Y;
            var viewport = scroller.ViewportHeight;
            if (top >= 0 && top + rect.Height <= viewport) return;
            scroller.ChangeView(null, Math.Max(0, scroller.VerticalOffset + top - (viewport - rect.Height) / 2), null,
                disableAnimation: !UISettings.AnimationsEnabled);
        });
    }

    // History

    /// <summary>Opens or closes the History panel (not while an answer streams: its rows are off then).</summary>
    private void ShowHistory(bool show)
    {
        if (!show && SearchingHistory) SetHistorySearch(false);
        HistoryPanel.Visibility = Shown(show);
        HistoryButton.IsChecked = show;
    }

    /// <summary>The History panel's search field shows.</summary>
    private bool SearchingHistory => HistorySearchBox.Visibility == Visibility.Visible;

    /// <summary>The History search's term, trimmed; empty while the field is hidden.</summary>
    private string HistorySearchTerm => SearchingHistory ? HistorySearchBox.Text.Trim() : "";

    /// <summary>
    /// Shows the History search field, focused, or hides it, clearing the query and the messages read for it (macOS
    /// <c>setHistorySearch</c>); the search button is accent-colored while it shows.
    /// </summary>
    private void SetHistorySearch(bool shown)
    {
        HistorySearchBox.Visibility = Shown(shown);
        if (shown)
        {
            HistorySearchIcon.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
            DispatcherQueue.TryEnqueue(() => HistorySearchBox.Focus(FocusState.Programmatic));
        }
        else
        {
            HistorySearchIcon.ClearValue(IconElement.ForegroundProperty);
            HistorySearchBox.Text = "";
            _archiveTexts = null;
            _archiveTextsFor = null;
        }
        UpdateHistory();
    }

    /// <summary>Esc clears the search, then hides it (as macOS).</summary>
    private void OnHistorySearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape) return;
        e.Handled = true;
        if (HistorySearchBox.Text.Length > 0) HistorySearchBox.Text = "";
        else SetHistorySearch(false);
    }

    /// <summary>
    /// Each earlier chat's messages, read off the UI thread for the search (macOS <c>loadArchiveTexts</c>); dropped when
    /// the chats changed or the search closed meanwhile.
    /// </summary>
    private async Task LoadArchiveTextsAsync(string folder, IReadOnlyList<ChatArchive.Entry> archives)
    {
        _archiveTextsFor = archives;
        var texts = await Task.Run(() => ChatArchive.SearchTexts(folder));
        if (!ReferenceEquals(archives, _archiveTextsFor) || !SearchingHistory) return;
        _archiveTexts = texts;
        _historyKey = null;
        UpdateHistory();
    }

    /// <summary>Esc: closes the History panel when it is open; false when it was not.</summary>
    internal bool CloseHistory()
    {
        if (HistoryPanel.Visibility != Visibility.Visible) return false;
        ShowHistory(false);
        return true;
    }

    /// <summary>
    /// The open chat first, highlighted (its title, else its first question, "New chat" while empty), then the earlier
    /// chats, newest first: a click resumes one, Remove on hover deletes it; all off while an answer streams.
    /// </summary>
    private void UpdateHistory()
    {
        if (_panel is null) return;
        var term = HistorySearchTerm;
        if (term.Length > 0 && !ReferenceEquals(_panel.Archives, _archiveTextsFor) && _panel.Conversation?.Folder is { } folder)
            _ = LoadArchiveTextsAsync(folder, _panel.Archives);
        var busy = _panel.RunningQuestion is not null || _model?.ChatChanging == true;
        ClearHistoryButton.IsEnabled = _panel.Archives.Count > 0 && !busy;
        var title = _panel.ChatTitle ?? _panel.Chat.FirstOrDefault(m => m.Role == ChatRole.User)?.Text ?? Loc.T("New chat");
        var key = string.Join("\u0001", new[] { title, _panel.Chat.Count.ToString(CultureInfo.InvariantCulture), busy.ToString(), term }
            .Concat(_panel.Archives.Select(a => $"{a.Id}\u0002{a.Title}\u0002{a.MessageCount}\u0002{a.ArchivedAt.ToUnixTimeSeconds()}")));
        if (key == _historyKey) return;
        _historyKey = key;
        HistoryList.Children.Clear();

        // While searching, the chats whose title or messages contain the term or its words, the open one too; typos only
        // when no chat matches without them (SearchText.Filter).
        var current = term.Length == 0 ? null : string.Join("\n", _panel.Chat.Select(m => m.Text));
        var typos = !ChatArchive.Matches(_panel.ChatTitle ?? "", current, term)
            && !_panel.Archives.Any(a => ChatArchive.Matches(a.Title, _archiveTexts?.GetValueOrDefault(a.Id), term));
        var shown = _panel.Archives.Where(a => ChatArchive.Matches(a.Title, _archiveTexts?.GetValueOrDefault(a.Id), term, typos)).ToList();
        var currentShown = ChatArchive.Matches(_panel.ChatTitle ?? "", current, term, typos);
        if (currentShown) AddCurrentChatRow(title);
        foreach (var entry in shown) HistoryList.Children.Add(HistoryRow(entry, busy));
        if ((shown.Count == 0 && !currentShown) || _panel.Archives.Count == 0)
        {
            HistoryList.Children.Add(new TextBlock
            {
                Text = shown.Count == 0 && !currentShown ? Loc.T("No matching chats") : Loc.T("No earlier chats"), Style = (Style)Resources["CaptionStyle"],
                // Inset as the header's title and the rows' text.
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(8, 8, 8, 0),
            });
        }
    }

    /// <summary>The open chat, highlighted: its title, else its first question, "New chat" while empty.</summary>
    private void AddCurrentChatRow(string title)
    {
        if (_panel is null) return;
        var current = new StackPanel { Spacing = 2 };
        // The title may come from a model: plain text, never Markdown.
        current.Children.Add(new TextBlock { Text = title, MaxLines = 2, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis });
        var count = _panel.Chat.Count;
        current.Children.Add(new TextBlock
        {
            Text = count == 0 ? Loc.T("Current") : Loc.Plural("Current · %lld messages", count),
            Style = (Style)Resources["CaptionStyle"],
        });
        HistoryList.Children.Add(new Border { Style = (Style)Resources["CurrentChatStyle"], Child = current });
    }

    /// <summary>An earlier chat: its title and when it was archived; Remove shows while the pointer or the focus is on it.</summary>
    private UIElement HistoryRow(ChatArchive.Entry entry, bool busy)
    {
        var text = new StackPanel { Spacing = 2 };
        // The title may come from a model: plain text, never Markdown.
        text.Children.Add(new TextBlock { Text = entry.Title, MaxLines = 2, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock
        {
            Text = Loc.Plural("%@ · %lld messages", entry.MessageCount,
                entry.ArchivedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), entry.MessageCount),
            Style = (Style)Resources["CaptionStyle"],
        });
        var row = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 6, 32, 6),
            Content = text,
            IsEnabled = !busy,
        };
        AutomationProperties.SetName(row, entry.Title);
        var id = entry.Id;
        row.Click += (_, _) =>
        {
            _panel?.Resume(id);
            ShowHistory(false);
        };
        var remove = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            Padding = new Thickness(6, 4, 6, 4),
            Content = new FontIcon { FontFamily = (Microsoft.UI.Xaml.Media.FontFamily)Application.Current.Resources["SymbolThemeFontFamily"], FontSize = 12, Glyph = "" },
            Opacity = 0,
            IsEnabled = !busy,
        };
        AutomationProperties.SetName(remove, Loc.T("Remove"));
        ToolTipService.SetToolTip(remove, Loc.T("Remove this chat"));
        remove.Click += (_, _) => _panel?.DeleteChat(id);
        var grid = new Grid();
        grid.Children.Add(row);
        grid.Children.Add(remove);
        var pointerOver = false;
        void Reveal() => remove.Opacity = pointerOver || row.FocusState != FocusState.Unfocused || remove.FocusState != FocusState.Unfocused ? 1 : 0;
        grid.PointerEntered += (_, _) =>
        {
            pointerOver = true;
            Reveal();
        };
        grid.PointerExited += (_, _) =>
        {
            pointerOver = false;
            Reveal();
        };
        row.GotFocus += (_, _) => Reveal();
        row.LostFocus += (_, _) => Reveal();
        remove.GotFocus += (_, _) => Reveal();
        remove.LostFocus += (_, _) => Reveal();
        return grid;
    }

    /// <summary>"Delete all earlier chats?": the open chat stays.</summary>
    private async Task ClearHistoryAsync()
    {
        if (_model?.Confirm is not { } confirm) return;
        var panel = _panel;
        if (await confirm(Loc.T("Delete all earlier chats?"), Loc.T("The open chat stays. This can't be undone."), Loc.T("Delete")))
        {
            if (ReferenceEquals(panel, _panel)) panel?.ClearChats();
        }
    }

    // Header and footer

    /// <summary>
    /// The panel's tab (macOS <c>purpose</c>): Chat's questions use the chat default, the Summary tab the summary
    /// default; Catch-up and Notes (their menus hidden) the summary default, which the notes feed.
    /// </summary>
    private AIPurpose Purpose => _tab switch
    {
        DetailTab.Chat => AIPurpose.Chat,
        DetailTab.Notes => AIPurpose.Summary,
        _ => AIPurpose.Summary,
    };

    /// <summary>The model (of the tab's purpose) and language labels, the "i", the setup hints and the busy line.</summary>
    private void UpdateMenus()
    {
        if (_panel is null || _model is null) return;
        var providers = _panel.Providers;
        var current = providers.CurrentAIProvider(Purpose);
        var title = AIMenus.ModelTitle(providers, Purpose);
        ModelText.Text = title;
        AutomationProperties.SetName(ModelButton, title);
        var language = _model.Settings.SummaryLanguage;
        // On Auto, the transcript's language when it is known (macOS AILanguageMenu.title).
        LanguageText.Text = language == LanguageOptions.Auto && _panel.TranscriptLanguage is not null
            ? LanguageOptions.AutoName(_panel.TranscriptLanguage)
            : LanguageOptions.ShortCode(language);
        // Shown by FitHeader, which hides it in the narrowest header.
        _hasDataNotes = DataNotes().Count > 0;
        FitHeader();

        SetupHints.Visibility = Shown(current is null);
        var windowsAI = AIMenus.WindowsAIHint(providers);
        WindowsAIHint.Text = windowsAI ?? "";
        WindowsAIHint.Visibility = Shown(current is null && windowsAI is not null);

        // This conversation's job of the other tab, or its organize run (on both tabs); other conversations' jobs run
        // beside this one's.
        if (_panel.BusyElsewhere(_tab) is { } job)
        {
            var conversationTitle = _panel.Conversation?.Title ?? "";
            BusyText.Text = job.Kind switch
            {
                AIJobKind.Summary => Loc.Format("Summarizing %@…", conversationTitle),
                AIJobKind.Organize => Loc.Format("Organizing %@…", conversationTitle),
                _ => Loc.Format("Answering about %@…", conversationTitle),
            };
            ToolTipService.SetToolTip(BusyText, BusyText.Text);
            BusyRow.Visibility = Visibility.Visible;
            BusyRing.IsActive = true;
        }
        else
        {
            BusyRow.Visibility = Visibility.Collapsed;
            BusyRing.IsActive = false;
        }
    }

    /// <summary>The "i" has notes to show: hidden in the narrowest header only.</summary>
    private bool _hasDataNotes;

    /// <summary>The header is at its narrowest step: the language, a fresh chat and History are in the "⋮" menu.</summary>
    private bool _overflow;

    /// <summary>
    /// What <see cref="FitHeader"/> last fitted: the width, the labels, whether the "i" shows, whether the Catch-up tab
    /// does (it shows once the conversation's catch-ups are read) and whether the Notes button does in place of the
    /// Notes tab (Panel mode).
    /// </summary>
    private (double Width, string Model, string Language, bool Notes, bool CatchUp, bool NotesButton)? _headerFitted;

    /// <summary>
    /// The header on one row, never wrapped (macOS <c>headerRow</c>): with both names when everything fits, else the
    /// language as its globe only, then the model as its chip only too, the names in their tooltips, then the tabs as
    /// their icons too, then also without the "i" and with narrower menus and buttons, then with the language, a fresh
    /// chat and History in the "⋮" menu (<see cref="ApplyHeaderStep"/>). Chosen as if Chat's fresh chat and History showed, so a switch of tabs never changes the step. Decided from the
    /// natural widths, outside the layout pass (the header's SizeChanged, a name or a button that changed). In Panel
    /// mode the Notes button after the tabs counts at every step. Too narrow even then, the menus are clipped at the
    /// trailing edge.
    /// </summary>
    private void FitHeader()
    {
        var width = HeaderRow.ActualWidth;
        if (width <= 0) return;
        var key = (width, ModelText.Text, LanguageText.Text, _hasDataNotes, CatchUpPanelTab.Visibility == Visibility.Visible,
            NotesToggleButton.Visibility == Visibility.Visible);
        if (_headerFitted == key) return;
        _headerFitted = key;
        FreshChatButton.Visibility = Visibility.Visible;
        HistoryButton.Visibility = Visibility.Visible;
        AIMenus.FitRow(width, HeaderRow, PanelTabsTrack, HeaderMenus, 6, ApplyHeaderStep, afterTabs: NotesToggleButton);
        var chat = _tab == DetailTab.Chat;
        FreshChatButton.Visibility = Shown(chat && !_overflow);
        HistoryButton.Visibility = Shown(chat && !_overflow);
        // Measured at their natural width above: the next layout pass measures them with the header's width again.
        HeaderRow.InvalidateMeasure();
    }

    /// <summary>
    /// One of <see cref="FitHeader"/>'s steps: 0 everything named, 1 the globe alone, 2 the chip alone too, 3 the tabs'
    /// icons too, 4 also no "i", 4 px less side padding in the tabs, the menus and the buttons (macOS 12 → 8 pt) and
    /// 6 px between the row's items instead of 8 (macOS <c>tight</c>), so the tabs fit the panel's minimum width;
    /// 5 also the language, a fresh chat and History in the "⋮" menu (macOS <c>overflow</c>), for the window's minimum width.
    /// </summary>
    private void ApplyHeaderStep(int step)
    {
        _overflow = step >= 5;
        LanguageButton.Visibility = Shown(!_overflow);
        FreshChatButton.Visibility = Shown(!_overflow);
        HistoryButton.Visibility = Shown(!_overflow);
        MoreButton.Visibility = Shown(_overflow);
        ShowHeaderLabels(model: step < 2, language: step < 1);
        AIMenus.ShowTabLabel(SummaryPanelTab, Loc.T("Summary"), SummaryTabGlyph, label: step < 3);
        AIMenus.ShowTabLabel(CatchUpPanelTab, Loc.T("Catch-up"), CatchUpTabGlyph, label: step < 3);
        AIMenus.ShowTabLabel(ChatPanelTab, Loc.T("Chat"), ChatTabGlyph, label: step < 3);
        AIMenus.ShowTabLabel(NotesPanelTab, Loc.T("Notes"), NotesTabGlyph, label: step < 3);
        var compact = step >= 4;
        DataNotesButton.Visibility = Shown(_hasDataNotes && !compact);
        foreach (var control in new Control[] { SummaryPanelTab, CatchUpPanelTab, ChatPanelTab, NotesPanelTab, NotesToggleButton, ModelButton, LanguageButton, FreshChatButton, HistoryButton, MoreButton, SearchButton, CollapseButton })
        {
            AIMenus.CompactPadding(control, compact);
        }
        var spacing = compact ? 6 : 8;
        HeaderRow.ColumnSpacing = spacing;
        // The menus' margins space them (a collapsed one keeps none).
        foreach (var control in new FrameworkElement[] { LanguageButton, DataNotesButton, FreshChatButton, HistoryButton, MoreButton, SearchButton, CollapseButton })
        {
            control.Margin = new Thickness(spacing, 0, 0, 0);
        }
    }

    /// <summary>The model's and the language's names beside their icons, or only in their tooltips.</summary>
    private void ShowHeaderLabels(bool model, bool language)
    {
        ModelText.Visibility = Shown(model);
        LanguageText.Visibility = Shown(language);
        AIMenus.TightenChevron(ModelButton, iconOnly: !model);
        AIMenus.TightenChevron(LanguageButton, iconOnly: !language);
        var help = Loc.T("Model for summaries and questions");
        ToolTipService.SetToolTip(ModelButton, model ? help : $"{help}: {ModelText.Text}");
        // The globe alone has no text to be read out (macOS accessibilityLabel("Language")).
        if (language) LanguageButton.ClearValue(AutomationProperties.NameProperty);
        else AutomationProperties.SetName(LanguageButton, $"{Loc.T("Language")}: {LanguageText.Text}");
    }

    /// <summary>
    /// Summarize, Re-summarize or Stop; Send or Stop; Copy as prompt and the template's name (Summary), a fresh chat; each
    /// enabled when it can run.
    /// </summary>
    private void UpdateActions()
    {
        if (_panel is null || _model is null) return;
        var summaryRunning = _panel.RunningSummary is not null;
        SummaryStopButton.Visibility = Shown(summaryRunning);
        SummarizeButton.Visibility = Shown(!summaryRunning);
        SummarizeButton.Content = Loc.T(_panel.Summaries.Count == 0 ? "Summarize" : "Re-summarize");
        ToolTipService.SetToolTip(SummarizeButton,
            _panel.Summaries.Count == 0 ? null : Loc.T("Make a new summary; the earlier ones stay in the version menu"));
        SummarizeButton.IsEnabled = _panel.CanRun(AIPurpose.Summary);

        var questionRunning = _panel.RunningQuestion is not null;
        AskStopButton.Visibility = Shown(questionRunning);
        SendButton.Visibility = Shown(!questionRunning);
        SendButton.IsEnabled = _panel.CanRun(AIPurpose.Chat) && QuestionBox.Text.Trim().Length > 0;
        UpdatePromptChips(_panel.CanRun(AIPurpose.Chat));
        FreshChatButton.IsEnabled = _panel.Chat.Count > 0 && !questionRunning && !_model.ChatChanging;

        SummaryCopyButton.IsEnabled = _panel.Transcript is not null;
        UpdateTemplateButton();
    }

    /// <summary>
    /// The template's name, or off and "Custom prompt" while the user's own summary prompt replaces the templates (macOS
    /// <c>templateMenu</c>): the reason as its host's tooltip (a disabled button shows none), else its help as the
    /// button's own tooltip, so it shows on keyboard focus too.
    /// </summary>
    private void UpdateTemplateButton()
    {
        if (_panel is null || _model is null) return;
        var custom = _model.Settings.CustomPrompts.Summary.Active is not null;
        var template = custom ? Loc.T("Custom prompt") : _panel.TemplateName;
        TemplateButton.IsEnabled = !custom;
        TemplateText.Text = template;
        AutomationProperties.SetName(TemplateButton, $"{Loc.T("Template of the summary")}: {template}");
        var reason = custom ? Loc.T("A custom summary prompt is on (Settings › AI Settings › Summary).") : null;
        var tip = reason ?? Loc.T("Template of the summary");
        if (tip == _templateTip) return;
        _templateTip = tip;
        ToolTipService.SetToolTip(TemplateButtonHost, reason);
        ToolTipService.SetToolTip(TemplateButton, reason is null ? tip : null);
        AutomationProperties.SetHelpText(TemplateButton, tip);
    }

    /// <summary>
    /// The summary templates (macOS <c>templateMenu</c>): the built-ins, then the user's own, the current one checked; a
    /// pick is kept for this conversation.
    /// </summary>
    private void BuildTemplateMenu()
    {
        TemplateMenu.Items.Clear();
        if (_panel is null) return;
        var current = _panel.TemplateId;
        foreach (var template in SummaryTemplate.BuiltIns) TemplateMenu.Items.Add(TemplateItem(template, current));
        var userTemplates = _panel.UserTemplates;
        if (userTemplates.Count == 0) return;
        TemplateMenu.Items.Add(new MenuFlyoutSeparator());
        foreach (var template in userTemplates) TemplateMenu.Items.Add(TemplateItem(template, current));
    }

    private RadioMenuFlyoutItem TemplateItem(SummaryTemplate template, string current)
    {
        var item = new RadioMenuFlyoutItem
        {
            Text = AppViewModel.SummaryTemplateName(template),
            GroupName = "SummaryTemplate",
            IsChecked = template.Id == current,
        };
        var id = template.Id;
        item.Click += (_, _) => _panel?.PickTemplate(id);
        return item;
    }

    /// <summary>
    /// The providers and their models for the tab's purpose (<see cref="AIMenus.FillModelMenu"/>), then "Choose Models…"
    /// (Settings › AI Providers › Cloud, macOS <c>openSettings(tab: .providers, subTab: "cloud")</c>).
    /// </summary>
    private void BuildModelMenu()
    {
        if (_panel is null || _model is null)
        {
            ModelMenu.Items.Clear();
            return;
        }
        AIMenus.FillModelMenu(ModelMenu, _panel.Providers, Purpose,
            () => _model?.OpenSettings(Services.SettingsSearch.Providers, ProvidersSettingsPage.CloudTab));
    }

    /// <summary>The summary and answer languages (<see cref="AIMenus.FillLanguageMenu"/>).</summary>
    private void BuildLanguageMenu()
    {
        if (_panel is null || _model is null)
        {
            LanguageMenu.Items.Clear();
            return;
        }
        AIMenus.FillLanguageMenu(LanguageMenu, _panel.Providers, _model.Settings.SummaryLanguage, _panel.TranscriptLanguage);
    }

    /// <summary>
    /// The narrowest header's "⋮" (macOS <c>moreMenu</c>): on Chat a fresh chat (enabled as its button), the summary and
    /// answer languages in a submenu, and on Chat History, checked while its panel shows.
    /// </summary>
    private void BuildMoreMenu()
    {
        MoreMenu.Items.Clear();
        if (_panel is null || _model is null) return;
        var chat = _tab == DetailTab.Chat;
        if (chat)
        {
            var fresh = new MenuFlyoutItem { Text = Loc.T("Start a fresh chat"), Icon = new FontIcon { Glyph = "\uE710" }, IsEnabled = FreshChatButton.IsEnabled };
            fresh.Click += (_, _) => _panel?.StartFreshChat();
            MoreMenu.Items.Add(fresh);
        }
        var language = new MenuFlyoutSubItem { Text = Loc.T("Language"), Icon = new FontIcon { Glyph = "\uE774" } };
        AIMenus.FillLanguageMenu(language.Items, _panel.Providers, _model.Settings.SummaryLanguage, _panel.TranscriptLanguage);
        MoreMenu.Items.Add(language);
        if (chat)
        {
            var history = new ToggleMenuFlyoutItem
            {
                Text = Loc.T("History"),
                Icon = new FontIcon { Glyph = "\uE81C" },
                IsChecked = HistoryPanel.Visibility == Visibility.Visible,
            };
            history.Click += (_, _) => ShowHistory(history.IsChecked);
            MoreMenu.Items.Add(history);
        }
    }

    /// <summary>
    /// Where the data goes with the tab's provider (macOS <c>dataNotes</c>): off this PC, and how far a CLI agent is
    /// contained. Empty when there is nothing to say (the "i" is then hidden).
    /// </summary>
    private List<(string Glyph, string Text)> DataNotes()
    {
        List<(string, string)> notes = [];
        if (_panel?.Providers.CurrentAIProvider(Purpose) is not { } provider) return notes;
        if (provider.LeavesPC) notes.Add(("", Loc.Format("Data sent to %@ leaves this PC.", provider.Name)));
        if (provider.CliPreset is { } preset && CLIRunner.ContainmentNote(preset) is { } note) notes.Add(("", Loc.T(note)));
        return notes;
    }

    private void BuildDataNotes()
    {
        DataNotesPanel.Children.Clear();
        foreach (var (glyph, text) in DataNotes())
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new FontIcon { Glyph = glyph, Style = (Style)Resources["NoteIconStyle"] });
            var block = new TextBlock { Text = text, Style = (Style)Resources["NoteTextStyle"] };
            Grid.SetColumn(block, 1);
            row.Children.Add(block);
            DataNotesPanel.Children.Add(row);
        }
    }

    // Copy

    /// <summary>
    /// Copy as prompt (macOS <c>copyPrompt</c>, Ctrl+Shift+C), on Summary only (not Catch-up, Chat or Notes): the
    /// transcript as a summary prompt in the picked template's structure, without a question, with the conversation's
    /// notes, read off the UI thread (after any save still queued); kept out of the clipboard history and the cloud
    /// clipboard (macOS: transient, this Mac only). False off Summary or without a transcript.
    /// </summary>
    internal bool CopyPrompt()
    {
        if (_tab != DetailTab.Summary || _model is not { IsClosing: false } model
            || _panel is not { Conversation: { } conversation, Transcript: { } transcript } panel) return false;
        var settings = model.Settings;
        var template = SummaryTemplate.Resolve(panel.TemplateId, panel.UserTemplates);
        _ = CopyPromptAsync(model, panel, conversation, transcript, settings, template);
        return true;
    }

    private async Task CopyPromptAsync(
        AppViewModel model, AIPanelViewModel panel, Conversation conversation, Transcript transcript, AppSettings settings,
        SummaryTemplate template)
    {
        var notes = await model.LoadNotesAsync(conversation.Folder) ?? "";
        // Another conversation meanwhile: its panel copies its own.
        if (!ReferenceEquals(panel, _panel) || model.IsClosing) return;
        var prompt = PromptBuilder.CopyPrompt(
            conversation, transcript, null, settings.SummaryLanguage, settings.SummaryLength, settings.ChatLength,
            template, notes, summaryPrompt: settings.CustomPrompts.Summary.Active);
        CopyText(prompt, Loc.T("Copied — paste into any chat"), transient: true);
    }

    private void CopyText(string text, string toast, bool transient = false)
    {
        var package = new DataPackage();
        package.SetText(text);
        try
        {
            if (transient) Clipboard.SetContentWithOptions(package, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false });
            else Clipboard.SetContent(package);
        }
        catch (Exception e)
        {
            AppLog.Warning("ai", $"could not copy: {e.GetType().Name}");
            return;
        }
        ShowToast(toast);
    }

    /// <summary>Shows <paramref name="text"/> for 2 s; a newer one replaces it and gets its own 2 s.</summary>
    private void ShowToast(string text)
    {
        ToastText.Text = text;
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // Links

    private MarkdownLinks Links() => new(Seek: seconds => _seek?.Invoke(seconds), OpenUrl: url => _ = OpenUrlAsync(url));

    /// <summary>
    /// A web link from model output opens in the browser once the dialog showing its destination is confirmed (macOS
    /// <c>WebLinkConfirmation</c>); only http(s), checked again here.
    /// </summary>
    private async Task OpenUrlAsync(Uri url)
    {
        if (_model?.Confirm is not { } confirm || url.Scheme is not ("http" or "https")) return;
        var host = url.IdnHost is { Length: > 0 } name ? name : Loc.T("this link");
        if (!await confirm(Loc.Format("Open %@?", host), url.AbsoluteUri, Loc.T("Open"))) return;
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(url);
        }
        catch (Exception e)
        {
            AppLog.Warning("ai", $"could not open a link: {e.GetType().Name}");
        }
    }

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
}
