import Foundation

/// An AI feature the setup wizard asks about, in row order.
public enum SetupFeature: String, CaseIterable, Sendable {
    case transcription, diarization, liveTranscript, summaryChat, libraryChat
}

public enum SetupMode: String, Sendable {
    /// On this computer: in-app models and local hosts.
    case local
    /// A cloud API or a CLI.
    case cloud
    case off
    /// A setup one row cannot show: never written until the user picks another mode.
    case keep
}

/// One row's answer. A choice with only its mode, the one the settings already have, changes nothing.
public struct SetupChoice: Equatable, Sendable {
    public var mode: SetupMode
    /// Cloud rows and `.summaryChat`: the provider (a `ProviderConfig` id, or an in-app language model's catalog id).
    /// Always nil for `.liveTranscript`, whose cloud provider is the transcription one.
    public var providerID: String?
    /// `.transcription` and `.diarization`: the local engine id. `.libraryChat`: the local embedder id, or a cloud
    /// provider's embedding model. `.summaryChat`: the model, nil = the provider's default. Off rows carry the stored
    /// id, so turning them on again finds it.
    public var modelID: String?

    public init(mode: SetupMode, providerID: String? = nil, modelID: String? = nil) {
        self.mode = mode
        self.providerID = providerID
        self.modelID = modelID
    }
}

/// The wizard's pages, in order.
public enum SetupStep: String, CaseIterable, Sendable {
    case welcome, consent, microphone, systemAudio, aiChoices, cloudProviders, builtInModels
    case language, recording, calendar, summariesChat, tagsFolders, done
}

/// What the app knows and the core cannot: the OS's models, the providers and what they can do. Built again for every
/// call, so keys and downloads of the wizard's own steps count.
public struct SetupContext: Equatable, Sendable {
    public enum Capability: String, Sendable {
        case transcribe, diarize, streamLive, embed, chat
    }

    public struct Provider: Equatable, Sendable {
        public var id: String
        /// A `.local` config or a loopback base URL: counts as "On this computer" for text features.
        public var isLocalHost: Bool
        /// Can run now: its key is saved, or the host or CLI is enabled.
        public var isUsable: Bool
        public var capabilities: Set<Capability>
        /// The config's `defaultModel`.
        public var defaultModel: String
        /// The embedding model filled in when the config has none; empty = no suggestion.
        public var suggestedEmbeddingModel: String

        public init(
            id: String, isLocalHost: Bool = false, isUsable: Bool, capabilities: Set<Capability>,
            defaultModel: String = "", suggestedEmbeddingModel: String = ""
        ) {
            self.id = id
            self.isLocalHost = isLocalHost
            self.isUsable = isUsable
            self.capabilities = capabilities
            self.defaultModel = defaultModel
            self.suggestedEmbeddingModel = suggestedEmbeddingModel
        }
    }

    /// The catalog defaults, stored as nil.
    public var defaultASRModelID: String
    public var defaultDiarizerModelID: String
    /// The embedder a row moved to Local gets: the catalog default, or `apple-nl` where no embedding model runs.
    public var localEmbeddingModelID: String
    /// In-app language models that run on this OS (installed, downloading or downloadable), the recommended one first.
    public var languageModelIDs: [String]
    /// Catalog ids ready to run, system models that need no download (Apple Speech, Foundation Models) included.
    public var installedModelIDs: Set<String>
    /// The configured providers and the presets, in the app's order.
    public var providers: [Provider]
    /// The provider a nil summary and chat provider resolves to now; nil = none can run.
    public var automaticProviderID: String?

    public init(
        defaultASRModelID: String, defaultDiarizerModelID: String, localEmbeddingModelID: String,
        languageModelIDs: [String], installedModelIDs: Set<String>, providers: [Provider], automaticProviderID: String?
    ) {
        self.defaultASRModelID = defaultASRModelID
        self.defaultDiarizerModelID = defaultDiarizerModelID
        self.localEmbeddingModelID = localEmbeddingModelID
        self.languageModelIDs = languageModelIDs
        self.installedModelIDs = installedModelIDs
        self.providers = providers
        self.automaticProviderID = automaticProviderID
    }

    fileprivate func provider(_ id: String?) -> Provider? { providers.first { $0.id == id } }

    /// Whether provider `id` can run now.
    public func isUsable(_ id: String?) -> Bool { provider(id)?.isUsable ?? false }

    fileprivate func can(_ capability: Capability, _ id: String?) -> Bool {
        provider(id)?.capabilities.contains(capability) ?? false
    }

    /// An in-app language model or a local host.
    fileprivate func isLocal(_ id: String) -> Bool {
        ModelCatalog.entry(id: id)?.kind == .llm || provider(id)?.isLocalHost == true
    }

    fileprivate func isLocalEmbedder(_ id: String) -> Bool {
        ModelCatalog.entry(id: id)?.kind == .embedding || id == appleEmbedderID
            || dropping(apiEmbedderPrefix, from: id).map(isLocal) == true
    }
}

/// Engine id prefix of a cloud transcriber or diarizer (`CloudTranscription.engineID`, which the core cannot import).
private let cloudEnginePrefix = "cloud:"
/// The app's `AppModel.apiEmbedderPrefix`.
private let apiEmbedderPrefix = "api:"
/// `AppleTextEmbedder`, which needs no download.
private let appleEmbedderID = "apple-nl"

/// The rest of `id` after `prefix`; nil when it does not start with it.
private func dropping(_ prefix: String, from id: String?) -> String? {
    guard let id, id.hasPrefix(prefix) else { return nil }
    return String(id.dropFirst(prefix.count))
}

/// `text` trimmed; nil when nothing is left.
private func nonBlank(_ text: String?) -> String? {
    let text = text?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
    return text.isEmpty ? nil : text
}

/// The wizard's AI choices: prefilled from the settings, and written back so that a row the user did not change leaves
/// its settings exactly as they are.
public struct SetupChoices: Equatable, Sendable {
    private var choices: [SetupFeature: SetupChoice] = [:]

    public subscript(feature: SetupFeature) -> SetupChoice {
        get { choices[feature] ?? SetupChoice(mode: .keep) }
        set { choices[feature] = newValue }
    }

    // MARK: Prefill

    public init(settings: AppSettings, context: SetupContext) {
        self[.transcription] = Self.engine(settings.defaultASRModelID ?? context.defaultASRModelID)
        let diarizer = settings.defaultDiarizerModelID ?? context.defaultDiarizerModelID
        self[.diarization] = settings.diarization ? Self.engine(diarizer) : SetupChoice(mode: .off, modelID: diarizer)
        self[.liveTranscript] = SetupChoice(mode: Self.liveMode(settings, context))
        self[.summaryChat] = Self.summaryChat(settings, context)
        self[.libraryChat] = Self.libraryChat(settings, context)
    }

    private static func engine(_ id: String) -> SetupChoice {
        if let providerID = dropping(cloudEnginePrefix, from: id) {
            return SetupChoice(mode: .cloud, providerID: providerID)
        }
        return SetupChoice(mode: .local, modelID: id)
    }

    /// `transcribeWhileRecording` switches every live transcript; `cloudLiveSource` counts only with a cloud engine.
    private static func liveMode(_ settings: AppSettings, _ context: SetupContext) -> SetupMode {
        guard let providerID = dropping(cloudEnginePrefix, from: settings.defaultASRModelID) else {
            return settings.transcribeWhileRecording ? .local : .off
        }
        if settings.cloudLiveSource == .off { return .off }
        guard settings.transcribeWhileRecording else { return .keep }
        if settings.cloudLiveSource == .local { return .local }
        return context.can(.streamLive, providerID) ? .cloud : .keep
    }

    private static func summaryChat(_ settings: AppSettings, _ context: SetupContext) -> SetupChoice {
        let summary = languageModel(settings.summaryAIProviderID, settings.summaryAIModel, context)
        guard summary == languageModel(settings.chatAIProviderID, settings.chatAIModel, context) else {
            return SetupChoice(mode: .keep)
        }
        return summary
    }

    /// A saved provider and model; a nil provider shows the automatic pick (Local with no provider when none can run).
    private static func languageModel(_ saved: String?, _ model: String?, _ context: SetupContext) -> SetupChoice {
        guard let id = saved ?? context.automaticProviderID else { return SetupChoice(mode: .local) }
        return SetupChoice(
            mode: context.isLocal(id) ? .local : .cloud, providerID: id,
            modelID: saved == nil ? nil : customModel(model, of: id, context))
    }

    /// `model`, or nil when it is the provider's default (an in-app model's is itself).
    private static func customModel(_ model: String?, of providerID: String, _ context: SetupContext) -> String? {
        let model = nonBlank(model)
        return model == context.provider(providerID)?.defaultModel ?? providerID ? nil : model
    }

    private static func libraryChat(_ settings: AppSettings, _ context: SetupContext) -> SetupChoice {
        let id = settings.embeddingModelID
        guard settings.ragEnabled else { return SetupChoice(mode: .off, modelID: id) }
        if context.isLocalEmbedder(id) { return SetupChoice(mode: .local, modelID: id) }
        guard let providerID = dropping(apiEmbedderPrefix, from: id) else { return SetupChoice(mode: .keep) }
        return SetupChoice(
            mode: .cloud, providerID: providerID, modelID: savedEmbeddingModel(of: providerID, in: settings))
    }

    private static func savedEmbeddingModel(of providerID: String, in settings: AppSettings) -> String? {
        nonBlank(settings.providers.first { $0.id == providerID }?.embeddingModel)
    }

    // MARK: Write back

    /// `settings` with the `answered` rows that differ from what `settings` already say, each written whole. A row that
    /// cannot run (no usable provider, no local model) is left as it is. Pass the current settings and a context built
    /// now: the automatic summary provider may have changed since the prefill, and a Local row then names its own.
    public func applying(
        to settings: AppSettings, answered: Set<SetupFeature>, context: SetupContext
    ) -> AppSettings {
        let current = SetupChoices(settings: settings, context: context)
        var result = settings
        // In row order: Live reads the transcription engine written just before.
        for feature in SetupFeature.allCases where answered.contains(feature) {
            let (choice, before) = (self[feature], current[feature])
            let engineMoved = feature == .liveTranscript
                && Self.engine(result.defaultASRModelID ?? "").mode != current[.transcription].mode
            guard engineMoved || (choice != before && choice != SetupChoice(mode: before.mode)),
                  let resolved = resolved(feature, in: result, context), engineMoved || resolved != before
            else { continue }
            Self.write(resolved, for: feature, to: &result, context)
        }
        return result
    }

    /// The row's choice with every id it needs and no leftover of another mode; nil when it cannot run.
    private func resolved(_ feature: SetupFeature, in settings: AppSettings, _ context: SetupContext) -> SetupChoice? {
        let choice = self[feature]
        func cloud(_ capability: SetupContext.Capability) -> SetupChoice? {
            guard context.isUsable(choice.providerID), context.can(capability, choice.providerID) else { return nil }
            return SetupChoice(mode: .cloud, providerID: choice.providerID)
        }
        func localEngine(saved: String?, default defaultID: String) -> SetupChoice {
            let id = [choice.modelID, saved].compactMap { $0 }.first { !$0.hasPrefix(cloudEnginePrefix) }
            return SetupChoice(mode: .local, modelID: id ?? defaultID)
        }
        switch (feature, choice.mode) {
        case (_, .keep), (.transcription, .off), (.summaryChat, .off):
            return nil
        case (.transcription, .local):
            return localEngine(saved: settings.defaultASRModelID, default: context.defaultASRModelID)
        case (.transcription, .cloud):
            return cloud(.transcribe)
        case (.diarization, .local):
            return localEngine(saved: settings.defaultDiarizerModelID, default: context.defaultDiarizerModelID)
        case (.diarization, .cloud):
            return cloud(.diarize)
        case (.diarization, .off):
            return SetupChoice(mode: .off, modelID: settings.defaultDiarizerModelID ?? context.defaultDiarizerModelID)
        case (.liveTranscript, .cloud):
            let providerID = dropping(cloudEnginePrefix, from: settings.defaultASRModelID)
            return context.isUsable(providerID) && context.can(.streamLive, providerID)
                ? SetupChoice(mode: .cloud) : nil
        case (.liveTranscript, _):
            return SetupChoice(mode: choice.mode)
        case (.summaryChat, .local):
            return localLanguageModel(context)
        case (.summaryChat, .cloud):
            guard let id = choice.providerID, !context.isLocal(id), var resolved = cloud(.chat) else { return nil }
            resolved.modelID = Self.customModel(choice.modelID, of: id, context)
            return resolved
        case (.libraryChat, .local):
            let id = [choice.modelID, settings.embeddingModelID].compactMap { $0 }.first(where: context.isLocalEmbedder)
            return SetupChoice(mode: .local, modelID: id ?? context.localEmbeddingModelID)
        case (.libraryChat, .cloud):
            guard let id = choice.providerID, !context.isLocal(id), var resolved = cloud(.embed) else { return nil }
            // An embedder id carried over from a Local or Off row is no model name of the provider.
            let picked = nonBlank(choice.modelID).flatMap {
                context.isLocalEmbedder($0) || $0.hasPrefix(apiEmbedderPrefix) || $0 == settings.embeddingModelID
                    ? nil : $0
            }
            resolved.modelID = picked ?? Self.savedEmbeddingModel(of: id, in: settings)
            return resolved
        case (.libraryChat, .off):
            return SetupChoice(mode: .off, modelID: settings.embeddingModelID)
        }
    }

    /// Local "Summaries and chat": the picked provider when it runs on this computer, else an installed in-app model, a
    /// local host, or the recommended model to download; nil when there is none.
    private func localLanguageModel(_ context: SetupContext) -> SetupChoice? {
        func isUsableHost(_ id: String) -> Bool {
            context.isLocal(id) && context.isUsable(id) && context.can(.chat, id)
        }
        let choice = self[.summaryChat]
        if let id = choice.providerID, context.languageModelIDs.contains(id) || isUsableHost(id) {
            return SetupChoice(mode: .local, providerID: id, modelID: Self.customModel(choice.modelID, of: id, context))
        }
        let id = context.languageModelIDs.first(where: context.installedModelIDs.contains)
            ?? context.providers.map(\.id).first(where: isUsableHost)
            ?? context.languageModelIDs.first
        return id.map { SetupChoice(mode: .local, providerID: $0) }
    }

    /// The same rules as the app's own setters (`setDefaultASRModel`, `setDefaultDiarizer`, `setCloudLiveSource`,
    /// `setAIModel`, the embedder picker).
    private static func write(
        _ choice: SetupChoice, for feature: SetupFeature, to settings: inout AppSettings, _ context: SetupContext
    ) {
        func engineID(default defaultID: String) -> String? {
            if let providerID = choice.providerID { return cloudEnginePrefix + providerID }
            return choice.modelID == defaultID ? nil : choice.modelID
        }
        switch feature {
        case .transcription:
            settings.defaultASRModelID = engineID(default: context.defaultASRModelID)
        case .diarization:
            settings.diarization = choice.mode != .off
            if settings.diarization {
                settings.defaultDiarizerModelID = engineID(default: context.defaultDiarizerModelID)
            }
        case .liveTranscript:
            let cloudEngine = dropping(cloudEnginePrefix, from: settings.defaultASRModelID) != nil
            // With a cloud engine the source alone turns it off.
            if choice.mode != .off || !cloudEngine { settings.transcribeWhileRecording = choice.mode != .off }
            guard cloudEngine else { return }
            let source: CloudLiveSource = choice.mode == .off ? .off : choice.mode == .local ? .local : .realtime
            if settings.cloudLiveSource == .realtime, source != .realtime { settings.realtimeAsFinal = false }
            settings.cloudLiveSource = source
        case .summaryChat:
            settings.summaryAIProviderID = choice.providerID
            settings.summaryAIModel = choice.modelID
            settings.chatAIProviderID = choice.providerID
            settings.chatAIModel = choice.modelID
        case .libraryChat:
            settings.ragEnabled = choice.mode != .off
            if choice.mode == .local, let id = choice.modelID { settings.embeddingModelID = id }
            if choice.mode == .cloud, let id = choice.providerID {
                settings.embeddingModelID = apiEmbedderPrefix + id
                let model = choice.modelID ?? context.provider(id)?.suggestedEmbeddingModel
                if let model = nonBlank(model) { setEmbeddingModel(model, of: id, in: &settings) }
            }
        }
    }

    /// Saved with the provider, whose preset is added when it was not saved yet (`AppModel.updateProvider`).
    private static func setEmbeddingModel(_ model: String, of providerID: String, in settings: inout AppSettings) {
        guard savedEmbeddingModel(of: providerID, in: settings) != model else { return }
        if let index = settings.providers.firstIndex(where: { $0.id == providerID }) {
            settings.providers[index].embeddingModel = model
        } else if var preset = ProviderConfig.presets.first(where: { $0.id == providerID }) {
            preset.embeddingModel = model
            settings.providers.append(preset)
        }
    }

    // MARK: Steps

    /// The pages to show: "Cloud providers" only with a Cloud row, "Built-in models" only when a Local row needs a
    /// model that is not installed.
    public func steps(context: SetupContext) -> [SetupStep] {
        SetupStep.allCases.filter { step in
            switch step {
            case .cloudProviders: SetupFeature.allCases.contains { self[$0].mode == .cloud }
            case .builtInModels: SetupFeature.allCases.contains { needsModel($0, context) }
            default: true
            }
        }
    }

    private func needsModel(_ feature: SetupFeature, _ context: SetupContext) -> Bool {
        let choice = self[feature]
        guard choice.mode == .local else { return false }
        let installed = context.installedModelIDs
        switch feature {
        case .transcription:
            return !installed.contains(choice.modelID ?? context.defaultASRModelID)
        case .diarization:
            return !installed.contains(choice.modelID ?? context.defaultDiarizerModelID)
        case .liveTranscript:
            // With a cloud engine any installed speech model can show it.
            return !ModelCatalog.asr.contains { installed.contains($0.id) }
        case .summaryChat:
            guard let id = localLanguageModel(context)?.providerID else { return true }
            return context.languageModelIDs.contains(id) && !installed.contains(id)
        case .libraryChat:
            let id = choice.modelID ?? context.localEmbeddingModelID
            // Where the default is Apple's embedder, the app reads a saved catalog embedder as it too.
            return context.localEmbeddingModelID != appleEmbedderID
                && ModelCatalog.entry(id: id)?.kind == .embedding && !installed.contains(id)
        }
    }
}
