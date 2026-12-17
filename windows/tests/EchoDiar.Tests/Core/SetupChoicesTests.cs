using EchoDiar.Core.Models;
using EchoDiar.Core.Settings;

namespace EchoDiar.Tests.Core;

/// <summary>
/// Guards the setup wizard's settings mapping: existing users run setup again, so what they did not change is never
/// written. Same tests as the macOS <c>SetupChoicesTests</c>.
/// </summary>
public sealed class SetupChoicesTests
{
    private const string Phi = "windows-phi-silica";
    private const string Gguf = "gguf-qwen3.5-4b";
    private const string Embedder = AppSettings.DefaultEmbeddingModelID;
    /// <summary>The macOS id of <see cref="Embedder"/>: the same model here, its id kept as saved.</summary>
    private const string MacEmbedder = "mlx-qwen3-embedding-0.6b";

    private static readonly HashSet<SetupFeature> All = [.. Enum.GetValues<SetupFeature>()];

    /// <summary>OpenAI does everything, Deepgram only transcribes, Anthropic has no key, Ollama is a local host.</summary>
    private static SetupContext Context(
        string? automatic = Phi, string[]? languageModels = null, HashSet<string>? installed = null, bool ollamaUsable = true) => new()
    {
        DefaultASRModelID = ModelCatalog.DefaultASR.Id,
        DefaultDiarizerModelID = ModelCatalog.DefaultDiarizer.Id,
        LocalEmbeddingModelID = Embedder,
        LanguageModelIDs = languageModels ?? [Phi, Gguf],
        InstalledModelIDs = installed ?? [ModelCatalog.DefaultASR.Id, ModelCatalog.DefaultDiarizer.Id, Embedder, Phi],
        Providers =
        [
            new()
            {
                Id = "openai", IsUsable = true, DefaultModel = "gpt", SuggestedEmbeddingModel = "text-embedding-3-small",
                Capabilities = SetupCapabilities.Transcribe | SetupCapabilities.Diarize | SetupCapabilities.StreamLive
                    | SetupCapabilities.Embed | SetupCapabilities.Chat,
            },
            new() { Id = "deepgram", IsUsable = true, Capabilities = SetupCapabilities.Transcribe },
            new() { Id = "anthropic", IsUsable = false, Capabilities = SetupCapabilities.Chat, DefaultModel = "claude" },
            new()
            {
                Id = "ollama", IsLocalHost = true, IsUsable = ollamaUsable,
                Capabilities = SetupCapabilities.Embed | SetupCapabilities.Chat,
            },
        ],
        AutomaticProviderID = automatic,
    };

    private static ProviderConfig OpenAI(string embeddingModel) => new()
    {
        Id = "openai", Preset = "openai", DisplayName = "OpenAI", BaseURL = "https://api.openai.com/v1",
        AuthStyle = AuthStyle.Bearer, EmbeddingModel = embeddingModel,
    };

    private static IEnumerable<SetupMode> Modes(SetupChoices choices) => Enum.GetValues<SetupFeature>().Select(f => choices[f].Mode);

    /// <summary>
    /// The settings, the automatic summary provider, and the modes of transcription, diarization, live transcript,
    /// summaries and chat, library chat.
    /// </summary>
    public static TheoryData<AppSettings, string?, SetupMode[]> Setups => new()
    {
        // The defaults, the automatic summary provider in-app.
        { new(), Phi, [SetupMode.Local, SetupMode.Off, SetupMode.Local, SetupMode.Local, SetupMode.Off] },
        // Cloud transcription with the default live settings; the automatic summary provider is a cloud one.
        {
            new() { DefaultASRModelID = "cloud:openai" }, "openai",
            [SetupMode.Cloud, SetupMode.Off, SetupMode.Off, SetupMode.Cloud, SetupMode.Off]
        },
        // The live master switch off under a picked source; no summary provider can run.
        {
            new() { DefaultASRModelID = "cloud:openai", CloudLiveSource = CloudLiveSource.Local, TranscribeWhileRecording = false },
            null, [SetupMode.Cloud, SetupMode.Off, SetupMode.Keep, SetupMode.Local, SetupMode.Off]
        },
        // A local host as the embedder, and the catalog default ids saved as such.
        {
            new() { DefaultASRModelID = ModelCatalog.DefaultASR.Id, RagEnabled = true, EmbeddingModelID = "api:ollama" },
            Phi, [SetupMode.Local, SetupMode.Off, SetupMode.Local, SetupMode.Local, SetupMode.Local]
        },
        // Everything configured.
        {
            new()
            {
                DefaultASRModelID = "cloud:openai", DefaultDiarizerModelID = "diarizer-other", Diarization = true,
                CloudLiveSource = CloudLiveSource.Realtime, RealtimeAsFinal = true, RagEnabled = true,
                EmbeddingModelID = "api:openai", Providers = [OpenAI("custom-embed")],
                SummaryAIProviderID = "openai", SummaryAIModel = "gpt-mini", ChatAIProviderID = "openai", ChatAIModel = "gpt-mini",
            },
            Phi, [SetupMode.Cloud, SetupMode.Local, SetupMode.Cloud, SetupMode.Cloud, SetupMode.Cloud]
        },
        // Summary and chat on different providers, and an embedder only macOS has.
        {
            new() { SummaryAIProviderID = "ollama", ChatAIProviderID = "openai", RagEnabled = true, EmbeddingModelID = "apple-nl" },
            Phi, [SetupMode.Local, SetupMode.Off, SetupMode.Local, SetupMode.Keep, SetupMode.Keep]
        },
    };

    [Theory]
    [MemberData(nameof(Setups))]
    public void UntouchedChoicesWriteNothing(AppSettings settings, string? automatic, SetupMode[] modes)
    {
        var context = Context(automatic);
        var choices = new SetupChoices(settings, context);
        Assert.Equal(modes, Modes(choices));
        // The same value, its lists included: ApplySettings then saves nothing.
        Assert.True(choices.Applying(settings, All, context) == settings);
        Assert.Same(settings, choices.Applying(settings, All, context));
        // A row switched away and back may have lost its ids.
        foreach (var feature in All) choices[feature] = new(choices[feature].Mode);
        Assert.Same(settings, choices.Applying(settings, All, context));
    }

    [Fact]
    public void ChangedChoicesReadBack()
    {
        {
            // Every row to the cloud, then most of them back.
            var context = Context();
            var before = new AppSettings();
            var choices = new SetupChoices(before, context)
            {
                Transcription = new(SetupMode.Cloud, "openai"),
                Diarization = new(SetupMode.Cloud, "openai"),
                LiveTranscript = new(SetupMode.Cloud),
                SummaryChat = new(SetupMode.Cloud, "openai", "gpt-mini"),
                LibraryChat = new(SetupMode.Cloud, "openai", "text-embedding-3-large"),
            };
            var cloud = choices.Applying(before, All, context);
            Assert.Equal(choices, new SetupChoices(cloud, context));
            // The embedding model is saved with the provider, whose preset was not saved before.
            Assert.Equal(["text-embedding-3-large"], cloud.Providers.Select(p => p.EmbeddingModel));
            Assert.Empty(cloud.EmbeddingAPIModel);
            Assert.Empty(before.Providers);

            cloud = cloud with { RealtimeAsFinal = true };
            choices = new SetupChoices(cloud, context)
            {
                Transcription = new(SetupMode.Cloud, "deepgram"),
                Diarization = new(SetupMode.Local, ModelID: ModelCatalog.DefaultDiarizer.Id),
                LiveTranscript = new(SetupMode.Off),
                SummaryChat = new(SetupMode.Local, "ollama", "llama"),
                LibraryChat = new(SetupMode.Local, ModelID: Embedder),
            };
            var mixed = choices.Applying(cloud, All, context);
            Assert.Equal(choices, new SetupChoices(mixed, context));
            // The catalog default is stored as null, and leaving realtime drops its "as the transcript" switch.
            Assert.Null(mixed.DefaultDiarizerModelID);
            Assert.False(mixed.RealtimeAsFinal);
            Assert.True(mixed.TranscribeWhileRecording);
            Assert.Same(cloud.Providers, mixed.Providers);
        }
        {
            // Only the transcription moves to the cloud: the live transcript stays on this computer.
            var context = Context();
            var before = new AppSettings { CloudLiveSource = CloudLiveSource.Realtime, RealtimeAsFinal = true };
            var choices = new SetupChoices(before, context) { Transcription = new(SetupMode.Cloud, "openai") };
            var after = choices.Applying(before, All, context);
            Assert.Equal(choices, new SetupChoices(after, context));
            Assert.Equal(CloudLiveSource.Local, after.CloudLiveSource);
            Assert.True(after.TranscribeWhileRecording);
            Assert.False(after.RealtimeAsFinal);
        }
        foreach (var (saved, picked) in new[] { ("api:ollama", null), (MacEmbedder, Embedder) })
        {
            // Library chat turned on keeps the stored local embedder, also when the same model is picked by its id here.
            var context = Context();
            var before = new AppSettings { EmbeddingModelID = saved };
            var choices = new SetupChoices(before, context) { LibraryChat = new(SetupMode.Local, ModelID: picked) };
            Assert.Equal(before with { RagEnabled = true }, choices.Applying(before, All, context));
        }
        {
            // A saved provider gets the new embedding model in a copy. An embedder id that a row carried over, also one only
            // macOS has, is no model name: the saved model stays.
            var context = Context();
            var before = new AppSettings { EmbeddingModelID = "apple-nl", Providers = [OpenAI("custom-embed")] };
            var choices = new SetupChoices(before, context) { LibraryChat = new(SetupMode.Cloud, "openai", "apple-nl") };
            Assert.Equal(before with { RagEnabled = true, EmbeddingModelID = "api:openai" }, choices.Applying(before, All, context));

            choices.LibraryChat = new(SetupMode.Cloud, "openai", "text-embedding-3-large");
            var after = choices.Applying(before, All, context);
            Assert.Equal(choices, new SetupChoices(after, context));
            Assert.Equal("text-embedding-3-large", Assert.Single(after.Providers).EmbeddingModel);
            Assert.Equal("custom-embed", Assert.Single(before.Providers).EmbeddingModel);
        }
        {
            // A cloud key saved in the wizard moves the automatic pick to the cloud: the Local row must not follow.
            var before = new AppSettings();
            var choices = new SetupChoices(before, Context(automatic: "ollama"));
            var later = Context(automatic: "openai");
            var after = choices.Applying(before, All, later);
            Assert.Equal(before with { SummaryAIProviderID = "ollama", ChatAIProviderID = "ollama" }, after);
            Assert.Equal(choices, new SetupChoices(after, later));
        }
        {
            // Changed, then reverted: the revert is written back.
            var context = Context();
            var before = new AppSettings
            {
                DefaultASRModelID = "cloud:openai", CloudLiveSource = CloudLiveSource.Local,
                DefaultDiarizerModelID = "diarizer-other", Diarization = true,
                SummaryAIProviderID = "ollama", SummaryAIModel = "llama", ChatAIProviderID = "ollama", ChatAIModel = "llama",
                RagEnabled = true, EmbeddingModelID = "api:ollama",
            };
            var original = new SetupChoices(before, context);
            var choices = original with
            {
                Transcription = new(SetupMode.Local),
                Diarization = new(SetupMode.Off),
                SummaryChat = new(SetupMode.Cloud, "openai", "gpt"),
                LibraryChat = new(SetupMode.Off),
            };
            var changed = choices.Applying(before, All, context);
            Assert.Equal(
                [SetupMode.Local, SetupMode.Off, SetupMode.Local, SetupMode.Cloud, SetupMode.Off],
                Modes(new SetupChoices(changed, context)));
            Assert.Null(changed.DefaultASRModelID);
            // The provider's own default model is stored as null.
            Assert.Equal(("openai", null), (changed.SummaryAIProviderID, changed.SummaryAIModel));
            Assert.Equal(before, original.Applying(changed, All, context));
        }
    }

    /// <summary>The other rows of the same answer are still written, and Live follows the transcription that really applies.</summary>
    [Fact]
    public void ChoicesThatCannotRunChangeNothing()
    {
        var context = Context(automatic: "openai", languageModels: [], ollamaUsable: false);
        var before = new AppSettings();
        var choices = new SetupChoices(before, context)
        {
            Transcription = new(SetupMode.Cloud, "anthropic"),
            LiveTranscript = new(SetupMode.Off),
            SummaryChat = new(SetupMode.Local),
            LibraryChat = new(SetupMode.Cloud),
        };
        Assert.Equal(before with { TranscribeWhileRecording = false }, choices.Applying(before, All, context));
    }

    [Fact]
    public void StepsSkipProvidersAndModelsNothingNeeds()
    {
        SetupStep[] optional = [SetupStep.CloudProviders, SetupStep.BuiltInModels];
        IEnumerable<SetupStep> Shown(SetupChoices choices, SetupContext context) => choices.Steps(context).Where(optional.Contains);

        var context = Context();
        var choices = new SetupChoices(new AppSettings { RagEnabled = true, EmbeddingModelID = MacEmbedder }, context);
        Assert.Equal(Enum.GetValues<SetupStep>().Except(optional), choices.Steps(context));
        Assert.Equal([SetupStep.BuiltInModels], Shown(choices, Context(installed: [Phi])));

        choices.Transcription = new(SetupMode.Cloud, "openai");
        Assert.Equal([SetupStep.CloudProviders], Shown(choices, context));
        // A live transcript on this computer still needs a local speech model.
        choices.LibraryChat = new(SetupMode.Off);
        Assert.Equal(optional, Shown(choices, Context(installed: [Phi])));
    }
}
