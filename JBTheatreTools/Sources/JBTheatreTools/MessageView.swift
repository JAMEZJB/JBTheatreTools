import SwiftUI
import AppKit

/// The one message at the bottom of the window, with its button. It goes by itself, but not while the pointer or the
/// keyboard is on it. The next Tab goes to its button, once for each message.
struct MessageView: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    @State private var hovering = false
    @State private var monitor: Any?

    private struct Clock: Equatable { let serial: Int; let held: Bool }

    var body: some View {
        if let message = state.message {
            HStack(spacing: 14) {
                Text(message.text).font(JBFont.body).foregroundStyle(Color.jbText).lineLimit(3).fixedSize(horizontal: false, vertical: true)
                if let button = message.button {
                    Press(action: { win.pressMessage() }) { hovering in
                        HStack(spacing: 6) {
                            Text(button.title).font(JBFont.bodyStrong).foregroundStyle(Color.jbAccentText)
                            if let key = button.key { Text(key).font(JBFont.small).foregroundStyle(Color.jbText2) }
                        }
                        .padding(.horizontal, 10).frame(height: 26)
                        .background(RoundedRectangle(cornerRadius: JBRadius.ctl, style: .continuous).fill(Color.jbAccent.opacity(hovering ? 0.22 : 0.12)))
                        .focusRing(win.messageActive, outside: 0)
                    }
                    .fixedSize()
                    .accessibilityElement(children: .ignore)
                    .accessibilityLabel(button.title)
                    .accessibilityAddTraits(.isButton)
                    .accessibilityAction { win.pressMessage() }
                }
            }
            .padding(.leading, 16).padding(.trailing, message.button == nil ? 16 : 8).padding(.vertical, 8)
            .background(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).fill(Color.jbRaised)
                .shadow(color: .black.opacity(0.25), radius: 12, y: 5))   // floating, so a shadow is allowed
            .overlay(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).strokeBorder(Color.jbLineStrong))
            .background(KeyArea(handle: win.messageHandle, label: "Message", onKey: { win.messageKey($0) }, onFocus: { win.messageActive = $0 }))
            .onHover { hovering = $0 }
            .padding(.horizontal, 16).padding(.bottom, 14)
            .frame(maxWidth: 560)
            .task(id: Clock(serial: state.messageSerial, held: hovering || win.messageActive)) {
                guard !hovering, !win.messageActive, !state.isPreview else { return }
                try? await Task.sleep(nanoseconds: UInt64(message.lasts * 1_000_000_000))
                if !Task.isCancelled { state.dismissMessage() }
            }
            // Tab from a text box or a button: the apps and the sidebar look for the message themselves.
            .onAppear {
                monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { event in
                    guard event.keyCode == 48, event.modifierFlags.intersection([.shift, .command, .control, .option]).isEmpty,
                          event.window === win.messageHandle.window, !(event.window?.firstResponder is KeyArea.Catcher) else { return event }
                    return win.tabToMessage() ? nil : event
                }
            }
            .onDisappear {
                if let monitor { NSEvent.removeMonitor(monitor) }
                monitor = nil
                hovering = false
                win.messageActive = false
            }
        }
    }
}
