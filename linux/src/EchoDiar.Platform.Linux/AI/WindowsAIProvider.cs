using System.Text;
using EchoDiar.AI;

namespace EchoDiar.Platform.AI;

/// <summary>A Limited Access Feature unlock (Microsoft issues all three strings with the token).</summary>
public sealed record LimitedAccessFeatureToken(string FeatureId, string Token, string Attestation)
{
    // ToString (logs, exceptions) never shows the token or the attestation.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("FeatureId = ").Append(FeatureId).Append(", Token = [redacted], Attestation = [redacted]");
        return true;
    }
}

// LINUX-PERMANENT: no Phi Silica on Linux
/// <summary>
/// Phi Silica is Windows-only: the provider always reads as not supported, so <see cref="WindowsAIAvailability.Describe"/>
/// hides it from every picker and every job fails with that reason.
/// </summary>
public sealed class WindowsAIProvider : ILocalLLMProvider
{
    public const string ModelID = "windows-phi-silica";

    private const int FallbackContext = 4096;

    public WindowsAIProvider(LimitedAccessFeatureToken? unlock = null)
    {
    }

    public WindowsAIReadyState ReadyState() => WindowsAIReadyState.NotSupportedOnCurrentSystem;

    public (string? Reason, bool Hidden) Availability() => WindowsAIAvailability.Describe(ReadyState());

    public Task<T> WithLoadedModelAsync<T>(
        string model, Func<ILocalLLMGenerator, Task<T>> body, CancellationToken cancellationToken = default) =>
        Task.FromException<T>(LLMException.Provider(Availability().Reason ?? "Windows AI is not available on this PC."));

    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public ValueTask<int> ContextWindowAsync(string model, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(FallbackContext);
}
