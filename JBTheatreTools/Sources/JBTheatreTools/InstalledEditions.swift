import Foundation

/// Which editions (Light / Full) of an app are installed — one enumeration for everything that asks: whether a row stays
/// in the list, the Installed / Updates / Not installed filters, the menu bar's Launch list and the row's own Launch for
/// an edition other than the one chosen for download. An app with a single edition is one slot, nil. The same on Windows
/// (`InstalledEditions` in Core/InstalledEditions.cs).
enum InstalledEditions {
    /// Every edition slot of the app, in catalog order.
    static func slots(_ variants: [String]?) -> [String?] {
        guard let variants, variants.count > 1 else { return [nil] }
        return variants.map { Optional($0) }
    }

    /// The editions installed now, in catalog order.
    static func installed(_ variants: [String]?, isInstalled: (String?) -> Bool) -> [String?] {
        slots(variants).filter(isInstalled)
    }

    /// Some edition is installed: the row stays in the list whichever edition is chosen for download.
    static func any(_ variants: [String]?, isInstalled: (String?) -> Bool) -> Bool {
        slots(variants).contains(where: isInstalled)
    }

    /// The installed editions other than `chosen` (nil or unknown: the first edition).
    static func others(_ variants: [String]?, chosen: String?, isInstalled: (String?) -> Bool) -> [String?] {
        let all = slots(variants)
        let picked = chosen.flatMap { c in all.contains(where: { $0 == c }) ? c : nil } ?? all[0]
        return all.filter { $0 != picked && isInstalled($0) }
    }
}
