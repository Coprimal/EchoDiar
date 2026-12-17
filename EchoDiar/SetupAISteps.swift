import EchoAI
import EchoCore
import SwiftUI

/// `AppleTextEmbedder`, which needs no download: a Library chat model that is no catalog entry.
private let appleEmbedderID = "apple-nl"

/// How the AI steps edit `choices`: every click, the shortcuts included, goes through `pick(_:for:)` or
/// `pickProvider(_:for:)`.
extension SetupWizardModel {
    // MARK: Modes

    /// What `feature`'s row offers: Live's Cloud only while the transcription provider can stream, and "Keep current"
    /// only for a row that started with it.
    func modes(for feature: SetupFeature) -> [SetupMode] {
        var modes: [SetupMode] = switch feature {
        case .transcription, .summaryChat: [.local, .cloud]
        case .liveTranscript: canStreamLive ? [.local, .cloud, .off] : [.local, .off]
        case .diarization, .libraryChat: [.local, .cloud, .off]
        }
        if let kept = started(feature).first(where: { $0.mode == .keep }),
           feature != .liveTranscript || canRunLive(kept) {
            modes.append(.keep)
        }
        return modes
    }

    /// Moves a row to `mode`. The mode it started with brings its whole choice back, so the row counts as unchanged.
    func pick(_ mode: SetupMode, for feature: SetupFeature) {
        // Also for a Live that already shows as Local: picked now, it stays there.
        if feature == .liveTranscript { blockedLive = nil }
        guard choices[feature].mode != mode else { return }
        if let choice = started(feature).first(where: { $0.mode == mode }) {
            choices[feature] = choice
        } else {
            // An id stays only where it names something: the stored one of a Local row, never a Cloud row's model.
            choices[feature] = SetupChoice(
                mode: mode, providerID: mode == .cloud ? suggestedProvider(for: feature) : nil,
                modelID: mode == .local ? storedLocalID(feature) : nil)
        }
        if feature == .transcription { settleLive() }
    }

    /// The shortcut "Everything on this computer", features that are off included.
    func pickEverythingLocal() {
        SetupFeature.allCases.forEach { pick(.local, for: $0) }
    }

    /// The shortcut "Cloud where it helps": the two features where a bigger model gives a better result. The others
    /// stay as they are: they run well here, and a cloud one costs on top of the transcription.
    func pickCloudWhereItHelps() {
        pick(.cloud, for: .transcription)
        pick(.cloud, for: .summaryChat)
    }

    /// The choices `feature` can go back to as they were: the one of the last Continue, then the settings'.
    private func started(_ feature: SetupFeature) -> [SetupChoice] {
        [baseline[feature], SetupChoices(settings: app.settings, context: context)[feature]]
    }

    /// The local engine or embedder saved for a row that is off; nil = the default one.
    private func storedLocalID(_ feature: SetupFeature) -> String? {
        started(feature).compactMap(\.modelID).first { id in
            switch feature {
            case .transcription, .diarization:
                CloudTranscription.providerID(engineID: id) == nil
            case .libraryChat:
                ModelCatalog.entry(id: id)?.kind == .embedding || id == "apple-nl"
                    || context.providers.contains { $0.isLocalHost && AppModel.apiEmbedderPrefix + $0.id == id }
            case .liveTranscript, .summaryChat:
                false
            }
        }
    }

    // MARK: Live transcript

    private var canStreamLive: Bool {
        choices[.transcription].mode == .cloud && context.providers.contains {
            $0.id == choices[.transcription].providerID && $0.capabilities.contains(.streamLive)
        }
    }

    /// Whether the picked transcription runs `live` as its row says. A kept realtime source, idle because its provider
    /// cannot stream, would start with one that can, and bill.
    private func canRunLive(_ live: SetupChoice) -> Bool {
        switch live.mode {
        case .cloud: canStreamLive
        case .keep: !(canStreamLive && app.settings.transcribeWhileRecording)
        case .local, .off: true
        }
    }

    /// After a change of the transcription: Live goes to Local when it cannot run as picked, and back once it can.
    private func settleLive() {
        let live = blockedLive ?? choices[.liveTranscript]
        blockedLive = canRunLive(live) ? nil : live
        choices[.liveTranscript] = blockedLive == nil ? live : SetupChoice(mode: .local)
    }

    // MARK: Cloud providers

    /// The providers `feature`'s Cloud mode offers, set up or not. A CLI only once it is turned on in Settings; a local
    /// host is no cloud for text.
    func providers(for feature: SetupFeature) -> [ProviderConfig] {
        let capability: SetupContext.Capability = switch feature {
        case .transcription: .transcribe
        case .diarization: .diarize
        case .liveTranscript: .streamLive
        case .summaryChat: .chat
        case .libraryChat: .embed
        }
        let isText = feature == .summaryChat || feature == .libraryChat
        let capable = context.providers.filter { $0.capabilities.contains(capability) && !(isText && $0.isLocalHost) }
        return app.providerConfigs.filter { config in
            capable.contains { $0.id == config.id && ($0.isUsable || CloudTranscription.needsKey(config)) }
        }
    }

    /// Picks `id` for a Cloud row. Another provider never keeps the model's name.
    func pickProvider(_ id: String, for feature: SetupFeature) {
        guard choices[feature].providerID != id else { return }
        choices[feature] = started(feature).first { $0.mode == .cloud && $0.providerID == id }
            ?? SetupChoice(mode: .cloud, providerID: id)
        if feature == .transcription { settleLive() }
    }

    /// The provider a row moved to Cloud starts with: the one saved for it while it was off, one another Cloud row
    /// uses, one that can run now, else the first. Nil for Live, which follows the transcription.
    private func suggestedProvider(for feature: SetupFeature) -> String? {
        guard feature != .liveTranscript else { return nil }
        let capable = providers(for: feature).map(\.id)
        let saved = capable.filter { id in
            started(feature).contains {
                $0.modelID == CloudTranscription.engineID(providerID: id) || $0.modelID == AppModel.apiEmbedderPrefix + id
            }
        }
        let used = SetupFeature.allCases.filter { $0 != feature }.compactMap(cloudProvider)
        return saved.first ?? used.first(where: capable.contains) ?? capable.first(where: context.isUsable)
            ?? capable.first
    }

    /// The provider `feature`'s Cloud row runs on; nil for another mode.
    func cloudProvider(of feature: SetupFeature) -> String? {
        guard choices[feature].mode == .cloud else { return nil }
        return choices[feature == .liveTranscript ? .transcription : feature].providerID
    }

    /// The distinct providers of the Cloud rows, in row order.
    var cloudProviderIDs: [String] {
        var ids: [String] = []
        for id in SetupFeature.allCases.compactMap(cloudProvider) where !ids.contains(id) { ids.append(id) }
        return ids
    }

    func config(_ id: String?) -> ProviderConfig? { app.providerConfigs.first { $0.id == id } }

    func name(_ id: String) -> String {
        guard let config = config(id) else { return ModelCatalog.entry(id: id)?.displayName ?? id }
        return config.displayName.isEmpty ? String(localized: "Untitled") : config.displayName
    }

    /// Whether `feature`'s Cloud provider has no model of its own to fall back on, so its name is asked.
    func needsModelName(_ feature: SetupFeature) -> Bool {
        guard let config = config(cloudProvider(of: feature)) else { return false }
        switch feature {
        case .summaryChat:
            return config.kind != .cli && config.defaultModel.trimmingCharacters(in: .whitespaces).isEmpty
        case .libraryChat:
            return config.embeddingModel.trimmingCharacters(in: .whitespaces).isEmpty
                && RAGSettingsView.suggestedModels[config.preset ?? ""] == nil
        case .transcription, .diarization, .liveTranscript:
            return false
        }
    }

    func modelName(_ feature: SetupFeature) -> Binding<String> {
        Binding(get: { self.choices[feature].modelID ?? "" },
                set: { self.choices[feature].modelID = $0.isEmpty ? nil : $0 })
    }

    func typedKey(_ id: String) -> Binding<String> {
        Binding(get: { self.typedKeys[id] ?? "" }, set: { self.typedKeys[id] = $0 })
    }

    /// The keys still in a field; one the Keychain refuses stays there, and its provider without a key.
    func saveTypedKeys() {
        for id in cloudProviderIDs { try? saveAPIKey(typedKey(id), providerID: id, model: app) }
    }

    // MARK: Built-in models

    /// The features "Built-in models" lists the models of, in its order. Live has none of its own: it uses a speech
    /// model.
    static let builtInModelFeatures: [SetupFeature] = [.summaryChat, .transcription, .diarization, .libraryChat]

    /// What a Local "Summaries and chat" can run on: the in-app models, then the local hosts that are set up. The one it
    /// runs on is always in it.
    var languageModelChoices: [String] {
        var ids = context.languageModelIDs + localHostIDs
        if let id = languageModelID, !ids.contains(id) { ids.insert(id, at: 0) }
        return ids
    }

    /// The one it runs on, as `SetupChoices` picks it: the picked one, else one ready to run, else the recommended one.
    var languageModelID: String? {
        let local = context.languageModelIDs
        if let id = choices[.summaryChat].providerID, local.contains(id) || localHostIDs.contains(id) { return id }
        return local.first(where: context.installedModelIDs.contains) ?? localHostIDs.first ?? local.first
    }

    func pickLanguageModel(_ id: String) {
        choices[.summaryChat] = started(.summaryChat).first { $0.mode == .local && $0.providerID == id }
            ?? SetupChoice(mode: .local, providerID: id)
    }

    private var localHostIDs: [String] {
        context.providers.filter { $0.isLocalHost && $0.isUsable && $0.capabilities.contains(.chat) }.map(\.id)
    }

    /// The models "Built-in models" lists for `feature`, as Settings lists them on this computer (a system model only
    /// when it runs here), by tier as there. The one the Local row runs, and the one it started with, are always in it.
    func builtInModelIDs(_ feature: SetupFeature) -> [String] {
        var ids: [String]
        switch feature {
        case .summaryChat:
            return languageModelChoices
        case .transcription, .diarization:
            let kind: ModelEntry.Kind = feature == .transcription ? .asr : .diarization
            let entries = ModelTierSections.entries.filter {
                $0.kind == kind && ($0.repo != nil || context.installedModelIDs.contains($0.id))
            }
            ids = ([.system] + ModelEntry.Tier.allCases.filter { $0 != .system })
                .flatMap { tier in entries.filter { $0.tier == tier }.map(\.id) }
        case .libraryChat:
            ids = AppModel.localEmbeddingEntries.map(\.id) + [appleEmbedderID]
        case .liveTranscript:
            return []
        }
        let kept = ([choices[feature]] + started(feature)).compactMap { localModelID($0, feature) }
        for id in kept where !ids.contains(id) { ids.insert(id, at: 0) }
        return ids
    }

    /// The model `feature`'s Local row runs; nil for another mode.
    func usedModelID(_ feature: SetupFeature) -> String? {
        guard feature == .summaryChat else { return localModelID(choices[feature], feature) }
        return choices[feature].mode == .local ? languageModelID : nil
    }

    /// The model a Local `choice` of transcription, diarization or Library chat runs; nil for another mode.
    private func localModelID(_ choice: SetupChoice, _ feature: SetupFeature) -> String? {
        guard choice.mode == .local else { return nil }
        switch feature {
        case .transcription:
            return choice.modelID ?? context.defaultASRModelID
        case .diarization:
            return choice.modelID ?? context.defaultDiarizerModelID
        case .libraryChat:
            let id = choice.modelID ?? context.localEmbeddingModelID
            // As `effectiveEmbeddingModelID`: where MLX does not run, the app reads an MLX embedder as Apple's.
            return !PlatformFeatures.localMLX && ModelCatalog.entry(id: id)?.runtime == .mlx ? appleEmbedderID : id
        case .liveTranscript, .summaryChat:
            return nil
        }
    }

    /// Makes `id` the model `feature`'s Local row runs. The one it runs already changes nothing, so a step only looked
    /// at answers nothing; the one it started with brings its whole choice back.
    func pickModel(_ id: String, for feature: SetupFeature) {
        guard choices[feature].mode == .local, id != usedModelID(feature) else { return }
        if feature == .summaryChat { return pickLanguageModel(id) }
        let defaultID = switch feature {
        case .transcription: context.defaultASRModelID
        case .diarization: context.defaultDiarizerModelID
        default: context.localEmbeddingModelID
        }
        choices[feature] = started(feature).first { $0.mode == .local && ($0.modelID ?? defaultID) == id }
            ?? SetupChoice(mode: .local, modelID: id)
    }

    /// Whether Settings has a list of `feature`'s models on this computer: MLX embedders run only on Apple silicon.
    func hasLocalModelsInSettings(_ feature: SetupFeature) -> Bool {
        feature != .libraryChat || LocalAIGroup.embedding.isShown
    }

    /// Settings › AI Providers › Local AI on the models of `feature`: "More in Settings".
    func openLocalModels(_ feature: SetupFeature) {
        let (group, key): (LocalAIGroup, String) = switch feature {
        case .transcription, .liveTranscript: (.transcription, "Transcription models")
        case .diarization: (.diarization, "Diarization models")
        case .summaryChat where context.languageModelIDs.isEmpty: (.localHosts, "Local hosts")
        case .summaryChat: (.languageModels, "Language models")
        case .libraryChat: (.embedding, "Embedding models")
        }
        app.settingsLocalAIGroup = group
        app.openSettings(tab: .providers, subTab: "localAI", highlight: key)
    }
}

extension SetupFeature {
    var title: LocalizedStringResource {
        switch self {
        case .transcription: "Transcription"
        case .diarization: "Tell speakers apart"
        case .liveTranscript: "Live transcript"
        case .summaryChat: "Summaries and chat"
        case .libraryChat: "Library chat"
        }
    }

    fileprivate var summary: LocalizedStringResource {
        switch self {
        case .transcription: "Turns the recording into text."
        case .diarization: "Labels who said what in the meeting audio."
        case .liveTranscript: "Shows the words while you record."
        case .summaryChat: "Writes summaries and answers questions about a meeting."
        case .libraryChat: "Answers questions across all your meetings, using a search index of your transcripts."
        }
    }

    /// What its models in "Built-in models" are, and why they are needed.
    fileprivate var modelsSummary: LocalizedStringResource {
        switch self {
        case .transcription:
            "Turns speech into text, for transcripts and the live transcript. Needed when you don't use a cloud provider."
        case .diarization: "Tells the voices apart so the transcript shows who said what."
        case .summaryChat: "Writes summaries and answers your questions about meetings."
        case .libraryChat: "Builds the search index that Library chat uses to find the right meetings."
        case .liveTranscript: "Shows the words while you record."
        }
    }
}

extension SetupMode {
    var title: LocalizedStringResource {
        switch self {
        case .local: "On this computer"
        case .cloud: "Cloud"
        case .off: "Off"
        case .keep: "Keep current (custom)"
        }
    }
}

// MARK: - AI choices

/// One row per AI feature: where it runs, what it does, and what the picked mode means for the data and the bill.
struct AIChoicesStep: View {
    let wizard: SetupWizardModel

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 10) {
                // Long translations do not fit side by side.
                ViewThatFits(in: .horizontal) {
                    HStack { shortcuts }
                    VStack(alignment: .leading) { shortcuts }
                }
                ForEach(SetupFeature.allCases, id: \.self) { AIChoiceRow(feature: $0, wizard: wizard) }
            }
        }
    }

    @ViewBuilder private var shortcuts: some View {
        Button("Everything on this computer") { wizard.pickEverythingLocal() }
        Button("Cloud where it helps") { wizard.pickCloudWhereItHelps() }
    }
}

private struct AIChoiceRow: View {
    let feature: SetupFeature
    let wizard: SetupWizardModel

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(feature.title).font(.headline)
                Spacer(minLength: 12)
                // A menu: three or four modes do not fit side by side.
                Picker(selection: mode) {
                    ForEach(wizard.modes(for: feature), id: \.self) { Text($0.title).tag($0) }
                } label: {
                    Text(feature.title)
                }
                .labelsHidden()
                .fixedSize()
            }
            Text(feature.summary)
                .fixedSize(horizontal: false, vertical: true)
            if let facts {
                facts
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
        .modifier(SetupCard(label: Text(feature.title)))
    }

    private var mode: Binding<SetupMode> {
        Binding(get: { wizard.choices[feature].mode }, set: { wizard.pick($0, for: feature) })
    }

    /// What the picked mode really does; nothing for a kept setup, which this row cannot tell.
    private var facts: Text? {
        let choice = wizard.choices[feature]
        switch choice.mode {
        case .keep:
            return nil
        case .off:
            return Text("Not used.")
        case .cloud:
            let config = wizard.config(wizard.cloudProvider(of: feature))
            if config?.kind == .cli {
                return Text("Text is sent to the command-line tool's service and counts against your plan.")
            }
            if let config, ProviderInput.isLoopback(baseURL: config.baseURL) { return Self.local }
            return feature == .summaryChat || feature == .libraryChat
                ? Text("Transcript text is sent to the provider and uses tokens, which the provider bills.")
                : Text("Audio is uploaded to the provider, which bills per audio hour.")
        case .local:
            // A local host may be another computer on the network.
            if let host = localHost, !ProviderInput.isLoopback(baseURL: host.baseURL) {
                return Text("Data sent to \(wizard.name(host.id)) leaves this Mac.")
            }
            // Its answers come from the chat model, which gets the passages the index found.
            if feature == .libraryChat, wizard.choices[.summaryChat].mode != .local {
                return Text("The index stays on this computer. Answers come from the model of Summaries and chat.")
            }
            return Self.local
        }
    }

    private static let local = Text("Runs on this computer. Free, and nothing leaves this computer.")

    /// The local host a Local row runs on.
    private var localHost: ProviderConfig? {
        switch feature {
        case .summaryChat:
            return wizard.config(wizard.languageModelID)
        case .libraryChat:
            let embedder = wizard.choices[feature].modelID
            return wizard.app.providerConfigs.first { AppModel.apiEmbedderPrefix + $0.id == embedder }
        case .transcription, .diarization, .liveTranscript:
            return nil
        }
    }
}

// MARK: - Cloud providers

/// The provider of each Cloud row, then a card per provider in use with its key.
struct CloudProvidersStep: View {
    let wizard: SetupWizardModel

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 10) {
                if wizard.app.settings.offlineMode {
                    Label("Cloud and CLI providers are unavailable in offline mode.", systemImage: "wifi.slash")
                        .foregroundStyle(.secondary)
                }
                VStack(spacing: 8) {
                    ForEach(SetupFeature.allCases.filter(isShown), id: \.self, content: providerRow)
                }
                .modifier(SetupCard())
                ForEach(wizard.cloudProviderIDs, id: \.self) { id in
                    if let config = wizard.config(id) { CloudProviderCard(config: config, wizard: wizard) }
                }
                if wizard.cloudProviderIDs.compactMap(wizard.config).contains(where: CloudTranscription.needsKey) {
                    Text("The key is stored in your system's secure credential store, never in the settings file.")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                Button("More in Settings") {
                    wizard.app.openSettings(tab: .providers, subTab: "cloud", highlight: "Language models")
                }
                .controlSize(.small)
            }
        }
    }

    /// Live shows under a cloud transcription also when it is Local: another provider may have just moved it there.
    private func isShown(_ feature: SetupFeature) -> Bool {
        switch wizard.choices[feature].mode {
        case .cloud: true
        case .local: feature == .liveTranscript && wizard.choices[.transcription].mode == .cloud
        case .off, .keep: false
        }
    }

    private func providerRow(_ feature: SetupFeature) -> some View {
        HStack {
            Text(feature.title)
            Spacer(minLength: 12)
            if feature == .liveTranscript {
                // Streams to the transcription's provider.
                Text(wizard.cloudProvider(of: feature).map(wizard.name) ?? String(localized: SetupMode.local.title))
                    .foregroundStyle(.secondary)
            } else {
                let picked = wizard.cloudProvider(of: feature) ?? ""
                let offered = wizard.providers(for: feature).map(\.id)
                Picker(selection: Binding(get: { picked }, set: { wizard.pickProvider($0, for: feature) })) {
                    // A provider that is gone or can no longer do it stays listed while picked.
                    ForEach(offered.contains(picked) ? offered : offered + [picked], id: \.self) {
                        Text(wizard.name($0)).tag($0)
                    }
                } label: {
                    Text(feature.title)
                }
                .labelsHidden()
                .fixedSize()
            }
        }
        .accessibilityElement(children: .contain)
    }
}

/// A provider in use: what it does, its key with Save and Test, and the name of a model it has no default for.
private struct CloudProviderCard: View {
    let config: ProviderConfig
    let wizard: SetupWizardModel

    private var takesKey: Bool { CloudTranscription.needsKey(config) }
    private var roles: [SetupFeature] { SetupFeature.allCases.filter { wizard.cloudProvider(of: $0) == config.id } }

    /// The host the saved or typed key would go to unencrypted (as Settings' `clearKeyHost`), nil when it would not.
    private var clearKeyHost: String? {
        // Saving or removing a key bumps it; `hasSavedKey` reads a cache it clears.
        _ = wizard.app.keychainVersion
        let hasKey = wizard.app.hasSavedKey(config.id) || !(wizard.typedKeys[config.id] ?? "").isEmpty
        guard ProviderInput.sendsKeyInClear(config, hasKey: hasKey) else { return nil }
        return URL(string: config.baseURL.trimmingCharacters(in: .whitespacesAndNewlines))?.host()
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(alignment: .firstTextBaseline) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(wizard.name(config.id)).font(.headline)
                    Text(ListFormatter.localizedString(byJoining: roles.map { String(localized: $0.title) }))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer(minLength: 8)
                if roles.contains(.transcription) || roles.contains(.diarization) { CloudPriceBadge(config: config) }
            }
            if roles.contains(.summaryChat), wizard.needsModelName(.summaryChat) {
                modelField(
                    "Text generation model", prompt: config.id == "azure" ? "Deployment name" : "Model id", .summaryChat)
            }
            if roles.contains(.libraryChat), wizard.needsModelName(.libraryChat) {
                modelField("Embedding model", prompt: "Embedding model id", .libraryChat)
            }
            VStack(alignment: .leading, spacing: 8) {
                if takesKey {
                    APIKeyField(providerID: config.id, model: wizard.app, key: wizard.typedKey(config.id))
                    if let host = clearKeyHost {
                        Label("The API key is sent unencrypted over http to \(host). Use https, or a host on this Mac.",
                              systemImage: "exclamationmark.triangle.fill")
                            .font(.caption)
                            .foregroundStyle(.yellow)
                            .fixedSize(horizontal: false, vertical: true)
                            .inputColumn()
                    }
                }
                if takesKey { testButton.inputColumn() } else { testButton }
            }
            .fieldLabelColumn()
            if takesKey, !wizard.context.isUsable(config.id), !wizard.app.settings.offlineMode {
                Text("No key yet: add one here or later in Settings › AI Providers.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
        .progressViewStyle(LateSpinnerStyle())
        .modifier(SetupCard(label: Text(wizard.name(config.id))))
    }

    /// Its label above it: in the key's label column, a long one would squeeze the key field.
    private func modelField(
        _ label: LocalizedStringKey, prompt: LocalizedStringKey, _ feature: SetupFeature
    ) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(label).foregroundStyle(.secondary)
            HStack {
                TextField(label, text: wizard.modelName(feature), prompt: Text(prompt))
                    .labelsHidden()
                    .textFieldStyle(.roundedBorder)
                if let url = providerLinks[config.id]?.models { ExternalLink("Browse models", url: url) }
            }
        }
    }

    /// The same checks as `APIKeyCard`'s Test, with the model typed here.
    private var testButton: some View {
        var tested = config
        if roles.contains(.summaryChat), let model = wizard.choices[.summaryChat].modelID { tested.defaultModel = model }
        let check: (@MainActor () async throws -> Void)? =
            if config.kind == .speechToText { checkSpeechKey }
            else if config.kind != .cli, tested.defaultModel.trimmingCharacters(in: .whitespaces).isEmpty { checkModelList }
            else { nil }
        return TestButton(
            title: config.kind == .cli ? "Test (uses your subscription)" : "Test", config: tested, model: wizard.app,
            pendingKey: takesKey ? wizard.typedKey(config.id) : nil, check: check)
    }

    private func checkSpeechKey() async throws {
        guard let key = try KeychainStore.apiKey(forProvider: config.id) else {
            throw LLMError.provider(String(localized: "Save a key first."))
        }
        do {
            try await CloudTranscription.checkKey(config: config, apiKey: key)
        } catch let error as LLMError {
            throw LLMError.provider(CloudTranscription.failureReason(error))
        }
    }

    private func checkModelList() async throws {
        _ = try await wizard.app.makeProvider(for: config)?.listModels()
    }
}

/// The spinner of a test that takes long enough to notice, as `DetailLoadingPane` shows its own.
private struct LateSpinnerStyle: ProgressViewStyle {
    func makeBody(configuration: Configuration) -> some View { Spinner() }

    private struct Spinner: View {
        @State private var isShown = false
        @Environment(\.accessibilityReduceMotion) private var reduceMotion

        var body: some View {
            ProgressView()
                .progressViewStyle(.circular)
                .opacity(isShown ? 1 : 0)
                .task {
                    try? await Task.sleep(for: .milliseconds(150))
                    guard !Task.isCancelled else { return }
                    withAnimation(reduceMotion ? nil : Motion.standard) { isShown = true }
                }
        }
    }
}

// MARK: - Built-in models

/// Every model of each kind that runs here, picked with a click for a feature on this computer. Nothing downloads by
/// itself, and nothing is written before Continue.
struct BuiltInModelsStep: View {
    let wizard: SetupWizardModel

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 10) {
                Text("These models run on this computer: nothing is sent, and each one is downloaded once.")
                    .fixedSize(horizontal: false, vertical: true)
                // Always laid out, so the rows do not move when a download starts.
                Text("Downloads continue in the background. You can go on now.")
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                    .opacity(isDownloading ? 1 : 0)
                    .accessibilityHidden(!isDownloading)
                ForEach(SetupWizardModel.builtInModelFeatures, id: \.self) {
                    BuiltInModelSection(feature: $0, wizard: wizard)
                }
            }
        }
    }

    private var isDownloading: Bool {
        SetupWizardModel.builtInModelFeatures.flatMap(wizard.builtInModelIDs).contains { wizard.app.downloads[$0] != nil }
    }
}

/// A kind of model: what it is for, whether the answer uses it, then its models.
private struct BuiltInModelSection: View {
    let feature: SetupFeature
    let wizard: SetupWizardModel

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack {
                Text(feature.title).font(.headline)
                Spacer(minLength: 8)
                if wizard.hasLocalModelsInSettings(feature) {
                    Button("More in Settings") { wizard.openLocalModels(feature) }
                        .controlSize(.small)
                        .accessibilityLabel(Text("\(String(localized: feature.title)): \(String(localized: "More in Settings"))"))
                }
            }
            Text(feature.modelsSummary)
                .fixedSize(horizontal: false, vertical: true)
            if let note {
                note
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            let ids = wizard.builtInModelIDs(feature)
            if ids.isEmpty {
                Text("No AI model").foregroundStyle(.secondary)
            }
            ForEach(ids, id: \.self) { BuiltInModelRow(id: $0, feature: feature, wizard: wizard) }
        }
        .modifier(SetupCard(label: Text(feature.title)))
    }

    /// Why its models cannot be picked; nothing for a kept setup, which this step cannot tell.
    private var note: Text? {
        switch wizard.choices[feature].mode {
        case .local, .keep:
            return nil
        case .cloud, .off:
            guard feature == .transcription else { return Text("Not used by your choices.") }
            // Under a cloud transcription, a Local live transcript runs on one of these.
            switch wizard.choices[.liveTranscript].mode {
            case .local: return Text("Used only by the live transcript.")
            case .keep: return nil
            case .cloud, .off: return Text("Not used by your choices.")
            }
        }
    }
}

/// A model, a local host or Apple's embedder: a click picks it while the feature runs on this computer. Not `ModelRow`,
/// whose Set default and Delete change the settings and the disk behind the answer.
private struct BuiltInModelRow: View {
    let id: String
    let feature: SetupFeature
    let wizard: SetupWizardModel

    private var entry: ModelEntry? { ModelCatalog.entry(id: id) }
    private var isLocal: Bool { wizard.choices[feature].mode == .local }
    private var isPicked: Bool { wizard.usedModelID(feature) == id }
    private var isInstalled: Bool { wizard.context.installedModelIDs.contains(id) }

    /// A local host's embedder (`api:<host id>`) by its host's name.
    private var name: String {
        if id == appleEmbedderID { return String(localized: "Apple (Basic, built-in)") }
        let prefix = AppModel.apiEmbedderPrefix
        return wizard.name(id.hasPrefix(prefix) ? String(id.dropFirst(prefix.count)) : id)
    }

    /// Whether Settings lists it on this computer: not a model kept from another Mac, as Qwen or MLX on Intel.
    private var isOffered: Bool {
        guard let entry else { return true }
        return switch entry.kind {
        case .asr, .diarization: ModelTierSections.entries.contains { $0.id == id }
        case .embedding: AppModel.localEmbeddingEntries.contains { $0.id == id }
        case .llm: wizard.context.languageModelIDs.contains(id)
        }
    }

    /// Set for a speech model that cannot transcribe the next recording's language, as Settings says it.
    private var unsupportedNote: String? { entry.flatMap { ModelRow.unsupportedNote(for: $0, model: wizard.app) } }

    /// Whether it can run here, as Settings' Download and Set default decide: a system model only when the OS has it.
    private var canRun: Bool {
        guard let entry else { return true }
        guard isOffered else { return false }
        if entry.repo == nil { return isInstalled }
        return unsupportedNote == nil && ProcessInfo.processInfo.isOperatingSystemAtLeast(
            OperatingSystemVersion(majorVersion: entry.minimumMacOS, minorVersion: 0, patchVersion: 0))
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 8) {
                // The state's buttons stay outside the one that picks.
                if isLocal, canRun {
                    Button { wizard.pickModel(id, for: feature) } label: { title }
                        .buttonStyle(.plain)
                        .accessibilityAddTraits(isPicked ? .isSelected : [])
                } else {
                    title
                }
                state
            }
            if let entry, UInt64(entry.ramMB) * 1_048_576 > ProcessInfo.processInfo.physicalMemory / 2 {
                Label("Needs more than half of this Mac's memory.", systemImage: "exclamationmark.triangle.fill")
                    .font(.caption)
                    .foregroundStyle(.orange)
            }
            if let unsupportedNote {
                Text(unsupportedNote)
                    .font(.caption)
                    .foregroundStyle(.orange)
            }
            if let error = wizard.app.downloadErrors[id] {
                Text(error)
                    .font(.caption)
                    .foregroundStyle(.red)
                    .lineLimit(3)
            }
        }
    }

    /// A radio mark while the feature runs on this computer, the name and the download size.
    private var title: some View {
        HStack(spacing: 8) {
            if isLocal {
                Image(systemName: isPicked ? "checkmark.circle.fill" : "circle")
                    .foregroundStyle(isPicked ? Color.accentColor : Color.secondary)
                    .accessibilityHidden(true)
            }
            Text(verbatim: name)
                .lineLimit(1)
                .truncationMode(.tail)
                .help(name)
            if let entry, entry.repo != nil { Badge(text: ModelRow.sizeText(entry.diskMB)) }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .contentShape(Rectangle())
    }

    @ViewBuilder
    private var state: some View {
        if let download = wizard.app.downloads[id] {
            ProgressView(value: download.fraction)
                .frame(width: 90)
                .accessibilityLabel(Text(verbatim: name))
            Text(download.fraction.formatted(.percent.precision(.fractionLength(0))))
                .font(.caption)
                .monospacedDigit()
                .foregroundStyle(.secondary)
            Button("Cancel") { wizard.app.cancelDownload(id) }
                .controlSize(.small)
                .accessibilityLabel(label("Cancel"))
        } else if id == appleEmbedderID || (entry?.repo == nil && isInstalled) {
            Text("Built in")
                .font(.caption)
                .foregroundStyle(.secondary)
        } else if let entry, entry.repo == nil || !isOffered {
            Text("Not available on this Mac")
                .font(.caption)
                .foregroundStyle(.secondary)
        } else if isInstalled {
            Label("Installed", systemImage: "checkmark.circle.fill")
                .font(.caption)
                .foregroundStyle(.green)
        } else if entry != nil {
            Button("Download") { wizard.app.downloadModel(id) }
                .controlSize(.small)
                .disabled(!canRun)
                .accessibilityLabel(label("Download"))
        }
    }

    /// "Whisper Small (216 MB): Download": each row has the same buttons.
    private func label(_ action: LocalizedStringResource) -> Text {
        Text("\(name): \(String(localized: action))")
    }
}

/// A row or group of the AI steps on the wizard's card; `label` names it to VoiceOver, whose controls in it are alike.
struct SetupCard: ViewModifier {
    var label = Text(verbatim: "")

    func body(content: Content) -> some View {
        content
            .padding(12)
            .frame(maxWidth: .infinity, alignment: .leading)
            .modifier(GlassCard(cornerRadius: 12, fill: Palette.raisedSurface))
            .accessibilityElement(children: .contain)
            .accessibilityLabel(label)
    }
}
