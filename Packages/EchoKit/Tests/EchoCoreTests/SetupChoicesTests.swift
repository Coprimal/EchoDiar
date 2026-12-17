import EchoCore
import Testing

/// Guards the setup wizard's settings mapping: existing users run setup again, so what they did not change is never
/// written. Same tests as the Windows `SetupChoicesTests`.
struct SetupChoicesTests {
    static let all = Set(SetupFeature.allCases)
    static let foundation = "apple-foundation-models"
    static let mlx = "mlx-qwen3.5-4b"

    /// OpenAI does everything, Deepgram only transcribes, Anthropic has no key, Ollama is a local host.
    static func context(
        automatic: String? = foundation, languageModels: [String] = [foundation, mlx],
        installed: Set<String> = [
            ModelCatalog.defaultASR.id, ModelCatalog.defaultDiarizer.id, "mlx-qwen3-embedding-0.6b", foundation,
        ],
        ollamaUsable: Bool = true
    ) -> SetupContext {
        SetupContext(
            defaultASRModelID: ModelCatalog.defaultASR.id, defaultDiarizerModelID: ModelCatalog.defaultDiarizer.id,
            localEmbeddingModelID: "mlx-qwen3-embedding-0.6b", languageModelIDs: languageModels,
            installedModelIDs: installed,
            providers: [
                .init(
                    id: "openai", isUsable: true, capabilities: [.transcribe, .diarize, .streamLive, .embed, .chat],
                    defaultModel: "gpt", suggestedEmbeddingModel: "text-embedding-3-small"),
                .init(id: "deepgram", isUsable: true, capabilities: [.transcribe]),
                .init(id: "anthropic", isUsable: false, capabilities: [.chat], defaultModel: "claude"),
                .init(id: "ollama", isLocalHost: true, isUsable: ollamaUsable, capabilities: [.embed, .chat]),
            ],
            automaticProviderID: automatic)
    }

    /// The defaults of an Apple Silicon Mac, also when the tests run on Intel.
    static func settings(_ change: (inout AppSettings) -> Void = { _ in }) -> AppSettings {
        var settings = AppSettings(embeddingModelID: "mlx-qwen3-embedding-0.6b")
        change(&settings)
        return settings
    }

    struct Setup: Sendable {
        var settings: AppSettings
        var automatic: String?
        /// Transcription, diarization, live transcript, summaries and chat, library chat.
        var modes: [SetupMode]
    }

    @Test(arguments: [
        // The defaults, the automatic summary provider in-app.
        Setup(settings: settings(), automatic: foundation, modes: [.local, .off, .local, .local, .off]),
        // Cloud transcription with the default live settings; the automatic summary provider is a cloud one.
        Setup(
            settings: settings { $0.defaultASRModelID = "cloud:openai" }, automatic: "openai",
            modes: [.cloud, .off, .off, .cloud, .off]),
        // The live master switch off under a picked source; no summary provider can run.
        Setup(
            settings: settings {
                $0.defaultASRModelID = "cloud:openai"
                $0.cloudLiveSource = .local
                $0.transcribeWhileRecording = false
            },
            automatic: nil, modes: [.cloud, .off, .keep, .local, .off]),
        // A local host as the embedder, and the catalog default ids saved as such.
        Setup(
            settings: settings {
                $0.defaultASRModelID = ModelCatalog.defaultASR.id
                $0.ragEnabled = true
                $0.embeddingModelID = "api:ollama"
            },
            automatic: foundation, modes: [.local, .off, .local, .local, .local]),
        // Everything configured.
        Setup(
            settings: settings {
                $0.defaultASRModelID = "cloud:openai"
                $0.defaultDiarizerModelID = "diarizer-other"
                $0.diarization = true
                $0.cloudLiveSource = .realtime
                $0.realtimeAsFinal = true
                $0.ragEnabled = true
                $0.embeddingModelID = "api:openai"
                $0.providers = [
                    ProviderConfig(
                        id: "openai", kind: .openAICompatible, preset: "openai", displayName: "OpenAI",
                        baseURL: "https://api.openai.com/v1", authStyle: .bearer, embeddingModel: "custom-embed")
                ]
                $0.summaryAIProviderID = "openai"
                $0.summaryAIModel = "gpt-mini"
                $0.chatAIProviderID = "openai"
                $0.chatAIModel = "gpt-mini"
            },
            automatic: foundation, modes: [.cloud, .local, .cloud, .cloud, .cloud]),
        // Summary and chat on different providers.
        Setup(
            settings: settings {
                $0.summaryAIProviderID = "ollama"
                $0.chatAIProviderID = "openai"
            },
            automatic: foundation, modes: [.local, .off, .local, .keep, .off]),
    ])
    func untouchedChoicesWriteNothing(setup: Setup) {
        let context = Self.context(automatic: setup.automatic)
        var choices = SetupChoices(settings: setup.settings, context: context)
        #expect(SetupFeature.allCases.map { choices[$0].mode } == setup.modes)
        #expect(choices.applying(to: setup.settings, answered: Self.all, context: context) == setup.settings)
        // A row switched away and back may have lost its ids.
        for feature in SetupFeature.allCases { choices[feature] = SetupChoice(mode: choices[feature].mode) }
        #expect(choices.applying(to: setup.settings, answered: Self.all, context: context) == setup.settings)
    }

    @Test func changedChoicesReadBack() {
        do {
            // Every row to the cloud, then most of them back.
            let context = Self.context()
            var choices = SetupChoices(settings: Self.settings(), context: context)
            choices[.transcription] = SetupChoice(mode: .cloud, providerID: "openai")
            choices[.diarization] = SetupChoice(mode: .cloud, providerID: "openai")
            choices[.liveTranscript] = SetupChoice(mode: .cloud)
            choices[.summaryChat] = SetupChoice(mode: .cloud, providerID: "openai", modelID: "gpt-mini")
            choices[.libraryChat] = SetupChoice(mode: .cloud, providerID: "openai", modelID: "text-embedding-3-large")
            var cloud = choices.applying(to: Self.settings(), answered: Self.all, context: context)
            #expect(SetupChoices(settings: cloud, context: context) == choices)
            // The embedding model is saved with the provider, whose preset was not saved before.
            #expect(cloud.providers.map(\.embeddingModel) == ["text-embedding-3-large"])
            #expect(cloud.embeddingAPIModel.isEmpty)

            cloud.realtimeAsFinal = true
            choices[.transcription] = SetupChoice(mode: .cloud, providerID: "deepgram")
            choices[.diarization] = SetupChoice(mode: .local, modelID: ModelCatalog.defaultDiarizer.id)
            choices[.liveTranscript] = SetupChoice(mode: .off)
            choices[.summaryChat] = SetupChoice(mode: .local, providerID: "ollama", modelID: "llama")
            choices[.libraryChat] = SetupChoice(mode: .local, modelID: "mlx-qwen3-embedding-0.6b")
            let mixed = choices.applying(to: cloud, answered: Self.all, context: context)
            #expect(SetupChoices(settings: mixed, context: context) == choices)
            // The catalog default is stored as nil, and leaving realtime drops its "as the transcript" switch.
            #expect(mixed.defaultDiarizerModelID == nil)
            #expect(!mixed.realtimeAsFinal)
            #expect(mixed.transcribeWhileRecording)
        }
        do {
            // Only the transcription moves to the cloud: the live transcript stays on this computer.
            let context = Self.context()
            let before = Self.settings {
                $0.cloudLiveSource = .realtime
                $0.realtimeAsFinal = true
            }
            var choices = SetupChoices(settings: before, context: context)
            choices[.transcription] = SetupChoice(mode: .cloud, providerID: "openai")
            let after = choices.applying(to: before, answered: Self.all, context: context)
            #expect(SetupChoices(settings: after, context: context) == choices)
            #expect(after.cloudLiveSource == .local)
            #expect(after.transcribeWhileRecording)
            #expect(!after.realtimeAsFinal)
        }
        do {
            // Library chat turned on keeps the stored local embedder, not the default one.
            let context = Self.context()
            let before = Self.settings { $0.embeddingModelID = "mlx-bge-m3" }
            var choices = SetupChoices(settings: before, context: context)
            choices[.libraryChat] = SetupChoice(mode: .local)
            let after = choices.applying(to: before, answered: Self.all, context: context)
            #expect(after == Self.settings {
                $0.embeddingModelID = "mlx-bge-m3"
                $0.ragEnabled = true
            })
        }
        do {
            // A cloud key saved in the wizard moves the automatic pick to the cloud: the Local row must not follow.
            let choices = SetupChoices(settings: Self.settings(), context: Self.context(automatic: "ollama"))
            let later = Self.context(automatic: "openai")
            let after = choices.applying(to: Self.settings(), answered: Self.all, context: later)
            #expect(after == Self.settings {
                $0.summaryAIProviderID = "ollama"
                $0.chatAIProviderID = "ollama"
            })
            #expect(SetupChoices(settings: after, context: later) == choices)
        }
        do {
            // Changed, then reverted: the revert is written back.
            let context = Self.context()
            let before = Self.settings {
                $0.defaultASRModelID = "cloud:openai"
                $0.cloudLiveSource = .local
                $0.defaultDiarizerModelID = "diarizer-other"
                $0.diarization = true
                $0.summaryAIProviderID = "ollama"
                $0.summaryAIModel = "llama"
                $0.chatAIProviderID = "ollama"
                $0.chatAIModel = "llama"
                $0.ragEnabled = true
                $0.embeddingModelID = "api:ollama"
            }
            let original = SetupChoices(settings: before, context: context)
            var choices = original
            choices[.transcription] = SetupChoice(mode: .local)
            choices[.diarization] = SetupChoice(mode: .off)
            choices[.summaryChat] = SetupChoice(mode: .cloud, providerID: "openai", modelID: "gpt")
            choices[.libraryChat] = SetupChoice(mode: .off)
            let changed = choices.applying(to: before, answered: Self.all, context: context)
            #expect(SetupFeature.allCases.map { SetupChoices(settings: changed, context: context)[$0].mode }
                == [.local, .off, .local, .cloud, .off])
            #expect(changed.defaultASRModelID == nil)
            // The provider's own default model is stored as nil.
            #expect(changed.summaryAIProviderID == "openai" && changed.summaryAIModel == nil)
            #expect(original.applying(to: changed, answered: Self.all, context: context) == before)
        }
    }

    /// The other rows of the same answer are still written, and Live follows the transcription that really applies.
    @Test func choicesThatCannotRunChangeNothing() {
        let context = Self.context(automatic: "openai", languageModels: [], ollamaUsable: false)
        let before = Self.settings()
        var choices = SetupChoices(settings: before, context: context)
        choices[.transcription] = SetupChoice(mode: .cloud, providerID: "anthropic")
        choices[.liveTranscript] = SetupChoice(mode: .off)
        choices[.summaryChat] = SetupChoice(mode: .local)
        choices[.libraryChat] = SetupChoice(mode: .cloud)
        let after = choices.applying(to: before, answered: Self.all, context: context)
        #expect(after == Self.settings { $0.transcribeWhileRecording = false })
    }

    @Test func stepsSkipProvidersAndModelsNothingNeeds() {
        let optional: Set<SetupStep> = [.cloudProviders, .builtInModels]
        func shown(_ choices: SetupChoices, _ context: SetupContext) -> [SetupStep] {
            choices.steps(context: context).filter(optional.contains)
        }
        let context = Self.context()
        var choices = SetupChoices(settings: Self.settings(), context: context)
        #expect(choices.steps(context: context) == SetupStep.allCases.filter { !optional.contains($0) })
        #expect(shown(choices, Self.context(installed: [Self.foundation])) == [.builtInModels])

        choices[.transcription] = SetupChoice(mode: .cloud, providerID: "openai")
        #expect(shown(choices, context) == [.cloudProviders])
        // A live transcript on this computer still needs a local speech model.
        #expect(shown(choices, Self.context(installed: [Self.foundation])) == [.cloudProviders, .builtInModels])
    }
}
