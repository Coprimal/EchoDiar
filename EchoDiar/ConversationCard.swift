import AppKit
import EchoAI
import EchoCore
import EchoTranscribe
import SwiftUI
import UniformTypeIdentifiers

/// One conversation of the library's sidebar, as a compact row: source app icon, title on one line (double-click to
/// rename), then "date time · duration · size" and status on one smaller line (the size tinted by how large it is), a
/// video badge on the icon for a screen recording, then a row with the
/// transcription progress or its action. The actions are in the context menu and the detail. A click elsewhere opens
/// the conversation with Summary in its AI panel; selected adds an accent fill and stroke. ⌘-click and ⇧-click select
/// cards instead of opening. The meeting's tags show as badges under the details.
struct ConversationCard: View {
    let conversation: Conversation
    let model: AppModel
    var selected = false
    /// ⌘-click toggles the card, ⇧-click (`extend`) adds the span from the anchor.
    var select: ((_ extend: Bool) -> Void)? = nil
    /// "New Tag…" and "New Folder…" of the context menu: the list asks for the name.
    var prompt: (OrganizePrompt) -> Void = { _ in }
    /// The meetings a drag of the card carries, read when the drag starts; this card alone by default.
    var dragIDs: (() -> [UUID])? = nil
    @State private var editing = false
    @State private var draft = ""
    @FocusState private var titleFocused: Bool
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        let activity = CardActivity(conversation: conversation, model: model)
        HStack(spacing: 12) {
            AppIcon(bundleID: conversation.sourceBundleID)
                // An overlay, so the badge never moves the row; display only, the card takes the click.
                .overlay(alignment: .bottomTrailing) {
                    if let activity {
                        ActivityBadge(
                            activity: activity,
                            blinks: activity != .queued && !reduceMotion && model.mainWindowVisible)
                            .offset(x: 4, y: 4)
                            .allowsHitTesting(false)
                    } else if conversation.hasVideo {
                        VideoBadge(selected: selected)
                            .offset(x: 4, y: 4)
                            .allowsHitTesting(false)
                    }
                }
            VStack(alignment: .leading, spacing: 2) {
                title
                details
                tagLine
                TranscriptionFailureReason(conversation: conversation, model: model, lines: 1)
                // The status has its own row under the title and details, from the same leading edge; often empty.
                HStack(spacing: 12) {
                    TranscriptionStatus(conversation: conversation, model: model)
                    if let job = CardActivity.aiJob(conversation.id, model) { AIJobLabel(activity: job) }
                    Spacer(minLength: 0)
                }
            }
        }
        .padding(.horizontal, 8)
        .padding(.vertical, 6)
        // The fill sits under the content, on the surface; the stroke on top.
        .background {
            if selected { Self.shape.fill(Color.accentColor.opacity(0.18)) }
        }
        .modifier(GlassCard(cornerRadius: 12, raised: true, fill: Palette.raisedSurface))
        .overlay {
            if selected { Self.shape.strokeBorder(Color.accentColor, lineWidth: 1.5).allowsHitTesting(false) }
        }
        // Buttons take their own clicks; the title's double click is handled before this.
        .contentShape(Rectangle())
        .onTapGesture(perform: open)
        // Before the title's taps: the modifiers are read when the click happens.
        .highPriorityGesture(TapGesture().modifiers(.command).onEnded { select?(false) },
                             including: select == nil ? .subviews : .all)
        .highPriorityGesture(TapGesture().modifiers(.shift).onEnded { select?(true) },
                             including: select == nil ? .subviews : .all)
        // Onto a folder row or "No Folder" (`ConversationDrop`).
        .draggable(ConversationIDs(ids: dragIDs?() ?? [conversation.id]))
        .contextMenu {
            Button("Rename", action: beginEditing)
            OrganizeMenuItems(conversations: [conversation], model: model, prompt: prompt)
            Button("Reveal in Finder", action: revealInFinder)
            Menu("Export") {
                Button("Markdown…") { ConversationExporter.exportMarkdown(conversation) }
                Button("PDF…") { ConversationExporter.exportPDF(conversation) }
                    .disabled(!conversation.hasTranscript)
                Button("Subtitles (SRT)…") { ConversationExporter.exportSRT(conversation) }
                    .disabled(!conversation.hasTranscript)
            }
            Button("Share…") { ConversationExporter.share(conversation) }
            Divider()
            if model.canStopTranscription(conversation.id) {
                Button("Stop transcription") { model.stopTranscription(conversation.id) }
            }
            DeleteMenuItems(conversation: conversation, model: model)
                .disabled(!DeleteMenuItems.canDelete(conversation, model))
        }
        .onChange(of: editing) {
            if editing { model.renamingConversation = conversation.id } else { endRenamingFlag() }
        }
        // Leaving the page or closing the window mid-rename never turns `editing` off.
        .onDisappear(perform: endRenamingFlag)
    }

    /// The `GlassCard` shape, for the selection.
    private static let shape = RoundedRectangle(cornerRadius: 12, style: .continuous)

    @ViewBuilder private var title: some View {
        if editing {
            TextField("Title", text: $draft)
                .textFieldStyle(.plain)
                .font(Self.titleFont)
                .focused($titleFocused)
                .onAppear { titleFocused = true }
                .onSubmit {
                    editing = false
                    if draft != conversation.title { model.renameConversation(conversation.id, to: draft) }
                }
                .onExitCommand { editing = false }
                // Clicking elsewhere cancels, like Esc; only Return saves.
                .onChange(of: titleFocused) { _, focused in if !focused { editing = false } }
        } else {
            Text(conversation.title)
                .font(Self.titleFont)
                .lineLimit(1)
                .truncationMode(.tail)
                // Side by side, so the first click opens at once instead of waiting out the double click, which then
                // renames the opened conversation.
                .onTapGesture(perform: open)
                .simultaneousGesture(TapGesture(count: 2).onEnded(beginEditing))
                .help(conversation.title)
        }
    }

    /// The title and its rename field, so renaming does not move the row.
    private static let titleFont = Font.callout.weight(.medium)

    /// "date time · duration · size" (no duration while it is 0, no size while unknown), the size tinted by
    /// `sizeStyle`; then the status badge. A screen recording shows as the app icon's video badge.
    private var details: some View {
        HStack(spacing: 6) {
            detailLine.monospacedDigit()
            if let badge = StatusBadge(status: conversation.status) { badge }
            // A failed recording may never have had audio: its badge says so. With a video, only the audio is gone.
            if !conversation.hasAudio && conversation.status != .recording && conversation.status != .failed {
                let text = conversation.hasVideo
                    ? String(localized: "Audio has been removed; the screen recording stays")
                    : String(localized: "Audio has been removed")
                Image(systemName: "speaker.slash")
                    .help(text)
                    .accessibilityLabel(text)
            }
        }
        .font(.caption)
        .foregroundStyle(.secondary)
        .lineLimit(1)
    }

    /// Up to 3 of the meeting's tags, by name, then "+N" for the rest, on one line; nothing without tags.
    @ViewBuilder private var tagLine: some View {
        let tags = model.organize.tags.tags
            .filter { $0.conversationIDs.contains(conversation.id) }
            .sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
        if !tags.isEmpty {
            HStack(spacing: 4) {
                ForEach(Array(tags.prefix(3))) { TagBadge(tag: $0) }
                if tags.count > 3 {
                    Text(verbatim: "+\(tags.count - 3)")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                        .fixedSize()
                }
            }
            .lineLimit(1)
        }
    }

    private var detailText: String {
        let date = conversation.createdAt.formatted(date: .abbreviated, time: .shortened)
        guard conversation.duration > 0 else { return date }
        return "\(date) · \(Self.durationText(conversation.duration))"
    }

    /// `detailText`, then " · size" in its tint: one `Text`, so the line truncates as a whole.
    private var detailLine: Text {
        guard conversation.sizeBytes > 0 else { return Text(detailText) }
        return Text(detailText) + Text(verbatim: " · ")
            + Text(Self.sizeText(conversation.sizeBytes)).foregroundStyle(Self.sizeStyle(conversation.sizeBytes))
    }

    static func sizeText(_ bytes: Int64) -> String {
        ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file)
    }

    /// The tint of a conversation's size, shared by the sidebar cards and the toolbar's details: secondary at the
    /// normal `SizeLevel`, else its colour.
    static func sizeStyle(_ bytes: Int64) -> AnyShapeStyle {
        switch SizeLevel(bytes: bytes) {
        case .normal: AnyShapeStyle(.secondary)
        case .large: AnyShapeStyle(.yellow)
        case .larger: AnyShapeStyle(.orange)
        case .huge: AnyShapeStyle(.red)
        }
    }

    /// m:ss, or h:mm:ss from one hour.
    static func durationText(_ seconds: Double) -> String {
        let pattern: Duration.TimeFormatStyle.Pattern = seconds >= 3_600 ? .hourMinuteSecond : .minuteSecond
        return Duration.seconds(seconds).formatted(.time(pattern: pattern))
    }

    private func beginEditing() {
        draft = conversation.title
        editing = true
    }

    /// Only if it is still this card's: another card's rename may have started since.
    private func endRenamingFlag() {
        if model.renamingConversation == conversation.id { model.renamingConversation = nil }
    }

    /// Not while the title is being edited: clicks in its field must not open the conversation.
    /// Always with Summary in the AI panel (↑/↓ in the list keep the panel's tab).
    private func open() {
        guard !editing else { return }
        model.open(conversation.id)
    }

    private func revealInFinder() {
        NSWorkspace.shared.activateFileViewerSelecting([conversation.folder])
    }

}

/// Delete's choices: the audio only (most of the size, often useless once transcribed), the video (the screen
/// recording, when there is one) or the whole conversation, each asked first unless "Delete conversations without
/// confirmation" is on. In the card's context menu, the conversation's toolbar and Storage's largest conversations;
/// the list page's selection bar uses the bulk `delete`, the transcript's bar the video one.
struct DeleteMenuItems: View {
    let conversation: Conversation
    let model: AppModel

    /// What a delete moves to the Trash.
    enum Part {
        /// The audio files; the transcript, summary and chat stay.
        case audio
        /// The video file; the audio, transcript, summary and chat stay.
        case video
        /// The whole folder.
        case conversation
    }

    /// Not while it is recorded, compressed or transcribed.
    static func canDelete(_ conversation: Conversation, _ model: AppModel) -> Bool {
        conversation.status != .recording && conversation.status != .compressing
            && !model.isTranscribing(conversation.id)
    }

    var body: some View {
        let asks = !model.settings.deleteWithoutConfirmation
        if conversation.hasAudio {
            Button(asks ? "Delete audio only…" : "Delete audio only") { Self.delete(.audio, conversation, model) }
        } else {
            Button("Audio has been removed") {}.disabled(true)
        }
        if conversation.hasVideo {
            Button(asks ? "Delete video…" : "Delete video") { Self.delete(.video, conversation, model) }
        }
        Button(asks ? "Delete conversation…" : "Delete conversation") {
            Self.delete(.conversation, conversation, model)
        }
    }

    /// Whether it was deleted (not cancelled).
    @discardableResult
    static func delete(_ part: Part, _ conversation: Conversation, _ model: AppModel) -> Bool {
        if !model.settings.deleteWithoutConfirmation {
            let alert = NSAlert()
            switch part {
            case .audio:
                alert.messageText = String(localized: "Delete the audio of \"\(conversation.title)\"?")
                alert.informativeText = String(localized: "The audio is moved to the Trash. The transcript, summary and chat stay; playback and re-transcribing are no longer possible.")
            case .video:
                alert.messageText = String(localized: "Delete the video of \"\(conversation.title)\"?")
                alert.informativeText = String(localized: "The screen recording is moved to the Trash. Everything else in the conversation stays.")
            case .conversation:
                alert.messageText = String(localized: "Delete \"\(conversation.title)\"?")
                alert.informativeText = String(localized: "The recording and its files are moved to the Trash.")
            }
            alert.addButton(withTitle: String(localized: "Delete")).hasDestructiveAction = true
            alert.addButton(withTitle: String(localized: "Cancel"))
            guard alert.runModal() == .alertFirstButtonReturn else { return false }
        }
        switch part {
        case .audio: Task { await model.deleteAudio(of: conversation.id) }
        case .video: Task { await model.deleteVideo(of: conversation.id) }
        case .conversation: model.deleteConversation(conversation.id)
        }
        return true
    }

    /// The list page's bulk delete: only the conversations that can be deleted now (and have audio or video, for
    /// those), asked once for all; one is asked by its title. Whether any was deleted (not cancelled, not none).
    @discardableResult
    static func delete(_ part: Part, _ conversations: [Conversation], _ model: AppModel) -> Bool {
        let eligible = conversations.filter { canDelete($0, model) && has(part, $0) }
        if eligible.count <= 1 { return eligible.first.map { delete(part, $0, model) } ?? false }
        if !model.settings.deleteWithoutConfirmation {
            let alert = NSAlert()
            switch part {
            case .audio:
                alert.messageText = String(localized: "Delete the audio of \(eligible.count) conversations?")
                alert.informativeText = String(localized: "The audio is moved to the Trash. The transcript, summary and chat stay; playback and re-transcribing are no longer possible.")
            case .video:
                alert.messageText = String(localized: "Delete the video of \(eligible.count) conversations?")
                alert.informativeText = String(localized: "The screen recordings are moved to the Trash. Everything else in these conversations stays.")
            case .conversation:
                alert.messageText = String(localized: "Delete \(eligible.count) conversations?")
                alert.informativeText = String(localized: "The recordings and their files are moved to the Trash.")
            }
            alert.addButton(withTitle: String(localized: "Delete")).hasDestructiveAction = true
            alert.addButton(withTitle: String(localized: "Cancel"))
            guard alert.runModal() == .alertFirstButtonReturn else { return false }
        }
        let ids = eligible.map(\.id)
        // One by one, like the single delete: the list forms skip conversations with an AI job.
        switch part {
        case .audio: Task { for id in ids { await model.deleteAudio(of: id) } }
        case .video: Task { for id in ids { await model.deleteVideo(of: id) } }
        case .conversation: for id in ids { model.deleteConversation(id) }
        }
        return true
    }

    /// Whether `conversation` has what `part` deletes.
    static func has(_ part: Part, _ conversation: Conversation) -> Bool {
        switch part {
        case .audio: conversation.hasAudio
        case .video: conversation.hasVideo
        case .conversation: true
        }
    }
}

/// A name asked for by an organize menu, with the meetings it is for (taken when chosen, so a selection that changes
/// meanwhile does not matter): a new tag given to them, or a new top-level folder they move to.
struct OrganizePrompt: Identifiable {
    enum Kind { case newTag, newFolder }

    let id = UUID()
    let kind: Kind
    let conversationIDs: [UUID]
}

/// The organize submenus of a card's meeting or of the list's selection: "Organize with AI" (Title, Tags, Folder, All;
/// off without an Organize model or a transcript, Title off for meetings the user named, Tags off when the AI may not
/// create tags and there is none), "Tags" (checked when every meeting has the tag: choosing it then removes it from
/// all, else gives it to all, skipping those with 5 tags; "New Tag…") and "Move to Folder" (folder paths, "No Folder",
/// "New Folder…"). `prompt` asks for a new name.
struct OrganizeMenuItems: View {
    let conversations: [Conversation]
    let model: AppModel
    let prompt: (OrganizePrompt) -> Void

    var body: some View {
        let ids = conversations.map(\.id)
        let organize = model.organize
        let full = Set(ids.filter { organize.tags.tagIDs(of: $0).count >= LibraryTags.maxTagsPerConversation })
        let noProvider = model.organizeProvider == nil
        Menu("Organize with AI") {
            Button("Title") { model.organizeWithAI(ids: ids, parts: .title) }
                .disabled(conversations.allSatisfy(\.customTitle))
            Button("Tags") { model.organizeWithAI(ids: ids, parts: .tags) }
                .disabled(full.count == ids.count
                    || (!model.settings.organizeCreatesTags && organize.tags.tags.isEmpty))
            Button("Folder") { model.organizeWithAI(ids: ids, parts: .folder) }
                .disabled(organize.folders.folders.isEmpty)
            Button("All") { model.organizeWithAI(ids: ids, parts: [.title, .tags, .folder]) }
        }
        .disabled(noProvider || !conversations.contains(where: \.hasTranscript))
        .help(noProvider ? Text("Choose a model in Settings › Organize.") : Text(verbatim: ""))
        Menu("Tags") {
            let tags = organize.tags.tags.sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
            ForEach(tags) { tag in
                let all = ids.allSatisfy(tag.conversationIDs.contains)
                Toggle(isOn: Binding(get: { all }, set: { setTag(tag.id, on: $0, for: ids) })) {
                    Text(verbatim: tag.name)
                }
                // Nothing to add: every meeting without it already has 5 tags.
                .disabled(!all && ids.allSatisfy { tag.conversationIDs.contains($0) || full.contains($0) })
            }
            if !tags.isEmpty { Divider() }
            Button("New Tag…") { prompt(OrganizePrompt(kind: .newTag, conversationIDs: ids)) }
                .disabled(full.count == ids.count)
        }
        Menu("Move to Folder") {
            let folders = organize.folders.folders
                .compactMap { folder in organize.folders.path(of: folder.id).map { (id: folder.id, path: $0) } }
                .sorted { $0.path.localizedStandardCompare($1.path) == .orderedAscending }
            ForEach(folders, id: \.id) { folder in
                Button(folder.path) { model.moveConversations(ids, toFolder: folder.id) }
            }
            if !folders.isEmpty { Divider() }
            Button("No Folder") { model.moveConversations(ids, toFolder: nil) }
            Button("New Folder…") { prompt(OrganizePrompt(kind: .newFolder, conversationIDs: ids)) }
        }
    }

    private func setTag(_ tagID: UUID, on: Bool, for ids: [UUID]) {
        if on {
            Task { await Self.assign(tagID, to: ids, model) }
        } else {
            model.unassignTag(tagID, from: ids)
        }
    }

    /// Gives the tag to the meetings; for several, `organizeNotice` says how many were skipped at 5 tags (the model
    /// says it for one).
    static func assign(_ tagID: UUID, to ids: [UUID], _ model: AppModel) async {
        let skipped = await model.assignTag(tagID, to: ids)
        if ids.count > 1, !skipped.isEmpty {
            model.organizeNotice = String(localized: "Meetings with 5 tags skipped: \(skipped.count)")
        }
    }
}

/// A conversation's transcription progress, or its action: Needs model, Retry (with a "Retry with another engine"
/// menu; the audio is kept; the reason is `TranscriptionFailureReason`), or Transcribe. Shared by the card and the
/// transcript header.
struct TranscriptionStatus: View {
    let conversation: Conversation
    let model: AppModel

    /// The failed transcription state: Retry and its engine menu, with the reason shown apart.
    static func showsFailure(_ conversation: Conversation, _ model: AppModel) -> Bool {
        model.transcriptionProgress[conversation.id] == nil && conversation.status == .transcriptionFailed
    }

    /// Still in the Stop sequence (`finishRecording`) with no job yet, and an automatic transcription about to run:
    /// not compressing (the badge says so), nor a failed recording (never transcribed), nor transcribed already, nor
    /// marked "screen only" (`skipsTranscription`).
    static func isAboutToTranscribe(_ conversation: Conversation, _ model: AppModel) -> Bool {
        model.transcriptionProgress[conversation.id] == nil && model.isTranscribing(conversation.id)
            && model.settings.autoTranscribe && conversation.status != .compressing && conversation.status != .failed
            && !conversation.hasTranscript && !conversation.skipsTranscription
    }

    /// Progress first: a queued job's conversation is still `ready`. A `transcribing` status without a job was
    /// left by a quit or crash, so it offers Transcribe again. A failed recording (`failed`) offers nothing.
    var body: some View {
        let progress = model.transcriptionProgress[conversation.id]
        if let progress, progress.step != .needsModel {
            ProgressLabel(progress: progress, conversationID: conversation.id, model: model)
        } else if progress != nil {
            Button("Needs model") { model.openLocalAI(.transcription) }
                .buttonStyle(RowTextButtonStyle())
                .fixedSize()
                .foregroundStyle(.orange)
                .help("Download a transcription model in Settings")
        } else if Self.showsFailure(conversation, model) {
            HStack(spacing: 2) {
                Button("Retry") { model.transcribe(conversation.id) }
                    .buttonStyle(RowTextButtonStyle())
                    .foregroundStyle(.red)
                    .lineLimit(1)
                    .disabled(!conversation.hasAudio)
                    .help(conversation.hasAudio
                          ? "Transcription failed — transcribe this conversation again" : "Audio has been removed")
                Menu {
                    EngineMenuItems(title: "Retry with another engine", model: model) {
                        model.transcribe(conversation.id, engineID: $0)
                    }
                } label: {
                    Label("Retry with another engine", systemImage: "chevron.down")
                        .labelStyle(.iconOnly)
                }
                .menuStyle(.borderlessButton)
                .menuIndicator(.hidden)
                .fixedSize()
                .foregroundStyle(.secondary)
                .disabled(!conversation.hasAudio)
                .help(conversation.hasAudio ? "Retry with another engine" : "Audio has been removed")
            }
            .fixedSize()
        } else if Self.isAboutToTranscribe(conversation, model) {
            // Still in the Stop sequence (`finishRecording`) before its job reports progress.
            HStack(spacing: 6) {
                ProgressView().controlSize(.mini)
                Text("Transcribing…")
            }
            .lineLimit(1)
            .fixedSize()
            .font(.caption)
            .foregroundStyle(.secondary)
        } else if conversation.status == .ready || conversation.status == .transcribing, !conversation.hasTranscript {
            Button("Transcribe") { model.transcribe(conversation.id) }
                .buttonStyle(RowTextButtonStyle())
                .fixedSize()
                .foregroundStyle(.secondary)
                .disabled(!conversation.hasAudio)
                .help(conversation.hasAudio ? "Transcribe this conversation" : "Audio has been removed")
        }
    }

    /// A job's ring (or spinner), step and percent; "Stopping…" for the step once Stop was clicked. The only reader of
    /// `transcriptionFractions`, so a new percent redraws this label alone, not every card.
    private struct ProgressLabel: View {
        let progress: JobProgress
        let conversationID: UUID
        let model: AppModel

        var body: some View {
            let fraction = model.transcriptionFractions[conversationID] ?? progress.fraction
            HStack(spacing: 6) {
                if progress.step == .queued || progress.step == .deferred {
                    ProgressView().controlSize(.mini)
                } else {
                    ProgressRing(fraction: fraction)
                }
                if model.stoppingTranscriptions.contains(conversationID) {
                    Text("Stopping…")
                } else {
                    Text(TranscriptionStatus.stepText(progress.step))
                }
            }
            .lineLimit(1)
            .fixedSize()
            .font(.caption)
            .foregroundStyle(.secondary)
            .help(progress.step == .deferred
                  ? String(localized: "Waiting while the Mac is hot or in Low Power Mode")
                  : fraction.formatted(.percent.precision(.fractionLength(0))))
        }
    }

    private static func stepText(_ step: JobProgress.Step) -> String {
        switch step {
        case .queued: String(localized: "Queued")
        case .deferred: String(localized: "Waiting…")
        case .extracting: String(localized: "Preparing audio…")
        case .transcribingMic, .transcribingSystem: String(localized: "Transcribing…")
        case .diarizing: String(localized: "Identifying speakers…")
        case .merging, .finished: String(localized: "Finishing…")
        case .needsModel, .failed, .cancelled: ""
        }
    }
}

/// Why the last transcription failed, in red under the details, up to `lines` lines (the full text on hover); only in
/// the failed state. The reason is kept in memory, so after a relaunch it reads "Transcription failed".
struct TranscriptionFailureReason: View {
    let conversation: Conversation
    let model: AppModel
    /// One on the sidebar's compact rows.
    var lines = 2

    var body: some View {
        if TranscriptionStatus.showsFailure(conversation, model) {
            let reason = model.transcriptionErrors[conversation.id] ?? String(localized: "Transcription failed")
            Text(reason)
                .font(.caption)
                .foregroundStyle(.red)
                .lineLimit(lines)
                .truncationMode(.tail)
                .fixedSize(horizontal: false, vertical: true)
                .help(reason)
        }
    }
}

/// The default engine (`AppModel.defaultASRModelID`, when installed or configured) first, marked "(default)", then the
/// other installed local engines, then the other configured cloud engines under "Cloud", for the Retry and
/// Re-transcribe menus; "Download a model…" when there are none. `pick` gets a catalog or cloud engine id.
struct EngineMenuItems: View {
    let title: LocalizedStringKey
    let model: AppModel
    let pick: (String) -> Void

    var body: some View {
        let local = model.installedBatchEngines
        let cloud = model.cloudEngineConfigs
        if local.isEmpty && cloud.isEmpty {
            Button("Download a model…") { model.openLocalAI(.transcription) }
        } else {
            let defaultID = model.defaultASRModelID
            let defaultCloud = cloud.first { Self.engineID($0) == defaultID }
            let otherCloud = cloud.filter { Self.engineID($0) != defaultID }
            let localFirst = local.filter { $0.id == defaultID } + local.filter { $0.id != defaultID }
            if defaultCloud != nil || !local.isEmpty {
                Section(title) {
                    if let defaultCloud {
                        item(model.cloudEngineName(defaultCloud), id: Self.engineID(defaultCloud), isDefault: true)
                    }
                    ForEach(localFirst) { entry in
                        item(entry.displayName, id: entry.id, isDefault: entry.id == defaultID)
                    }
                }
            }
            if !otherCloud.isEmpty {
                Section(defaultCloud == nil && local.isEmpty ? "\(Text(title)) (cloud)" : "Cloud") {
                    ForEach(otherCloud) { config in
                        item(model.cloudEngineName(config), id: Self.engineID(config), isDefault: false)
                    }
                }
            }
        }
    }

    private static func engineID(_ config: ProviderConfig) -> String {
        CloudTranscription.engineID(providerID: config.id)
    }

    private func item(_ name: String, id: String, isDefault: Bool) -> some View {
        Button(isDefault ? String(localized: "\(name) (default)") : name) { pick(id) }
    }
}

/// A short colored label for the statuses that need attention; nil for `ready`, `transcribed` and
/// `transcriptionFailed` (which shows its reason and Retry).
struct StatusBadge: View {
    let text: String
    let color: Color

    init?(status: Conversation.Status) {
        switch status {
        case .recording: (text, color) = (String(localized: "Recording"), .red)
        case .recovered: (text, color) = (String(localized: "Recovered"), .orange)
        case .compressing: (text, color) = (String(localized: "Compressing…"), .blue)
        case .compressionFailed: (text, color) = (String(localized: "Compression failed"), .red)
        case .failed: (text, color) = (String(localized: "Failed"), .red)
        default: return nil
        }
    }

    var body: some View {
        Text(text)
            .font(.caption2.weight(.semibold))
            .foregroundStyle(color)
            .padding(.horizontal, 6)
            .padding(.vertical, 2)
            .background(color.opacity(0.18), in: Capsule())
    }
}

/// What a card shows it is busy with, most important first: a transcription (queued, running or in the Stop
/// sequence), then its AI job: "Queued" behind another in-app job, else a summary, a question or an organize run. Read
/// from `aiJobs` only, never `aiJobText`, so streamed text does not redraw the cards.
private enum CardActivity {
    case transcribing, summarizing, answering, organizing, queued

    @MainActor init?(conversation: Conversation, model: AppModel) {
        let id = conversation.id
        if let step = model.transcriptionProgress[id]?.step, step != .needsModel {
            self = .transcribing
        } else if TranscriptionStatus.isAboutToTranscribe(conversation, model) {
            self = .transcribing
        } else if let job = Self.aiJob(id, model) {
            self = job
        } else {
            return nil
        }
    }

    /// The conversation's summary, question or organize job; nil without one.
    @MainActor static func aiJob(_ id: UUID, _ model: AppModel) -> CardActivity? {
        guard let entry = model.aiJobs.entry(for: id) else { return nil }
        if model.aiJobs.isQueued(id) { return .queued }
        switch entry.kind {
        case .summary: return .summarizing
        case .question: return .answering
        // Only organize runs use the `.title` kind.
        case .title: return .organizing
        case .libraryQuestion: return nil
        }
    }

    var text: String {
        switch self {
        case .transcribing: String(localized: "Transcribing…")
        case .summarizing: String(localized: "Summarizing…")
        case .answering: String(localized: "Answering…")
        case .organizing: String(localized: "Organizing…")
        case .queued: String(localized: "Queued")
        }
    }

    var symbol: String {
        switch self {
        case .transcribing: "waveform"
        case .summarizing: "sparkles"
        case .answering: "ellipsis.bubble"
        case .organizing: "wand.and.stars"
        case .queued: "clock"
        }
    }

    var color: Color {
        switch self {
        case .transcribing: .blue
        case .summarizing: .purple
        case .answering: .teal
        case .organizing: .indigo
        case .queued: .gray
        }
    }
}

/// The card's activity on the app icon's corner: a 14 pt tinted circle like `StatusBadge`'s capsule, on the card's
/// surface so the icon does not show through. Its symbol blinks in 1 s steps (`RecordingBlink`), never a continuous
/// animation over the glass.
private struct ActivityBadge: View {
    let activity: CardActivity
    let blinks: Bool

    var body: some View {
        Image(systemName: activity.symbol)
            .font(.system(size: 8, weight: .semibold))
            .foregroundStyle(activity.color)
            .modifier(RecordingBlink(isActive: blinks))
            .frame(width: 14, height: 14)
            .background(Circle().fill(activity.color.opacity(0.18)))
            .background(Circle().fill(Palette.raisedSurface))
            .accessibilityElement()
            .accessibilityLabel(activity.text)
    }
}

/// The app icon's "has a screen recording" badge, where the activity badge sits while nothing runs: `video.fill` in a
/// ring of the card's own fill (with the selection's tint), so it reads as cut out of the icon.
/// How large a conversation's files are, for the tint of its size in the library and in the menu bar while
/// recording: normal below 50 MB (an hour of audio), large (yellow) up to 200 MB, larger (orange) up to 1 GB (an hour
/// with a screen recording), huge (red) from 1 GB. Decimal units, as `ByteCountFormatter`'s `.file` style shows them.
enum SizeLevel {
    case normal, large, larger, huge

    init(bytes: Int64) {
        switch bytes {
        case ..<50_000_000: self = .normal
        case ..<200_000_000: self = .large
        case ..<1_000_000_000: self = .larger
        default: self = .huge
        }
    }

    /// The menu bar colour; nil at the normal level, so the text follows the menu bar's appearance.
    var nsColor: NSColor? {
        switch self {
        case .normal: nil
        case .large: .systemYellow
        case .larger: .systemOrange
        case .huge: .systemRed
        }
    }
}

private struct VideoBadge: View {
    let selected: Bool

    var body: some View {
        Image(systemName: "video.fill")
            .font(.system(size: 9, weight: .semibold))
            .foregroundStyle(.secondary)
            .frame(width: 18, height: 18)
            .background {
                Circle().fill(Palette.raisedSurface)
                    .overlay { if selected { Circle().fill(Color.accentColor.opacity(0.18)) } }
            }
            .accessibilityElement()
            .accessibilityLabel("Screen recording")
    }
}

/// The AI job's state in the card's status row, beside the transcription's: a mini spinner and "Summarizing…",
/// "Answering…" or "Queued".
private struct AIJobLabel: View {
    let activity: CardActivity

    var body: some View {
        HStack(spacing: 6) {
            ProgressView().controlSize(.mini)
            Text(activity.text)
        }
        .lineLimit(1)
        .fixedSize()
        .font(.caption)
        .foregroundStyle(.secondary)
    }
}

/// The text buttons of a row, secondary style: a visible capsule fill, lighter on hover, darker while pressed.
private struct RowTextButtonStyle: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        Highlight(configuration: configuration)
    }

    private struct Highlight: View {
        let configuration: ButtonStyleConfiguration
        @State private var hovered = false

        var body: some View {
            configuration.label
                .font(.caption.weight(.medium))
                .padding(.horizontal, 8)
                .padding(.vertical, 3)
                .background(
                    Capsule()
                        .fill(Palette.hoverFill)
                        .overlay(Capsule().fill(
                            configuration.isPressed ? Color.black.opacity(0.2) : hovered ? Palette.hoverFill : .clear)))
                .contentShape(Capsule())
                .animation(Motion.hover, value: hovered)
                .onHover { hovered = $0 }
        }
    }
}

/// The source app's icon, or a waveform for global recordings and apps that are not installed.
struct AppIcon: View {
    let bundleID: String?

    var body: some View {
        Group {
            if let icon = bundleID.flatMap(AppIconCache.icon(bundleID:)) {
                Image(nsImage: icon).resizable()
            } else {
                Image(systemName: "waveform")
                    .font(.system(size: 18, weight: .medium))
                    .foregroundStyle(.secondary)
            }
        }
        .frame(width: 32, height: 32)
        .accessibilityHidden(true)
    }
}

/// App icons by bundle id, looked up once per app; a missing app is cached as nil too.
@MainActor
private enum AppIconCache {
    private static var icons: [String: NSImage?] = [:]

    static func icon(bundleID: String) -> NSImage? {
        if let cached = icons[bundleID] { return cached }
        let icon = NSWorkspace.shared.urlForApplication(withBundleIdentifier: bundleID)
            .map { NSWorkspace.shared.icon(forFile: $0.path) }
        icons[bundleID] = icon
        return icon
    }
}

/// A mini circular progress, drawn here: AppKit's determinate circular indicator paints a square behind itself.
private struct ProgressRing: View {
    let fraction: Double

    var body: some View {
        ZStack {
            Circle().stroke(Palette.hoverFill, lineWidth: 2)
            Circle()
                .trim(from: 0, to: fraction)
                .stroke(Color.accentColor, style: StrokeStyle(lineWidth: 2, lineCap: .round))
                .rotationEffect(.degrees(-90))
        }
        .frame(width: 10, height: 10)
        .accessibilityElement()
        .accessibilityValue(fraction.formatted(.percent.precision(.fractionLength(0))))
    }
}

/// An audio file being imported (`AppModel.importAudio`), as a compact row like `ConversationCard`: a waveform, the
/// file's name, then "Queued", a spinner with "Importing…", or the failure's reason in red with Remove. A click opens
/// it (`AudioImportDetail`); its context menu cancels the import or removes the failed card.
struct AudioImportCard: View {
    let item: AudioImport
    let model: AppModel
    var selected = false

    var body: some View {
        HStack(spacing: 12) {
            AppIcon(bundleID: nil)
            VStack(alignment: .leading, spacing: 2) {
                Text(item.title)
                    .font(.callout.weight(.medium))
                    .lineLimit(1)
                    .truncationMode(.tail)
                    .help(item.title)
                status
            }
            Spacer(minLength: 0)
        }
        .padding(.horizontal, 8)
        .padding(.vertical, 6)
        .background {
            if selected { Self.shape.fill(Color.accentColor.opacity(0.18)) }
        }
        .modifier(GlassCard(cornerRadius: 12, raised: true, fill: Palette.raisedSurface))
        .overlay {
            if selected { Self.shape.strokeBorder(Color.accentColor, lineWidth: 1.5).allowsHitTesting(false) }
        }
        .contentShape(Rectangle())
        .onTapGesture { model.open(item.id) }
        .contextMenu {
            if case .failed = item.state {
                Button("Remove") { model.removeAudioImport(item.id) }
            } else if !item.isImported {
                Button("Cancel import") { model.removeAudioImport(item.id) }
            }
        }
    }

    private static let shape = RoundedRectangle(cornerRadius: 12, style: .continuous)

    @ViewBuilder private var status: some View {
        switch item.state {
        case .failed(let reason):
            Text(reason)
                .font(.caption)
                .foregroundStyle(.red)
                .lineLimit(1)
                .truncationMode(.tail)
                .help(reason)
            Button("Remove") { model.removeAudioImport(item.id) }
                .buttonStyle(RowTextButtonStyle())
                .fixedSize()
                .foregroundStyle(.secondary)
        case .queued:
            Text("Queued")
                .font(.caption)
                .foregroundStyle(.secondary)
        case .importing, .imported:
            HStack(spacing: 6) {
                ProgressView().controlSize(.mini)
                Text("Importing…")
            }
            .lineLimit(1)
            .fixedSize()
            .font(.caption)
            .foregroundStyle(.secondary)
        }
    }
}

/// The open import's detail: `DetailLoadingPane` until its conversation is listed (then `MainView` shows that
/// conversation instead); after a failure, its reason and Remove, in a card like `WelcomeView`'s.
struct AudioImportDetail: View {
    let item: AudioImport
    let model: AppModel

    var body: some View {
        Group {
            if case .failed(let reason) = item.state {
                VStack(spacing: 10) {
                    Text("Import failed").font(.title2.weight(.semibold))
                    Text(reason).foregroundStyle(.secondary)
                    Button("Remove") { model.removeAudioImport(item.id) }
                        .padding(.top, 6)
                }
                .multilineTextAlignment(.center)
                .frame(maxWidth: 360)
                .padding(20)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .modifier(GlassCard(cornerRadius: 20))
            } else {
                DetailLoadingPane()
            }
        }
        .padding(12)
        #if DEBUG
        .onAppear { DetailTiming.log("placeholder", item.id) }
        #endif
    }
}

extension UTType {
    /// Dragged meetings, inside the app; declared in Info.plist (`UTExportedTypeDeclarations`), else drags do nothing.
    static let echoDiarConversationIDs = UTType(exportedAs: "dev.coprimal.echodiar.conversation-ids", conformingTo: .data)
}

/// The meetings a card drag carries: the selection when the dragged card is in it, else that card.
struct ConversationIDs: Codable, Transferable {
    let ids: [UUID]

    static var transferRepresentation: some TransferRepresentation {
        CodableRepresentation(contentType: .echoDiarConversationIDs)
    }
}
