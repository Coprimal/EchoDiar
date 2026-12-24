import EchoAI
import EchoCore
import EchoTranscribe
import SwiftUI

/// The Transcription tab: the default language with the transcribe-while-recording switch and deleting the audio
/// after transcription, the default transcription model (with the cloud engine's live options), the custom vocabulary,
/// speaker separation with the default diarizer, and the remembered voices. The local models are downloaded in AI
/// Providers › Local AI and the cloud engines set up in AI Providers › Cloud: a row under each picker opens them.
struct ModelsSettingsView: View {
    let model: AppModel
    /// The remembered person whose rename sheet is open.
    @State private var renamingVoice: AppModel.RememberedVoices.Person?
    @State private var confirmingDeleteVoices = false
    /// Why the last deletion of a voice, or of all, failed.
    @State private var voiceError: String?

    var body: some View {
        Form {
            generalSection
            Section("Transcription model") {
                DefaultEnginePicker(kind: .asr, model: model)
                AIProvidersLinkRow(
                    model: model, caption: "Download local models, or set up a cloud provider.",
                    localAI: .transcription, cloud: true)
                if let config = model.defaultCloudConfig { CloudLiveOptions(config: config, model: model) }
            }
            VocabularySection(model: model)
            Section("Speakers") {
                SpeakerSeparationToggle(model: model)
                    .settingsAnchor("Tell speakers apart", model: model)
                if model.settings.diarization {
                    SpeakerCountPicker(model: model)
                        .settingsAnchor("Number of other speakers", model: model)
                }
                DefaultEnginePicker(kind: .diarization, model: model)
                AIProvidersLinkRow(model: model, caption: "Download local diarization models.", localAI: .diarization)
                rememberedVoices
            }
        }
        .formStyle(.grouped)
        .scrollsToSettingsHighlight(model: model)
        .task { model.refreshInstalledModels() }
        .task { await model.loadRememberedVoices() }
        // On the Form, not a row: a lazily built row may not exist when its menu item is clicked.
        .sheet(item: $renamingVoice) { RenameVoiceSheet(person: $0, model: model) }
        .alert("Delete all remembered voices?", isPresented: $confirmingDeleteVoices) {
            Button("Delete", role: .destructive) {
                Task { voiceError = await model.deleteAllRememberedVoices() }
            }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("This cannot be undone. Names in your transcripts stay.")
        }
    }

    /// A title row, then a row per remembered person. "Delete all" also shows with nobody listed while a voices file
    /// could not be read, as it may hold voices.
    @ViewBuilder private var rememberedVoices: some View {
        let voices = model.rememberedVoices
        LabeledContent {
            if !voices.people.isEmpty || voices.hasUnreadableFile {
                Button("Delete all…") { confirmingDeleteVoices = true }
                    .controlSize(.small)
            }
        } label: {
            VStack(alignment: .leading, spacing: 2) {
                Text("Remembered voices")
                Group {
                    if voices.hasUnreadableFile {
                        Text("A voices file could not be read. \"Delete all\" removes it.")
                    } else if voices.people.isEmpty {
                        Text("Tick \"Remember this voice\" when you name a speaker to recognize them in later conversations.")
                    }
                    if !voices.people.isEmpty, !model.settings.diarization {
                        Text("Not used while \"Tell speakers apart\" is off.")
                    }
                    if let voiceError { Text(verbatim: voiceError).foregroundStyle(.red) }
                }
                .font(.caption)
                .foregroundStyle(.secondary)
            }
        }
        .settingsAnchor("Remembered voices", model: model)
        ForEach(voices.people) { person in
            LabeledContent {
                Menu {
                    Button("Rename…") { renamingVoice = person }
                    Divider()
                    Button("Delete", role: .destructive) {
                        Task { voiceError = await model.deleteRememberedVoice(person.id) }
                    }
                } label: {
                    Image(systemName: "ellipsis")
                        .accessibilityLabel("More")
                }
                .menuIndicator(.hidden)
                .fixedSize()
                .help("More")
            } label: {
                Text(verbatim: person.name).lineLimit(1)
            }
        }
    }

    private var generalSection: some View {
        Section {
            LanguagePicker(title: "Default language", selection: defaultLanguage, model: model)
                .settingsAnchor("Default language", model: model)
            Toggle(isOn: model.setting(\.rememberRecordingLanguage)) {
                Text("Remember last record language")
                Text("Uses the language picked in the Record menu for the next recordings instead of the default language. Languages changed during a recording don't count.")
            }
            .settingsAnchor("Remember last record language", model: model)
            Toggle(isOn: model.setting(\.transcribeWhileRecording)) {
                Text("Transcribe while recording")
                Text("Shows the transcript during the recording. WhisperKit and Parakeet models keep it, so it is ready within seconds of Stop; Apple Speech (macOS 26+) only shows it and transcribes after Stop. Uses more CPU and memory while recording. A cloud engine can show it with a local model or its realtime stream: see Transcription model below.")
            }
            .settingsAnchor("Transcribe while recording", model: model)
            Picker(selection: model.setting(\.modelIdleMinutes)) {
                ForEach(idleMinutesOptions, id: \.self) { Text("\($0) min").tag($0) }
            } label: {
                Text("Free unused models after")
                Text("While a recording stays paused this long, the model that transcribes it is freed; it loads again when you resume. A local chat model stays loaded this long between the questions of a conversation, unless another job needs it. Other models are freed as soon as their job ends.")
            }
            .settingsAnchor("Free unused models after", model: model)
            // Also in Storage › Audio: the same setting.
            Toggle(isOn: model.setting(\.deleteAudioAfterTranscription)) {
                Text("Delete audio after transcription")
                Text("Moves the audio to the Trash once a transcription succeeds.")
            }
            .settingsAnchor("Delete audio after transcription", model: model)
        }
    }

    /// The offered idle times, plus a hand-edited one, so the picker never shows an empty selection.
    private var idleMinutesOptions: [Int] {
        let current = model.settings.modelIdleMinutes
        let options = AppSettings.modelIdleMinutesOptions
        return options.contains(current) ? options : (options + [current]).sorted()
    }

    private var defaultLanguage: Binding<String> {
        Binding(get: { model.settings.defaultLanguage },
                set: { code in model.updateSettings { $0.defaultLanguage = code } })
    }
}

/// Renames a remembered person, as the tag editor does; says when another one has the name, whose voice is then joined.
/// The names in transcripts stay.
private struct RenameVoiceSheet: View {
    let person: AppModel.RememberedVoices.Person
    let model: AppModel
    @State private var name: String
    @State private var error: String?
    @State private var saving = false
    @Environment(\.dismiss) private var dismiss

    init(person: AppModel.RememberedVoices.Person, model: AppModel) {
        self.person = person
        self.model = model
        _name = State(initialValue: person.name)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Rename Voice").font(.title3.weight(.semibold))
            TextField("Name", text: $name)
                .textFieldStyle(.plain)
                .labelsHidden()
                .padding(.horizontal, 8)
                .padding(.vertical, 6)
                .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Palette.inputSurface))
            if let error {
                Text(verbatim: error)
                    .font(.caption)
                    .foregroundStyle(.red)
            } else if let other = model.rememberedPerson(named: name, besides: person.id) {
                Text("\(other.name) is remembered too. Saving joins the two voices.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            HStack {
                Spacer()
                Button("Cancel") { dismiss() }
                    .keyboardShortcut(.cancelAction)
                Button("Save") {
                    saving = true
                    Task {
                        error = await model.renameRememberedVoice(person.id, to: name)
                        saving = false
                        if error == nil { dismiss() }
                    }
                }
                .keyboardShortcut(.defaultAction)
                .disabled(saving || !AppModel.canRememberVoice(as: name))
            }
        }
        .padding(20)
        .frame(width: 420)
        .buttonBorderShape(.capsule)
        .onChange(of: name) { error = nil }
    }
}

/// The custom vocabulary (`AppSettings.vocabulary`): a field that adds a term (Return or Add), then the terms as rows
/// with a remove button. Stores the trimmed term as typed; `Vocabulary` cleans the terms where they are used. Add is
/// refused for a term `Vocabulary` would drop for its length, and once the list holds `Vocabulary.maxTerms` terms.
private struct VocabularySection: View {
    let model: AppModel
    @State private var newTerm = ""

    private var terms: [String] { model.settings.vocabulary }
    private var trimmed: String { newTerm.trimmingCharacters(in: .whitespacesAndNewlines) }
    private var full: Bool { terms.count >= Vocabulary.maxTerms }
    private var tooLong: Bool { trimmed.utf16.count > Vocabulary.maxTermLength }
    private var canAdd: Bool { !trimmed.isEmpty && !tooLong && !full }

    var body: some View {
        Section {
            HStack {
                TextField("New term", text: $newTerm, prompt: Text("Name or term"))
                    .onSubmit(add)
                Button("Add", action: add)
                    .controlSize(.small)
                    .disabled(!canAdd)
            }
            if full || tooLong {
                Text("Up to \(Vocabulary.maxTerms) terms of \(Vocabulary.maxTermLength) characters.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            // By offset: a hand-edited settings file may hold the same term twice.
            ForEach(Array(terms.enumerated()), id: \.offset) { index, term in
                HStack {
                    Text(term)
                        .lineLimit(1)
                        .truncationMode(.tail)
                    Spacer(minLength: 8)
                    Button("Remove", systemImage: "minus.circle") { remove(at: index) }
                        .labelStyle(.iconOnly)
                        .buttonStyle(.borderless)
                        .help("Remove")
                }
            }
        } header: {
            SectionHeader(
                title: "Vocabulary",
                description: "Names and terms the transcript should spell right. Used by Whisper and Apple Speech, and to fix spelling on every engine.")
                .settingsAnchor("Vocabulary", model: model)
        }
    }

    /// Adds the trimmed term; a case-insensitive duplicate of a listed term only clears the field.
    private func add() {
        guard canAdd else { return }
        let term = trimmed
        let key = term.lowercased()
        if !terms.contains(where: { $0.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() == key }) {
            model.updateSettings { $0.vocabulary.append(term) }
        }
        newTerm = ""
    }

    private func remove(at index: Int) {
        model.updateSettings { settings in
            guard settings.vocabulary.indices.contains(index) else { return }
            settings.vocabulary.remove(at: index)
        }
    }
}

/// One section per tier that has `kind` entries (System first), titled with the tier, each with its local models' `ModelRow`s.
struct ModelTierSections: View {
    let kind: ModelEntry.Kind
    let model: AppModel

    /// The visible transcription and diarization models; `DefaultEnginePicker` offers the installed ones.
    static let entries = ModelCatalog.visibleEntries(
        registeredEngineRuntimes: TranscriptionPipeline.registeredRuntimes
    ).filter { $0.kind == .asr || $0.kind == .diarization }

    var body: some View {
        ForEach([.system] + ModelEntry.Tier.allCases.filter { $0 != .system }, id: \.self) { tier in
            let entries = Self.entries.filter { $0.kind == kind && $0.tier == tier }
            if !entries.isEmpty {
                Section(ModelRow.tierTitle(tier)) {
                    ForEach(entries) { ModelRow(entry: $0, model: model) }
                }
            }
        }
    }
}

/// The default transcription model (`.asr`) or diarizer (`.diarization`) of new recordings: the installed local models
/// of that kind (Set default needs an installed model) that can transcribe the next recording's language
/// (`ModelRow.unsupportedNote`), then the configured cloud engines. A default that is not offered (no longer installed
/// or configured, or not for that language) stays listed, so the picker is never blank. Used by the Transcription page.
struct DefaultEnginePicker: View {
    let kind: ModelEntry.Kind
    let model: AppModel

    private var diarization: Bool { kind == .diarization }

    private var selection: String { diarization ? model.defaultDiarizerModelID : model.defaultASRModelID }

    private var title: LocalizedStringKey {
        diarization ? "Default diarization model" : "Default transcription model"
    }

    private var cloudNote: LocalizedStringKey {
        diarization
            ? "Audio leaves this Mac: the cloud diarizer uploads the system channel to the provider."
            : "Audio leaves this Mac: cloud engines upload the recording to the provider."
    }

    private var choices: [(id: String, name: String)] {
        let local = ModelTierSections.entries
            .filter { $0.kind == kind && model.installedModelIDs.contains($0.id)
                && ModelRow.unsupportedNote(for: $0, model: model) == nil }
            .map { (id: $0.id, name: $0.displayName) }
        let cloud = (diarization ? model.cloudDiarizerConfigs : model.cloudEngineConfigs)
            .map { (id: CloudTranscription.engineID(providerID: $0.id), name: cloudName($0)) }
        let all = local + cloud
        return all.contains { $0.id == selection } ? all : all + [(id: selection, name: fallbackName(selection))]
    }

    var body: some View {
        let picker = Picker(title, selection: Binding(
            get: { selection },
            set: { id in if diarization { model.setDefaultDiarizer(id) } else { model.setDefaultASRModel(id) } }
        )) {
            ForEach(choices, id: \.id) { choice in Text(choice.name).tag(choice.id) }
        }
        // Here, not at the use site: the cloud note below is a row of its own.
        if diarization {
            picker.settingsAnchor("Default diarization model", model: model)
        } else {
            picker.settingsAnchor("Default transcription model", model: model)
        }
        if CloudTranscription.providerID(engineID: selection) != nil {
            Label(cloudNote, systemImage: "exclamationmark.icloud")
                .font(.caption)
                .foregroundStyle(.orange)
        }
    }

    /// "Deepgram (nova-3)" with the model it runs; the provider name alone when it picks the model.
    private func cloudName(_ config: ProviderConfig) -> String {
        guard diarization else { return model.cloudEngineName(config) }
        let id = CloudTranscription.diarizationModel(for: config)
        return id.isEmpty ? config.displayName : "\(config.displayName) (\(id))"
    }

    /// The catalog or provider name of a default that is not offered; the raw id when it is gone.
    private func fallbackName(_ id: String) -> String {
        if let providerID = CloudTranscription.providerID(engineID: id) {
            return model.providerConfigs.first { $0.id == providerID }?.displayName ?? providerID
        }
        return ModelCatalog.entry(id: id)?.displayName ?? id
    }
}

struct ModelRow: View {
    let entry: ModelEntry
    let model: AppModel

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                Text(entry.displayName)
                    .lineLimit(1)
                    .truncationMode(.tail)
                    .help(entry.displayName)
                if isDefault { Badge(text: String(localized: "Default"), color: .accentColor, filled: true) }
                Spacer(minLength: 8)
                actions
            }
            HStack(spacing: 4) {
                Badge(text: Self.tierTitle(entry.tier), color: Self.tierColor(entry.tier))
                if entry.kind == .diarization { Badge(text: String(localized: "Speakers")) }
                if entry.repo != nil {  // a system model's tier badge already says "System"
                    Badge(text: Self.sizeText(entry.diskMB))
                    let ram = (entry.ramIsEstimate ? "~" : "") + Self.ramText(entry.ramMB)
                    Badge(text: String(localized: "\(ram) RAM"))
                }
                Badge(text: Self.languagesText(entry.languages))
                Badge(text: entry.license)
                Badge(text: String(localized: "macOS \(entry.minimumMacOS)+"))
            }
            notes
            if let unsupportedNote {
                Text(unsupportedNote)
                    .font(.caption)
                    .foregroundStyle(.orange)
            }
            if entry.runtime == .appleSpeech, model.installedModelIDs.contains(entry.id) { appleSpeechDetails }
            if UInt64(entry.ramMB) * 1_048_576 > ProcessInfo.processInfo.physicalMemory / 2 {
                Label("Needs more than half of this Mac's memory.", systemImage: "exclamationmark.triangle.fill")
                    .font(.caption)
                    .foregroundStyle(.orange)
            }
            if let error = model.downloadErrors[entry.id] {
                Text(error)
                    .font(.caption)
                    .foregroundStyle(.red)
            }
        }
        .padding(.vertical, 2)
    }

    /// The default ASR model or diarizer of new recordings, or the catalog default of other kinds.
    private var isDefault: Bool {
        switch entry.kind {
        case .asr: model.defaultASRModelID == entry.id
        case .diarization: model.defaultDiarizerModelID == entry.id
        default: entry.isDefault
        }
    }

    private var unsupportedNote: String? { Self.unsupportedNote(for: entry, model: model) }

    /// Set for an ASR model that cannot transcribe the next recording's language (e.g. "No Vietnamese"); Auto never
    /// disables.
    static func unsupportedNote(for entry: ModelEntry, model: AppModel) -> String? {
        let language = model.recordingLanguage
        guard entry.kind == .asr, language != LanguageOptions.auto, !language.isEmpty else { return nil }
        let primary = String(language.lowercased().split(whereSeparator: { $0 == "-" || $0 == "_" }).first ?? "")
        let supported = TranscriptionPipeline.supportedLanguages(for: entry)
        guard (!supported.isEmpty && !supported.contains(primary)) || !entry.isSelectable(for: language) else {
            return nil
        }
        return String(localized: "No \(LanguageOptions.name(primary))", comment: "A model that cannot transcribe the language, e.g. No Vietnamese")
    }

    @ViewBuilder private var actions: some View {
        if entry.kind == .asr || entry.kind == .diarization, !isDefault,
           model.installedModelIDs.contains(entry.id) {
            Button("Set default") {
                if entry.kind == .asr { model.setDefaultASRModel(entry.id) } else { model.setDefaultDiarizer(entry.id) }
            }
            .controlSize(.small)
            .disabled(unsupportedNote != nil)
        }
        if entry.runtime == .appleSpeech, !model.installedModelIDs.contains(entry.id) {
            Text("Not available on this Mac")
                .font(.caption)
                .foregroundStyle(.secondary)
        } else if entry.repo == nil {
            Text("Built in")
                .font(.caption)
                .foregroundStyle(.secondary)
        } else if let download = model.downloads[entry.id] {
            ProgressView(value: download.fraction)
                .frame(width: 90)
            Text(download.fraction.formatted(.percent.precision(.fractionLength(0))))
                .font(.caption)
                .monospacedDigit()
                .foregroundStyle(.secondary)
            Button("Cancel") { model.cancelDownload(entry.id) }
                .controlSize(.small)
        } else if model.installedModelIDs.contains(entry.id) {
            Label("Installed", systemImage: "checkmark.circle.fill")
                .font(.caption)
                .foregroundStyle(.green)
            Button("Delete") { model.deleteModel(entry.id) }
                .controlSize(.small)
                // The recording's transcriber loads its model again after a long pause: deleting it meanwhile
                // would end it. An in-app AI job, running or queued, may be using it too.
                .disabled(model.transcriptionProgress.keys.contains(where: model.isTranscribing)
                          || model.recordingCaptions != nil || model.aiJobs.hasInAppJob)
        } else {
            Button("Download") { model.downloadModel(entry.id) }
                .controlSize(.small)
                .disabled(unsupportedNote != nil || !ProcessInfo.processInfo.isOperatingSystemAtLeast(
                    OperatingSystemVersion(majorVersion: entry.minimumMacOS, minorVersion: 0, patchVersion: 0)))
        }
    }

    /// Apple Speech keeps its language assets outside `Models/`: EchoDiar can only release its reservations.
    @ViewBuilder private var appleSpeechDetails: some View {
        let reserved = model.appleSpeechReservedLocales
        VStack(alignment: .leading, spacing: 4) {
            Text("System model — language assets installed on demand. Auto uses the default language (no language detection).")
            HStack {
                if reserved.isEmpty {
                    Text("Reserved by EchoDiar: none")
                } else {
                    Text("Reserved by EchoDiar: \(reserved.joined(separator: ", "))")
                }
                Spacer(minLength: 8)
                Button("Remove language assets") { model.releaseAppleSpeechAssets() }
                    .controlSize(.small)
                    .disabled(reserved.isEmpty)
            }
        }
        .font(.caption)
        .foregroundStyle(.secondary)
    }

    /// The quality in the app's three main languages, on one line ("Quality in English and French: Good · Vietnamese:
    /// Fair"), so it reads as a rating of those, not as the only languages; the languages badge says which it takes.
    /// The speaker model's quality does not depend on the language: its English note says so.
    @ViewBuilder private var notes: some View {
        let notes = entry.qualityNotes
        let rated = [("en", notes.en), ("fr", notes.fr), ("vi", notes.vi)]
            .filter { !$0.1.isEmpty }
            .map { (LanguageOptions.name($0.0), $0.1) }
        Group {
            if entry.kind == .diarization {
                if !notes.en.isEmpty { Text(notes.en) }
            } else if !rated.isEmpty {
                Text("Quality in \(Self.qualityText(rated))")
            }
        }
        .font(.caption)
        .foregroundStyle(.secondary)
    }

    /// Languages with the same note joined: "English and French: Good · Vietnamese: Fair".
    private static func qualityText(_ rated: [(language: String, note: String)]) -> String {
        var groups: [(languages: [String], note: String)] = []
        for (language, note) in rated {
            if let index = groups.firstIndex(where: { $0.note == note }) {
                groups[index].languages.append(language)
            } else {
                groups.append(([language], note))
            }
        }
        return groups
            .map { "\(ListFormatter.localizedString(byJoining: $0.languages)): \($0.note)" }
            .joined(separator: " · ")
    }

    static func tierTitle(_ tier: ModelEntry.Tier) -> String {
        switch tier {
        case .fast: String(localized: "Fast")
        case .balanced: String(localized: "Balanced")
        case .quality: String(localized: "Quality")
        case .system: String(localized: "System")
        }
    }

    /// Fast is orange (speed), balanced teal, quality purple (best output), system pink (built into macOS); none is the
    /// accent blue of Default nor the green of Installed.
    private static func tierColor(_ tier: ModelEntry.Tier) -> Color {
        switch tier {
        case .fast: .orange
        case .balanced: .teal
        case .quality: .purple.mix(with: .white, by: 0.35)  // plain purple is hard to read on the dark cards
        case .system: .pink
        }
    }

    static func sizeText(_ mib: Int) -> String {
        mib < 1024 ? String(localized: "\(mib) MiB") : String(localized: "\(String(format: "%.1f", Double(mib) / 1024)) GB")
    }

    private static func ramText(_ mb: Int) -> String {
        mb < 1024 ? String(localized: "\(mb) MB") : String(localized: "\(String(format: "%.1f", Double(mb) / 1024)) GB")
    }

    private static func languagesText(_ languages: ModelEntry.Languages) -> String {
        switch languages {
        case .multilingual:
            String(localized: "Multilingual")
        case .codes(let codes) where codes.count == 1:
            LanguageOptions.name(codes[0])
        case .codes(let codes):
            String(localized: "\(codes.count) languages")
        }
    }
}

/// A cloud engine's approximate price per audio hour; nothing for a provider without a listed price.
struct CloudPriceBadge: View {
    let config: ProviderConfig

    /// Approximate pay-as-you-go prices per audio hour (docs/research/asr-diarization-models.md F, 2026-10-18; xAI,
    /// Speechmatics Enhanced, Soniox and Gladia solaria-1 2026-11-04).
    private static let prices: [String: String] = [
        "openai": "~$0.36/h", "groq": "~$0.04/h", "mistral": "~$0.18/h", "gemini": "~$0.23/h",
        "elevenlabs": "~$0.22/h", "deepgram": "~$0.26/h", "assemblyai": "~$0.23/h",
        "xai": "~$0.10/h", "speechmatics": "~$0.38/h", "soniox": "~$0.10/h", "gladia": "~€0.27/h",
    ]

    var body: some View {
        if let price = config.preset.flatMap({ Self.prices[$0] }) {
            // Gemini also bills its output.
            Badge(text: config.preset == "gemini" ? String(localized: "\(price) + output (approx.)")
                  : String(localized: "\(price) (approx.)"))
        }
    }
}

/// "While recording" under the default cloud engine: one live source at a time (off, a local model, or the
/// provider's realtime stream; `setCloudLiveSource`), the realtime model and host, and "Use the realtime result as the
/// transcript", each with what it costs. Greyed with the reason while a master switch is off.
private struct CloudLiveOptions: View {
    let config: ProviderConfig
    let model: AppModel

    /// The live realtime's one-time consent (the stream, and the upload after Stop with its diarizer) shown while its
    /// alert is up, asked before the source switches to realtime.
    @State private var shownConsent: AppModel.LiveRealtimeConsent?

    /// Billing basis of each realtime API (`stt-protocols.md`); not stated for xAI, Speechmatics and Gladia.
    private enum Billing { case connection, audio }

    private static let billing: [String: Billing] = [
        "assemblyai": .connection, "soniox": .connection,
        "elevenlabs": .audio, "deepgram": .audio, "openai": .audio,
    ]

    /// Approximate realtime list prices per hour of one connection, by "<preset>/<model>"
    /// (docs/research/asr-diarization-models.md F.1, 2026-11-04).
    private static let prices: [String: String] = [
        "elevenlabs/scribe_v2_realtime": "$0.39", "deepgram/nova-3": "$0.46",
        "assemblyai/universal-3-6-pro": "$0.45", "assemblyai/universal-streaming-multilingual": "$0.15",
        "assemblyai/universal-streaming-english": "$0.15", "openai/gpt-live-transcribe": "$1.02",
        "openai/gpt-transcribe": "$0.27", "openai/gpt-realtime-whisper": "$1.02", "xai/grok-voice-transcribe-2.0": "$0.20",
        "speechmatics/enhanced": "$0.40", "speechmatics/standard": "$0.23", "speechmatics/melia-1": "$0.20",
        "speechmatics/oak-1": "$0.23", "soniox/stt-rt-v6": "$0.12", "gladia/solaria-1": "€0.68",
    ]

    /// With streaming speaker labels ("Tell speakers apart"): Deepgram and AssemblyAI add $0.12/h.
    private static let speakerPrices: [String: String] = [
        "deepgram/nova-3": "$0.58", "assemblyai/universal-3-6-pro": "$0.57",
        "assemblyai/universal-streaming-multilingual": "$0.27", "assemblyai/universal-streaming-english": "$0.27",
    ]

    private var source: CloudLiveSource { model.settings.cloudLiveSource }

    /// "Transcribe automatically" or "Transcribe while recording" is off: nothing runs while recording.
    private var masterOff: Bool { !model.settings.autoTranscribe || !model.settings.transcribeWhileRecording }

    var body: some View {
        VStack(alignment: .leading, spacing: 2) {
            Text("While recording")
                .font(.headline)
            if masterOff {
                Text(RecordingDetailView.noCaptionsReason(settings: model.settings))
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
        }
        .settingsAnchor("While recording", model: model)
        Group {
            localRows
            if model.realtimeAvailable(for: config) { realtimeRows }
        }
        .disabled(masterOff)
    }

    @ViewBuilder private var localRows: some View {
        Toggle(isOn: Binding(get: { source == .local }, set: { model.setCloudLiveSource($0 ? .local : .off) })) {
            Text("Live with a local model")
            Text("Shows the transcript while recording with a model on this Mac. Free: nothing is uploaded while recording, but it uses CPU, memory and battery. The saved transcript still comes from \(config.displayName) after Stop, so it can differ from what you saw.")
        }
        .settingsAnchor("Live with a local model", model: model)
        let choices = model.cloudLiveModelChoices
        if choices.isEmpty {
            Text("No live model installed. Download a WhisperKit or Parakeet model in AI Providers › Local AI.")
                .font(.caption)
                .foregroundStyle(.orange)
        } else if source == .local {
            Picker("Live model", selection: Binding(
                get: { choices.contains { $0.id == model.settings.cloudLiveModelID } ? model.settings.cloudLiveModelID : nil },
                set: { id in model.updateSettings { $0.cloudLiveModelID = id } }
            )) {
                Text("Automatic").tag(String?.none)
                ForEach(choices) { entry in Text(entry.displayName).tag(Optional(entry.id)) }
            }
        }
    }

    @ViewBuilder private var realtimeRows: some View {
        Toggle(isOn: Binding(get: { source == .realtime }, set: setRealtime)) {
            Text("Live with \(config.displayName) realtime")
            Text(realtimeCopy)
        }
        .alert(Text("Send audio to \(shownConsent?.providerName ?? "")?"),
               isPresented: Binding(get: { shownConsent != nil }, set: { if !$0 { shownConsent = nil } }),
               presenting: shownConsent) { consent in
            Button("Send") {
                // Realtime only once what the alert shows is confirmed, unchanged since (`confirmLiveRealtime`).
                if model.confirmLiveRealtime(consent) { model.setCloudLiveSource(.realtime) }
            }
            Button("Cancel", role: .cancel) {}
        } message: { consent in
            Text(consent.message)
        }
        .settingsAnchor("Live with realtime", model: model)
        if source == .realtime {
            VStack(alignment: .leading, spacing: 4) {
                CloudModelField(config: config, model: model, realtime: true)
                if let host = model.realtimeHost(for: config) {
                    Text("Streams to \(host)")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .inputColumn()
                }
            }
            .fieldLabelColumn()
            .settingsAnchor("Realtime model", model: model)
        }
        Toggle(isOn: Binding(get: { model.settings.realtimeAsFinal }, set: { model.setRealtimeAsFinal($0) })) {
            Text("Use the realtime result as the transcript")
            Text(finalCopy)
        }
        .disabled(source != .realtime)
        .settingsAnchor("Use the realtime result as the transcript", model: model)
    }

    /// Turning realtime on asks the live realtime's consent first when one is missing (`liveRealtimeConsent`, the
    /// same as the recording panel's); the source stays as it is until Send.
    private func setRealtime(_ on: Bool) {
        if on, let consent = model.liveRealtimeConsent(for: config), !consent.missingKeys.isEmpty {
            shownConsent = consent
        } else {
            model.setCloudLiveSource(on ? .realtime : .off)
        }
    }

    private var realtimeCopy: String {
        let name = config.displayName
        return String(localized: "Streams the mic and the system audio to \(name) as two live connections for the whole recording. Costs money: \(billingText), on top of the normal transcription after Stop. Long recordings reconnect before the provider's session limit and stream about 30 s twice at each reconnect so speakers keep their labels. A 1-hour meeting costs about 2 hours of streaming plus 2 hours of transcription.")
    }

    /// "billed by connection time, about $0.45 per hour for each connection", from the streamed model's price (the
    /// default model's when it has none listed); the speaker-label add-on included with "Tell speakers apart".
    private var billingText: String {
        let preset = config.preset ?? ""
        let key = "\(preset)/\(model.realtimeModel(for: config))"
        let defaultKey = "\(preset)/\(model.realtimeDefaultModel(for: config))"
        let speakers = model.settings.diarization
        let price = (speakers ? Self.speakerPrices[key] : nil) ?? Self.prices[key]
            ?? (speakers ? Self.speakerPrices[defaultKey] : nil) ?? Self.prices[defaultKey]
        guard let price else { return String(localized: "billed by \(config.displayName)") }
        switch Self.billing[preset] {
        case .connection: return String(localized: "billed by connection time, about \(price) per hour for each connection")
        case .audio: return String(localized: "billed per streamed minute, about \(price) per hour for each connection")
        case nil: return String(localized: "about \(price) per hour of streaming for each connection")
        }
    }

    private var finalCopy: String {
        let name = config.displayName
        let batch = model.cloudEngineName(config)
        let copy = String(localized: "Saves the streamed transcript instead of uploading the recording again after Stop, so you pay for streaming only. Parts missed while the connection was down are sent to \(name) after Stop, with about 30 s of audio on each side, and around each pause, so speakers keep their labels. A cloud diarizer is billed separately. Realtime models can be less accurate than \(batch).")
        // The batch model labelled the speakers itself; the realtime one does not, so the diarizer comes back.
        let streamsSpeakers = CloudRealtime.make(config: config, apiKey: "", language: nil, diarize: true)?
            .streamsSpeakers ?? false
        guard model.settings.diarization, !streamsSpeakers,
              CloudTranscription.diarizes(config, model: CloudTranscription.model(for: config)) else { return copy }
        return copy + " " + String(localized: "This realtime model labels no speakers, so the diarizer runs on the recording after Stop; a cloud diarizer asks for its own consent.")
    }
}

/// A cloud engine's transcription model: free text, a menu of the known models and, for the APIs that list their
/// models, "Load models" (only the ones that transcribe). With `diarization`, the cloud diarizer's diarization model:
/// only models that label speakers are listed, and a note says when the typed one does not. With `realtime`, the
/// realtime model streamed while recording: its known models only.
struct CloudModelField: View {
    let config: ProviderConfig
    let model: AppModel
    /// Edits `diarizationModel` (Diarization models) instead of `transcriptionModel`.
    var diarization = false
    /// Edits `realtimeModel` ("Live with <Provider> realtime") instead of `transcriptionModel`.
    var realtime = false
    /// The field's label; "Model" ("Realtime model" with `realtime`) when nil.
    var label: LocalizedStringKey?

    @State private var loaded: [String]?
    @State private var loading = false
    @State private var error: String?

    /// The speech-to-text APIs have no model list; their known models are offered.
    private static let knownModels: [String: [String]] = OpenAICompatibleTranscriber.presetModels.merging([
        "elevenlabs": [ElevenLabsTranscriber.defaultModel], "deepgram": [DeepgramTranscriber.defaultModel],
        "gemini": [GeminiAudioTranscriber.defaultModel], "xai": [XAITranscriber.defaultModel],
        "speechmatics": [SpeechmaticsTranscriber.defaultModel, "standard", "melia-1"],
        "soniox": [SonioxTranscriber.defaultModel], "gladia": [GladiaTranscriber.defaultModel],
    ]) { first, _ in first }

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            if config.preset == "assemblyai", !realtime {
                FieldRow(label ?? "Model") {
                    Text(diarization
                         ? "Picked by AssemblyAI (Universal, speaker labels)"
                         : "Picked by AssemblyAI for the language (Universal)")
                }
            } else {
                FieldRow(label ?? (realtime ? "Realtime model" : "Model")) {
                    TextField("Model", text: Binding(
                        get: {
                            realtime ? config.realtimeModel
                                : diarization ? config.diarizationModel : config.transcriptionModel
                        },
                        set: { value in setModel(value) }
                    ), prompt: Text(prompt))
                    .labelsHidden()
                    let known = realtime ? model.realtimeModels(for: config)
                        : diarization ? [CloudTranscription.defaultDiarizationModel(for: config)]
                        : Self.knownModels[config.preset ?? ""] ?? []
                    let choices = Self.unique(known + (loaded ?? []))
                    if !choices.isEmpty {
                        Menu("\(choices.count) models") {
                            ForEach(choices, id: \.self) { id in
                                Button(id) { setModel(id) }
                            }
                        }
                        .fixedSize()
                    }
                    if config.kind == .openAICompatible, !realtime {
                        Button("Load models") { Task { await load() } }
                            .disabled(loading)
                        if loading { ProgressView().controlSize(.small) }
                    }
                }
                if let error {
                    Text(error).font(.caption).foregroundStyle(.red).lineLimit(2).inputColumn()
                } else if loaded?.isEmpty == true {
                    Text(diarization
                         ? "No diarization models listed; type the model id."
                         : "No transcription models listed; type the model id.")
                        .font(.caption).foregroundStyle(.secondary).inputColumn()
                }
                // A streaming-only diarization model falls back to this Mac's diarizer: the note below says so.
                if !diarization, !realtime, CloudTranscription.isStreamingOnly(CloudTranscription.model(for: config)) {
                    Text("This model only streams live audio and can't transcribe a recording. Pick another model.")
                        .font(.caption).foregroundStyle(.red).inputColumn()
                }
                if diarization,
                   !CloudTranscription.diarizes(config, model: CloudTranscription.diarizationModel(for: config)) {
                    Text("This model does not label speakers; a model on this Mac is used instead.")
                        .font(.caption).foregroundStyle(.orange).inputColumn()
                }
            }
        }
    }

    private var prompt: String {
        if realtime { return model.realtimeDefaultModel(for: config) }
        if diarization {
            let fallback = CloudTranscription.defaultDiarizationModel(for: config)
            return fallback.isEmpty ? String(localized: "Diarization model id") : fallback
        }
        let fallback = CloudTranscription.defaultModel(for: config)
        return fallback.isEmpty ? String(localized: "Transcription model id, e.g. whisper-1") : fallback
    }

    private func setModel(_ id: String) {
        model.updateProvider(id: config.id) { provider in
            if realtime {
                provider.realtimeModel = id
            } else if diarization {
                provider.diarizationModel = id
            } else {
                provider.transcriptionModel = id
            }
        }
    }

    private func load() async {
        loading = true
        defer { loading = false }
        do {
            let all = try await model.makeProvider(for: config)?.listModels() ?? []
            loaded = all.filter { id in
                Self.transcribes(id, preset: config.preset) && !CloudTranscription.isStreamingOnly(id)
                    && (!diarization || CloudTranscription.diarizes(config, model: id))
            }.sorted()
            error = nil
        } catch {
            self.error = error.localizedDescription.split(whereSeparator: \.isNewline).first.map(String.init)
        }
    }

    /// Transcription models are named after it (whisper-1, gpt-4o-transcribe, voxtral-mini); Gemini transcribes with
    /// its own models through the native audio API.
    private static func transcribes(_ id: String, preset: String?) -> Bool {
        let id = id.lowercased()
        if preset == "gemini" { return id.contains("gemini") }
        return ["whisper", "transcribe", "voxtral", "scribe", "nova", "speech"].contains { id.contains($0) }
    }

    /// Non-empty ids, first occurrence kept.
    private static func unique(_ ids: [String]) -> [String] {
        var seen: [String] = []
        for id in ids where !id.isEmpty && !seen.contains(id) { seen.append(id) }
        return seen
    }
}

struct Badge: View {
    let text: String
    var color: Color = .secondary
    /// White on a solid fill, for the one badge that must stand out ("Default"); else tinted text on a light fill.
    var filled = false

    var body: some View {
        Text(text)
            .font(.caption2.weight(filled ? .semibold : .medium))
            .foregroundStyle(filled ? Color.white : color)
            .lineLimit(1)
            .padding(.horizontal, 6)
            .padding(.vertical, 2)
            .background(filled ? color : color.opacity(0.18), in: Capsule())
    }
}
