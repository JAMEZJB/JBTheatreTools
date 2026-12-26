import AppKit

/// Reads a line out through VoiceOver. `post` can be replaced, so tests hear the words and post nothing.
@MainActor
final class Announcer {
    enum Urgency { case waits, interrupts }

    static func system(_ text: String, _ urgency: Urgency) {
        guard let app = NSApp, let window = app.mainWindow ?? app.keyWindow else { return }
        let priority: NSAccessibilityPriorityLevel = urgency == .interrupts ? .high : .medium
        NSAccessibility.post(element: window, notification: .announcementRequested,
                             userInfo: [.announcement: text, .priority: priority.rawValue])
    }

    typealias Post = @MainActor (String, Urgency) -> Void
    var post: Post

    init(post: @escaping Post = Announcer.system) { self.post = post }

    func say(_ text: String, _ urgency: Urgency = .waits) {
        guard !text.isEmpty else { return }
        post(text, urgency)
    }
}
