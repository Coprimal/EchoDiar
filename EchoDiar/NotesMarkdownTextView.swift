import AppKit
import CoreText
import EchoCore

/// The notes editor's text view: the plain Markdown text, shown as a live preview. It must sit on a TextKit 1 stack
/// (`NSTextStorage` → `NSLayoutManager` → `NSTextContainer`), which `NotesMarkdownStyler` styles and whose glyphs it
/// hides. Styling never changes the characters and never enters the undo stack; it waits while an input method
/// composes text (marked text) and catches up once the composition ends. While the view has the keyboard focus, the
/// Markdown markers of the blocks the selection touches show (in a secondary color); all others are hidden, list
/// bullets drawn as "•". A click or drag changes what shows only when the mouse button comes up, so the text doesn't
/// move under the pointer.
///
/// Enter continues a list, task or quote (or ends it on an empty item), Tab and Shift-Tab indent list items, ⌘B, ⌘I
/// and ⌘E wrap or unwrap the selection in `**`, `*` or `` ` ``, a click on a task's box checks or unchecks it and
/// ⌘-click opens a web link (`NotesEditing`), each one undo step. Every line break typed is a "\n".
final class NotesMarkdownTextView: NSTextView {
    private let styler = NotesMarkdownStyler()
    /// The stack's root, which the view must keep: it owns the layout manager, which owns the container.
    private let storage: NSTextStorage?
    /// Inside `mouseDown(with:)`, which tracks the mouse until its button comes up.
    private var trackingMouse = false
    /// A left click is being handled or the button is down: the window makes the view first responder before it sends
    /// it the click, so what shows waits until the click has been placed. The event being handled counts too, since a
    /// quick tap's button can already be up by then.
    private var mouseIsDown: Bool {
        trackingMouse || NSApp.currentEvent?.type == .leftMouseDown || NSEvent.pressedMouseButtons & 1 != 0
    }
    /// The view is the window's first responder; set in `becomeFirstResponder()`, before the window records it.
    private var focused = false
    /// The wrap markers of ⌘B, ⌘I and ⌘E.
    private static let wrapMarkers = ["b": "**", "i": "*", "e": "`"]

    override init(frame frameRect: NSRect, textContainer container: NSTextContainer?) {
        storage = container?.layoutManager?.textStorage
        super.init(frame: frameRect, textContainer: container)
        // Both delegates are weak: the styler lives as long as the view.
        textStorage?.delegate = styler
        layoutManager?.delegate = styler
        // Moves over task boxes and links set the pointer (`updateCursor`).
        addTrackingArea(NSTrackingArea(rect: .zero, options: [.mouseMoved, .activeInKeyWindow, .inVisibleRect],
                                       owner: self))
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) is not used") }

    /// A new text from outside (the notes as loaded) is styled in full.
    override var string: String {
        get { super.string }
        set {
            super.string = newValue
            styler.restyleAll()
            restyle()
        }
    }

    override func didChangeText() {
        super.didChangeText()
        restyle()
    }

    override func unmarkText() {
        super.unmarkText()
        restyle()
    }

    override func setSelectedRanges(_ ranges: [NSValue], affinity: NSSelectionAffinity, stillSelecting: Bool) {
        super.setSelectedRanges(ranges, affinity: affinity, stillSelecting: stillSelecting)
        if !mouseIsDown { updateReveal() }
    }

    override func becomeFirstResponder() -> Bool {
        guard super.becomeFirstResponder() else { return false }
        focused = true
        if !mouseIsDown { updateReveal() }
        return true
    }

    override func resignFirstResponder() -> Bool {
        guard super.resignFirstResponder() else { return false }
        focused = false
        updateReveal()
        return true
    }

    /// Styles what changed since the last time, unless an input method is composing text.
    private func restyle() {
        guard !hasMarkedText(), let textStorage, textStorage.editedMask.isEmpty else { return }
        if styler.restyle(textStorage) { typingAttributes = styler.typingAttributes(at: selectedRange().location) }
        updateReveal()
    }

    /// Shows the markers of the blocks the selection touches while the view has the focus, none without it. A caret
    /// that ends up inside a marker that just showed (an arrow key moved it among hidden characters) moves to the
    /// marker's end, after the syntax.
    private func updateReveal() {
        guard !hasMarkedText(), let textStorage, textStorage.editedMask.isEmpty, let layoutManager else { return }
        let selection = focused ? selectedRanges.map(\.rangeValue) : []
        let shown = styler.reveal(selection, in: layoutManager)
        guard selection.count == 1, selection[0].length == 0,
              let end = styler.hiddenMarkerEnd(around: selection[0].location, in: shown) else { return }
        super.setSelectedRanges([NSValue(range: NSRange(location: end, length: 0))], affinity: selectionAffinity,
                                stillSelecting: false)
    }

    // MARK: Keys

    override func insertNewline(_ sender: Any?) {
        guard hasMarkedText() || !apply(NotesEditing.enter(string, selection: selectedRange())) else { return }
        super.insertNewline(sender)
    }

    /// Shift-Enter: a "\n" too, never a line separator (U+2028) in the notes' file.
    override func insertLineBreak(_ sender: Any?) { insertNewline(sender) }

    /// Option-Enter.
    override func insertNewlineIgnoringFieldEditor(_ sender: Any?) { insertNewline(sender) }

    /// Never a paragraph separator (U+2029) in the notes' file.
    override func insertParagraphSeparator(_ sender: Any?) { insertNewline(sender) }

    override func insertTab(_ sender: Any?) {
        guard hasMarkedText() || !apply(NotesEditing.tab(string, selection: selectedRange())) else { return }
        super.insertTab(sender)
    }

    override func insertBacktab(_ sender: Any?) {
        guard hasMarkedText() || !apply(NotesEditing.shiftTab(string, selection: selectedRange())) else { return }
        super.insertBacktab(sender)
    }

    /// ⌘B, ⌘I and ⌘E (exactly ⌘) while the view has the focus: they format the text, even when nothing changes, so
    /// they never reach the menu's Hide Sidebar or Chat from here.
    override func performKeyEquivalent(with event: NSEvent) -> Bool {
        guard window?.firstResponder === self, event.type == .keyDown, !hasMarkedText(),
              event.modifierFlags.intersection([.command, .option, .control, .shift]) == .command,
              let marker = Self.wrapMarkers[event.charactersIgnoringModifiers?.lowercased() ?? ""]
        else { return super.performKeyEquivalent(with: event) }
        apply(NotesEditing.toggleWrap(string, selection: selectedRange(), marker: marker))
        return true
    }

    /// Applies `edit` as the user's own typing would: one undo step that reaches the delegate. False when nil.
    @discardableResult
    private func apply(_ edit: NotesEditing.Edit?) -> Bool {
        guard let edit, let textStorage else { return false }
        breakUndoCoalescing()
        if shouldChangeText(in: edit.range, replacementString: edit.replacement) {
            textStorage.replaceCharacters(in: edit.range, with: edit.replacement)
            didChangeText()
            setSelectedRange(edit.selection)
        }
        breakUndoCoalescing()
        return true
    }

    // MARK: Clicks

    /// What a click at a point does instead of placing the caret.
    private enum ClickTarget {
        case task(at: Int)
        case link(URL)
    }

    override func mouseDown(with event: NSEvent) {
        let point = convert(event.locationInWindow, from: nil)
        // A double-click or a Control-click (the context menu) on a task box does what it does on text.
        let plainClick = event.clickCount == 1 && !event.modifierFlags.contains(.control)
        switch plainClick ? clickTarget(at: point, command: event.modifierFlags.contains(.command)) : nil {
        case .task(let at):
            apply(NotesEditing.toggleTask(string, at: at, selection: selectedRange()))
        case .link(let url):
            NSWorkspace.shared.open(url)
        case nil:
            trackingMouse = true
            super.mouseDown(with: event)
            trackingMouse = false
        }
        updateReveal()
    }

    /// A task's box at `point` (in the view's coordinates), or with `command` a link with a web address.
    private func clickTarget(at point: NSPoint, command: Bool) -> ClickTarget? {
        guard let layoutManager, let textContainer, layoutManager.numberOfGlyphs > 0 else { return nil }
        let origin = textContainerOrigin
        let local = NSPoint(x: point.x - origin.x, y: point.y - origin.y)
        let glyph = layoutManager.glyphIndex(for: local, in: textContainer, fractionOfDistanceThroughGlyph: nil)
        let rect = layoutManager.boundingRect(forGlyphRange: NSRange(location: glyph, length: 1), in: textContainer)
        guard rect.contains(local) else { return nil }
        let index = layoutManager.characterIndexForGlyph(at: glyph)
        if let box = styler.taskMarker(at: index) { return .task(at: box.location) }
        guard command, let address = styler.linkAddress(at: index), let url = URL(string: address) else { return nil }
        return .link(url)
    }

    // MARK: Pointer

    override func mouseMoved(with event: NSEvent) {
        super.mouseMoved(with: event)
        updateCursor(event.modifierFlags)
    }

    override func cursorUpdate(with event: NSEvent) {
        super.cursorUpdate(with: event)
        updateCursor(event.modifierFlags)
    }

    override func flagsChanged(with event: NSEvent) {
        super.flagsChanged(with: event)
        updateCursor(event.modifierFlags)
    }

    /// The pointing hand over a task's box, and over a link while ⌘ is held; the I-beam elsewhere in the text.
    private func updateCursor(_ modifiers: NSEvent.ModifierFlags) {
        guard let window else { return }
        let point = convert(window.mouseLocationOutsideOfEventStream, from: nil)
        guard visibleRect.contains(point) else { return }
        let target = clickTarget(at: point, command: modifiers.contains(.command))
        (target == nil ? NSCursor.iBeam : NSCursor.pointingHand).set()
    }
}

/// Parses the notes' text after each change of its characters (`MarkdownLivePreview`) and styles the text view's
/// storage from it: fonts, colors and indents per block and per span. Only the blocks that changed since the last
/// styling are styled again, all of them after `restyleAll()`. As the layout manager's delegate, it hides the
/// characters of the hidden markers outside the revealed blocks (zero-width glyphs) and draws their list bullets as "•".
final class NotesMarkdownStyler: NSObject, NSTextStorageDelegate, NSLayoutManagerDelegate {
    /// A wrapped quote line's indent per quote level.
    private static let quoteIndent: CGFloat = 12

    private let bodyFont: NSFont
    private let bodyAttributes: [NSAttributedString.Key: Any]

    override init() {
        bodyFont = .preferredFont(forTextStyle: .body)
        let paragraph = NSMutableParagraphStyle()
        paragraph.paragraphSpacing = 2
        bodyAttributes = [.font: bodyFont, .foregroundColor: NSColor.labelColor, .paragraphStyle: paragraph]
        super.init()
    }

    /// The text as it is now.
    private var parsed = ParsedNotes("")
    /// The text as last styled; nil: style everything.
    private var styled: ParsedNotes?
    /// The blocks of `parsed` whose markers show.
    private var revealed = IndexSet()
    /// Characters whose glyphs an edit may have left showing or hiding markers the wrong way: drawn again at the
    /// next reveal.
    private var staleReveal: NSRange?
    /// A list item's indent for its wrapped lines, by the text before its content.
    private var indents: [String: CGFloat] = [:]

    func restyleAll() { styled = nil }

    // MARK: Parsing

    func textStorage(_ textStorage: NSTextStorage, didProcessEditing editedMask: NSTextStorageEditActions,
                     range editedRange: NSRange, changeInLength delta: Int) {
        guard editedMask.contains(.editedCharacters) else { return }
        // The glyphs drawn for the revealed blocks, now at new offsets, and the edited blocks are drawn again.
        let mapped = staleReveal.map { Self.map($0, edited: editedRange, delta: delta) }
        let wasRevealed = revealedRange.map { Self.map($0, edited: editedRange, delta: delta) }
        parsed = ParsedNotes(textStorage.string)
        // Until the next reveal, the edited blocks show their markers, as the caret's do.
        revealed = parsed.blocks(touching: [editedRange])
        staleReveal = [mapped, wasRevealed, revealedRange].compactMap { $0 }.reduce(nil) { union($0, $1) }
    }

    /// The characters from the first revealed block to the last.
    private var revealedRange: NSRange? {
        guard let first = revealed.first, let last = revealed.last else { return nil }
        return NSUnionRange(parsed.blocks[first].range, parsed.blocks[last].range)
    }

    private func union(_ a: NSRange?, _ b: NSRange) -> NSRange { a.map { NSUnionRange($0, b) } ?? b }

    /// `range` of the text before an edit, in the text after it: the edit replaced the characters now at `edited`
    /// and changed the length by `delta`. A range touching the edit grows to cover it.
    private static func map(_ range: NSRange, edited: NSRange, delta: Int) -> NSRange {
        if NSMaxRange(range) <= edited.location { return range }
        if range.location >= NSMaxRange(edited) - delta {
            return NSRange(location: range.location + delta, length: range.length)
        }
        let start = min(range.location, edited.location)
        return NSRange(location: start, length: max(NSMaxRange(range) + delta, NSMaxRange(edited)) - start)
    }

    // MARK: Styling

    /// Styles the blocks that changed since the last styling, outside the undo stack. False when none did.
    func restyle(_ storage: NSTextStorage) -> Bool {
        let blocks = changedBlocks()
        styled = parsed
        guard !blocks.isEmpty else { return false }
        storage.beginEditing()
        for i in blocks { style(i, storage) }
        storage.endEditing()
        return true
    }

    /// The blocks of `parsed` that differ from `styled`: between the blocks the two share at the start and at the
    /// end, plus the block before them, whose line break an edit may have typed.
    private func changedBlocks() -> Range<Int> {
        let new = parsed.blocks
        guard let old = styled else { return 0..<new.count }
        let count = min(old.blocks.count, new.count)
        var prefix = 0
        while prefix < count, old.blocks[prefix].range.location == new[prefix].range.location,
              parsed.same(prefix, as: old, prefix) { prefix += 1 }
        if prefix == count, old.blocks.count == new.count { return 0..<0 }
        let delta = parsed.units.count - old.units.count
        var suffix = 0
        while suffix < count - prefix {
            let i = new.count - 1 - suffix, j = old.blocks.count - 1 - suffix
            guard old.blocks[j].range.location + delta == new[i].range.location, parsed.same(i, as: old, j)
            else { break }
            suffix += 1
        }
        return max(prefix - 1, 0)..<max(new.count - suffix, prefix)
    }

    /// The attributes to type with at `location`: its block's own font, color and paragraph style, never a span's.
    func typingAttributes(at location: Int) -> [NSAttributedString.Key: Any] {
        parsed.block(containing: location).map(baseAttributes) ?? bodyAttributes
    }

    /// Block `i`'s own font, color and paragraph style (and a code block's background), before its spans and markers.
    private func baseAttributes(_ i: Int) -> [NSAttributedString.Key: Any] {
        let block = parsed.blocks[i]
        var attributes = bodyAttributes
        switch block.kind {
        case .heading:
            let body = bodyFont.pointSize
            attributes[.font] = switch block.level ?? 1 {
            case 1: NSFont.systemFont(ofSize: body + 4, weight: .bold)
            case 2: NSFont.systemFont(ofSize: body + 2, weight: .bold)
            default: NSFont.systemFont(ofSize: body, weight: .semibold)
            }
        case .tableHeader:
            attributes[.font] = adding(.bold, to: bodyFont)
        case .codeBlock:
            attributes[.font] = monospaced(bodyFont.pointSize)
            attributes[.backgroundColor] = NSColor.quaternaryLabelColor
        case .quote:
            let indent = CGFloat((block.depth ?? 0) + 1) * Self.quoteIndent
            attributes[.foregroundColor] = NSColor.secondaryLabelColor
            attributes[.paragraphStyle] = paragraphStyle(first: indent, rest: indent)
        case .bulletItem, .orderedItem, .taskItem:
            if block.checked == true { attributes[.foregroundColor] = NSColor.secondaryLabelColor }
            attributes[.paragraphStyle] = paragraphStyle(first: 0, rest: listIndent(i))
        default:
            break
        }
        return attributes
    }

    private func style(_ i: Int, _ storage: NSTextStorage) {
        let block = parsed.blocks[i], range = block.range
        // The block with its line break, which carries the paragraph's style too; a code block's background stops
        // at its last character.
        let withBreak = NSRange(location: range.location,
                                length: min(range.length + 1, storage.length - range.location))
        storage.setAttributes(baseAttributes(i), range: withBreak)
        if block.kind == .codeBlock, withBreak.length > range.length {
            storage.removeAttribute(.backgroundColor, range: NSRange(location: NSMaxRange(range), length: 1))
        }
        for span in parsed.result.spans[parsed.spans[i]] { style(span, storage) }
        for marker in parsed.result.markers[parsed.markers[i]] {
            let task = marker.display == .task
            storage.addAttribute(.foregroundColor,
                                 value: task ? NSColor.controlAccentColor : NSColor.secondaryLabelColor,
                                 range: marker.range)
            if task { storage.addAttribute(.font, value: monospaced(bodyFont.pointSize), range: marker.range) }
        }
    }

    private func style(_ span: MarkdownLivePreview.Span, _ storage: NSTextStorage) {
        let range = span.range
        guard range.length > 0 else { return }
        switch span.kind {
        case .strong:
            addTraits(.bold, range, storage)
        case .emphasis:
            addTraits(.italic, range, storage)
        case .strikethrough:
            storage.addAttribute(.strikethroughStyle, value: NSUnderlineStyle.single.rawValue, range: range)
        case .code:
            let size = (storage.attribute(.font, at: range.location, effectiveRange: nil) as? NSFont)?.pointSize
            storage.addAttributes([.font: monospaced(size ?? bodyFont.pointSize),
                                   .backgroundColor: NSColor.quaternaryLabelColor], range: range)
        case .link, .autolink:
            storage.addAttribute(.foregroundColor, value: NSColor.controlAccentColor, range: range)
        case .image:
            storage.addAttribute(.foregroundColor, value: NSColor.secondaryLabelColor, range: range)
            addTraits(.italic, range, storage)
        case .footnoteReference:
            let body = bodyFont.pointSize
            storage.addAttributes([.foregroundColor: NSColor.controlAccentColor,
                                   .font: NSFont.systemFont(ofSize: (body * 0.77).rounded()),
                                   .baselineOffset: (body * 0.3).rounded()], range: range)
        }
    }

    private func monospaced(_ size: CGFloat) -> NSFont { .monospacedSystemFont(ofSize: size, weight: .regular) }

    /// Adds `traits` to every font in `range` (bold and italic together give bold italic). Bold is the bold weight:
    /// the bold trait alone gives the system font's semibold, the weight of the smaller headings.
    private func addTraits(_ traits: NSFontDescriptor.SymbolicTraits, _ range: NSRange, _ storage: NSTextStorage) {
        storage.enumerateAttribute(.font, in: range) { value, run, _ in
            guard let font = value as? NSFont else { return }
            storage.addAttribute(.font, value: adding(traits, to: font), range: run)
        }
    }

    private func adding(_ traits: NSFontDescriptor.SymbolicTraits, to font: NSFont) -> NSFont {
        let symbolic = font.fontDescriptor.symbolicTraits.union(traits)
        var descriptor = font.fontDescriptor.withSymbolicTraits(symbolic)
        if symbolic.contains(.bold) {
            let weight: [NSFontDescriptor.TraitKey: Any] = [.symbolic: symbolic.rawValue,
                                                            .weight: NSFont.Weight.bold.rawValue]
            descriptor = descriptor.addingAttributes([.traits: weight])
        }
        return NSFont(descriptor: descriptor, size: font.pointSize) ?? font
    }

    /// The body's paragraph style with `first` as its first line's indent and `rest` as its wrapped lines'.
    private func paragraphStyle(first: CGFloat, rest: CGFloat) -> NSParagraphStyle {
        let paragraph = NSMutableParagraphStyle()
        if let base = bodyAttributes[.paragraphStyle] as? NSParagraphStyle { paragraph.setParagraphStyle(base) }
        paragraph.firstLineHeadIndent = first
        paragraph.headIndent = rest
        return paragraph
    }

    /// The width of list item `i`'s text before its content (indentation, then "• ", "[ ] " or "1. ", as it shows off
    /// the caret's block), so its wrapped lines line up with its first line's text.
    private func listIndent(_ i: Int) -> CGFloat {
        let block = parsed.blocks[i], units = parsed.units
        var j = block.range.location
        let end = NSMaxRange(block.range)
        while j < end, units[j] == 0x20 || units[j] == 0x09 { j += 1 }
        let leading = String(decoding: units[block.range.location..<j], as: UTF16.self)
        let marker: String
        switch block.kind {
        case .bulletItem:
            marker = "• "
        case .taskItem:
            marker = "[ ] "
        default:
            // The number, its "." or ")" and the space.
            var k = j
            while k < end, (0x30...0x39).contains(units[k]) { k += 1 }
            marker = String(decoding: units[j..<min(k + 2, end)], as: UTF16.self)
        }
        let key = leading + marker
        if let width = indents[key] { return width }
        let text = NSMutableAttributedString(string: key, attributes: [.font: bodyFont])
        if block.kind == .taskItem {
            text.addAttribute(.font, value: monospaced(bodyFont.pointSize),
                              range: NSRange(location: (leading as NSString).length, length: 3))
        }
        let width = ceil(text.size().width)
        indents[key] = width
        return width
    }

    // MARK: Reveal

    /// Reveals the blocks `selection` touches (a caret at a block's end included; a whole table or code block at
    /// once) and draws again only the blocks that changed, and those an edit left unsure. Returns the blocks that
    /// came to show.
    func reveal(_ selection: [NSRange], in layoutManager: NSLayoutManager) -> IndexSet {
        let new = parsed.blocks(touching: selection)
        let shown = new.subtracting(revealed)
        var ranges = new.symmetricDifference(revealed).rangeView.map {
            NSUnionRange(parsed.blocks[$0.lowerBound].range, parsed.blocks[$0.upperBound - 1].range)
        }
        revealed = new
        if let staleReveal { ranges.append(staleReveal) }
        staleReveal = nil
        let length = parsed.units.count
        for range in ranges {
            let start = min(range.location, length)
            let clamped = NSRange(location: start, length: min(NSMaxRange(range), length) - start)
            guard clamped.length > 0 else { continue }
            layoutManager.invalidateGlyphs(forCharacterRange: clamped, changeInLength: 0, actualCharacterRange: nil)
            layoutManager.invalidateLayout(forCharacterRange: clamped, actualCharacterRange: nil)
            layoutManager.invalidateDisplay(forCharacterRange: clamped)
        }
        return shown
    }

    /// The end of the hidden marker of one of `blocks` that `location` lies strictly inside.
    func hiddenMarkerEnd(around location: Int, in blocks: IndexSet) -> Int? {
        let markers = parsed.result.markers
        let m = parsed.firstMarker(endingAfter: location)
        guard m < markers.count, markers[m].display == .hidden, blocks.contains(markers[m].block),
              markers[m].range.location < location else { return nil }
        return NSMaxRange(markers[m].range)
    }

    /// The range of the task box holding `index`.
    func taskMarker(at index: Int) -> NSRange? {
        let markers = parsed.result.markers
        let m = parsed.firstMarker(endingAfter: index)
        guard m < markers.count, markers[m].display == .task, markers[m].range.location <= index else { return nil }
        return markers[m].range
    }

    /// The web address of the link or autolink whose text holds `index` (nil for any other destination).
    func linkAddress(at index: Int) -> String? {
        guard let block = parsed.block(containing: index) else { return nil }
        return parsed.result.spans[parsed.spans[block]].last {
            ($0.kind == .link || $0.kind == .autolink) && NSLocationInRange(index, $0.range)
        }?.url
    }

    // MARK: Glyphs

    func layoutManager(_ layoutManager: NSLayoutManager, shouldGenerateGlyphs glyphs: UnsafePointer<CGGlyph>,
                       properties props: UnsafePointer<NSLayoutManager.GlyphProperty>,
                       characterIndexes charIndexes: UnsafePointer<Int>, font aFont: NSFont,
                       forGlyphRange glyphRange: NSRange) -> Int {
        let count = glyphRange.length, markers = parsed.result.markers
        guard count > 0 else { return 0 }
        var m = parsed.firstMarker(endingAfter: charIndexes[0])
        var newGlyphs: [CGGlyph]?, newProps: [NSLayoutManager.GlyphProperty]?
        var bullet: CGGlyph?
        for i in 0..<count {
            let c = charIndexes[i]
            while m < markers.count, NSMaxRange(markers[m].range) <= c { m += 1 }
            guard m < markers.count else { break }
            let marker = markers[m]
            guard marker.range.location <= c, !revealed.contains(marker.block) else { continue }
            switch marker.display {
            case .hidden:
                if newProps == nil { newProps = Array(UnsafeBufferPointer(start: props, count: count)) }
                // Zero width (`shouldUse:forControlCharacterAt:`), kept on its own line: a null glyph at a line's
                // start would join the line before, so the line would lay out as a wrapped one, after the indent.
                newProps?[i] = .controlCharacter
            case .bullet where c == marker.range.location:
                let glyph = bullet ?? Self.bulletGlyph(aFont)
                bullet = glyph
                guard glyph != 0 else { continue }
                if newGlyphs == nil { newGlyphs = Array(UnsafeBufferPointer(start: glyphs, count: count)) }
                newGlyphs?[i] = glyph
            default:
                break
            }
        }
        guard newGlyphs != nil || newProps != nil else { return 0 }
        let finalGlyphs = newGlyphs ?? Array(UnsafeBufferPointer(start: glyphs, count: count))
        let finalProps = newProps ?? Array(UnsafeBufferPointer(start: props, count: count))
        layoutManager.setGlyphs(finalGlyphs, properties: finalProps, characterIndexes: charIndexes, font: aFont,
                                forGlyphRange: glyphRange)
        return count
    }

    func layoutManager(_ layoutManager: NSLayoutManager, shouldUse action: NSLayoutManager.ControlCharacterAction,
                       forControlCharacterAt charIndex: Int) -> NSLayoutManager.ControlCharacterAction {
        isHidden(charIndex) ? .zeroAdvancement : action
    }

    /// Character `index` lies in a hidden marker of a block that is not revealed.
    private func isHidden(_ index: Int) -> Bool {
        let markers = parsed.result.markers
        let m = parsed.firstMarker(endingAfter: index)
        return m < markers.count && markers[m].display == .hidden && markers[m].range.location <= index
            && !revealed.contains(markers[m].block)
    }

    /// The glyph of "•" in `font`; 0 when it has none.
    private static func bulletGlyph(_ font: NSFont) -> CGGlyph {
        var character: UniChar = 0x2022, glyph: CGGlyph = 0
        return CTFontGetGlyphsForCharacters(font as CTFont, &character, &glyph, 1) ? glyph : 0
    }
}

/// A parse of the notes with each block's spans and markers, and its characters, to tell which blocks changed.
private struct ParsedNotes {
    let units: [UInt16]
    let result: MarkdownLivePreview.Result
    /// Per block, the indexes of its spans and markers in `result`.
    let spans: [Range<Int>]
    let markers: [Range<Int>]

    var blocks: [MarkdownLivePreview.Block] { result.blocks }

    init(_ text: String) {
        units = Array(text.utf16)
        result = MarkdownLivePreview.parse(text)
        var spans: [Range<Int>] = [], markers: [Range<Int>] = []
        var s = 0, m = 0
        // Both are sorted by start and never cross a line, so each block's are a run of them.
        for block in result.blocks {
            let end = NSMaxRange(block.range), firstSpan = s, firstMarker = m
            while s < result.spans.count, result.spans[s].range.location <= end { s += 1 }
            while m < result.markers.count, result.markers[m].range.location <= end { m += 1 }
            spans.append(firstSpan..<s)
            markers.append(firstMarker..<m)
        }
        self.spans = spans
        self.markers = markers
    }

    /// Block `i` and `other`'s block `j` have the same characters, kind and syntax, at the same offsets in them.
    func same(_ i: Int, as other: ParsedNotes, _ j: Int) -> Bool {
        let a = blocks[i], b = other.blocks[j]
        guard a.kind == b.kind, a.level == b.level, a.depth == b.depth, a.checked == b.checked,
              a.range.length == b.range.length, spans[i].count == other.spans[j].count,
              markers[i].count == other.markers[j].count,
              units[a.range.location..<NSMaxRange(a.range)] == other.units[b.range.location..<NSMaxRange(b.range)]
        else { return false }
        let shift = b.range.location - a.range.location
        let sameSpans = zip(result.spans[spans[i]], other.result.spans[other.spans[j]]).allSatisfy {
            $0.kind == $1.kind && $0.range.length == $1.range.length && $0.range.location + shift == $1.range.location
        }
        return sameSpans && zip(result.markers[markers[i]], other.result.markers[other.markers[j]]).allSatisfy {
            $0.display == $1.display && $0.range.length == $1.range.length
                && $0.range.location + shift == $1.range.location
        }
    }

    /// The index of the first marker ending after `location` (the marker count when none does).
    func firstMarker(endingAfter location: Int) -> Int {
        let markers = result.markers
        var lo = 0, hi = markers.count
        while lo < hi {
            let mid = (lo + hi) / 2
            if NSMaxRange(markers[mid].range) <= location { lo = mid + 1 } else { hi = mid }
        }
        return lo
    }

    /// The index of the block holding `location` (a block's end included).
    func block(containing location: Int) -> Int? {
        let i = firstBlock(endingAtOrAfter: location)
        return i < blocks.count && blocks[i].range.location <= location ? i : nil
    }

    /// The index of the first block ending at or after `location` (the block count when none does).
    private func firstBlock(endingAtOrAfter location: Int) -> Int {
        var lo = 0, hi = blocks.count
        while lo < hi {
            let mid = (lo + hi) / 2
            if NSMaxRange(blocks[mid].range) < location { lo = mid + 1 } else { hi = mid }
        }
        return lo
    }

    /// The blocks the ranges touch (a caret at a block's end included), a table's blocks and a code block whole.
    func blocks(touching ranges: [NSRange]) -> IndexSet {
        var set = IndexSet()
        for range in ranges {
            var i = firstBlock(endingAtOrAfter: range.location)
            while i < blocks.count, range.length == 0 ? blocks[i].range.location <= range.location
                : blocks[i].range.location < NSMaxRange(range) {
                set.insert(i)
                i += 1
            }
        }
        // Each table once: the blocks after a table's first one in the set are already in its run.
        var expanded = set, coveredThrough = -1
        for i in set where i > coveredThrough && isTable(i) {
            var first = i, last = i
            while first > 0, isTable(first - 1) { first -= 1 }
            while last + 1 < blocks.count, isTable(last + 1) { last += 1 }
            expanded.insert(integersIn: first...last)
            coveredThrough = last
        }
        return expanded
    }

    private func isTable(_ i: Int) -> Bool {
        switch result.blocks[i].kind {
        case .tableHeader, .tableDelimiter, .tableRow: true
        default: false
        }
    }
}
