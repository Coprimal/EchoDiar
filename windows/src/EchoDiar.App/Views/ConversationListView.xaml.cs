using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using EchoDiar.App.Services;
using EchoDiar.App.ViewModels;
using EchoDiar.Core;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Model;
using EchoDiar.Core.Models;
using EchoDiar.Transcribe;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using VirtualKey = Windows.System.VirtualKey;
using UISettings = Windows.UI.ViewManagement.UISettings;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.UI.Core;
using OrganizePart = EchoDiar.AI.OrganizePart;

namespace EchoDiar.App.Views;

/// <summary>
/// What the one library list shows (macOS <c>AppModel.SidebarTab</c>, the list tabs): the cards by date, or the folders
/// over the unfiled cards. Mirrors <see cref="AppViewModel.SidebarTab"/>, set by <see cref="MainWindow"/>; the view model
/// already cuts the unfiled pages from the tab.
/// </summary>
public enum LibraryListMode { Conversations, Folders }

/// <summary>
/// The library (macOS ConversationListView.swift and MainView.swift libraryPane), in the sidebar's card under its header
/// (<see cref="MainWindow"/>, which has the search box): the current page's conversation cards under section headers
/// (Today, Previous 3 days, Last 7 days, Last 30 days, Older), filtered by the search, with the model download banner
/// (MVP) and the page bar under the cards while there is more than one page. While recording, the recording's card
/// sits above them on every page and with a search, outside the pages and
/// their count, and the recording's own entry is left out. Ctrl-click and Shift-click select cards (from the open
/// entry in the sidebar, as in Mail); the selection bar then shows above the
/// list, which moves down, with Delete and Cancel (Esc, the window's: <see cref="MainWindow"/>). Delete deletes the selection (the
/// window's key too), else the focused card, else the open conversation (the window's key); when the open conversation goes,
/// the next card opens. The ListView itself never selects: the cards draw the open conversation and the selection. The
/// window's ↑/↓ open the previous or next card (<see cref="Move"/>), before the ListView moves the focus itself. Audio
/// files being imported have their cards above the conversations', on every page; mp3, m4a, wav and aiff files dropped on the
/// list are imported (<see cref="AppViewModel.ImportAudioAsync"/>). On the Folders tab (<see cref="ListMode"/>) the
/// folder section (<see cref="FoldersListView"/>) and the expanded folders' cards come first, then "No Folder" over the
/// page's unfiled cards; the selection, Shift-click and ↑/↓ follow that order.
/// </summary>
public sealed partial class ConversationListView : UserControl
{
    private readonly AppViewModel _model;

    /// <summary>
    /// Section headers and cards, in list order, each in its own ListViewItem (so a card is never moved between item
    /// containers). Cards are kept by id and headers by section, so updates keep them. Each is kept with its content, never
    /// read back from the item: WinUI clears a list item's Content when it clears it as the container of another item
    /// (Selector.ClearContainerForItemOverride, for a recycled item whose link to itself was already undone), so it is
    /// put back when that happened.
    /// </summary>
    private readonly ObservableCollection<ListViewItem> _items = [];

    /// <summary>
    /// The cards by <see cref="CardKey"/>: the conversation's id among the dated cards, the row's
    /// <see cref="LibraryFolderRow.Key"/> ("place/id") in an expanded folder or smart folder, as a meeting listed in
    /// several places has one card per place.
    /// </summary>
    private readonly Dictionary<string, (ListViewItem Item, ConversationCard Card)> _cards = [];
    private readonly Dictionary<LibraryBucket, (ListViewItem Item, TextBlock Text)> _headers = [];
    private readonly Dictionary<Guid, (ListViewItem Item, AudioImportCard Card)> _importCards = [];

    private readonly ListSelection _selection = new();
    /// <summary>Whether the selection bar shows, or is sliding in (<see cref="SlideSelectionBar"/>).</summary>
    private bool _selectionBarShown;
    private Storyboard? _selectionBarSlide;
    private static readonly UISettings UISettings = new();
    private readonly RecordingCard _card;

    /// <summary>
    /// The listed conversations, in list order (macOS <c>listed</c>): the expanded folders' cards first on the Folders
    /// tab, then the page's; a meeting listed in several places once, where it shows first. The selection, Shift-click,
    /// ↑/↓ and the neighbour of a delete follow it.
    /// </summary>
    private IReadOnlyList<Conversation> _shown = [];

    /// <summary>Every listed card's key and conversation, in list order (a meeting once per place).</summary>
    private List<(string Key, Conversation Conversation)> _shownCards = [];

    /// <summary>The Folders tab's folder section, at the top of the list in <see cref="LibraryListMode.Folders"/>.</summary>
    private readonly FoldersListView _folders;

    /// <summary>The Folders tab's "No Folder" over the unfiled cards; made when first shown.</summary>
    private (ListViewItem Item, TextBlock Text)? _noFolderHeader;

    /// <summary>"New Folder…" on the empty area below the list (the list's own menu), on the Folders tab only.</summary>
    private readonly MenuFlyout _emptyAreaMenu;

    /// <summary>The recording state the rows were last listed for.</summary>
    private bool _listedWhileRecording;

    /// <summary>The page (clamped) the rows were last listed for: another one clears the selection and scrolls to the top.</summary>
    private int _listedPage;

    /// <summary>The tab the rows were last listed for: another one starts as another page does, at the open card.</summary>
    private LibraryListMode _listedMode;

    /// <summary>The sidebar's selected card: the shown conversation.</summary>
    private Guid? _selectedId;

    /// <summary>The ids of the banner's models, in the order of their names in <see cref="ModelPicker"/>.</summary>
    private List<string> _pickerIds = [];

    /// <summary>Clears <see cref="AppViewModel.OrganizeNotice"/> 6 s after it was set (macOS NoticeLine's task).</summary>
    private readonly DispatcherQueueTimer _noticeTimer;

    public ConversationListView(AppViewModel model)
    {
        _model = model;
        InitializeComponent();
        _folders = new FoldersListView(model);
        _emptyAreaMenu = NewFolderMenu();
        ConversationList.ItemsSource = _items;
        // The rows' ListViewItem padding, so the card lines up with them.
        _card = new RecordingCard(model) { Margin = new Thickness(16, 0, 12, 0), Visibility = Visibility.Collapsed };
        ConversationList.Header = _card;
        SelectionDeleteMenu.Opening += (_, _) => UpdateSelectionDeleteMenu();
        SelectionDeleteAudioItem.Click += (_, _) => _ = DeleteSelectionAsync(DeletePart.Audio);
        SelectionDeleteVideoItem.Click += (_, _) => _ = DeleteSelectionAsync(DeletePart.Video);
        SelectionDeleteConversationsItem.Click += (_, _) => _ = DeleteSelectionAsync(DeletePart.Conversation);
        SelectionCancelButton.Click += (_, _) => ClearSelection();
        SelectionOrganizeMenu.Opening += (_, _) => FillSelectionOrganizeMenu();
        _noticeTimer = DispatcherQueue.CreateTimer();
        _noticeTimer.Interval = TimeSpan.FromSeconds(6);
        _noticeTimer.IsRepeating = false;
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer.Stop();
            _model.OrganizeNotice = null;
        };
        PreviousPageButton.Click += (_, _) => StepPage(-1);
        NextPageButton.Click += (_, _) => StepPage(1);
        DropArea.DragOver += OnDragOver;
        DropArea.DragLeave += (_, _) => DropHighlight.Visibility = Visibility.Collapsed;
        DropArea.Drop += OnDrop;
        // Also the keys a focused item or the list already handled (Space, Enter).
        AddHandler(KeyDownEvent, new KeyEventHandler(OnKeyDown), handledEventsToo: true);
        Loaded += (_, _) =>
        {
            StartupTrace.Write("library view Loaded");
            _model.PropertyChanged += OnModelChanged;
            UpdateRows();
            UpdateBanner();
            UpdateNotice();
        };
        Unloaded += (_, _) => _model.PropertyChanged -= OnModelChanged;
    }

    /// <summary>
    /// The window's delete flow (<see cref="TitleBarToolbar.DeleteAsync"/>: eligibility, the confirmation, the delete,
    /// the conversation that opens in place of the open one when it goes); true when something was deleted.
    /// </summary>
    internal Func<IReadOnlyList<Conversation>, DeletePart, Guid?, Task<bool>>? Delete { get; set; }

    /// <summary>
    /// The window's dialog queue (<see cref="TitleBarToolbar.ShowDialogAsync"/>: one <see cref="ContentDialog"/> at a
    /// time), for the list's own dialogs (names, confirmations); never <see cref="ContentDialog.ShowAsync"/> directly.
    /// </summary>
    internal Func<ContentDialog, Task<bool>>? ShowDialog
    {
        get => _folders.ShowDialog;
        set => _folders.ShowDialog = value;
    }

    /// <summary>
    /// The list tab it shows, the sidebar's <see cref="AppViewModel.SidebarTab"/> (Conversations or Folders); set before
    /// the view model raises the new tab's <see cref="AppViewModel.LibraryPage"/>, which lists the rows again.
    /// </summary>
    internal LibraryListMode ListMode { get; set; }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.Conversations):
            case nameof(AppViewModel.SearchResults):
            case nameof(AppViewModel.LibraryPage):
            case nameof(AppViewModel.TranscriptionProgress):
            case nameof(AppViewModel.TranscriptionErrors):
            case nameof(AppViewModel.AudioImports):
                UpdateRows();
                break;
            case nameof(AppViewModel.AIJobs):
                // A job's start, first text and end: only the cards' activity changes, never the rows.
                UpdateCards();
                break;
            case nameof(AppViewModel.RecordingSnapshot):
                // At 15 Hz while recording: only the start and the end change the list.
                if (_model.IsRecording != _listedWhileRecording) UpdateRows();
                break;
            case nameof(AppViewModel.InstalledModelIds):
            // The cloud providers or their keys.
            case nameof(AppViewModel.CloudEngineConfigs):
            case nameof(AppViewModel.Settings):
            case nameof(AppViewModel.Downloads):
            case nameof(AppViewModel.DownloadErrors):
                UpdateBanner();
                break;
            case nameof(AppViewModel.OrganizeNotice):
                UpdateNotice();
                break;
        }
    }

    /// <summary>
    /// The current page of the search results by section; moves, adds and removes only the items that changed, so the
    /// list keeps its scroll position, and updates every card in place. Another page starts at the top, without a
    /// selection; so does another tab (macOS lists it anew), at the open card. Then the empty state, the page bar, and
    /// the selection without the cards that left.
    /// </summary>
    private void UpdateRows()
    {
        var recording = _model.IsRecording;
        _listedWhileRecording = recording;
        _card.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        // The recording's own entry is left out (AppViewModel.Listed): its card is the recording card.
        var page = _model.CurrentLibraryPage();
        var sections = page.Sections;
        var modeChanged = ListMode != _listedMode;
        _listedMode = ListMode;
        // Another tab lists other rows, even on the same page number.
        var pageChanged = page.Page != _listedPage || modeChanged;
        _listedPage = page.Page;

        var wanted = new List<ListViewItem>();
        // Audio being imported, newest first, below the recording: they list as the newest once imported.
        foreach (var import in _model.AudioImports.Reverse())
        {
            if (!_importCards.TryGetValue(import.Id, out var row))
            {
                var card = new AudioImportCard(_model, import);
                row = (new ListViewItem
                {
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    MinHeight = 0,
                    Content = card,
                }, card);
                _importCards[import.Id] = row;
            }
            wanted.Add(row.Item);
        }
        var shownCards = new List<(string Key, Conversation Conversation)>();
        // The Folders tab (macOS ConversationListView with `folders`): the folder section, then "No Folder" over the
        // unfiled meetings when the page has some.
        var tree = ListMode == LibraryListMode.Folders ? page.Folders : null;
        if (tree is not null)
        {
            _folders.AppendItems(tree, wanted,
                row => CardItem(row.Key, row.Conversation!, row.Depth * FoldersListView.FolderIndent, shownCards));
            if (sections.Count > 0) wanted.Add(NoFolderHeader());
        }
        ConversationList.ContextFlyout = tree is null ? null : _emptyAreaMenu;
        foreach (var section in sections)
        {
            wanted.Add(Header(section.Bucket));
            foreach (var conversation in section.Conversations)
            {
                wanted.Add(CardItem(CardKey(conversation.Id), conversation, 0, shownCards));
            }
        }
        _shownCards = shownCards;
        var seen = new HashSet<Guid>();
        var shown = shownCards.Select(c => c.Conversation).Where(c => seen.Add(c.Id)).ToList();
        _shown = shown;
        Sync(wanted);
        // A tab switch keeps the route, so ShowAsSidebar does not run: the open card comes into view here (macOS shows
        // it as the new tab's list appears), unless it is listed in several places.
        (ListViewItem Item, ConversationCard Card)? openCard = modeChanged && _selectedId is { } selected && FirstCard(selected) is { Row: { } selectedRow, Places: 1 }
            ? selectedRow
            : null;
        // At once, not enqueued: a conversation opened from outside the list changes the page first, then the window
        // scrolls its card into view (ShowAsSidebar). Not before scrolling to the open card: on Linux the scroller's
        // offset 0 lands after it.
        if (pageChanged && openCard is null) ScrollToTop();
        // Laid out first, and once more after the realized rows have their heights: scrolled from the old tab's
        // estimates alone, the card stopped a few rows short (Folders to Conversations).
        if (openCard is { } openRow && _selectedId is { } open)
        {
            var openItem = openRow.Item;
            ConversationList.UpdateLayout();
#if HAS_UNO
            // LINUX-PERMANENT: Uno's ScrollIntoView ignores a card that is not realized yet (one far down the list never
            // is): the list first scrolls to its estimated place, by its index, so the retry below finds it realized.
            if (openItem.ActualHeight == 0 && Scroller(ConversationList) is { } scroller
                && ConversationList.Items.IndexOf(openItem) is var index and >= 0)
            {
                var estimate = scroller.ExtentHeight * index / ConversationList.Items.Count - scroller.ViewportHeight / 2;
                scroller.ChangeView(null, Math.Max(0, estimate), null, disableAnimation: true);
            }
#endif
            ConversationList.ScrollIntoView(openItem);
            var mode = ListMode;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                // Not after another conversation was opened or another tab picked meanwhile.
                if (_selectedId == open && ListMode == mode && ConversationList.Items.Contains(openItem))
                {
                    ConversationList.ScrollIntoView(openItem);
                }
            });
        }

        // Cards of deleted conversations, and those of folders no longer expanded (made again when listed); headers of
        // sections no longer listed.
        var ids = _model.Conversations.Select(c => c.Id).ToHashSet();
        var listedKeys = shownCards.Select(c => c.Key).ToHashSet();
        foreach (var key in _cards.Where(c => !ids.Contains(c.Value.Card.Conversation.Id) || (IsPlaceKey(c.Key) && !listedKeys.Contains(c.Key)))
                     .Select(c => c.Key).ToList())
        {
            _cards.Remove(key);
        }
        var buckets = sections.Select(s => s.Bucket).ToHashSet();
        foreach (var bucket in _headers.Keys.Where(bucket => !buckets.Contains(bucket)).ToList()) _headers.Remove(bucket);
        var imports = _model.AudioImports.Select(i => i.Id).ToHashSet();
        foreach (var id in _importCards.Keys.Where(id => !imports.Contains(id)).ToList()) _importCards.Remove(id);

        // Cards that left the list (search filter, deletion) are not selected; nor any on another page.
        if (pageChanged) _selection.Clear();
        else _selection.Prune(shown.Select(c => c.Id).ToList());
        UpdateCards();
        UpdateEmptyState(page);
        UpdatePageBar(page);
        StartupTrace.Write($"library rows updated ({shown.Count} rows)");
    }

    /// <summary>
    /// The card's list item for <paramref name="key"/> (<see cref="_cards"/>), made the first time: the same card, clicks
    /// and selection among the dated cards and in a folder. <paramref name="indent"/>: its folder's depth, in a folder.
    /// Adds it to <paramref name="shownCards"/>.
    /// </summary>
    private ListViewItem CardItem(string key, Conversation conversation, double indent, List<(string Key, Conversation Conversation)> shownCards)
    {
        if (!_cards.TryGetValue(key, out var row))
        {
            var card = new ConversationCard(_model, this, conversation);
            row = (new ListViewItem
            {
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 0,
                Content = card,
                // Shift+F10 and the menu key on the focused item: the card's menu, never the list's (Folders tab).
                ContextFlyout = card.Menu,
            }, card);
            _cards[key] = row;
        }
        if (row.Card.Margin.Left != indent) row.Card.Margin = new Thickness(indent, 0, 0, 0);
        shownCards.Add((key, conversation));
        return row.Item;
    }

    /// <summary>A dated card's key in <see cref="_cards"/>: its conversation's id.</summary>
    private static string CardKey(Guid id) => id.ToString();

    /// <summary>A card's key in an expanded folder or smart folder (<see cref="LibraryFolderRow.Key"/>, "place/id").</summary>
    private static bool IsPlaceKey(string key) => key.Contains('/');

    /// <summary>
    /// The conversation's first listed card (in a folder before the dated ones, as <see cref="_shown"/>), and in how many
    /// places it is listed.
    /// </summary>
    private ((ListViewItem Item, ConversationCard Card)? Row, int Places) FirstCard(Guid id)
    {
        (ListViewItem Item, ConversationCard Card)? first = null;
        var places = 0;
        foreach (var (key, conversation) in _shownCards)
        {
            if (conversation.Id != id) continue;
            places++;
            if (first is null && _cards.TryGetValue(key, out var row)) first = row;
        }
        return (first, places);
    }

    /// <summary>
    /// The Folders tab's "No Folder" (macOS FolderGroupHeader with its menu): muted, not focusable, with "New Folder…"
    /// in its menu. Hit-testable, unlike the date headers, for its menu (and a drop target for dragged cards).
    /// </summary>
    private ListViewItem NoFolderHeader()
    {
        if (_noFolderHeader is not { } header)
        {
            var text = new TextBlock { Style = (Style)Resources["FolderGroupHeaderText"], Text = Loc.T("No Folder") };
            var item = new ListViewItem
            {
                IsTabStop = false,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 0,
                Content = text,
                ContextFlyout = NewFolderMenu(),
                AllowDrop = true,
            };
            FoldersListView.Plain(item);
            // Cards dropped here leave their folders (macOS ConversationDrop on FolderGroupHeader).
            _folders.AcceptDrops(item, null);
            AutomationProperties.SetHeadingLevel(item, AutomationHeadingLevel.Level2);
            header = (item, text);
            _noFolderHeader = header;
        }
        if (!ReferenceEquals(header.Item.Content, header.Text)) header.Item.Content = header.Text;
        return header.Item;
    }

    /// <summary>A menu with "New Folder…", which asks for a name and creates a top-level folder.</summary>
    private MenuFlyout NewFolderMenu()
    {
        var item = new MenuFlyoutItem { Text = Loc.T("New Folder…") };
        item.Click += (_, _) => _ = _folders.NewFolderAsync(XamlRoot);
        var menu = new MenuFlyout();
        menu.Items.Add(item);
        return menu;
    }

    /// <summary>The list's own scroller at the top, with the recording's card (the list's header).</summary>
    private void ScrollToTop()
    {
        if (Scroller(ConversationList) is { } scroller) scroller.ChangeView(null, 0, null, disableAnimation: true);
    }

    /// <summary>The first ScrollViewer under <paramref name="parent"/>; none before the list's template is applied.</summary>
    private static ScrollViewer? Scroller(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer scroller) return scroller;
            if (Scroller(child) is { } found) return found;
        }
        return null;
    }

    /// <summary>
    /// macOS pageBar: "1–100 of 742" with the arrows, disabled at the first and the last page; hidden with one page.
    /// </summary>
    private void UpdatePageBar(LibraryPageContent page)
    {
        var paged = page.PageCount > 1;
        PageBar.Visibility = paged ? Visibility.Visible : Visibility.Collapsed;
        if (!paged) return;
        PreviousPageButton.IsEnabled = page.Page > 0;
        NextPageButton.IsEnabled = page.Page < page.PageCount - 1;
        RecordingCard.SetText(PageText, Loc.Format("%lld–%lld of %lld", page.Start + 1, page.Start + page.Count, page.Total));
    }

    /// <summary>The page bar's arrows: from the shown page, as the stored one may be past the last.</summary>
    private void StepPage(int delta) => _model.LibraryPage = _model.CurrentLibraryPage().Page + delta;

    /// <summary>Makes <see cref="_items"/> equal to <paramref name="wanted"/> (same instances, same order) with few changes.</summary>
    private void Sync(List<ListViewItem> wanted)
    {
        var keep = new HashSet<ListViewItem>(wanted, ReferenceEqualityComparer.Instance);
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(_items[i])) _items.RemoveAt(i);
        }
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < _items.Count && ReferenceEquals(_items[i], wanted[i])) continue;
            var from = -1;
            for (var j = i + 1; j < _items.Count; j++)
            {
                if (ReferenceEquals(_items[j], wanted[i]))
                {
                    from = j;
                    break;
                }
            }
            if (from >= 0) _items.Move(from, i);
            else _items.Insert(i, wanted[i]);
        }
    }

    /// <summary>The section's title, as muted left-aligned text; not focusable.</summary>
    private ListViewItem Header(LibraryBucket bucket)
    {
        if (!_headers.TryGetValue(bucket, out var header))
        {
            var text = new TextBlock { Style = (Style)Resources["DayHeaderText"] };
            header = (new ListViewItem
            {
                IsTabStop = false,
                IsHitTestVisible = false,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 0,
                Content = text,
            }, text);
            AutomationProperties.SetHeadingLevel(header.Item, AutomationHeadingLevel.Level2);
            _headers[bucket] = header;
        }
        if (!ReferenceEquals(header.Item.Content, header.Text)) header.Item.Content = header.Text;
        RecordingCard.SetText(header.Text, BucketTitle(bucket));
        return header.Item;
    }

    private static string BucketTitle(LibraryBucket bucket) => bucket switch
    {
        LibraryBucket.Today => Loc.T("Today"),
        LibraryBucket.Previous3Days => Loc.T("Previous 3 days"),
        LibraryBucket.Last7Days => Loc.T("Last 7 days"),
        LibraryBucket.Last30Days => Loc.T("Last 30 days"),
        _ => Loc.T("Older"),
    };

    /// <summary>macOS .long without a time: "October 22, 2026"; Windows' long date also names the weekday.</summary>
    internal static string LongDate(DateTime day)
    {
        var pattern = CultureInfo.CurrentCulture.DateTimeFormat.LongDatePattern;
        foreach (var weekday in new[] { "dddd, ", "dddd ", ", dddd", " dddd", "dddd" }) pattern = pattern.Replace(weekday, "");
        return day.ToString(pattern.Trim(), CultureInfo.CurrentCulture);
    }

    /// <summary>
    /// macOS libraryPane (<see cref="AppViewModel.LibraryEmptyText"/>): the recording's card alone while recording with
    /// nothing listed yet and nothing searched or filtered; "No conversations yet" for an empty library; "No
    /// conversations match" for a search without results, "No conversations match the filter." for a filter without.
    /// </summary>
    private void UpdateEmptyState(LibraryPageContent page)
    {
        var text = _model.LibraryEmptyText(page);
        EmptyText.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        if (text is not null) RecordingCard.SetText(EmptyText, text);
    }

    /// <summary>
    /// The sidebar beside the detail, with <paramref name="selectedId"/> (the shown conversation) selected and
    /// scrolled into view. Another shown conversation ends the selection.
    /// </summary>
    public void ShowAsSidebar(Guid? selectedId)
    {
        if (selectedId != _selectedId) _selection.Clear();
        _selectedId = selectedId;
        _card.Selected = _model.Route.Kind == RouteKind.Recording;
        UpdateCards();
        // Not a meeting listed in several places (a folder and a smart folder): a click on one of them does not scroll to
        // another (macOS scrollID onlyPlace).
        if (selectedId is { } id && FirstCard(id) is { Row: { } row, Places: 1 }) ConversationList.ScrollIntoView(row.Item);
        else if (selectedId is { } importId && _importCards.TryGetValue(importId, out var import)) ConversationList.ScrollIntoView(import.Item);
    }

    // Selection

    /// <summary>
    /// Each card's state: selected as the open entry, or as part of the selection. A card WinUI
    /// took out of its item is put back first (see <see cref="_items"/>).
    /// </summary>
    private void UpdateCards()
    {
        foreach (var (key, conversation) in _shownCards)
        {
            if (!_cards.TryGetValue(key, out var row)) continue;
            if (!ReferenceEquals(row.Item.Content, row.Card)) row.Item.Content = row.Card;
            var selected = _selection.IsEmpty ? conversation.Id == _selectedId : _selection.Ids.Contains(conversation.Id);
            row.Card.Update(conversation, selected);
        }
        foreach (var import in _model.AudioImports)
        {
            if (!_importCards.TryGetValue(import.Id, out var row)) continue;
            if (!ReferenceEquals(row.Item.Content, row.Card)) row.Item.Content = row.Card;
            row.Card.Update(import, _selection.IsEmpty && import.Id == _selectedId);
        }
        UpdateSelectionBar();
    }

    /// <summary>A plain click (or Enter), or its AI or Summary button with their <paramref name="tab"/>: opens the card and ends the selection.</summary>
    internal void Open(ConversationCard card, DetailTab? tab = null)
    {
        StartupTrace.Write($"card open {card.Conversation.Id} (click, Enter or its AI/Summary button)");
        ClearSelection();
        if (tab is { } shown) _model.Open(card.Conversation.Id, shown);
        else _model.Open(card.Conversation.Id);
    }

    /// <summary>Ctrl-click toggles the card, Shift-click (<paramref name="extend"/>) adds the span from the anchor.</summary>
    internal void Select(ConversationCard card, bool extend)
    {
        // The sidebar's open entry is where the selection starts.
        if (_selection.IsEmpty && _selectedId is { } open && _shown.Any(c => c.Id == open)) _selection.Toggle(open);
        var id = card.Conversation.Id;
        if (extend) _selection.Extend(id, _shown.Select(c => c.Id).ToList());
        else _selection.Toggle(id);
        UpdateCards();
    }

    /// <summary>A card's drag ended (dropped or cancelled): no folder row stays highlighted.</summary>
    internal void DragEnded() => _folders.ClearDropHighlights();

    /// <summary>
    /// The meetings a drag of <paramref name="id"/>'s card carries (macOS <c>dragIDs</c>), read as the drag starts: the
    /// selection in list order when the card is in it (not merely the open card), else that card alone.
    /// </summary>
    internal IReadOnlyList<Guid> DragIds(Guid id) =>
        _selection.Ids.Contains(id) ? SelectedConversations().Select(c => c.Id).ToList() : [id];

    /// <summary>Deletes the selection, asking first: the Delete key (<see cref="MainWindow"/>, wherever the focus is).</summary>
    internal void DeleteSelection() => _ = DeleteFromKeyboardAsync(SelectedConversations(), selection: true);

    /// <summary>
    /// The window's Delete with no card selected, the focus neither in the cards, nor in a text field or another list: the
    /// open conversation, asking first. False when none is open or it cannot be deleted now (the key goes on).
    /// </summary>
    internal bool DeleteOpen()
    {
        // An open import placeholder: cancelled, or its failed card removed (macOS).
        if (_model.Route is { Kind: RouteKind.Conversation, ConversationId: { } openId } && _model.FindAudioImport(openId) is { } import)
        {
            if (import.State == AudioImportState.Imported) return false;
            _model.RemoveAudioImport(openId);
            return true;
        }
        if (_model.Route is not { Kind: RouteKind.Conversation, ConversationId: { } id }
            || _model.Conversations.FirstOrDefault(c => c.Id == id) is not { } conversation
            || !_model.CanDelete(conversation))
        {
            return false;
        }
        _ = DeleteFromKeyboardAsync([conversation], selection: false);
        return true;
    }

    /// <summary>
    /// A delete from the keyboard (macOS <c>deleteFromKeyboard</c>): when the open conversation goes, the next card that
    /// is not deleted opens in its place on the same tab and takes the focus, else the nearest one before it. Picked
    /// before the delete, which opens it instead of going back to the list, so the list never shows in between.
    /// </summary>
    private async Task DeleteFromKeyboardAsync(IReadOnlyList<Conversation> conversations, bool selection)
    {
        var deleting = conversations.Where(_model.CanDelete).Select(c => c.Id).ToHashSet();
        var next = _model.Route.ConversationId is { } open && deleting.Contains(open) ? Neighbour(open, deleting) : null;
        if (!await DeleteAsync(conversations, DeletePart.Conversation, next)) return;
        if (selection) ClearSelection();
        // The open conversation went and its neighbour opened; a job may have kept it, or the page changed.
        if (next is { } id && _model.Route.ConversationId == id) FocusCard(id);
    }

    /// <summary>The first card after <paramref name="id"/> in list order that is not being deleted, else the nearest one before it.</summary>
    private Guid? Neighbour(Guid id, HashSet<Guid> deleting)
    {
        var ids = _shown.Select(c => c.Id).ToList();
        var index = ids.IndexOf(id);
        if (index < 0) return null;
        for (var i = index + 1; i < ids.Count; i++)
        {
            if (!deleting.Contains(ids[i])) return ids[i];
        }
        for (var i = index - 1; i >= 0; i--)
        {
            if (!deleting.Contains(ids[i])) return ids[i];
        }
        return null;
    }

    /// <summary>
    /// The window's ↑/↓ (<paramref name="delta"/> -1 or 1) with no card selected: the previous or next entry of the
    /// current page (the recording's card first while recording), opened as a click on its card opens it; the first or
    /// the last when none of them is open. Stops at the page's ends: ↑/↓ never change the page. False while cards are
    /// selected (the key goes on).
    /// </summary>
    internal bool Move(int delta)
    {
        if (!_selection.IsEmpty) return false;
        // Null: the recording's card.
        var entries = new List<Guid?>();
        if (_model.IsRecording) entries.Add(null);
        foreach (var conversation in _shown) entries.Add(conversation.Id);
        var route = _model.Route;
        var current = route.Kind == RouteKind.Recording ? entries.IndexOf(null)
            : route.ConversationId is { } open ? entries.IndexOf(open)
            : -1;
        var target = current >= 0 ? current + delta : delta > 0 ? 0 : entries.Count - 1;
        if (target < 0 || target >= entries.Count) return true;
        if (entries[target] is { } id)
        {
            OpenAndFocus(id);
            return true;
        }
        // As a click on the recording's card; its card is the list's header.
        _model.ShowRecording();
        _card.StartBringIntoView();
        _card.Focus(FocusState.Programmatic);
        return true;
    }

    /// <summary>Opens the card as a click does, and gives it the focus (its first card).</summary>
    private void OpenAndFocus(Guid id)
    {
        if (FirstCard(id).Row is not { } row) return;
        Open(row.Card);
        FocusCard(id);
    }

    /// <summary>
    /// Scrolls the card into view and gives its item the focus. The items are their own containers: one scrolled far away
    /// is realized by the next layout. WinUI can report a programmatic focus as the last input's (Keyboard after ↑/↓ or
    /// Delete), so Space plays the opened conversation, as on macOS, because its card is the open one
    /// (<see cref="IsOpenCard"/>), not because of its focus state; Enter and Delete still act on it.
    /// </summary>
    private void FocusCard(Guid id)
    {
        if (FirstCard(id).Row is not { } row) return;
        var item = row.Item;
        ConversationList.ScrollIntoView(item);
        ConversationList.UpdateLayout();
        if (!item.Focus(FocusState.Programmatic))
        {
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => item.Focus(FocusState.Programmatic));
        }
    }

    /// <summary>Ends the selection: the bar's Cancel, and Esc (<see cref="MainWindow"/>, wherever the focus is).</summary>
    internal void ClearSelection()
    {
        if (_selection.IsEmpty) return;
        _selection.Clear();
        UpdateCards();
    }

    /// <summary>The selected conversations, in list order.</summary>
    private List<Conversation> SelectedConversations() => _shown.Where(c => _selection.Ids.Contains(c.Id)).ToList();

    /// <summary>macOS SelectionBar: the count, Delete (disabled when none can be deleted now) and Cancel.</summary>
    private void UpdateSelectionBar()
    {
        if (!_selection.IsEmpty)
        {
            var selected = SelectedConversations();
            RecordingCard.SetText(SelectionCountText, Loc.Format("%lld selected", selected.Count));
            SelectionDeleteButton.IsEnabled = selected.Any(_model.CanDelete);
        }
        SlideSelectionBar(!_selection.IsEmpty);
    }

    /// <summary>
    /// Shows or hides the selection bar (macOS <c>.move(edge: .top)</c>): the host's height goes from where it is now to
    /// the bar's, or to 0, with the bar at its bottom, so the bar slides down from under the header's line, and back up,
    /// as the list moves to make room. At once when Windows animations are off. Only when it changes, so a refresh or
    /// another Ctrl-click does not replay it; a slide going on stops, from where it was.
    /// </summary>
    private void SlideSelectionBar(bool shown)
    {
        if (shown == _selectionBarShown) return;
        _selectionBarShown = shown;
        var from = SelectionBarHost.Visibility == Visibility.Visible ? SelectionBarHost.ActualHeight : 0;
        _selectionBarSlide?.Stop();
        _selectionBarSlide = null;
        SelectionBarHost.Visibility = Visibility.Visible;
        if (!UISettings.AnimationsEnabled)
        {
            SelectionBarHost.Height = double.NaN;
            if (!shown) SelectionBarHost.Visibility = Visibility.Collapsed;
            return;
        }
        SelectionBar.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        SelectionBarHost.Height = from;
        var animation = new DoubleAnimation
        {
            From = from,
            To = shown ? SelectionBar.DesiredSize.Height : 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(250)),
            EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 6 },
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(animation, SelectionBarHost);
        Storyboard.SetTargetProperty(animation, "Height");
        var slide = new Storyboard();
        slide.Children.Add(animation);
        slide.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_selectionBarSlide, slide)) return;
            _selectionBarSlide = null;
            // The bar's own height from now on (a new text size, …).
            SelectionBarHost.Height = double.NaN;
            slide.Stop();
            if (!shown) SelectionBarHost.Visibility = Visibility.Collapsed;
        };
        _selectionBarSlide = slide;
        slide.Begin();
    }

    /// <summary>The audio only, the video (each when one that can be deleted has it) or the conversations; "…" when asked first.</summary>
    private void UpdateSelectionDeleteMenu()
    {
        var asks = !_model.Settings.DeleteWithoutConfirmation;
        var deletable = SelectedConversations().Where(_model.CanDelete).ToList();
        SelectionDeleteAudioItem.Text = Loc.T(asks ? "Delete audio only…" : "Delete audio only");
        SelectionDeleteAudioItem.IsEnabled = deletable.Any(c => c.HasAudio);
        SelectionDeleteVideoItem.Text = Loc.T(asks ? "Delete video…" : "Delete video");
        SelectionDeleteVideoItem.IsEnabled = deletable.Any(c => c.HasVideo);
        SelectionDeleteConversationsItem.Text = Loc.T(asks ? "Delete conversations…" : "Delete conversations");
        SelectionDeleteConversationsItem.IsEnabled = deletable.Count > 0;
    }

    private async Task DeleteSelectionAsync(DeletePart part)
    {
        if (await DeleteAsync(SelectedConversations(), part)) ClearSelection();
    }

    /// <summary>Through the window's delete flow, which asks first unless "Delete conversations without confirmation" is on.</summary>
    internal Task<bool> DeleteAsync(IReadOnlyList<Conversation> conversations, DeletePart part, Guid? replacement = null) =>
        Delete is { } delete && conversations.Count > 0 ? delete(conversations, part, replacement) : Task.FromResult(false);

    // Organize (macOS OrganizeMenuItems and OrganizeNameSheet)

    /// <summary>The selection bar's Organize menu: the three organize submenus for the selection.</summary>
    private void FillSelectionOrganizeMenu()
    {
        SelectionOrganizeMenu.Items.Clear();
        foreach (var item in OrganizeItems(SelectedConversations(), XamlRoot)) SelectionOrganizeMenu.Items.Add(item);
    }

    /// <summary>
    /// A card's or the selection bar's organize submenus for <paramref name="conversations"/>, made from the current
    /// <see cref="AppViewModel.Organize"/> snapshot when the menu opens (macOS OrganizeMenuItems); new items each time, as
    /// the other dynamic submenus. The ids are taken now, so a selection that changes meanwhile does not matter:
    /// <list type="bullet">
    /// <item>"Organize with AI": Title (off when every meeting has a title the user gave), Tags (off when every meeting has
    /// 5 tags, or when the AI may not create tags and there is none), Folder (off without folders), All. Off without a
    /// transcript. Without an Organize model it still opens, "Choose a model in Settings › Organize." as a disabled first
    /// line (and its help text), every item off.</item>
    /// <item>"Tags": a check per tag, checked when every meeting has it; choosing a checked tag removes it from all, else
    /// gives it to all (skipping those with 5 tags). An unchecked tag is off when every meeting without it has 5 tags.
    /// "New Tag…" last, off when every meeting has 5 tags.</item>
    /// <item>"Move to Folder": the folder paths, "No Folder", "New Folder…".</item>
    /// </list>
    /// </summary>
    internal IReadOnlyList<MenuFlyoutSubItem> OrganizeItems(IReadOnlyList<Conversation> conversations, XamlRoot? root)
    {
        var aiItem = new MenuFlyoutSubItem { Text = Loc.T("Organize with AI") };
        var tagsItem = new MenuFlyoutSubItem { Text = Loc.T("Tags") };
        var folderItem = new MenuFlyoutSubItem { Text = Loc.T("Move to Folder") };
        var ids = conversations.Select(c => c.Id).ToList();
        var organize = _model.Organize;
        var full = ids.Where(id => organize.Tags.TagIDs(id).Count >= LibraryTags.MaxTagsPerConversation).ToHashSet();
        var allFull = full.Count == ids.Count;
        var noProvider = _model.ProvidersModel.OrganizeProvider is null;
        var order = StringComparer.CurrentCultureIgnoreCase;

        // Without a model the submenu still opens, its items disabled (macOS): a disabled item shows no tooltip on
        // Windows, so the reason is its first line, and the help text for screen readers.
        var help = noProvider ? Loc.T("Choose a model in Settings › Organize.") : null;
        if (help is not null)
        {
            aiItem.Items.Add(new MenuFlyoutItem { Text = help, IsEnabled = false });
            aiItem.Items.Add(new MenuFlyoutSeparator());
        }
        aiItem.Items.Add(OrganizeItem(Loc.T("Title"), () => _ = _model.OrganizeWithAIAsync(ids, OrganizePart.Title),
            !noProvider && !conversations.All(c => c.CustomTitle)));
        aiItem.Items.Add(OrganizeItem(Loc.T("Tags"), () => _ = _model.OrganizeWithAIAsync(ids, OrganizePart.Tags),
            !noProvider && !allFull && (_model.Settings.OrganizeCreatesTags || organize.Tags.Tags.Count > 0)));
        aiItem.Items.Add(OrganizeItem(Loc.T("Folder"), () => _ = _model.OrganizeWithAIAsync(ids, OrganizePart.Folder),
            !noProvider && organize.Folders.Folders.Count > 0));
        aiItem.Items.Add(OrganizeItem(Loc.T("All"),
            () => _ = _model.OrganizeWithAIAsync(ids, OrganizePart.Title | OrganizePart.Tags | OrganizePart.Folder),
            !noProvider));
        aiItem.IsEnabled = conversations.Any(c => c.HasTranscript);
        AutomationProperties.SetHelpText(aiItem, help ?? "");

        var tags = organize.Tags.Tags.OrderBy(t => t.Name, order).ToList();
        foreach (var tag in tags)
        {
            var all = ids.All(tag.ConversationIDs.Contains);
            var toggle = new ToggleMenuFlyoutItem
            {
                Text = tag.Name,
                IsChecked = all,
                // Nothing to add: every meeting without it already has 5 tags.
                IsEnabled = all || !ids.All(id => tag.ConversationIDs.Contains(id) || full.Contains(id)),
            };
            var tagId = tag.Id;
            toggle.Click += (_, _) => _ = all ? _model.UnassignTagAsync(tagId, ids) : AssignTagAsync(tagId, ids);
            tagsItem.Items.Add(toggle);
        }
        if (tags.Count > 0) tagsItem.Items.Add(new MenuFlyoutSeparator());
        tagsItem.Items.Add(OrganizeItem(Loc.T("New Tag…"), () => _ = NewTagAsync(ids, root), !allFull));

        var folders = organize.Folders.Folders
            .Select(f => (f.Id, Path: organize.Folders.Path(f.Id)))
            .Where(f => f.Path is not null)
            .OrderBy(f => f.Path, order)
            .ToList();
        foreach (var (folderId, path) in folders)
        {
            folderItem.Items.Add(OrganizeItem(path!, () => _ = _model.MoveConversationsAsync(ids, folderId)));
        }
        if (folders.Count > 0) folderItem.Items.Add(new MenuFlyoutSeparator());
        folderItem.Items.Add(OrganizeItem(Loc.T("No Folder"), () => _ = _model.MoveConversationsAsync(ids, null)));
        folderItem.Items.Add(OrganizeItem(Loc.T("New Folder…"), () => _ = NewFolderAsync(ids, root)));
        return [aiItem, tagsItem, folderItem];
    }

    private static MenuFlyoutItem OrganizeItem(string text, Action click, bool enabled = true)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
        item.Click += (_, _) => click();
        return item;
    }

    /// <summary>
    /// Gives the tag to the meetings; for several, <see cref="AppViewModel.OrganizeNotice"/> says how many were skipped
    /// at 5 tags (the view model says it for one).
    /// </summary>
    private async Task AssignTagAsync(Guid tagId, IReadOnlyList<Guid> ids)
    {
        var skipped = await _model.AssignTagAsync(tagId, ids);
        if (ids.Count > 1 && skipped.Count > 0)
        {
            _model.OrganizeNotice = Loc.Format("Meetings with 5 tags skipped: %lld", skipped.Count);
        }
    }

    /// <summary>
    /// "New Tag…" (macOS OrganizeNameSheet, the texts of Settings › Organize): a name and a description; the new tag goes
    /// to <paramref name="ids"/>, taken when the item was chosen. A name a tag already has keeps the dialog open with the
    /// reason (<see cref="AppViewModel.CreateTagAsync"/> would give that tag's id).
    /// </summary>
    private async Task NewTagAsync(IReadOnlyList<Guid> ids, XamlRoot? root)
    {
        if (root is null || ShowDialog is not { } show) return;
        await TextPromptDialog.ShowAsync(show, root, Loc.T("Add Tag"), name: "", description: "",
            descriptionCaption: Loc.T("Used by AI to choose this tag."),
            nameIsValid: n => LibraryTags.NormalizedName(n) is not null,
            save: async (name, description) =>
            {
                if (_model.Organize.Tags.Tag(name) is not null) return Loc.T("A tag with this name already exists.");
                // Null: not saved (logged).
                if (await _model.CreateTagAsync(name, description) is { } id) await AssignTagAsync(id, ids);
                return null;
            });
    }

    /// <summary>
    /// "New Folder…" of a card or the selection bar: a top-level folder <paramref name="ids"/> (taken when the item was
    /// chosen) move to. A name a top-level folder already has keeps the dialog open with the reason.
    /// </summary>
    private async Task NewFolderAsync(IReadOnlyList<Guid> ids, XamlRoot? root)
    {
        if (root is null || ShowDialog is not { } show) return;
        await TextPromptDialog.ShowAsync(show, root, Loc.T("Add Folder"), name: "",
            nameIsValid: n => LibraryFolders.NormalizedName(n) is not null,
            save: async (name, _) =>
            {
                if (await _model.CreateFolderAsync(name) is not { } id) return Loc.T("A folder with this name already exists here.");
                await _model.MoveConversationsAsync(ids, id);
                return null;
            });
    }

    /// <summary>
    /// The organize notice strip under the selection bar (macOS NoticeLine): shown while
    /// <see cref="AppViewModel.OrganizeNotice"/> is set, which a new notice keeps for another 6 s.
    /// </summary>
    private void UpdateNotice()
    {
        var notice = _model.OrganizeNotice;
        NoticeBar.Visibility = notice is null ? Visibility.Collapsed : Visibility.Visible;
        _noticeTimer.Stop();
        if (notice is null) return;
        RecordingCard.SetText(NoticeText, notice);
        _noticeTimer.Start();
    }

    // Drop

    /// <summary>
    /// Files dragged over the list: copied (imported), with the drop highlight; anything else is refused, dragged cards
    /// too (no highlight): a folder row or "No Folder" takes those first (<see cref="FoldersListView.AcceptDrops"/>).
    /// </summary>
    private void OnDragOver(object sender, DragEventArgs e)
    {
        var files = e.DataView.Contains(StandardDataFormats.StorageItems);
        e.AcceptedOperation = files ? DataPackageOperation.Copy : DataPackageOperation.None;
        DropHighlight.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The dropped mp3, m4a, wav and aiff files are imported; other files and folders are left out.</summary>
    private async void OnDrop(object sender, DragEventArgs e)
    {
        DropHighlight.Visibility = Visibility.Collapsed;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        IReadOnlyList<IStorageItem> items;
        try
        {
            items = await e.DataView.GetStorageItemsAsync();
        }
        catch (Exception error)
        {
            AppLog.Warning("import", $"could not read the dropped files: {error.GetType().Name} 0x{error.HResult:X8}");
            return;
        }
        finally
        {
            deferral.Complete();
        }
        var paths = items.OfType<StorageFile>().Select(f => f.Path).Where(AppViewModel.AcceptsImport).ToList();
        if (paths.Count > 0) _ = _model.ImportAudioAsync(paths);
    }

    // Keys

    /// <summary>
    /// Enter opens the focused card, Space only one reached with the keyboard (a clicked card leaves Space to the
    /// window: <see cref="MainWindow"/> plays); Delete deletes the focused card when no card is selected (the window
    /// deletes a selection), once while held: its repeats never delete the card that opens next. Not from a text field
    /// (the title being renamed) or a button. No Delete on the recording page: the recording's card is the open entry there
    /// (macOS does nothing for Delete on it), and a card that kept the focus is not the one shown. ↑/↓ are the window's
    /// (<see cref="Move"/>).
    /// </summary>
    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        // An import's card: Enter opens it, Delete cancels it or removes its failed card.
        if (e.OriginalSource is ListViewItem { Content: AudioImportCard importCard })
        {
            if (e.Key == VirtualKey.Enter) _model.Open(importCard.Item.Id);
            // A selection of cards is the window's Delete.
            else if (e.Key == VirtualKey.Delete && !e.KeyStatus.WasKeyDown && _selection.IsEmpty) _model.RemoveAudioImport(importCard.Item.Id);
            else return;
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case VirtualKey.Enter:
            // Not the open conversation's card: Space plays it (the window's).
            case VirtualKey.Space when e.OriginalSource is ListViewItem { FocusState: FocusState.Keyboard } && !IsOpenCard(e.OriginalSource):
                if (FocusedCard(e) is not { } card) return;
                e.Handled = true;
                Open(card);
                break;
            case VirtualKey.Delete:
                if (e.KeyStatus.WasKeyDown || !_selection.IsEmpty || _model.Route.Kind == RouteKind.Recording
                    || FocusedCard(e) is not { } focused)
                {
                    return;
                }
                e.Handled = true;
                _ = DeleteFromKeyboardAsync([focused.Conversation], selection: false);
                break;
        }
    }

    /// <summary>
    /// The element is the list item of the open conversation's card (one opened with ↑/↓, a delete or a click): Space
    /// plays it instead of opening it again (<see cref="MainWindow"/>'s TakesSpace).
    /// </summary>
    internal bool IsOpenCard(object? element) =>
        element is ListViewItem { Content: ConversationCard card } && _model.Route.Kind == RouteKind.Conversation
        && card.Conversation.Id == _model.Route.ConversationId;

    /// <summary>Cards are selected: the window's Esc ends the selection instead of going back (macOS <c>listSelectionActive</c>).</summary>
    internal bool HasSelection => !_selection.IsEmpty;

    /// <summary>The card whose list item has the keyboard focus (the key came from it).</summary>
    private static ConversationCard? FocusedCard(KeyRoutedEventArgs e) =>
        e.OriginalSource is ListViewItem { Content: ConversationCard card } ? card : null;

    internal static bool IsKeyDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    /// <summary>
    /// The models still missing: speech models until one is installed or a configured cloud engine is the default, then
    /// speaker models while "Tell speakers apart" is on and nothing can tell them apart.
    /// </summary>
    private void UpdateBanner()
    {
        var needsSpeech = !_model.HasTranscriptionModel;
        var visible = needsSpeech || _model.NeedsDiarizer;
        ModelBanner.IsOpen = visible;
        ModelBanner.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;

        // Windows-only texts (Strings/Windows.xcstrings).
        ModelBanner.Title = Loc.T(needsSpeech ? "Download a transcription model" : "Download a speaker model");
        ModelBanner.Message = Loc.T(needsSpeech
            ? "Recordings are transcribed on this PC. Pick a speech recognition model to download."
            : "\"Tell speakers apart\" is on. Download a model to tell the other speakers apart.");
        var entries = (needsSpeech ? ModelCatalog.Asr : ModelCatalog.Diarization)
            .Where(e => !_model.InstalledModelIds.Contains(e.Id))
            .ToList();
        var selected = PickedModelId();
        if (!entries.Select(e => e.Id).SequenceEqual(_pickerIds))
        {
            // Plain names, so the ItemTemplate (with its ellipsis) also draws the closed combo.
            _pickerIds = entries.Select(e => e.Id).ToList();
            ModelPicker.Items.Clear();
            foreach (var entry in entries) ModelPicker.Items.Add(entry.DisplayName);
            var keep = entries.FindIndex(e => e.Id == selected);
            var fallback = entries.FindIndex(e => e.IsDefault);
            ModelPicker.SelectedIndex = keep >= 0 ? keep : Math.Max(0, fallback);
        }

        var running = _model.Downloads.FirstOrDefault(d => entries.Any(e => e.Id == d.Key));
        var downloading = running.Key is not null;
        ModelPicker.IsEnabled = !downloading;
        DownloadButton.IsEnabled = !downloading && entries.Count > 0;
        CancelButton.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        DownloadBar.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        DownloadBar.Value = running.Value;

        var error = entries.Select(e => _model.DownloadErrors.GetValueOrDefault(e.Id)).FirstOrDefault(m => m is not null);
        DownloadErrorText.Text = error is null ? "" : Loc.Format("The download failed: %@", error);
        DownloadErrorText.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        if (PickedModelId() is { } id) _model.DownloadModel(id);
    }

    /// <summary>The picked model's id: the banner's combo lists the names of <see cref="_pickerIds"/>, in order.</summary>
    private string? PickedModelId() =>
        ModelPicker.SelectedIndex is var i && i >= 0 && i < _pickerIds.Count ? _pickerIds[i] : null;

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        foreach (var id in _model.Downloads.Keys.ToList()) _model.CancelDownload(id);
    }
}

/// <summary>Texts shared by the library list and the conversation page.</summary>
internal static class ConversationText
{
    /// <summary>"m:ss", or "h:mm:ss" from one hour; 0 when not finite, at most 7 days.</summary>
    public static string Clock(double seconds)
    {
        // A huge value (e.g. from an edited file) would throw in TimeSpan; Math.Max lets NaN through.
        var safe = double.IsFinite(seconds) ? Math.Clamp(Math.Floor(seconds), 0, CatchUp.MaxSeconds) : 0;
        var time = TimeSpan.FromSeconds(safe);
        return time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);
    }

    /// <summary>"mm:ss" as the macOS transcript: minutes go past 59 in recordings longer than an hour.</summary>
    public static string Timestamp(double seconds)
    {
        var whole = (long)Math.Max(0, Math.Floor(seconds));
        return string.Create(CultureInfo.InvariantCulture, $"{whole / 60:00}:{whole % 60:00}");
    }

    /// <summary>The date and the duration (the title bar's details).</summary>
    public static string When(Conversation conversation)
    {
        var created = conversation.CreatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        return $"{created} · {Clock(conversation.Duration)}";
    }

    /// <summary>The date, the duration and the status.</summary>
    public static string Detail(Conversation conversation, AppViewModel model) =>
        $"{When(conversation)} · {Status(conversation, model)}";

    /// <summary>
    /// The job's step and percent while one is queued or running, else the stored status. The macOS texts where macOS
    /// has one (ConversationCard.swift <c>stepText</c>, <c>StatusBadge</c>), else Windows-only ones.
    /// </summary>
    public static string Status(Conversation conversation, AppViewModel model)
    {
        if (model.TranscriptionProgress.TryGetValue(conversation.Id, out var progress))
        {
            if (model.IsStopping(conversation.Id)) return Loc.T("Stopping…");
            return progress.Step switch
            {
                JobStep.NeedsModel => Loc.T("Needs model"),
                JobStep.Queued => Loc.T("Queued"),
                JobStep.Deferred => Loc.T("Waiting: energy saver is on"),
                _ => Loc.Format("Transcribing %lld%%", (int)(progress.Fraction * 100)),
            };
        }
        if (model.TranscriptionErrors.ContainsKey(conversation.Id)) return Loc.T("Transcription failed");
        return Loc.T(conversation.Status switch
        {
            ConversationStatus.Recording => "Recording",
            ConversationStatus.Recovered => "Recovered",
            ConversationStatus.Compressing => "Compressing…",
            ConversationStatus.CompressionFailed => "Compression failed",
            ConversationStatus.Ready => "Ready",
            ConversationStatus.Transcribing => "Transcribing…",
            ConversationStatus.Transcribed => "Transcribed",
            ConversationStatus.Failed => "Failed",
            ConversationStatus.TranscriptionFailed => "Transcription failed",
            _ => conversation.HasTranscript ? "Transcribed" : "Not transcribed",
        });
    }
}
