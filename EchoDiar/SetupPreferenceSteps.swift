import EchoAI
import EchoCore
import SwiftUI

/// The settings of the preference steps: each step edits `draft`, and Continue writes the fields it changed.
extension SetupWizardModel {
    /// A setting a preference step edits, with its Settings label (Done lists what was changed).
    struct PreferenceField {
        let label: LocalizedStringResource
        let differs: (AppSettings, AppSettings) -> Bool
        let copy: (inout AppSettings, AppSettings) -> Void

        init<Value: Equatable>(_ label: LocalizedStringResource, _ path: WritableKeyPath<AppSettings, Value>) {
            self.label = label
            differs = { $0[keyPath: path] != $1[keyPath: path] }
            copy = { $0[keyPath: path] = $1[keyPath: path] }
        }
    }

    /// The Organize model is not here: "Tags and folders" writes it through `AppModel.setAIModel`, but it counts for
    /// Done. `calendar` is a whole configuration, of which the step writes the mode only.
    static func preferenceFields(_ step: SetupStep) -> [PreferenceField] {
        switch step {
        case .language:
            [.init("Default language", \.defaultLanguage), .init("AI answer language", \.summaryLanguage),
             .init("Transcribe automatically", \.autoTranscribe)]
        case .recording:
            [.init("Microphone", \.micDeviceUID), .init("Detect meetings", \.meetingDetection),
             .init("Show floating indicator while recording", \.showPill),
             .init("When the microphone disconnects", \.routeChangeBehavior)]
        case .calendar:
            [.init("When a meeting starts", \.calendar.mode)]
        case .summariesChat:
            [.init("Summary length", \.summaryLength), .init("Default template", \.defaultSummaryTemplateID),
             .init("Answer length", \.chatLength)]
        case .tagsFolders:
            [.init("Name meetings after transcription", \.organizeNamesMeetings),
             .init("Add the date to the title", \.organizeTitleDate),
             .init("Tag meetings after transcription", \.organizeTagsMeetings),
             .init("Put meetings in a folder after transcription", \.organizeFilesMeetings),
             .init("Organize model", \.organizeAIProviderID), .init("Organize model", \.organizeAIModel)]
        case .welcome, .consent, .microphone, .systemAudio, .aiChoices, .cloudProviders, .builtInModels, .done:
            []
        }
    }

    /// "Transcribe automatically" turned off here also stops the live transcript the settings, or the AI answer not
    /// written yet, turn on (`AppModel.startRecordingTranscriber`).
    var stopsLiveTranscript: Bool {
        guard draftStart.autoTranscribe, !draft.autoTranscribe else { return false }
        return [.local, .cloud].contains(baseline[.liveTranscript].mode)
    }
}

// MARK: - Steps

struct LanguageStep: View {
    @Bindable var wizard: SetupWizardModel

    var body: some View {
        PreferenceStep {
            wizard.app.openSettings(tab: .transcription, subTab: nil, highlight: "Default language")
        } content: {
            SettingRow(
                label: "Default language",
                help: Text("The language people speak in your meetings. Auto detects it, but picking one is more accurate.")
            ) {
                LanguagePicker(title: "Default language", selection: $wizard.draft.defaultLanguage, model: wizard.app)
            }
            SettingRow(label: "AI answer language", help: Text("The language of summaries and chat answers.")) {
                Picker("AI answer language", selection: $wizard.draft.summaryLanguage) {
                    AILanguageMenu.options(wizard.draft.summaryLanguage)
                }
            }
            SettingRow(
                label: "Transcribe automatically",
                help: Text("Starts the transcript as soon as a recording stops. Off: you start it yourself."),
                note: wizard.stopsLiveTranscript ? Text("This also turns off the live transcript.") : nil
            ) {
                Toggle("Transcribe automatically", isOn: $wizard.draft.autoTranscribe)
                    .toggleStyle(.switch)
                    .controlSize(.mini)
            }
        }
    }
}

struct RecordingStep: View {
    @Bindable var wizard: SetupWizardModel
    @State private var microphones: [InputDevice] = []

    var body: some View {
        PreferenceStep {
            wizard.app.openSettings(tab: .recording, subTab: "microphone", highlight: "Microphone")
        } content: {
            SettingRow(label: "Microphone", help: Text("The microphone that records your voice.")) {
                // As Settings: the saved device stays listed while it is unplugged.
                Picker("Microphone", selection: $wizard.draft.micDeviceUID) {
                    Text("System default").tag(String?.none)
                    ForEach(microphones) { Text($0.name).tag(String?.some($0.id)) }
                    if let uid = wizard.draft.micDeviceUID, !microphones.contains(where: { $0.id == uid }) {
                        Text("Unavailable device").tag(String?.some(uid))
                    }
                }
            }
            SettingRow(label: "Detect meetings", help: Text("Offers to record when a meeting app starts using the microphone.")) {
                Toggle("Detect meetings", isOn: $wizard.draft.meetingDetection)
                    .toggleStyle(.switch)
                    .controlSize(.mini)
            }
            SettingRow(label: "Show floating indicator while recording", help: Text("Meeting prompts show either way.")) {
                Toggle("Show floating indicator while recording", isOn: $wizard.draft.showPill)
                    .toggleStyle(.switch)
                    .controlSize(.mini)
            }
            SettingRow(label: "When the microphone disconnects", help: routeChangeHelp) {
                Picker("When the microphone disconnects", selection: $wizard.draft.routeChangeBehavior) {
                    Text("Ask to stop").tag(RouteChangeBehavior.ask)
                    Text("Keep recording").tag(RouteChangeBehavior.continue)
                    Text("Stop recording").tag(RouteChangeBehavior.stop)
                }
            }
        }
        .task {
            for await _ in InputDevice.changes() {
                microphones = await Task.detached(priority: .utility) { InputDevice.all() }.value
            }
        }
    }

    private var routeChangeHelp: Text {
        switch wizard.draft.routeChangeBehavior {
        case .ask: Text("Recording continues with the default input until then.")
        case .continue: Text("Recording switches to the default input.")
        case .stop: Text("Recording stops at once.")
        }
    }
}

struct CalendarStep: View {
    @Bindable var wizard: SetupWizardModel

    var body: some View {
        PreferenceStep {
            wizard.app.openSettings(tab: .calendar, subTab: nil, highlight: "When a meeting starts")
        } content: {
            VStack(alignment: .leading, spacing: 8) {
                Text("EchoDiar reads your calendar on this computer to know when meetings start. Nothing is uploaded.")
                    .fixedSize(horizontal: false, vertical: true)
                access
            }
            .modifier(SetupCard(label: Text(SetupStep.calendar.title)))
            SettingRow(label: "When a meeting starts", help: Text("What EchoDiar does when a calendar meeting starts."),
                       note: modeNote) {
                Picker("When a meeting starts", selection: $wizard.draft.calendar.mode) {
                    Text("Off").tag(CalendarScheduler.Mode.off)
                    Text("Ask").tag(CalendarScheduler.Mode.ask)
                    Text("Wait for the call").tag(CalendarScheduler.Mode.waitForCall)
                    Text("Record at start").tag(CalendarScheduler.Mode.recordAtStart)
                }
            }
        }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            // Back from System Settings.
            wizard.app.refreshCalendarAccess()
        }
    }

    /// The access states of the Calendar settings page; asking runs in the background.
    @ViewBuilder private var access: some View {
        switch wizard.app.calendarStatus {
        case .fullAccess:
            Label {
                Text("Calendar access is on.")
            } icon: {
                Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
            }
        case .notDetermined:
            Text("EchoDiar has no calendar access yet.")
                .foregroundStyle(.secondary)
            Button("Grant Access") { wizard.app.requestCalendarAccess() }
        default:
            Text("Calendar access is off. Turn on EchoDiar in Privacy & Security › Calendars.")
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            Button("Open Privacy Settings") { PrivacySettings.openCalendars() }
        }
    }

    private var modeNote: Text? {
        guard wizard.draft.calendar.mode == .waitForCall, !wizard.app.settings.meetingDetection else { return nil }
        return Text("Detect meetings is off, so EchoDiar asks instead.")
    }
}

struct SummariesChatStep: View {
    @Bindable var wizard: SetupWizardModel

    /// As Settings: the summary pickers do not apply while the custom summary prompt is on.
    private var customSummaryPromptActive: Bool { wizard.app.settings.customPrompts.summary.active != nil }

    var body: some View {
        PreferenceStep {
            wizard.app.openSettings(tab: .aiSettings, subTab: "summary", highlight: "Summary length")
        } content: {
            SettingRow(
                label: "Summary length",
                help: Text("Brief: only the conclusions and action items. Concise: the main points, with every decision and action item.")
            ) {
                Picker("Summary length", selection: $wizard.draft.summaryLength) {
                    Text("Brief").tag(AnswerLength.brief)
                    Text("Concise").tag(AnswerLength.concise)
                    Text("Full").tag(AnswerLength.full)
                }
            }
            .disabled(customSummaryPromptActive)
            SettingRow(
                label: "Default template",
                help: Text("Used for new summaries. The template menu in the Summary tab picks another for one conversation.")
            ) {
                Picker("Default template", selection: template) {
                    ForEach(SummaryTemplate.builtIns) { Text($0.displayName).tag($0.id) }
                    let userTemplates = wizard.app.settings.summaryTemplates
                    if !userTemplates.isEmpty {
                        Divider()
                        ForEach(userTemplates) { Text($0.displayName).tag($0.id) }
                    }
                }
            }
            .disabled(customSummaryPromptActive)
            SettingRow(label: "Answer length", help: Text("Concise: one to three sentences or a few short bullets.")) {
                Picker("Answer length", selection: $wizard.draft.chatLength) {
                    Text("Concise").tag(AnswerLength.concise)
                    Text("Full").tag(AnswerLength.full)
                }
            }
        }
    }

    /// The template that runs, General for an id this Mac does not know; untouched, the saved id stays.
    private var template: Binding<String> {
        Binding(
            get: {
                SummaryTemplate.resolve(
                    id: wizard.draft.defaultSummaryTemplateID, userTemplates: wizard.app.settings.summaryTemplates).id
            },
            set: { wizard.draft.defaultSummaryTemplateID = $0 })
    }
}

struct TagsFoldersStep: View {
    @Bindable var wizard: SetupWizardModel
    /// The suggested tags clicked; they stay checked while and after they are made.
    @State private var adding: Set<String> = []
    @State private var tagError: String?
    @State private var editor: Editor?

    private enum Editor: String, Identifiable {
        case tag, folder
        var id: Self { self }
    }

    private static let suggestedTags: [LocalizedStringResource] = [
        "Work", "Personal", "1:1", "Team", "Customer", "Interview",
    ]

    private var organizes: Bool {
        wizard.draft.organizeNamesMeetings || wizard.draft.organizeTagsMeetings || wizard.draft.organizeFilesMeetings
    }

    var body: some View {
        PreferenceStep {
            wizard.app.openSettings(tab: .organize, subTab: "tags", highlight: "Tags")
        } content: {
            Text("Tags and folders keep your meetings organized. You can add more anytime.")
                .fixedSize(horizontal: false, vertical: true)
            VStack(alignment: .leading, spacing: 8) {
                Text("Suggested tags").font(.headline)
                LazyVGrid(columns: [GridItem(.adaptive(minimum: 110), alignment: .leading)], alignment: .leading) {
                    ForEach(Self.suggestedTags.map { String(localized: $0) }, id: \.self, content: chip)
                }
                if let tagError {
                    Text(verbatim: tagError)
                        .font(.caption)
                        .foregroundStyle(.red)
                }
                HStack {
                    Button("Add a tag") { editor = .tag }
                    Button("Add a folder") { editor = .folder }
                }
            }
            .modifier(SetupCard(label: Text(SetupStep.tagsFolders.title)))
            organizeCard
        }
        .sheet(item: $editor) { editor in
            switch editor {
            case .tag: tagEditor
            case .folder: folderEditor
            }
        }
    }

    /// A suggested tag: made at once when clicked, checked when a tag has its name (ignoring case).
    private func chip(_ name: String) -> some View {
        let added = adding.contains(name) || wizard.app.organize.tags.tag(named: name) != nil
        return Button { add(name) } label: {
            Label(name, systemImage: added ? "checkmark" : "plus")
                .lineLimit(1)
        }
        .disabled(added)
    }

    private func add(_ name: String) {
        guard adding.insert(name).inserted else { return }
        tagError = nil
        Task {
            if await wizard.app.createTag(name: name) == nil {
                adding.remove(name)
                tagError = String(localized: "Could not add the tag.")
            } else {
                wizard.addedNames.append(name)
            }
        }
    }

    /// Settings' Add Tag sheet; a name taken (ignoring case) is refused there.
    private var tagEditor: OrganizeTextEditor {
        OrganizeTextEditor(title: "Add Tag", name: "", description: "",
                           descriptionCaption: "Used by AI to choose this tag.",
                           nameIsValid: OrganizeSettingsView.validTagName) { name, description in
            if wizard.app.organize.tags.tag(named: name) != nil { return OrganizeSettingsView.duplicateTag }
            guard await wizard.app.createTag(name: name, description: description) != nil else {
                return String(localized: "Could not add the tag.")
            }
            wizard.addedNames.append(name)
            return nil
        }
    }

    /// Settings' Add Folder sheet, at the top level.
    private var folderEditor: OrganizeTextEditor {
        OrganizeTextEditor(
            title: "Add Folder", name: "", nameIsValid: OrganizeSettingsView.validFolderName
        ) { name, _ in
            guard await wizard.app.createFolder(name: name) != nil else {
                return String(localized: "A folder with this name already exists here.")
            }
            wizard.addedNames.append(name)
            return nil
        }
    }

    /// The organize switches of Settings, written on Continue; turned on, they need a model picked here.
    private var organizeCard: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Let AI organize new meetings").font(.headline)
            Text("Off by default. When on, each new meeting is sent once to the provider you pick; a cloud provider uses tokens.")
                .font(.callout)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            organizeSwitch("Name meetings after transcription", \.organizeNamesMeetings)
            organizeSwitch("Add the date to the title", \.organizeTitleDate)
                .padding(.leading, TitleChevronDisclosureStyle.indent)
                .disabled(!wizard.draft.organizeNamesMeetings)
            organizeSwitch("Tag meetings after transcription", \.organizeTagsMeetings)
            organizeSwitch("Put meetings in a folder after transcription", \.organizeFilesMeetings)
            if organizes {
                HStack {
                    Text("Organize model")
                    Spacer(minLength: 12)
                    organizeModelPicker
                }
                if wizard.organizeProvider == nil {
                    Text("Choose a model to organize meetings with AI.")
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                if wizard.organizeBlocked {
                    Text("Without a model, these switches are not saved.")
                        .foregroundStyle(.orange)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
        }
        .modifier(SetupCard(label: Text("Let AI organize new meetings")))
    }

    private func organizeSwitch(_ label: LocalizedStringKey, _ path: WritableKeyPath<AppSettings, Bool>) -> some View {
        HStack {
            Text(label)
            Spacer(minLength: 12)
            Toggle(label, isOn: $wizard.draft[dynamicMember: path])
                .toggleStyle(.switch)
                .controlSize(.mini)
                .labelsHidden()
        }
    }

    /// The choices of Settings' Organize model picker, None first; a provider that cannot run shows as None.
    private var organizeModelPicker: some View {
        let current = wizard.organizeProvider == nil ? AIModelPicker.none : wizard.organizeDraft
        // Only for its menu: the picker of Settings writes each pick at once, this one on Continue.
        let source = AIModelPicker(
            model: wizard.app, purpose: .organize, title: "Organize model",
            caption: "Used to name, tag and file meetings. With None, meetings are not organized with AI.")
        return Picker("Organize model", selection: Binding(get: { current }, set: { wizard.organizeDraft = $0 })) {
            Text("None").tag(AIModelPicker.none)
            ForEach(source.groups(current), id: \.id) { group in
                Section(group.title) {
                    ForEach(group.items, id: \.choice) { item in Text(item.title).tag(item.choice) }
                }
            }
        }
        .labelsHidden()
        .fixedSize()
    }
}

// MARK: - Layout

/// A preference step's card content: its settings in a scroll view, then "More in Settings".
private struct PreferenceStep<Content: View>: View {
    let more: () -> Void
    @ViewBuilder let content: Content

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 10) {
                content
                Button("More in Settings", action: more)
                    .controlSize(.small)
            }
        }
    }
}

/// A setting as a Settings row: its label with the control on the right, its help text and a note under them.
private struct SettingRow<Control: View>: View {
    let label: LocalizedStringKey
    let help: Text
    var note: Text?
    @ViewBuilder let control: Control

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(label)
                Spacer(minLength: 12)
                control
                    .labelsHidden()
                    .fixedSize()
            }
            help
                .font(.callout)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            if let note {
                note
                    .font(.callout)
                    .foregroundStyle(.orange)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
        .modifier(SetupCard(label: Text(label)))
    }
}
