using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Settings;

namespace EchoDiar.Tests.Core;

// The secret store the app uses: every key it reads or saves joins the redactor, so the diagnostic log never shows it
// (macOS KeychainStore registers the same way).
public sealed class RedactingSecretStoreTests
{
    [Fact]
    public void ReadAndSavedKeysAreRedacted()
    {
        var inner = new MemoryStore();
        inner.SetApiKey("openai", "plain-read-key-0123");
        var redactor = new Redactor(null, null);
        var store = new RedactingSecretStore(inner, redactor);

        Assert.Equal("plain-read-key-0123", store.ApiKey("openai"));
        store.SetApiKey("gemini", "AIzaSaved987654321");
        store.SetApiKey("azure", "");

        Assert.Equal("AIzaSaved987654321", inner.ApiKey("gemini"));
        Assert.Null(inner.ApiKey("azure"));
        Assert.Equal("failed with <redacted> and <redacted>",
            redactor.Redact("failed with plain-read-key-0123 and AIzaSaved987654321"));
    }

    // A save that fails can still leave the key in an error message.
    [Fact]
    public void KeyIsRedactedEvenWhenTheSaveFails()
    {
        var redactor = new Redactor(null, null);
        var store = new RedactingSecretStore(new FailingStore(), redactor);

        Assert.Throws<InvalidOperationException>(() => store.SetApiKey("openai", "my-key-0123"));
        Assert.Equal("<redacted>", redactor.Redact("my-key-0123"));
    }

    private sealed class MemoryStore : ISecretStore
    {
        private readonly Dictionary<string, string> _keys = [];

        public string? ApiKey(string providerId) => _keys.GetValueOrDefault(providerId);

        public void SetApiKey(string providerId, string key)
        {
            if (key.Length == 0) _keys.Remove(providerId);
            else _keys[providerId] = key;
        }

        public void DeleteApiKey(string providerId) => _keys.Remove(providerId);
    }

    private sealed class FailingStore : ISecretStore
    {
        public string? ApiKey(string providerId) => throw new InvalidOperationException();

        public void SetApiKey(string providerId, string key) => throw new InvalidOperationException();

        public void DeleteApiKey(string providerId) => throw new InvalidOperationException();
    }
}
