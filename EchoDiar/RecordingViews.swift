import AppKit
import EchoAudio
import EchoCore
import SwiftUI

/// The recording in the sidebar, above the first day: the recorded app's icon, its title (else "Recording…" or
/// "Paused"; double-click to rename), the elapsed clock, mini meters, a glyph while the screen is recorded too and the
/// size so far, then
/// a bottom row with Stop, Pause or Resume, Mute or Unmute and the language; selected adds the accent fill and stroke of
/// `ConversationCard`. A click opens the recording page.
struct RecordingCard: View {
    let model: AppModel
    var selected = false
    @State private var editing = false
    @State private var draft = ""
    @FocusState private var titleFocused: Bool

    var body: some View {
        let paused = model.snapshot.state == .paused
        let muted = model.micMuted
        let systemMuted = model.systemMicMuted
        HStack(spacing: 12) {
            AppIcon(bundleID: model.sourceApp?.appBundleID)
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 6) {
                    Circle()
                        .fill(paused ? Color.orange : Color.red)
                        .frame(width: 8, height: 8)
                    title(paused: paused)
                    Spacer(minLength: 0)
                }
                HStack(spacing: 8) {
                    // Only while the window is visible, as in `RecordingHeader`.
                    if model.mainWindowVisible {
                        TimelineView(.periodic(from: .now, by: 1)) { _ in elapsedText }
                        if !paused { MiniMeters(feed: model.levels) }
                    } else {
                        elapsedText
                    }
                    if screenRecorded {
                        Image(systemName: "rectangle.dashed.badge.record")
                            .font(.callout.weight(.semibold))
                            .foregroundStyle(Palette.screenRecording)
                            .help("The screen is recorded too")
                    }
                    LiveSizeText(model: model)
                }
                .font(.caption)
                .foregroundStyle(.secondary)
                // The buttons have their own row under the title and details, from the same leading edge.
                HStack(spacing: 12) {
                    rowButton("Stop", systemImage: "stop.circle", action: model.stopRecording)
                        .disabled(model.isStarting)
                        .help("Stop recording (⌘R)")
                    rowButton(paused ? "Resume" : "Pause", systemImage: paused ? "play.circle" : "pause.circle",
                              action: model.togglePause)
                        .help(paused ? "Resume recording (⇧⌘P)" : "Pause recording (⇧⌘P)")
                    rowButton(muted ? "Unmute microphone" : "Mute microphone",
                              systemImage: muted || systemMuted ? "mic.slash.circle" : "mic.circle",
                              tint: muted || systemMuted ? .yellow : nil, action: model.toggleMicMute)
                        // Not `.disabled`: it would dim the yellow and hide the tooltip; the toggle is a no-op then.
                        .help(systemMuted ? "Microphone muted in system settings"
                              : muted ? "Unmute microphone" : "Mute microphone")
                    languageMenu
                    Spacer(minLength: 0)
                }
                .padding(.top, 4)
            }
        }
        // As the sidebar's conversation cards.
        .padding(.horizontal, 10)
        .padding(.vertical, 8)
        // The fill sits under the content, on the surface; the stroke on top.
        .background {
            if selected { Self.shape.fill(Color.accentColor.opacity(0.18)) }
        }
        .modifier(GlassCard(cornerRadius: 12, raised: true, fill: Palette.raisedSurface))
        .overlay {
            if selected { Self.shape.strokeBorder(Color.accentColor, lineWidth: 1.5).allowsHitTesting(false) }
        }
        // Buttons and the menu take their own clicks; the title's double click is handled before this.
        .contentShape(Rectangle())
        .onTapGesture(perform: open)
        // Stop, Pause and Mute also from the context menu, as the conversation cards' actions.
        .contextMenu {
            Button("Stop", action: model.stopRecording)
                .disabled(model.isStarting)
            Button(paused ? "Resume" : "Pause", action: model.togglePause)
            Button(muted ? "Unmute Microphone" : "Mute Microphone", action: model.toggleMicMute)
                .disabled(systemMuted)
        }
    }

    /// The `GlassCard` shape, for the selection.
    private static let shape = RoundedRectangle(cornerRadius: 12, style: .continuous)

    /// The recording has a screen video starting or running (a static glyph, no animation).
    private var screenRecorded: Bool { model.screenRecording.isOn }

    /// The recording's title, else its state; a field while renamed in place, as `ConversationCard`'s title: Return
    /// saves, Esc and a click elsewhere cancel.
    @ViewBuilder private func title(paused: Bool) -> some View {
        if editing {
            TextField("Add a title", text: $draft)
                .textFieldStyle(.plain)
                .font(.headline)
                .focused($titleFocused)
                .onAppear { titleFocused = true }
                .onSubmit {
                    editing = false
                    model.setRecordingTitle(draft)
                }
                .onExitCommand { editing = false }
                .onChange(of: titleFocused) { _, focused in if !focused { editing = false } }
        } else {
            Group {
                if let title = model.recordingTitle {
                    Text(title).help(title)
                } else {
                    Text(paused ? "Paused" : "Recording…")
                }
            }
            .font(.headline)
            .lineLimit(1)
            .truncationMode(.tail)
            // Side by side, so the first click opens the recording page at once instead of waiting out the double
            // click, which then renames it.
            .onTapGesture(perform: open)
            .simultaneousGesture(TapGesture(count: 2).onEnded(beginEditing))
        }
    }

    /// Not while the title is being edited: clicks in its field must not leave it.
    private func open() {
        guard !editing else { return }
        model.route = .recording
    }

    private func beginEditing() {
        draft = model.recordingTitle ?? ""
        editing = true
    }

    /// `tint` nil keeps the secondary style.
    private func rowButton(_ title: LocalizedStringKey, systemImage: String, tint: Color? = nil,
                           action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Label(title, systemImage: systemImage)
                .labelStyle(.iconOnly)
                .font(.system(size: 15))
        }
        .buttonStyle(RowIconButtonStyle())
        .foregroundStyle(tint.map(AnyShapeStyle.init) ?? AnyShapeStyle(.secondary))
    }

    /// Picking a language adds a marker at the current recording time.
    private var languageMenu: some View {
        Menu {
            LanguagePicker(
                title: "Language",
                selection: Binding(get: { model.recordingLanguage }, set: { model.setRecordingLanguage($0) }),
                model: model)
                .pickerStyle(.inline)
                .labelsHidden()
        } label: {
            Label(LanguageOptions.shortCode(model.recordingLanguage), systemImage: "globe")
        }
        .menuStyle(.borderlessButton)
        .menuIndicator(.hidden)
        .fixedSize()
        .font(.caption)
        .foregroundStyle(.secondary)
        .help("Language from now on")
    }

    private var elapsedText: some View {
        let elapsed = model.engine.currentSnapshot().elapsed
        let pattern: Duration.TimeFormatStyle.Pattern = elapsed >= 3_600 ? .hourMinuteSecond : .minuteSecond
        return Text(Duration.seconds(elapsed).formatted(.time(pattern: pattern))).monospacedDigit()
    }
}

/// The recording in the library page's detail: the header and the calendar suggestion if any, pinned on top, then the
/// transcript beside a panel with its own Catch-up | Chat | Notes tabs (above it with `AppSettings.stackedPanes`), the
/// gap between them dragging to resize them; the panel collapses to a rail of tab buttons, as it starts. The transcript is
/// the live one, or the wave and why there is none (the conditions of `AppModel.startRecordingTranscriber`, read from
/// the settings), with the Settings page that changes it. With Notes position Panel, Notes is no tab: a Notes button
/// after the tabs shows the notes in their own card below the panel (right of it when stacked, `NotesSplit`).
struct RecordingDetailView: View {
    let model: AppModel
    /// The Catch-up tab's search field is shown (the header's magnifying glass); closing it clears the query.
    @State private var searchingCatchUps = false
    @State private var catchUpQuery = ""
    @State private var catchUpSearchFocus = false
    /// The live captions' last jump to a moment (its chip); a new serial each click, so the same moment jumps again.
    @State private var jump: LiveCaptionsJump?
    /// The "Live with <Provider> realtime" consent being asked, while its alert shows.
    @State private var liveConsent: AppModel.LiveRealtimeConsent?
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    /// The right panel's tabs, in order: the rail's buttons.
    private static let panelTabs: [AppModel.RecordingTab] = [.catchUp, .chat, .notes]
    /// The panel header's menus: as tall as the conversation's AI panel header.
    private static let menuHeight = MainView.headerHeight

    private static func tabTitle(_ tab: AppModel.RecordingTab) -> LocalizedStringKey {
        switch tab {
        case .catchUp: "Catch-up"
        case .chat: "Chat"
        case .notes: "Notes"
        }
    }

    /// A tab's icon, in place of its title in a narrow panel.
    private static func tabIcon(_ tab: AppModel.RecordingTab) -> Text {
        switch tab {
        case .catchUp: Text(Image(systemName: "list.bullet.clipboard")).accessibilityLabel(Text(tabTitle(tab)))
        case .chat: Text(Image(systemName: "bubble.left.and.bubble.right")).accessibilityLabel(Text(tabTitle(tab)))
        case .notes: Text(Image(systemName: "note.text")).accessibilityLabel(Text(tabTitle(tab)))
        }
    }

    var body: some View {
        VStack(spacing: 12) {
            RecordingHeader(model: model)
            if let event = model.calendarSuggestion { suggestionRow(event) }
            let stacked = model.settings.stackedPanes
            let collapsed = model.recordingPanelCollapsed
            PaneSplit(vertical: stacked, firstMinimum: stacked ? 160 : 240, secondMinimum: stacked ? 200 : 300,
                      collapsedSecond: collapsed ? CollapsedPanel<AppModel.RecordingTab>.thickness : nil,
                      setCollapsed: { model.recordingPanelCollapsed = $0 }) {
                transcript
            } second: {
                if collapsed {
                    // Notes in Panel mode opens the panel on the tab it had, with the Notes card shown.
                    CollapsedPanel(stacked: stacked, tabs: Self.panelTabs, cornerRadius: 14, icon: Self.tabIcon,
                                   title: Self.tabTitle) { tab in
                        if tab == .notes && notesInPanel {
                            model.setNotesPanelShown(true)
                        } else {
                            model.recordingTab = tab
                        }
                        model.recordingPanelCollapsed = false
                    }
                } else if notesInPanel {
                    NotesSplit(model: model, shown: model.settings.notesPanelShown, cornerRadius: 14) {
                        sidePanel
                    } notes: {
                        NotesEditor(text: notesText, framed: false)
                    }
                } else {
                    sidePanel
                }
            }
            .animation(reduceMotion ? nil : Motion.standard, value: collapsed)
        }
        .padding(12)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
    }

    /// One card, as the conversation's AI panel: a header (the Catch-up | Chat tabs, then the catch-up model, which
    /// also answers the chat, the answer language and, on the Catch-up tab, Search), a line, then the selected tab,
    /// whose own cards it replaces; the catch-up search field slides in under the line. Only the selected tab's view: a
    /// hidden chat would still take the keyboard focus.
    private var sidePanel: some View {
        VStack(spacing: 0) {
            // Narrower, the language menu shows only its globe, then the model menu only its chip, then the tabs only
            // their icons and the menus pad their sides less, then the tabs and the row's items are closer, then the
            // language menu and Catch-up's Search go into a "⋮" menu (the panel's minimum width); the row never wraps
            // and no menu is squeezed below its content.
            ViewThatFits(in: .horizontal) {
                headerRow(iconTabs: false, modelLabel: true, languageLabel: true)
                headerRow(iconTabs: false, modelLabel: true, languageLabel: false)
                headerRow(iconTabs: false, modelLabel: false, languageLabel: false)
                headerRow(iconTabs: true, modelLabel: false, languageLabel: false)
                headerRow(iconTabs: true, modelLabel: false, languageLabel: false, tight: true)
                headerRow(iconTabs: true, modelLabel: false, languageLabel: false, tight: true, overflow: true)
            }
            .frame(height: MainView.headerHeight)
            .padding(MainView.headerPadding)
            Divider()
            VStack(spacing: 0) {
                if shownTab == .catchUp && searchingCatchUps {
                    catchUpSearchField
                        .padding([.horizontal, .top], 10)
                        .transition(.move(edge: .top).combined(with: .opacity))
                }
                switch shownTab {
                case .catchUp: CatchUpPanel(model: model, framed: false, query: searchingCatchUps ? catchUpQuery : "")
                case .chat: LiveChatView(model: model, framed: false)
                // Tab mode only (`shownTab`).
                case .notes: NotesEditor(text: notesText).padding(12)
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
            // The search field slides in from under the line, not over the header.
            .clipped()
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        .modifier(GlassCard(cornerRadius: 14))
    }

    /// Kept by the model, so what is typed outlives the page and waits for the recording's folder.
    private var notesText: Binding<String> {
        Binding(get: { model.recordingNotes }, set: { model.editRecordingNotes($0) })
    }

    /// Notes position Panel: Notes is no tab but a card of its own (`NotesSplit`).
    private var notesInPanel: Bool { model.settings.notesPosition == .panel }

    /// The tab shown: `model.recordingTab`, but Catch-up for a Notes tab left over in Panel mode, which has none.
    private var shownTab: AppModel.RecordingTab {
        notesInPanel && model.recordingTab == .notes ? .catchUp : model.recordingTab
    }

    /// The header's tabs: `panelTabs` without Notes in Panel mode, whose Notes button takes about its room.
    private var headerTabs: [AppModel.RecordingTab] {
        notesInPanel ? Self.panelTabs.filter { $0 != .notes } : Self.panelTabs
    }

    /// `tight`: the tabs and the row's items closer. `overflow`: the language menu and Catch-up's Search in `moreMenu`,
    /// the same width on every tab.
    private func headerRow(iconTabs: Bool, modelLabel: Bool, languageLabel: Bool, tight: Bool = false,
                           overflow: Bool = false) -> some View {
        let selection = Binding<AppModel.RecordingTab>(
            get: { shownTab },
            set: { model.recordingTab = $0 })
        let spacing: CGFloat = tight ? 6 : 8
        // On Chat, measured with room for Catch-up's Search, so both tabs pick the same step.
        return ReservedWidth(extra: selection.wrappedValue == .catchUp || overflow ? 0 : Self.menuHeight + spacing) {
            HStack(spacing: spacing) {
                // A fill of its own: the panel is `Palette.surface` too, so the default track shows only its outline.
                CapsuleTabs(selection: selection, tabs: headerTabs,
                            title: { iconTabs ? Self.tabIcon($0) : Text(Self.tabTitle($0)) },
                            drawsTrack: true, trackFill: Palette.inputSurface, itemPadding: tight ? 8 : 12,
                            itemHeight: MainView.headerControlHeight,
                            help: iconTabs ? { Text(Self.tabTitle($0)) } : nil)
                    .fixedSize()
                if notesInPanel { NotesPanelButton(model: model, height: Self.menuHeight) }
                Spacer(minLength: spacing)
                let padding = iconTabs ? AIModelMenu.tightPadding : nil
                AIModelMenu(model: model, purpose: .catchUp, height: Self.menuHeight, showsLabel: modelLabel,
                            horizontalPadding: padding)
                if overflow {
                    moreMenu
                } else {
                    AILanguageMenu(model: model, height: Self.menuHeight, showsLabel: languageLabel,
                                   horizontalPadding: padding)
                    if selection.wrappedValue == .catchUp {
                        Button { setCatchUpSearch(!searchingCatchUps) } label: {
                            Image(systemName: "magnifyingglass")
                                .foregroundStyle(searchingCatchUps ? AnyShapeStyle(Color.accentColor)
                                                     : AnyShapeStyle(.primary))
                        }
                        .buttonStyle(BottomBarButtonStyle(height: Self.menuHeight, horizontalPadding: 0))
                        .help("Search catch-ups")
                        .accessibilityLabel("Search catch-ups")
                    }
                }
                PanelCollapseButton(stacked: model.settings.stackedPanes) { model.recordingPanelCollapsed = true }
            }
        }
    }

    /// The narrowest header's "⋮", as the conversation's AI panel's: the output language in a submenu and, on
    /// Catch-up, Search.
    private var moreMenu: some View {
        Menu {
            Picker(selection: AILanguageMenu.languageBinding(model)) {
                AILanguageMenu.options(model.settings.summaryLanguage)
            } label: {
                Label("Language", systemImage: "globe")
            }
            .pickerStyle(.menu)
            if shownTab == .catchUp {
                Toggle(isOn: Binding(get: { searchingCatchUps }, set: { setCatchUpSearch($0) })) {
                    Label("Search catch-ups", systemImage: "magnifyingglass")
                }
            }
        } label: {
            Image(systemName: "ellipsis")
                .rotationEffect(.degrees(90))
                .accessibilityLabel("More")
        }
        .modifier(CompactMenu(maxWidth: nil, height: Self.menuHeight, horizontalPadding: 0))
        .help("More")
    }

    /// Filters the catch-ups as typed (as the sidebar's search field); Esc clears the query, then closes the field.
    private var catchUpSearchField: some View {
        HStack(spacing: 6) {
            Image(systemName: "magnifyingglass")
                .foregroundStyle(.secondary)
            SearchTextField(text: $catchUpQuery, focusRequest: $catchUpSearchFocus,
                            accessibilityLabel: String(localized: "Search catch-ups")) {
                if catchUpQuery.isEmpty {
                    setCatchUpSearch(false)
                } else {
                    catchUpQuery = ""
                }
            }
            if !catchUpQuery.isEmpty {
                Button {
                    catchUpQuery = ""
                } label: {
                    Image(systemName: "xmark.circle.fill").foregroundStyle(.secondary)
                }
                .buttonStyle(.plain)
                .help("Clear search")
                .accessibilityLabel("Clear search")
            }
        }
        .padding(.horizontal, 10)
        .frame(height: Self.menuHeight)
        .modifier(InputCapsule())
    }

    /// Shows the search field, focused, or hides it and clears the query.
    private func setCatchUpSearch(_ shown: Bool) {
        withAnimation(reduceMotion ? nil : Motion.standard) { searchingCatchUps = shown }
        if shown {
            catchUpSearchFocus = true
        } else {
            catchUpQuery = ""
        }
    }

    /// The live transcript, or the wave and why there is none; the moments' chips above either. A chip scrolls the
    /// captions to its moment; without captions it does nothing, and its context menu still renames or deletes it.
    @ViewBuilder private var transcript: some View {
        if let captions = model.recordingCaptions {
            LiveTranscriptView(
                snapshot: captions, providerName: model.defaultCloudConfig?.displayName, jump: jump,
                accessory: momentsBar(topPadding: 6) { moment in
                    jump = LiveCaptionsJump(time: moment.time, serial: (jump?.serial ?? 0) + 1)
                })
        } else {
            VStack(spacing: 0) {
                momentsBar(topPadding: 0) { _ in }
                VStack(spacing: 16) {
                    RecordingWave(model: model)
                    Text(Self.noCaptionsReason(model: model))
                        .font(.callout)
                        .foregroundStyle(.secondary)
                        .multilineTextAlignment(.center)
                    if let offer = model.liveRealtimeOffer {
                        Button("Live with \(offer.providerName) realtime") { startLiveRealtime(offer) }
                            .buttonStyle(.borderedProminent)
                            .buttonBorderShape(.capsule)
                    }
                    if !model.currentRecordingSkipsTranscription {
                        Button("Open Settings") { openReasonSettings() }
                            .buttonStyle(.link)
                    }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            }
            .alert(Text("Send audio to \(liveConsent?.providerName ?? "")?"),
                   isPresented: Binding(get: { liveConsent != nil }, set: { if !$0 { liveConsent = nil } }),
                   presenting: liveConsent) { consent in
                // Starts only when the settings still give what the alert shows (`confirmLiveRealtime`).
                Button("Send") { model.startLiveRealtimeNow(offer: consent) }
                Button("Cancel", role: .cancel) {}
            } message: { consent in
                Text(consent.message)
            }
        }
    }

    /// "Live with <Provider> realtime": starts at once when every consent is given (the loading state shows), else
    /// asks them all in one alert first.
    private func startLiveRealtime(_ offer: AppModel.LiveRealtimeConsent) {
        if offer.missingKeys.isEmpty {
            model.startLiveRealtimeNow(offer: offer)
        } else {
            liveConsent = offer
        }
    }

    /// The recording's moments. `recordingMomentsFolder` is not observed: reading `bookmarksRevision` here builds the
    /// bar again with the folder after each moment written, the first one into a folder made after the page appeared
    /// included.
    private func momentsBar(topPadding: CGFloat, onSelect: @escaping (Bookmark) -> Void) -> MomentsBar {
        _ = model.bookmarksRevision
        return MomentsBar(folder: model.recordingMomentsFolder, model: model, help: "Go to this moment",
                          topPadding: topPadding, onSelect: onSelect)
    }

    /// Offers the calendar event the recording likely belongs to: "Rename" links it and takes its title, "Not now"
    /// stops suggesting it for this recording.
    private func suggestionRow(_ event: CalendarEvent) -> some View {
        HStack(spacing: 10) {
            Image(systemName: "calendar")
                .foregroundStyle(.secondary)
            Text("Rename to \"\(event.title)\"?")
                .lineLimit(1)
                .truncationMode(.tail)
                .help(event.title)
            Spacer(minLength: 8)
            Button("Not now", action: model.dismissCalendarSuggestion)
            Button("Rename", action: model.acceptCalendarSuggestion)
                .buttonStyle(.borderedProminent)
        }
        .buttonBorderShape(.capsule)
        .controlSize(.small)
        .padding(.horizontal, 14)
        .padding(.vertical, 8)
        .modifier(GlassCard(cornerRadius: 14))
    }

    /// Why the recording has no live transcript, with the cloud live options when the default engine is a cloud
    /// one: the recording is marked "screen only", the live source is off, or `AppModel.cloudLiveBlock` says what
    /// is in the way.
    static func noCaptionsReason(model: AppModel) -> String {
        if model.currentRecordingSkipsTranscription {
            return String(localized: "Transcription is off for this recording.")
        }
        let settings = model.settings
        guard settings.autoTranscribe, settings.transcribeWhileRecording, let config = model.defaultCloudConfig else {
            return noCaptionsReason(settings: settings)
        }
        let name = config.displayName
        let block = model.cloudLiveBlock
        if model.liveRealtimeOffer != nil, block != .noLiveModel {
            // The panel's "Live with <Provider> realtime" button does what Settings would.
            return String(localized: "\(name) transcribes after Stop. Show a live transcript now with \(name) realtime, or with a local model in Settings.")
        }
        switch block {
        case .noLiveModel:
            return String(localized: "No installed live model supports this recording's language. Download one in Settings › AI Providers › Local AI.")
        case .realtimeUnsupported:
            return String(localized: "\(name) has no realtime transcription. You can show a live transcript with a local model in Settings.")
        case .cloudConsentPending:
            return String(localized: "\(name) realtime starts once sending audio to \(name) (and to its speaker diarizer, if any) is confirmed. Confirm it in a conversation first.")
        case .realtimeConsentPending:
            return String(localized: "\(name) realtime is not confirmed yet. Turn it on in Settings to confirm it.")
        case nil:
            return model.realtimeAvailable(for: config)
                ? String(localized: "\(name) transcribes after Stop. You can show a live transcript with a local model or \(name) realtime in Settings.")
                : String(localized: "\(name) transcribes after Stop. You can show a live transcript with a local model in Settings.")
        }
    }

    /// Why the recording has no live transcript, from `settings`; also why "Catch up" cannot run.
    static func noCaptionsReason(settings: AppSettings) -> String {
        if !settings.autoTranscribe {
            String(localized: "Transcription is off. Turn on Transcribe automatically in Settings › Recording.")
        } else if !settings.transcribeWhileRecording {
            String(localized: "Transcribe while recording is off. Turn it on in Settings › Transcription.")
        } else {
            String(localized: "This engine transcribes after Stop. WhisperKit and Parakeet models, and Apple Speech (macOS 26+), also show the transcript while recording.")
        }
    }

    private func openReasonSettings() {
        if model.currentRecordingSkipsTranscription {
            return
        } else if !model.settings.autoTranscribe {
            model.openSettings(tab: .recording, subTab: "afterRecording")
        } else if !model.settings.transcribeWhileRecording
                    || (model.defaultCloudConfig != nil && model.cloudLiveBlock != .noLiveModel) {
            // A cloud default engine's live source is in Transcription › While recording; a missing live model is
            // downloaded in Local AI, as its reason says.
            model.openSettings(tab: .transcription)
        } else {
            model.openLocalAI(.transcription)
        }
    }
}

/// Vertical bars that follow the louder channel's last peaks (newest on the right), smoothed, while recording and
/// the window is visible; flat while paused, a still shape under Reduce Motion.
struct RecordingWave: View {
    let model: AppModel
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var history = Array(repeating: CGFloat(0), count: Self.count)

    private static let count = 24
    private static let maxHeight: CGFloat = 64

    var body: some View {
        let paused = model.snapshot.state == .paused
        HStack(spacing: 4) {
            ForEach(0..<Self.count, id: \.self) { index in
                Capsule()
                    .fill(paused ? Color.secondary : Color.red)
                    .frame(width: 4, height: max(4, Self.maxHeight * height(index, paused: paused)))
            }
        }
        .frame(height: Self.maxHeight)
        .animation(reduceMotion ? nil : .linear(duration: 0.067), value: history)
        .accessibilityHidden(true)
        // The feed reads only while a view waits in `attach()`.
        .task(id: model.mainWindowVisible) {
            guard model.mainWindowVisible else { return }
            await model.levels.attach()
        }
        .task(id: sampling) {
            while sampling && !Task.isCancelled {
                sample()
                try? await Task.sleep(for: .milliseconds(67))
            }
        }
    }

    /// The bars move only while recording, the window is visible and motion is allowed.
    private var sampling: Bool {
        model.mainWindowVisible && model.snapshot.state != .paused && !reduceMotion
    }

    private func height(_ index: Int, paused: Bool) -> CGFloat {
        if paused { return 0 }
        if reduceMotion { return 0.2 + 0.4 * abs(sin(CGFloat(index) * 0.5)) }
        return history[index]
    }

    /// Adds the louder channel's peak; a fall decays from the last bar so the wave does not flicker.
    private func sample() {
        let level = max(LevelFeed.fraction(model.levels.mic), LevelFeed.fraction(model.levels.system))
        history.removeFirst()
        history.append(max(level, (history.last ?? 0) * 0.8))
    }
}

/// The recording's title (edited in place, saved as it changes), elapsed time, two-channel level meter and capture
/// warnings while a recording is open.
struct RecordingHeader: View {
    let model: AppModel
    /// What the title field shows; `model.recordingTitle` is its trimmed value.
    @State private var titleDraft = ""
    @FocusState private var titleFocused: Bool
    /// The window is visible: only then the clock and the meter update.
    private var live: Bool { model.mainWindowVisible }

    var body: some View {
        let paused = model.snapshot.state == .paused
        VStack(alignment: .leading, spacing: 8) {
            VStack(alignment: .leading, spacing: 10) {
                titleField
                statusRow(paused: paused)
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 10)
            .modifier(GlassCard(cornerRadius: 14))
            if model.snapshot.globalTapFallback {
                Label("This app's audio cannot be isolated, so all system audio is being recorded.",
                      systemImage: "exclamationmark.triangle.fill")
                    .font(.callout)
                    .foregroundStyle(.yellow)
            }
            // Why the screen video ended before the recording, or why the screen could not be turned on.
            if let notice = model.screenRecording.notice {
                Label(notice, systemImage: "exclamationmark.triangle.fill")
                    .font(.callout)
                    .foregroundStyle(.yellow)
            }
            if model.snapshot.silentTapSuspected {
                SilentTapBanner { PrivacySettings.openSystemAudioRecording() }
            }
        }
    }

    /// An input on the card: each change renames the recording; Esc leaves the field. A title set elsewhere (the
    /// card, the calendar suggestion) replaces the text unless only surrounding whitespace differs.
    private var titleField: some View {
        TextField("Add a title", text: $titleDraft)
            .textFieldStyle(.plain)
            .font(.title3.weight(.semibold))
            .focused($titleFocused)
            .onSubmit { model.setRecordingTitle(titleDraft) }
            .onExitCommand { titleFocused = false }
            .onChange(of: titleDraft) { _, draft in model.setRecordingTitle(draft) }
            .onChange(of: model.recordingTitle, initial: true) { _, title in
                if titleDraft.trimmingCharacters(in: .whitespacesAndNewlines) != (title ?? "") {
                    titleDraft = title ?? ""
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 6)
            .background(RoundedRectangle(cornerRadius: 8, style: .continuous).fill(Palette.inputSurface))
            .overlay(
                RoundedRectangle(cornerRadius: 8, style: .continuous)
                    .strokeBorder(Palette.surfaceBorder, lineWidth: 1)
                    .allowsHitTesting(false))
    }

    /// The state icon, elapsed clock and state, the meters, "Catch up", "Mark moment" and the language.
    private func statusRow(paused: Bool) -> some View {
        HStack(spacing: 10) {
            Image(systemName: paused ? "pause.circle.fill" : "record.circle.fill")
                .foregroundStyle(paused ? .orange : .red)
            // The size right after the clock, as " (43 MB)".
            HStack(spacing: 0) {
                if live {
                    TimelineView(.periodic(from: .now, by: 1)) { _ in elapsedText }
                } else {
                    elapsedText
                }
                LiveSizeText(model: model, parenthesized: true)
            }
            Text(paused ? "Paused" : "Recording")
                .foregroundStyle(.secondary)
            if live && !paused {
                // The only flexible item, so the meters get all the room the others leave (a Spacer beside them would
                // take half of it, and the meters would stack while one row fits); 18: the Spacer's 8 and its spacing.
                ChannelMeters(feed: model.levels)
                    .padding(.leading, 18)
                    .frame(maxWidth: .infinity, alignment: .trailing)
            } else {
                Spacer(minLength: 8)
            }
            CatchUpButton(model: model)
            markMomentButton
            languageMenu
        }
    }

    /// Marks the current moment at once; the bookmark fills for a moment to confirm (also for the global shortcut).
    private var markMomentButton: some View {
        let marked = model.momentMarked
        return Button(action: model.markMoment) {
            Label {
                Text("Mark moment")
            } icon: {
                Image(systemName: marked ? "bookmark.fill" : "bookmark")
                    .foregroundStyle(marked ? AnyShapeStyle(Color.accentColor) : AnyShapeStyle(.foreground))
                    .contentTransition(.symbolEffect(.replace))
            }
        }
        .buttonBorderShape(.capsule)
        .disabled(!model.isRecording)
        .help(model.settings.globalMarkHotKeyEnabled
              ? Text("Mark this moment (\(model.settings.globalMarkHotKey.displayString))")
              : Text("Mark this moment"))
    }

    /// Picking a language adds a marker at the current recording time.
    private var languageMenu: some View {
        Menu {
            LanguagePicker(
                title: "Language",
                selection: Binding(get: { model.recordingLanguage }, set: { model.setRecordingLanguage($0) }),
                model: model)
                .pickerStyle(.inline)
                .labelsHidden()
        } label: {
            Label(LanguageOptions.name(model.recordingLanguage), systemImage: "globe")
        }
        .menuStyle(.borderlessButton)
        .fixedSize()
        .foregroundStyle(.secondary)
        .help("Language from now on")
    }

    private var elapsedText: some View {
        let elapsed = model.engine.currentSnapshot().elapsed
        let pattern: Duration.TimeFormatStyle.Pattern = elapsed >= 3_600 ? .hourMinuteSecond : .minuteSecond
        return Text(Duration.seconds(elapsed).formatted(.time(pattern: pattern)))
            .font(.body.monospacedDigit().weight(.semibold))
    }
}

/// The size of the recording's files so far (`AppModel.liveRecordingBytes`), tinted as the library's sizes
/// (`ConversationCard.sizeStyle`); nothing until the first read is back. Its own view, so only it re-renders when the
/// size changes. `parenthesized`: " (43 MB)", the brackets secondary.
private struct LiveSizeText: View {
    let model: AppModel
    var parenthesized = false

    var body: some View {
        if let bytes = model.liveRecordingBytes {
            let size = Text(ConversationCard.sizeText(bytes)).foregroundStyle(ConversationCard.sizeStyle(bytes))
            (parenthesized
                ? Text(verbatim: " (").foregroundStyle(.secondary) + size + Text(verbatim: ")").foregroundStyle(.secondary)
                : size)
                .monospacedDigit()
                .lineLimit(1)
        }
    }
}

/// Mic and system peak bars, from the shared `LevelFeed` (15 Hz while shown): side by side where they fit, else mic
/// over system. One `LevelBar` per channel in both layouts (no hidden copies listening to the feed).
struct ChannelMeters: View {
    let feed: LevelFeed

    var body: some View {
        ChannelMetersLayout {
            label("Mic")
            LevelBar(feed: feed, source: .mic, accessibilityLabel: String(localized: "Mic level"))
            // Shares the "System" key with the App language picker: the word translates the same in every language.
            label("System")
            LevelBar(feed: feed, source: .system, accessibilityLabel: String(localized: "System audio level"))
        }
        .task { await feed.attach() }
    }

    private func label(_ name: LocalizedStringKey) -> some View {
        Text(name)
            .font(.caption2)
            .foregroundStyle(.secondary)
            .lineLimit(1)
            .minimumScaleFactor(0.75)
            .accessibilityHidden(true)
    }
}

/// Mic label, mic bar, system label, system bar: on one row (each label at its text's width, each bar 72 pt) where the
/// proposed width holds it, else mic over system in 110 pt (38 pt labels, the bars the rest).
private struct ChannelMetersLayout: Layout {
    private let labelGap: CGFloat = 6
    private let barHeight: CGFloat = 5
    private let rowBarWidth: CGFloat = 72
    private let rowGap: CGFloat = 12
    private let stackedWidth: CGFloat = 110
    private let stackedLabelWidth: CGFloat = 38
    private let stackedSpacing: CGFloat = 3

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        guard subviews.count == 4 else { return .zero }
        let lineHeight = lineHeight(subviews)
        return if inRow(width: proposal.width, subviews) {
            CGSize(width: rowWidth(subviews), height: lineHeight)
        } else {
            CGSize(width: stackedWidth, height: lineHeight * 2 + stackedSpacing)
        }
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        guard subviews.count == 4 else { return }
        // The proposal the reported size came from, so the layout matches that size (bounds may be pixel-rounded).
        if inRow(width: proposal.width, subviews) {
            var x = bounds.minX
            for index in [0, 2] {
                let labelWidth = subviews[index].sizeThatFits(.unspecified).width
                subviews[index].place(
                    at: CGPoint(x: x, y: bounds.midY), anchor: .leading,
                    proposal: ProposedViewSize(width: labelWidth, height: nil))
                x += labelWidth + labelGap
                subviews[index + 1].place(
                    at: CGPoint(x: x, y: bounds.midY), anchor: .leading,
                    proposal: ProposedViewSize(width: rowBarWidth, height: barHeight))
                x += rowBarWidth + rowGap
            }
        } else {
            let lineHeight = lineHeight(subviews)
            let barWidth = stackedWidth - stackedLabelWidth - labelGap
            for (line, index) in [0, 2].enumerated() {
                let y = bounds.minY + CGFloat(line) * (lineHeight + stackedSpacing) + lineHeight / 2
                subviews[index].place(
                    at: CGPoint(x: bounds.minX, y: y), anchor: .leading,
                    proposal: ProposedViewSize(width: stackedLabelWidth, height: nil))
                subviews[index + 1].place(
                    at: CGPoint(x: bounds.minX + stackedLabelWidth + labelGap, y: y), anchor: .leading,
                    proposal: ProposedViewSize(width: barWidth, height: barHeight))
            }
        }
    }

    /// One row for an unspecified width (the ideal size) or one that holds it.
    private func inRow(width: CGFloat?, _ subviews: Subviews) -> Bool {
        guard let width else { return true }
        return width >= rowWidth(subviews)
    }

    private func rowWidth(_ subviews: Subviews) -> CGFloat {
        let labels = subviews[0].sizeThatFits(.unspecified).width + subviews[2].sizeThatFits(.unspecified).width
        return labels + 2 * (labelGap + rowBarWidth) + rowGap
    }

    /// A label's height, at least a bar's.
    private func lineHeight(_ subviews: Subviews) -> CGFloat {
        max(subviews[0].sizeThatFits(.unspecified).height, subviews[2].sizeThatFits(.unspecified).height, barHeight)
    }
}

/// A capsule peak bar (the track, the level in green) drawn by Core Animation and set by `LevelFeed` directly: SwiftUI
/// bars that read the feed re-laid out and redrew their whole window at 15 Hz (~8 % CPU with the main window open,
/// ~4 % for the pill alone). An accessibility element (level indicator) only with an `accessibilityLabel`.
struct LevelBar: NSViewRepresentable {
    enum Source { case mic, system, louder }

    let feed: LevelFeed
    let source: Source
    var accessibilityLabel: String?

    func makeNSView(context: Context) -> LevelBarView {
        let view = LevelBarView()
        view.feed = feed
        feed.addListener(view) { [weak view, source] mic, system in
            let level = switch source {
            case .mic: mic
            case .system: system
            case .louder: max(mic, system)
            }
            view?.fraction = LevelFeed.fraction(level)
        }
        return view
    }

    func updateNSView(_ view: LevelBarView, context: Context) {
        view.setAccessibilityLabel(accessibilityLabel)
        view.setAccessibilityElement(accessibilityLabel != nil)
    }

    static func dismantleNSView(_ view: LevelBarView, coordinator: ()) {
        view.feed?.removeListener(view)
    }
}

final class LevelBarView: NSView {
    weak var feed: LevelFeed?
    /// 0...1 of the width.
    var fraction: CGFloat = 0 {
        didSet { if fraction != oldValue { placeLayers() } }
    }

    private let track = CALayer()
    private let fill = CALayer()

    override init(frame: NSRect) {
        super.init(frame: frame)
        wantsLayer = true
        layer?.addSublayer(track)
        layer?.addSublayer(fill)
        setAccessibilityRole(.levelIndicator)
        applyColors()
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }

    override func layout() {
        super.layout()
        placeLayers()
    }

    override func viewDidChangeEffectiveAppearance() {
        super.viewDidChangeEffectiveAppearance()
        applyColors()
    }

    override func accessibilityValue() -> Any? {
        String(localized: "\(Int((fraction * 100).rounded())) percent")
    }

    /// Without implicit animations: the bar jumps to each level, as the SwiftUI bars did.
    private func placeLayers() {
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        track.frame = bounds
        track.cornerRadius = bounds.height / 2
        fill.frame = CGRect(x: 0, y: 0, width: bounds.width * fraction, height: bounds.height)
        fill.cornerRadius = min(fill.frame.width, bounds.height) / 2
        CATransaction.commit()
    }

    private func applyColors() {
        effectiveAppearance.performAsCurrentDrawingAppearance {
            track.backgroundColor = NSColor(Palette.hoverFill).cgColor
            fill.backgroundColor = NSColor(Color.green).cgColor
        }
    }
}

/// `ChannelMeters` on one text line, for the card: mic over system, from the shared `LevelFeed`.
private struct MiniMeters: View {
    let feed: LevelFeed

    var body: some View {
        VStack(spacing: 2) {
            LevelBar(feed: feed, source: .mic).frame(height: 3)
            LevelBar(feed: feed, source: .system).frame(height: 3)
        }
        .frame(width: 44)
        .accessibilityHidden(true)
        .task { await feed.attach() }
    }
}

/// The recording indicator's blink: dimmed every other second, without a fade, while `isActive`. A repeating
/// `.pulse` redraws its window every display frame, and over Liquid Glass makes the window server recompose the glass
/// each frame too; this changes one frame per second.
struct RecordingBlink: ViewModifier {
    let isActive: Bool

    func body(content: Content) -> some View {
        if isActive {
            TimelineView(.periodic(from: .now, by: 1)) { context in
                content.opacity(Int(context.date.timeIntervalSinceReferenceDate) % 2 == 0 ? 1 : 0.35)
            }
        } else {
            content
        }
    }
}
