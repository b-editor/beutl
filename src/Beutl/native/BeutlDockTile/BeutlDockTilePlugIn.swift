import AppKit
import os

// Keeps the app icon chosen in Settings > View in Beutl's Dock tile while Beutl is quit (#5457).
//
// Beutl's Info.plist names this bundle with NSDockTilePlugIn. The Dock loads it into a process of its own, but only
// for an app that has been launched from where it is pinned. Whenever Beutl resolves its app icon, it writes the
// result to its preferences and posts a distributed notification (src/Beutl/Services/MacOSDockTileIntegration.cs).
// "light" draws the light tile. Anything else, or no value at all, gives the Dock back the bundle's icon, the dark
// one. While Beutl runs, its applicationIconImage covers this tile.
@objc(BeutlDockTilePlugIn)
final class BeutlDockTilePlugIn: NSObject, NSDockTilePlugIn {
    // These must match MacOSDockTileIntegration.cs. The domain is Beutl's bundle identifier.
    private static let domain = "net.beditor.beutl" as CFString
    private static let key = "AppIconVariant" as CFString
    private static let changed = Notification.Name("net.beditor.beutl.AppIconChanged")

    // The Dock's process shows NSLog text as <private>. These messages hold no user data, so they are public.
    private static let logger = Logger(subsystem: "net.beditor.beutl.docktile", category: "DockTile")

    private var tile: NSDockTile?
    private var observer: NSObjectProtocol?

    // The Dock calls this with the tile when it loads the plug-in, and with nil when the tile leaves the Dock.
    func setDockTile(_ dockTile: NSDockTile?) {
        tile = dockTile
        guard dockTile != nil else {
            if let observer {
                DistributedNotificationCenter.default().removeObserver(observer)
            }

            observer = nil
            return
        }

        if observer == nil {
            observer = DistributedNotificationCenter.default().addObserver(
                forName: Self.changed, object: nil, queue: .main
            ) { [weak self] _ in
                self?.update()
            }
        }

        update()
    }

    private func update() {
        guard let tile else { return }

        // Drops this process's cached copy of Beutl's preferences, so that the value Beutl has just written is read.
        CFPreferencesAppSynchronize(Self.domain)
        let variant = CFPreferencesCopyAppValue(Self.key, Self.domain) as? String
        if variant == "light" {
            if let image = Bundle(for: BeutlDockTilePlugIn.self).image(forResource: "rounded-logo-light") {
                let view = NSImageView(frame: NSRect(origin: .zero, size: tile.size))
                view.image = image
                view.imageScaling = .scaleProportionallyUpOrDown
                view.autoresizingMask = [.width, .height]
                tile.contentView = view
            } else {
                Self.logger.error("The light app icon is missing from the Dock tile plug-in.")
                tile.contentView = nil
            }
        } else {
            tile.contentView = nil
        }

        tile.display()
        Self.logger.log("Showing the \(variant ?? "default", privacy: .public) app icon.")
    }
}
