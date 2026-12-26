import SwiftUI
import AppKit

/// A key press as the window's keyboard areas read it.
struct KeyPress: Equatable {
    enum Key: Equatable { case up, down, left, right, home, end, enter, space, tab, backTab, escape }
    var key: Key
    var option = false
    var control = false
    var command = false
    /// The key is being held down, and this is its press again.
    var held = false
    /// Return in Find goes to an app; held a moment too long it would then open that app, or install it.
    var ignored: Bool { held && (key == .enter || key == .space) }

    init(_ key: Key, option: Bool = false, control: Bool = false, command: Bool = false) {
        self.key = key; self.option = option; self.control = control; self.command = command
    }

    init?(_ event: NSEvent) {
        let key: Key
        switch event.keyCode {
        case 126: key = .up
        case 125: key = .down
        case 123: key = .left
        case 124: key = .right
        case 115: key = .home
        case 119: key = .end
        case 36, 76: key = .enter
        case 49: key = .space
        case 48: key = event.modifierFlags.contains(.shift) ? .backTab : .tab
        case 53: key = .escape
        default: return nil
        }
        let flags = event.modifierFlags
        self.init(key, option: flags.contains(.option), control: flags.contains(.control), command: flags.contains(.command))
        held = event.isARepeat
    }

    /// A key still held down from an earlier press, for a text box, which hears commands and not keys.
    static func isHeld(_ event: NSEvent?) -> Bool { event.map { $0.type == .keyDown && $0.isARepeat } ?? false }
}

/// A way to give one keyboard area the keyboard from elsewhere, and to ask whether it has it.
@MainActor final class KeyHandle {
    weak var view: NSView?
    var window: NSWindow? { view?.window }
    var hasKeyboard: Bool { view != nil && view?.window?.firstResponder === view }
    @discardableResult
    func take() -> Bool {
        guard let view, let window = view.window else { return false }
        return window.makeFirstResponder(view)
    }

    private var waiting: (() -> Void)?
    /// Takes the keyboard now, or as soon as the area is on screen: its page may only be on the way.
    func takeSoon(then: @escaping () -> Void = {}) {
        waiting = nil
        if take() { then() } else { waiting = { [weak self] in self?.take(); then() } }
    }
    func arrived() {
        let next = waiting
        waiting = nil
        next?()
    }
}

/// One Tab stop for a whole area (the apps, the sidebar, the message): an invisible view that has the keyboard while the
/// area draws where it is. The app supports macOS 13, which has no SwiftUI way to read arrow keys. Clicks pass through it.
struct KeyArea: NSViewRepresentable {
    let handle: KeyHandle
    let label: String
    /// True when the key was used.
    let onKey: (KeyPress) -> Bool
    let onFocus: (Bool) -> Void

    final class Catcher: NSView {
        var onKey: (KeyPress) -> Bool = { _ in false }
        var onFocus: (Bool) -> Void = { _ in }
        weak var handle: KeyHandle?
        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            guard window != nil else { return }
            Task { @MainActor [weak self] in if let self, self.handle?.view === self { self.handle?.arrived() } }
        }
        override var acceptsFirstResponder: Bool { true }
        override var canBecomeKeyView: Bool { !isHiddenOrHasHiddenAncestor && window != nil }
        override var focusRingType: NSFocusRingType { get { .none } set {} }
        override func hitTest(_ point: NSPoint) -> NSView? { nil }
        override func becomeFirstResponder() -> Bool { onFocus(true); return true }
        override func resignFirstResponder() -> Bool { onFocus(false); return true }
        override func keyDown(with event: NSEvent) {
            if let press = KeyPress(event) {
                if press.ignored || onKey(press) { return }
                if press.key == .tab { window?.selectNextKeyView(self); return }
                if press.key == .backTab { window?.selectPreviousKeyView(self); return }
            }
            super.keyDown(with: event)
        }
    }

    func makeNSView(context: Context) -> Catcher {
        let view = Catcher()
        view.setAccessibilityElement(false)
        update(view)
        return view
    }
    func updateNSView(_ view: Catcher, context: Context) { update(view) }

    @MainActor private func update(_ view: Catcher) {
        view.onKey = onKey
        view.onFocus = onFocus
        view.handle = handle
        if handle.view !== view { handle.view = view }
    }
}

/// The ring around what has the keyboard: 2 thick, in the full accent.
struct FocusRing: ViewModifier {
    let on: Bool
    var radius: CGFloat = JBRadius.ctl
    /// How far outside the shape it is drawn (negative: inside).
    var outside: CGFloat = 2
    var color: Color = .jbAccent

    func body(content: Content) -> some View {
        content.overlay {
            if on {
                RoundedRectangle(cornerRadius: max(2, radius + outside), style: .continuous)
                    .strokeBorder(color, lineWidth: 2)
                    .padding(-outside)
                    .allowsHitTesting(false)
            }
        }
    }
}

extension View {
    func focusRing(_ on: Bool, radius: CGFloat = JBRadius.ctl, outside: CGFloat = 2, color: Color = .jbAccent) -> some View {
        modifier(FocusRing(on: on, radius: radius, outside: outside, color: color))
    }
}

/// Runs a change with its animation, or without one when the Mac is set to reduce motion.
@MainActor func withMotion(_ animation: Animation, _ body: () -> Void) {
    if NSWorkspace.shared.accessibilityDisplayShouldReduceMotion { body() } else { withAnimation(animation, body) }
}
