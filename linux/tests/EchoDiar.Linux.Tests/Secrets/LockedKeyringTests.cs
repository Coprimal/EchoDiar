using EchoDiar.Linux.Core.Secrets;

namespace EchoDiar.Linux.Tests.Secrets;

// Guards the keyring after an automatic sign-in: it stays locked, a lookup then finds nothing without an error, and
// EchoDiar took every saved API key for missing.
public sealed class LockedKeyringTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("echodiar-keyring-").FullName;
    private readonly Dictionary<string, string> _items = [];
    private bool _locked;
    private bool _accepts = true;
    private int _asked;

    private string Marker => Path.Combine(_folder, "keyring.json");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private LockedKeyring Keyring() => new(() => _locked, () =>
    {
        _asked++;
        if (_accepts) _locked = false;
        return _accepts;
    }, Marker);

    private string? Lookup(string id) => _locked ? null : _items.GetValueOrDefault(id);

    private string? Read(LockedKeyring keyring, string id) => keyring.Read(id, () => Lookup(id));

    private void Save(string id) => Keyring().Write(id, () => _items[id] = "key-" + id);

    [Fact]
    public void ASavedKeyInALockedKeyringIsReadAfterTheUnlock()
    {
        Save("openai");
        _locked = true;

        Assert.Equal("key-openai", Read(Keyring(), "openai"));
        Assert.Equal(1, _asked);
    }

    [Fact]
    public void AProviderWithoutASavedKeyNeverAsksToUnlock()
    {
        _locked = true;

        Assert.Null(Read(Keyring(), "openai"));
        Assert.Equal(0, _asked);
    }

    [Fact]
    public void ARefusedUnlockIsAnErrorAndIsNotAskedAgain()
    {
        Save("openai");
        _locked = true;
        _accepts = false;
        var keyring = Keyring();

        Assert.Throws<IOException>(() => Read(keyring, "openai"));
        Assert.Throws<IOException>(() => Read(keyring, "openai"));
        Assert.Equal(1, _asked);
    }

    [Fact]
    public void AKeyIsReadOnceSomethingElseUnlockedTheKeyringAfterARefusal()
    {
        Save("openai");
        _locked = true;
        _accepts = false;
        var keyring = Keyring();
        Assert.Throws<IOException>(() => Read(keyring, "openai"));

        _locked = false;

        Assert.Equal("key-openai", Read(keyring, "openai"));
    }

    [Fact]
    public void AKeySavedBeforeTheMarkerExistedIsRememberedOnceRead()
    {
        _items["openai"] = "key-openai";
        Assert.Equal("key-openai", Read(Keyring(), "openai"));
        _locked = true;

        Assert.Equal("key-openai", Read(Keyring(), "openai"));
    }

    [Fact]
    public void AKeyDeletedElsewhereIsForgotten()
    {
        Save("openai");
        _items.Clear();
        Assert.Null(Read(Keyring(), "openai"));
        _locked = true;

        Assert.Null(Read(Keyring(), "openai"));
        Assert.Equal(0, _asked);
    }

    [Fact]
    public void DeletingInALockedKeyringUnlocksItFirst()
    {
        Save("openai");
        _locked = true;

        Keyring().Delete("openai", () =>
        {
            if (!_locked) _items.Remove("openai");
        });

        Assert.Empty(_items);
        _locked = true;
        Assert.Null(Read(Keyring(), "openai"));
        Assert.Equal(1, _asked);
    }

    [Fact]
    public void AnUnreadableMarkerCountsAsNoSavedKeys()
    {
        File.WriteAllText(Marker, "not json");
        _locked = true;

        Assert.Null(Read(Keyring(), "openai"));
        Assert.Equal(0, _asked);
    }
}
