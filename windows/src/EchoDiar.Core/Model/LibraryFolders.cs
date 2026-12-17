using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using EchoDiar.Core.Json;
using EchoDiar.Core.Settings;

namespace EchoDiar.Core.Model;

/// <summary>
/// One library folder: a name, a description (sent to the AI), an optional parent folder, and the meetings filed in it
/// (Swift <c>LibraryFolder</c>). <c>id</c> and <c>name</c> are required when read; every other key is optional.
/// </summary>
public sealed record LibraryFolder
{
    [JsonPropertyName("id")] public required Guid Id { get; set; }
    [JsonPropertyName("name")] public required string Name { get; set; }

    /// <summary>Stored as <c>description</c>, omitted when empty.</summary>
    [JsonIgnore] public string Description { get; set; } = "";

    [JsonInclude, JsonPropertyName("description")]
    private string? StoredDescription
    {
        get => Description.Length == 0 ? null : Description;
        set => Description = value ?? "";
    }

    /// <summary>Null for a top-level folder, and then omitted from the file.</summary>
    [JsonPropertyName("parentID")] public Guid? ParentID { get; set; }
    [JsonPropertyName("conversationIDs")] public List<Guid> ConversationIDs { get; set; } = [];
}

/// <summary>
/// A saved filter shown as a folder (Swift <c>SmartFolder</c>). <c>id</c> and <c>name</c> are required when read; a
/// missing filter is the empty filter.
/// </summary>
public sealed record SmartFolder
{
    [JsonPropertyName("id")] public required Guid Id { get; set; }
    [JsonPropertyName("name")] public required string Name { get; set; }
    [JsonPropertyName("filter")] public LibraryFilter Filter { get; set; } = new();
}

/// <summary>
/// The <c>folders.json</c> file format, version 1, in the Conversations root: the folder tree with its meetings, and the
/// smart folders (Swift <c>LibraryFolders</c>). Written like <c>tags.json</c> (<see cref="SwiftJson"/>: sorted keys,
/// indented, atomic). A missing file reads as no folders; unknown keys are skipped. Sibling names are unique (ignoring
/// case), so a folder's <see cref="Path"/> identifies it. Pure operations; it never touches the disk except in
/// <see cref="Read"/> and <see cref="Write"/>.
/// </summary>
public sealed record LibraryFolders : IJsonOnDeserialized
{
    public const string FileName = "folders.json";
    /// <summary>A top-level folder is depth 1.</summary>
    public const int MaxDepth = 3;
    public const string PathSeparator = " / ";

    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("folders")] public List<LibraryFolder> Folders { get; set; } = [];
    [JsonPropertyName("smartFolders")] public List<SmartFolder> SmartFolders { get; set; } = [];

    // A hand-edited or synced file gets the editing rules: names normalized, descriptions trimmed, an entry whose name is
    // empty once normalized skipped (the children of a skipped folder become top-level). Names that collide once
    // normalized are kept (only a hand edit makes them).
    void IJsonOnDeserialized.OnDeserialized()
    {
        var skipped = Folders.Where(f => NormalizedName(f.Name) is null).Select(f => f.Id).ToHashSet();
        Folders.RemoveAll(f => NormalizedName(f.Name) is null);
        foreach (var folder in Folders)
        {
            folder.Name = NormalizedName(folder.Name)!;
            folder.Description = Trimmed(folder.Description);
            if (folder.ParentID is { } parent && skipped.Contains(parent)) folder.ParentID = null;
        }
        SmartFolders.RemoveAll(s => NormalizedName(s.Name) is null);
        foreach (var smart in SmartFolders) smart.Name = NormalizedName(smart.Name)!;
    }

    // Names

    /// <summary>
    /// A folder or smart-folder name as stored: whitespace collapsed to single spaces and trimmed, control characters
    /// and <c>/</c> removed (paths join names with " / "), in Unicode NFC. Null when nothing is left.
    /// </summary>
    public static string? NormalizedName(string name)
    {
        var cleaned = new StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
        {
            if (IsWhitespaceOrNewline(rune)) cleaned.Append(' ');
            else if (rune.Value != '/' && Rune.GetUnicodeCategory(rune) != UnicodeCategory.Control)
                cleaned.Append(rune.ToString());
        }
        var result = string.Join(' ',
            cleaned.ToString().Normalize(NormalizationForm.FormC).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return result.Length == 0 ? null : result;
    }

    /// <summary>Foundation <c>CharacterSet.whitespacesAndNewlines</c>.</summary>
    private static bool IsWhitespaceOrNewline(Rune rune) => rune.IsBmp && IsWhitespaceOrNewline((char)rune.Value);

    private static bool IsWhitespaceOrNewline(char c) =>
        FoundationCharacters.IsWhitespace(c) || Array.IndexOf(FoundationCharacters.Newlines, c) >= 0;

    private static string Trimmed(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && IsWhitespaceOrNewline(text[start])) start++;
        while (end > start && IsWhitespaceOrNewline(text[end - 1])) end--;
        return text[start..end];
    }

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a folder under <paramref name="parentID"/>, other than <paramref name="except"/>, has the name (ignoring case).</summary>
    private bool NameTaken(string name, Guid? parentID, Guid? except = null) =>
        Folders.Any(f => f.Id != except && f.ParentID == parentID && SameName(f.Name, name));

    /// <summary><c>name</c>, or <c>name (2)</c>, <c>name (3)</c>, … : the first one no folder under <paramref name="parentID"/> other than <paramref name="except"/> has.</summary>
    private string FreeName(string name, Guid? parentID, Guid except)
    {
        if (!NameTaken(name, parentID, except)) return name;
        var suffix = 2;
        while (NameTaken($"{name} ({suffix})", parentID, except)) suffix++;
        return $"{name} ({suffix})";
    }

    // Tree

    private LibraryFolder? Find(Guid id) => Folders.FirstOrDefault(f => f.Id == id);

    /// <summary>
    /// The folder and its parents, top-level first. Empty for an unknown id. A parent cycle in a hand-edited file stops
    /// at the first repeat.
    /// </summary>
    private List<LibraryFolder> Ancestry(Guid id)
    {
        var chain = new List<LibraryFolder>();
        var seen = new HashSet<Guid>();
        Guid? next = id;
        while (next is { } current && seen.Add(current) && Find(current) is { } folder)
        {
            chain.Add(folder);
            next = folder.ParentID;
        }
        chain.Reverse();
        return chain;
    }

    /// <summary>1 for a top-level folder, 0 for an unknown id.</summary>
    public int Depth(Guid id) => Ancestry(id).Count;

    /// <summary>The names from the top-level folder down, joined with " / ". Null for an unknown id.</summary>
    public string? Path(Guid id)
    {
        var chain = Ancestry(id);
        return chain.Count == 0 ? null : string.Join(PathSeparator, chain.Select(f => f.Name));
    }

    /// <summary>Every folder below this one, depth-first in folder order; the folder itself is not included.</summary>
    public List<Guid> Descendants(Guid id)
    {
        var result = new List<Guid>();
        var seen = new HashSet<Guid> { id };
        void Visit(Guid parentID)
        {
            foreach (var folder in Folders)
            {
                if (folder.ParentID != parentID || !seen.Add(folder.Id)) continue;
                result.Add(folder.Id);
                Visit(folder.Id);
            }
        }
        Visit(id);
        return result;
    }

    // Editing

    /// <summary>
    /// A new folder under <paramref name="parentID"/> (null = top level). Null when the name is empty once normalized,
    /// the parent is unknown, the folder would be deeper than <see cref="MaxDepth"/>, or a sibling already has the name
    /// (ignoring case).
    /// </summary>
    public LibraryFolder? Create(string name, Guid? parentID = null)
    {
        if (NormalizedName(name) is not { } normalized) return null;
        if (parentID is { } parent && (Find(parent) is null || Depth(parent) >= MaxDepth)) return null;
        if (NameTaken(normalized, parentID)) return null;
        var folder = new LibraryFolder { Id = Guid.NewGuid(), Name = normalized, ParentID = parentID };
        Folders.Add(folder);
        return folder;
    }

    /// <summary>False when the folder is unknown, the name is empty once normalized, or a sibling has it (ignoring case).</summary>
    public bool Rename(Guid id, string name)
    {
        if (Find(id) is not { } folder || NormalizedName(name) is not { } normalized
            || NameTaken(normalized, folder.ParentID, id)) return false;
        folder.Name = normalized;
        return true;
    }

    /// <summary>Trimmed.</summary>
    public void SetDescription(Guid id, string description)
    {
        if (Find(id) is { } folder) folder.Description = Trimmed(description);
    }

    /// <summary>
    /// Moves the folder, with its subfolders and meetings, under <paramref name="parentID"/> (null = top level). False
    /// when either folder is unknown, the parent is the folder or one of its subfolders, the subtree would end deeper
    /// than <see cref="MaxDepth"/>, or the new parent already has a child with the folder's name (ignoring case).
    /// </summary>
    public bool Move(Guid id, Guid? parentID)
    {
        if (Find(id) is not { } folder) return false;
        var subtree = Descendants(id);
        if (parentID is { } parent && (parent == id || subtree.Contains(parent) || Find(parent) is null)) return false;
        var ownDepth = Depth(id);
        var height = subtree.Select(Depth).DefaultIfEmpty(ownDepth).Max() - ownDepth + 1;
        var parentDepth = parentID is { } p ? Depth(p) : 0;
        if (parentDepth + height > MaxDepth || NameTaken(folder.Name, parentID, id)) return false;
        folder.ParentID = parentID;
        return true;
    }

    /// <summary>
    /// Removes the folder. Its meetings become unfiled; its subfolders move up one level (to its parent) with their
    /// meetings, a subfolder whose name a new sibling has taking the first free " (2)", " (3)", … suffix. Smart folders
    /// filtered on it lose that folder condition.
    /// </summary>
    public void Delete(Guid id)
    {
        if (Find(id) is not { } deleted) return;
        var parentID = deleted.ParentID;
        Folders.Remove(deleted);
        foreach (var child in Folders.Where(f => f.ParentID == id).ToList())
        {
            child.Name = FreeName(child.Name, parentID, child.Id);
            child.ParentID = parentID;
        }
        var condition = FolderCondition.Folder(id);
        foreach (var smart in SmartFolders.Where(s => s.Filter.Folder == condition))
            smart.Filter = smart.Filter with { Folder = null };
    }

    // Memberships

    /// <summary>
    /// Files the meetings in the folder, taking them out of any other one (a meeting is in at most one folder). Null
    /// unfiles them. An unknown folder changes nothing.
    /// </summary>
    public void MoveConversations(IEnumerable<Guid> ids, Guid? folderID)
    {
        LibraryFolder? target = null;
        if (folderID is { } id && (target = Find(id)) is null) return;
        var moved = ids.ToList();
        var movedSet = moved.ToHashSet();
        foreach (var folder in Folders) folder.ConversationIDs.RemoveAll(movedSet.Contains);
        if (target is null) return;
        foreach (var conversationID in moved)
        {
            if (!target.ConversationIDs.Contains(conversationID)) target.ConversationIDs.Add(conversationID);
        }
    }

    /// <summary>The meeting's folder, null when it is unfiled.</summary>
    public Guid? FolderID(Guid conversationID) =>
        Folders.FirstOrDefault(f => f.ConversationIDs.Contains(conversationID))?.Id;

    /// <summary>
    /// The folder a new meeting (recording or imported file) is filed in: the settings'
    /// <see cref="AppSettings.DefaultFolderID"/>. Null when it is unset or no longer a folder here, and while
    /// <see cref="AppSettings.OrganizeFilesMeetings"/> is on (the AI files the meeting after transcription).
    /// </summary>
    public Guid? FolderForNewMeeting(AppSettings settings) =>
        !settings.OrganizeFilesMeetings && settings.DefaultFolderID is { } id && Find(id) is not null ? id : null;

    /// <summary>
    /// The meetings in the folder and its subfolders among <paramref name="conversationIDs"/> only, so stale ids never
    /// inflate a count. Empty for an unknown folder.
    /// </summary>
    public HashSet<Guid> ConversationIDs(Guid folderID, IReadOnlySet<Guid> conversationIDs)
    {
        var result = new HashSet<Guid>();
        if (Find(folderID) is null) return result;
        var tree = Descendants(folderID).Append(folderID).ToHashSet();
        foreach (var folder in Folders.Where(f => tree.Contains(f.Id)))
            result.UnionWith(folder.ConversationIDs.Where(conversationIDs.Contains));
        return result;
    }

    /// <summary>The delete path: removes these conversations from every folder.</summary>
    public void RemoveConversations(IEnumerable<Guid> ids)
    {
        var removed = ids.ToHashSet();
        foreach (var folder in Folders) folder.ConversationIDs.RemoveAll(removed.Contains);
    }

    // Smart folders

    /// <summary>A new smart folder. Null when the name is empty once normalized.</summary>
    public SmartFolder? SaveSmartFolder(string name, LibraryFilter filter)
    {
        if (NormalizedName(name) is not { } normalized) return null;
        var smart = new SmartFolder { Id = Guid.NewGuid(), Name = normalized, Filter = filter };
        SmartFolders.Add(smart);
        return smart;
    }

    /// <summary>False when the smart folder is unknown or the name is empty once normalized.</summary>
    public bool RenameSmartFolder(Guid id, string name)
    {
        if (FindSmart(id) is not { } smart || NormalizedName(name) is not { } normalized) return false;
        smart.Name = normalized;
        return true;
    }

    public void UpdateSmartFolder(Guid id, LibraryFilter filter)
    {
        if (FindSmart(id) is { } smart) smart.Filter = filter;
    }

    public void DeleteSmartFolder(Guid id) => SmartFolders.RemoveAll(s => s.Id == id);

    private SmartFolder? FindSmart(Guid id) => SmartFolders.FirstOrDefault(s => s.Id == id);

    // File

    /// <summary>Empty when the file is missing; throws when it is unreadable.</summary>
    public static LibraryFolders Read(string root)
    {
        var path = System.IO.Path.Combine(root, FileName);
        return File.Exists(path) ? SwiftJson.Read<LibraryFolders>(path) : new LibraryFolders();
    }

    /// <summary>Writes <c>folders.json</c> atomically into <paramref name="root"/>.</summary>
    public void Write(string root) => SwiftJson.Write(System.IO.Path.Combine(root, FileName), this);
}
