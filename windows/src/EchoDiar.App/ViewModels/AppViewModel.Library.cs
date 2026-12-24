using System.Diagnostics;
using System.Text.Json;
using EchoDiar.App.Services;
using EchoDiar.Core;
using EchoDiar.Core.Audio;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Model;
using EchoDiar.Core.Models;
using EchoDiar.Core.Settings;
using EchoDiar.Platform.Audio;
using EchoDiar.Platform.SystemServices;

namespace EchoDiar.App.ViewModels;

/// <summary>
/// The library sidebar's current page (macOS MainView listPane): its index (0-based, clamped to the pages that exist),
/// the page count, the first entry's index and the entry count in the listed conversations, their total, and the
/// page's conversations by section. On the Folders tab the pages hold only the unfiled meetings, under
/// <see cref="Folders"/>.
/// </summary>
public sealed record LibraryPageContent(
    int Page, int PageCount, int Start, int Count, int Total, IReadOnlyList<LibrarySection> Sections)
{
    /// <summary>The Folders tab's folder rows, shown above the unfiled meetings' page; null on the other tabs.</summary>
    public LibraryFolderTree? Folders { get; init; }
}

/// <summary>What a delete moves to the Recycle Bin (macOS <c>DeleteMenuItems.Part</c>).</summary>
public enum DeletePart
{
    /// <summary>The audio files; the transcript, summary and chat stay.</summary>
    Audio,

    /// <summary>The video file; the audio, transcript, summary and chat stay.</summary>
    Video,

    /// <summary>The whole folder.</summary>
    Conversation,
}

/// <summary>Where an audio file being imported is (macOS <c>AudioImport.State</c>).</summary>
public enum AudioImportState
{
    /// <summary>Waiting for the files dropped or picked before it, imported one at a time.</summary>
    Queued,
    Importing,

    /// <summary>Imported as <see cref="AudioImport.ConversationId"/>, which the library does not list yet.</summary>
    Imported,

    /// <summary>The reason is <see cref="AudioImport.Failure"/>, shown on its card until it is removed.</summary>
    Failed,
}

/// <summary>
/// An audio file being imported (<see cref="AppViewModel.ImportAudioAsync"/>, macOS <c>AudioImport</c>): a card above
/// the library's until the library lists its conversation, which then takes its place. In memory only, never written
/// to disk nor part of the library.
/// </summary>
public sealed class AudioImport
{
    internal AudioImport(string path)
    {
        Path = path;
        var name = System.IO.Path.GetFileNameWithoutExtension(path).Trim();
        Title = name.Length == 0 ? System.IO.Path.GetFileName(path) : name;
    }

    /// <summary>The placeholder's own id (not the conversation's): the conversation route's id while it is open.</summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>The file name without its extension, as the imported conversation is titled.</summary>
    public string Title { get; }

    public AudioImportState State { get; internal set; }

    /// <summary>The imported conversation, once <see cref="AudioImportState.Imported"/>.</summary>
    public Guid? ConversationId { get; internal set; }

    /// <summary>Why it failed, once <see cref="AudioImportState.Failed"/>.</summary>
    public string? Failure { get; internal set; }

    internal string Path { get; }

    /// <summary>Cancelled when the card is removed: a queued import never starts, a running one stops.</summary>
    internal CancellationTokenSource Cancel { get; } = new();
}

/// <summary>Asks the user with a dialog (a title, a message and the confirming button's text, with Cancel); true when confirmed.</summary>
public delegate Task<bool> ConfirmDialog(string title, string message, string confirm);

/// <summary>
/// The library list's state and actions (macOS MainView.swift search, AppModel rename and the card's Reveal): the
/// search over the conversations, rename and Reveal in Explorer; and the library's upkeep (macOS AppModel auto-delete
/// and the Storage tab's deletions): the daily auto-delete run, its preview, and deleting by kind.
/// </summary>
public sealed partial class AppViewModel
{
    private string _searchTerm = "";
    private string _settingsSearchTerm = "";
    private int _libraryPage;
    private bool _sidebarHidden;
    private LibraryFilter _libraryFilter = new();

    /// <summary>
    /// Searchable text by conversation (speakers, transcript, summary, chat), read off the UI thread only while a term
    /// is searched; read again when the conversation's size or files change (a new transcript or summary) or its
    /// transcript is edited.
    /// </summary>
    private readonly Dictionary<Guid, SearchDocument> _searchDocuments = [];

    /// <summary>
    /// macOS <c>transcriptEdits</c>: transcript edits by conversation. A speaker renamed to a name of the same length
    /// leaves the size unchanged, so the count marks the document stale instead.
    /// </summary>
    private readonly Dictionary<Guid, int> _transcriptEdits = [];

    /// <summary>A read is under way; a change meanwhile reads again after it.</summary>
    private bool _searchLoading;
    private bool _searchReloadPending;

    /// <summary>What a document was read for: it is stale once one of these changes.</summary>
    private sealed record SearchDocument(long Size, bool HasTranscript, bool HasSummary, int Edits, ConversationSearch.Document Document)
    {
        public bool IsFresh(Conversation c, int edits) =>
            Size == c.SizeBytes && HasTranscript == c.HasTranscript && HasSummary == c.HasSummary && Edits == edits;
    }

    private int TranscriptEdits(Guid id) => _transcriptEdits.GetValueOrDefault(id);

    /// <summary>
    /// The library sidebar header's search, trimmed (the window debounces typing); empty shows every conversation.
    /// </summary>
    public string SearchTerm
    {
        get => _searchTerm;
        set
        {
            if (!SetProperty(ref _searchTerm, value.Trim())) return;
            // A new search starts on the first page, before the results change.
            LibraryPage = 0;
            OnPropertyChanged(nameof(SearchResults));
            _ = LoadSearchDocumentsAsync();
        }
    }

    /// <summary>The Settings page's search, trimmed: while not empty, Settings lists only the matching settings.</summary>
    public string SettingsSearchTerm
    {
        get => _settingsSearchTerm;
        set => SetProperty(ref _settingsSearchTerm, value.Trim());
    }

    /// <summary>
    /// The library sidebar's page (0-based) of <see cref="PagedLibraryList"/>: first page on a new search, filter or
    /// page size, clamped when the listed conversations change, and the open conversation's page when the route opens
    /// another one (from outside the list: Calendar, a citation) or the other list tab is picked; paging with a
    /// conversation open stays on the new page. Also raised on the same page when the list's rows are cut again (the
    /// filter, the tags and folders, the list tab, an expanded folder): <see cref="CurrentLibraryPage"/> is read again on
    /// <see cref="Conversations"/>, <see cref="SearchResults"/> and this.
    /// </summary>
    public int LibraryPage
    {
        get => _libraryPage;
        set => SetProperty(ref _libraryPage, value);
    }

    /// <summary>
    /// The library sidebar is hidden (the title bar's sidebar button); this session only. Hidden and shown only through
    /// <see cref="SetSidebarHidden"/>; opening the library chat, which lives in the sidebar column, shows it.
    /// </summary>
    public bool SidebarHidden
    {
        get => _sidebarHidden;
        private set => SetProperty(ref _sidebarHidden, value);
    }

    /// <summary>The title bar's sidebar button.</summary>
    public void ToggleSidebar()
    {
        SetSidebarHidden(!SidebarHidden);
    }

    /// <summary>
    /// The title bar's Stack Panes or Side by Side (macOS <c>layoutItem</c>): the conversation's and the recording's
    /// transcript above their panel, or beside it again; saved.
    /// </summary>
    public void ToggleStackedPanes() => SaveSettings(Settings with { StackedPanes = !Settings.StackedPanes });

    /// <summary>
    /// "Notes position" in Settings › General (macOS <c>setNotesPosition</c>); saved, nothing when unchanged. Panel: Notes
    /// leaves the tabs, so a page on its Notes tab goes to Summary (the recording's to Catch-up), its notes written as
    /// the tab goes, and the Notes card shows in its place, the notes still in view.
    /// </summary>
    public void SetNotesPosition(NotesPosition position)
    {
        if (position == Settings.NotesPosition) return;
        var panel = position == NotesPosition.Panel;
        if (panel)
        {
            if (DetailTab == DetailTab.Notes) DetailTab = DetailTab.Summary;
            if (RecordingTab == RecordingTab.Notes) RecordingTab = RecordingTab.CatchUp;
        }
        SaveSettings(Settings with { NotesPosition = position, NotesPanelShown = panel || Settings.NotesPanelShown });
    }

    /// <summary>
    /// The AI panel header's Notes button in Panel mode (macOS <c>setNotesPanelShown</c>): shows or hides the Notes card,
    /// the same on every page; saved.
    /// </summary>
    public void SetNotesPanelShown(bool shown)
    {
        if (shown != Settings.NotesPanelShown) SaveSettings(Settings with { NotesPanelShown = shown });
    }

    /// <summary>
    /// Summary/Chat's share of its split with the Notes card once the user resized it (macOS
    /// <c>setNotesPanelFraction</c>), kept in <see cref="AppSettings.NotesPanelFractionRange"/>; saved.
    /// </summary>
    public void SetNotesPanelFraction(double fraction)
    {
        var (min, max) = AppSettings.NotesPanelFractionRange;
        var clamped = Math.Clamp(fraction, min, max);
        if (clamped != Settings.NotesPanelFraction) SaveSettings(Settings with { NotesPanelFraction = clamped });
    }

    /// <summary>
    /// The one path that hides or shows the library sidebar (macOS <c>setSidebarHidden</c>): hiding it closes the
    /// library chat, which lives in it (the sidebar shows again on its Conversations tab).
    /// </summary>
    public void SetSidebarHidden(bool hidden)
    {
        if (hidden) GlobalChatOpen = false;
        SidebarHidden = hidden;
    }

    /// <summary>
    /// The recording's own entry is hidden while recording: its card is the recording card (macOS MainView
    /// <c>listed</c>).
    /// </summary>
    internal bool Listed(Conversation conversation) =>
        !(IsRecording && conversation.Status == ConversationStatus.Recording);

    /// <summary>
    /// The library sidebar's filter (its header's filter button), for this session (macOS <c>libraryFilter</c>); applied
    /// after the search, before the pages are cut. A copy both ways: change the one read and assign it back. A new
    /// filter starts on the first page.
    /// </summary>
    public LibraryFilter LibraryFilter
    {
        get => CopyFilter(_libraryFilter);
        set
        {
            if (_libraryFilter.Equals(value)) return;
            _libraryFilter = CopyFilter(value);
            // On the first page before anything is raised, so nothing reads the new filter on the old page.
            _libraryPage = 0;
            OnPropertyChanged(nameof(LibraryFilter));
            // The pages are cut again: raised even when already on the first page.
            OnPropertyChanged(nameof(LibraryPage));
        }
    }

    /// <summary>A copy with lists of its own, so changing one never changes the other.</summary>
    private static LibraryFilter CopyFilter(LibraryFilter filter) =>
        filter with { TagIDs = [.. filter.TagIDs], SourceApps = [.. filter.SourceApps] };

    /// <summary>A search or a filter narrows the list: the Folders tab then hides the folders without a match.</summary>
    private bool LibraryFiltering => SearchTerm.Length > 0 || !_libraryFilter.IsEmpty;

    /// <summary>
    /// The listed conversations matching the search, then the filter, newest first (macOS <c>pagedList</c>): what the
    /// Conversations tab pages, and what the Folders tab's rows count.
    /// </summary>
    private IReadOnlyList<Conversation> LibraryList()
    {
        var searched = SearchResults.Where(Listed);
        if (_libraryFilter.IsEmpty) return LibrarySections.Sorted(searched);
        var (filter, organize) = (_libraryFilter, Organize);
        return LibrarySections.Sorted(searched.Where(c => filter.Matches(c, organize)));
    }

    /// <summary>
    /// What the sidebar's pages slice from <paramref name="matching"/> (<see cref="LibraryList"/>; macOS
    /// <c>paged(_:)</c>): on the Folders tab only the unfiled meetings, as the folders list their own above.
    /// </summary>
    private IReadOnlyList<Conversation> PagedLibraryList(IReadOnlyList<Conversation> matching)
    {
        if (SidebarTab != SidebarTab.Folders) return matching;
        var filed = Organize.Folders.Folders.SelectMany(f => f.ConversationIDs).ToHashSet();
        return matching.Where(c => !filed.Contains(c.Id)).ToList();
    }

    /// <inheritdoc cref="PagedLibraryList(IReadOnlyList{Conversation})"/>
    private IReadOnlyList<Conversation> PagedLibraryList() => PagedLibraryList(LibraryList());

    /// <summary>
    /// The sidebar's current page of <see cref="PagedLibraryList"/>, by section (today's sections, in local time); on the
    /// Folders tab with its folder rows (<see cref="LibraryPageContent.Folders"/>), counted from the same search.
    /// </summary>
    public LibraryPageContent CurrentLibraryPage()
    {
        var matching = LibraryList();
        var list = PagedLibraryList(matching);
        var size = Settings.LibraryPageSize;
        var page = LibraryPaging.Clamp(LibraryPage, list.Count, size);
        var (start, count) = LibraryPaging.Range(page, list.Count, size);
        var sections = LibrarySections.Sections(list.Skip(start).Take(count), DateTimeOffset.Now, TimeZoneInfo.Local);
        var pageCount = LibraryPaging.PageCount(list.Count, size);
        return new LibraryPageContent(page, pageCount, start, count, list.Count, sections)
        {
            Folders = SidebarTab == SidebarTab.Folders ? FolderTree(matching, LibraryFiltering) : null,
        };
    }

    /// <summary>
    /// Why the library list of <paramref name="page"/> (<see cref="CurrentLibraryPage"/>) shows no card (macOS
    /// libraryPane); null when it shows something: cards, the folder rows (always on the Folders tab, unless a search or
    /// filter matches nothing), the import cards, or the recording's card alone while nothing is searched or filtered.
    /// </summary>
    public string? LibraryEmptyText(LibraryPageContent page)
    {
        var filtering = LibraryFiltering;
        if (page.Folders is { } folders && !(filtering && folders.Matches == 0)) return null;
        if (page.Sections.Count > 0 || AudioImports.Count > 0 || (IsRecording && !filtering)) return null;
        if (!Conversations.Any(Listed)) return Loc.T("No conversations yet — press Ctrl+R to record");
        return _libraryFilter.IsEmpty
            ? Loc.Format("No conversations match \"%@\"", SearchTerm)
            : Loc.T("No conversations match the filter.");
    }

    /// <summary>Conversations added or deleted, or found by the search: still on a page that exists.</summary>
    private void ClampLibraryPage()
    {
        // The first page always exists.
        if (LibraryPage == 0) return;
        LibraryPage = LibraryPaging.Clamp(LibraryPage, PagedLibraryList().Count, Settings.LibraryPageSize);
    }

    /// <summary>
    /// The listed rows changed without <see cref="Conversations"/> or <see cref="SearchResults"/> (the tags and folders,
    /// which the filter, the search's labels and the Folders tab read): still on a page that exists, and the pages are
    /// cut again, raised even on the same page.
    /// </summary>
    private void RecutLibraryPages()
    {
        var page = _libraryPage;
        ClampLibraryPage();
        if (_libraryPage == page) OnPropertyChanged(nameof(LibraryPage));
    }

    /// <summary>
    /// A new page size starts on the first page; the change is raised even when already on it, as the pages are cut
    /// again.
    /// </summary>
    private void ResetLibraryPage()
    {
        _libraryPage = 0;
        OnPropertyChanged(nameof(LibraryPage));
    }

    /// <summary>The page that lists conversation <paramref name="id"/>; the page stays when it is not listed.</summary>
    private void ShowLibraryPageOf(Guid id)
    {
        if (LibraryPageOf(id) is { } page) LibraryPage = page;
    }

    /// <summary>The page of <see cref="PagedLibraryList"/> that lists conversation <paramref name="id"/>; null when none does.</summary>
    private int? LibraryPageOf(Guid id)
    {
        var list = PagedLibraryList();
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Id == id) return LibraryPaging.PageContaining(i, Settings.LibraryPageSize);
        }
        return null;
    }

    /// <summary>The page that lists the open conversation; null when none is open or it is not listed.</summary>
    private int? OpenConversationPage() => Route.ConversationId is { } id ? LibraryPageOf(id) : null;

    /// <summary>
    /// The conversations whose title, labels (source app, tag names), speakers, transcript, summary or chat contain
    /// <see cref="SearchTerm"/> or each of its words (case and accent insensitive,
    /// <see cref="ConversationSearch.Document.Matches"/>), newest first; all without a term. The title and labels only
    /// until a document is read.
    /// </summary>
    public IReadOnlyList<Conversation> SearchResults
    {
        get
        {
            var term = SearchTerm;
            if (term.Length == 0) return Conversations;
            // Tag names by conversation, built once per search, not per conversation.
            var tagNames = new Dictionary<Guid, List<string>>();
            foreach (var tag in Organize.Tags.Tags)
            {
                foreach (var id in tag.ConversationIDs)
                {
                    if (!tagNames.TryGetValue(id, out var names)) tagNames[id] = names = [];
                    names.Add(tag.Name);
                }
            }
            // Typos only when no conversation matches without them (SearchText.Filter).
            return SearchText.Filter(Conversations, term, (c, typos) =>
            {
                // The current source app and tags: a tag change does not change the size.
                var labels = ConversationSearch.Labels(
                    c.SourceAppName, tagNames.TryGetValue(c.Id, out var names) ? names : []);
                // A stale document still serves until its new one replaces it, as on macOS.
                if (!_searchDocuments.TryGetValue(c.Id, out var cached))
                {
                    return SearchText.Matches(term, [c.Title, .. labels], typos: typos);
                }
                // The current title: a rename does not change the size.
                return (cached.Document with { Title = c.Title, Labels = labels }).Matches(term, typos);
            });
        }
    }

    /// <summary>
    /// Reads the documents not read yet or stale, while a term is searched; then the results change. Not on Settings,
    /// whose search filters the settings.
    /// </summary>
    private async Task LoadSearchDocumentsAsync()
    {
        if (SearchTerm.Length == 0 || _closing || Route.Kind == RouteKind.Settings) return;
        if (_searchLoading)
        {
            _searchReloadPending = true;
            return;
        }
        var listed = Conversations.Select(c => c.Id).ToHashSet();
        foreach (var id in _searchDocuments.Keys.Where(id => !listed.Contains(id)).ToList()) _searchDocuments.Remove(id);
        var stale = Conversations
            .Where(c => c.HasTranscript && !(_searchDocuments.TryGetValue(c.Id, out var cached) && cached.IsFresh(c, TranscriptEdits(c.Id))))
            // The edit count read now: an edit during the read leaves the document stale.
            .Select(c => (Conversation: c, Edits: TranscriptEdits(c.Id)))
            .ToList();
        if (stale.Count == 0) return;
        _searchLoading = true;
        List<(Guid Id, SearchDocument Document)>? loaded = null;
        try
        {
            loaded = await Task.Run(() => stale
                .Select(s => (s.Conversation.Id, Document: new SearchDocument(
                    s.Conversation.SizeBytes, s.Conversation.HasTranscript, s.Conversation.HasSummary, s.Edits,
                    ReadSearchDocument(s.Conversation))))
                .ToList());
        }
        catch (Exception e)
        {
            AppLog.Error("library", $"could not read the search documents: {AppLog.Describe(e)}");
        }
        finally
        {
            _searchLoading = false;
        }
        if (_closing) return;
        if (loaded is not null)
        {
            foreach (var (id, document) in loaded) _searchDocuments[id] = document;
            // Outside the try: a failure while the views update is not a read failure, and must not leave them half done.
            ClampLibraryPage();
            OnPropertyChanged(nameof(SearchResults));
        }
        if (!_searchReloadPending) return;
        _searchReloadPending = false;
        await LoadSearchDocumentsAsync();
    }

    /// <summary>Missing or unreadable transcript, summary or chat files leave their fields empty.</summary>
    private static ConversationSearch.Document ReadSearchDocument(Conversation conversation)
    {
        Transcript? transcript;
        try
        {
            transcript = Transcript.Read(conversation.Folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            transcript = null;
        }
        // The open chat and the archived ones: archiving or resuming one changes no search result, deleting one does.
        var chat = new ChatLog
        {
            Messages = [.. ChatLog.Read(conversation.Folder).Messages, .. ChatArchive.Messages(conversation.Folder)],
        };
        return ConversationSearch.Build(conversation.Title, transcript, Conversation.ReadSummary(conversation.Folder), chat);
    }

    /// <summary>Sets a custom title (<c>customTitle: true</c> in conversation.json); a blank title is ignored.</summary>
    public async Task RenameConversationAsync(Guid id, string title)
    {
        try
        {
            await _services.Library.RenameAsync(id, title);
        }
        catch (Exception e)
        {
            AppLog.Error("library", $"could not rename conversation {id}: {AppLog.Describe(e)}");
        }
    }

    /// <summary>
    /// macOS <c>transcriptEdited</c>: re-lists the conversation after its <c>transcript.json</c> changed (a speaker
    /// renamed), so its size is fresh, and counts the edit, so its search document is read again even when the size
    /// did not change. The stale document still serves until the new one replaces it.
    /// </summary>
    public Task TranscriptEditedAsync(Guid id)
    {
        _transcriptEdits[id] = TranscriptEdits(id) + 1;
        return ReloadAsync(id);
    }

    /// <summary>
    /// macOS <c>audioMissing</c>: the open conversation's audio file is gone (deleted outside the app); re-lists it so
    /// it shows without audio (no player, no play links, no re-transcribing).
    /// </summary>
    public Task AudioMissingAsync(Guid id) => ReloadAsync(id);

    /// <summary>Opens File Explorer with the conversation's folder selected.</summary>
    public static void RevealInExplorer(Conversation conversation)
    {
        try
        {
            ShellFiles.Reveal(conversation.Folder);
        }
        catch (Exception e)
        {
            AppLog.Error("library", $"could not reveal \"{conversation.Folder}\": {AppLog.Describe(e)}");
        }
    }

    // Audio import

    /// <summary>The files Import Audio… offers and a drop on the list accepts, as on macOS.</summary>
    public static IReadOnlyList<string> ImportExtensions { get; } = [".mp3", ".m4a", ".wav", ".aiff", ".aif"];

    /// <summary>Whether <paramref name="path"/> is one of <see cref="ImportExtensions"/>, by its extension.</summary>
    public static bool AcceptsImport(string path) =>
        ImportExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static readonly MediaFoundationAudio ImportAudioDecoder = new();

    private readonly List<AudioImport> _audioImports = [];

    /// <summary>The last import queued: each next one waits for it.</summary>
    private Task _lastImport = Task.CompletedTask;

    /// <summary>
    /// Audio files being imported, or whose import failed, oldest first (macOS <c>audioImports</c>): cards above the
    /// library's. Raised whenever one is added, changes or goes.
    /// </summary>
    public IReadOnlyList<AudioImport> AudioImports => _audioImports;

    /// <summary>The import placeholder with <paramref name="id"/>; null for a conversation.</summary>
    public AudioImport? FindAudioImport(Guid id) => _audioImports.FirstOrDefault(i => i.Id == id);

    /// <summary>
    /// Import Audio… and a drop on the list (macOS <c>importAudio</c>): each file gets a placeholder card at once and the
    /// first one is opened in the same update, before any file is read (the detail shows its loading pane). The files are
    /// decoded one at a time off the UI thread (<see cref="AudioImporter"/>, at a lower thread priority, the lowest while
    /// recording), with the recording language as their language marker. Each imported conversation then goes through
    /// <see cref="CompressAndTranscribeAsync"/> as a stopped recording (transcription and speakers as the settings say,
    /// and compression). Local only, so it works in Offline mode. A failure leaves a failed card with its reason, until
    /// it is removed. Completes when every file of this call is imported, failed or removed.
    /// </summary>
    public Task ImportAudioAsync(IEnumerable<string> paths)
    {
        if (_closing) return Task.CompletedTask;
        var items = paths.Select(path => new AudioImport(path)).ToList();
        if (items.Count == 0) return Task.CompletedTask;
        // The Conversations tab, so the new cards show in the sidebar.
        GlobalChatOpen = false;
        _audioImports.AddRange(items);
        OnPropertyChanged(nameof(AudioImports));
        Open(items[0].Id);
        var runs = new List<Task>();
        foreach (var item in items)
        {
            _lastImport = RunImportAsync(item, _lastImport);
            runs.Add(_lastImport);
        }
        return Task.WhenAll(runs);
    }

    /// <summary>
    /// The card's Cancel import or Remove (and Delete on the open one): a queued or running import is cancelled (the
    /// importer deletes its partial folder), a failed card goes; the list shows if it was open. Not once imported: its
    /// conversation is about to be listed.
    /// </summary>
    public void RemoveAudioImport(Guid id)
    {
        if (FindAudioImport(id) is not { } item || item.State == AudioImportState.Imported) return;
        item.Cancel.Cancel();
        _audioImports.Remove(item);
        if (Route.ConversationId == id) Route = Route.List;
        OnPropertyChanged(nameof(AudioImports));
    }

    /// <summary>
    /// Called as the library is listed: an imported placeholder gives way to its listed conversation, which stays open if
    /// the placeholder was, in the same update (no frame without either); Settings and the Calendar page go back to it.
    /// </summary>
    private void AdoptImportedConversations()
    {
        var adopted = false;
        foreach (var item in _audioImports.ToList())
        {
            if (item.ConversationId is not { } id || !Conversations.Any(c => c.Id == id)) continue;
            if (Route.ConversationId == item.Id) Route = Route.ForConversation(id);
            if (_settingsReturnRoute.ConversationId == item.Id) _settingsReturnRoute = Route.ForConversation(id);
            if (_calendarReturnRoute.ConversationId == item.Id) _calendarReturnRoute = Route.ForConversation(id);
            _audioImports.Remove(item);
            adopted = true;
        }
        if (adopted) OnPropertyChanged(nameof(AudioImports));
    }

    /// <summary>After <paramref name="previous"/> ends, decodes the file; skipped when the card was removed meanwhile.</summary>
    private async Task RunImportAsync(AudioImport item, Task previous)
    {
        await previous;
        if (_closing || item.Cancel.IsCancellationRequested || !_audioImports.Contains(item)) return;
        item.State = AudioImportState.Importing;
        OnPropertyChanged(nameof(AudioImports));
        var decoder = new ImportDecoder(ImportAudioDecoder, IsRecording ? ThreadPriority.Lowest : ThreadPriority.BelowNormal);
        try
        {
            var conversation = await new AudioImporter(decoder).ImportFileAsync(
                item.Path, _services.Paths.Conversations, RecordingLanguage, item.Cancel.Token);
            // At quit the folder stays: the next launch compresses and transcribes it as a leftover recording.
            if (_closing) return;
            if (!_audioImports.Contains(item))
            {
                // Removed after the importer's last cancellation check: its folder must not reach the library.
                _ = Task.Run(() => DeleteImportedFolder(conversation.Folder));
                return;
            }
            item.State = AudioImportState.Imported;
            item.ConversationId = conversation.Id;
            FileNewMeeting(conversation.Id);
            OnPropertyChanged(nameof(AudioImports));
            // A refresh meanwhile (another import's compression) may already list it.
            AdoptImportedConversations();
            // Not awaited: the next file does not wait for this one's transcription.
            _ = FinishImportAsync(item, conversation.Id, conversation.Folder);
        }
        catch (OperationCanceledException) when (item.Cancel.IsCancellationRequested)
        {
            // Removed: the importer deleted its partial folder.
        }
        catch (Exception e)
        {
            if (_closing || !_audioImports.Contains(item)) return;
            AppLog.Error("import", $"could not import an audio file: {e.GetType().Name}");
            item.State = AudioImportState.Failed;
            item.Failure = ImportFailureMessage(e, decoder.FoundNoAudio);
            OnPropertyChanged(nameof(AudioImports));
        }
    }

    /// <summary>
    /// The steps after a recording stops, for an imported folder: listed, then compressed and transcribed. A folder the
    /// library does not list (or a refresh that failed) would leave its card waiting forever: it fails instead.
    /// </summary>
    private async Task FinishImportAsync(AudioImport item, Guid conversationId, string folder)
    {
        try
        {
            // The refresh's own list: its Changed may not have reached Conversations yet.
            var listed = await _services.Library.RefreshAsync();
            if (listed.All(c => c.Id != conversationId))
            {
                AppLog.Error("import", "an imported audio file's conversation is not listed");
                FailUnlistedImport(item);
                return;
            }
            var session = await Task.Run(() => ReadSession(folder));
            if (_closing) return;
            await CompressAndTranscribeAsync(folder, session);
        }
        catch (Exception e)
        {
            AppLog.Error("import", $"could not finish the import \"{folder}\": {AppLog.Describe(e)}");
            FailUnlistedImport(item);
        }
    }

    /// <summary>An imported card whose conversation the library did not list: failed, so it can be removed. Not once
    /// adopted.</summary>
    private void FailUnlistedImport(AudioImport item)
    {
        if (_closing || !_audioImports.Contains(item) || item.State != AudioImportState.Imported) return;
        item.State = AudioImportState.Failed;
        item.ConversationId = null;
        item.Failure = Loc.T("The audio could not be imported.");
        OnPropertyChanged(nameof(AudioImports));
    }

    private static void DeleteImportedFolder(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AppLog.Warning("import", $"could not delete the cancelled import \"{folder}\": {AppLog.Describe(e)}");
        }
    }

    /// <summary>
    /// macOS <c>importFailureMessage</c>: the importer throws <see cref="InvalidDataException"/> both for a file Media
    /// Foundation cannot read (wrapping its error) and for one with no audio, told apart by what the decoder returned;
    /// any other error (a file system one too, whose text may hold paths) shares one text.
    /// </summary>
    private static string ImportFailureMessage(Exception error, bool noAudio) => error switch
    {
        InvalidDataException when noAudio => Loc.T("This file contains no audio."),
        InvalidDataException { InnerException: not null } => Loc.T("This file could not be read as audio."),
        _ => Loc.T("The audio could not be imported."),
    };

    /// <summary>
    /// One import's decoder: Media Foundation at <paramref name="priority"/> on the importer's thread (put back after each
    /// call, as it is a pool thread), noting whether the file had no audio (no channel, or no samples in any).
    /// </summary>
    private sealed class ImportDecoder(IAudioDecoder decoder, ThreadPriority priority) : IAudioDecoder
    {
        private int? _channels;
        private int _decoded;
        private bool _samples;

        /// <summary>The file has no channel, or every channel decoded to no samples. Read once the import has ended.</summary>
        public bool FoundNoAudio => _channels <= 0 || (_decoded > 0 && _decoded == _channels && !_samples);

        public int ChannelCount(string path)
        {
            var channels = Lowered(() => decoder.ChannelCount(path));
            _channels = channels;
            return channels;
        }

        public double Duration(string path) => Lowered(() => decoder.Duration(path));

        public float[] DecodeToMono16k(string path, int channel, CancellationToken cancellationToken = default)
        {
            var samples = Lowered(() => decoder.DecodeToMono16k(path, channel, cancellationToken));
            _decoded++;
            _samples |= samples.Length > 0;
            return samples;
        }

        private T Lowered<T>(Func<T> work)
        {
            var thread = Thread.CurrentThread;
            var old = thread.Priority;
            thread.Priority = priority;
            try
            {
                return work();
            }
            finally
            {
                thread.Priority = old;
            }
        }
    }

    // Dialogs

    /// <summary>
    /// The window's dialogs (the title bar shows one at a time), for Settings pages, which have no window of their own:
    /// a confirmation, and the delete flow of the cards. Set while the title bar is attached.
    /// </summary>
    internal ConfirmDialog? Confirm { get; set; }

    /// <inheritdoc cref="Confirm"/>
    internal Func<IReadOnlyList<Conversation>, DeletePart, Task<bool>>? DeleteFlow { get; set; }

    // Auto-delete

    private RetentionScheduler? _retention;

    /// <summary>The launch scan compressing leftover recordings, which auto-delete waits for (its folders are marked busy one at a time).</summary>
    private Task _launchScan = Task.CompletedTask;

    private bool _retentionRunning;

    /// <summary>
    /// macOS <c>busyConversationIDs</c>: a transcription queued, running or waiting for a model, or still between its
    /// recording's end (or the launch scan) and its last step (compressing). Recording and compressing conversations are
    /// not transcribed, so auto-delete never picks them. A transcription waiting for its cloud confirmation, and the
    /// conversations with an AI job (<see cref="AIJobs"/>), too.
    /// </summary>
    private bool IsBusy(Guid id) =>
        _finishing.Contains(id) || TranscriptionProgress.ContainsKey(id) || PendingCloudRuns.Any(r => r.ConversationId == id)
        || AIJobs.BusyIds.Contains(id);

    /// <summary>
    /// Auto-delete on: schedules the daily run and runs it once now (launch, or when turned on). Off: stops it (macOS
    /// <c>syncRetention</c>).
    /// </summary>
    private void SyncRetention()
    {
        if (_closing) return;
        if (!Settings.AutoDeleteEnabled)
        {
            _retention?.Stop();
            return;
        }
        _retention ??= new RetentionScheduler(RunRetentionAsync);
        _retention.Start();
        _ = RunRetentionAsync();
    }

    /// <summary>
    /// Moves what auto-delete selects to the Recycle Bin, skipping busy conversations (asked right before each one); the
    /// open conversation removed whole goes back to the list (macOS <c>runRetention</c>). One run at a time; on the UI
    /// thread.
    /// </summary>
    private async Task RunRetentionAsync()
    {
        if (_retentionRunning) return;
        _retentionRunning = true;
        try
        {
            await _launchScan;
            // Read when it runs: the setting may have changed while the scan ran.
            if (_closing || !Settings.AutoDeleteEnabled) return;
            var done = await _services.Library.ApplyRetentionAsync(Settings, IsBusyBeforeDeletionAsync);
            // Before the closing check: the folders are gone, so their ids must not stay in the tags and folders.
            await OrganizeConversationsDeletedAsync(
                done.Where(d => d.Mode == RetentionMode.WholeConversation).Select(d => d.ConversationId).ToList());
            if (_closing) return;
            if (done.Any(d => d.Mode == RetentionMode.WholeConversation && d.ConversationId == Route.ConversationId)) Route = Route.List;
        }
        catch (Exception e)
        {
            AppLog.Error("library", $"auto-delete failed: {AppLog.Describe(e)}");
        }
        finally
        {
            _retentionRunning = false;
        }
    }

    /// <summary>
    /// Auto-delete asks right before each deletion, from the store's thread: answered on the UI thread, which owns the
    /// busy state. A conversation that is not busy has its open player let go of the audio first. Busy once the window
    /// closes, so a run under way deletes nothing more.
    /// </summary>
    private Task<bool> IsBusyBeforeDeletionAsync(Guid id)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Ask()
        {
            var busy = true;
            try
            {
                busy = _closing || IsBusy(id) || IsSavingVoice(id);
                if (!busy) ReleasingAudio?.Invoke(id);
            }
            finally
            {
                answer.TrySetResult(busy);
            }
        }
        if (_closing) answer.TrySetResult(true);
        else if (_dispatcher.HasThreadAccess) Ask();
        else if (!_dispatcher.TryEnqueue(Ask)) answer.TrySetResult(true);
        return answer.Task;
    }

    /// <summary>
    /// What auto-delete would move to the Recycle Bin now with <paramref name="settings"/> (the Storage tab's preview),
    /// from the listed conversations that are not busy; off the UI thread, since audio only lists each candidate's folder.
    /// </summary>
    public Task<IReadOnlyList<RetentionPolicy.Deletion>> RetentionPreviewAsync(AppSettings settings)
    {
        var candidates = Conversations.Where(c => !IsBusy(c.Id)).ToList();
        return Task.Run(() => RetentionPolicy.Select(candidates, DateTimeOffset.UtcNow, settings));
    }

    // Deleting by kind (Settings › Storage)

    /// <summary>Moves the audio of these conversations to the Recycle Bin, skipping any that got a job meanwhile.</summary>
    public async Task DeleteAudioAsync(IReadOnlyList<Guid> ids)
    {
        foreach (var id in ids)
        {
            if (_closing) return;
            if (!IsBusy(id)) await DeleteAudioAsync(id);
        }
    }

    /// <summary>Moves the video of these conversations to the Recycle Bin, skipping any that got a job meanwhile.</summary>
    public async Task DeleteVideoAsync(IReadOnlyList<Guid> ids)
    {
        foreach (var id in ids)
        {
            if (_closing) return;
            if (!IsBusy(id)) await DeleteVideoAsync(id);
        }
    }

    /// <summary>
    /// Moves the transcripts, summaries and chats of these conversations to the Recycle Bin (the whole conversation when
    /// its audio and video are gone, whose page then goes back to the list), skipping any that got a job meanwhile.
    /// </summary>
    public async Task DeleteTranscriptsAndAIAsync(IReadOnlyList<Guid> ids)
    {
        foreach (var id in ids)
        {
            if (_closing) return;
            if (IsBusy(id)) continue;
            if (Conversations.FirstOrDefault(c => c.Id == id) is { HasAudio: false, HasVideo: false } && Route.ConversationId == id) Route = Route.List;
            try
            {
                // Its transcript stays in the warm chat model's state until that model is unloaded.
                _ = _services.AI.ReleaseWarmModelAsync(id);
                await _services.Library.DeleteTranscriptsAndAIAsync(id);
                // The store deletes the whole conversation when no audio or video file is left on disk.
                if (!_services.Library.Conversations.Any(c => c.Id == id)) await OrganizeConversationsDeletedAsync([id]);
            }
            catch (Exception e)
            {
                AppLog.Error("library", $"could not delete the transcript of conversation {id}: {AppLog.Describe(e)}");
            }
        }
    }

    /// <summary>
    /// A model may be loaded: a transcription, the recording's transcriber, an AI job of an in-app model (running or
    /// queued, the library chat's too) or an in-app embedder runs (a cloud, CLI or local-host job holds no model file).
    /// Model files are not deleted meanwhile: llama.cpp maps a GGUF file while loaded, which Windows then refuses to move
    /// or delete. A chat model only kept warm between questions does not count: a delete frees it first.
    /// </summary>
    public bool ModelsInUse =>
        TranscriptionProgress.Keys.Any(IsTranscribing) || RecordingCaptions is not null || AIJobs.HasInAppJob
        || IsEmbedderLoaded;

    /// <summary>The downloaded models (not one still downloading), which "Delete all" removes.</summary>
    public IReadOnlyList<ModelEntry> DeletableModels =>
        ModelCatalog.All.Where(e => e.Repo is not null && InstalledModelIds.Contains(e.Id) && !Downloads.ContainsKey(e.Id)).ToList();

    /// <summary>
    /// Removes every downloaded model (macOS <c>deleteAllModels</c>). A default model removed is no longer the default,
    /// or every new recording would stop at "Needs model". Does nothing while an in-app AI job runs or waits: it may be
    /// using one.
    /// </summary>
    public async Task DeleteAllModelsAsync()
    {
        if (AIJobs.HasInAppJob) return;
        foreach (var entry in DeletableModels)
        {
            await DeleteModelFilesAsync(entry);
            if (_closing) return;
        }
        await RefreshInstalledModelsAsync();
    }

    /// <summary>
    /// Removes one downloaded model (macOS <c>deleteModel</c>, AI Providers › Local AI's Delete); a model still
    /// downloading is left alone. A default model removed is no longer the default. Does nothing while an in-app AI job
    /// runs or waits: it may be using the model.
    /// </summary>
    public async Task DeleteModelAsync(string id)
    {
        if (AIJobs.HasInAppJob) return;
        if (ModelCatalog.Entry(id) is not { Repo: not null } entry || Downloads.ContainsKey(id)) return;
        await DeleteModelFilesAsync(entry);
        if (_closing) return;
        await RefreshInstalledModelsAsync();
    }

    /// <summary>
    /// Deletes the model's folder off the UI thread; a failure is shown on its row. Its default is cleared once the
    /// model is gone (macOS), or every new recording would stop at "Needs model"; a failed delete that left it installed
    /// keeps it.
    /// </summary>
    private async Task DeleteModelFilesAsync(ModelEntry entry)
    {
        try
        {
            // A chat model kept warm between questions has its file mapped.
            await _services.AI.ReleaseWarmModelAsync();
            await Task.Run(() => _services.Models.Delete(entry));
        }
        catch (Exception e)
        {
            AppLog.Error("models", $"could not delete model {entry.Id}: {AppLog.Describe(e)}");
            DownloadErrors = With(DownloadErrors, entry.Id, e.Message);
            try
            {
                if (await Task.Run(() => _services.Models.IsInstalled(entry))) return;
            }
            catch (IOException)
            {
                // The folder moved during the check (a download replacing it): it is still there, keep the default.
                return;
            }
        }
        if (_closing) return;
        if (Settings.DefaultASRModelID == entry.Id) SaveSettings(Settings with { DefaultASRModelID = null });
        if (Settings.DefaultDiarizerModelID == entry.Id) SaveSettings(Settings with { DefaultDiarizerModelID = null });
    }

    /// <summary>The installed models read again (macOS <c>refreshInstalledModels</c> when the Transcription section shows).</summary>
    internal Task RefreshModelsAsync() => RefreshInstalledModelsAsync();

    private ModelsViewModel? _modelsModel;

    /// <summary>
    /// What Settings › Transcription and AI Providers › Local AI's model rows bind to; one for the app's lifetime.
    /// </summary>
    public ModelsViewModel ModelsModel =>
        _modelsModel ??= new ModelsViewModel(this, _services.Models, _services.Engines.Keys.ToHashSet());
}
