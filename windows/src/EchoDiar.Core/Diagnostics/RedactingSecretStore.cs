using EchoDiar.Core.Settings;

namespace EchoDiar.Core.Diagnostics;

/// <summary>
/// The app's <see cref="ISecretStore"/>: every key read or saved through it is registered with the redactor first, so
/// the diagnostic log never shows it (macOS <c>KeychainStore</c> does the same). Keys are registered only where they are
/// read or saved, never all at launch. Everything else goes to <paramref name="inner"/> unchanged.
/// </summary>
/// <param name="redactor">Null = <see cref="Redactor.Shared"/>.</param>
public sealed class RedactingSecretStore(ISecretStore inner, Redactor? redactor = null) : ISecretStore
{
    private readonly Redactor _redactor = redactor ?? Redactor.Shared;

    public string? ApiKey(string providerId)
    {
        var key = inner.ApiKey(providerId);
        if (!string.IsNullOrEmpty(key)) _redactor.Register([key]);
        return key;
    }

    /// <summary>Registers a non-empty key before saving it: a save that fails can still quote it in an error.</summary>
    public void SetApiKey(string providerId, string key)
    {
        if (!string.IsNullOrEmpty(key)) _redactor.Register([key]);
        inner.SetApiKey(providerId, key);
    }

    public void DeleteApiKey(string providerId) => inner.DeleteApiKey(providerId);
}
