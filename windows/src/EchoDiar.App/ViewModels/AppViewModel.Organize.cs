using System.Globalization;
using EchoDiar.AI;
using EchoDiar.App.Services;
using EchoDiar.Core;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Model;
using EchoDiar.Core.Settings;
using EchoDiar.Transcribe;

namespace EchoDiar.App.ViewModels;

/// <summary>What a Folders-tab row shows (macOS <c>FolderTree.Item</c>).</summary>
public enum LibraryFolderRowKind
{
    /// <summary>A folder: chevron, name and count; expanded, its subfolders then its own meetings follow.</summary>
    Folder,

    /// <summary>A smart folder: its filter's matching meetings follow when expanded.</summary>
    SmartFolder,

    /// <summary>A meeting in the expanded folder or smart folder <see cref="LibraryFolderRow.PlaceId"/>.</summary>
    Card,
}

/// <summary>
/// One row of the Folders tab (macOS <c>FolderTree.Item</c>). <see cref="Id"/> is the folder's or smart folder's id, or
/// the card's conversation id; <see cref="PlaceId"/> is the folder or smart folder the row belongs to (its own id for a
/// folder or smart folder row). <see cref="Depth"/>: 1 at the top level; a card has its folder's depth (1 in a smart
/// folder). <see cref="Name"/>, <see cref="Count"/> (the matching meetings, subfolders included) and
/// <see cref="Expanded"/> are a folder's or smart folder's; <see cref="Conversation"/> is a card's.
/// </summary>
public sealed record LibraryFolderRow(
    LibraryFolderRowKind Kind, Guid Id, Guid PlaceId, int Depth, string Name = "", int Count = 0, bool Expanded = false,
    Conversation? Conversation = null)
{
    /// <summary>Unique among the rows: a meeting listed in several places has one card per place.</summary>
    public string Key => Kind == LibraryFolderRowKind.Card ? $"{PlaceId}/{Id}" : Id.ToString();
}

/// <summary>
/// The Folders tab's rows above the unfiled meetings (macOS <c>FolderTree</c>), from the library's folders and the
/// listed meetings matching the search and filter, newest first: the folder tree (siblings by name; a folder whose
/// parent is unknown at the top level) with each expanded folder's subfolders, then its own meetings, then the smart
/// folders (by name) with each expanded one's matching meetings. While a search or filter is active, the rows without a
/// matching meeting are left out. <see cref="ShowsEmptyBox"/>: no folder and no smart folder at all, and nothing searched
/// or filtered (the "No folders yet." box). <see cref="Hidden"/>: searched or filtered and no row has a match (the section
/// is left out). <see cref="Matches"/>: the listed meetings matching the search and filter, filed or not.
/// </summary>
public sealed record LibraryFolderTree(IReadOnlyList<LibraryFolderRow> Rows, bool ShowsEmptyBox, bool Hidden, int Matches)
{
    /// <summary>The expanded rows' meetings in row order (a meeting once per place).</summary>
    public IEnumerable<Conversation> Cards =>
        Rows.Where(r => r.Kind == LibraryFolderRowKind.Card).Select(r => r.Conversation!);
}

/// <summary>
/// Tags, folders and smart folders (macOS AppModel+Organize.swift): <see cref="OrganizeStore"/> writes them,
/// <see cref="Organize"/> follows what it raises. Every action changes the store only; the UI updates from the raised
/// snapshot. Failures are logged, never thrown.
/// </summary>
public sealed partial class AppViewModel
{
    private Organize _organize = new();
    private string? _organizeNotice;
    private readonly HashSet<Guid> _expandedFolders = [];

    /// <summary>Folder and smart folder names, as Settings › Organize sorts them (macOS <c>localizedStandardCompare</c>).</summary>
    private static readonly StringComparer FolderNameOrder = StringComparer.CurrentCultureIgnoreCase;

    /// <summary>A <see cref="OrganizeStore.Changed"/> snapshot was applied: the launch read, older, no longer is.</summary>
    private bool _organizeChanged;

    /// <summary>The one writer of <c>tags.json</c> and <c>folders.json</c> in the library root.</summary>
    internal OrganizeStore OrganizeStore { get; }

    /// <summary>
    /// The library's tags, folders and smart folders, as last raised by <see cref="OrganizeStore"/>. A change also cuts
    /// the library's pages again (<see cref="LibraryPage"/>): the filter, the search's labels and the Folders tab read it.
    /// </summary>
    public Organize Organize
    {
        get => _organize;
        private set
        {
            if (SetProperty(ref _organize, value)) RecutLibraryPages();
        }
    }

    /// <summary>The Folders tab's expanded folders and smart folders, for this session (macOS <c>expandedFolders</c>).</summary>
    public IReadOnlySet<Guid> ExpandedFolders => _expandedFolders;

    /// <summary>
    /// A click on a folder or smart folder row: expands or collapses it at once. Raises <see cref="ExpandedFolders"/>,
    /// then <see cref="LibraryPage"/> on the same page, as the Folders tab's rows change.
    /// </summary>
    public void ToggleFolder(Guid id)
    {
        if (!_expandedFolders.Remove(id)) _expandedFolders.Add(id);
        OnPropertyChanged(nameof(ExpandedFolders));
        OnPropertyChanged(nameof(LibraryPage));
    }

    /// <summary>
    /// The Folders tab's rows from <paramref name="list"/>, the listed meetings matching the search and filter, newest
    /// first (macOS <c>FolderTree.init</c>); <paramref name="filtering"/>: a search or filter is active.
    /// </summary>
    private LibraryFolderTree FolderTree(IReadOnlyList<Conversation> list, bool filtering)
    {
        var organize = Organize;
        var folders = organize.Folders;
        var listIds = list.Select(c => c.Id).ToHashSet();
        // A meeting in several folders (a hand-edited file) is listed in the first one.
        var ownFolder = new Dictionary<Guid, Guid>();
        foreach (var folder in folders.Folders)
        {
            foreach (var id in folder.ConversationIDs) ownFolder.TryAdd(id, folder.Id);
        }
        var own = new Dictionary<Guid, List<Conversation>>();
        foreach (var conversation in list)
        {
            if (!ownFolder.TryGetValue(conversation.Id, out var folderId)) continue;
            if (!own.TryGetValue(folderId, out var cards)) own[folderId] = cards = [];
            cards.Add(conversation);
        }
        // A folder whose parent is unknown (a hand-edited file) is listed at the top level, as in Settings.
        var ids = folders.Folders.Select(f => f.Id).ToHashSet();
        var children = folders.Folders.ToLookup(f => f.ParentID is { } parent && ids.Contains(parent) ? parent : (Guid?)null);
        var rows = new List<LibraryFolderRow>();
        var seen = new HashSet<Guid>();
        void Visit(Guid? parentId, int depth)
        {
            foreach (var folder in children[parentId].OrderBy(f => f.Name, FolderNameOrder))
            {
                if (!seen.Add(folder.Id)) continue;
                var count = folders.ConversationIDs(folder.Id, listIds).Count;
                if (filtering && count == 0) continue;
                var expanded = _expandedFolders.Contains(folder.Id);
                rows.Add(new LibraryFolderRow(
                    LibraryFolderRowKind.Folder, folder.Id, folder.Id, depth, folder.Name, count, expanded));
                if (!expanded) continue;
                Visit(folder.Id, depth + 1);
                if (!own.TryGetValue(folder.Id, out var cards)) continue;
                foreach (var card in cards)
                {
                    rows.Add(new LibraryFolderRow(LibraryFolderRowKind.Card, card.Id, folder.Id, depth, Conversation: card));
                }
            }
        }
        Visit(null, 1);
        foreach (var smart in folders.SmartFolders.OrderBy(s => s.Name, FolderNameOrder))
        {
            var matches = list.Where(c => smart.Filter.Matches(c, organize)).ToList();
            if (filtering && matches.Count == 0) continue;
            var expanded = _expandedFolders.Contains(smart.Id);
            rows.Add(new LibraryFolderRow(
                LibraryFolderRowKind.SmartFolder, smart.Id, smart.Id, 1, smart.Name, matches.Count, expanded));
            if (!expanded) continue;
            foreach (var card in matches)
            {
                rows.Add(new LibraryFolderRow(LibraryFolderRowKind.Card, card.Id, smart.Id, 1, Conversation: card));
            }
        }
        var empty = folders.Folders.Count == 0 && folders.SmartFolders.Count == 0;
        return new LibraryFolderTree(rows, !filtering && empty, filtering && rows.Count == 0, list.Count);
    }

    /// <summary>A refused organize action to tell the user about (e.g. the 5-tag cap); null = nothing to say.</summary>
    public string? OrganizeNotice
    {
        get => _organizeNotice;
        set => SetProperty(ref _organizeNotice, value);
    }

    /// <summary>
    /// Launch: follows the store's changes, then reads <c>tags.json</c> and <c>folders.json</c> on the store's thread (off
    /// the UI thread). Subscribed first, so a change made meanwhile is not missed.
    /// </summary>
    private async Task ObserveOrganizeAsync()
    {
        // Raised while the store is busy: only dispatched, never calling the store back.
        OrganizeStore.Changed += next => Post(() =>
        {
            _organizeChanged = true;
            Organize = next;
        });
        try
        {
            var snapshot = await OrganizeStore.SnapshotAsync();
            if (!_closing && !_organizeChanged) Organize = snapshot;
        }
        catch (Exception e)
        {
            AppLog.Error("organize", $"could not read the tags and folders: {AppLog.Describe(e)}");
        }
    }

    /// <summary>
    /// The delete path, for conversations moved to the Recycle Bin as a whole: drops them from the organize queue and
    /// from every tag and folder.
    /// </summary>
    internal async Task OrganizeConversationsDeletedAsync(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0) return;
        _organizeWaiting.RemoveAll(request => ids.Contains(request.Id));
        try
        {
            await OrganizeStore.RemoveConversationsAsync(ids);
        }
        catch (Exception e)
        {
            AppLog.Error("organize", $"could not remove deleted conversations: {AppLog.Describe(e)}");
        }
    }

    // Tags

    /// <summary>
    /// The new tag's id, with the next palette color; the existing tag's id when one has the name (ignoring case). Null
    /// when the name is empty or the change could not be saved.
    /// </summary>
    public Task<Guid?> CreateTagAsync(string name, string description = "") =>
        ChangeOrganizeAsync("create a tag", o => o.Tags.Create(name, description)?.Id);

    /// <summary>False when the name is empty, another tag has it, or the change could not be saved.</summary>
    public Task<bool> RenameTagAsync(Guid id, string name) =>
        ChangeOrganizeAsync($"rename tag {id}", o => o.Tags.Rename(id, name));

    public Task SetTagDescriptionAsync(Guid id, string description) =>
        ChangeOrganizeAsync($"set the description of tag {id}", o => o.Tags.SetDescription(id, description));

    public Task SetTagColorAsync(Guid id, string color) =>
        ChangeOrganizeAsync($"set the color of tag {id}", o => o.Tags.SetColor(id, color));

    public Task DeleteTagAsync(Guid id) => ChangeOrganizeAsync($"delete tag {id}", o => o.Tags.Delete(id));

    /// <summary>
    /// Moves the source's meetings and its place in the smart folders and <see cref="LibraryFilter"/> to the target, then
    /// deletes the source (macOS <c>mergeTag</c>). The filter stays as it is when one of them is gone or the change could
    /// not be saved.
    /// </summary>
    public async Task MergeTagAsync(Guid source, Guid target)
    {
        if (!await ChangeOrganizeAsync($"merge tag {source} into {target}", o => o.MergeTag(source, target)) || _closing) return;
        // A copy, assigned back: the property raises the list's update.
        var filter = LibraryFilter;
        filter.ReplaceTag(source, target);
        LibraryFilter = filter;
    }

    /// <summary>
    /// Gives the tag to the conversations; returns those skipped because they already have 5 tags. For a single
    /// conversation, a skip also sets <see cref="OrganizeNotice"/>.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> AssignTagAsync(Guid tagId, IReadOnlyList<Guid> conversationIds)
    {
        var skipped = await ChangeOrganizeAsync($"assign tag {tagId}", o => o.Tags.Assign(tagId, conversationIds)) ?? [];
        if (conversationIds.Count == 1 && skipped.Count > 0) OrganizeNotice = Loc.T("This meeting already has 5 tags.");
        return skipped;
    }

    public Task UnassignTagAsync(Guid tagId, IReadOnlyList<Guid> conversationIds) =>
        ChangeOrganizeAsync($"unassign tag {tagId}", o => o.Tags.Unassign(tagId, conversationIds));

    // Folders

    /// <summary>
    /// The new folder's id, at the top level (<paramref name="parentId"/> null) or as a subfolder. Null when the name is
    /// empty, a sibling has it, the parent is unknown or already at the maximum depth, or the change could not be saved.
    /// </summary>
    public Task<Guid?> CreateFolderAsync(string name, Guid? parentId = null) =>
        ChangeOrganizeAsync("create a folder", o => o.Folders.Create(name, parentId)?.Id);

    /// <summary>False when the name is empty, a sibling has it, or the change could not be saved.</summary>
    public Task<bool> RenameFolderAsync(Guid id, string name) =>
        ChangeOrganizeAsync($"rename folder {id}", o => o.Folders.Rename(id, name));

    public Task SetFolderDescriptionAsync(Guid id, string description) =>
        ChangeOrganizeAsync($"set the description of folder {id}", o => o.Folders.SetDescription(id, description));

    /// <summary>
    /// Moves the folder under <paramref name="parentId"/> (null = top level). False when the move is not allowed (into
    /// itself or a subfolder, too deep, a sibling has its name) or could not be saved.
    /// </summary>
    public Task<bool> MoveFolderAsync(Guid id, Guid? parentId) =>
        ChangeOrganizeAsync($"move folder {id}", o => o.Folders.Move(id, parentId));

    /// <summary>
    /// Its meetings become unfiled; its subfolders move up one level. The default folder setting is cleared when it was
    /// this folder (only this one: its subfolders stay).
    /// </summary>
    public async Task DeleteFolderAsync(Guid id)
    {
        if (!await ChangeOrganizeAsync($"delete folder {id}", o =>
        {
            o.Folders.Delete(id);
            return true;
        })) return;
        ApplySettings(Settings.ClearingDefaultFolder(new HashSet<Guid> { id }));
    }

    /// <summary>Files the meetings in the folder (out of any other one); null unfiles them.</summary>
    public Task MoveConversationsAsync(IReadOnlyList<Guid> ids, Guid? folderId) =>
        ChangeOrganizeAsync("move conversations to a folder", o => o.Folders.MoveConversations(ids, folderId));

    /// <summary>
    /// A new meeting (a recording or an imported file) goes into the default folder (macOS <c>fileNewMeeting</c>), per
    /// <see cref="LibraryFolders.FolderForNewMeeting"/>, decided on the store's current folders with the settings of now.
    /// </summary>
    private void FileNewMeeting(Guid id)
    {
        var settings = Settings;
        _ = ChangeOrganizeAsync($"file new meeting {id}", organize =>
        {
            if (organize.Folders.FolderForNewMeeting(settings) is not { } folderId) return;
            organize.Folders.MoveConversations([id], folderId);
        });
    }

    // Smart folders

    /// <summary>The new smart folder's id. Null when the name is empty or the change could not be saved.</summary>
    public Task<Guid?> SaveSmartFolderAsync(string name, LibraryFilter filter) =>
        ChangeOrganizeAsync("save a smart folder", o => o.Folders.SaveSmartFolder(name, filter)?.Id);

    /// <summary>False when the name is empty or the change could not be saved.</summary>
    public Task<bool> RenameSmartFolderAsync(Guid id, string name) =>
        ChangeOrganizeAsync($"rename smart folder {id}", o => o.Folders.RenameSmartFolder(id, name));

    public Task UpdateSmartFolderAsync(Guid id, LibraryFilter filter) =>
        ChangeOrganizeAsync($"update smart folder {id}", o => o.Folders.UpdateSmartFolder(id, filter));

    public Task DeleteSmartFolderAsync(Guid id) =>
        ChangeOrganizeAsync($"delete smart folder {id}", o => o.Folders.DeleteSmartFolder(id));

    // Organize with AI

    /// <summary>An organize run of one meeting, waiting in the queue or running (macOS <c>OrganizeRequest</c>). On the UI thread.</summary>
    private sealed class OrganizeRequest(Guid id, OrganizePart parts, bool manual, Guid? folderAtQueue)
    {
        public Guid Id { get; } = id;

        public OrganizePart Parts { get; set; } = parts;

        /// <summary>Asked for with "Organize with AI": its errors show, and the Organize toggles do not matter.</summary>
        public bool Manual { get; set; } = manual;

        /// <summary>
        /// The meeting's folder when it was queued (null = in no folder): the AI's folder is applied only while the meeting
        /// is still there.
        /// </summary>
        public Guid? FolderAtQueue { get; set; } = folderAtQueue;
    }

    /// <summary>Organize runs waiting for their turn, first in, first out, at most one per meeting (macOS <c>organizeQueue.waiting</c>).</summary>
    private readonly List<OrganizeRequest> _organizeWaiting = [];

    /// <summary>The run being prepared or running (macOS <c>organizeQueue.running</c>).</summary>
    private OrganizeRequest? _organizeRunning;

    /// <summary>
    /// After a transcription: queues the parts the Organize settings turn on that the meeting still lacks (a title when
    /// neither the user nor the AI named it, tags when it has none, a folder when it is in none and one exists) (macOS
    /// <c>autoOrganize</c>). Nothing without an Organize provider. Never throws.
    /// </summary>
    private async Task AutoOrganizeAsync(Guid id)
    {
        var settings = Settings;
        if (_closing || ProvidersModel.OrganizeProvider is null
            || !(settings.OrganizeNamesMeetings || settings.OrganizeTagsMeetings || settings.OrganizeFilesMeetings)) return;
        // The store's state, read from disk on first use, never the UI copy that may not be loaded yet.
        if (await OrganizeSnapshotAsync() is not { } snapshot || _closing) return;
        if (_services.Library.Conversations.FirstOrDefault(c => c.Id == id) is not { HasTranscript: true } conversation) return;
        var parts = AutomaticParts(conversation, snapshot);
        if (parts == OrganizePart.None) return;
        EnqueueOrganize(new OrganizeRequest(id, parts, false, snapshot.Folders.FolderID(id)));
    }

    /// <summary>
    /// "Organize with AI": queues <paramref name="parts"/> for each meeting, whatever the Organize toggles, but never its
    /// Title for a meeting the user named (macOS <c>organizeWithAI</c>). Nothing without an Organize provider.
    /// </summary>
    public async Task OrganizeWithAIAsync(IReadOnlyList<Guid> ids, OrganizePart parts)
    {
        if (_closing || ProvidersModel.OrganizeProvider is null || parts == OrganizePart.None) return;
        if (await OrganizeSnapshotAsync() is not { } snapshot || _closing) return;
        var conversations = _services.Library.Conversations;
        foreach (var id in ids)
        {
            if (conversations.FirstOrDefault(c => c.Id == id) is not { HasTranscript: true } conversation) continue;
            var wanted = conversation.CustomTitle ? parts & ~OrganizePart.Title : parts;
            if (wanted == OrganizePart.None) continue;
            EnqueueOrganize(new OrganizeRequest(id, wanted, true, snapshot.Folders.FolderID(id)));
        }
    }

    /// <summary>Whether a queued or running organize run names meeting <paramref name="id"/>, so the first summary does not.</summary>
    private bool OrganizeNamesSoon(Guid id) =>
        _organizeWaiting.Prepend(_organizeRunning)
            .Any(request => request is not null && request.Id == id && request.Parts.HasFlag(OrganizePart.Title));

    /// <summary>
    /// Starts the first waiting run whose meeting has no AI job, unless a run is under way; a run whose meeting has one
    /// goes to the end of the queue (macOS <c>pumpOrganizeQueue</c>). One pass at most: when every meeting has a job, the
    /// next <see cref="EndAIJob"/> calls this again.
    /// </summary>
    private void PumpOrganizeQueue()
    {
        if (_closing || _organizeRunning is not null) return;
        for (var remaining = _organizeWaiting.Count; remaining > 0; remaining--)
        {
            var request = _organizeWaiting[0];
            _organizeWaiting.RemoveAt(0);
            if (AIJobs.EntryFor(request.Id) is not null)
            {
                _organizeWaiting.Add(request);
                continue;
            }
            _organizeRunning = request;
            _ = RunOrganizeAsync(request);
            return;
        }
    }

    /// <summary>
    /// Adds the run to the queue, its parts merged into the meeting's waiting run if there is one, then starts the next
    /// run if none is under way (macOS <c>enqueueOrganize</c>).
    /// </summary>
    private void EnqueueOrganize(OrganizeRequest request)
    {
        if (_closing || _deletingConversationIds.Contains(request.Id)) return;
        if (_organizeWaiting.Find(r => r.Id == request.Id) is { } waiting)
        {
            waiting.Parts |= request.Parts;
            waiting.Manual |= request.Manual;
            if (request.Parts.HasFlag(OrganizePart.Folder)) waiting.FolderAtQueue = request.FolderAtQueue;
        }
        else
        {
            _organizeWaiting.Add(request);
        }
        PumpOrganizeQueue();
    }

    /// <summary>The parts an automatic run asks for, from the Organize toggles and the meeting's state.</summary>
    private OrganizePart AutomaticParts(Conversation conversation, Organize snapshot)
    {
        var settings = Settings;
        var parts = OrganizePart.None;
        if (settings.OrganizeNamesMeetings && !conversation.CustomTitle && !conversation.AiTitled) parts |= OrganizePart.Title;
        if (settings.OrganizeTagsMeetings && snapshot.Tags.TagIDs(conversation.Id).Count == 0) parts |= OrganizePart.Tags;
        if (settings.OrganizeFilesMeetings && snapshot.Folders.FolderID(conversation.Id) is null
            && snapshot.Folders.Folders.Count > 0) parts |= OrganizePart.Folder;
        return parts;
    }

    /// <summary>The store's tags and folders; null (logged) when they could not be read.</summary>
    private async Task<Organize?> OrganizeSnapshotAsync()
    {
        try
        {
            return await OrganizeStore.SnapshotAsync();
        }
        catch (Exception e)
        {
            AppLog.Error("organize", $"could not read the tags and folders: {AppLog.Describe(e)}");
            return null;
        }
    }

    /// <summary>
    /// Runs <paramref name="request"/> (<see cref="_organizeRunning"/>) as the meeting's AI job (<see cref="AIJobs"/> kind
    /// <see cref="AIJobTable.Kind.Title"/>, so a delete cancels it first), then frees the queue (macOS <c>runOrganize</c>).
    /// Back to the end of the queue when a summary or question took the meeting's slot meanwhile. An automatic run checks
    /// its parts again: the settings or the meeting may have changed while it waited.
    /// </summary>
    private async Task RunOrganizeAsync(OrganizeRequest request)
    {
        var id = request.Id;
        var snapshot = await OrganizeSnapshotAsync();
        if (_closing) return;
        // Read after the await: the view model's copy may lag the library's reload.
        var conversation = _services.Library.Conversations.FirstOrDefault(c => c.Id == id);
        if (snapshot is null || conversation is not { HasTranscript: true } || _deletingConversationIds.Contains(id)
            || ProvidersModel.OrganizeProvider is not { } provider)
        {
            EndOrganize();
            return;
        }
        var parts = request.Parts;
        if (request.Manual)
        {
            if (conversation.CustomTitle) parts &= ~OrganizePart.Title;
        }
        else
        {
            parts &= AutomaticParts(conversation, snapshot);
        }
        var tagSlots = LibraryTags.MaxTagsPerConversation - snapshot.Tags.TagIDs(id).Count;
        var createsTags = Settings.OrganizeCreatesTags;
        // Without new tags and with none to pick, there is nothing to ask for.
        if (tagSlots <= 0 || (!createsTags && snapshot.Tags.Tags.Count == 0)) parts &= ~OrganizePart.Tags;
        if (snapshot.Folders.Folders.Count == 0) parts &= ~OrganizePart.Folder;
        if (parts == OrganizePart.None)
        {
            EndOrganize();
            return;
        }
        if (AIJobs.EntryFor(id) is not null)
        {
            _organizeRunning = null;
            EnqueueOrganize(request);
            return;
        }
        var members = Conversations.Select(c => c.Id).ToHashSet();
        IReadOnlyList<(string Name, string Description)> tags = snapshot.Tags.Tags
            .Select(tag => (Tag: tag, Uses: snapshot.Tags.Count(tag.Id, members)))
            .OrderByDescending(t => t.Uses)
            .ThenBy(t => t.Tag.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(t => (t.Tag.Name, t.Tag.Description))
            .ToList();
        var folders = snapshot.Folders.Folders
            .Select(folder => (folder.Id, Path: snapshot.Folders.Path(folder.Id), folder.Description))
            .Where(f => f.Path is not null)
            .Select(f => (f.Id, Path: f.Path!, f.Description))
            .OrderBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        // Read on the UI thread: the settings and the provider configs belong to it.
        var model = ProvidersModel.AIModelFor(provider, AIPurpose.Organize);
        var config = provider.Kind == AIProviderKind.InApp ? null : ProvidersModel.Config(provider.Id);
        var language = Settings.SummaryLanguage;
        var job = new AIJob(AIJobKind.Organize, null);
        // No await since the slot check: nothing took it meanwhile.
        AddAIJob(id, AIJobTable.Kind.Title, provider.Kind == AIProviderKind.InApp, job);
        job.Work = OrganizeJobAsync(
            request, conversation, parts, tagSlots, tags, createsTags, folders, provider, config, model, language, job);
    }

    /// <summary>
    /// The job of <see cref="RunOrganizeAsync"/>: makes the client and reads the transcript off the UI thread, asks the AI,
    /// applies its answer, then frees the queue and ends the job. Errors of an automatic run are only logged; a manual
    /// run's show as its AI error. A Stop, a delete or the app's quit cancels it, silently.
    /// </summary>
    private async Task OrganizeJobAsync(
        OrganizeRequest request, Conversation conversation, OrganizePart parts, int tagSlots,
        IReadOnlyList<(string Name, string Description)> tags, bool createsTags,
        IReadOnlyList<(Guid Id, string Path, string Description)> folders, AIProviderInfo provider,
        ProviderConfig? config, string model, string language, AIJob job)
    {
        var id = request.Id;
        var cancel = job.Cancel;
        // A Stop or a delete (the job's own token) and the app's quit end it.
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token, _aiLifetime.Token);
        var token = linked.Token;
        try
        {
            ILLMProvider? client;
            try
            {
                client = await Task.Run(() => MakeClient(provider, config), token);
            }
            catch (ModelStoreException e) when (e.Kind == ModelStoreError.ChecksumMismatch)
            {
                OrganizeFailed(request, $"{provider.Id} failed its integrity check",
                    Loc.Format("%@ failed its integrity check. Download it again.", provider.Name));
                return;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                OrganizeFailed(request, $"could not make the client of {provider.Id}: {AppLog.Describe(e)}",
                    Loc.Format("%@: %@", provider.Name, ProvidersViewModel.ShortMessage(e)));
                return;
            }
            if (client is null)
            {
                if (!token.IsCancellationRequested && !_closing)
                {
                    OrganizeFailed(request, $"{provider.Id} is not available", Loc.Format("%@ is not available.", provider.Name));
                }
                return;
            }
            var transcript = await Task.Run(() => Transcript.Read(conversation.Folder), token);
            // A Stop or a delete during the read: no AI job is built.
            token.ThrowIfCancellationRequested();
            var answer = await _services.AI.OrganizeAsync(
                transcript, conversation, parts, tagSlots, tags, folders.Select(f => (f.Path, f.Description)).ToList(),
                client, model, language, token, job.JobId, createsTags);
            if (answer is not null)
            {
                // Matched against the folders the prompt was built from.
                var folderId = answer.FolderPath is { } path
                    ? folders.Where(f => f.Path == path).Select(f => (Guid?)f.Id).FirstOrDefault()
                    : null;
                await ApplyOrganizeAsync(answer, folderId, parts, request, conversation, token);
            }
        }
        catch (Exception e) when (!token.IsCancellationRequested && !_closing && !_deletingConversationIds.Contains(id))
        {
            AppLog.Error("ai", $"could not organize conversation {id}: {AppLog.Describe(e)}");
            if (request.Manual) AIError = new AIErrorInfo(id, e.Message);
        }
        catch (Exception)
        {
            // Stopped, deleted or quitting: nothing to tell.
        }
        finally
        {
            linked.Dispose();
            cancel.Dispose();
            if (!_closing)
            {
                // Freed before the job ends: EndAIJob starts the next run.
                _organizeRunning = null;
                EndAIJob(id, job);
            }
        }
    }

    /// <summary>Logs why <paramref name="request"/> could not run; a manual run also shows <paramref name="message"/> as its AI error.</summary>
    private void OrganizeFailed(OrganizeRequest request, string log, string message)
    {
        AppLog.Error("ai", $"could not organize conversation {request.Id}: {log}");
        if (request.Manual && !_closing) AIError = new AIErrorInfo(request.Id, message);
    }

    /// <summary>Frees the queue from a run that started no job, and starts the next one.</summary>
    private void EndOrganize()
    {
        _organizeRunning = null;
        PumpOrganizeQueue();
    }

    /// <summary>
    /// Applies what the AI gave for <paramref name="parts"/>, each step only while the run is not cancelled and the meeting
    /// is not being deleted (macOS <c>applyOrganize</c>): the title (with the date first when
    /// <see cref="AppSettings.OrganizeTitleDate"/> is on; never over the user's), the tags (existing ones by name, new ones
    /// with the AI's description and the next palette color while <see cref="AppSettings.OrganizeCreatesTags"/> is on, up
    /// to 5), and the folder (<paramref name="folderId"/>, the AI's pick; only while the meeting is still in the folder it
    /// was in when queued, so a move by the user wins).
    /// </summary>
    private async Task ApplyOrganizeAsync(
        OrganizeAnswer answer, Guid? folderId, OrganizePart parts, OrganizeRequest request, Conversation conversation,
        CancellationToken token)
    {
        var id = conversation.Id;
        bool Wanted() => !token.IsCancellationRequested && !_closing && !_deletingConversationIds.Contains(id);
        if (parts.HasFlag(OrganizePart.Title) && answer.Title is { } title && Wanted())
        {
            if (Settings.OrganizeTitleDate)
            {
                title = conversation.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " " + title;
            }
            try
            {
                await _services.Library.ApplyAITitleAsync(id, title);
            }
            catch (Exception e)
            {
                AppLog.Error("ai", $"could not title conversation {id}: {AppLog.Describe(e)}");
                if (request.Manual && !_closing) AIError = new AIErrorInfo(id, e.Message);
            }
        }
        if (parts.HasFlag(OrganizePart.Tags) && answer.Tags.Count > 0 && Wanted())
        {
            var (names, descriptions) = (answer.Tags, answer.NewTagDescriptions);
            // Read now: the user may have turned it off during the run.
            var createsTags = Settings.OrganizeCreatesTags;
            await ChangeOrganizeAsync($"tag conversation {id}", organize =>
            {
                foreach (var name in names)
                {
                    if (organize.Tags.TagIDs(id).Count >= LibraryTags.MaxTagsPerConversation) break;
                    var tag = organize.Tags.Tag(name);
                    // No description: it was an existing tag, merged, renamed or deleted during the run.
                    if (tag is null && createsTags && descriptions.TryGetValue(name, out var description))
                    {
                        tag = organize.Tags.Create(name, description);
                    }
                    if (tag is not null) organize.Tags.Assign(tag.Id, [id]);
                }
            });
        }
        if (parts.HasFlag(OrganizePart.Folder) && folderId is { } target && Wanted())
        {
            var queuedIn = request.FolderAtQueue;
            await ChangeOrganizeAsync($"file conversation {id}", organize =>
            {
                // The user filed it elsewhere meanwhile: their choice stays.
                if (organize.Folders.FolderID(id) != queuedIn) return;
                organize.Folders.MoveConversations([id], target);
            });
        }
    }

    // Store

    /// <summary><paramref name="change"/> applied and saved by the store; default (logged) when it could not be saved.</summary>
    private async Task<T?> ChangeOrganizeAsync<T>(string action, Func<Organize, T> change)
    {
        try
        {
            return await OrganizeStore.MutateAsync(change);
        }
        catch (Exception e)
        {
            AppLog.Error("organize", $"could not {action}: {AppLog.Describe(e)}");
            return default;
        }
    }

    /// <inheritdoc cref="ChangeOrganizeAsync{T}"/>
    private Task ChangeOrganizeAsync(string action, Action<Organize> change) => ChangeOrganizeAsync(action, o =>
    {
        change(o);
        return true;
    });
}
