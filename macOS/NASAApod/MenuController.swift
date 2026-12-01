//
//  MenuController.swift
//  NASA APOD
//
//  The menu-bar front end. The status item is the app's only entry
//  point, so it is always created and there is deliberately no
//  "hide icon" option anywhere. The menu is rebuilt on every open
//  from ApodService's current state.
//

import Cocoa
import OSLog

private let logger = Logger(
    subsystem: Logging.subsystem,
    category: Logging.Category.Menu.rawValue
)

class MenuController: NSObject {
    private let service: ApodService
    private let settings = Settings()
    private var statusItem: NSStatusItem?
    private var menu: NSMenu?
    private var hoverPreview: HoverPreviewController?
    private var hoverTimer: Timer?

    var onShowSettings: (() -> Void)?
    var onShowDetail: ((ApodEntry) -> Void)?

    init(service: ApodService) {
        self.service = service
        super.init()
    }

    @MainActor
    func setup() {
        guard statusItem == nil else { return }
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if let button = item.button {
            if let symbol = NSImage(systemSymbolName: "moon.stars", accessibilityDescription: "NASA APOD") {
                button.image = symbol
            } else {
                button.title = "🔭"
            }
            button.toolTip = "NASA APOD"
        }
        let menu = NSMenu()
        menu.delegate = self
        menu.autoenablesItems = false
        item.menu = menu
        self.statusItem = item
        self.menu = menu

        if let button = item.button {
            // 2.0.2: hover-preview tracking. The panel it drives is
            // gated by the HoverPreview setting (default off); the
            // tracking area itself is always installed so toggling
            // the setting takes effect without a relaunch.
            button.addTrackingArea(NSTrackingArea(
                rect: button.bounds,
                options: [.mouseEnteredAndExited, .activeAlways, .inVisibleRect],
                owner: self, userInfo: nil))
        }

        service.onChange = { [weak self] in
            // State changed under a closed menu; the next open
            // rebuilds anyway (menuNeedsUpdate), nothing to do here.
            // A visible hover preview is simply hidden — the next
            // hover shows the new picture.
            self?.hideHoverPreview()
        }
    }

    // MARK: - Hover preview (2.0.2)

    /// The dwell mirrors the Windows app: the preview only appears
    /// after the pointer has rested on the icon for a moment, so
    /// sweeping across the menu bar never flashes it. It hides the
    /// moment the pointer leaves or the menu opens — the menu
    /// always wins, which is why the setting defaults to off.
    @objc func mouseEntered(with event: NSEvent) {
        guard settings.hoverPreview,
              service.displayImage != nil,
              service.currentEntry != nil else { return }
        hoverTimer?.invalidate()
        hoverTimer = Timer.scheduledTimer(withTimeInterval: 0.45, repeats: false) { [weak self] _ in
            self?.showHoverPreview()
        }
    }

    @objc func mouseExited(with event: NSEvent) {
        hideHoverPreview()
    }

    private func showHoverPreview() {
        guard settings.hoverPreview,
              let image = service.displayImage,
              let entry = service.currentEntry,
              let button = statusItem?.button else { return }
        if hoverPreview == nil { hoverPreview = HoverPreviewController() }
        hoverPreview?.show(image: image, title: entry.title, date: entry.date, anchoredTo: button)
    }

    private func hideHoverPreview() {
        hoverTimer?.invalidate()
        hoverTimer = nil
        hoverPreview?.hide()
    }

    // MARK: - Menu construction

    @MainActor
    private func rebuildMenu() {
        guard let menu else { return }
        menu.removeAllItems()

        switch service.state {
        case .loading:
            menu.addItem(disabledItem(NSLocalizedString("Loading…", comment: "Menu header while fetching")))
        case .error(let message):
            let header = disabledItem(NSLocalizedString("Couldn't load today's picture", comment: "Menu header on error"))
            menu.addItem(header)
            let detail = NSMenuItem(title: message, action: nil, keyEquivalent: "")
            detail.isEnabled = false
            menu.addItem(detail)
        case .loaded(let entry):
            // The picture leads and the title under it names the
            // day — the Windows menu's layout (Fred, 2026-12-01).
            // No date prefix: it only lengthened the line. The
            // title item itself reveals the day's file when
            // clicked, like the Windows title item.
            if let image = service.displayImage {
                menu.addItem(thumbnailItem(image: image))
            }

            let title = NSMenuItem(title: entry.title, action: #selector(revealCurrentFile), keyEquivalent: "")
            title.target = self
            title.attributedTitle = NSAttributedString(
                string: entry.title,
                attributes: [.font: NSFont.boldSystemFont(ofSize: 13)])
            menu.addItem(title)

            if entry.isVideo {
                menu.addItem(disabledItem(NSLocalizedString("Today's entry is a video", comment: "Menu note on video days")))
                let watch = actionItem(NSLocalizedString("Watch Video", comment: "Menu item"), #selector(watchVideo))
                menu.addItem(watch)
                if let localVideo = entry.localVideoURL {
                    let archived = NSMenuItem(
                        title: String(format: NSLocalizedString("Video archived: %@", comment: "Menu item"), localVideo.lastPathComponent),
                        action: #selector(revealArchivedVideo), keyEquivalent: "")
                    archived.target = self
                    archived.representedObject = localVideo
                    menu.addItem(archived)
                } else if entry.videoTooLarge {
                    menu.addItem(disabledItem(NSLocalizedString("Video is large (over 100 MB) — link only", comment: "Menu note")))
                }
            }

        }

        // The title names the current day; Refresh and below are
        // actions — different groups, hence the break. Items and
        // order match the Windows menu exactly (Fred, 2026-12-01):
        // Refresh, the APOD site, Explanation, Wallpaper. (The
        // old Open Archive Folder item went with the alignment —
        // the title item now reveals the day's file instead.)
        menu.addItem(previewStyleItem())
        menu.addItem(NSMenuItem.separator())
        menu.addItem(actionItem(NSLocalizedString("Refresh", comment: "Menu item"), #selector(refresh)))
        menu.addItem(actionItem(NSLocalizedString("Open APOD Website", comment: "Menu item"), #selector(openAPODWebsite)))
        if case .loaded = service.state {
            menu.addItem(actionItem(NSLocalizedString("View Explanation…", comment: "Menu item"), #selector(viewExplanation)))
            menu.addItem(wallpaperItem())
        }

        menu.addItem(NSMenuItem.separator())

        menu.addItem(actionItem(NSLocalizedString("Settings…", comment: "Menu item"), #selector(showSettings)))
        menu.addItem(actionItem(NSLocalizedString("Check for Updates...", comment: "Menu item"), #selector(checkForAppUpdate)))
        menu.addItem(actionItem(NSLocalizedString("About…", comment: "Menu item"), #selector(showAbout)))
        let quit = NSMenuItem(title: NSLocalizedString("Quit", comment: "Menu item"),
                              action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        menu.addItem(quit)
    }

    private func disabledItem(_ title: String) -> NSMenuItem {
        let item = NSMenuItem(title: title, action: nil, keyEquivalent: "")
        item.isEnabled = false
        return item
    }

    private func actionItem(_ title: String, _ action: Selector, enabled: Bool = true) -> NSMenuItem {
        let item = NSMenuItem(title: title, action: action, keyEquivalent: "")
        item.target = self
        item.isEnabled = enabled
        return item
    }

    private func thumbnailItem(image: NSImage) -> NSMenuItem {
        // The framing is a Settings choice (Fred, 2026-12-01:
        // keep both, let the user choose). Default: the frame
        // follows the picture — fit inside 320x240 keeping the
        // aspect, then the view hugs the result, so a portrait
        // leaves no side slabs and nothing is cropped. Optional:
        // a fixed 320x240 frame on the hover panel's dark ground,
        // the picture centred whole inside it, BW-card style.
        let fixed = settings.menuPreviewFixed
        let width: CGFloat
        let height: CGFloat
        if fixed {
            width = 320
            height = 240
        } else {
            let iw = max(image.size.width, 1)
            let ih = max(image.size.height, 1)
            let scale = min(320 / iw, 240 / ih)
            width = (iw * scale).rounded()
            height = (ih * scale).rounded()
        }
        let imageView = NSImageView(frame: NSRect(x: 10, y: 4, width: width, height: height))
        imageView.image = image
        imageView.imageScaling = .scaleProportionallyUpOrDown
        let container = NSView(frame: NSRect(x: 0, y: 0, width: width + 20, height: height + 8))
        if fixed {
            container.wantsLayer = true
            container.layer?.backgroundColor = NSColor(
                red: 24.0 / 255, green: 24.0 / 255, blue: 28.0 / 255, alpha: 1).cgColor
        }
        container.addSubview(imageView)
        let item = NSMenuItem(title: "", action: nil, keyEquivalent: "")
        item.view = container
        item.isEnabled = false
        return item
    }

    // MARK: - Actions

    @objc private func refresh() {
        service.refresh()
    }

    @objc private func viewExplanation() {
        guard let entry = service.currentEntry else { return }
        onShowDetail?(entry)
    }

    @objc private func watchVideo() {
        guard let entry = service.currentEntry else { return }
        if let local = entry.localVideoURL {
            NSWorkspace.shared.open(local)
        } else if let url = entry.videoURL {
            NSWorkspace.shared.open(url)
        }
    }

    @objc private func revealArchivedVideo(_ sender: NSMenuItem) {
        guard let url = sender.representedObject as? URL else { return }
        NSWorkspace.shared.activateFileViewerSelecting([url])
    }

    /// The title item's action: reveal the day's archived file,
    /// like the Windows title item. Falls back to the archive
    /// folder itself when the day has no local file.
    @objc private func revealCurrentFile() {
        guard let entry = service.currentEntry else { return }
        if let url = entry.localImageURL ?? entry.localVideoURL {
            NSWorkspace.shared.activateFileViewerSelecting([url])
        } else {
            openArchiveFolder()
        }
    }

    @objc private func openAPODWebsite() {
        NSWorkspace.shared.open(URL(string: "https://apod.nasa.gov/apod/")!)
    }

    /// "Set as Wallpaper" carries a submenu with the three fits;
    /// picking one sets the wallpaper in that fit at once. The
    /// choice lives here, not in Settings — Fred's call
    /// (2026-11-30): three options, chosen where they are used.
    private func wallpaperItem() -> NSMenuItem {
        let parent = NSMenuItem(title: NSLocalizedString("Set as Wallpaper", comment: "Menu item"),
                                action: nil, keyEquivalent: "")
        let submenu = NSMenu()
        let choices: [(String, Settings.WallpaperStyle)] = [
            (NSLocalizedString("Fill", comment: "Wallpaper style option"), .fill),
            (NSLocalizedString("Center", comment: "Wallpaper style option"), .center),
            (NSLocalizedString("Fit", comment: "Wallpaper style option"), .fit)
        ]
        for (title, style) in choices {
            let item = NSMenuItem(title: title, action: #selector(setAsWallpaper(_:)), keyEquivalent: "")
            item.target = self
            item.representedObject = style.rawValue
            submenu.addItem(item)
        }
        parent.submenu = submenu
        return parent
    }

    /// The preview's framing, picked right here under the title
    /// (Fred, 2026-12-01, from his own testing): two choices do
    /// not earn a Settings detour. The check mark shows the
    /// current framing; picking the other one applies at once.
    /// Same menuPreviewFixed setting the Settings window edits,
    /// read fresh at every rebuild, so the thumbnail and the
    /// check mark are never out of date.
    private func previewStyleItem() -> NSMenuItem {
        let parent = NSMenuItem(title: NSLocalizedString("Menu Preview Style", comment: "Menu item"),
                                action: nil, keyEquivalent: "")
        let submenu = NSMenu()
        let choices: [(String, String)] = [
            (NSLocalizedString("Frame follows picture", comment: "Preview framing option"), "fit"),
            (NSLocalizedString("Fixed frame, dark backing", comment: "Preview framing option"), "fixed")
        ]
        for (title, tag) in choices {
            let item = NSMenuItem(title: title, action: #selector(setPreviewStyle(_:)), keyEquivalent: "")
            item.target = self
            item.representedObject = tag
            item.state = (settings.menuPreviewFixed == (tag == "fixed")) ? .on : .off
            submenu.addItem(item)
        }
        parent.submenu = submenu
        return parent
    }

    @objc private func setPreviewStyle(_ sender: NSMenuItem) {
        settings.menuPreviewFixed = (sender.representedObject as? String) == "fixed"
    }

    @objc private func setAsWallpaper(_ sender: NSMenuItem) {
        let style = Settings.WallpaperStyle(rawValue: sender.representedObject as? String ?? "") ?? .fill
        guard let entry = service.currentEntry else { return }
        Task { [weak self] in
            guard let file = await self?.service.wallpaperFile(for: entry) else { return }
            await MainActor.run {
                do {
                    for screen in NSScreen.screens {
                        try NSWorkspace.shared.setDesktopImageURL(file, for: screen, options: style.desktopImageOptions)
                    }
                } catch {
                    logger.error("Failed to set desktop image: \(error.localizedDescription, privacy: .public)")
                }
            }
        }
    }

    @objc private func openArchiveFolder() {
        guard let dir = ApodConfig.effectiveArchiveDirectory() else { return }
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        NSWorkspace.shared.open(dir)
    }

    @objc private func showSettings() {
        onShowSettings?()
    }

    @objc private func checkForAppUpdate() {
        Task {
            await AppUpdateManager.checkForUpdate(notifyUserAboutNoNewVersion: true)
        }
    }

    // The house About, same as our other programs: the standard
    // panel shows name and version from the bundle; the credits
    // carry Idea: Otakun, Coding: Dash and a link labelled
    // "GitHub Repository" (never the raw URL as the link text).
    @objc private func showAbout() {
        let credits = NSMutableAttributedString()
        let textAttrs: [NSAttributedString.Key: Any] = [
            .font: NSFont.systemFont(ofSize: 11),
            .foregroundColor: NSColor.labelColor
        ]
        credits.append(NSAttributedString(string: "Idea: Otakun\nCoding: Dash\n", attributes: textAttrs))
        let linkAttrs: [NSAttributedString.Key: Any] = [
            .font: NSFont.systemFont(ofSize: 11),
            .link: URL(string: "https://github.com/iam-otakun/NASA-APOD")!
        ]
        credits.append(NSAttributedString(string: "GitHub Repository", attributes: linkAttrs))
        let paragraph = NSMutableParagraphStyle()
        paragraph.alignment = .center
        credits.addAttribute(.paragraphStyle, value: paragraph, range: NSRange(location: 0, length: credits.length))
        NSApp.activate(ignoringOtherApps: true)
        NSApp.orderFrontStandardAboutPanel(options: [.credits: credits])
    }
}

extension MenuController: NSMenuDelegate {
    func menuNeedsUpdate(_ menu: NSMenu) {
        rebuildMenu()
    }

    func menuWillOpen(_ menu: NSMenu) {
        // The preview must never fight the opening menu — the very
        // conflict the default-off setting exists to avoid.
        hideHoverPreview()
    }
}

/// The hover preview panel (2.0.2), the Mac counterpart of the
/// Windows app's PreviewForm: a borderless, non-activating panel
/// holding the day's picture over its title and date, on the same
/// dark ground. It never takes focus, and it is only ever shown
/// while the pointer rests on the menu-bar icon with the
/// HoverPreview setting on and a display image available.
private class HoverPreviewController {
    private let panel: NSPanel
    private let content = NSView()
    private let imageView = NSImageView()
    private let titleLabel = NSTextField(labelWithString: "")
    private let dateLabel = NSTextField(labelWithString: "")

    init() {
        panel = NSPanel(
            contentRect: NSRect(x: 0, y: 0, width: 320, height: 240),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered, defer: true)
        panel.level = .popUpMenu
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true

        content.wantsLayer = true
        content.layer?.backgroundColor = NSColor(
            red: 24.0 / 255, green: 24.0 / 255, blue: 28.0 / 255, alpha: 1).cgColor
        content.layer?.cornerRadius = 10
        panel.contentView = content

        imageView.imageScaling = .scaleProportionallyUpOrDown
        content.addSubview(imageView)

        titleLabel.font = NSFont.boldSystemFont(ofSize: 13)
        titleLabel.textColor = .white
        titleLabel.lineBreakMode = .byTruncatingTail
        content.addSubview(titleLabel)

        dateLabel.font = NSFont.systemFont(ofSize: 12)
        dateLabel.textColor = NSColor(white: 0.65, alpha: 1)
        content.addSubview(dateLabel)
    }

    func show(image: NSImage, title: String, date: String, anchoredTo button: NSStatusBarButton) {
        guard let buttonWindow = button.window else { return }
        let screen = buttonWindow.screen ?? NSScreen.main
        let visible = screen?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1440, height: 900)

        // Fit the picture inside 720 wide and 85% of the visible
        // height (less the text block), never upscaling — the
        // Windows PreviewForm's sizing rules.
        let maxWidth: CGFloat = 720
        let maxHeight = max(120, visible.height * 0.85 - 66)
        let iw = max(image.size.width, 1)
        let ih = max(image.size.height, 1)
        let scale = min(1, maxWidth / iw, maxHeight / ih)
        let imgW = (iw * scale).rounded()
        let imgH = (ih * scale).rounded()

        let panelW = imgW + 16
        let panelH = imgH + 58
        imageView.frame = NSRect(x: 8, y: 50, width: imgW, height: imgH)
        imageView.image = image
        titleLabel.frame = NSRect(x: 8, y: 27, width: imgW, height: 18)
        titleLabel.stringValue = title
        dateLabel.frame = NSRect(x: 8, y: 8, width: imgW, height: 15)
        dateLabel.stringValue = date

        // Hang the panel under the icon, right-aligned with it and
        // clamped inside the visible frame.
        let bf = buttonWindow.frame
        var x = bf.maxX - panelW
        x = min(max(x, visible.minX + 4), visible.maxX - panelW - 4)
        var y = bf.minY - panelH - 4
        if y < visible.minY + 4 { y = visible.minY + 4 }
        panel.setFrame(NSRect(x: x, y: y, width: panelW, height: panelH), display: true)
        panel.orderFrontRegardless()
    }

    func hide() {
        panel.orderOut(nil)
    }
}
