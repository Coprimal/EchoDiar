import AppKit
import EchoAI
import EchoCore
import SwiftUI

/// The state and every transition of the "Set up EchoDiar" window; its views only call these methods. The AI steps (AI
/// choices, Cloud providers, Built-in models) edit one answer, `choices`, which is written once, when the user leaves
/// the last of them shown.
@MainActor
@Observable
final class SetupWizardModel {
    let app: AppModel
    /// Opened again after a first setup: Welcome says that the answers start from the current settings.
    let isRerun: Bool
    private(set) var current = SetupStep.welcome
    /// The steps shown so far, which a click in the step list opens again.
    private(set) var visited: Set<SetupStep> = [.welcome]
    /// The steps left with Continue.
    private(set) var answered: Set<SetupStep> = []

    /// What the AI steps show and edit; nothing is written before Continue. Meaningless until `isLoaded`.
    var choices: SetupChoices
    /// What the app can run, as of the last change of the keys, the installed models or the settings.
    private(set) var context: SetupContext
    /// False while the installed models and the saved keys are read; the AI steps wait for it.
    private(set) var isLoaded = false
    /// The AI steps were answered, and the answer is not written yet.
    private(set) var pendingAIChoices = false
    /// The AI rows that cannot run as answered, as of the last write: a Cloud row needs a key, a Local row a model.
    /// Their answer stays in `choices`, so going back finds it.
    private(set) var unmetFeatures: Set<SetupFeature> = []
    /// The keys typed in "Cloud providers" and not saved yet, by provider id; only ever kept here and in the Keychain.
    var typedKeys: [String: String] = [:]
    /// The Live choice the picked transcription cannot run, shown as Local until it can again or Live is picked.
    @ObservationIgnored var blockedLive: SetupChoice?

    /// What "Skip this step" puts back in `choices`: the pending answer, else the current settings (with the answer of
    /// the `unmetFeatures`).
    private(set) var baseline: SetupChoices
    /// The AI rows as saved when the wizard opened, for Done's "Not changed".
    private(set) var openedChoices: SetupChoices?
    private var aiChoicesWritten = false

    /// What the preference steps (Transcription and language … Tags and folders) show and edit, in a copy of the
    /// settings; only their `preferenceFields` count.
    var draft: AppSettings
    /// Those fields as they were when their step was last shown, written or skipped.
    private(set) var draftStart: AppSettings
    /// The Organize model "Tags and folders" shows, and the one it started with; as `AIModelPicker` shows it.
    var organizeDraft = AIModelPicker.none
    private(set) var organizeStart = AIModelPicker.none
    /// The labels of the settings each preference step's Continue changed, for Done.
    private(set) var written: [SetupStep: [LocalizedStringResource]] = [:]
    /// The tags and folders made in the wizard, for Done.
    var addedNames: [String] = []
    @ObservationIgnored private let close: () -> Void

    private static let aiSteps: Set<SetupStep> = [.aiChoices, .cloudProviders, .builtInModels]

    init(app: AppModel, close: @escaping () -> Void) {
        self.app = app
        self.close = close
        isRerun = app.settings.onboardingCompleted
        // Replaced by `load()`, which reads the keys off the main thread.
        let empty = SetupContext(
            defaultASRModelID: "", defaultDiarizerModelID: "", localEmbeddingModelID: "", languageModelIDs: [],
            installedModelIDs: [], providers: [], automaticProviderID: nil)
        context = empty
        let choices = SetupChoices(settings: app.settings, context: empty)
        self.choices = choices
        baseline = choices
        draft = app.settings
        draftStart = app.settings
    }

    /// Reads the installed models and the saved keys, then prefills the AI steps.
    func load() async {
        await app.loadInstalledModels()
        await app.loadSavedKeys()
        rebase()
        openedChoices = baseline
        isLoaded = true
    }

    /// Call after a change of the keys, the installed models or the settings.
    func refresh() {
        followSettings()
        guard isLoaded else { return }
        Task {
            await app.loadSavedKeys()
            rebase()
        }
    }

    // MARK: Navigation

    /// The steps to show, in order. The current one stays, even when a finished download or a changed row removes it.
    var steps: [SetupStep] {
        let needed = choices.steps(context: context)
        return SetupStep.allCases.filter { needed.contains($0) || $0 == current }
    }

    /// Whether Continue and "Skip this step" are on.
    var canContinue: Bool { isLoaded || !Self.aiSteps.contains(current) }

    /// Continue ("Set up", "Finish"): writes the step's draft (an AI step's once the last AI step is left).
    func continueStep() {
        guard canContinue else { return }
        guard current != .done else { return finish() }
        apply(current)
        answered.insert(current)
        goForward()
    }

    /// "Skip this step": puts the step's draft back to the current settings and writes nothing of it.
    func skipStep() {
        guard canContinue else { return }
        reset(current)
        goForward()
    }

    /// Neither writes nor resets anything, as a click in the step list.
    func back() {
        if let previous = steps.last(where: { $0.position < current.position }) { current = previous }
    }

    func goTo(_ step: SetupStep) {
        if visited.contains(step) { current = step }
    }

    /// "Skip setup": keeps the steps answered so far.
    func skipSetup() {
        complete()
        close()
    }

    func finish() {
        complete()
        close()
    }

    /// The end of every way out but quitting; also called for the window's close button and ⌘W, before it closes.
    func complete() {
        writePendingAIChoices()
        app.updateSettings { $0 = $0.completingOnboarding() }
        // The pasted keys not saved are not kept in memory once the wizard ends.
        typedKeys = [:]
    }

    /// By Continue or "Skip this step": the AI answer is written when no other AI step follows.
    private func goForward() {
        guard let next = steps.first(where: { $0.position > current.position }) else { return }
        if Self.aiSteps.contains(current), !Self.aiSteps.contains(next) { writePendingAIChoices() }
        // The preference steps start from the settings of the moment they are first shown.
        if visited.insert(next).inserted, !Self.aiSteps.contains(next) { reset(next) }
        current = next
    }

    // MARK: Drafts

    /// Continue on `step`: writes what its draft changed, then takes the result as the values it starts from.
    private func apply(_ step: SetupStep) {
        switch step {
        case .aiChoices, .cloudProviders, .builtInModels:
            // A key pasted without Save counts: a click on Continue does not take the focus of its field first.
            if step == .cloudProviders { saveTypedKeys() }
            blockedLive = nil
            rebase()
            // An untouched provider or model step answers nothing by itself.
            pendingAIChoices = pendingAIChoices || step == .aiChoices || choices != baseline || !unmetFeatures.isEmpty
            baseline = choices
        case .language, .recording, .calendar, .summariesChat, .tagsFolders:
            applyPreferences(step)
        case .welcome, .consent, .microphone, .systemAudio, .done:
            break
        }
    }

    /// "Skip this step", and the first show of a preference step: the draft is filled from the current settings.
    private func reset(_ step: SetupStep) {
        if Self.aiSteps.contains(step) {
            typedKeys = [:]
            blockedLive = nil
        }
        switch step {
        case .aiChoices:
            if pendingAIChoices, !aiChoicesWritten { answered.remove(.aiChoices) }
            pendingAIChoices = false
            unmetFeatures = []
            rebase()
            choices = baseline
        case .cloudProviders, .builtInModels:
            rebase()
            choices = baseline
        case .language, .recording, .calendar, .summariesChat, .tagsFolders:
            resetPreferences(step)
        case .welcome, .consent, .microphone, .systemAudio, .done:
            break
        }
    }

    // MARK: Preferences

    /// Writes the fields the step's draft changed; the organize switches only with a model that can run them, and the
    /// Organize model only with a switch on.
    private func applyPreferences(_ step: SetupStep) {
        let before = app.settings
        let organizes = draft.organizeNamesMeetings || draft.organizeTagsMeetings || draft.organizeFilesMeetings
        if step == .tagsFolders, organizeDraft != organizeStart, organizes {
            if let provider = app.aiProviders.first(where: { $0.id == organizeDraft.providerID }) {
                app.setAIModel(organizeDraft.model, of: provider, purpose: .organize)
            } else {
                app.updateSettings {
                    $0.organizeAIProviderID = nil
                    $0.organizeAIModel = nil
                }
            }
        }
        let fields = Self.preferenceFields(step)
        let changed = step == .tagsFolders && organizeBlocked ? [] : fields.filter { $0.differs(draft, draftStart) }
        app.updateSettings { settings in changed.forEach { $0.copy(&settings, draft) } }
        for field in fields where field.differs(before, app.settings)
            && !written[step, default: []].contains(where: { $0.key == field.label.key }) {
            written[step, default: []].append(field.label)
        }
        resetPreferences(step)
    }

    private func resetPreferences(_ step: SetupStep) {
        for field in Self.preferenceFields(step) {
            field.copy(&draft, app.settings)
            field.copy(&draftStart, app.settings)
        }
        if step == .tagsFolders {
            organizeDraft = savedOrganizeModel
            organizeStart = organizeDraft
        }
    }

    /// A setting changed elsewhere (the Settings window) shows in the fields the user did not touch.
    private func followSettings() {
        for step in SetupStep.allCases {
            for field in Self.preferenceFields(step)
            where !field.differs(draft, draftStart) && field.differs(draft, app.settings) {
                field.copy(&draft, app.settings)
                field.copy(&draftStart, app.settings)
            }
        }
        let saved = savedOrganizeModel
        if organizeDraft == organizeStart, organizeDraft != saved {
            organizeDraft = saved
            organizeStart = saved
        }
    }

    /// What the Organize model picker of Settings shows: the saved provider when it can run, with its model.
    private var savedOrganizeModel: AIModelPicker.Choice {
        app.organizeProvider.map {
            AIModelPicker.Choice(providerID: $0.id, model: app.aiModel(for: $0, purpose: .organize))
        } ?? AIModelPicker.none
    }

    /// The picked Organize provider, when it can run.
    var organizeProvider: AppModel.AIProvider? {
        app.aiProviders.first { $0.id == organizeDraft.providerID && $0.unavailableReason == nil }
    }

    /// A switch that organizes was turned on with no model that can run it: Continue writes none of the switches.
    var organizeBlocked: Bool {
        let switches: [KeyPath<AppSettings, Bool>] = [
            \.organizeNamesMeetings, \.organizeTagsMeetings, \.organizeFilesMeetings,
        ]
        return organizeProvider == nil && switches.contains { draft[keyPath: $0] && !draftStart[keyPath: $0] }
    }

    // MARK: AI choices

    /// Builds `context` again. Without a pending answer, the rows the user did not change follow the settings.
    private func rebase() {
        context = SetupContext(app)
        guard !pendingAIChoices else { return }
        var saved = SetupChoices(settings: app.settings, context: context)
        for feature in unmetFeatures { saved[feature] = baseline[feature] }
        for feature in SetupFeature.allCases where choices[feature] == baseline[feature] {
            choices[feature] = saved[feature]
        }
        baseline = saved
    }

    /// Writes the answer, not what was changed after the last Continue.
    private func writePendingAIChoices() {
        guard pendingAIChoices else { return }
        let answer = baseline
        let before = SetupContext(app)
        app.updateSettings {
            $0 = answer.applying(to: $0, answered: Set(SetupFeature.allCases), context: before)
        }
        context = SetupContext(app)
        let saved = SetupChoices(settings: app.settings, context: context)
        unmetFeatures = Set(SetupFeature.allCases.filter { !runs(answer[$0], as: saved[$0], feature: $0) })
        pendingAIChoices = false
        aiChoicesWritten = true
        rebase()
    }

    /// Whether the settings `saved` run the row as answered.
    func runs(_ answer: SetupChoice, as saved: SetupChoice, feature: SetupFeature) -> Bool {
        guard answer.mode != .keep else { return true }
        guard answer.mode == saved.mode else { return false }
        if answer.mode == .cloud, let id = saved.providerID {
            return (answer.providerID ?? id) == id && context.isUsable(id)
        }
        // No provider picked itself, and there is no model to download either (Intel).
        return feature != .summaryChat || saved.providerID != nil || !context.languageModelIDs.isEmpty
    }
}

extension SetupContext {
    /// What `app` can run now. Asks for the saved keys: `AppModel.loadSavedKeys()` first keeps that off the Keychain.
    @MainActor
    init(_ app: AppModel) {
        let foundationModel = ModelCatalog.llm.first {
            $0.runtime == .foundationModels && AppModel.foundationModelsUnavailableReason == nil
        }?.id
        let downloadable = PlatformFeatures.localMLX ? ModelCatalog.llm.filter { $0.runtime == .mlx } : []
        self.init(
            defaultASRModelID: ModelCatalog.defaultASR.id,
            defaultDiarizerModelID: ModelCatalog.defaultDiarizer.id,
            localEmbeddingModelID: AppModel.localEmbeddingEntries.first { $0.isDefault }?.id ?? "apple-nl",
            languageModelIDs: [foundationModel].compactMap { $0 }
                + (downloadable.filter(\.isDefault) + downloadable.filter { !$0.isDefault }).map(\.id),
            installedModelIDs: app.installedModelIDs.union([foundationModel].compactMap { $0 }),
            providers: app.providerConfigs.map { Self.provider($0, app) },
            // As `AppModel.currentAIProvider(for:)` with no saved pick.
            automaticProviderID: app.aiProviders.first {
                $0.unavailableReason == nil && !app.settings.autoExcludedProviderIDs.contains($0.id)
            }?.id)
    }

    @MainActor
    private static func provider(_ config: ProviderConfig, _ app: AppModel) -> Provider {
        let hasBaseURL = !config.baseURL.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        var capabilities: Set<Capability> = []
        if CloudTranscription.isComplete(config) { capabilities.insert(.transcribe) }
        // As `AppModel.cloudDiarizerConfigs`.
        if CloudTranscription.diarizationPresets.contains(config.preset ?? ""), CloudTranscription.supports(config),
           CloudTranscription.destination(for: config) != nil {
            capabilities.insert(.diarize)
        }
        if app.realtimeAvailable(for: config) { capabilities.insert(.streamLive) }
        // As `AppModel.aiProviders`.
        if config.kind == .cli || (config.kind != .speechToText && hasBaseURL) { capabilities.insert(.chat) }
        // The providers RAGSettingsView lists.
        let embeds = switch config.kind {
        case .local: true
        case .openAICompatible: config.preset.map(["openai", "gemini", "mistral", "azure"].contains) ?? true
        default: false
        }
        if embeds, hasBaseURL { capabilities.insert(.embed) }
        return Provider(
            id: config.id,
            isLocalHost: config.kind == .local || ProviderInput.isLoopback(baseURL: config.baseURL),
            isUsable: app.isProviderUsable(config) && (config.authStyle == .none || app.hasSavedKey(config.id)),
            capabilities: capabilities, defaultModel: config.defaultModel,
            suggestedEmbeddingModel: RAGSettingsView.suggestedModels[config.preset ?? ""] ?? "")
    }
}

extension SetupStep {
    fileprivate var position: Int { Self.allCases.firstIndex(of: self)! }

    var title: LocalizedStringResource {
        switch self {
        case .welcome: "Welcome"
        case .consent: "Before you record"
        case .microphone: "Microphone"
        case .systemAudio: "System audio"
        case .aiChoices: "AI choices"
        case .cloudProviders: "Cloud providers"
        case .builtInModels: "Built-in models"
        case .language: "Transcription and language"
        case .recording: "Recording"
        case .calendar: "Calendar"
        case .summariesChat: "Summaries and chat"
        case .tagsFolders: "Tags and folders"
        case .done: "Done"
        }
    }
}

// MARK: - Views

/// The wizard's window: the steps in a panel on the left, the current one in a card, the buttons under both.
struct SetupWizardView: View {
    let wizard: SetupWizardModel
    let test: SystemAudioTest
    let micMeter: MicMeter

    var body: some View {
        VStack(spacing: 12) {
            HStack(spacing: 12) {
                stepList
                page
            }
            footer
        }
        .padding(.horizontal, 16)
        // Under the title bar's safe area.
        .padding(.top, 4)
        .padding(.bottom, 16)
        .frame(width: 760, height: 560)
        .background(WindowGlass().ignoresSafeArea())
        .buttonBorderShape(.capsule)
        .task { await wizard.load() }
        .onChange(of: wizard.app.keychainVersion) { wizard.refresh() }
        .onChange(of: wizard.app.installedModelIDs) { wizard.refresh() }
        .onChange(of: wizard.app.settings) { wizard.refresh() }
    }

    private var stepList: some View {
        VStack(spacing: 2) {
            ForEach(wizard.steps, id: \.self) { step in
                StepRow(
                    step: step, selected: step == wizard.current, answered: wizard.answered.contains(step)
                ) { wizard.goTo(step) }
                    .disabled(!wizard.visited.contains(step))
            }
            Spacer(minLength: 0)
        }
        .padding(8)
        .frame(width: 220)
        .modifier(GlassCard(cornerRadius: 20))
    }

    private var page: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text(wizard.current.title)
                .font(.title2.weight(.semibold))
            content
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .padding(20)
        .modifier(GlassCard(cornerRadius: 20))
    }

    @ViewBuilder
    private var content: some View {
        switch wizard.current {
        case .welcome: WelcomeStep(isRerun: wizard.isRerun)
        case .consent: ConsentStep()
        case .microphone: MicrophoneStep(meter: micMeter)
        case .systemAudio: SystemAudioStep(test: test)
        case .aiChoices, .cloudProviders, .builtInModels:
            if !wizard.isLoaded {
                DetailLoadingPane(framed: false)
            } else if wizard.current == .aiChoices {
                AIChoicesStep(wizard: wizard)
            } else if wizard.current == .cloudProviders {
                CloudProvidersStep(wizard: wizard)
            } else {
                BuiltInModelsStep(wizard: wizard)
            }
        case .language: LanguageStep(wizard: wizard)
        case .recording: RecordingStep(wizard: wizard)
        case .calendar: CalendarStep(wizard: wizard)
        case .summariesChat: SummariesChatStep(wizard: wizard)
        case .tagsFolders: TagsFoldersStep(wizard: wizard)
        case .done: DoneStep(wizard: wizard)
        }
    }

    private var footer: some View {
        HStack {
            if wizard.current != .done {
                Button("Skip setup") { wizard.skipSetup() }
            }
            Spacer()
            if wizard.current != .welcome {
                Button("Back") { wizard.back() }
                if wizard.current != .done {
                    Button("Skip this step") { wizard.skipStep() }
                        .disabled(!wizard.canContinue)
                }
            }
            Button(continueTitle) { wizard.continueStep() }
                .keyboardShortcut(.defaultAction)
                .disabled(!wizard.canContinue)
        }
    }

    private var continueTitle: LocalizedStringKey {
        switch wizard.current {
        case .welcome: "Set up"
        case .done: "Finish"
        default: "Continue"
        }
    }
}

/// A step in the list: a check once answered, on an accent capsule while it shows, dimmed until it was visited.
private struct StepRow: View {
    let step: SetupStep
    let selected: Bool
    let answered: Bool
    let action: () -> Void
    @State private var hovered = false
    @Environment(\.isEnabled) private var isEnabled

    var body: some View {
        Button(action: action) {
            HStack(spacing: 8) {
                Image(systemName: answered ? "checkmark.circle.fill" : "circle")
                    .foregroundStyle(selected ? Color.white : answered ? Color.green : Color.secondary)
                Text(step.title)
                    .lineLimit(1)
                    .foregroundStyle(selected ? Color.white : isEnabled ? Color.primary : Color.secondary)
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 10)
            .frame(height: 28)
            .background(Capsule().fill(selected ? Color.accentColor : hovered && isEnabled ? Palette.hoverFill : .clear))
            .contentShape(Capsule())
        }
        .buttonStyle(.plain)
        .onHover { hovered = $0 }
        .accessibilityAddTraits(selected ? .isSelected : [])
        .accessibilityValue(answered ? Text("Done") : Text(verbatim: ""))
    }
}

private struct WelcomeStep: View {
    let isRerun: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Image(nsImage: NSApp.applicationIconImage)
                .resizable()
                .frame(width: 64, height: 64)
                .accessibilityHidden(true)
            Text("EchoDiar records your calls, transcribes them and writes summaries you can ask questions about.")
            Label(
                "Recordings and transcripts are saved on this computer. Nothing is sent unless you pick a cloud provider.",
                systemImage: "lock.laptopcomputer")
            Text("A few questions to get you started. Every step can be skipped, and you can change everything later in Settings.")
            if isRerun {
                Text("Your answers start from your current settings. Nothing changes unless you change it and press Continue.")
            }
            Text("Already use EchoDiar? Skip setup. You can run it again from Settings › General.")
                .foregroundStyle(.secondary)
        }
        .fixedSize(horizontal: false, vertical: true)
    }
}

/// One line per area: what the wizard set, or why it could not. A click on a line opens its step again.
private struct DoneStep: View {
    let wizard: SetupWizardModel

    private static let preferenceSteps: [SetupStep] = [.language, .recording, .calendar, .summariesChat, .tagsFolders]

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 10) {
                Text("You're all set.")
                    .font(.headline)
                if wizard.app.settings.offlineMode,
                   SetupFeature.allCases.contains(where: { answer($0).mode == .cloud }) {
                    Label("Cloud and CLI providers are unavailable in offline mode.", systemImage: "wifi.slash")
                        .foregroundStyle(.secondary)
                }
                VStack(spacing: 8) {
                    ForEach(SetupFeature.allCases, id: \.self) { feature in
                        line(Text(feature.title), status: status(feature), step: .aiChoices)
                    }
                }
                .modifier(SetupCard(label: Text(SetupStep.aiChoices.title)))
                if let downloadNote {
                    Text(downloadNote)
                        .font(.callout)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                VStack(spacing: 8) {
                    ForEach(Self.preferenceSteps, id: \.self) { step in
                        line(Text(step.title), status: preferenceStatus(step), step: step)
                    }
                }
                .modifier(SetupCard())
                Button("Open Settings") {
                    // First, so the closing wizard finds the main window open and keeps the Dock icon.
                    wizard.app.openSettings()
                    wizard.finish()
                }
            }
        }
    }

    private func line(_ title: Text, status: some View, step: SetupStep) -> some View {
        Button { wizard.goTo(step) } label: {
            HStack(alignment: .firstTextBaseline) {
                title
                Spacer(minLength: 12)
                status
                    .multilineTextAlignment(.trailing)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityElement(children: .combine)
    }

    /// The row's answer: the pending one, else the saved one (`baseline` follows the settings, but for the rows that
    /// could not run as answered, which keep the answer).
    private func answer(_ feature: SetupFeature) -> SetupChoice { wizard.baseline[feature] }

    @ViewBuilder
    private func status(_ feature: SetupFeature) -> some View {
        let answer = answer(feature)
        let provider = (feature == .liveTranscript ? self.answer(.transcription) : answer).providerID
        // Pending: a Cloud row needs its provider usable (Live the transcription's), a Local one something to run on.
        let unmet = if !wizard.pendingAIChoices { wizard.unmetFeatures.contains(feature) }
            else if answer.mode == .cloud { !wizard.context.isUsable(provider) }
            else { !wizard.runs(answer, as: answer, feature: feature) }
        if unmet, answer.mode == .cloud, wizard.app.settings.offlineMode, let provider,
           wizard.app.hasSavedKey(provider) || !(wizard.config(provider).map(CloudTranscription.needsKey) ?? true) {
            // Offline, with the key there (or none needed), the answer could not be written: the line above says why.
            Text("Not changed").foregroundStyle(.secondary)
        } else if unmet {
            (answer.mode == .cloud ? Text("Needs a key") : Text("Needs a model")).foregroundStyle(.orange)
        } else if answer.mode == .cloud, wizard.needsModelName(feature), (answer.modelID ?? "").isEmpty {
            Text("Needs a model").foregroundStyle(.orange)
        } else if answer == wizard.openedChoices?[feature] {
            Text("Not changed").foregroundStyle(.secondary)
        } else {
            VStack(alignment: .trailing, spacing: 2) {
                Text(answer.mode.title)
                if let name = runsOn(feature, answer: answer, provider: provider) {
                    Text(verbatim: name)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
            }
        }
    }

    /// The provider or model a set row runs on, when the mode alone does not tell it.
    private func runsOn(_ feature: SetupFeature, answer: SetupChoice, provider: String?) -> String? {
        switch answer.mode {
        case .cloud: provider.map(wizard.name)
        case .local where feature == .summaryChat: (answer.providerID ?? wizard.languageModelID).map(wizard.name)
        default: nil
        }
    }

    /// A built-in model for summaries and chat that is still downloading, and what runs them until it is there.
    private var downloadNote: String? {
        let answer = answer(.summaryChat)
        guard answer.mode == .local, let id = answer.providerID ?? wizard.languageModelID,
              wizard.app.downloads[id] != nil else { return nil }
        let model = wizard.name(id)
        if let fallback = wizard.app.currentAIProvider(for: .summary), fallback.id != id {
            return String(localized: "Summaries and chat wait for \(model) to download. Until then, they use \(fallback.name).")
        }
        return String(localized: "Summaries and chat wait for \(model) to download.")
    }

    /// The settings the step's Continue changed, and for "Tags and folders" the tags and folders made here.
    private func preferenceStatus(_ step: SetupStep) -> Text {
        let names = wizard.written[step, default: []].map { String(localized: $0) }
            + (step == .tagsFolders ? wizard.addedNames : [])
        guard !names.isEmpty else { return Text("Not changed").foregroundStyle(.secondary) }
        return Text(verbatim: ListFormatter.localizedString(byJoining: names))
    }
}
