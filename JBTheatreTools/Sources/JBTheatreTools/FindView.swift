import SwiftUI
import AppKit

/// Find: one box over the page for apps, pages and settings. It goes to things; it never opens, installs or changes one.
struct FindView: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    @State var query = ""
    @State private var at = 0
    @State private var index: FindIndex?

    private var results: [FindIndex.Entry] { (index ?? win.findIndex).results(query) }

    var body: some View {
        let results = self.results
        VStack(spacing: 0) {
            HStack(spacing: 8) {
                Image(systemName: "magnifyingglass").foregroundStyle(Color.jbText2).accessibilityHidden(true)
                KeyField(placeholder: "Find an app, a page or a setting", text: $query, label: "Find an app, a page or a setting",
                         focusAtOnce: true) { key in
                    switch key {
                    case .up: at = max(0, at - 1); say()
                    case .down: at = min(max(0, self.results.count - 1), at + 1); say()
                    case .enter: if self.results.indices.contains(at) { win.pick(self.results[at]) }
                    case .escape: win.closeFind()
                    }
                    return true
                }
                Text("esc").font(JBFont.labelRegular).foregroundStyle(Color.jbText2).accessibilityHidden(true)
            }
            .padding(.horizontal, 12).frame(height: 40)
            Hairline()
            if results.isEmpty {
                Text(FindIndex.nothing).font(JBFont.body).foregroundStyle(Color.jbText2)
                    .padding(12).frame(maxWidth: .infinity, alignment: .leading)
            } else {
                ScrollViewReader { proxy in
                    ScrollView {
                        VStack(spacing: 0) {
                            ForEach(Array(results.enumerated()), id: \.element.id) { i, entry in line(entry, lit: i == at, i).id(i) }
                        }
                        .padding(5)
                    }
                    .frame(maxHeight: CGFloat(results.count) * 28 + 10)
                    .onChange(of: at) { proxy.scrollTo($0) }
                }
            }
        }
        .frame(maxWidth: 400)
        .clipShape(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous))
        .background(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).fill(Color.jbRaised)
            .shadow(color: .black.opacity(0.28), radius: 16, y: 6))   // under the box only, never under its words
        .overlay(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).strokeBorder(Color.jbLineStrong))
        .accessibilityElement(children: .contain)
        .accessibilityLabel("Find")
        .onAppear { index = win.findIndex }
        .onChange(of: query) { _ in
            at = 0
            if self.results.isEmpty { state.announcer.say("Nothing by that name") }
        }
    }

    private func say() {
        guard NSWorkspace.shared.isVoiceOverEnabled, results.indices.contains(at) else { return }
        state.announcer.say("\(results[at].title), \(results[at].place)", .interrupts)
    }

    private func line(_ entry: FindIndex.Entry, lit: Bool, _ i: Int) -> some View {
        HStack(spacing: 10) {
            Text(entry.title).font(JBFont.body).foregroundStyle(Color.jbText).lineLimit(1).layoutPriority(1)
            Spacer(minLength: 8)
            Text(entry.place).font(JBFont.small).foregroundStyle(Color.jbText2).lineLimit(1)
        }
        .padding(.horizontal, 8).frame(height: 28)
        .background(RoundedRectangle(cornerRadius: JBRadius.ctl, style: .continuous).fill(lit ? Color.jbAccent.opacity(0.16) : .clear))
        .contentShape(Rectangle())
        .onHover { if $0 { at = i } }
        .onTapGesture { win.pick(entry) }
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("\(entry.title), \(entry.place)")
        .accessibilityAddTraits(lit ? [.isButton, .isSelected] : .isButton)
        .accessibilityAction { win.pick(entry) }
    }
}
