import EchoAudio
import EchoCore
import SwiftUI

/// Whether the pointer is over the pill, from `PillHostingView`'s tracking area.
@MainActor
@Observable
final class PillHover {
    var isHovering = false
}

/// The pill's content: the recording indicator (dot, elapsed time, level meter, a muted mic's glyph, a recorded
/// screen's glyph, a just marked moment's glyph; Pause/Resume, Mark moment, Mute/Unmute, the screen toggle, Stop and
/// Language on hover) or a prompt. Created each time the pill shows, so its clock and meter run
/// only while it is visible.
struct FloatingPillView: View {
    let model: AppModel
    let hover: PillHover
    /// The laid-out size, for the panel.
    let onSize: (CGSize) -> Void
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var expanded = false

    /// The recording indicator's size from Settings; prompts keep one size.
    private var scale: CGFloat { model.pillPrompt == nil ? model.settings.pillSize.scale : 1 }

    var body: some View {
        content
            .padding(.horizontal, 12 * scale)
            .modifier(PillGlass(cornerRadius: 14 * scale))
            // Clear room in the panel for the glass's edge and shadow, which the panel's bounds would cut off.
            .padding(6)
            .fixedSize()
            .gesture(WindowDragGesture())
            .onGeometryChange(for: CGSize.self) { $0.size } action: { onSize($0) }
            // Expands at once, collapses 1 s after the pointer leaves.
            .task(id: hover.isHovering) {
                let hovering = hover.isHovering
                if !hovering {
                    try? await Task.sleep(for: .seconds(1))
                    guard !Task.isCancelled else { return }
                }
                withAnimation(reduceMotion ? nil : Motion.standard) { expanded = hovering }
            }
    }

    @ViewBuilder private var content: some View {
        switch model.pillPrompt {
        case .meetingDetected(let meeting)?: detectedPrompt(meeting)
        case .meetingEnded(let reason, let deadline)?: endPrompt(reason: reason, deadline: deadline)
        case .calendarEvent(let event)?: calendarPrompt(event)
        case nil: indicator
        }
    }

    // MARK: - Recording

    private var indicator: some View {
        let paused = model.snapshot.state == .paused
        let tint: Color = paused ? .orange : .red
        return HStack(spacing: 8 * scale) {
            PillLogo(size: 16 * scale)
            Image(systemName: "circle.fill")
                .font(.system(size: 9 * scale))
                .foregroundStyle(tint)
                .modifier(RecordingBlink(isActive: !paused && !reduceMotion))
                .accessibilityLabel(paused ? "Paused" : "Recording")
            if let name = model.autoStartedAppName {
                Text("Recording \(name)", comment: "Floating pill: the name of the app being recorded")
                    .font(.system(size: 12 * scale, weight: .semibold))
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .frame(maxWidth: 320, alignment: .leading)
            }
            if paused {
                elapsed.foregroundStyle(tint)
            } else {
                TimelineView(.periodic(from: .now, by: 1)) { _ in elapsed }
                PillMeter(feed: model.levels, scale: scale)
            }
            // Expanded, the Mute button shows it.
            if (model.micMuted || model.systemMicMuted) && !expanded {
                Image(systemName: "mic.slash")
                    .font(.system(size: 11 * scale))
                    .foregroundStyle(.yellow)
                    .accessibilityLabel("Microphone muted")
            }
            // Static; expanded, the screen toggle shows it.
            if model.screenRecording.isOn && !expanded {
                Image(systemName: "rectangle.dashed.badge.record")
                    .font(.system(size: 11 * scale))
                    .foregroundStyle(Palette.screenRecording)
                    .accessibilityLabel("Screen recorded")
            }
            // A moment just marked (the global shortcut): confirmed here too; expanded, the Mark moment button shows it.
            if model.momentMarked && !expanded {
                Image(systemName: "bookmark.fill")
                    .font(.system(size: 11 * scale))
                    .foregroundStyle(Color.accentColor)
                    .accessibilityLabel("Moment marked")
            }
            if expanded {
                controls(paused: paused)
                    .transition(.opacity)
            }
        }
        .frame(height: 28 * scale)
    }

    private var elapsed: some View {
        let seconds = model.engine.currentSnapshot().elapsed
        let pattern: Duration.TimeFormatStyle.Pattern = seconds >= 3_600 ? .hourMinuteSecond : .minuteSecond
        return Text(Duration.seconds(seconds).formatted(.time(pattern: pattern)))
            .font(.system(size: 12 * scale, weight: .semibold).monospacedDigit())
    }

    private func controls(paused: Bool) -> some View {
        let muted = model.micMuted || model.systemMicMuted
        return HStack(spacing: 12 * scale) {
            Button(action: model.togglePause) {
                Label(paused ? "Resume" : "Pause", systemImage: paused ? "play.fill" : "pause.fill")
            }
            .help(paused ? "Resume recording" : "Pause recording")
            Button(action: model.markMoment) {
                Label("Mark moment", systemImage: "bookmark.fill")
            }
            .foregroundStyle(model.momentMarked ? AnyShapeStyle(Color.accentColor) : AnyShapeStyle(.foreground))
            .help("Mark this moment")
            Button(action: model.toggleMicMute) {
                Label(model.micMuted ? "Unmute microphone" : "Mute microphone",
                      systemImage: muted ? "mic.slash.fill" : "mic.fill")
            }
            .foregroundStyle(muted ? AnyShapeStyle(.yellow) : AnyShapeStyle(.foreground))
            // Not `.disabled`, as in `RecordingCard`: the toggle is a no-op while the system mutes the mic.
            .help(model.systemMicMuted ? "Microphone muted in system settings"
                  : model.micMuted ? "Unmute microphone" : "Mute microphone")
            screenToggle(paused: paused)
            Button(action: model.stopRecording) {
                Label("Stop", systemImage: "stop.fill")
            }
            .help("Stop recording")
            Menu {
                LanguagePicker(
                    title: "Language",
                    selection: Binding(get: { model.recordingLanguage }, set: { model.setRecordingLanguage($0) }),
                    model: model)
                    .pickerStyle(.inline)
                    .labelsHidden()
            } label: {
                // AppKit draws this menu's label and ignores `.font`, so the symbol comes sized.
                Label {
                    Text("Language")
                } icon: {
                    if let globe = NSImage(systemSymbolName: "globe", accessibilityDescription: nil)?
                        .withSymbolConfiguration(.init(pointSize: 13 * scale, weight: .regular)) {
                        Image(nsImage: globe)
                    }
                }
            }
            .menuStyle(.borderlessButton)
            .menuIndicator(.hidden)
            .fixedSize()
            .help("Language from now on")
        }
        .labelStyle(.iconOnly)
        .font(.system(size: 13 * scale))
        .buttonStyle(RowIconButtonStyle())
    }

    /// Opens the screen source chooser in the main window, whose pick turns the screen on, or turns it off; any number
    /// of times, not while paused, nor once the video ended on an error.
    private func screenToggle(paused: Bool) -> some View {
        let screen = model.screenRecording
        let on = screen.isOn
        return Button(action: model.toggleScreenRecording) {
            Label(on ? "Stop recording the screen" : "Record the screen",
                  systemImage: on ? "rectangle.dashed.badge.record" : "rectangle.dashed")
        }
        .disabled(!on && (paused || !screen.canStartDuringRecording))
        .help(on ? "Stop recording the screen"
              : !screen.canStartDuringRecording ? "The screen recording stopped on an error"
              : paused ? "Resume the recording to record the screen" : "Record the screen from now on")
    }

    // MARK: - Prompts

    /// A browser shows its web service's name once the browser's front window title matched (`AppModel+WebMeetings`).
    private func detectedPrompt(_ meeting: DetectedMeeting) -> some View {
        let name = model.detectedMeetingName(meeting)
        return HStack(spacing: 10) {
            PillLogo(size: 32)
            VStack(alignment: .leading, spacing: 8) {
                Text("\(name) call detected — Record?")
                    .font(.callout.weight(.semibold))
                HStack(spacing: 8) {
                    Button("Record") { model.recordDetectedMeeting() }
                        .buttonStyle(.borderedProminent)
                        .tint(.red)
                    Button("Not now", action: model.dismissMeetingPrompt)
                    // A browser only on a strict web service match: any web page using the mic would record.
                    if model.alwaysBehaviorKey(for: meeting) != nil {
                        Button("Always for \(name)") { model.recordDetectedMeeting(always: true) }
                    }
                }
                .controlSize(.small)
            }
        }
        .padding(.vertical, 10)
    }

    /// The title comes from the invite: one line, truncated, so a long one cannot widen the pill.
    private func calendarPrompt(_ event: CalendarEvent) -> some View {
        HStack(spacing: 10) {
            PillLogo(size: 32)
            VStack(alignment: .leading, spacing: 8) {
                Text("\(event.title) is starting", comment: "Floating pill: a calendar event's title")
                    .font(.callout.weight(.semibold))
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .frame(maxWidth: 320, alignment: .leading)
                HStack(spacing: 8) {
                    Button("Record", action: model.recordCalendarEvent)
                        .buttonStyle(.borderedProminent)
                        .tint(.red)
                    if event.link != nil {
                        Button("Join", action: model.joinCalendarEvent)
                    }
                    Button("Not now", action: model.dismissCalendarPrompt)
                }
                .controlSize(.small)
            }
        }
        .padding(.vertical, 10)
    }

    /// The default action is Stop: the recording stops when the countdown ends.
    private func endPrompt(reason: MeetingEndMonitor.Reason, deadline: Date) -> some View {
        HStack(spacing: 10) {
            PillLogo(size: 32)
            VStack(alignment: .leading, spacing: 8) {
                Text(model.endPromptQuestion(for: reason))
                    .font(.callout.weight(.semibold))
                TimelineView(.periodic(from: .now, by: 1)) { context in
                    let left = max(0, Int(deadline.timeIntervalSince(context.date).rounded(.up)))
                    Text("Stopping in \(left) s")
                        .font(.caption.monospacedDigit())
                        .foregroundStyle(.secondary)
                }
                HStack(spacing: 8) {
                    Button("Keep recording", action: model.keepRecording)
                    Button("Stop now", action: model.stopFromEndPrompt)
                        .buttonStyle(.borderedProminent)
                        .tint(.red)
                }
                .controlSize(.small)
            }
        }
        .padding(.vertical, 10)
    }
}

/// The app logo, so the pill reads as EchoDiar's over other apps.
private struct PillLogo: View {
    let size: CGFloat

    var body: some View {
        if let logo = AboutInfo.logo {
            Image(nsImage: logo)
                .resizable()
                .interpolation(.high)
                .frame(width: size, height: size)
                .accessibilityHidden(true)
        }
    }
}

/// The louder channel's peak, from the shared `LevelFeed` (15 Hz while shown).
private struct PillMeter: View {
    let feed: LevelFeed
    let scale: CGFloat

    var body: some View {
        LevelBar(feed: feed, source: .louder)
            .frame(width: 28 * scale, height: 4 * scale)
            .accessibilityHidden(true)
            .task { await feed.attach() }
    }
}

/// The pill floats over other apps in a clear panel: Liquid Glass on macOS 26+ (unless `--force-fallbacks`), a
/// material otherwise. Not `GlassCard`, whose solid surface is for the main window.
private struct PillGlass: ViewModifier {
    let cornerRadius: CGFloat

    func body(content: Content) -> some View {
        if #available(macOS 26, *), PlatformFeatures.liquidGlass {
            content.glassEffect(.regular, in: .rect(cornerRadius: cornerRadius))
        } else {
            content.background(.regularMaterial, in: RoundedRectangle(cornerRadius: cornerRadius, style: .continuous))
        }
    }
}

private extension PillSize {
    /// Multiplies the indicator's metrics; `small` is the original look.
    var scale: CGFloat {
        switch self {
        case .small: 1
        case .medium: 1.25
        case .large: 1.5
        }
    }
}
