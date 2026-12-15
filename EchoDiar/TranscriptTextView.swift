import AppKit
import EchoCore
import EchoTranscribe
import SwiftUI

/// A transcript laid out for `TranscriptTextView`: its `TranscriptDocument` and the styled text made from it. Built
/// off the main thread when a conversation opens; `@unchecked Sendable` because `string` is an immutable
/// `NSAttributedString` that nothing changes after `init`.
struct TranscriptText: @unchecked Sendable {
    /// The transcript this text was built from, to build it again only when it changed.
    let transcript: Transcript
    let document: TranscriptDocument
    let string: NSAttributedString
    /// Per entry: its speaker's color, for the speaking indicator.
    let colors: [NSColor]
    /// Per entry: the width of its timestamp, to center the speaking indicator under it.
    let timeWidths: [CGFloat]
    /// Entry index of each segment id.
    let indexByID: [UUID: Int]
    /// There is audio to play: the timestamps and names are links and the context menu has "Play from here".
    let playable: Bool

    /// Per segment: the timestamp (secondary, plays from the segment start), the speaker dot in the speaker's color
    /// and the name (semibold, also plays), then the text below them, indented past the timestamp like the old rows.
    /// Without audio (`playable` false), the timestamp and name are plain text.
    nonisolated init(_ transcript: Transcript, playable: Bool) {
        let style = TranscriptTextStyle.self
        let document = TranscriptDocument(segments: transcript.segments) {
            TranscriptView.displayName(for: $0.speaker, in: transcript)
        }
        let paragraph = NSMutableParagraphStyle()
        paragraph.firstLineHeadIndent = 0
        paragraph.headIndent = style.gutter
        paragraph.paragraphSpacing = style.paragraphSpacing
        let string = NSMutableAttributedString(string: document.text, attributes: [
            .font: style.bodyFont, .foregroundColor: NSColor.labelColor, .paragraphStyle: paragraph,
        ])
        let playHelp = String(localized: "Play from here")
        var speakerColors: [String: NSColor] = [:]
        var colors: [NSColor] = []
        var timeWidths: [CGFloat] = []
        var indexByID: [UUID: Int] = [:]
        colors.reserveCapacity(document.entries.count)
        timeWidths.reserveCapacity(document.entries.count)
        for (entry, segment) in zip(document.entries, transcript.segments) {
            let color = speakerColors[segment.speaker] ?? NSColor(TranscriptView.color(for: segment.speaker))
            speakerColors[segment.speaker] = color
            let link: [NSAttributedString.Key: Any] = playable
                ? [.link: URL(string: "\(style.linkScheme)://\(entry.index)") as Any, .toolTip: playHelp]
                : [:]
            // The header and its line separator in the caption font, so the header line stays caption-high.
            string.addAttribute(.font, value: style.captionFont, range: NSRange(
                location: entry.headerRange.location, length: entry.bodyRange.location - entry.headerRange.location))
            string.addAttributes([.font: style.timeFont, .foregroundColor: NSColor.secondaryLabelColor]
                .merging(link) { $1 }, range: entry.timeRange)
            // "  ● ": the first space widens so the dot starts where the text below starts.
            let timeWidth = style.width(entry.time, font: style.timeFont)
            let gapStart = NSMaxRange(entry.timeRange)
            let spaces = style.width("  ", font: style.captionFont)
            string.addAttribute(.kern, value: max(0, style.gutter - timeWidth - spaces),
                                range: NSRange(location: gapStart, length: 1))
            string.addAttribute(.foregroundColor, value: color, range: NSRange(location: gapStart + 2, length: 1))
            string.addAttributes([.font: style.nameFont].merging(link) { $1 }, range: entry.nameRange)
            string.addAttribute(.transcriptSegment, value: entry.index, range: NSRange(
                location: entry.headerRange.location,
                length: NSMaxRange(entry.bodyRange) - entry.headerRange.location))
            colors.append(color)
            timeWidths.append(timeWidth)
            indexByID[entry.id] = entry.index
        }
        self.transcript = transcript
        self.document = document
        self.string = string
        self.colors = colors
        self.timeWidths = timeWidths
        self.indexByID = indexByID
        self.playable = playable
    }

    /// Where the transcript search finds `query` (`SearchText.find`), in the segments' bodies only, in order.
    nonisolated func searchMatches(_ query: String) -> [NSRange] {
        let string = document.text as NSString
        let bodies = document.entries.map { string.substring(with: $0.bodyRange) }
        return SearchText.find(query, in: bodies).map { match in
            let range = NSRange(match.range, in: bodies[match.text])
            return NSRange(location: document.entries[match.text].bodyRange.location + range.location,
                           length: range.length)
        }
    }
}

extension NSAttributedString.Key {
    /// The entry index of the segment a paragraph shows, read by its layout fragment.
    fileprivate static let transcriptSegment = NSAttributedString.Key("EchoDiar.transcriptSegment")
}

/// Fonts and spacing of the transcript text, close to the old segment rows: body text, caption headers, 14 pt from
/// the card's sides (4 outside the row fill, 10 inside it), 14 pt between segments.
private enum TranscriptTextStyle {
    static let linkScheme = "echodiar-seg"
    // Fonts are immutable; the text is built off the main thread.
    nonisolated(unsafe) static let bodyFont = NSFont.preferredFont(forTextStyle: .body)
    nonisolated(unsafe) static let captionFont = NSFont.preferredFont(forTextStyle: .caption1)
    nonisolated(unsafe) static let timeFont = NSFont.monospacedDigitSystemFont(
        ofSize: captionFont.pointSize, weight: .regular)
    nonisolated(unsafe) static let nameFont = NSFont.systemFont(ofSize: captionFont.pointSize, weight: .semibold)
    /// Where the text starts: past a "00:00" timestamp and the old rows' 10 pt column spacing.
    static let gutter = width("00:00", font: timeFont) + 10
    static let paragraphSpacing: CGFloat = 14
    static let inset = NSSize(width: 14, height: 16)
    /// How far the active segment's fill reaches past its text.
    static let fillPadding = NSSize(width: 10, height: 6)
    static let fillRadius: CGFloat = 10

    /// The typographic width of `text` in `font` (Core Text, safe off the main thread).
    static func width(_ text: String, font: NSFont) -> CGFloat {
        let line = CTLineCreateWithAttributedString(NSAttributedString(string: text, attributes: [.font: font]))
        return CGFloat(CTLineGetTypographicBounds(line, nil, nil, nil))
    }
}

/// The saved transcript as one read-only text, so a drag selects across segments and ⌘C copies "Name [mm:ss]: text"
/// lines. A click on a timestamp or a name plays from the segment start, as does "Play from here" in the context
/// menu. Redrawn when the play head enters another segment, not at every tick. While playing, the text follows the
/// play head: Play scrolls to its segment, and so does each next segment, until the user scrolls away (or jumps to a
/// search result); the next Play, or a click on a timestamp, follows again. The search's matches are highlighted, the
/// current one stronger and scrolled to.
struct TranscriptTextView: View {
    let text: TranscriptText
    let playback: PlaybackController
    @Binding var scrollTarget: UUID?
    /// The transcript search's matches in `text.document.text`, and the index of the current one.
    var matches: [NSRange] = []
    var currentMatch: Int?
    /// The space above the text at the top of the scroll view; nil keeps the usual one.
    var topInset: CGFloat?

    var body: some View {
        TranscriptTextRepresentable(
            text: text, active: playback.activeSegmentID, playing: playback.isPlaying, scrollTarget: $scrollTarget,
            matches: matches, currentMatch: currentMatch,
            topInset: topInset ?? TranscriptTextStyle.inset.height
        ) { playback.play(from: $0) }
    }
}

/// The TextKit 2 text view in its scroll view; `TranscriptTextCoordinator` does the work.
private struct TranscriptTextRepresentable: NSViewRepresentable {
    let text: TranscriptText
    let active: UUID?
    let playing: Bool
    @Binding var scrollTarget: UUID?
    let matches: [NSRange]
    let currentMatch: Int?
    let topInset: CGFloat
    let play: (Double) -> Void

    func makeCoordinator() -> TranscriptTextCoordinator { TranscriptTextCoordinator() }

    func makeNSView(context: Context) -> NSScrollView { context.coordinator.makeScrollView() }

    func updateNSView(_ scrollView: NSScrollView, context: Context) {
        let target = $scrollTarget
        context.coordinator.update(
            text: text, active: active, playing: playing, scrollTarget: scrollTarget,
            matches: matches, currentMatch: currentMatch, topInset: topInset, play: play
        ) {
            // Not during the view update; nil again, so the same citation scrolls the next time too.
            Task { @MainActor in target.wrappedValue = nil }
        }
    }

    static func dismantleNSView(_ scrollView: NSScrollView, coordinator: TranscriptTextCoordinator) {
        coordinator.stop()
    }
}

/// Builds the text view, applies each update (new text, active segment, playing, citation) and handles link clicks,
/// the context menu and following the play head.
@MainActor
private final class TranscriptTextCoordinator: NSObject, NSTextViewDelegate {
    private var textView: TranscriptNSTextView?
    private var scrollView: NSScrollView?
    private var text: TranscriptText?
    private let highlight = SegmentHighlight()
    private var playing = false
    /// The text scrolls to each next segment while playing; off once the user scrolls.
    private var following = false
    private var play: (Double) -> Void = { _ in }
    /// The waveform under the active segment's timestamp while it plays.
    private let indicator = NSImageView()
    private var observers: [any NSObjectProtocol] = []
    private var lastWidth: CGFloat = 0
    private var indicatorPending = false
    /// The search's matches and current match as highlighted now.
    private var matches: [NSRange] = []
    private var currentMatch: Int?
    /// The match last scrolled to, so only a new current match scrolls.
    private var scrolledMatch: NSRange?

    func makeScrollView() -> NSScrollView {
        let textView = TranscriptNSTextView(usingTextLayoutManager: true)
        textView.isEditable = false
        textView.isSelectable = true
        textView.isRichText = true
        textView.allowsUndo = false
        textView.importsGraphics = false
        textView.usesFontPanel = false
        textView.drawsBackground = false
        textView.displaysLinkToolTips = false
        // The storage's colors stay; no underline.
        textView.linkTextAttributes = [.cursor: NSCursor.pointingHand]
        textView.textContainerInset = TranscriptTextStyle.inset
        textView.isVerticallyResizable = true
        textView.isHorizontallyResizable = false
        textView.autoresizingMask = [.width]
        textView.maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: .greatestFiniteMagnitude)
        textView.textContainer?.widthTracksTextView = true
        textView.textContainer?.lineFragmentPadding = 0
        textView.textContainer?.size.height = .greatestFiniteMagnitude
        textView.delegate = self
        #if DEBUG
        if textView.textLayoutManager?.delegate != nil {
            AppLog.debug("app", "the transcript text view's layout manager already had a delegate")
        }
        #endif
        textView.textLayoutManager?.delegate = highlight
        textView.onUserScroll = { [weak self] in self?.following = false }
        textView.postsFrameChangedNotifications = true

        let scrollView = NSScrollView()
        scrollView.hasVerticalScroller = true
        // No scroller (nor its track, with "Show scroll bars: Always") until the text overflows.
        scrollView.autohidesScrollers = true
        scrollView.drawsBackground = false
        scrollView.contentView.drawsBackground = false
        scrollView.contentView.postsBoundsChangedNotifications = true
        scrollView.documentView = textView

        indicator.isHidden = true
        indicator.setAccessibilityElement(false)
        textView.addSubview(indicator)

        let center = NotificationCenter.default
        // The scroller dragged; wheels and trackpads go through `onUserScroll`. Scrolls made here post neither.
        observers.append(center.addObserver(
            forName: NSScrollView.willStartLiveScrollNotification, object: scrollView, queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated { self?.following = false }
        })
        // A new width wraps the text again: the indicator moves with its segment.
        observers.append(center.addObserver(
            forName: NSView.frameDidChangeNotification, object: textView, queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated { self?.widthMayHaveChanged() }
        })
        // Any scroll: the indicator shows only while its segment is in the viewport.
        observers.append(center.addObserver(
            forName: NSView.boundsDidChangeNotification, object: scrollView.contentView, queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self, self.playing else { return }
                self.updateIndicatorLater()
            }
        })
        #if DEBUG
        observers.append(center.addObserver(
            forName: NSTextView.didSwitchToNSLayoutManagerNotification, object: textView, queue: .main
        ) { _ in
            AppLog.debug("app", "the transcript text view fell back to TextKit 1 (something read its layoutManager)")
        })
        #endif
        self.textView = textView
        self.scrollView = scrollView
        return scrollView
    }

    func stop() {
        observers.forEach(NotificationCenter.default.removeObserver)
        observers = []
    }

    /// Same rules as the old segment list: Play (or a click on a segment) follows the play head, the user's own
    /// scrolling, a citation and a search result stop following, and a citation scrolls its segment to the middle.
    func update(text: TranscriptText, active: UUID?, playing: Bool, scrollTarget: UUID?,
                matches: [NSRange], currentMatch: Int?, topInset: CGFloat,
                play: @escaping (Double) -> Void, clearTarget: () -> Void) {
        self.play = play
        textView?.topInset = topInset
        let textChanged = apply(text)
        let index = active.flatMap { text.indexByID[$0] }
        let activeChanged = index != highlight.index
        if activeChanged || textChanged { setActive(index) }
        let playingChanged = playing != self.playing
        self.playing = playing
        if playingChanged { following = playing }
        if activeChanged || playingChanged { follow() }
        updateIndicator()
        if textChanged || matches != self.matches || currentMatch != self.currentMatch {
            highlight(matches, current: currentMatch)
        }
        let match = currentMatch.flatMap { matches.indices.contains($0) ? matches[$0] : nil }
        if let match, match != scrolledMatch {
            following = false
            // After this update's layout, as a citation.
            DispatchQueue.main.async { [weak self] in
                MainActor.assumeIsolated { self?.scroll(toMatch: match) }
            }
        }
        scrolledMatch = match
        if let scrollTarget {
            following = false
            clearTarget()
            // After this update's layout, so the first citation of a just-opened transcript lands too.
            DispatchQueue.main.async { [weak self] in
                MainActor.assumeIsolated {
                    guard let self, let index = self.text?.indexByID[scrollTarget] else { return }
                    self.scroll(toCenter: index, animated: false)
                }
            }
        }
    }

    // MARK: - Text

    /// Puts `text` into the storage; true when the shown text changed. A rename changes only the names; anything else
    /// (a version switch, a new transcription) replaces the text, keeping the scroll position.
    private func apply(_ new: TranscriptText) -> Bool {
        guard let textView, let storage = textView.textStorage else { return false }
        defer {
            text = new
            textView.document = new.document
        }
        guard let old = text else {
            storage.setAttributedString(new.string)
            return true
        }
        if old.document == new.document, old.playable == new.playable { return false }
        let origin = scrollView?.contentView.bounds.origin
        if old.playable == new.playable, Self.onlyNamesDiffer(old.document, new.document) {
            let selection = textView.selectedRange()
            storage.beginEditing()
            for (before, after) in zip(old.document.entries, new.document.entries).reversed()
            where before.name != after.name {
                storage.replaceCharacters(in: before.nameRange,
                                          with: new.string.attributedSubstring(from: after.nameRange))
            }
            storage.endEditing()
            let start = Self.map(selection.location, from: old.document, to: new.document)
            let end = Self.map(NSMaxRange(selection), from: old.document, to: new.document)
            textView.setSelectedRange(NSRange(location: start, length: max(0, end - start)))
        } else {
            storage.setAttributedString(new.string)
            textView.setSelectedRange(NSRange(location: 0, length: 0))
        }
        if let origin, let scrollView {
            scrollView.contentView.scroll(to: origin)
            scrollView.reflectScrolledClipView(scrollView.contentView)
        }
        return true
    }

    /// Same segments with the same times and texts: only speaker names changed.
    private static func onlyNamesDiffer(_ old: TranscriptDocument, _ new: TranscriptDocument) -> Bool {
        guard old.entries.count == new.entries.count else { return false }
        let oldText = old.text as NSString, newText = new.text as NSString
        return zip(old.entries, new.entries).allSatisfy { before, after in
            before.id == after.id && before.time == after.time
                && oldText.substring(with: before.bodyRange) == newText.substring(with: after.bodyRange)
        }
    }

    /// An offset in `old` moved to the same place in `new` when only names differ: before its entry's name it keeps
    /// its distance from the header start, after it its distance from the name end, inside it is clamped to the name.
    private static func map(_ offset: Int, from old: TranscriptDocument, to new: TranscriptDocument) -> Int {
        guard let before = old.segment(at: offset), before.index < new.entries.count else {
            return min(offset, (new.text as NSString).length)
        }
        let after = new.entries[before.index]
        if offset >= NSMaxRange(before.nameRange) {
            return NSMaxRange(after.nameRange) + offset - NSMaxRange(before.nameRange)
        }
        if offset >= before.nameRange.location {
            return min(NSMaxRange(after.nameRange), after.nameRange.location + offset - before.nameRange.location)
        }
        return after.headerRange.location + offset - before.headerRange.location
    }

    // MARK: - Active segment

    /// Moves the fill: only the old and the new segment's fragments are laid out again.
    private func setActive(_ index: Int?) {
        let old = highlight.index
        highlight.index = index
        guard let layout = textView?.textLayoutManager else { return }
        for changed in Set([old, index]).compactMap({ $0 }) {
            if let range = textRange(of: changed) { layout.invalidateLayout(for: range) }
        }
        layout.textViewportLayoutController.layoutViewport()
    }

    /// The waveform under the playing segment's timestamp, in its speaker's color; still under Reduce Motion. Hidden
    /// while the segment is out of the viewport, so the text before it is never laid out for it.
    private func updateIndicator() {
        guard let text, let index = highlight.index, playing, let frame = viewportFrame(of: index) else {
            indicator.isHidden = true
            indicator.removeAllSymbolEffects()
            return
        }
        if indicator.image == nil {
            indicator.image = NSImage(systemSymbolName: "waveform", accessibilityDescription: nil)?
                .withSymbolConfiguration(.init(pointSize: TranscriptTextStyle.captionFont.pointSize, weight: .regular))
        }
        indicator.contentTintColor = text.colors[index]
        let size = indicator.image?.size ?? .zero
        // Under the header line, beside the text's first line.
        let lines = frame.lines
        let lineMidY = lines.count > 1
            ? lines[1].typographicBounds.midY
            : (lines.first?.typographicBounds.maxY ?? 0) + size.height / 2
        indicator.frame = NSRect(
            x: frame.rect.minX + text.timeWidths[index] / 2 - size.width / 2,
            y: frame.rect.minY + lineMidY - size.height / 2,
            width: size.width, height: size.height)
        if indicator.isHidden {
            indicator.isHidden = false
            indicator.removeAllSymbolEffects()
            if !NSWorkspace.shared.accessibilityDisplayShouldReduceMotion {
                indicator.addSymbolEffect(.variableColor.iterative, options: .repeating)
            }
        }
    }

    private func widthMayHaveChanged() {
        guard let width = textView?.frame.width, width != lastWidth else { return }
        lastWidth = width
        updateIndicatorLater()
    }

    /// After the text view has wrapped its text for the new width or scrolled, once per run loop turn (a live resize
    /// or a scroll changes the frame or the bounds at every step).
    private func updateIndicatorLater() {
        guard !indicatorPending else { return }
        indicatorPending = true
        DispatchQueue.main.async { [weak self] in
            MainActor.assumeIsolated {
                guard let self else { return }
                self.indicatorPending = false
                self.updateIndicator()
            }
        }
    }

    // MARK: - Search

    /// Hands the matches to the segments' fragments, which draw them (`SegmentFragment`).
    private func highlight(_ new: [NSRange], current: Int?) {
        guard let text else { return }
        var bySegment: [Int: [SegmentHighlight.Match]] = [:]
        for (index, match) in new.enumerated() {
            guard let entry = text.document.segment(at: match.location) else { continue }
            bySegment[entry.index, default: []].append(SegmentHighlight.Match(
                range: NSRange(location: match.location - entry.headerRange.location, length: match.length),
                current: index == current))
        }
        highlight.matches = bySegment
        matches = new
        currentMatch = current
        // The fragments read the marks as they draw: draw the ones on screen again (a fragment whose frame stays the
        // same is not drawn again by itself).
        var views = textView?.subviews ?? []
        while let view = views.popLast() {
            view.needsDisplay = true
            views += view.subviews
        }
    }

    /// Scrolls the match's lines to the middle of the view unless they are in view. From its segment's exact frame, as
    /// a citation: the text's own segment rects can still be estimated far into a long text.
    private func scroll(toMatch match: NSRange) {
        guard let scrollView, let entry = text?.document.segment(at: match.location),
              let (rect, lines) = exactFrame(of: entry.index)
        else { return }
        let start = match.location - entry.headerRange.location, end = start + match.length
        let bounds = lines.filter { NSMaxRange($0.characterRange) > start && $0.characterRange.location < end }
            .map(\.typographicBounds)
        guard let first = bounds.first, let last = bounds.last else { return }
        let frame = CGRect(x: rect.minX, y: rect.minY + first.minY, width: rect.width, height: last.maxY - first.minY)
        let visible = scrollView.contentView.bounds
        if frame.minY >= visible.minY && frame.maxY <= visible.maxY { return }
        scroll(toCenter: frame, animated: !NSWorkspace.shared.accessibilityDisplayShouldReduceMotion)
    }

    // MARK: - Scrolling

    /// While following, scrolls the playing segment to the middle when it is not fully in view. Out of the viewport it
    /// is not in view, so only a segment that has to be scrolled to gets the exact layout.
    private func follow() {
        guard playing, following, let index = highlight.index, let visible = scrollView?.contentView.bounds
        else { return }
        if let frame = viewportFrame(of: index)?.rect, visible.contains(frame) { return }
        scroll(toCenter: index, animated: !NSWorkspace.shared.accessibilityDisplayShouldReduceMotion)
    }

    /// Scrolls the segment to the middle of the view (its top when taller than the view).
    private func scroll(toCenter index: Int, animated: Bool) {
        guard let frame = exactFrame(of: index)?.rect else { return }
        scroll(toCenter: frame, animated: animated)
    }

    /// Scrolls `frame`, laid out exactly, to the middle of the view (its top when taller than the view).
    private func scroll(toCenter frame: CGRect, animated: Bool) {
        guard let textView, let scrollView else { return }
        // The layout up to the frame is exact now; let the view's height include it (far into a long text, `sizeToFit`
        // can still give the old estimate).
        textView.sizeToFit()
        let height = frame.maxY + TranscriptTextStyle.inset.height
        if textView.frame.height < height { textView.setFrameSize(NSSize(width: textView.frame.width, height: height)) }
        let clip = scrollView.contentView
        let visible = clip.bounds
        var y = frame.height > visible.height
            ? frame.minY - TranscriptTextStyle.fillPadding.height
            : frame.midY - visible.height / 2
        y = max(0, min(y, textView.frame.height - visible.height))
        let origin = NSPoint(x: visible.minX, y: y)
        if animated {
            NSAnimationContext.runAnimationGroup { context in
                context.duration = 0.25
                context.timingFunction = CAMediaTimingFunction(name: .easeInEaseOut)
                clip.animator().setBoundsOrigin(origin)
            } completionHandler: { [weak self] in
                MainActor.assumeIsolated { self?.updateIndicatorLater() }
            }
        } else {
            clip.scroll(to: origin)
        }
        scrollView.reflectScrolledClipView(clip)
    }

    // MARK: - Geometry

    /// The segment's text range, from its header start to its body end.
    private func textRange(of index: Int) -> NSTextRange? {
        guard let text, index < text.document.entries.count else { return nil }
        let entry = text.document.entries[index]
        return textRange(for: NSRange(location: entry.headerRange.location,
                                      length: NSMaxRange(entry.bodyRange) - entry.headerRange.location))
    }

    /// `range` of the storage as a text range; nil past its end.
    private func textRange(for range: NSRange) -> NSTextRange? {
        guard let storage = textView?.textContentStorage, NSMaxRange(range) <= (textView?.textStorage?.length ?? 0)
        else { return nil }
        let start = storage.documentRange.location
        guard let from = storage.location(start, offsetBy: range.location),
              let to = storage.location(start, offsetBy: NSMaxRange(range))
        else { return nil }
        return NSTextRange(location: from, end: to)
    }

    /// The segment's fragment frame in the text view and its lines (in the fragment's coordinates), laid out from the
    /// start of the text so the frame is exact, not estimated. Costly far into a long text: only to scroll to it.
    private func exactFrame(of index: Int) -> (rect: CGRect, lines: [NSTextLineFragment])? {
        guard let layout = textView?.textLayoutManager, let range = textRange(of: index),
              let upTo = NSTextRange(location: layout.documentRange.location, end: range.endLocation)
        else { return nil }
        layout.ensureLayout(for: upTo)
        return fragmentFrame(at: range.location)
    }

    /// As `exactFrame(of:)`, but only when the segment is in the viewport (the visible rect and the bit around it the
    /// text view lays out), nil otherwise. Lays out the viewport only, never the text before it; the viewport's
    /// fragments are where they are drawn, so the frame is exact too.
    private func viewportFrame(of index: Int) -> (rect: CGRect, lines: [NSTextLineFragment])? {
        guard let controller = textView?.textLayoutManager?.textViewportLayoutController,
              let range = textRange(of: index)
        else { return nil }
        controller.layoutViewport()
        guard let viewport = controller.viewportRange, viewport.intersects(range) else { return nil }
        return fragmentFrame(at: range.location)
    }

    /// The frame, in the text view, and the lines of the fragment at `location`, as laid out now.
    private func fragmentFrame(at location: any NSTextLocation) -> (rect: CGRect, lines: [NSTextLineFragment])? {
        guard let textView, let fragment = textView.textLayoutManager?.textLayoutFragment(for: location) else {
            return nil
        }
        let origin = textView.textContainerOrigin
        return (fragment.layoutFragmentFrame.offsetBy(dx: origin.x, dy: origin.y), fragment.textLineFragments)
    }

    // MARK: - NSTextViewDelegate

    /// A timestamp or a name: plays from the segment start and follows the play head again.
    func textView(_ textView: NSTextView, clickedOnLink link: Any, at charIndex: Int) -> Bool {
        let url = (link as? URL) ?? (link as? String).flatMap(URL.init(string:))
        guard let url, url.scheme == TranscriptTextStyle.linkScheme, let index = url.host.flatMap(Int.init),
              let text, index < text.document.entries.count
        else { return false }
        playFrom(text.document.entries[index].start)
        return true
    }

    /// The standard menu (Copy, Look Up…) with "Play from here" first, for the segment under the click; without it
    /// when there is no audio to play.
    func textView(_ view: NSTextView, menu: NSMenu, for event: NSEvent, at charIndex: Int) -> NSMenu? {
        guard let text, text.playable, let entry = text.document.segment(at: charIndex) else { return menu }
        // A copy: the proposed menu may be shared between clicks.
        let menu = menu.copy() as? NSMenu ?? menu
        let item = NSMenuItem(title: String(localized: "Play from here"), action: #selector(playFromMenu(_:)),
                              keyEquivalent: "")
        item.target = self
        item.representedObject = entry.start
        menu.insertItem(item, at: 0)
        menu.insertItem(.separator(), at: 1)
        return menu
    }

    @objc private func playFromMenu(_ sender: NSMenuItem) {
        guard let start = sender.representedObject as? Double else { return }
        playFrom(start)
    }

    /// As a click on the old rows: follow again, then play.
    private func playFrom(_ start: Double) {
        following = true
        play(start)
    }
}

/// The active segment's index, read by the fragments as they draw, and the layout manager's delegate that makes
/// those fragments. Touched on the main thread only (TextKit 2 lays out a text view's text there).
private final class SegmentHighlight: NSObject, NSTextLayoutManagerDelegate, @unchecked Sendable {
    /// A search match in its segment's paragraph (from the header start), and whether it is the current one.
    struct Match {
        let range: NSRange
        let current: Bool
    }

    var index: Int?
    /// The search's matches by segment index.
    var matches: [Int: [Match]] = [:]

    func textLayoutManager(_ textLayoutManager: NSTextLayoutManager,
                           textLayoutFragmentFor location: any NSTextLocation,
                           in textElement: NSTextElement) -> NSTextLayoutFragment {
        let fragment = SegmentFragment(textElement: textElement, range: textElement.elementRange)
        fragment.highlight = self
        if let paragraph = (textElement as? NSTextParagraph)?.attributedString, paragraph.length > 0 {
            fragment.index = paragraph.attribute(.transcriptSegment, at: 0, effectiveRange: nil) as? Int
        }
        return fragment
    }
}

/// A segment's paragraph; the active one draws a rounded fill (as `Palette.pressedFill`) behind its text, reaching
/// past it like the old row's background, and the search's matches a fill behind theirs (the current one stronger).
private final class SegmentFragment: NSTextLayoutFragment {
    weak var highlight: SegmentHighlight?
    var index: Int?

    override var renderingSurfaceBounds: CGRect {
        guard let fill = fillRect else { return super.renderingSurfaceBounds }
        return super.renderingSurfaceBounds.union(fill)
    }

    override func draw(at point: CGPoint, in context: CGContext) {
        if let fill = fillRect {
            let radius = TranscriptTextStyle.fillRadius
            context.saveGState()
            context.addPath(CGPath(roundedRect: fill.offsetBy(dx: point.x, dy: point.y),
                                   cornerWidth: radius, cornerHeight: radius, transform: nil))
            context.setFillColor(NSColor.white.withAlphaComponent(0.2).cgColor)
            context.fillPath()
            context.restoreGState()
        }
        if let index, let matches = highlight?.matches[index] {
            context.saveGState()
            for match in matches {
                context.setFillColor(match.current
                    ? NSColor.systemOrange.withAlphaComponent(0.8).cgColor
                    : NSColor.systemYellow.withAlphaComponent(0.3).cgColor)
                for rect in rects(of: match.range) {
                    context.addPath(CGPath(roundedRect: rect.offsetBy(dx: point.x, dy: point.y),
                                           cornerWidth: 3, cornerHeight: 3, transform: nil))
                    context.fillPath()
                }
            }
            context.restoreGState()
        }
        super.draw(at: point, in: context)
    }

    /// In the fragment's coordinates: one rect per line `range` (in the paragraph) is on, the line's height.
    private func rects(of range: NSRange) -> [CGRect] {
        textLineFragments.compactMap { line in
            guard let part = range.intersection(line.characterRange), part.length > 0 else { return nil }
            let start = line.locationForCharacter(at: part.location).x
            let end = line.locationForCharacter(at: NSMaxRange(part)).x
            let bounds = line.typographicBounds
            return CGRect(x: bounds.minX + start, y: bounds.minY, width: end - start, height: bounds.height)
        }
    }

    /// In the fragment's coordinates: the container's width plus the padding, the lines' height plus the padding.
    private var fillRect: CGRect? {
        guard let index, index == highlight?.index else { return nil }
        let lines = textLineFragments.reduce(CGRect.null) { $0.union($1.typographicBounds) }
        guard !lines.isNull else { return nil }
        let padding = TranscriptTextStyle.fillPadding
        let width = textLayoutManager?.textContainer?.size.width ?? layoutFragmentFrame.width
        return CGRect(x: -layoutFragmentFrame.minX - padding.width, y: lines.minY - padding.height,
                      width: width + 2 * padding.width, height: lines.height + 2 * padding.height)
    }
}

/// Copies the selection as "Name [mm:ss]: text" lines (⌘C, Edit › Copy, the context menu, drags) and tells the
/// coordinator about the user's own wheel and trackpad scrolling.
private final class TranscriptNSTextView: NSTextView {
    var document: TranscriptDocument?
    var onUserScroll: (() -> Void)?
    /// The text's distance from the view's top; the bottom keeps `textContainerInset.height`.
    var topInset = TranscriptTextStyle.inset.height {
        didSet {
            guard topInset != oldValue else { return }
            invalidateTextContainerOrigin()
            needsDisplay = true
        }
    }

    override var textContainerOrigin: NSPoint {
        NSPoint(x: super.textContainerOrigin.x, y: topInset)
    }

    override var writablePasteboardTypes: [NSPasteboard.PasteboardType] { [.string] }

    override func writeSelection(to pboard: NSPasteboard, type: NSPasteboard.PasteboardType) -> Bool {
        guard type == .string, let document else { return super.writeSelection(to: pboard, type: type) }
        return pboard.setString(document.copyText(for: selectedRange()), forType: .string)
    }

    override func menu(for event: NSEvent) -> NSMenu? { readOnlyMenu(super.menu(for: event)) }

    /// Overriding `scrollWheel(with:)` turns responsive scrolling off (wheel scrolls then stutter while TextKit 2 lays
    /// out the text coming into view); the override only notes the scroll and calls super, so keep it on.
    override class var isCompatibleWithResponsiveScrolling: Bool { true }

    override func scrollWheel(with event: NSEvent) {
        onUserScroll?()
        super.scrollWheel(with: event)
    }
}

/// A copy of a text view's context menu without the editing-only submenus (Spelling and Grammar, Substitutions,
/// Transformations), for read-only text. A copy: the proposed menu may be shared between text views.
func readOnlyMenu(_ menu: NSMenu?) -> NSMenu? {
    guard let menu = menu?.copy() as? NSMenu else { return menu }
    let editing: Set<Selector> = [#selector(NSText.showGuessPanel(_:)),
                                  #selector(NSTextView.orderFrontSubstitutionsPanel(_:)),
                                  #selector(NSResponder.uppercaseWord(_:))]
    for item in menu.items
    where item.submenu?.items.contains(where: { $0.action.map(editing.contains) ?? false }) == true {
        menu.removeItem(item)
    }
    return menu
}

// MARK: - Live captions

/// The live captions as one read-only text, so a drag selects across lines and ⌘C copies them as plain text. Each
/// line is a paragraph laid out as the saved transcript's ("mm:ss  ● Name", the text below), then the open chunks'
/// tentative text in the secondary color. Updates edit the text in place (new lines appended, dropped lines removed
/// from the front, the tentative tail replaced), so a selection survives the stream. The text follows its end until
/// the user scrolls up or a `jump` scrolls it; scrolling back to the bottom follows again.
struct LiveCaptionsTextView: View {
    let lines: [RecordingTranscriber.Line]
    let tentative: [RecordingTranscriber.Tentative]
    let name: (RecordingTranscriber.Speaker) -> String
    let color: (RecordingTranscriber.Speaker) -> NSColor
    /// The text's distance from the scroll view's sides (the scroller sits over the trailing one).
    var horizontalInset: CGFloat = 0
    var jump: LiveCaptionsJump?

    var body: some View {
        LiveCaptionsRepresentable(lines: lines, tentative: tentative, name: name, color: color,
                                  horizontalInset: horizontalInset, jump: jump)
    }
}

/// Scrolls the live captions to the line at `time` (a moment's chip); each `serial` is applied once.
struct LiveCaptionsJump: Equatable {
    let time: TimeInterval
    let serial: Int
}

/// The TextKit 2 text view in its scroll view; `LiveCaptionsCoordinator` does the work.
private struct LiveCaptionsRepresentable: NSViewRepresentable {
    let lines: [RecordingTranscriber.Line]
    let tentative: [RecordingTranscriber.Tentative]
    let name: (RecordingTranscriber.Speaker) -> String
    let color: (RecordingTranscriber.Speaker) -> NSColor
    let horizontalInset: CGFloat
    let jump: LiveCaptionsJump?

    func makeCoordinator() -> LiveCaptionsCoordinator { LiveCaptionsCoordinator() }

    /// A jump made before this view was is not applied to it.
    func makeNSView(context: Context) -> NSScrollView {
        context.coordinator.jumpSerial = jump?.serial
        return context.coordinator.makeScrollView(horizontalInset: horizontalInset)
    }

    /// The snapshot first, so a jump finds the lines it brought.
    func updateNSView(_ scrollView: NSScrollView, context: Context) {
        context.coordinator.update(lines: lines, tentative: tentative, name: name, color: color)
        context.coordinator.jump(jump)
    }

    static func dismantleNSView(_ scrollView: NSScrollView, coordinator: LiveCaptionsCoordinator) {
        coordinator.stop()
    }
}

/// Builds the captions' text view, applies each snapshot as small edits and keeps the end in view while following.
/// The text's paragraphs are joined by "\n" and it never ends with one: the shown lines first, then the tail.
@MainActor
private final class LiveCaptionsCoordinator: NSObject {
    private var textView: LiveCaptionsNSTextView?
    private var scrollView: NSScrollView?
    /// The lines in the text, oldest first, and each one's UTF-16 length without its separator.
    private var shown: [RecordingTranscriber.Line] = []
    private var lengths: [Int] = []
    /// The tentative text in the tail and the tail's UTF-16 length, its leading "\n" included.
    private var shownTentative: [RecordingTranscriber.Tentative] = []
    private var tailLength = 0
    /// The text scrolls to its end on each update; off while the user is scrolled away from the bottom or after a
    /// jump that left it above the bottom.
    private var following = true
    private var scrollPending = false
    /// The last jump applied, or the one there when the view was made.
    var jumpSerial: Int?
    private var observers: [any NSObjectProtocol] = []

    /// The saved transcript's indent; less space between lines, as no row fill sits around them.
    private static let paragraphStyle: NSParagraphStyle = {
        let paragraph = NSMutableParagraphStyle()
        paragraph.headIndent = TranscriptTextStyle.gutter
        paragraph.paragraphSpacing = 10
        return paragraph
    }()

    func makeScrollView(horizontalInset: CGFloat) -> NSScrollView {
        let textView = LiveCaptionsNSTextView(usingTextLayoutManager: true)
        textView.isEditable = false
        textView.isSelectable = true
        textView.isRichText = true
        textView.allowsUndo = false
        textView.importsGraphics = false
        textView.usesFontPanel = false
        textView.drawsBackground = false
        textView.textContainerInset = NSSize(width: horizontalInset, height: 0)
        textView.isVerticallyResizable = true
        textView.isHorizontallyResizable = false
        textView.autoresizingMask = [.width]
        textView.maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: .greatestFiniteMagnitude)
        textView.textContainer?.widthTracksTextView = true
        textView.textContainer?.lineFragmentPadding = 0
        textView.textContainer?.size.height = .greatestFiniteMagnitude
        textView.onUserScroll = { [weak self] in self?.userScrolled() }
        textView.postsFrameChangedNotifications = true

        let scrollView = NSScrollView()
        scrollView.hasVerticalScroller = true
        // No scroller (nor its track, with "Show scroll bars: Always") until the text overflows.
        scrollView.autohidesScrollers = true
        scrollView.drawsBackground = false
        scrollView.contentView.drawsBackground = false
        scrollView.documentView = textView

        let center = NotificationCenter.default
        // The scroller dragged: no following while it moves, then following again when let go at the bottom. Wheels
        // and trackpads go through `onUserScroll`. Scrolls made here post neither.
        observers.append(center.addObserver(
            forName: NSScrollView.willStartLiveScrollNotification, object: scrollView, queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated { self?.following = false }
        })
        observers.append(center.addObserver(
            forName: NSScrollView.didEndLiveScrollNotification, object: scrollView, queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated { self?.userScrolled() }
        })
        // A new width wraps the text again: keep its end in view.
        observers.append(center.addObserver(
            forName: NSView.frameDidChangeNotification, object: textView, queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated { self?.scrollToBottomLater() }
        })
        #if DEBUG
        observers.append(center.addObserver(
            forName: NSTextView.didSwitchToNSLayoutManagerNotification, object: textView, queue: .main
        ) { _ in
            AppLog.debug(
                "app", "the live captions text view fell back to TextKit 1 (something read its layoutManager)")
        })
        #endif
        self.textView = textView
        self.scrollView = scrollView
        return scrollView
    }

    func stop() {
        observers.forEach(NotificationCenter.default.removeObserver)
        observers = []
    }

    /// Applies a snapshot: rebuilds the text when its lines don't continue the shown ones (another transcriber), else
    /// drops the lines that left the snapshot from the front, appends the new ones and replaces the tentative tail,
    /// keeping the selection where it was. While not following, the view moves up by the height of the dropped lines,
    /// so the lines in it stay where they are.
    func update(lines: [RecordingTranscriber.Line], tentative: [RecordingTranscriber.Tentative],
                name: (RecordingTranscriber.Speaker) -> String, color: (RecordingTranscriber.Speaker) -> NSColor) {
        guard let textView, let storage = textView.textStorage else { return }
        guard Self.continues(shown, with: lines) else {
            rebuild(lines: lines, tentative: tentative, name: name, color: color)
            return
        }
        let dropped = shown.prefix { $0.id < (lines.first?.id ?? .max) }.count
        let added = lines.drop { $0.id <= (shown.last?.id ?? .min) }
        guard dropped > 0 || !added.isEmpty || tentative != shownTentative else { return }
        var selection = textView.selectedRange()
        // Not following: where the first line that stays starts, and the view's top, before the lines above it go.
        var anchor: (line: CGFloat, view: CGFloat)?
        if !following, dropped > 0, dropped < shown.count, let clip = scrollView?.contentView,
           let line = top(ofLine: dropped) {
            anchor = (line, clip.bounds.minY)
        }
        storage.beginEditing()
        if dropped > 0 {
            // Each dropped line and the separator after it; all of the lines when every one is dropped.
            let removed = dropped < shown.count
                ? lengths.prefix(dropped).reduce(0, +) + dropped
                : linesLength
            storage.deleteCharacters(in: NSRange(location: 0, length: removed))
            selection = Self.shift(selection, removing: removed)
            shown.removeFirst(dropped)
            lengths.removeFirst(dropped)
        }
        for line in added {
            let paragraph = Self.paragraph(line.speaker, line.text, start: line.start, secondary: false, name: name,
                                           color: color, separated: !shown.isEmpty)
            storage.insert(paragraph, at: linesLength)
            shown.append(line)
            lengths.append(paragraph.length - (shown.count > 1 ? 1 : 0))
        }
        let tail = Self.tail(tentative, separated: !shown.isEmpty, name: name, color: color)
        storage.replaceCharacters(in: NSRange(location: linesLength, length: tailLength), with: tail)
        shownTentative = tentative
        tailLength = tail.length
        storage.endEditing()
        let length = storage.length
        let location = min(selection.location, length)
        textView.setSelectedRange(NSRange(location: location, length: min(selection.length, length - location)))
        if let anchor, let line = top(ofLine: 0) {
            scroll(to: anchor.view - (anchor.line - line))
        }
        scrollToBottomLater()
    }

    /// The UTF-16 length of the shown lines and the separators between them.
    private var linesLength: Int {
        lengths.reduce(0, +) + max(0, lengths.count - 1)
    }

    /// The whole text again, scrolled to its end, without a selection.
    private func rebuild(lines: [RecordingTranscriber.Line], tentative: [RecordingTranscriber.Tentative],
                         name: (RecordingTranscriber.Speaker) -> String,
                         color: (RecordingTranscriber.Speaker) -> NSColor) {
        guard let textView, let storage = textView.textStorage else { return }
        let text = NSMutableAttributedString()
        lengths = []
        for line in lines {
            let paragraph = Self.paragraph(line.speaker, line.text, start: line.start, secondary: false, name: name,
                                           color: color, separated: text.length > 0)
            lengths.append(paragraph.length - (text.length > 0 ? 1 : 0))
            text.append(paragraph)
        }
        let tail = Self.tail(tentative, separated: !lines.isEmpty, name: name, color: color)
        text.append(tail)
        storage.setAttributedString(text)
        textView.setSelectedRange(NSRange(location: 0, length: 0))
        shown = lines
        shownTentative = tentative
        tailLength = tail.length
        following = true
        scrollToBottomLater()
    }

    /// True when `lines` go on from `shown`: they start inside it or just after it, and the lines both have are the
    /// same. Ids restart at 0 with each transcriber, so the texts are compared too.
    private static func continues(_ shown: [RecordingTranscriber.Line], with lines: [RecordingTranscriber.Line])
        -> Bool {
        guard let firstShown = shown.first, let lastShown = shown.last else { return true }
        guard let first = lines.first, first.id >= firstShown.id, first.id <= lastShown.id + 1 else { return false }
        let common = shown.drop { $0.id < first.id }
        return lines.count >= common.count && lines.prefix(common.count).elementsEqual(common)
    }

    /// `selection` once `removed` characters left the front: shifted back, clamped to the start, cleared when it
    /// was all in the removed part.
    private static func shift(_ selection: NSRange, removing removed: Int) -> NSRange {
        if selection.location >= removed {
            return NSRange(location: selection.location - removed, length: selection.length)
        }
        let end = NSMaxRange(selection)
        return end > removed ? NSRange(location: 0, length: end - removed) : NSRange(location: 0, length: 0)
    }

    /// The tentative lines, joined by "\n", after a "\n" when lines come before them.
    private static func tail(_ tentative: [RecordingTranscriber.Tentative], separated: Bool,
                             name: (RecordingTranscriber.Speaker) -> String,
                             color: (RecordingTranscriber.Speaker) -> NSColor) -> NSAttributedString {
        let tail = NSMutableAttributedString()
        for (index, item) in tentative.enumerated() {
            tail.append(paragraph(item.speaker, item.text, start: item.start, secondary: true, name: name, color: color,
                                  separated: separated || index > 0))
        }
        return tail
    }

    /// As the saved transcript (`TranscriptText`): a header "mm:ss  ● Name" (the time secondary, the dot in the
    /// speaker's color, the name semibold), a line separator, then the text, indented past the time, in the label (or
    /// secondary) color; after a "\n" when `separated`.
    private static func paragraph(_ speaker: RecordingTranscriber.Speaker, _ text: String, start: TimeInterval,
                                  secondary: Bool, name: (RecordingTranscriber.Speaker) -> String,
                                  color: (RecordingTranscriber.Speaker) -> NSColor,
                                  separated: Bool) -> NSAttributedString {
        let style = TranscriptTextStyle.self
        let body: [NSAttributedString.Key: Any] = [
            .font: style.bodyFont, .foregroundColor: NSColor.labelColor, .paragraphStyle: paragraphStyle,
        ]
        // The header and its line separator in the caption font, so the header line stays caption-high.
        let header = body.merging([.font: style.captionFont]) { $1 }
        let time = TranscriptDocument.timestamp(start)
        let string = NSMutableAttributedString(string: separated ? "\n" : "", attributes: body)
        string.append(NSAttributedString(string: time, attributes: header.merging([
            .font: style.timeFont, .foregroundColor: NSColor.secondaryLabelColor,
        ]) { $1 }))
        // "  ● ": the first space widens so the dot starts where the text below starts.
        let kern = max(0, style.gutter - style.width(time, font: style.timeFont)
            - style.width("  ", font: style.captionFont))
        string.append(NSAttributedString(string: " ", attributes: header.merging([.kern: kern]) { $1 }))
        string.append(NSAttributedString(string: " ", attributes: header))
        string.append(NSAttributedString(string: "●", attributes: header.merging([
            .foregroundColor: color(speaker),
        ]) { $1 }))
        string.append(NSAttributedString(string: " ", attributes: header))
        string.append(NSAttributedString(string: name(speaker), attributes: header.merging([
            .font: style.nameFont,
        ]) { $1 }))
        string.append(NSAttributedString(string: "\u{2028}", attributes: header))
        string.append(NSAttributedString(string: text.trimmingCharacters(in: .whitespacesAndNewlines),
                                         attributes: body.merging([
            .foregroundColor: secondary ? NSColor.secondaryLabelColor : NSColor.labelColor,
        ]) { $1 }))
        return string
    }

    // MARK: - Scrolling

    /// Once per serial: scrolls the line at `jump.time` (`RecordingTranscriber.lineIndex`) to the top of the view, as
    /// far as the text goes. Unless that is the bottom, it stops following, so new lines no longer move it, until the
    /// user scrolls back to the bottom.
    func jump(_ jump: LiveCaptionsJump?) {
        guard let jump, jump.serial != jumpSerial else { return }
        jumpSerial = jump.serial
        guard let index = RecordingTranscriber.lineIndex(at: jump.time, in: shown), let top = top(ofLine: index),
              let y = scroll(to: top)
        else { return }
        following = y >= bottomOffset
    }

    /// The top of line `index` in the text view. Lays out the whole text first (at most 200 lines), as
    /// `scrollToBottom` does, so the line's frame is exact.
    private func top(ofLine index: Int) -> CGFloat? {
        guard let textView, let layout = textView.textLayoutManager, let storage = textView.textContentStorage,
              // Each line before it and the "\n" after each.
              let location = storage.location(storage.documentRange.location,
                                              offsetBy: lengths.prefix(index).reduce(0, +) + index)
        else { return nil }
        layout.ensureLayout(for: layout.documentRange)
        guard let fragment = layout.textLayoutFragment(for: location) else { return nil }
        return fragment.layoutFragmentFrame.minY + textView.textContainerOrigin.y
    }

    /// The view's top at `y`, clamped to the text, at once. Moves no `following`: only the user's scrolls and jumps
    /// do. Returns the clamped top.
    @discardableResult
    private func scroll(to y: CGFloat) -> CGFloat? {
        guard let textView, let scrollView else { return nil }
        textView.sizeToFit()
        let clip = scrollView.contentView
        let y = min(max(0, y), bottomOffset)
        if clip.bounds.minY != y {
            clip.scroll(to: NSPoint(x: clip.bounds.minX, y: y))
            scrollView.reflectScrolledClipView(clip)
        }
        return y
    }

    /// The view's top when it shows the end of the text.
    private var bottomOffset: CGFloat {
        guard let textView, let clip = scrollView?.contentView else { return 0 }
        return max(0, textView.frame.height - clip.bounds.height)
    }

    /// A wheel, trackpad or scroller scroll: away from the bottom stops following, back at the bottom follows again.
    private func userScrolled() {
        guard let textView, let clip = scrollView?.contentView else { return }
        following = clip.bounds.maxY >= textView.frame.height - 2
    }

    /// After this update's layout (the view has no size yet when it first appears), once per run loop turn.
    private func scrollToBottomLater() {
        guard following, !scrollPending else { return }
        scrollPending = true
        DispatchQueue.main.async { [weak self] in
            MainActor.assumeIsolated {
                guard let self else { return }
                self.scrollToBottom()
                self.scrollPending = false
            }
        }
    }

    /// Lays out the whole text (at most 200 lines) so its height is exact, then scrolls to its end.
    private func scrollToBottom() {
        guard following, let textView, let scrollView, let layout = textView.textLayoutManager else { return }
        layout.ensureLayout(for: layout.documentRange)
        textView.sizeToFit()
        let clip = scrollView.contentView
        let y = max(0, textView.frame.height - clip.bounds.height)
        guard clip.bounds.minY != y else { return }
        clip.scroll(to: NSPoint(x: clip.bounds.minX, y: y))
        scrollView.reflectScrolledClipView(clip)
    }
}

/// Copies the selection as plain text only (⌘C, Edit › Copy, the context menu, drags) and tells the coordinator about
/// the user's own wheel and trackpad scrolling.
private final class LiveCaptionsNSTextView: NSTextView {
    var onUserScroll: (() -> Void)?

    override var writablePasteboardTypes: [NSPasteboard.PasteboardType] { [.string] }

    /// NSTextView's own `writeSelection(to:type:)` returns false and writes nothing for `.string`, so with `.string`
    /// as the only writable type a copy would just clear the pasteboard. A header's line separator copies as "\n".
    override func writeSelection(to pboard: NSPasteboard, type: NSPasteboard.PasteboardType) -> Bool {
        guard type == .string else { return super.writeSelection(to: pboard, type: type) }
        let text = (string as NSString).substring(with: selectedRange())
            .replacingOccurrences(of: "\u{2028}", with: "\n")
        return pboard.setString(text, forType: .string)
    }

    override func menu(for event: NSEvent) -> NSMenu? { readOnlyMenu(super.menu(for: event)) }

    override func scrollWheel(with event: NSEvent) {
        super.scrollWheel(with: event)
        onUserScroll?()
    }
}
