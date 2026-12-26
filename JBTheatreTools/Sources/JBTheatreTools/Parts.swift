import SwiftUI
import AppKit

// Small drawn pieces the tiles, rows and pages share. None is a system control: a control per row is measured again on
// every layout of the list.

private struct WindowModelKey: EnvironmentKey { static let defaultValue: WindowModel? = nil }
extension EnvironmentValues {
    /// The window model without observing it, for rows and tiles.
    var windowModel: WindowModel? {
        get { self[WindowModelKey.self] }
        set { self[WindowModelKey.self] = newValue }
    }
}

extension RowWords.Tone {
    /// For the words themselves.
    var text: Color {
        switch self {
        case .ok: return .jbOkText
        case .accent: return .jbAccentText
        case .danger: return .jbDangerText
        case .warn: return .jbWarnText
        case .muted: return .jbText2
        case .slate: return .jbSlateText
        }
    }
    /// For the ground behind them.
    var fill: Color {
        switch self {
        case .ok: return .jbOk
        case .accent: return .jbAccent
        case .danger: return .jbDanger
        case .warn: return .jbWarn
        case .muted: return .jbText2
        case .slate: return .selectorBlue
        }
    }
}

/// Something drawn that can be pressed. A plain tap, not a `Button`, so an app with four of them is still one Tab stop;
/// the keyboard reaches them through the app (`KeyFocus.Part`).
struct Press<Label: View>: View {
    var enabled = true
    let action: () -> Void
    @ViewBuilder let label: (_ hovering: Bool) -> Label
    @State private var hovering = false

    var body: some View {
        label(hovering && enabled)
            .contentShape(Rectangle())
            .onHover { hovering = $0 }
            .onTapGesture { if enabled { action() } }
    }
}

/// A button on a list row: 24 high, one width when it is given one, or a 24 × 24 drawing when its word doesn't fit.
struct RowButton: View {
    enum Look { case primary, plain }
    let title: String
    var symbol: String? = nil
    var look: Look = .plain
    var width: CGFloat? = nil
    var words: Color? = nil
    var enabled = true
    var ring = false
    /// The whole sentence, for the pointer.
    var tip: String? = nil
    let action: () -> Void

    var body: some View {
        Press(enabled: enabled, action: action) { hovering in
            let shape = RoundedRectangle(cornerRadius: JBRadius.ctl, style: .continuous)
            Group {
                if let symbol { Image(systemName: symbol).font(.system(size: 12, weight: .semibold)).frame(width: 24, height: 24) }
                else { Text(title).font(.system(size: 11, weight: .medium)).lineLimit(1).padding(.horizontal, width == nil ? 9 : 0).frame(width: width, height: 24) }
            }
            .foregroundStyle(words ?? (look == .primary ? Color.jbOnAccent : .jbText))
            .background(shape.fill(look == .primary ? Color.jbAccent.opacity(hovering ? 0.88 : 1) : hovering ? .jbSurface : .jbRaised))
            .overlay { if look == .plain { shape.strokeBorder(hovering ? Color.jbLineStrong : Color.jbLine) } }
            // On filled purple the ring is inside, in the colour of its words.
            .focusRing(ring, outside: look == .primary ? -2 : 0, color: look == .primary ? .jbOnAccent : .jbAccent)
        }
        .opacity(enabled ? 1 : 0.45)
        .help(tip ?? "")
    }
}

/// A tile's status line when there is something to press: a pill in its own colour.
struct StatusPill<Words: View>: View {
    var tone: RowWords.Tone = .accent
    var ring = false
    let action: () -> Void
    @ViewBuilder let words: Words

    var body: some View {
        Press(action: action) { hovering in
            words
                .font(JBFont.label)
                .lineLimit(1)
                .foregroundStyle(tone.text)
                .padding(.horizontal, 10)
                .frame(height: 18)
                .background(Capsule().fill(tone.fill.opacity(hovering ? 0.26 : 0.16)))
                .focusRing(ring, radius: 9, outside: 1)
        }
    }
}

/// "Cancel 45%": observes only the progress, so a tick redraws these words and nothing else.
struct CancelPercent: View {
    @EnvironmentObject var hub: ProgressHub
    let id: String
    var body: some View {
        Text("Cancel \(Int((min(max(hub.progress[id] ?? 0, 0), 1) * 100).rounded(.down)))%").monospacedDigit()
    }
}

/// The lock and pin beside or on an app.
struct AppMark: View {
    enum Kind { case lock, pin }
    let kind: Kind
    var size: CGFloat = 9
    var body: some View {
        Image(systemName: kind == .lock ? "lock.fill" : "pin.fill")
            .font(.system(size: size, weight: .semibold))
            .foregroundStyle(kind == .lock ? Color.jbWarn : .selectorBlue)
            .accessibilityHidden(true)
    }
}

/// ⋯, drawn: opens the app's or the section's menu.
struct MoreDots: View {
    var ring = false
    let label: String
    let action: () -> Void
    var body: some View {
        Press(action: action) { hovering in
            Image(systemName: "ellipsis")
                .font(.system(size: 12, weight: .semibold))
                .foregroundStyle(Color.jbSlateText)
                .frame(width: 24, height: 24)
                .background(RoundedRectangle(cornerRadius: JBRadius.ctl, style: .continuous)
                    .fill(hovering ? Color.selectorBlue.opacity(0.16) : .clear))
                .focusRing(ring, outside: 0)
        }
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(label)
        .accessibilityAddTraits(.isButton)
        .accessibilityAction { action() }
    }
}

/// A one-line text box that hands over the keys a list under it wants: SwiftUI's own keeps them on macOS 13.
struct KeyField: NSViewRepresentable {
    enum Key { case up, down, enter, escape }
    let placeholder: String
    @Binding var text: String
    var label: String
    /// Takes the keyboard each time this goes up.
    var focusSerial = 0
    /// Takes the keyboard as soon as it is on screen.
    var focusAtOnce = false
    /// Told the number it has taken the keyboard for.
    var served: (Int) -> Void = { _ in }
    var focused: (Bool) -> Void = { _ in }
    /// True when the key was used.
    let onKey: (Key) -> Bool

    final class Field: NSTextField {
        var wantsKeyboard = false
        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            guard wantsKeyboard, let window else { return }
            wantsKeyboard = false
            DispatchQueue.main.async { window.makeFirstResponder(self) }
        }
    }

    func makeCoordinator() -> Coordinator { Coordinator(self) }

    func makeNSView(context: Context) -> Field {
        let field = Field()
        field.isBordered = false
        field.drawsBackground = false
        field.focusRingType = .none
        field.font = .systemFont(ofSize: 13)
        field.lineBreakMode = .byTruncatingTail
        field.cell?.usesSingleLineMode = true
        field.cell?.isScrollable = true
        field.textColor = NSColor(Color.jbText)
        field.placeholderAttributedString = NSAttributedString(string: placeholder, attributes: [
            .foregroundColor: NSColor(Color.jbText2), .font: NSFont.systemFont(ofSize: 13)])
        field.setAccessibilityLabel(label)
        field.delegate = context.coordinator
        field.wantsKeyboard = focusAtOnce
        field.setContentHuggingPriority(.defaultLow, for: .horizontal)
        field.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        context.coordinator.serial = focusSerial
        served(focusSerial)
        return field
    }

    func updateNSView(_ field: Field, context: Context) {
        context.coordinator.parent = self
        if field.stringValue != text { field.stringValue = text }
        if context.coordinator.serial != focusSerial {
            context.coordinator.serial = focusSerial
            served(focusSerial)
            if field.window == nil { field.wantsKeyboard = true } else { DispatchQueue.main.async { field.window?.makeFirstResponder(field) } }
        }
    }

    final class Coordinator: NSObject, NSTextFieldDelegate {
        var parent: KeyField
        var serial = 0
        var event: () -> NSEvent? = { NSApplication.shared.currentEvent }
        init(_ parent: KeyField) { self.parent = parent }

        func controlTextDidChange(_ note: Notification) { (note.object as? NSTextField).map { parent.text = $0.stringValue } }
        func controlTextDidBeginEditing(_ note: Notification) { parent.focused(true) }
        func controlTextDidEndEditing(_ note: Notification) { parent.focused(false) }
        func control(_ control: NSControl, textView: NSTextView, doCommandBy command: Selector) -> Bool {
            // While letters are being composed (an accent, Japanese) the keys belong to the composing.
            guard !textView.hasMarkedText() else { return false }
            switch command {
            case #selector(NSResponder.moveUp(_:)): return parent.onKey(.up)
            case #selector(NSResponder.moveDown(_:)): return parent.onKey(.down)
            // The Return that opened this box, still held down, chooses nothing in it.
            case #selector(NSResponder.insertNewline(_:)): return KeyPress.isHeld(event()) || parent.onKey(.enter)
            case #selector(NSResponder.cancelOperation(_:)): return parent.onKey(.escape)
            default: return false
            }
        }
    }
}

/// A panel on a page: a heading in small capitals over its lines. All one width. Find outlines it by its title.
struct PagePanel<Content: View>: View {
    @EnvironmentObject var win: WindowModel
    let title: String
    /// Other lines on it Find can lead to.
    var also: [String] = []
    /// Of those, the ones whose own control isn't the panel's first: it takes the keyboard itself (`foundHere`).
    var elsewhere: [String] = []
    var heading = true
    @ViewBuilder let content: Content

    private var found: Bool { win.outlined.map { $0 == title || also.contains($0) } ?? false }
    private var takesKeyboard: Bool { win.outlined.map { found && !elsewhere.contains($0) } ?? false }

    var body: some View {
        VStack(alignment: .leading, spacing: 9) {
            if heading {
                Text(title.uppercased())
                    .font(JBFont.label).tracking(JBFont.labelTracking)
                    .foregroundStyle(Color.jbText3)
                    .accessibilityLabel(title)
                    .accessibilityAddTraits(.isHeader)
            }
            content
        }
        .padding(.horizontal, 14).padding(.vertical, 12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).fill(Color.jbSurface))
        .overlay(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).strokeBorder(Color.jbLine))
        .focusRing(found, radius: JBRadius.panel)
        .background(FirstControl(take: takesKeyboard))
        .id(title)
    }
}

extension View {
    /// The control Find leads to for `line`, on a panel that names it in `elsewhere`.
    @MainActor func foundHere(_ line: String, _ win: WindowModel) -> some View { background(FirstControl(take: win.outlined == line)) }
}

/// Puts the keyboard on the first control inside the panel it lies behind, once, when `take` turns on.
private struct FirstControl: NSViewRepresentable {
    let take: Bool
    final class Marker: NSView {
        var took = false
        override func hitTest(_ point: NSPoint) -> NSView? { nil }
        func run() {
            guard let window, let root = window.contentView else { return }
            scrollToVisible(bounds)   // the panel may be further down the page
            let area = convert(bounds, to: nil)
            var found: [(NSRect, NSView)] = []
            func walk(_ view: NSView) {
                guard !view.isHidden else { return }
                if let control = view as? NSControl, control.isEnabled, control.acceptsFirstResponder {
                    let frame = control.convert(control.bounds, to: nil)
                    if area.contains(NSPoint(x: frame.midX, y: frame.midY)) { found.append((frame, control)); return }
                }
                view.subviews.forEach(walk)
            }
            walk(root)
            let first = found.min { abs($0.0.maxY - $1.0.maxY) > 4 ? $0.0.maxY > $1.0.maxY : $0.0.minX < $1.0.minX }
            if let first { window.makeFirstResponder(first.1) }
        }
    }
    func makeNSView(context: Context) -> Marker { Marker() }
    func updateNSView(_ view: Marker, context: Context) {
        guard take != view.took else { return }
        view.took = take
        if take { DispatchQueue.main.asyncAfter(deadline: .now() + 0.12) { [weak view] in view?.run() } }
    }
}

/// Small print on a page.
struct PageNote: View {
    let text: String
    var color: Color = .jbText2
    init(_ text: String, _ color: Color = .jbText2) { self.text = text; self.color = color }
    var body: some View {
        Text(text).font(JBFont.small).foregroundStyle(color).fixedSize(horizontal: false, vertical: true)
    }
}
