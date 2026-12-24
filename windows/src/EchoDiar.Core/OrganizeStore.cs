using System.Globalization;
using System.Text.Json;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Json;
using EchoDiar.Core.Model;

namespace EchoDiar.Core;

/// <summary>
/// The library's tags and folders, as <see cref="OrganizeStore"/> hands them out (Swift <c>Organize</c>). Every
/// snapshot and every <see cref="OrganizeStore.Changed"/> payload is a copy of its own: changing it never changes the
/// store.
/// </summary>
public sealed record Organize
{
    public LibraryTags Tags { get; set; } = new();
    public LibraryFolders Folders { get; set; } = new();

    /// <summary>
    /// Moves the source's meetings (stale ids too) and its place in every smart folder's filter to the target, then
    /// deletes the source. The target keeps its name, description and color. False when both are the same tag or one is
    /// unknown.
    /// </summary>
    public bool MergeTag(Guid source, Guid target)
    {
        if (source == target || Tags.Tags.FirstOrDefault(t => t.Id == source) is not { } from
            || Tags.Tags.FirstOrDefault(t => t.Id == target) is not { } into) return false;
        // Not Assign: it counts the source tag too, so it would skip a meeting that already has five tags.
        foreach (var id in from.ConversationIDs)
            if (!into.ConversationIDs.Contains(id)) into.ConversationIDs.Add(id);
        foreach (var smart in Folders.SmartFolders) smart.Filter.ReplaceTag(source, target);
        Tags.Delete(source);
        return true;
    }
}

/// <summary>
/// A file could not be read (or did not decode and could not be moved aside), so the store never writes it.
/// </summary>
public sealed class OrganizeFileBlockedException(string fileName)
    : Exception($"{fileName} could not be read or moved aside; it is not written.")
{
    public string FileName { get; } = fileName;
}

/// <summary>
/// The one writer of <c>tags.json</c> and <c>folders.json</c> in the conversations root (Swift <c>OrganizeStore</c>).
/// Calls are serialized and run off the caller's thread. The files are read lazily, once, on the first call
/// (<see cref="LoadAsync"/>, <see cref="SnapshotAsync"/>, <see cref="MutateAsync{T}"/> or
/// <see cref="RemoveConversationsAsync"/>), so a change never runs on the empty pre-load state. A missing file reads as
/// empty. One that does not decode is moved aside to <c>tags.unreadable.json</c> / <c>folders.unreadable.json</c> (or
/// <c>tags.unreadable-&lt;yyyyMMdd-HHmmss&gt;.json</c> when that name is taken: a backup is never replaced) and the store
/// starts empty for it. One that cannot be read at all (I/O, permission, sharing violation, a directory in its place)
/// is left where it is and never written; the next call reads it again.
/// </summary>
public sealed class OrganizeStore(string root)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _loaded;
    // The state as the files' bytes: copies come from them, and comparing them tells which file changed.
    private byte[] _tags = SwiftJson.Serialize(new LibraryTags());
    private byte[] _folders = SwiftJson.Serialize(new LibraryFolders());
    /// <summary>
    /// Files that could not be read, or did not decode and could not be moved aside: writing them would replace the
    /// user's file. Every call reads them again.
    /// </summary>
    private readonly HashSet<string> _blocked = [];

    public string Root { get; } = root;

    /// <summary>
    /// The tags and folders (a copy), raised after every change that was written, on a background thread while the
    /// store is busy: handlers must not block on the store (dispatch, then call it).
    /// </summary>
    public event Action<Organize>? Changed;

    /// <summary>
    /// Reads the files if they have not been read yet, and the blocked ones again. Every other call does the same first,
    /// so calling this at startup only warms the store.
    /// </summary>
    public Task LoadAsync() => Run(() => { });

    /// <summary>A copy of the current tags and folders, read from disk on first use.</summary>
    public Task<Organize> SnapshotAsync() => Run(Current);

    /// <summary>
    /// Applies <paramref name="change"/> to a copy, writes (atomically) only the file(s) that changed, keeps each file's
    /// change once it is written, then raises <see cref="Changed"/>. A write failure throws and its file keeps its
    /// previous state. Nothing changed: nothing is written or raised.
    /// </summary>
    public Task<T> MutateAsync<T>(Func<Organize, T> change) => Run(() =>
    {
        var next = Current();
        var result = change(next);
        Commit(next);
        return result;
    });

    /// <inheritdoc cref="MutateAsync{T}"/>
    public Task MutateAsync(Action<Organize> change) => MutateAsync(organize =>
    {
        change(organize);
        return true;
    });

    /// <summary>The delete path, for conversations the app deleted: removes them from every tag and folder.</summary>
    public Task RemoveConversationsAsync(IEnumerable<Guid> ids)
    {
        var removed = ids.ToHashSet();
        return MutateAsync(organize =>
        {
            organize.Tags.RemoveConversations(removed);
            organize.Folders.RemoveConversations(removed);
        });
    }

    private Organize Current() => new()
    {
        Tags = SwiftJson.Deserialize<LibraryTags>(_tags),
        Folders = SwiftJson.Deserialize<LibraryFolders>(_folders),
    };

    private void Commit(Organize next)
    {
        var tags = SwiftJson.Serialize(next.Tags);
        var folders = SwiftJson.Serialize(next.Folders);
        var changed = false;
        try
        {
            // Folders before tags, for a merge: if the second write fails, both tags still exist and the merge can be
            // repeated. The other way round, the source tag would already be gone.
            if (!folders.AsSpan().SequenceEqual(_folders))
            {
                Write(LibraryFolders.FileName, () => next.Folders.Write(Root));
                _folders = folders;
                changed = true;
            }
            if (!tags.AsSpan().SequenceEqual(_tags))
            {
                Write(LibraryTags.FileName, () => next.Tags.Write(Root));
                _tags = tags;
                changed = true;
            }
        }
        finally
        {
            if (changed) Changed?.Invoke(Current());
        }
    }

    private void Write(string fileName, Action write)
    {
        if (_blocked.Contains(fileName)) throw new OrganizeFileBlockedException(fileName);
        // The root may not exist yet (no recording so far).
        Directory.CreateDirectory(Root);
        write();
    }

    private void EnsureLoaded()
    {
        var first = !_loaded;
        _loaded = true;
        if (first || _blocked.Contains(LibraryTags.FileName))
            _tags = SwiftJson.Serialize(Read(LibraryTags.FileName, LibraryTags.Read, () => new LibraryTags()));
        if (first || _blocked.Contains(LibraryFolders.FileName))
            _folders = SwiftJson.Serialize(Read(LibraryFolders.FileName, LibraryFolders.Read, () => new LibraryFolders()));
    }

    /// <summary>
    /// The file's value; empty when it is missing, when it does not decode (then moved aside and logged) or when it
    /// cannot be read (then blocked, logged once, and read again on the next call).
    /// </summary>
    private T Read<T>(string fileName, Func<string, T> read, Func<T> empty)
    {
        var path = Path.Combine(Root, fileName);
        try
        {
            // The model's Read takes a directory for a missing file; Swift's fileExists does not.
            if (!File.Exists(path) && Path.Exists(path)) throw new IOException($"{fileName} is not a file.");
            var value = read(Root);
            _blocked.Remove(fileName);
            return value;
        }
        catch (JsonException e)
        {
            try
            {
                var aside = BackupName(fileName);
                // Throws when the name is taken, so a backup is never replaced.
                File.Move(path, Path.Combine(Root, aside), overwrite: false);
                _blocked.Remove(fileName);
                AppLog.Error("organize", $"{fileName} unreadable, moved to {aside}: {AppLog.Describe(e)}");
            }
            catch (Exception moveError)
            {
                Block(fileName,
                    $"{fileName} unreadable ({AppLog.Describe(e)}) and not moved aside ({AppLog.Describe(moveError)}): it is not written");
            }
            return empty();
        }
        catch (Exception e)
        {
            Block(fileName, $"{fileName} could not be read ({AppLog.Describe(e)}): it is not written");
            return empty();
        }
    }

    private void Block(string fileName, string message)
    {
        if (_blocked.Add(fileName)) AppLog.Error("organize", message);
    }

    /// <summary>
    /// <c>tags.unreadable.json</c>, or <c>tags.unreadable-&lt;yyyyMMdd-HHmmss&gt;.json</c> (UTC, then <c>-2</c>, <c>-3</c>,
    /// ...) when taken.
    /// </summary>
    private string BackupName(string fileName)
    {
        var baseName = Path.GetFileNameWithoutExtension(fileName) + ".unreadable";
        var name = baseName + ".json";
        if (!Path.Exists(Path.Combine(Root, name))) return name;
        var stamped = baseName + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        name = stamped + ".json";
        for (var counter = 2; Path.Exists(Path.Combine(Root, name)); counter++) name = $"{stamped}-{counter}.json";
        return name;
    }

    private async Task<T> Run<T>(Func<T> work)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                EnsureLoaded();
                return work();
            }).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task Run(Action work) => Run(() =>
    {
        work();
        return true;
    });
}
