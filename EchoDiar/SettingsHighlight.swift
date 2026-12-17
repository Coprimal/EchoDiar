import SwiftUI

extension View {
    /// A Settings row a search result or the setup points at (`AppModel.openSettings(tab:subTab:highlight:)`): its id
    /// for `scrollsToSettingsHighlight`, and the highlight while `model.settingsHighlight` asks for `key`.
    func settingsAnchor(_ key: String, model: AppModel) -> some View {
        modifier(SettingsAnchor(key: key, model: model))
    }

    /// A Settings page: scrolls its row of `model.settingsHighlight`'s key to about 30 % from the top.
    func scrollsToSettingsHighlight(model: AppModel) -> some View {
        modifier(SettingsHighlightScroll(model: model))
    }
}

/// An accent tint and border around the row, past its edges without moving it: two pulses, held while the request lasts
/// (AppModel clears it), then a fade. Reduce Motion: shown, then removed.
private struct SettingsAnchor: ViewModifier {
    let key: String
    let model: AppModel
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var shown = false
    /// Bumped by each request for this row, so asking again pulses again.
    @State private var pulses = 0

    func body(content: Content) -> some View {
        content
            .background {
                // Always in the tree, so the phase animator sees the trigger change.
                RoundedRectangle(cornerRadius: 8)
                    .fill(Color.accentColor.opacity(0.18))
                    .strokeBorder(Color.accentColor, lineWidth: 2)
                    .padding(.horizontal, -6)
                    .padding(.vertical, -3)
                    .phaseAnimator([1, 0.35, 1, 0.35], trigger: pulses) { view, phase in
                        view.opacity(phase)
                    } animation: { _ in .easeInOut(duration: 0.175) }
                    .opacity(shown ? 1 : 0)
                    .allowsHitTesting(false)
            }
            .id(key)
            .onChange(of: model.settingsHighlight, initial: true) { _, request in
                if request?.key == key {
                    shown = true
                    if !reduceMotion { pulses += 1 }
                } else if shown {
                    withAnimation(reduceMotion ? nil : .easeOut(duration: 0.4)) { shown = false }
                }
            }
    }
}

/// Runs after a yield, as the page may only be built in this update (Settings opened from closed or another section);
/// `initial` covers a page built after the request.
private struct SettingsHighlightScroll: ViewModifier {
    let model: AppModel
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    func body(content: Content) -> some View {
        ScrollViewReader { proxy in
            content
                .onChange(of: model.settingsHighlight, initial: true) { _, request in
                    guard let key = request?.key else { return }
                    Task {
                        await Task.yield()
                        withAnimation(reduceMotion ? nil : .default) {
                            proxy.scrollTo(key, anchor: UnitPoint(x: 0.5, y: 0.3))
                        }
                    }
                }
        }
    }
}
