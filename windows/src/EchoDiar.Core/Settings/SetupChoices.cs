using EchoDiar.Core.Models;

namespace EchoDiar.Core.Settings;

/// <summary>An AI feature the setup wizard asks about, in row order (macOS <c>SetupFeature</c>).</summary>
public enum SetupFeature { Transcription, Diarization, LiveTranscript, SummaryChat, LibraryChat }

public enum SetupMode
{
    /// <summary>On this computer: in-app models and local hosts.</summary>
    Local,
    /// <summary>A cloud API or a CLI.</summary>
    Cloud,
    Off,
    /// <summary>A setup one row cannot show: never written until the user picks another mode.</summary>
    Keep,
}

/// <summary>One row's answer. A choice with only its mode, the one the settings already have, changes nothing.</summary>
/// <param name="ProviderID">
/// Cloud rows and <see cref="SetupFeature.SummaryChat"/>: the provider (a <see cref="ProviderConfig"/> id, or an in-app
/// language model's catalog id). Always null for <see cref="SetupFeature.LiveTranscript"/>, whose cloud provider is the
/// transcription one.
/// </param>
/// <param name="ModelID">
/// <see cref="SetupFeature.Transcription"/> and <see cref="SetupFeature.Diarization"/>: the local engine id.
/// <see cref="SetupFeature.LibraryChat"/>: the local embedder id, or a cloud provider's embedding model.
/// <see cref="SetupFeature.SummaryChat"/>: the model, null = the provider's default. Off rows carry the stored id, so
/// turning them on again finds it.
/// </param>
public readonly record struct SetupChoice(SetupMode Mode, string? ProviderID = null, string? ModelID = null);

/// <summary>The wizard's pages, in order.</summary>
public enum SetupStep
{
    Welcome, Consent, Microphone, SystemAudio, AIChoices, CloudProviders, BuiltInModels,
    Language, Recording, Calendar, SummariesChat, TagsFolders, Done,
}

[Flags]
public enum SetupCapabilities
{
    None = 0,
    Transcribe = 1,
    Diarize = 2,
    StreamLive = 4,
    Embed = 8,
    Chat = 16,
}

/// <summary>One provider of a <see cref="SetupContext"/>.</summary>
public sealed record SetupProvider
{
    public required string Id { get; init; }
    /// <summary>A <see cref="ProviderKind.Local"/> config or a loopback base URL: counts as "On this computer" for text features.</summary>
    public bool IsLocalHost { get; init; }
    /// <summary>Can run now: its key is saved, or the host or CLI is enabled.</summary>
    public required bool IsUsable { get; init; }
    public required SetupCapabilities Capabilities { get; init; }
    /// <summary>The config's <see cref="ProviderConfig.DefaultModel"/>.</summary>
    public string DefaultModel { get; init; } = "";
    /// <summary>The embedding model filled in when the config has none; empty = no suggestion.</summary>
    public string SuggestedEmbeddingModel { get; init; } = "";
}

/// <summary>
/// What the app knows and the core cannot: the OS's models, the providers and what they can do. Built again for every
/// call, so keys and downloads of the wizard's own steps count.
/// </summary>
public sealed record SetupContext
{
    /// <summary>The catalog default, stored as null.</summary>
    public required string DefaultASRModelID { get; init; }
    /// <summary>The catalog default, stored as null.</summary>
    public required string DefaultDiarizerModelID { get; init; }
    /// <summary>The embedder a row moved to Local gets: the catalog default.</summary>
    public required string LocalEmbeddingModelID { get; init; }
    /// <summary>In-app language models that run on this OS (installed, downloading or downloadable), the recommended one first.</summary>
    public required IReadOnlyList<string> LanguageModelIDs { get; init; }
    /// <summary>Catalog ids ready to run, a system model that needs no download (Phi Silica) included.</summary>
    public required IReadOnlySet<string> InstalledModelIDs { get; init; }
    /// <summary>The configured providers and the presets, in the app's order.</summary>
    public required IReadOnlyList<SetupProvider> Providers { get; init; }
    /// <summary>The provider a null summary and chat provider resolves to now; null = none can run.</summary>
    public required string? AutomaticProviderID { get; init; }

    internal SetupProvider? Provider(string? id) => Providers.FirstOrDefault(p => SetupChoices.SameId(p.Id, id));

    /// <summary>Whether provider <paramref name="id"/> can run now.</summary>
    public bool IsUsable(string? id) => Provider(id)?.IsUsable ?? false;

    /// <summary>Whether provider <paramref name="id"/> can run now and do <paramref name="capability"/>.</summary>
    internal bool CanRun(SetupCapabilities capability, string? id) => IsUsable(id) && Can(capability, id);

    internal bool Can(SetupCapabilities capability, string? id) => Provider(id)?.Capabilities.HasFlag(capability) ?? false;

    /// <summary>An in-app language model or a local host.</summary>
    internal bool IsLocal(string id) => ModelCatalog.Entry(id)?.Kind == ModelKind.Llm || Provider(id)?.IsLocalHost == true;

    /// <summary>
    /// An embedder this OS runs on this computer. <c>apple-nl</c> and the macOS models with no entry here are none
    /// (<see cref="ModelCatalog.EmbeddingEntry"/>).
    /// </summary>
    internal bool IsLocalEmbedder(string? id) =>
        id is not null && (ModelCatalog.EmbeddingEntry(id) is not null
            || SetupChoices.Dropping(ModelCatalog.ApiEmbedderPrefix, id) is { } providerID && IsLocal(providerID));
}

/// <summary>
/// The wizard's AI choices (macOS <c>SetupChoices</c>): prefilled from the settings, and written back so that a row the
/// user did not change leaves its settings exactly as they are. Equal when every row is; copy it with <c>with { }</c>.
/// </summary>
public sealed record SetupChoices
{
    /// <summary>Engine id prefix of a cloud transcriber or diarizer (<c>CloudTranscription.EnginePrefix</c>, EchoDiar.AI).</summary>
    private const string CloudEnginePrefix = "cloud:";

    public SetupChoice Transcription { get; set; }
    public SetupChoice Diarization { get; set; }
    public SetupChoice LiveTranscript { get; set; }
    public SetupChoice SummaryChat { get; set; }
    public SetupChoice LibraryChat { get; set; }

    public SetupChoice this[SetupFeature feature]
    {
        get => feature switch
        {
            SetupFeature.Transcription => Transcription,
            SetupFeature.Diarization => Diarization,
            SetupFeature.LiveTranscript => LiveTranscript,
            SetupFeature.SummaryChat => SummaryChat,
            SetupFeature.LibraryChat => LibraryChat,
            _ => throw new ArgumentOutOfRangeException(nameof(feature), feature, null),
        };
        set
        {
            switch (feature)
            {
                case SetupFeature.Transcription: Transcription = value; break;
                case SetupFeature.Diarization: Diarization = value; break;
                case SetupFeature.LiveTranscript: LiveTranscript = value; break;
                case SetupFeature.SummaryChat: SummaryChat = value; break;
                case SetupFeature.LibraryChat: LibraryChat = value; break;
                default: throw new ArgumentOutOfRangeException(nameof(feature), feature, null);
            }
        }
    }

    // Prefill

    public SetupChoices(AppSettings settings, SetupContext context)
    {
        Transcription = Engine(settings.DefaultASRModelID ?? context.DefaultASRModelID);
        var diarizer = settings.DefaultDiarizerModelID ?? context.DefaultDiarizerModelID;
        Diarization = settings.Diarization ? Engine(diarizer) : new(SetupMode.Off, ModelID: diarizer);
        LiveTranscript = new(LiveMode(settings, context));
        SummaryChat = SummaryChatChoice(settings, context);
        LibraryChat = LibraryChatChoice(settings, context);
    }

    private static SetupChoice Engine(string id) =>
        Dropping(CloudEnginePrefix, id) is { } providerID ? new(SetupMode.Cloud, providerID) : new(SetupMode.Local, ModelID: id);

    /// <summary>
    /// <see cref="AppSettings.TranscribeWhileRecording"/> switches every live transcript;
    /// <see cref="AppSettings.CloudLiveSource"/> counts only with a cloud engine.
    /// </summary>
    private static SetupMode LiveMode(AppSettings settings, SetupContext context)
    {
        if (Dropping(CloudEnginePrefix, settings.DefaultASRModelID) is not { } providerID)
            return settings.TranscribeWhileRecording ? SetupMode.Local : SetupMode.Off;
        if (settings.CloudLiveSource == CloudLiveSource.Off) return SetupMode.Off;
        if (!settings.TranscribeWhileRecording) return SetupMode.Keep;
        if (settings.CloudLiveSource == CloudLiveSource.Local) return SetupMode.Local;
        return context.Can(SetupCapabilities.StreamLive, providerID) ? SetupMode.Cloud : SetupMode.Keep;
    }

    private static SetupChoice SummaryChatChoice(AppSettings settings, SetupContext context)
    {
        var summary = LanguageModel(settings.SummaryAIProviderID, settings.SummaryAIModel, context);
        return summary == LanguageModel(settings.ChatAIProviderID, settings.ChatAIModel, context) ? summary : new(SetupMode.Keep);
    }

    /// <summary>A saved provider and model; a null provider shows the automatic pick (Local with no provider when none can run).</summary>
    private static SetupChoice LanguageModel(string? saved, string? model, SetupContext context)
    {
        if ((saved ?? context.AutomaticProviderID) is not { } id) return new(SetupMode.Local);
        return new(
            context.IsLocal(id) ? SetupMode.Local : SetupMode.Cloud, id, saved is null ? null : CustomModel(model, id, context));
    }

    /// <summary><paramref name="model"/>, or null when it is the provider's default (an in-app model's is itself).</summary>
    private static string? CustomModel(string? model, string providerID, SetupContext context)
    {
        model = NonBlank(model);
        return model == (context.Provider(providerID)?.DefaultModel ?? providerID) ? null : model;
    }

    private static SetupChoice LibraryChatChoice(AppSettings settings, SetupContext context)
    {
        var id = settings.EmbeddingModelID;
        if (!settings.RagEnabled) return new(SetupMode.Off, ModelID: id);
        if (context.IsLocalEmbedder(id)) return new(SetupMode.Local, ModelID: id);
        return Dropping(ModelCatalog.ApiEmbedderPrefix, id) is { } providerID
            ? new(SetupMode.Cloud, providerID, SavedEmbeddingModel(providerID, settings))
            : new(SetupMode.Keep);
    }

    private static string? SavedEmbeddingModel(string providerID, AppSettings settings) =>
        NonBlank(settings.Providers.FirstOrDefault(p => SameId(p.Id, providerID))?.EmbeddingModel);

    // Write back

    /// <summary>
    /// <paramref name="settings"/> with the <paramref name="answered"/> rows that differ from what it already says, each
    /// written whole; this same value when there is none (a record compares its lists by reference). A row that cannot run
    /// (no usable provider, no local model) is left as it is. Pass the current settings and a context built now: the
    /// automatic summary provider may have changed since the prefill, and a Local row then names its own.
    /// </summary>
    public AppSettings Applying(AppSettings settings, IReadOnlySet<SetupFeature> answered, SetupContext context)
    {
        var current = new SetupChoices(settings, context);
        var result = settings;
        // In row order: Live reads the transcription engine written just before.
        foreach (var feature in Enum.GetValues<SetupFeature>().Where(answered.Contains))
        {
            var (choice, before) = (this[feature], current[feature]);
            var engineMoved = feature == SetupFeature.LiveTranscript
                && Engine(result.DefaultASRModelID ?? "").Mode != current.Transcription.Mode;
            if (!engineMoved && (choice == before || choice == new SetupChoice(before.Mode))) continue;
            if (Resolved(feature, result, context) is { } resolved && (engineMoved || resolved != before))
                result = Written(resolved, feature, result, context);
        }
        return result;
    }

    /// <summary>The row's choice with every id it needs and no leftover of another mode; null when it cannot run.</summary>
    private SetupChoice? Resolved(SetupFeature feature, AppSettings settings, SetupContext context)
    {
        var choice = this[feature];
        return (feature, choice.Mode) switch
        {
            (SetupFeature.Transcription, SetupMode.Local) => LocalEngine(settings.DefaultASRModelID, context.DefaultASRModelID),
            (SetupFeature.Transcription, SetupMode.Cloud) => Cloud(SetupCapabilities.Transcribe),
            (SetupFeature.Diarization, SetupMode.Local) =>
                LocalEngine(settings.DefaultDiarizerModelID, context.DefaultDiarizerModelID),
            (SetupFeature.Diarization, SetupMode.Cloud) => Cloud(SetupCapabilities.Diarize),
            (SetupFeature.Diarization, SetupMode.Off) =>
                new(SetupMode.Off, ModelID: settings.DefaultDiarizerModelID ?? context.DefaultDiarizerModelID),
            (SetupFeature.LiveTranscript, SetupMode.Cloud) =>
                context.CanRun(SetupCapabilities.StreamLive, Dropping(CloudEnginePrefix, settings.DefaultASRModelID))
                    ? new(SetupMode.Cloud)
                    : null,
            (SetupFeature.LiveTranscript, SetupMode.Local or SetupMode.Off) => new(choice.Mode),
            (SetupFeature.SummaryChat, SetupMode.Local) => LocalLanguageModel(context),
            (SetupFeature.SummaryChat, SetupMode.Cloud) =>
                CloudText(SetupCapabilities.Chat, id => CustomModel(choice.ModelID, id, context)),
            (SetupFeature.LibraryChat, SetupMode.Local) => new(SetupMode.Local, ModelID: LocalEmbedder()),
            (SetupFeature.LibraryChat, SetupMode.Cloud) =>
                CloudText(SetupCapabilities.Embed, id => PickedEmbeddingModel() ?? SavedEmbeddingModel(id, settings)),
            (SetupFeature.LibraryChat, SetupMode.Off) => new(SetupMode.Off, ModelID: settings.EmbeddingModelID),
            _ => null, // Keep, and Off for the rows without it
        };

        SetupChoice? Cloud(SetupCapabilities capability) =>
            context.CanRun(capability, choice.ProviderID) ? new(SetupMode.Cloud, choice.ProviderID) : null;

        // A local host is no cloud provider of a text feature.
        SetupChoice? CloudText(SetupCapabilities capability, Func<string, string?> model) =>
            choice.ProviderID is { } id && !context.IsLocal(id) && Cloud(capability) is { } cloud
                ? cloud with { ModelID = model(id) }
                : null;

        SetupChoice LocalEngine(string? saved, string defaultID) => new(
            SetupMode.Local,
            ModelID: new[] { choice.ModelID, saved }
                .FirstOrDefault(id => id is not null && Dropping(CloudEnginePrefix, id) is null) ?? defaultID);

        string LocalEmbedder()
        {
            var saved = settings.EmbeddingModelID;
            var id = new[] { choice.ModelID, saved }.FirstOrDefault(context.IsLocalEmbedder) ?? context.LocalEmbeddingModelID;
            // The macOS id of the picked model stays, as when its radio button is clicked in Settings.
            return ModelCatalog.EmbeddingEntry(id) is { } entry && entry == ModelCatalog.EmbeddingEntry(saved) ? saved : id;
        }

        // An embedder id carried over from a Local or Off row is no model name of the provider.
        string? PickedEmbeddingModel() =>
            NonBlank(choice.ModelID) is { } model && model != settings.EmbeddingModelID && !context.IsLocalEmbedder(model)
                && Dropping(ModelCatalog.ApiEmbedderPrefix, model) is null
                ? model
                : null;
    }

    /// <summary>
    /// Local "Summaries and chat": the picked provider when it runs on this computer, else an installed in-app model, a
    /// local host, or the recommended model to download; null when there is none.
    /// </summary>
    private SetupChoice? LocalLanguageModel(SetupContext context)
    {
        bool IsUsableHost(string id) => context.IsLocal(id) && context.CanRun(SetupCapabilities.Chat, id);
        if (SummaryChat.ProviderID is { } picked && (context.LanguageModelIDs.Contains(picked) || IsUsableHost(picked)))
            return new(SetupMode.Local, picked, CustomModel(SummaryChat.ModelID, picked, context));
        var id = context.LanguageModelIDs.FirstOrDefault(context.InstalledModelIDs.Contains)
            ?? context.Providers.Select(p => p.Id).FirstOrDefault(IsUsableHost)
            ?? context.LanguageModelIDs.FirstOrDefault();
        return id is null ? null : new(SetupMode.Local, id);
    }

    /// <summary>
    /// The same rules as the app's own setters (<c>ModelsViewModel.SetDefault</c>, <c>AppViewModel.SetCloudLiveSource</c>,
    /// <c>ProvidersViewModel.SetAIModel</c>, <c>AppViewModel.PickAPIEmbedder</c>). A list is copied only when it changes,
    /// and <paramref name="settings"/> never does.
    /// </summary>
    private static AppSettings Written(SetupChoice choice, SetupFeature feature, AppSettings settings, SetupContext context)
    {
        string? EngineID(string defaultID) =>
            choice.ProviderID is { } providerID ? CloudEnginePrefix + providerID : choice.ModelID == defaultID ? null : choice.ModelID;
        var on = choice.Mode != SetupMode.Off;
        switch (feature)
        {
            case SetupFeature.Transcription:
                return settings with { DefaultASRModelID = EngineID(context.DefaultASRModelID) };
            case SetupFeature.Diarization:
                return on
                    ? settings with { Diarization = true, DefaultDiarizerModelID = EngineID(context.DefaultDiarizerModelID) }
                    : settings with { Diarization = false };
            case SetupFeature.LiveTranscript:
                if (Dropping(CloudEnginePrefix, settings.DefaultASRModelID) is null)
                    return settings with { TranscribeWhileRecording = on };
                var source = choice.Mode switch
                {
                    SetupMode.Off => CloudLiveSource.Off,
                    SetupMode.Local => CloudLiveSource.Local,
                    _ => CloudLiveSource.Realtime,
                };
                var leavesRealtime = settings.CloudLiveSource == CloudLiveSource.Realtime && source != CloudLiveSource.Realtime;
                return settings with
                {
                    // With a cloud engine the source alone turns it off.
                    TranscribeWhileRecording = on || settings.TranscribeWhileRecording,
                    CloudLiveSource = source,
                    RealtimeAsFinal = settings.RealtimeAsFinal && !leavesRealtime,
                };
            case SetupFeature.SummaryChat:
                return settings with
                {
                    SummaryAIProviderID = choice.ProviderID, SummaryAIModel = choice.ModelID,
                    ChatAIProviderID = choice.ProviderID, ChatAIModel = choice.ModelID,
                };
            case SetupFeature.LibraryChat:
                if (choice.ProviderID is not { } id)
                    return settings with { RagEnabled = on, EmbeddingModelID = choice.ModelID ?? settings.EmbeddingModelID };
                return settings with
                {
                    RagEnabled = true, EmbeddingModelID = ModelCatalog.ApiEmbedderPrefix + id,
                    Providers = WithEmbeddingModel(
                        NonBlank(choice.ModelID ?? context.Provider(id)?.SuggestedEmbeddingModel), id, settings),
                };
            default:
                throw new ArgumentOutOfRangeException(nameof(feature), feature, null);
        }
    }

    /// <summary>
    /// The providers with <paramref name="model"/> saved in <paramref name="providerID"/>'s config, whose preset is added
    /// when it was not saved yet (<c>ProvidersViewModel.UpdateProvider</c>); the same list when nothing changes.
    /// </summary>
    private static List<ProviderConfig> WithEmbeddingModel(string? model, string providerID, AppSettings settings)
    {
        var providers = settings.Providers;
        if (model is null || SavedEmbeddingModel(providerID, settings) == model) return providers;
        if (providers.Any(p => SameId(p.Id, providerID)))
            return [.. providers.Select(p => SameId(p.Id, providerID) ? p with { EmbeddingModel = model } : p)];
        return ProviderConfig.Presets().FirstOrDefault(p => SameId(p.Id, providerID)) is { } preset
            ? [.. providers, preset with { EmbeddingModel = model }]
            : providers;
    }

    // Steps

    /// <summary>
    /// The pages to show: "Cloud providers" only with a Cloud row, "Built-in models" only when a Local row needs a model
    /// that is not installed.
    /// </summary>
    public IReadOnlyList<SetupStep> Steps(SetupContext context) =>
    [
        .. Enum.GetValues<SetupStep>().Where(step => step switch
        {
            SetupStep.CloudProviders => Enum.GetValues<SetupFeature>().Any(f => this[f].Mode == SetupMode.Cloud),
            SetupStep.BuiltInModels => Enum.GetValues<SetupFeature>().Any(f => NeedsModel(f, context)),
            _ => true,
        }),
    ];

    private bool NeedsModel(SetupFeature feature, SetupContext context)
    {
        var choice = this[feature];
        if (choice.Mode != SetupMode.Local) return false;
        var installed = context.InstalledModelIDs;
        switch (feature)
        {
            case SetupFeature.Transcription:
                return !installed.Contains(choice.ModelID ?? context.DefaultASRModelID);
            case SetupFeature.Diarization:
                return !installed.Contains(choice.ModelID ?? context.DefaultDiarizerModelID);
            case SetupFeature.LiveTranscript:
                // With a cloud engine any installed speech model can show it.
                return !ModelCatalog.Asr.Any(e => installed.Contains(e.Id));
            case SetupFeature.SummaryChat:
                return LocalLanguageModel(context)?.ProviderID is not { } id
                    || context.LanguageModelIDs.Contains(id) && !installed.Contains(id);
            case SetupFeature.LibraryChat:
                return ModelCatalog.EmbeddingEntry(choice.ModelID ?? context.LocalEmbeddingModelID) is { } entry
                    && !installed.Contains(entry.Id);
            default:
                throw new ArgumentOutOfRangeException(nameof(feature), feature, null);
        }
    }

    // Ids

    /// <summary>Provider ids compare as Credential Manager names keys (<c>ProvidersViewModel.SameId</c>).</summary>
    internal static bool SameId(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The rest of <paramref name="id"/> after <paramref name="prefix"/>; null when it does not start with it.</summary>
    internal static string? Dropping(string prefix, string? id) =>
        id is not null && id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : null;

    /// <summary><paramref name="text"/> trimmed; null when nothing is left.</summary>
    private static string? NonBlank(string? text) => text?.Trim() is { Length: > 0 } trimmed ? trimmed : null;
}
