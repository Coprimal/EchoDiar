import AppKit
import EchoCore
import EchoTranscribe
import SwiftUI

extension Notification.Name {
    /// Space in the main window while a conversation is shown (posted by the app delegate's key monitor).
    static let togglePlayback = Notification.Name("EchoDiar.togglePlayback")
}

/// One conversation inside the main window (its title, date, duration and size and Reveal in Finder are in the
/// toolbar), in two columns split like the recording page: the transcript on the left (under the video, if any), the
/// AI panel with its Summary | Catch-up | Chat | Notes tabs on the right, half and half at first, the gap between them dragging to resize.
/// The transcript ends with a bar of playback, actions and speakers (click to rename). The segments are one selectable
/// text; a click on a segment's timestamp or name plays from its start; Space plays or pauses. The marked moments are a
/// row of chips above the segments. Playback lives here, so it goes on whichever tab the panel shows.
struct TranscriptView: View {
    let conversation: Conversation
    let model: AppModel
    /// The newest transcript (`transcript.json`): rename writes it and AI citations point into it; the list, Copy,
    /// notices and chips show `shownTranscript`.
    @State private var transcript: Transcript?
    /// Kept transcripts, oldest first, the newest last; the version menu shows when there are two or more.
    @State private var versions: [Transcript.Version] = []
    /// The version picked in the version menu; nil is the newest. Older ones are view-only.
    @State private var shownVersion: Int?
    /// Whether the moments' chips show above the text (`MomentsBar.shown`).
    @State private var momentsShown = false
    /// The audio file `playback` opened, to reload its segments when another version is shown.
    @State private var audioURL: URL?
    /// The video file `playback` opened, with the span that has a picture; nil without one (or before `load`).
    @State private var videoClip: VideoClip?
    /// The video the open Export video sheet exports, taken when it opened (a reload cannot empty the sheet).
    @State private var exportedVideo: URL?
    /// `shownTranscript` as the text the card shows; the first one is built off the main thread with the files.
    @State private var shownText: TranscriptText?
    /// Speaker ids of `shownTranscript`: me first, then s1, s2…
    @State private var speakers: [String] = []
    /// `transcript.json` exists but could not be read.
    @State private var loadFailed = false
    /// The first `load` has returned; until then the left column shows `DetailLoadingPane`.
    @State private var loaded = false
    @State private var playback = PlaybackController()
    /// The speaker whose rename popover is open.
    @State private var renaming: String?
    @State private var nameDraft = ""
    /// "Remember this voice" is ticked in that popover; off each time it opens.
    @State private var rememberDraft = false
    /// The "+N" popover listing the speakers without a chip is open.
    @State private var showingMoreSpeakers = false
    /// Language for the next Re-transcribe; "" keeps the recording's language markers.
    @State private var retranscribeLanguage = ""
    /// The segment the list scrolls to, set by an AI citation; cleared once scrolled.
    @State private var scrollTarget: UUID?
    /// The AI panel's tab whose body is shown: follows `model.detailTab` one update later, so `forward` is set before
    /// the bodies swap and both the outgoing and the incoming body slide the same way.
    @State private var shownTab: AppModel.DetailTab
    /// The last tab switch went right (Summary → Chat).
    @State private var forward = true
    /// The search field is shown above the bar; hidden (the query cleared) with the search button or Esc.
    @State private var searching = false
    @State private var searchQuery = ""
    @State private var searchFocus = false
    /// Where the query is found in `shownText` (`TranscriptText.searchMatches`), and the current one.
    @State private var searchMatches: [NSRange] = []
    @State private var searchIndex = 0
    /// The query `searchMatches` were found for: the same query in a changed text (a rename) keeps its place.
    @State private var searchedQuery = ""
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    init(conversation: Conversation, model: AppModel) {
        self.conversation = conversation
        self.model = model
        _shownTab = State(initialValue: model.detailTab)
    }

    var body: some View {
        PaneSplit(vertical: stacked, firstMinimum: stacked ? 200 : 280, secondMinimum: stacked ? 200 : 300,
                  collapsedSecond: model.aiPanelCollapsed ? CollapsedPanel<AppModel.DetailTab>.thickness : nil,
                  setCollapsed: { model.aiPanelCollapsed = $0 }) {
            // One card: the video, the transcript and the bar, a line between each two. Until the files are read, a
            // light pane (beside the video pane's placeholder when there is a video), so the click that opened the
            // conversation shows at once. Clipped to the card, as the video's picture would not be.
            VStack(spacing: 0) {
                withVideoPane {
                    if loaded { searchableContent } else { DetailLoadingPane(framed: false) }
                }
                if loaded {
                    Divider()
                    bottomBar
                }
            }
            .clipShape(RoundedRectangle(cornerRadius: 20, style: .continuous))
            .modifier(GlassCard(cornerRadius: 20))
        } second: {
            AIPanelView(conversation: conversation, model: model, tab: shownTab, transition: tabTransition)
        }
        .animation(reduceMotion ? nil : Motion.standard, value: model.aiPanelCollapsed)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .padding(12)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        .task(id: conversation) { await load() }
        .task(id: SearchInput(query: searching ? searchQuery : "", text: shownText?.document.text)) { await search() }
        #if DEBUG
        .onAppear { DetailTiming.log("placeholder", conversation.id) }
        #endif
        .task { model.refreshInstalledModels() }
        .onChange(of: model.detailTab) { old, new in
            forward = (Self.tabs.firstIndex(of: new) ?? 0) > (Self.tabs.firstIndex(of: old) ?? 0)
            // Also under Reduce Motion: `tabTransition` is then a fade.
            withAnimation(Motion.standard) { shownTab = new }
        }
        .onChange(of: model.pendingTranscriptTime) { showPendingTime() }
        .onChange(of: shownVersion) { applyShownVersion() }
        .onChange(of: model.settings.playbackChannels) { playback.setChannels(model.settings.playbackChannels) }
        // Not while a speaker name is edited: the text field takes Space. A moment's label is edited in a popover, its
        // own window, whose keys never post this.
        .onReceive(NotificationCenter.default.publisher(for: .togglePlayback)) { _ in
            guard playback.isReady, renaming == nil else { return }
            playback.togglePlay()
        }
        .onDisappear { playback.close() }
        .sheet(isPresented: Binding(get: { exportedVideo != nil }, set: { if !$0 { exportedVideo = nil } })) {
            if let exportedVideo {
                VideoExportSheet(title: conversation.title, folder: conversation.folder, video: exportedVideo)
            }
        }
    }

    /// The AI panel's tabs, in order; Catch-up only for a conversation with catch-ups (`AIPanelView.shownTabs`).
    static let tabs: [AppModel.DetailTab] = [.summary, .catchUp, .chat, .notes]

    /// The transcript column above the AI panel instead of beside it (the toolbar's Stack Panes).
    private var stacked: Bool { model.settings.stackedPanes }

    /// Moving right, the new body comes in a little from the trailing side and the old one leaves toward the leading
    /// side; the other way round moving left. The old body fades out faster, so the two never show through each other.
    /// Only a fade under Reduce Motion.
    private var tabTransition: AnyTransition {
        if reduceMotion { return .opacity }
        let travel: CGFloat = slidesForward ? 24 : -24
        return .asymmetric(
            insertion: .offset(x: travel).combined(with: .opacity),
            removal: .offset(x: -travel).combined(with: .opacity).animation(.easeOut(duration: 0.1))
        )
    }

    /// The outgoing body keeps the transition of its last update, the one where `model.detailTab` has changed but
    /// `shownTab` not yet: take the direction from that pending change, else from `forward`.
    private var slidesForward: Bool {
        guard model.detailTab != shownTab else { return forward }
        return (Self.tabs.firstIndex(of: model.detailTab) ?? 0) > (Self.tabs.firstIndex(of: shownTab) ?? 0)
    }

    static func tabTitle(_ tab: AppModel.DetailTab) -> LocalizedStringKey {
        switch tab {
        case .summary: "Summary"
        case .catchUp: "Catch-up"
        case .chat: "Chat"
        case .notes: "Notes"
        }
    }

    /// A tab's icon, in place of its title in a narrow AI panel.
    static func tabIcon(_ tab: AppModel.DetailTab) -> Text {
        switch tab {
        case .summary: Text(Image(systemName: "text.alignleft")).accessibilityLabel(Text(tabTitle(tab)))
        case .catchUp: Text(Image(systemName: "list.bullet.clipboard")).accessibilityLabel(Text(tabTitle(tab)))
        case .chat: Text(Image(systemName: "bubble.left.and.bubble.right")).accessibilityLabel(Text(tabTitle(tab)))
        case .notes: Text(Image(systemName: "note.text")).accessibilityLabel(Text(tabTitle(tab)))
        }
    }

    // MARK: - Bottom bar

    /// Like the AI panel's footer: the transcription's state, then playback, actions and the speakers.
    private var bottomBar: some View {
        VStack(alignment: .leading, spacing: 10) {
            // Not wrapped in a row: its body is often empty, which then takes no space. A running job shows on
            // Re-transcribe instead.
            if conversation.hasTranscript && !failed && !model.isTranscribing(conversation.id) {
                TranscriptionStatus(conversation: conversation, model: model)
            }
            if conversation.hasTranscript && failed {
                HStack(alignment: .firstTextBaseline, spacing: 8) {
                    TranscriptionFailureReason(conversation: conversation, model: model)
                    Spacer(minLength: 8)
                    TranscriptionStatus(conversation: conversation, model: model)
                }
            }
            if shownTranscript?.notes.contains(Transcript.cloudDiarizationFailedNote) == true {
                cloudDiarizationFailedNotice
            } else if shownTranscript?.notes.contains(Transcript.diarizationMissingNote) == true {
                diarizationMissingNotice
            }
            if conversation.hasAudio || videoClip != nil {
                HStack(spacing: 10) {
                    PlaybackScrubber(playback: playback)
                    PlaybackTime(playback: playback).fixedSize()
                }
            }
            // One row, never wrapped: up to three speaker chips, fewer when the row is short ("+N" lists the others),
            // then Re-transcribe and Summarize as icons with a tooltip.
            // One `ForEach` over distinct variants: two `ForEach`s with the same ids in one `ViewThatFits` trap in
            // SwiftUI's size fitting once it measures again (a Summary/Chat switch crashed the app).
            ViewThatFits(in: .horizontal) {
                ForEach(rowVariants, id: \.self) { variant in
                    controlRow(chips: variant.chips, compact: variant.compact)
                }
            }
            voiceNotes
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 10)
    }

    private var failed: Bool { TranscriptionStatus.showsFailure(conversation, model) }

    /// The transcript was made without the speaker model, so every system-audio voice is Speaker 1.
    private var diarizationMissingNotice: some View {
        let installed = model.diarizerAvailable
        return HStack(alignment: .firstTextBaseline, spacing: 8) {
            Group {
                Image(systemName: "person.2.slash")
                if installed {
                    Text("Speakers were not told apart. The speaker model is installed now: re-transcribe.")
                } else {
                    Text("Speakers were not told apart: the speaker model is not installed (Settings › AI Providers › Local AI).")
                }
            }
            .foregroundStyle(.secondary)
            if !installed {
                Button("Download…") { model.openLocalAI(.diarization) }
                    .buttonStyle(.link)
            }
        }
        .font(.caption)
    }

    /// The cloud diarizer failed, so a model on this Mac told the speakers apart, when one was installed.
    private var cloudDiarizationFailedNotice: some View {
        let localMissing = shownTranscript?.notes.contains(Transcript.diarizationMissingNote) == true
        return HStack(alignment: .firstTextBaseline, spacing: 8) {
            Group {
                Image(systemName: "exclamationmark.icloud")
                Text(localMissing
                     ? "Cloud diarization failed and no diarization model is installed on this Mac."
                     : "Cloud diarization failed; speakers were told apart on this Mac.")
            }
            .foregroundStyle(.secondary)
            if localMissing {
                Button("Download…") { model.openLocalAI(.diarization) }
                    .buttonStyle(.link)
            }
        }
        .font(.caption)
    }

    /// The transport first, then Re-transcribe and Summarize (icons only when `compact`), the other buttons, and the
    /// speaker chips at the trailing edge.
    private func controlRow(chips: Int, compact: Bool) -> some View {
        HStack(spacing: 8) {
            playbackControls
            primaryActions(compact: compact)
            secondaryActions
            Spacer(minLength: 8)
            speakerChips(chips)
        }
    }

    @ViewBuilder private var playbackControls: some View {
        if conversation.hasAudio {
            transport
        } else if videoClip != nil {
            // The video still plays.
            transport
            audioRemovedNote
        } else {
            audioRemovedNote
        }
    }

    @ViewBuilder private func speakerChips(_ chips: Int) -> some View {
        if shownTranscript != nil && !speakers.isEmpty {
            HStack(spacing: 6) {
                ForEach(speakers.prefix(chips), id: \.self, content: speakerChip)
                if chips < speakers.count { moreSpeakersChip(Array(speakers.dropFirst(chips))) }
            }
        }
    }

    /// Shows or hides the video pane above the transcript (it only does that); saved in the settings.
    private var videoToggle: some View {
        let shown = model.settings.transcriptVideoLayout != .hidden
        return Button {
            model.updateSettings { $0.transcriptVideoLayout = shown ? .hidden : .stacked }
        } label: {
            Label(shown ? "Hide video" : "Show video", systemImage: shown ? "video.fill" : "video.slash")
                .labelStyle(.iconOnly)
        }
        .buttonStyle(BottomBarButtonStyle(horizontalPadding: 0))
        .help(shown ? "Hide video" : "Show video")
        .accessibilityValue(shown ? Text("On") : Text("Off"))
    }

    /// The chip counts `controlRow` tries, most first: 3, 2, 1, 0 (fewer when there are fewer speakers).
    private var chipCounts: [Int] {
        Array((0...min(Self.maxSpeakerChips, speakers.count)).reversed())
    }

    private static let maxSpeakerChips = 3

    /// A layout `ViewThatFits` tries for the control row: `chips` speaker chips, Re-transcribe and Summarize as icons
    /// when `compact`.
    private struct RowVariant: Hashable {
        let compact: Bool
        let chips: Int
    }

    /// With the buttons' titles and 3, 2, 1, then 0 chips, then the same counts with the buttons as icons.
    private var rowVariants: [RowVariant] {
        chipCounts.map { RowVariant(compact: false, chips: $0) } + chipCounts.map { RowVariant(compact: true, chips: $0) }
    }

    /// The video toggle, Export video and Delete video (with a video), and Copy, all round.
    private var secondaryActions: some View {
        HStack(spacing: 6) {
            if videoClip != nil {
                videoToggle
                exportVideoButton
                deleteVideoButton
            }
            Button(action: copyTranscript) {
                Label("Copy transcript", systemImage: "square.on.square")
                    .labelStyle(.iconOnly)
            }
            .buttonStyle(BottomBarButtonStyle(horizontalPadding: 0))
            .help("Copy transcript")
            .disabled(shownTranscript?.segments.isEmpty ?? true)
            Button { setSearch(!searching) } label: {
                Label("Search transcript", systemImage: "magnifyingglass")
                    .labelStyle(.iconOnly)
                    .foregroundStyle(searching ? AnyShapeStyle(Color.accentColor) : AnyShapeStyle(.primary))
            }
            .buttonStyle(BottomBarButtonStyle(horizontalPadding: 0))
            .help("Search transcript")
            .disabled(!searching && shownTranscript?.segments.isEmpty ?? true)
        }
    }

    /// Re-transcribe and Summarize, in the accent color like Send; a spinner and "Transcribing…" in Re-transcribe's
    /// place while a job is queued or runs, with Stop (round) beside it ("Stopping…" once clicked). `compact`: their
    /// icons (or the spinner) only, the title in the tooltip.
    private func primaryActions(compact: Bool) -> some View {
        HStack(spacing: 6) {
            if model.isTranscribing(conversation.id) {
                let stopping = model.stoppingTranscriptions.contains(conversation.id)
                let status: LocalizedStringKey = stopping ? "Stopping…" : "Transcribing…"
                Button {} label: {
                    HStack(spacing: 8) {
                        ProgressView().controlSize(.small)
                        if !compact { Text(status) }
                    }
                }
                .buttonStyle(BottomBarButtonStyle(prominent: true, horizontalPadding: compact ? 0 : 12))
                .help(Text(status))
                .accessibilityLabel(Text(status))
                .fixedSize()
                if stopping || model.canStopTranscription(conversation.id) {
                    Button { model.stopTranscription(conversation.id) } label: {
                        Label("Stop transcription", systemImage: "stop.fill")
                            .labelStyle(.iconOnly)
                    }
                    .buttonStyle(BottomBarButtonStyle(horizontalPadding: 0))
                    .help("Stop transcription")
                    .disabled(stopping)
                }
            } else {
                retranscribeMenu(compact: compact)
            }
            if transcript?.segments.isEmpty == false { summaryButton(compact: compact) }
        }
    }

    /// Opens `VideoExportSheet`. Not while the conversation is recorded, compressed or transcribed (as Delete video).
    private var exportVideoButton: some View {
        Button { exportedVideo = videoClip?.url } label: {
            Label("Export video…", systemImage: "square.and.arrow.up")
                .labelStyle(.iconOnly)
        }
        .buttonStyle(BottomBarButtonStyle(horizontalPadding: 0))
        .help("Export video…")
        .disabled(!DeleteMenuItems.canDelete(conversation, model))
    }

    /// Moves the video to the Trash, asked first like Delete audio; the conversation then reloads without it (`load`
    /// runs again as `hasVideo` turns false), so the pane and the layout switch go. Not while the conversation is
    /// recorded, compressed or transcribed.
    private var deleteVideoButton: some View {
        let asks = !model.settings.deleteWithoutConfirmation
        return Button {
            DeleteMenuItems.delete(.video, conversation, model)
        } label: {
            Label(asks ? "Delete video…" : "Delete video", systemImage: "trash")
                .labelStyle(.iconOnly)
        }
        .buttonStyle(BottomBarButtonStyle(horizontalPadding: 0))
        .help(asks ? "Delete video…" : "Delete video")
        .disabled(!DeleteMenuItems.canDelete(conversation, model))
    }

    /// Shows the AI panel's Summary tab, and starts a summary when there is none yet and the panel could start one; a
    /// spinner and "Summarizing…" in its place while this conversation's summary is written.
    @ViewBuilder
    private func summaryButton(compact: Bool) -> some View {
        if model.aiJobs.entry(for: conversation.id)?.kind == .summary {
            Button {} label: {
                HStack(spacing: 8) {
                    ProgressView().controlSize(.small)
                    if !compact { Text("Summarizing…") }
                }
            }
            .buttonStyle(BottomBarButtonStyle(prominent: true, horizontalPadding: compact ? 0 : 12))
            .help("Summarizing…")
            .accessibilityLabel("Summarizing…")
            .fixedSize()
        } else {
            let title: LocalizedStringKey = conversation.hasSummary ? "Summary" : "Summarize"
            Button(action: summarize) {
                if compact {
                    Label(title, systemImage: "text.append").labelStyle(.iconOnly)
                } else {
                    Text(title)
                }
            }
            .buttonStyle(BottomBarButtonStyle(prominent: true, horizontalPadding: compact ? 0 : 12))
            .help(Text(title))
            .fixedSize()
        }
    }

    /// The panel's tab switches in the click's frame; the job starts as the Summary tab's Summarize button starts it,
    /// and `startAIJob` does nothing while this conversation has a job (other conversations' jobs do not block it).
    private func summarize() {
        model.detailTab = .summary
        model.aiPanelCollapsed = false
        guard !conversation.hasSummary, let transcript, let provider = model.currentAIProvider(for: .summary) else {
            return
        }
        model.startAIJob(
            .summary, conversation: conversation, transcript: transcript, summary: nil, history: [],
            provider: provider, model: model.aiModel(for: provider, purpose: .summary),
            template: model.summaryTemplateID(for: conversation.id))
    }

    /// Installed batch ASR models and configured cloud engines; picking one transcribes the conversation again with
    /// it, in the language picked below them.
    private func retranscribeMenu(compact: Bool) -> some View {
        Menu {
            EngineMenuItems(title: "Transcribe again with", model: model) { engineID in
                let language = retranscribeLanguage.isEmpty ? nil : retranscribeLanguage
                model.transcribe(conversation.id, engineID: engineID, language: language)
            }
            if !model.installedBatchEngines.isEmpty || !model.cloudEngineConfigs.isEmpty {
                LanguagePicker(title: "Language", selection: $retranscribeLanguage, model: model, asRecorded: true)
            }
        } label: {
            HStack(spacing: 6) {
                if compact {
                    Image(systemName: "arrow.clockwise")
                        .accessibilityLabel("Re-transcribe")
                } else {
                    Text("Re-transcribe")
                }
                MenuChevron()
            }
        }
        .menuStyle(.button)
        .buttonStyle(BottomBarButtonStyle(prominent: true))
        .fixedSize()
        .disabled(!canTranscribe)
        .help(conversation.hasAudio ? "Re-transcribe with another model or language" : "Audio has been removed")
    }

    /// Not while a job runs, the audio is still being recorded or compressed, or it was deleted.
    private var canTranscribe: Bool {
        conversation.hasAudio && !model.isTranscribing(conversation.id) && conversation.status != .recording
            && conversation.status != .compressing && conversation.status != .failed
    }

    /// In place of the transport once the audio was moved to the Trash (from a Delete menu, Storage or auto-delete);
    /// beside it when the video still plays.
    private var audioRemovedNote: some View {
        Label("Audio has been removed", systemImage: "speaker.slash")
            .font(.caption)
            .foregroundStyle(.secondary)
            .fixedSize()
            .help(videoClip == nil
                  ? Text("Playback and re-transcribing are no longer possible. The transcript, summary and chat stay.")
                  : Text("Re-transcribing is no longer possible. The video, transcript, summary and chat stay."))
    }

    private var transport: some View {
        HStack(spacing: 8) {
            Button(action: playback.togglePlay) {
                Label(playback.isPlaying ? "Pause" : "Play", systemImage: playback.isPlaying ? "pause.fill" : "play.fill")
                    .labelStyle(.iconOnly)
            }
            .buttonStyle(BottomBarButtonStyle(horizontalPadding: 0))
            .disabled(!playback.isReady)
            .help(playback.isPlaying ? "Pause (Space)" : "Play (Space)")
        }
        .fixedSize()
    }

    // MARK: - Speakers

    private func speakerChip(_ speaker: String) -> some View {
        Button { openRenameForm(speaker) } label: {
            speakerLabel(speaker)
                .modifier(SpeakerChipShape())
        }
        .buttonStyle(.plain)
        // Its own width: the row tries fewer chips instead of truncating names.
        .fixedSize()
        // Older versions are view-only: a rename edits the newest.
        .disabled(model.isTranscribing(conversation.id) || shownVersion != nil)
        .help(isRecognized(speaker) ? "Name recognized by voice" : "Rename this speaker")
        .popover(isPresented: Binding(
            get: { renaming == speaker && !showingMoreSpeakers },
            set: { if !$0 { renaming = nil } }
        )) {
            renameForm(speaker)
        }
    }

    private func speakerLabel(_ speaker: String) -> some View {
        HStack(spacing: 5) {
            Circle().fill(Self.color(for: speaker)).frame(width: 7, height: 7)
            Text(shownTranscript.map { Self.displayName(for: speaker, in: $0) } ?? speaker)
            if isRecognized(speaker) { recognizedMark }
        }
    }

    /// The name came from a remembered voice and the user has not confirmed it, in the version shown.
    private func isRecognized(_ speaker: String) -> Bool {
        shownTranscript?.recognizedSpeakers.contains(speaker) == true
    }

    private var recognizedMark: some View {
        Image(systemName: "waveform")
            .font(.caption2)
            .foregroundStyle(.secondary)
            .accessibilityLabel("Name recognized by voice")
    }

    /// The speakers without a chip; its popover lists them, and a click on one renames it in the same popover.
    private func moreSpeakersChip(_ hidden: [String]) -> some View {
        Button {
            renaming = nil
            showingMoreSpeakers = true
        } label: {
            HStack(spacing: 5) {
                Text(verbatim: "+\(hidden.count)")
                if hidden.contains(where: isRecognized) { recognizedMark }
            }
            .modifier(SpeakerChipShape())
        }
        .buttonStyle(.plain)
        .fixedSize()
        .disabled(model.isTranscribing(conversation.id) || shownVersion != nil)
        .help("Show the other speakers")
        .popover(isPresented: Binding(
            get: { showingMoreSpeakers },
            set: {
                if !$0 {
                    showingMoreSpeakers = false
                    renaming = nil
                }
            }
        )) {
            if let renaming, hidden.contains(renaming) {
                renameForm(renaming)
            } else {
                VStack(alignment: .leading, spacing: 2) {
                    ForEach(hidden, id: \.self) { speaker in
                        Button { openRenameForm(speaker) } label: {
                            speakerLabel(speaker)
                                .font(.callout)
                                .padding(.horizontal, 8)
                                .padding(.vertical, 4)
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .help(isRecognized(speaker) ? "Name recognized by voice" : "Rename this speaker")
                    }
                }
                .padding(6)
                .frame(minWidth: 180)
            }
        }
    }

    private func openRenameForm(_ speaker: String) {
        nameDraft = transcript?.speakerNames[speaker] ?? ""
        rememberDraft = false
        renaming = speaker
    }

    /// The name field of a speaker, with "Remember this voice" for one heard in the system audio: Save or Return saves,
    /// Esc or a click elsewhere cancels. A name recognized by voice can also be confirmed as it is.
    private func renameForm(_ speaker: String) -> some View {
        let offersRemember = speaker != Transcript.Speaker.me
            && transcript?.segments.contains { $0.speaker == speaker && $0.channel == .system } == true
        let unavailable: LocalizedStringKey? = if !conversation.hasAudio {
            "The audio of this conversation was deleted."
        } else if !model.installedModelIDs.contains(PyannoteVoiceEmbedder.entryID) {
            "Needs the pyannote Community-1 model: download it in Settings › AI Providers › Local AI."
        } else {
            nil
        }
        // Read again in `save`: the field keeps the `onSubmit` of an earlier update, from before the box was ticked.
        var canRemember: Bool { offersRemember && unavailable == nil && AppModel.canRememberVoice(as: nameDraft) }
        var remembers: Bool { canRemember && rememberDraft }
        func save() {
            // Return in the field may also press the default button.
            guard renaming == speaker else { return }
            setName(speaker, to: nameDraft, remember: remembers)
            renaming = nil
        }
        return VStack(alignment: .leading, spacing: 8) {
            Text("Name for \(Self.defaultName(for: speaker))")
                .font(.caption)
                .foregroundStyle(.secondary)
            TextField(Self.defaultName(for: speaker), text: $nameDraft)
                .onSubmit(save)
            if isRecognized(speaker) {
                Label("Name recognized by voice", systemImage: "waveform")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            if offersRemember {
                VStack(alignment: .leading, spacing: 2) {
                    Toggle("Remember this voice", isOn: Binding(get: { remembers }, set: { rememberDraft = $0 }))
                        .toggleStyle(.checkbox)
                        .disabled(!canRemember)
                    Text(unavailable ?? "Ask this person first. The voiceprint stays on this Mac.")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            HStack {
                Spacer(minLength: 0)
                if isRecognized(speaker) {
                    // Only the name as it is: with an edit or the box ticked, that is Save's.
                    Button("Confirm", action: save)
                        .disabled(remembers || nameDraft != transcript?.speakerNames[speaker])
                }
                Button("Save", action: save)
                    .keyboardShortcut(.defaultAction)
            }
            .controlSize(.small)
            .buttonBorderShape(.capsule)
        }
        .padding(12)
        .frame(width: 260)
    }

    /// Names the speaker in the shown transcript and in `transcript.json` (read fresh, only this speaker changes); a
    /// blank name restores the default. The name is then the user's, also when it is unchanged: no longer "recognized".
    /// `remember` also saves the voice under it.
    private func setName(_ speaker: String, to name: String, remember: Bool) {
        guard let current = transcript else { return }
        let name = name.trimmingCharacters(in: .whitespacesAndNewlines)
        if remember {
            model.rememberVoice(of: speaker, in: conversation, segments: current.segments, as: name)
        } else if name != current.speakerNames[speaker] ?? "" {
            // The voice is not to be saved under a name just taken back.
            model.dropVoiceAttempt(voiceKey(speaker))
        }
        guard let updated = Self.naming(speaker, name, in: current) else { return }
        transcript = updated
        updateShownText()
        let folder = conversation.folder
        let id = conversation.id
        let model = model
        Task.detached(priority: .utility) {
            do {
                guard let stored = Self.naming(speaker, name, in: try Transcript.read(from: folder)) else { return }
                try stored.write(to: folder)
                await model.transcriptEdited(id)
            } catch {
                AppLog.error(
                    "library",
                    "could not save the speaker name in \(folder.lastPathComponent): \(AppLog.describe(error))")
            }
        }
    }

    /// `transcript` with the name the user gave or confirmed; nil when that changes nothing.
    nonisolated private static func naming(
        _ speaker: String, _ name: String, in transcript: Transcript
    ) -> Transcript? {
        var updated = transcript
        updated.speakerNames[speaker] = name.isEmpty ? nil : name
        updated.recognizedSpeakers.removeAll { $0 == speaker }
        return updated == transcript ? nil : updated
    }

    private func voiceKey(_ speaker: String) -> AppModel.VoiceKey {
        AppModel.VoiceKey(conversationID: conversation.id, speaker: speaker)
    }

    /// Under the chips, one below the other: the voices being saved, the failures and the "same person?" questions. Not
    /// with an older version, whose speaker ids can be other people.
    @ViewBuilder private var voiceNotes: some View {
        if shownVersion == nil {
            // Not `speakers`: a new transcription can lack the id of an attempt that waits for its answer.
            let keys = model.voiceAttempts.keys.filter { $0.conversationID == conversation.id }
            ForEach(keys.sorted { $0.speaker < $1.speaker }, id: \.self) { key in
                if let attempt = model.voiceAttempts[key] {
                    VoiceAttemptNote(attempt: attempt) {
                        model.answerVoiceQuestion(key, samePerson: $0)
                    } dismiss: {
                        model.dropVoiceAttempt(key)
                    }
                }
            }
        }
    }

    /// `Transcript.displayName(for:)` with the default names localized: the user's name for `speaker`, else "Me",
    /// "Speaker N" or the raw id. Display only: search and the AI prompts keep EchoCore's English names.
    nonisolated static func displayName(for speaker: String, in transcript: Transcript) -> String {
        let name = transcript.displayName(for: speaker)
        return name == Transcript.defaultName(for: speaker) ? defaultName(for: speaker) : name
    }

    /// `Transcript.defaultName(for:)`, localized.
    nonisolated static func defaultName(for speaker: String) -> String {
        if speaker == Transcript.Speaker.me { return String(localized: "Me") }
        if speaker.hasPrefix("s"), let number = Int(speaker.dropFirst()) {
            return String(localized: "Speaker \(number)")
        }
        return speaker
    }

    /// Me in the accent color; other speakers by number from a fixed list, so a speaker keeps its color.
    nonisolated static func color(for speaker: String) -> Color {
        if speaker == Transcript.Speaker.me { return .accentColor }
        let colors: [Color] = [.orange, .green, .pink, .purple, .teal, .yellow, .mint, .indigo]
        let number = speaker.hasPrefix("s") ? Int(speaker.dropFirst()) : nil
        let index = number.map { $0 - 1 } ?? speaker.unicodeScalars.reduce(0) { $0 + Int($1.value) }
        return colors[max(index, 0) % colors.count]
    }

    /// me, then s1, s2… by number, then any other id.
    private static func speakers(in transcript: Transcript) -> [String] {
        func order(_ speaker: String) -> (Int, Int, String) {
            if speaker == Transcript.Speaker.me { return (0, 0, speaker) }
            if speaker.hasPrefix("s"), let number = Int(speaker.dropFirst()) { return (1, number, speaker) }
            return (2, 0, speaker)
        }
        return Set(transcript.segments.map(\.speaker)).sorted { order($0) < order($1) }
    }

    // MARK: - Search

    /// `searchMatches` are found again when either changes.
    private struct SearchInput: Equatable {
        let query: String
        let text: String?
    }

    /// The transcript with the search field under it, sliding up from the bar while it shows.
    private var searchableContent: some View {
        VStack(spacing: 0) {
            content
            if searching {
                searchField
                    .padding(.horizontal, 14)
                    .padding(.vertical, 8)
                    .transition(.move(edge: .bottom).combined(with: .opacity))
            }
        }
        .clipped()
    }

    /// Highlights the query in the transcript as typed (`SearchText.find`).
    private var searchField: some View {
        FindBar(query: $searchQuery, focusRequest: $searchFocus, label: String(localized: "Search transcript"),
                count: searchMatches.count, index: searchIndex, step: stepSearch) { setSearch(false) }
    }

    /// Shows the search field, focused, or hides it and clears the query (and so the highlights).
    private func setSearch(_ shown: Bool) {
        withAnimation(reduceMotion ? nil : Motion.standard) { searching = shown }
        if shown {
            searchFocus = true
        } else {
            searchQuery = ""
        }
    }

    /// The next (1) or previous (-1) match, round from the last to the first.
    private func stepSearch(_ step: Int) {
        guard !searchMatches.isEmpty else { return }
        searchIndex = (searchIndex + step + searchMatches.count) % searchMatches.count
    }

    /// Finds the query in the shown text off the main thread; a new query starts at its first match.
    private func search() async {
        let query = searching ? searchQuery : ""
        guard let text = shownText, !query.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            searchMatches = []
            searchIndex = 0
            searchedQuery = ""
            return
        }
        let matches = await Task.detached(priority: .userInitiated) { text.searchMatches(query) }.value
        guard !Task.isCancelled else { return }
        searchIndex = query == searchedQuery ? min(searchIndex, max(matches.count - 1, 0)) : 0
        searchMatches = matches
        searchedQuery = query
    }

    // MARK: - Segments

    /// The segments, or a note in their middle while there are none; the version menu is pinned above them, as in
    /// Summary.
    private var content: some View {
        VStack(alignment: .leading, spacing: 0) {
            if showsVersionMenu {
                versionMenu
                    .padding(.horizontal, 14)
                    .padding(.top, 16)
            }
            // The chips' bottom padding is the space above them (12), and the text has no top inset under them: at the
            // top or scrolled, the text starts 12 pt below the chips.
            MomentsBar(folder: conversation.folder, model: model, help: "Play from this moment",
                       topPadding: showsVersionMenu ? 8 : 12, bottomPadding: 12, shown: $momentsShown,
                       onSelect: showMoment)
            Group {
                if let shownText, shownTranscript?.segments.isEmpty == false {
                    TranscriptTextView(text: shownText, playback: playback, scrollTarget: $scrollTarget,
                                       matches: searchMatches, currentMatch: searchMatches.isEmpty ? nil : searchIndex,
                                       topInset: momentsShown ? 0 : nil)
                } else if loading {
                    ProgressView()
                } else {
                    VStack(spacing: 10) {
                        Text(emptyText).foregroundStyle(.secondary)
                        if !conversation.hasTranscript {
                            TranscriptionFailureReason(conversation: conversation, model: model)
                                .multilineTextAlignment(.center)
                            TranscriptionStatus(conversation: conversation, model: model)
                        }
                    }
                    .padding(20)
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
    }

    /// `main` (the transcript, or its loading pane) with the video pane above it, or left of it while the two panes
    /// are stacked (the column is then wide and short), the panes' grip between them; alone without a video or when
    /// `transcriptVideoLayout` hides it.
    @ViewBuilder
    private func withVideoPane<Main: View>(@ViewBuilder _ main: () -> Main) -> some View {
        if showsVideoPane {
            PaneSplit(vertical: !stacked, firstMinimum: stacked ? 200 : 120, secondMinimum: stacked ? 280 : 160,
                      gapFill: Palette.raisedSurface) {
                VideoPaneView(playback: playback, clip: videoClip, conversationID: conversation.id)
            } second: {
                main()
            }
        } else {
            main()
        }
    }

    /// Not while the video is still being written. Not tied to the audio: a conversation keeps its video after
    /// "Delete audio after transcription".
    private var videoPlayable: Bool { conversation.hasVideo && conversation.status != .recording }

    /// Before `load`, from the conversation, so the pane's placeholder shows in the click's frame; after it, from the
    /// file found.
    private var showsVideoPane: Bool {
        model.settings.transcriptVideoLayout != .hidden && (loaded ? videoClip != nil : videoPlayable)
    }

    /// Segment clicks and the transport play the audio, or the video without it.
    private var mediaPlayable: Bool { audioURL != nil || videoClip != nil }

    /// The picked older version's transcript, else the newest.
    private var shownTranscript: Transcript? {
        versions.first { $0.number == shownVersion }?.transcript ?? transcript
    }

    private var showsVersionMenu: Bool { versions.count >= 2 && !model.isTranscribing(conversation.id) }

    /// The kept transcripts, newest first, each with its engine and date. Picking the newest sets `shownVersion` to
    /// nil, so it shows `transcript` with its renamed speakers.
    private var versionMenu: some View {
        let shown = shownVersion ?? versions.last?.number ?? 0
        return Menu {
            ForEach(versions.reversed(), id: \.number) { version in
                Toggle(isOn: Binding(
                    get: { version.number == shown },
                    set: { if $0 { shownVersion = version.number == versions.last?.number ? nil : version.number } }
                )) {
                    Text("Version \(version.number)")
                    Text(versionDetails(version.transcript))
                }
            }
        } label: {
            let engine = shownTranscript.flatMap { model.transcriptEngineName($0) }
            AIMenuLabel(title: ([String(localized: "Version \(shown)")] + [engine].compactMap { $0 })
                .joined(separator: " · "), systemImage: "clock.arrow.circlepath")
        }
        .modifier(CompactMenu(maxWidth: 260, height: Self.versionMenuHeight))
        .help("Earlier transcripts of this conversation")
    }

    /// As tall as the Summary tab's version menu.
    private static let versionMenuHeight = MainView.headerControlHeight

    private func versionDetails(_ transcript: Transcript) -> String {
        [model.transcriptEngineName(transcript), transcript.createdAt.formatted(date: .abbreviated, time: .shortened)]
            .compactMap { $0 }
            .joined(separator: " · ")
    }

    private var loading: Bool { conversation.hasTranscript && transcript == nil && !loadFailed }

    private var emptyText: LocalizedStringKey {
        if loadFailed { return "The transcript could not be read." }
        if shownTranscript != nil { return "No speech was found in this recording." }
        switch conversation.status {
        case .recording: return "Recording in progress."
        case .compressing: return "Compressing the audio…"
        case .failed: return "The recording failed."
        default: return "No transcript yet."
        }
    }

    // MARK: - Moments

    /// Plays from the moment, its time kept within the media, and scrolls to the segment containing it (or the last
    /// one starting before it).
    private func showMoment(_ moment: Bookmark) {
        var time = max(0, moment.time)
        if playback.duration > 0 { time = min(time, playback.duration) }
        if mediaPlayable { playback.play(from: time) }
        if let segments = shownTranscript?.segments,
           let segment = segments.last(where: { $0.start <= time }) ?? segments.first {
            scrollTarget = segment.id
        }
    }

    // MARK: - Actions

    /// Reads the transcript, builds its text and resolves the audio file off the main thread; runs again when the
    /// conversation changes (e.g. a re-transcription finished). No playback while the audio is being recorded or
    /// compressed, or once it was deleted (which stops it). A file gone without the app (deleted in Finder) lists the
    /// conversation again, without audio. The video likewise, with its own gate (`videoPlayable`); its track and
    /// duration are read here too, so the player opens on a measured file.
    private func load() async {
        let folder = conversation.folder
        let wantsTranscript = conversation.hasTranscript
        let playable = conversation.hasAudio && conversation.status != .recording && conversation.status != .compressing
        let videoPlayable = videoPlayable
        let (loaded, audio, video, videoGone, text) = await Task.detached(priority: .utility) {
            // The newest version is transcript.json itself.
            let versions = wantsTranscript ? Transcript.readVersions(from: folder) : []
            let audio = playable
                ? (try? RecordingSession.read(from: folder)).flatMap {
                    ConversationFiles.audioURL(in: folder, fileName: $0.audioFileName)
                }.flatMap { FileManager.default.fileExists(atPath: $0.path) ? $0 : nil }
                : nil
            let videoFile = videoPlayable ? VideoClip.file(in: folder) : nil
            // A file that exists but cannot be read shows no pane, and is not "gone".
            let video = if let videoFile { await VideoClip.load(videoFile) } else { VideoClip?.none }
            let text = versions.last.map { TranscriptText($0.transcript, playable: audio != nil || video != nil) }
            return (versions, audio, video, videoPlayable && videoFile == nil, text)
        }.value
        guard !Task.isCancelled else { return }
        if playable, audio == nil { model.audioMissing(conversation.id) }
        if videoGone { model.videoMissing(conversation.id) }
        versions = loaded
        transcript = loaded.last?.transcript
        shownVersion = nil
        audioURL = audio
        videoClip = video
        shownText = text
        loadFailed = wantsTranscript && loaded.isEmpty
        applyShownVersion()
        self.loaded = true
        #if DEBUG
        DetailTiming.log("content", conversation.id)
        #endif
        showPendingTime()
    }

    /// The speakers, text and playback highlight of `shownTranscript` (same audio, so only the segments change);
    /// closes a rename popover when an older, view-only version shows.
    private func applyShownVersion() {
        speakers = shownTranscript.map(Self.speakers) ?? []
        updateShownText()
        playback.load(url: audioURL, video: videoClip?.url, firstFrame: videoClip?.shown.lowerBound ?? 0,
                      segments: shownTranscript?.segments ?? [], channels: model.settings.playbackChannels)
        if shownVersion != nil {
            renaming = nil
            showingMoreSpeakers = false
        }
    }

    /// Builds the text again when `shownTranscript` changed since (a version switch or a rename), on the main thread:
    /// only the conversation's first text is built with the files.
    private func updateShownText() {
        guard let shown = shownTranscript else {
            shownText = nil
            return
        }
        if shownText?.transcript != shown || shownText?.playable != mediaPlayable {
            shownText = TranscriptText(shown, playable: mediaPlayable)
        }
    }

    /// Takes the time of a clicked AI citation (`AppModel.pendingTranscriptTime`) once the transcript is loaded:
    /// scrolls to the segment containing it (or the last one starting before it) and moves the play head there,
    /// inside that segment so it is highlighted, without playing. Cleared even without segments, so a later
    /// transcript does not jump to it.
    private func showPendingTime() {
        guard let time = model.pendingTranscriptTime, !loading else { return }
        model.pendingTranscriptTime = nil
        // Citations point into the newest transcript; applied now, so the seek highlights its segment.
        if shownVersion != nil {
            shownVersion = nil
            applyShownVersion()
        }
        guard let segments = transcript?.segments,
              let segment = segments.last(where: { $0.start <= time }) ?? segments.first
        else { return }
        playback.seek(to: min(max(time, segment.start), segment.end))
        scrollTarget = segment.id
    }

    /// One "Name [mm:ss]: text" line per segment, with the renamed names.
    private func copyTranscript() {
        guard let transcript = shownTranscript else { return }
        let text = transcript.segments
            .map { "\(Self.displayName(for: $0.speaker, in: transcript)) [\(Self.timestamp($0.start))]: \($0.text)" }
            .joined(separator: "\n")
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
    }

    /// mm:ss; minutes go past 59 in recordings longer than an hour.
    static func timestamp(_ seconds: Double) -> String {
        Duration.seconds(seconds).formatted(.time(pattern: .minuteSecond(padMinuteToLength: 2)))
    }
}

/// The open conversation's transcript or AI panel content until its files are read: the card its content shows in,
/// at once (none when `framed` is false: inside the AI panel, which draws its own), and a spinner once the reading
/// takes long enough to notice; a spinner shown for a frame or two reads as a flicker.
struct DetailLoadingPane: View {
    var framed = true
    @State private var showsSpinner = false
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        ProgressView()
            .opacity(showsSpinner ? 1 : 0)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .modifier(FramedCard(framed: framed, cornerRadius: 20))
            .task {
                try? await Task.sleep(for: .milliseconds(150))
                guard !Task.isCancelled else { return }
                withAnimation(reduceMotion ? nil : Motion.standard) { showsSpinner = true }
            }
    }
}

/// Play head and length; the only reader of `currentTime`, so the 4 Hz updates redraw nothing else.
private struct PlaybackTime: View {
    let playback: PlaybackController

    var body: some View {
        Text("\(TranscriptView.timestamp(playback.currentTime)) / \(TranscriptView.timestamp(playback.duration))")
            .font(.caption.monospacedDigit())
            .foregroundStyle(.secondary)
    }
}

/// The play head on a track: a click or a drag moves it, and playback pauses during a drag and goes on after it.
/// Reads `currentTime` itself, like `PlaybackTime`, so the 4 Hz updates redraw nothing else.
private struct PlaybackScrubber: View {
    let playback: PlaybackController
    @State private var hovered = false
    @State private var dragging = false
    @State private var resumeAfterDrag = false
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private static let knobSize: CGFloat = 12

    var body: some View {
        let active = playback.isReady && (hovered || dragging)
        GeometryReader { geometry in
            let width = geometry.size.width
            let fraction = playback.duration > 0 ? min(max(playback.currentTime / playback.duration, 0), 1) : 0
            ZStack(alignment: .leading) {
                Capsule().fill(Palette.switchOffFill)
                Capsule().fill(Color.accentColor).frame(width: width * fraction)
            }
            .frame(height: active ? 6 : 4)
            .overlay(alignment: .leading) {
                Circle()
                    .fill(.white)
                    .frame(width: Self.knobSize, height: Self.knobSize)
                    .offset(x: width * fraction - Self.knobSize / 2)
                    .opacity(active ? 1 : 0)
            }
            .frame(maxHeight: .infinity)
            .contentShape(Rectangle())
            .gesture(
                DragGesture(minimumDistance: 0)
                    .onChanged { value in
                        guard playback.isReady, width > 0 else { return }
                        if !dragging {
                            dragging = true
                            resumeAfterDrag = playback.isPlaying
                            if resumeAfterDrag { playback.pause() }
                        }
                        playback.seek(to: min(max(value.location.x / width, 0), 1) * playback.duration)
                    }
                    .onEnded { _ in
                        guard dragging else { return }
                        dragging = false
                        if resumeAfterDrag { playback.play() }
                    }
            )
        }
        .frame(height: 14)
        .onHover { hovered = $0 }
        .pointerStyle(playback.isReady ? .link : nil)
        .animation(reduceMotion ? nil : .easeOut(duration: 0.15), value: active)
        .accessibilityRepresentation {
            Slider(
                value: Binding(get: { playback.currentTime }, set: { playback.seek(to: $0) }),
                in: 0...max(playback.duration, 0.01)
            ) {
                Text("Playback position")
            }
            .disabled(!playback.isReady)
        }
    }
}

/// The state of one "Remember this voice"; each text says whose voice it is about.
private struct VoiceAttemptNote: View {
    let attempt: AppModel.VoiceAttempt
    let answer: (_ samePerson: Bool) -> Void
    let dismiss: () -> Void
    /// The saving row takes its place at once and shows once the saving takes long enough to notice.
    @State private var showsSaving = false

    var body: some View {
        Group {
            switch attempt.step {
            case .saving:
                HStack(spacing: 6) {
                    ProgressView().controlSize(.mini)
                    text(Text("Saving the voice of \(attempt.name)…"))
                }
                .opacity(showsSaving ? 1 : 0)
                .task {
                    try? await Task.sleep(for: .milliseconds(150))
                    if !Task.isCancelled { showsSaving = true }
                }
                .onDisappear { showsSaving = false }
            case .failed(let message):
                HStack(alignment: .firstTextBaseline, spacing: 8) {
                    Image(systemName: "exclamationmark.triangle")
                    text(Text(message))
                    Spacer(minLength: 0)
                    Button("Dismiss", systemImage: "xmark", action: dismiss)
                        .labelStyle(.iconOnly)
                        .buttonStyle(.borderless)
                        .help("Dismiss")
                }
            case .soundsLike(let pending):
                VStack(alignment: .leading, spacing: 6) {
                    text(Text("\(attempt.name) sounds like \(pending.personName), whose voice is remembered. Is this the same person?"))
                    HStack(spacing: 8) {
                        Button("Same person") { answer(true) }
                            .help("Moves the remembered voice to \(attempt.name).")
                        Button("Different people") { answer(false) }
                            .help("Keeps both voices.")
                    }
                    .controlSize(.small)
                    .buttonBorderShape(.capsule)
                }
            }
        }
        .font(.caption)
        .foregroundStyle(.secondary)
    }

    /// Wrapped, never cut.
    private func text(_ text: Text) -> some View {
        text.fixedSize(horizontal: false, vertical: true)
    }
}

/// A speaker chip's capsule, as tall as the bar's buttons.
private struct SpeakerChipShape: ViewModifier {
    func body(content: Content) -> some View {
        content
            .font(.callout.weight(.medium))
            .padding(.horizontal, 10)
            .frame(height: BottomBarButtonStyle.height)
            .background(Palette.hoverFill, in: Capsule())
            .contentShape(Capsule())
    }
}

/// Two cards side by side (the transcript column and the AI panel, or the recording's transcript and side panel) or
/// stacked (those two panes with `AppSettings.stackedPanes`), split half and half at first, with a 10 pt gap between
/// them that drags to resize them (a resize pointer over it).
/// No divider line: unlike `HSplitView` and `VSplitView`, whose divider cannot be hidden, the cards' own edges
/// separate them, and two short grip lines in the gap's middle show it resizes (a bit brighter on hover and while
/// dragged). `gapFill`: the gap's own band, between two panes of one card (the video and the transcript), so neither
/// pane seems to hold the grip. `collapsedSecond`: the second pane is that long (a `CollapsedPanel`) and the first takes
/// the rest; the split comes back as it was once it is nil again. With `setCollapsed`, dragging the gap on past the
/// second pane's minimum, until it would be less than half of it, collapses it, and dragging the collapsed pane out as
/// far expands it, the pointer then resizing it as usual. `hidesSecond`: the first pane takes the whole space, the gap
/// and the second pane none, the first keeping its place in the view tree (its state stays). `initialFraction`: the
/// first pane's share while no drag is in progress (a remembered split), in place of the half and half;
/// `onResized` gets the share a drag ends with, kept in `fractionRange` when given.
struct PaneSplit<First: View, Second: View>: View {
    let vertical: Bool
    let firstMinimum: CGFloat
    let secondMinimum: CGFloat
    var gapFill: Color?
    var collapsedSecond: CGFloat?
    var setCollapsed: ((Bool) -> Void)?
    var hidesSecond = false
    var initialFraction: CGFloat? = nil
    var onResized: ((CGFloat) -> Void)? = nil
    var fractionRange: ClosedRange<CGFloat>? = nil
    @ViewBuilder let first: First
    @ViewBuilder let second: Second
    /// The first pane's share of the space without the gap.
    @State private var fraction: CGFloat = 0.5
    /// The first pane's length when the drag began.
    @State private var dragStart: CGFloat?
    /// `fraction` when the drag began: a drag that collapses the second pane leaves the split as it was before it.
    @State private var dragStartFraction: CGFloat = 0.5
    /// The pointer is over the gap.
    @State private var hovered = false

    private let gap: CGFloat = 10

    /// The first pane's share shown: `initialFraction` (when given) unless a drag is in progress.
    private var shownFraction: CGFloat { dragStart == nil ? initialFraction ?? fraction : fraction }

    var body: some View {
        GeometryReader { geometry in
            let extent = vertical ? geometry.size.height : geometry.size.width
            let total = max(extent - gap, 0)
            // Whole points, so the gap and its grip lines sit on the pixel grid and both lines draw alike.
            let length = hidesSecond ? extent : collapsedSecond.map { max(total - $0, 0) }
                ?? clamped(total * shownFraction, total: total).rounded()
            let layout = vertical ? AnyLayout(VStackLayout(spacing: 0)) : AnyLayout(HStackLayout(spacing: 0))
            // The same three panes hidden or not, so `first` is never built anew.
            layout {
                first.frame(width: vertical ? nil : length, height: vertical ? length : nil)
                // The same gap collapsed or not, so a drag that collapses or expands the second pane goes on.
                resizeGap(length: length, total: total)
                second.frame(maxWidth: .infinity, maxHeight: .infinity)
                    .frame(width: hidesSecond && !vertical ? 0 : nil, height: hidesSecond && vertical ? 0 : nil)
            }
        }
    }

    /// The gap that drags to resize the panes, with the resize pointer.
    private func resizeGap(length: CGFloat, total: CGFloat) -> some View {
        let thickness = hidesSecond ? 0 : gap
        return (gapFill ?? .clear)
            .frame(width: vertical ? nil : thickness, height: vertical ? thickness : nil)
            .contentShape(Rectangle())
            // Draws only: the gap keeps the drag and the resize pointer.
            .overlay { grip.allowsHitTesting(false) }
            .pointerStyle(vertical ? .rowResize : .columnResize)
            .onHover { hovered = $0 }
            .gesture(DragGesture(minimumDistance: 1, coordinateSpace: .global)
                .onChanged { drag in
                    let start = dragStart ?? length
                    if dragStart == nil {
                        dragStart = start
                        dragStartFraction = shownFraction
                    }
                    let moved = vertical ? drag.translation.height : drag.translation.width
                    guard total > 0 else { return }
                    if let setCollapsed {
                        let collapse = total - (start + moved) < secondMinimum / 2
                        if collapse != (collapsedSecond != nil) { setCollapsed(collapse) }
                        if collapse {
                            fraction = dragStartFraction
                            return
                        }
                    }
                    fraction = clamped(start + moved, total: total) / total
                    if let fractionRange {
                        fraction = min(max(fraction, fractionRange.lowerBound), fractionRange.upperBound)
                    }
                }
                .onEnded { _ in
                    if dragStart != nil { onResized?(fraction) }
                    dragStart = nil
                })
            // The grip would draw past a zero-length gap.
            .opacity(hidesSecond ? 0 : 1)
            .allowsHitTesting(!hidesSecond)
    }

    /// Two parallel lines across the gap's middle, along the edges it moves: vertical between columns, horizontal
    /// between stacked panes.
    private var grip: some View {
        let layout = vertical ? AnyLayout(VStackLayout(spacing: 2)) : AnyLayout(HStackLayout(spacing: 2))
        let active = hovered || dragStart != nil
        return layout {
            ForEach(0..<2, id: \.self) { _ in
                Capsule()
                    .fill(active ? Color.white.opacity(0.4) : Palette.switchOffFill)
                    .frame(width: vertical ? 14 : 1, height: vertical ? 1 : 14)
            }
        }
        .animation(Motion.hover, value: active)
    }

    /// `length` kept between the two minimums; half and half when the space is too small for both.
    private func clamped(_ length: CGFloat, total: CGFloat) -> CGFloat {
        guard total >= firstMinimum + secondMinimum else { return total / 2 }
        return min(max(length, firstMinimum), total - secondMinimum)
    }
}

/// The AI panel, or the recording's side panel, collapsed beside the transcript (under it with
/// `AppSettings.stackedPanes`): a card one button wide (one button tall when stacked) with an icon button per tab,
/// which opens the panel on that tab, and a chevron that opens it on the first tab, where the collapse button was (on
/// top beside the transcript, at the trailing end under it).
struct CollapsedPanel<Tab: Hashable>: View {
    let stacked: Bool
    let tabs: [Tab]
    let cornerRadius: CGFloat
    let icon: (Tab) -> Text
    let title: (Tab) -> LocalizedStringKey
    let open: (Tab) -> Void

    /// Its width beside the transcript (its height under it): one header button and the header's padding.
    static var thickness: CGFloat { MainView.headerHeight + 2 * MainView.headerPadding }

    var body: some View {
        let layout = stacked ? AnyLayout(HStackLayout(spacing: 8)) : AnyLayout(VStackLayout(spacing: 8))
        layout {
            if !stacked { expandButton }
            ForEach(tabs, id: \.self) { tab in
                Button { open(tab) } label: { icon(tab) }
                    .buttonStyle(BottomBarButtonStyle(height: MainView.headerHeight, horizontalPadding: 0))
                    .help(Text(title(tab)))
            }
            if stacked {
                Spacer(minLength: 0)
                expandButton
            }
        }
        .padding(MainView.headerPadding)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .modifier(GlassCard(cornerRadius: cornerRadius))
    }

    private var expandButton: some View {
        Button { if let first = tabs.first { open(first) } } label: {
            Label("Expand panel", systemImage: stacked ? "chevron.up" : "chevron.left").labelStyle(.iconOnly)
        }
        .buttonStyle(BottomBarButtonStyle(height: MainView.headerHeight, horizontalPadding: 0))
        .help("Expand panel")
    }
}

/// The last button of the AI panel's (the recording side panel's) header: collapses it to its `CollapsedPanel`, toward
/// the trailing edge beside the transcript, toward the bottom under it.
struct PanelCollapseButton: View {
    let stacked: Bool
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            Label("Collapse panel", systemImage: stacked ? "chevron.down" : "chevron.right").labelStyle(.iconOnly)
        }
        .buttonStyle(BottomBarButtonStyle(height: MainView.headerHeight, horizontalPadding: 0))
        .help("Collapse panel")
    }
}
