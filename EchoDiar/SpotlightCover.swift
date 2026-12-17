import AppKit
import SwiftUI

/// A part of the main window the spotlight can point at, marked with `spotlightTarget(_:tour:)`.
enum SpotlightTarget: Hashable {
    case sidebarTabs, sidebarFilter, settingsSearch
    /// The row of that `settingsAnchor(_:model:)` key, while `AppModel.settingsReveal` asks for it.
    case settingsRow(String)

    /// The cutout's corners: a capsule around the capsule controls, a card's around a Settings row.
    fileprivate func cornerRadius(height: CGFloat) -> CGFloat {
        switch self {
        case .sidebarTabs, .sidebarFilter, .settingsSearch: height / 2
        case .settingsRow: 12
        }
    }
}

/// What the spotlight shows: the target, and the callout about it.
struct Spotlight {
    var target: SpotlightTarget
    /// The target's frame in the cover; nil while it is out of the window: all dimmed, the callout in the middle.
    var frame: CGRect?
    var title: LocalizedStringResource
    var message: LocalizedStringResource
    /// Where the stop is in the tour, from 1.
    var position: Int
    var count: Int
}

/// The callout's buttons.
struct SpotlightActions {
    var back: () -> Void
    var next: () -> Void
    var skip: () -> Void
}

/// Dims a window but for a cutout around one of its parts, with a callout beside it. It is the last subview of the
/// window's frame view, so it lies above the content, the toolbar and the traffic lights, and it takes every click: only
/// the callout's buttons act. Hidden until the first `show(_:)`.
final class SpotlightCover: NSView {
    private let content = SpotlightContent()
    private let onResize: () -> Void
    private var updateObserver: NSObjectProtocol?
    /// The view that had the keyboard focus before the cover took it.
    private weak var previousFocus: NSView?

    /// Covers `window`; nil when it has no frame view. `onResize` runs after the window laid out at its new size.
    init?(window: NSWindow, actions: SpotlightActions, onResize: @escaping () -> Void) {
        guard let frameView = window.contentView?.superview else { return nil }
        self.onResize = onResize
        super.init(frame: frameView.bounds)
        isHidden = true
        autoresizingMask = [.width, .height]
        let hosting = NSHostingView(rootView: SpotlightView(content: content, actions: actions))
        // The window's size stays the sizer's, and the dim also covers the toolbar's safe area.
        hosting.sizingOptions = []
        hosting.safeAreaRegions = []
        hosting.sceneBridgingOptions = []
        hosting.frame = bounds
        hosting.autoresizingMask = [.width, .height]
        // Keeps VoiceOver out of the views beside it: the content, the toolbar and the traffic lights.
        hosting.setAccessibilityModal(true)
        addSubview(hosting)
        frameView.addSubview(self)
        // AppKit may add its own views above the cover when the toolbar changes or full screen ends.
        updateObserver = NotificationCenter.default.addObserver(
            forName: NSWindow.didUpdateNotification, object: window, queue: nil
        ) { [weak self] _ in
            MainActor.assumeIsolated { self?.stayOnTop() }
        }
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) is not used") }

    func show(_ spotlight: Spotlight) {
        if let window { content.topInset = window.frame.height - window.contentLayoutRect.maxY }
        content.spotlight = spotlight
        isHidden = false
        takeFocus()
    }

    /// At each stop: a page that comes in may take the focus.
    private func takeFocus() {
        guard let window, !hasFocus else { return }
        if let editor = window.firstResponder as? NSText, editor.isFieldEditor {
            // Shared by the window's text fields: the field.
            previousFocus = editor.delegate as? NSView
        } else {
            previousFocus = window.firstResponder as? NSView
        }
        window.makeFirstResponder(self)
    }

    private var hasFocus: Bool { (window?.firstResponder as? NSView)?.isDescendant(of: self) == true }

    /// Follows the target without the animation between two targets.
    func move(to frame: CGRect?) {
        content.spotlight?.frame = frame
    }

    func close() {
        if let updateObserver { NotificationCenter.default.removeObserver(updateObserver) }
        updateObserver = nil
        // Not when its page is gone.
        if hasFocus, let window, let previousFocus, previousFocus.window === window {
            window.makeFirstResponder(previousFocus)
        }
        removeFromSuperview()
    }

    /// Where `view` is in the cover; nil unless all of it is inside the window and its scroll views.
    func frame(of view: NSView) -> CGRect? {
        guard let window, view.window === window, !view.isHiddenOrHasHiddenAncestor else { return nil }
        let frame = convert(view.bounds, from: view)
        guard !frame.isEmpty, bounds.contains(frame), view.visibleRect.contains(view.bounds) else { return nil }
        return frame
    }

    private func stayOnTop() {
        guard let superview, superview.subviews.last !== self else { return }
        superview.addSubview(self, positioned: .above, relativeTo: nil)
    }

    /// SwiftUI's space: from the top left corner.
    override var isFlipped: Bool { true }

    override func setFrameSize(_ newSize: NSSize) {
        super.setFrameSize(newSize)
        DispatchQueue.main.async { [weak self] in
            guard let self, let window else { return }
            // The content is laid out later in this pass, so its views are still where they were.
            window.layoutIfNeeded()
            onResize()
        }
    }

    // MARK: Keys

    // The tour's keys are in `AppDelegate.handleKey`. With the focus here, the Edit menu has nothing to act on; its Undo
    // and Redo would still go on to the window's undo manager.
    override var acceptsFirstResponder: Bool { true }
    override func keyDown(with event: NSEvent) {}
    @objc private func undo(_ sender: Any?) {}
    @objc private func redo(_ sender: Any?) {}

    // MARK: Clicks

    override func hitTest(_ point: NSPoint) -> NSView? {
        guard !isHidden, frame.contains(point) else { return nil }
        return super.hitTest(point) ?? self
    }

    // What the callout does not take ends here: passed on, it reaches the frame view, which drags or zooms the window.
    override var mouseDownCanMoveWindow: Bool { false }
    override func mouseDown(with event: NSEvent) {}
    override func mouseDragged(with event: NSEvent) {}
    override func mouseUp(with event: NSEvent) {}
    override func rightMouseDown(with event: NSEvent) {}
    override func rightMouseUp(with event: NSEvent) {}
    override func otherMouseDown(with event: NSEvent) {}
    override func otherMouseUp(with event: NSEvent) {}
    override func scrollWheel(with event: NSEvent) {}
}

@MainActor
@Observable
private final class SpotlightContent {
    var spotlight: Spotlight?
    /// The toolbar's height, which the callout stays below.
    var topInset: CGFloat = 0
}

private struct SpotlightView: View {
    let content: SpotlightContent
    let actions: SpotlightActions
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    /// Between the target and the ring.
    private static let padding: CGFloat = 6

    var body: some View {
        if let spotlight = content.spotlight {
            let cutout = spotlight.frame?.insetBy(dx: -Self.padding, dy: -Self.padding)
            let radius = cutout.map { spotlight.target.cornerRadius(height: $0.height) } ?? 0
            ZStack {
                Group {
                    CutoutShape(cutout: cutout ?? .zero, radius: radius, fillsAround: true)
                        .fill(Color.black.opacity(0.6), style: FillStyle(eoFill: true))
                    if cutout != nil {
                        CutoutShape(cutout: cutout ?? .zero, radius: radius, fillsAround: false)
                            .stroke(Color.accentColor, lineWidth: 2)
                    }
                }
                .accessibilityHidden(true)
                CalloutPlacement(cutout: cutout, topInset: content.topInset) {
                    SpotlightCallout(spotlight: spotlight, actions: actions)
                        // Its new text moves with it, not ahead of it.
                        .geometryGroup()
                }
            }
            // From one stop to the next; a resize moves it at once.
            .animation(reduceMotion ? nil : Motion.standard, value: spotlight.position)
        }
    }
}

/// The cutout's outline, or with `fillsAround` the whole rect but the cutout (even-odd fill).
private struct CutoutShape: Shape {
    var cutout: CGRect
    var radius: CGFloat
    let fillsAround: Bool

    var animatableData: AnimatablePair<CGRect.AnimatableData, CGFloat> {
        get { AnimatablePair(cutout.animatableData, radius) }
        set {
            cutout.animatableData = newValue.first
            radius = newValue.second
        }
    }

    func path(in rect: CGRect) -> Path {
        var path = fillsAround ? Path(rect) : Path()
        path.addRoundedRect(in: cutout, cornerSize: CGSize(width: radius, height: radius), style: .circular)
        return path
    }
}

/// Puts the callout below, above, right or left of the cutout, the first side where it fits, and always inside the
/// window, under the toolbar.
private struct CalloutPlacement: Layout {
    let cutout: CGRect?
    let topInset: CGFloat

    /// Between the ring and the callout.
    private static let gap: CGFloat = 12
    private static let margin: CGFloat = 12

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        proposal.replacingUnspecifiedDimensions()
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        let top = max(topInset, Self.margin)
        let room = CGRect(x: Self.margin, y: top, width: bounds.width - 2 * Self.margin,
                          height: bounds.height - top - Self.margin)
        for callout in subviews {
            let size = callout.sizeThatFits(.unspecified)
            let origin = origin(of: size, in: room)
            callout.place(at: CGPoint(x: bounds.minX + origin.x, y: bounds.minY + origin.y), proposal: .unspecified)
        }
    }

    private func origin(of size: CGSize, in room: CGRect) -> CGPoint {
        let target = cutout ?? room
        let x = target.midX - size.width / 2, y = target.midY - size.height / 2
        let below = target.maxY + Self.gap, above = target.minY - Self.gap - size.height
        let right = target.maxX + Self.gap, left = target.minX - Self.gap - size.width
        // In the middle of the target when no side has room.
        var origin = CGPoint(x: x, y: y)
        if below + size.height <= room.maxY {
            origin.y = below
        } else if above >= room.minY {
            origin.y = above
        } else if right + size.width <= room.maxX {
            origin.x = right
        } else if left >= room.minX {
            origin.x = left
        }
        return CGPoint(x: max(min(origin.x, room.maxX - size.width), room.minX),
                       y: max(min(origin.y, room.maxY - size.height), room.minY))
    }
}

private struct SpotlightCallout: View {
    let spotlight: Spotlight
    let actions: SpotlightActions
    /// The stop whose text VoiceOver is at: its position, so that each stop asks for it again.
    @AccessibilityFocusState private var focusedPosition: Int?

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            // One element, read whole at each stop.
            VStack(alignment: .leading, spacing: 6) {
                Text("Step \(spotlight.position) of \(spotlight.count)")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                Text(spotlight.title)
                    .font(.headline)
                Text(spotlight.message)
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }
            .accessibilityElement(children: .combine)
            .accessibilityFocused($focusedPosition, equals: spotlight.position)
            HStack(spacing: 8) {
                Button("Skip", action: actions.skip)
                Spacer(minLength: 0)
                if spotlight.position > 1 {
                    Button("Back", action: actions.back)
                }
                Button(spotlight.position == spotlight.count ? "Done" : "Next", action: actions.next)
                    .buttonStyle(BottomBarButtonStyle(height: 28, prominent: true))
            }
            .buttonStyle(BottomBarButtonStyle(height: 28))
            .lineLimit(1)
            .padding(.top, 8)
        }
        // As tall as its text in any language.
        .fixedSize(horizontal: false, vertical: true)
        .padding(14)
        .frame(width: 320, alignment: .leading)
        .modifier(GlassCard(raised: true))
        // The card is dark whatever the window's appearance.
        .environment(\.colorScheme, .dark)
        .accessibilityElement(children: .contain)
        .accessibilityAddTraits(.isModal)
        .onChange(of: spotlight.position, initial: true) { _, position in
            // Once this stop's text is in place.
            Task { focusedPosition = position }
        }
    }
}

// MARK: - Targets

extension View {
    /// Marks this view as `target`, for `tour` to read its frame when it needs it.
    func spotlightTarget(_ target: SpotlightTarget, tour: WhatsNewTour) -> some View {
        background(SpotlightProbe(target: target, tour: tour))
    }
}

/// An empty view as large as its target.
private struct SpotlightProbe: NSViewRepresentable {
    let target: SpotlightTarget
    let tour: WhatsNewTour

    func makeNSView(context: Context) -> ProbeView { ProbeView(target: target, tour: tour) }
    func updateNSView(_ view: ProbeView, context: Context) {}

    final class ProbeView: NSView {
        private let target: SpotlightTarget
        private let tour: WhatsNewTour

        init(target: SpotlightTarget, tour: WhatsNewTour) {
            self.target = target
            self.tour = tour
            super.init(frame: .zero)
        }

        @available(*, unavailable)
        required init?(coder: NSCoder) { fatalError("init(coder:) is not used") }

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            if window != nil { tour.register(self, as: target) }
        }

        override func hitTest(_ point: NSPoint) -> NSView? { nil }
    }
}
