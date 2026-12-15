using System.Text.Json;

namespace EchoDiar.Linux.Core.Secrets;

/// <summary>
/// API keys in a keyring that may be locked: after an automatic sign-in GNOME's login keyring stays locked, and a lookup
/// in it finds nothing, without an error or a prompt. This asks to unlock it first, at most once per run, and only for a
/// provider whose key was saved: a locked keyring does not say what it holds, so those ids (never a key) are kept in a
/// small file beside the settings. Thread-safe; a call may block on the unlock prompt.
/// </summary>
/// <param name="isLocked">The keyring exists and is locked.</param>
/// <param name="unlock">Asks the user to unlock it; false when they refused.</param>
/// <param name="marker">The file of the ids with a saved key.</param>
public sealed class LockedKeyring(Func<bool> isLocked, Func<bool> unlock, string marker)
{
    private readonly Lock _gate = new();
    private bool _refused;

    /// <summary>
    /// The key <paramref name="lookup"/> finds for <paramref name="id"/>, after the unlock when needed; null when none is
    /// saved. Throws <see cref="IOException"/> when one was saved and the keyring stays locked.
    /// </summary>
    public string? Read(string id, Func<string?> lookup)
    {
        var key = lookup();
        if (key is null && IsSaved(id))
        {
            EnsureUnlocked();
            key = lookup();
        }
        Remember(id, key is not null);
        return key;
    }

    /// <summary>Saves a key with <paramref name="store"/> (which asks to unlock the keyring itself).</summary>
    public void Write(string id, Action store)
    {
        store();
        Remember(id, true);
    }

    /// <summary>Deletes a key with <paramref name="clear"/>, after the unlock when needed. Throws as <see cref="Read"/>.</summary>
    public void Delete(string id, Action clear)
    {
        if (IsSaved(id)) EnsureUnlocked();
        clear();
        Remember(id, false);
    }

    private void EnsureUnlocked()
    {
        lock (_gate)
        {
            if (!isLocked()) return;
            if (_refused || !unlock())
            {
                _refused = true;
                throw new IOException("The keyring is locked.");
            }
        }
    }

    private bool IsSaved(string id)
    {
        lock (_gate) return Load().Contains(id);
    }

    private void Remember(string id, bool saved)
    {
        lock (_gate)
        {
            var ids = Load();
            if (!(saved ? ids.Add(id) : ids.Remove(id))) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                File.WriteAllText(marker + ".tmp", JsonSerializer.Serialize(ids));
                File.Move(marker + ".tmp", marker, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The key itself is saved; only the unlock prompt after an automatic sign-in is missing then.
            }
        }
    }

    private SortedSet<string> Load()
    {
        try
        {
            return File.Exists(marker) ? JsonSerializer.Deserialize<SortedSet<string>>(File.ReadAllText(marker)) ?? [] : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }
}
