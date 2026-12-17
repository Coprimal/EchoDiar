import EchoAI
import EchoCore
import SwiftUI

/// The AI Settings tab, in inner tabs: the chat model with the chat context and the answer language, the summary model,
/// catch-up while recording, and Library chat (`RAGSettingsView`). The providers themselves are set up in AI Providers,
/// which a row under each model opens.
struct AISettingsView: View {
    let model: AppModel

    /// Ids in `SettingsTab.aiSettings.subTabs`; picked in the toolbar.
    private enum Tab: String {
        case chat, summary, catchUp, library
    }

    private var tab: Tab { model.settingsSubTab(.aiSettings).flatMap(Tab.init) ?? .chat }
    /// The user template the editor sheet shows: a new one (a fresh id) or a copy of a saved one; nil = no sheet.
    @State private var editingTemplate: SummaryTemplate?
    /// The saved prompt the editor sheet shows: a new one (a fresh id) or a copy of a saved one; nil = no sheet.
    @State private var editingPrompt: SavedPrompt?

    var body: some View {
        switch tab {
        case .library:
            RAGSettingsView(model: model)
        case .chat, .summary, .catchUp:
            Form {
                switch tab {
                case .chat: chatSection
                case .summary: summarySection
                default:
                    catchUpSection
                    catchUpPromptSection
                    liveChatPromptSection
                }
            }
            .formStyle(.grouped)
            .scrollsToSettingsHighlight(model: model)
            // On the Form, not a row: a lazily built row may not exist when Edit is clicked.
            .sheet(item: $editingPrompt) { prompt in
                SavedPromptEditor(prompt: prompt, isNew: !model.settings.savedPrompts.contains { $0.id == prompt.id },
                                  save: savePrompt)
            }
        }
    }

    // MARK: - Chat and summary

    @ViewBuilder private var chatSection: some View {
        Section {
            AIModelPicker(
                model: model, purpose: .chat, title: "Chat model",
                caption: "Used for questions in the Chat tab and Library chat. The model menu in the Chat tab changes it too.")
                .settingsAnchor("Chat model", model: model)
            providersLink
            // How many earlier messages each chat question carries, for every provider.
            LabeledContent {
                Picker("Chat context", selection: model.setting(\.chatContextMessages)) {
                    ForEach(AppSettings.chatContextOptions, id: \.self) { Text("\($0) messages").tag($0) }
                    Text("Whole chat").tag(0)
                }
                .labelsHidden()
                .fixedSize()
            } label: {
                Text("Chat context")
                Text("Earlier messages sent with each question.")
            }
            .settingsAnchor("Chat context", model: model)
            Picker(selection: model.setting(\.chatLength)) {
                lengthOptions
            } label: {
                Text("Answer length")
                Text("Concise: one to three sentences or a few short bullets.")
            }
            .settingsAnchor("Answer length", model: model)
            languagePicker
        }
        savedPromptsSection
        CustomPromptSection(
            prompt: model.setting(\.customPrompts.chat), title: "Custom prompt",
            description: "Your own instructions for questions in the Chat tab, in place of EchoDiar's.",
            warning: "Your prompt replaces EchoDiar's meeting chat prompt entirely: it is the only instruction the model gets. EchoDiar adds no language, length, template or format rules, and its protection against instructions hidden in the data is part of its own prompt.",
            dataTags: chatDataTags,
            note: "While your prompt is on, Answer length and AI answer language do not apply to meeting chat.",
            anchor: { $0.settingsAnchor("Custom prompt", model: model) }
        ) {
            let settings = model.settings
            return PromptBuilder.questionSystemPrompt(
                language: OutputLanguage.answer(setting: settings.summaryLanguage), length: settings.chatLength)
        }
    }

    @ViewBuilder private var summarySection: some View {
        Section {
            AIModelPicker(
                model: model, purpose: .summary, title: "Summary model",
                caption: "Used for new summaries. The model menu in the Summary tab changes it too.")
                .settingsAnchor("Summary model", model: model)
            providersLink
            Picker(selection: model.setting(\.summaryLength)) {
                Text("Brief").tag(AnswerLength.brief)
                lengthOptions
            } label: {
                Text("Summary length")
                Text("Brief: only the conclusions and action items. Concise: the main points, with every decision and action item.")
            }
            .disabled(customSummaryPromptActive)
            .settingsAnchor("Summary length", model: model)
            defaultTemplatePicker
                .disabled(customSummaryPromptActive)
                .settingsAnchor("Default template", model: model)
            languagePicker
        }
        userTemplatesSection
        CustomPromptSection(
            prompt: model.setting(\.customPrompts.summary), title: "Custom prompt",
            description: "Your own instructions for new summaries, in place of EchoDiar's.",
            warning: "Your prompt replaces EchoDiar's summary prompt entirely: it is the only instruction the model gets. EchoDiar adds no language, length, template or format rules, and its protection against instructions hidden in the data is part of its own prompt.",
            dataTags: summaryDataTags,
            note: "While your prompt is on, Summary length and Default template are turned off, and AI answer language does not apply to summaries.",
            anchor: { $0.settingsAnchor("Custom prompt", model: model) }
        ) {
            let settings = model.settings
            return PromptBuilder.summarySystemPrompt(
                languageSetting: settings.summaryLanguage, length: settings.summaryLength,
                template: SummaryTemplate.resolve(
                    id: settings.defaultSummaryTemplateID, userTemplates: settings.summaryTemplates))
        }
    }

    /// The summary pickers do not apply: the custom summary prompt is on and not blank.
    private var customSummaryPromptActive: Bool {
        model.settings.customPrompts.summary.active != nil
    }

    // MARK: - Custom prompts

    /// Where a summary's data arrives, as `PromptBuilder.summaryMessages` and `reduceMessages` send it.
    private var summaryDataTags: String {
        let transcript = "<transcript>"
        let notes = "<notes>"
        let userNotes = "<user_notes>"
        return String(localized: "The meeting arrives in the user message in a \(transcript) block. For a long recording, notes on its parts made by EchoDiar's note-taking step arrive in a \(notes) block instead. Your own notes on the meeting follow in a \(userNotes) block when there are any.")
    }

    /// Where a meeting chat question's data arrives, as `PromptBuilder.questionMessages` sends it.
    private var chatDataTags: String {
        let transcript = "<transcript>"
        let summary = "<summary>"
        let question = "Question:"
        return String(localized: "The meeting arrives in the user message in a \(transcript) block, after its summary in a \(summary) block when there is one. Each question arrives on a line of its own, as \(question) followed by the question.")
    }

    /// Where a catch-up's data arrives, as `PromptBuilder.catchUpMessages` sends it.
    private var catchUpDataTags: String {
        let transcript = "<transcript>"
        let previous = "<previous_catch_up>"
        let context = "<context>"
        return String(localized: "The lines to cover arrive in the user message in a \(transcript) block, after the previous catch-up in a \(previous) block and the lines just before it in a \(context) block when there is one.")
    }

    /// Where a question's data arrives while recording, as `PromptBuilder.liveQuestionMessages` sends it.
    private var liveChatDataTags: String {
        let transcript = "<transcript>"
        let catchUps = "<catch_ups>"
        let now = "Now: [mm:ss]"
        let question = "Question:"
        return String(localized: "The live transcript arrives in the user message in a \(transcript) block, after the earlier catch-ups in a \(catchUps) block when there are any. Each question arrives as \(question) followed by the question, just after a line \(now) with the time elapsed.")
    }

    private var catchUpPromptSection: some View {
        CustomPromptSection(
            prompt: model.setting(\.customPrompts.catchUp), title: "Custom catch-up prompt",
            description: "Your own instructions for catch-ups, in place of EchoDiar's.",
            warning: "Your prompt replaces EchoDiar's catch-up prompt entirely: it is the only instruction the model gets. EchoDiar adds no language, length, template or format rules, and its protection against instructions hidden in the data is part of its own prompt.",
            dataTags: catchUpDataTags,
            note: "While your prompt is on, Catch-up length and AI answer language do not apply to catch-ups.",
            anchor: { $0.settingsAnchor("Custom catch-up prompt", model: model) }
        ) {
            let settings = model.settings
            return PromptBuilder.catchUpSystemPrompt(
                language: OutputLanguage.catchUp(
                    setting: settings.summaryLanguage, recordingLanguage: model.recordingLanguage),
                length: settings.catchUpLength)
        }
    }

    private var liveChatPromptSection: some View {
        CustomPromptSection(
            prompt: model.setting(\.customPrompts.liveChat), title: "Custom live chat prompt",
            description: "Your own instructions for questions in the Chat tab while recording, in place of EchoDiar's.",
            warning: "Your prompt replaces EchoDiar's live chat prompt entirely: it is the only instruction the model gets. EchoDiar adds no language, length, template or format rules, and its protection against instructions hidden in the data is part of its own prompt.",
            dataTags: liveChatDataTags,
            note: "While your prompt is on, Catch-up length and AI answer language do not apply to questions while recording.",
            anchor: { $0.settingsAnchor("Custom live chat prompt", model: model) }
        ) {
            let settings = model.settings
            return PromptBuilder.liveQuestionSystemPrompt(
                language: OutputLanguage.answer(setting: settings.summaryLanguage), length: settings.catchUpLength)
        }
    }

    // MARK: - Saved prompts

    /// The user's own saved prompts, each with Edit and Delete, and "Add Prompt"; both open `SavedPromptEditor`.
    private var savedPromptsSection: some View {
        Section {
            let prompts = model.settings.savedPrompts
            if prompts.isEmpty {
                Text("No saved prompts yet.").foregroundStyle(.secondary)
            }
            ForEach(prompts) { prompt in
                LabeledContent {
                    HStack {
                        Button("Edit") { editingPrompt = prompt }
                        Button("Delete", role: .destructive) { deletePrompt(id: prompt.id) }
                    }
                } label: {
                    Text(prompt.name).lineLimit(1)
                }
            }
            Button("Add Prompt") { editingPrompt = SavedPrompt(name: "", prompt: "") }
                .controlSize(.small)
        } header: {
            SectionHeader(
                title: "Saved prompts",
                description: "Prompts shown as buttons above the chat. The built-in ones are always there.")
        }
    }

    /// Replaces the saved prompt with the same id, or adds it as a new one.
    private func savePrompt(_ prompt: SavedPrompt) {
        model.updateSettings { settings in
            if let index = settings.savedPrompts.firstIndex(where: { $0.id == prompt.id }) {
                settings.savedPrompts[index] = prompt
            } else {
                settings.savedPrompts.append(prompt)
            }
        }
    }

    private func deletePrompt(id: String) {
        model.updateSettings { $0.savedPrompts.removeAll { $0.id == id } }
    }

    // MARK: - Summary templates

    /// The template new summaries use, with the choices of the Summary tab's template menu: the built-ins, then the
    /// user's own.
    private var defaultTemplatePicker: some View {
        let userTemplates = model.settings.summaryTemplates
        return Picker(selection: defaultTemplateBinding) {
            ForEach(SummaryTemplate.builtIns) { Text($0.displayName).tag($0.id) }
            if !userTemplates.isEmpty {
                Divider()
                ForEach(userTemplates) { Text($0.displayName).tag($0.id) }
            }
        } label: {
            Text("Default template")
            Text("Used for new summaries. The template menu in the Summary tab picks another for one conversation.")
        }
    }

    /// `defaultSummaryTemplateID`, General when this Mac does not know the saved id (a template made on the other OS),
    /// so the picker shows what runs (`SummaryTemplate.resolve`).
    private var defaultTemplateBinding: Binding<String> {
        Binding(
            get: {
                let id = model.settings.defaultSummaryTemplateID
                let known = (SummaryTemplate.builtIns + model.settings.summaryTemplates).contains { $0.id == id }
                return known ? id : SummaryTemplate.generalID
            },
            set: { id in model.updateSettings { $0.defaultSummaryTemplateID = id } })
    }

    /// The user's own templates, each with Edit and Delete, and "Add Template"; both open `SummaryTemplateEditor`.
    private var userTemplatesSection: some View {
        Section {
            let templates = model.settings.summaryTemplates
            if templates.isEmpty {
                Text("No templates yet.").foregroundStyle(.secondary)
            }
            ForEach(templates) { template in
                LabeledContent {
                    HStack {
                        Button("Edit") { editingTemplate = template }
                        Button("Delete", role: .destructive) { deleteTemplate(id: template.id) }
                    }
                } label: {
                    Text(template.name).lineLimit(1)
                }
            }
            Button("Add Template") { editingTemplate = SummaryTemplate(name: "", instructions: "") }
                .controlSize(.small)
                .sheet(item: $editingTemplate) { template in
                    SummaryTemplateEditor(template: template, isNew: !model.settings.summaryTemplates.contains {
                        $0.id == template.id
                    }, save: saveTemplate)
                }
        } header: {
            SectionHeader(
                title: "Your templates",
                description: "A template shapes the sections of new summaries. The output format rules always apply.")
                .settingsAnchor("Your templates", model: model)
        }
    }

    /// Replaces the template with the same id, or adds it as a new one.
    private func saveTemplate(_ template: SummaryTemplate) {
        model.updateSettings { settings in
            if let index = settings.summaryTemplates.firstIndex(where: { $0.id == template.id }) {
                settings.summaryTemplates[index] = template
            } else {
                settings.summaryTemplates.append(template)
            }
        }
    }

    /// Removes the template; when it was the default, General becomes the default.
    private func deleteTemplate(id: String) {
        model.updateSettings { settings in
            settings.summaryTemplates.removeAll { $0.id == id }
            if settings.defaultSummaryTemplateID == id {
                settings.defaultSummaryTemplateID = SummaryTemplate.generalID
            }
        }
    }

    /// Under a model picker: AI Providers, where the models it offers come from.
    private var providersLink: some View {
        AIProvidersLinkRow(model: model, caption: "Add or change the providers whose models are listed here.")
    }

    /// The Concise and Full options of an `AnswerLength` picker; the summary picker adds Brief before them.
    @ViewBuilder private var lengthOptions: some View {
        Text("Concise").tag(AnswerLength.concise)
        Text("Full").tag(AnswerLength.full)
    }

    /// `summaryLanguage`, one setting for summaries and answers, with the options of the AI pane's language menu.
    private var languagePicker: some View {
        Picker("AI answer language", selection: AILanguageMenu.languageBinding(model)) {
            AILanguageMenu.options(model.settings.summaryLanguage)
        }
        .settingsAnchor("AI answer language", model: model)
    }

    // MARK: - Catch-up

    /// Where "Catch up" runs while recording: a provider outside the app (as `AppModel.catchUpProvider` resolves it),
    /// its model, and whether each catch-up reads the recording from the start.
    private var catchUpSection: some View {
        let external = catchUpProviders
        let picked = external.first { $0.id == model.settings.catchUpProviderID }
        return Section {
            Picker(selection: catchUpProviderBinding(external)) {
                if let automatic = model.automaticCatchUpProvider {
                    let label = String(localized: "Automatic (\(automatic.name))")
                    Text(automatic.leavesMac ? String(localized: "\(label) (leaves this Mac)") : label).tag("")
                } else {
                    Text("Automatic").tag("")
                }
                ForEach(external) { provider in
                    Text(provider.leavesMac ? String(localized: "\(provider.name) (leaves this Mac)") : provider.name)
                        .tag(provider.id)
                }
            } label: {
                Text("Catch-up provider")
                Text("Also answers the Chat tab while recording.")
            }
            .disabled(external.isEmpty)
            .settingsAnchor("Catch-up provider", model: model)
            if let picked {
                Picker("Catch-up model", selection: catchUpModelBinding) {
                    Text("Automatic").tag("")
                    ForEach(catchUpModels(picked), id: \.self) { id in Text(id).tag(id) }
                }
                .settingsAnchor("Catch-up model", model: model)
                if picked.kind == .cloud, let config = model.providerConfigs.first(where: { $0.id == picked.id }) {
                    LabeledContent(picked.name) { APIKeyStatus(config: config, model: model) }
                }
            } else {
                // Automatic runs the Summary model: shown, not picked, so the row (and its search entry) is always here.
                LabeledContent {
                    Text(automaticCatchUpModelLabel)
                } label: {
                    Text("Catch-up model")
                    Text("The Summary model. Pick a provider above to choose another.")
                }
                .settingsAnchor("Catch-up model", model: model)
            }
            providersLink
            // As the AI pane's data notes, for the provider a catch-up runs on.
            if let note = model.catchUpProvider?.leavesMacNote {
                Label(note, systemImage: "info.circle")
                    .foregroundStyle(.secondary)
            }
            if let note = model.catchUpProvider?.containmentNote {
                Label(note, systemImage: "exclamationmark.shield")
                    .foregroundStyle(.secondary)
            }
            if external.isEmpty {
                Text("Catch up needs an AI provider outside the app: a cloud API, a local server or a command-line tool. Add one in Settings › AI Providers.")
                    .foregroundStyle(.secondary)
            }
            Picker(selection: model.setting(\.catchUpLength)) {
                lengthOptions
            } label: {
                Text("Catch-up length")
                Text("Also for answers in the Chat tab while recording. Concise: a few short bullets.")
            }
            .settingsAnchor("Catch-up length", model: model)
            Toggle(isOn: model.setting(\.catchUpFromStart)) {
                Text("Re-summarize from the start each time")
                Text("Off: each catch-up adds what was said since the previous one. On: each one reads the whole recording again.")
            }
            .settingsAnchor("Re-summarize from the start each time", model: model)
            Label("In-app models are not offered: the live transcript holds the model during a recording.",
                  systemImage: "info.circle")
                .foregroundStyle(.secondary)
        } header: {
            SectionHeader(title: "Catch-up", description: "Quick summaries of the meeting so far, asked for while recording.")
                .settingsAnchor("Catch-up", model: model)
        }
    }

    /// The usable providers outside the app, as `AppModel.catchUpProvider` filters them.
    private var catchUpProviders: [AppModel.AIProvider] {
        model.aiProviders.filter { $0.kind != .inApp && $0.unavailableReason == nil }
    }

    /// The picked provider, "Automatic" when it is not usable now (as `catchUpProvider` then runs); picking one
    /// clears the model picked for the previous one.
    private func catchUpProviderBinding(_ external: [AppModel.AIProvider]) -> Binding<String> {
        Binding(
            get: {
                let id = model.settings.catchUpProviderID
                return external.contains { $0.id == id } ? id : ""
            },
            set: { id in
                model.updateSettings {
                    $0.catchUpProviderID = id
                    $0.catchUpModel = ""
                }
            })
    }

    /// What an Automatic catch-up runs with: "Automatic (model)", or "Automatic" with no provider or a CLI's own default.
    private var automaticCatchUpModelLabel: String {
        guard let provider = model.catchUpProvider else { return String(localized: "Automatic") }
        let id = model.catchUpModel(for: provider)
        return id.isEmpty ? String(localized: "Automatic") : String(localized: "Automatic (\(id))")
    }

    private var catchUpModelBinding: Binding<String> {
        Binding(
            get: { model.settings.catchUpModel.trimmingCharacters(in: .whitespacesAndNewlines) },
            set: { id in model.updateSettings { $0.catchUpModel = id } })
    }

    /// `provider`'s models without a CLI's own default ("Automatic" covers it), then the saved pick when it is no
    /// longer listed, so the picker shows what runs.
    private func catchUpModels(_ provider: AppModel.AIProvider) -> [String] {
        var ids = provider.models.filter { !$0.isEmpty }
        let saved = model.settings.catchUpModel.trimmingCharacters(in: .whitespacesAndNewlines)
        if !saved.isEmpty && !ids.contains(saved) { ids.append(saved) }
        return ids
    }
}

/// A user summary template's name and instructions, on solid inputs; Save is off while either is empty.
private struct SummaryTemplateEditor: View {
    let save: (SummaryTemplate) -> Void
    /// Fixed when the sheet opens, so the title does not change while it closes after saving a new template.
    @State private var isNew: Bool
    @State private var draft: SummaryTemplate
    @Environment(\.dismiss) private var dismiss

    init(template: SummaryTemplate, isNew: Bool, save: @escaping (SummaryTemplate) -> Void) {
        self.save = save
        _isNew = State(initialValue: isNew)
        _draft = State(initialValue: template)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(isNew ? "New Template" : "Edit Template").font(.title3.weight(.semibold))
            Text("Name")
            TextField("Name", text: $draft.name, prompt: Text("Weekly review"))
                .textFieldStyle(.plain)
                .labelsHidden()
                .padding(.horizontal, 8)
                .padding(.vertical, 6)
                .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Palette.inputSurface))
            Text("Instructions")
            Text("The sections the summary has and what goes in each.")
                .font(.caption)
                .foregroundStyle(.secondary)
            TextEditor(text: $draft.instructions)
                .font(.body)
                .scrollContentBackground(.hidden)
                .padding(6)
                .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Palette.inputSurface))
            HStack {
                Spacer()
                Button("Cancel") { dismiss() }
                    .keyboardShortcut(.cancelAction)
                Button("Save") {
                    draft.name = trimmed(draft.name)
                    draft.instructions = trimmed(draft.instructions)
                    save(draft)
                    dismiss()
                }
                .keyboardShortcut(.defaultAction)
                .disabled(trimmed(draft.name).isEmpty || trimmed(draft.instructions).isEmpty)
            }
        }
        .padding(20)
        .frame(width: 480, height: 420)
        .buttonBorderShape(.capsule)
    }

    private func trimmed(_ text: String) -> String {
        text.trimmingCharacters(in: .whitespacesAndNewlines)
    }
}

/// A saved prompt's name and text, on solid inputs; Save is off while either is empty.
private struct SavedPromptEditor: View {
    let save: (SavedPrompt) -> Void
    /// Fixed when the sheet opens, so the title does not change while it closes after saving a new prompt.
    @State private var isNew: Bool
    @State private var draft: SavedPrompt
    @Environment(\.dismiss) private var dismiss

    init(prompt: SavedPrompt, isNew: Bool, save: @escaping (SavedPrompt) -> Void) {
        self.save = save
        _isNew = State(initialValue: isNew)
        _draft = State(initialValue: prompt)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(isNew ? "New Prompt" : "Edit Prompt").font(.title3.weight(.semibold))
            Text("Name")
            TextField("Name", text: $draft.name)
                .textFieldStyle(.plain)
                .labelsHidden()
                .padding(.horizontal, 8)
                .padding(.vertical, 6)
                .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Palette.inputSurface))
            Text("Prompt")
            TextEditor(text: $draft.prompt)
                .font(.body)
                .scrollContentBackground(.hidden)
                .padding(6)
                .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Palette.inputSurface))
            HStack {
                Spacer()
                Button("Cancel") { dismiss() }
                    .keyboardShortcut(.cancelAction)
                Button("Save") {
                    draft.name = trimmed(draft.name)
                    draft.prompt = trimmed(draft.prompt)
                    save(draft)
                    dismiss()
                }
                .keyboardShortcut(.defaultAction)
                .disabled(trimmed(draft.name).isEmpty || trimmed(draft.prompt).isEmpty)
            }
        }
        .padding(20)
        .frame(width: 480, height: 360)
        .buttonBorderShape(.capsule)
    }

    private func trimmed(_ text: String) -> String {
        text.trimmingCharacters(in: .whitespacesAndNewlines)
    }
}

/// One AI feature's custom system prompt (`CustomPrompt`): the switch, a preview of its first line, "Edit…" (opens
/// `CustomPromptEditor`), then the warning, where the data arrives, the output formats and the settings that stop
/// applying. `dataTags` is a localized sentence with the literal tags as arguments, shown verbatim (no Markdown).
struct CustomPromptSection<AnchoredHeader: View>: View {
    @Binding var prompt: CustomPrompt
    let title: LocalizedStringKey
    let description: LocalizedStringKey
    let warning: LocalizedStringKey
    let dataTags: String
    let note: LocalizedStringKey
    /// The header with its `settingsAnchor`, added by the caller: the key is its page's, and the header is a row of
    /// its own.
    let anchor: (SectionHeader) -> AnchoredHeader
    /// EchoDiar's own prompt for the feature, built from the current settings.
    let starter: () -> String

    /// On the Edit button, not a row of a list: this section is shown twice on the Catch-up tab.
    @State private var editing = false

    var body: some View {
        Section {
            Toggle("Use my own prompt", isOn: $prompt.isOn)
            LabeledContent {
                Button("Edit…") { editing = true }
                    .sheet(isPresented: $editing) {
                        CustomPromptEditor(title: title, text: prompt.text, starter: starter) { prompt.text = $0 }
                    }
            } label: {
                if let firstLine {
                    Text(verbatim: firstLine).lineLimit(1).truncationMode(.tail)
                } else {
                    Text("Empty: EchoDiar's prompt is used.").foregroundStyle(.secondary)
                }
            }
            Label(warning, systemImage: "exclamationmark.triangle")
                .foregroundStyle(.secondary)
            Text(verbatim: dataTags)
                .foregroundStyle(.secondary)
            Text(verbatim: formats)
                .foregroundStyle(.secondary)
            Text(note)
                .foregroundStyle(.secondary)
        } header: {
            anchor(SectionHeader(title: title, description: description))
        }
    }

    /// The first non-blank line of the prompt; nil when it is blank.
    private var firstLine: String? {
        prompt.text.split(whereSeparator: \.isNewline)
            .map { $0.trimmingCharacters(in: .whitespaces) }
            .first { !$0.isEmpty }
    }

    /// One sentence for every feature, with the formats as untranslated arguments.
    private var formats: String {
        let checklist = "- [ ] owner - task - due date"
        let timestamp = "[mm:ss]"
        let citation = "[n mm:ss]"
        return String(localized: "The action-item checklist (\(checklist)), clickable \(timestamp) timestamps and \(citation) citations work only if your prompt asks for those formats.")
    }
}

/// A custom prompt's text in a monospaced editor, with EchoDiar's own prompt as a starting point; Save is off while
/// the text is longer than `CustomPrompt.maxBytes`. Saved as typed (`CustomPrompt.active` trims it).
struct CustomPromptEditor: View {
    let title: LocalizedStringKey
    let starter: () -> String
    let save: (String) -> Void
    @State private var text: String
    @Environment(\.dismiss) private var dismiss

    init(title: LocalizedStringKey, text: String, starter: @escaping () -> String, save: @escaping (String) -> Void) {
        self.title = title
        self.starter = starter
        self.save = save
        _text = State(initialValue: text)
    }

    var body: some View {
        let bytes = text.utf8.count
        let tooLong = bytes > CustomPrompt.maxBytes
        VStack(alignment: .leading, spacing: 12) {
            Text(title).font(.title3.weight(.semibold))
            TextEditor(text: $text)
                .font(.body.monospaced())
                .scrollContentBackground(.hidden)
                // No trailing padding, so the scroll bar stays on the box's right edge (contentMargins does not inset
                // a macOS TextEditor's text).
                .padding([.leading, .vertical], 6)
                .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Palette.inputSurface))
            if tooLong {
                Text("Too long: \(bytes) of \(CustomPrompt.maxBytes) bytes. EchoDiar's limit keeps room for the meeting in small models.")
                    .font(.caption)
                    .foregroundStyle(.red)
            }
            HStack {
                Button("Start from EchoDiar's prompt") { text = PromptBuilder.editorText(starter()) }
                Spacer()
                Button("Cancel") { dismiss() }
                    .keyboardShortcut(.cancelAction)
                Button("Save") {
                    save(text)
                    dismiss()
                }
                .keyboardShortcut(.defaultAction)
                .disabled(tooLong)
            }
        }
        .padding(20)
        .frame(width: 600, height: 480)
        .buttonBorderShape(.capsule)
        // The sheet hangs off the Edit button in a Form row's trailing content, whose environment aligns text trailing.
        .multilineTextAlignment(.leading)
    }
}

/// `purpose`'s default model as a Form row, with the choices of the AI pane's model menu (`AIModelMenu`) that can run
/// now: the in-app models first, then each provider's listed models. For `.organize`, "None" comes first and is shown
/// while no usable provider is picked (organizing never falls back to another provider).
struct AIModelPicker: View {
    let model: AppModel
    let purpose: AppModel.AIPurpose
    let title: LocalizedStringKey
    let caption: LocalizedStringKey

    /// A provider and one of its models ("" = a CLI's own default).
    struct Choice: Hashable {
        let providerID: String
        let model: String
    }

    /// A menu section: the in-app models (id "") or one provider's.
    struct ChoiceSection {
        let id: String
        let title: String
        let items: [(choice: Choice, title: String)]
    }

    var body: some View {
        LabeledContent {
            if let current = current ?? (purpose == .organize ? Self.none : nil) {
                Picker(title, selection: binding(current)) {
                    if purpose == .organize { Text("None").tag(Self.none) }
                    ForEach(groups(current), id: \.id) { group in
                        Section(group.title) {
                            ForEach(group.items, id: \.choice) { item in Text(item.title).tag(item.choice) }
                        }
                    }
                }
                .labelsHidden()
                .fixedSize()
            } else {
                Text("No AI model").foregroundStyle(.secondary)
            }
        } label: {
            Text(title)
            Text(caption)
        }
    }

    /// The `.organize` menu's "None": no provider has an empty id.
    static let none = Choice(providerID: "", model: "")

    /// What `purpose` runs with now; nil when no provider can run (for `.organize`, when none is picked or it cannot run).
    private var current: Choice? {
        model.currentAIProvider(for: purpose).map {
            Choice(providerID: $0.id, model: model.aiModel(for: $0, purpose: purpose))
        }
    }

    private func binding(_ current: Choice) -> Binding<Choice> {
        Binding(get: { current }, set: { choice in
            if choice == Self.none {
                model.updateSettings {
                    $0.organizeAIProviderID = nil
                    $0.organizeAIModel = nil
                }
                return
            }
            guard let provider = model.aiProviders.first(where: { $0.id == choice.providerID }) else { return }
            model.setAIModel(choice.model, of: provider, purpose: purpose)
        })
    }

    /// The usable providers in the menu's order, each with its models; `current` is added to its provider when it is
    /// not listed (a host without a model yet), so the picker always shows what runs.
    func groups(_ current: Choice) -> [ChoiceSection] {
        let usable = model.aiProviders.filter { $0.unavailableReason == nil }
        let inApp = usable.filter { $0.kind == .inApp }
        let hosts = usable.filter { $0.kind != .inApp && !$0.leavesMac } + usable.filter(\.leavesMac)
        var groups: [ChoiceSection] = []
        if !inApp.isEmpty {
            groups.append(ChoiceSection(id: "", title: String(localized: "On this Mac"), items: inApp.map {
                (Choice(providerID: $0.id, model: $0.id == current.providerID ? current.model : $0.defaultModel), $0.name)
            }))
        }
        for provider in hosts {
            var ids = provider.models
            if current.providerID == provider.id && !ids.contains(current.model) { ids.append(current.model) }
            guard !ids.isEmpty else { continue }
            let title = provider.leavesMac ? String(localized: "\(provider.name) (leaves this Mac)") : provider.name
            groups.append(ChoiceSection(id: provider.id, title: title, items: ids.map {
                (Choice(providerID: provider.id, model: $0), $0.isEmpty ? String(localized: "Default") : $0)
            }))
        }
        return groups
    }
}
