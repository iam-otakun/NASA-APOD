//
//  DetailWindowController.swift
//  NASA APOD
//
//  The explanation window: the day's picture (or a video's first
//  frame) large, with title, date, credit and the full explanation,
//  and Previous / Next buttons that walk the local archive by date.
//

import Cocoa
import OSLog

private let logger = Logger(
    subsystem: Logging.subsystem,
    category: Logging.Category.Menu.rawValue
)

class DetailWindowController: NSWindowController {
    private let imageView = ZoomImageView()
    private let zoomView = ZoomScrollView()
    private let splitView = NSSplitView()
    private let picturePane = NSView()
    private let textPane = NSView()
    private let pctPill = PillView(horizontalPadding: 6, verticalPadding: 2)
    private let hintPill = PillView(horizontalPadding: 8, verticalPadding: 3)
    private let titleLabel = NSTextField(labelWithString: "")
    private let subLabel = NSTextField(labelWithString: "")
    private let explanationView = NSTextView()
    private let positionLabel = NSTextField(labelWithString: "")
    private let prevButton = NSButton(title: "", target: nil, action: nil)
    private let nextButton = NSButton(title: "", target: nil, action: nil)
    private let watchButton = NSButton(title: "", target: nil, action: nil)
    private let wallpaperButton = NSButton(title: "", target: nil, action: nil)
    private let fontMinusButton = NSButton(title: "", target: nil, action: nil)
    private let fontPlusButton = NSButton(title: "", target: nil, action: nil)
    private let modeControl = NSSegmentedControl()
    private let settings = Settings()

    // Translation (2.1.0): the mode bar's three presentations of
    // the explanation, rendered by renderText() with a generation
    // counter so a slow translation for a day already navigated
    // away from cannot land. cleanSubText is the date-and-credit
    // line without the failure note a failed render appends.
    private var translationMode: String { settings.translationMode }
    private var renderGen = 0
    private var cleanSubText = ""

    private var entries: [ArchivedEntry] = []
    private var index: Int = 0
    /// Picture for the entry the window was opened with, when the
    /// service already has it (saves a second download / frame pass).
    private var preloadedImages: [String: NSImage] = [:]

    // Picture zoom state (2.0.3). `isAtFit` tracks whether the
    // picture is at its fitted scale so a window resize can keep it
    // fitted; the clip-view bookkeeping tells a resize (the clip's
    // frame changed) apart from a zoom (only its visible rect did).
    private var currentImage: NSImage?
    private var isAtFit = true
    private var lastClipFrameSize: NSSize = .zero
    private var lastMagnification: CGFloat = 1
    private var suppressZoomNote = false
    private var pctHideTimer: Timer?
    private var keyMonitor: Any?
    /// Set once the saved splitter position has been applied, so
    /// the layout passes before that cannot overwrite the stored
    /// height with a not-yet-restored one.
    private var splitRestored = false

    deinit {
        removeKeyMonitor()
        NotificationCenter.default.removeObserver(self)
    }

    convenience init() {
        let window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 700, height: 800),
            styleMask: [.titled, .closable, .resizable, .miniaturizable],
            backing: .buffered, defer: false)
        window.title = "NASA APOD"
        window.minSize = NSSize(width: 560, height: 560)
        self.init(window: window)
        buildUI()
    }

    private func buildUI() {
        guard let content = window?.contentView else { return }

        // 2.0.3: the picture lives in a zooming scroll view, the
        // macOS twin of the Windows canvas. The image view is the
        // document, sized to the picture's native pixels; the scroll
        // view magnifies it (fit … fit×8, pinch included), the wheel
        // zooms at the cursor, a drag pans, a double-click or Esc
        // returns to fit. The two pills float over the picture: the
        // magnification at the top right while zooming, and the
        // standing hint at the bottom centre for big pictures.
        let clip = CenteringClipView()
        clip.drawsBackground = false
        clip.postsBoundsChangedNotifications = true
        clip.postsFrameChangedNotifications = true
        zoomView.contentView = clip
        zoomView.documentView = imageView
        zoomView.allowsMagnification = true
        zoomView.borderType = .noBorder
        zoomView.drawsBackground = true
        zoomView.backgroundColor = .black
        zoomView.hasVerticalScroller = true
        zoomView.hasHorizontalScroller = true
        zoomView.autohidesScrollers = true
        zoomView.translatesAutoresizingMaskIntoConstraints = false
        // The picture never dictates the window's width: a large
        // image's intrinsic size otherwise pushes this resizable
        // window far beyond its intended width at first layout —
        // part of why the window opened nearly full-screen even
        // after the explanation learned to wrap (Fred, 2026-11-30:
        // narrower and taller, please).
        zoomView.setContentHuggingPriority(.defaultLow, for: .horizontal)
        zoomView.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        picturePane.addSubview(zoomView)

        imageView.imageScaling = .scaleAxesIndependently
        imageView.onDoubleClick = { [weak self] in self?.resetZoomToFit() }

        NotificationCenter.default.addObserver(
            self, selector: #selector(clipViewDidChange(_:)),
            name: NSView.boundsDidChangeNotification, object: clip)
        NotificationCenter.default.addObserver(
            self, selector: #selector(clipViewDidChange(_:)),
            name: NSView.frameDidChangeNotification, object: clip)

        hintPill.label.stringValue = "🔍 " + NSLocalizedString(
            "Scroll to zoom · drag to look closer", comment: "Picture zoom hint")
        picturePane.addSubview(pctPill)
        picturePane.addSubview(hintPill)
        window?.delegate = self

        // 2.0.3: a draggable divider between the picture and the
        // text block (Fred) — the two live in an NSSplitView, the
        // picture pane on top and everything below it (title, date,
        // explanation, button bar) moving as one group in the text
        // pane. The picture keeps its height when the window is
        // resized (the higher holding priority); the text side
        // absorbs the change. The position is remembered in
        // Settings (see applySavedSplitPosition).
        splitView.isVertical = false
        splitView.dividerStyle = .thin
        splitView.delegate = self
        splitView.translatesAutoresizingMaskIntoConstraints = false
        splitView.addSubview(picturePane)
        splitView.addSubview(textPane)
        splitView.setHoldingPriority(NSLayoutConstraint.Priority(500), forSubviewAt: 0)
        splitView.setHoldingPriority(NSLayoutConstraint.Priority(250), forSubviewAt: 1)
        content.addSubview(splitView)
        NotificationCenter.default.addObserver(
            self, selector: #selector(splitViewDidResize(_:)),
            name: NSSplitView.didResizeSubviewsNotification, object: splitView)

        titleLabel.font = NSFont.boldSystemFont(ofSize: 16)
        titleLabel.lineBreakMode = .byTruncatingTail
        titleLabel.translatesAutoresizingMaskIntoConstraints = false
        textPane.addSubview(titleLabel)

        subLabel.font = NSFont.systemFont(ofSize: 12)
        subLabel.textColor = .secondaryLabelColor
        subLabel.lineBreakMode = .byTruncatingTail
        subLabel.translatesAutoresizingMaskIntoConstraints = false
        textPane.addSubview(subLabel)

        let scroll = NSScrollView()
        scroll.hasVerticalScroller = true
        scroll.borderType = .bezelBorder
        scroll.translatesAutoresizingMaskIntoConstraints = false
        explanationView.isEditable = false
        explanationView.isSelectable = true
        explanationView.font = NSFont.systemFont(ofSize: CGFloat(settings.explanationFontSize))
        explanationView.textContainerInset = NSSize(width: 8, height: 8)
        explanationView.minSize = NSSize(width: 0, height: 0)
        explanationView.maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: CGFloat.greatestFiniteMagnitude)
        explanationView.isVerticallyResizable = true
        explanationView.isHorizontallyResizable = false
        explanationView.autoresizingMask = [.width]
        explanationView.textContainer?.widthTracksTextView = true
        scroll.documentView = explanationView
        textPane.addSubview(scroll)

        // 2.1.0: the translation mode bar under the date line —
        // the Windows explanation window's three buttons as one
        // native segmented control. The pick is remembered in
        // Settings; bilingual (sentence by sentence) is the
        // default, Fred's choice: the original stays on screen
        // and a bad machine translation indicts itself.
        modeControl.segmentCount = 3
        modeControl.setLabel(NSLocalizedString("Original", comment: "Translation mode"), forSegment: 0)
        modeControl.setLabel(NSLocalizedString("Bilingual", comment: "Translation mode"), forSegment: 1)
        modeControl.setLabel(NSLocalizedString("Translation", comment: "Translation mode"), forSegment: 2)
        modeControl.segmentStyle = .rounded
        modeControl.segmentDistribution = .fillEqually
        modeControl.selectedSegment = Self.segment(forMode: translationMode)
        modeControl.target = self
        modeControl.action = #selector(modeChanged)
        modeControl.translatesAutoresizingMaskIntoConstraints = false
        textPane.addSubview(modeControl)

        // The text view is sized the classic frame-based way —
        // isVerticallyResizable plus the .width autoresizing mask
        // plus widthTracksTextView above: the scroll view sets its
        // width to the clip view's width (so the text wraps at the
        // window's width) and its height to the laid-out text (so
        // the overflow scrolls). Do NOT put Auto Layout
        // constraints on the text view: 2.0.2 pinned its width to
        // the clip view to fix the unwrapped-width window growth,
        // but under constraints the text view's height collapses
        // and the scroll view sees no overflow at all — the text
        // was clipped at the visible height with no way to scroll
        // to the rest (Fred, 2026-12-02, reading the longer
        // bilingual text). A standalone harness replicating this
        // setup measured it: constraints — frame height 0,
        // scroller knob 0; frame-based — frame height beyond the
        // clip, knob 0.51. The 2.0.2 growth cannot recur through
        // this path: a frame-sized document view feeds no
        // intrinsic width back into the layout system.

        let bar = NSStackView()
        bar.orientation = .horizontal
        bar.spacing = 10
        bar.translatesAutoresizingMaskIntoConstraints = false
        textPane.addSubview(bar)

        prevButton.title = NSLocalizedString("Previous", comment: "Button")
        prevButton.bezelStyle = .rounded
        prevButton.target = self
        prevButton.action = #selector(goPrevious)
        nextButton.title = NSLocalizedString("Next", comment: "Button")
        nextButton.bezelStyle = .rounded
        nextButton.target = self
        nextButton.action = #selector(goNext)
        watchButton.title = NSLocalizedString("Watch Video", comment: "Button")
        watchButton.bezelStyle = .rounded
        watchButton.target = self
        watchButton.action = #selector(watchVideo)
        wallpaperButton.title = NSLocalizedString("Set as Wallpaper", comment: "Button")
        wallpaperButton.bezelStyle = .rounded
        wallpaperButton.target = self
        wallpaperButton.action = #selector(setAsWallpaper)
        positionLabel.font = NSFont.systemFont(ofSize: 12)
        positionLabel.textColor = .secondaryLabelColor

        fontMinusButton.title = "−"
        fontMinusButton.bezelStyle = .rounded
        fontMinusButton.target = self
        fontMinusButton.action = #selector(decreaseFont)
        fontMinusButton.widthAnchor.constraint(equalToConstant: 30).isActive = true
        fontPlusButton.title = "+"
        fontPlusButton.bezelStyle = .rounded
        fontPlusButton.target = self
        fontPlusButton.action = #selector(increaseFont)
        fontPlusButton.widthAnchor.constraint(equalToConstant: 30).isActive = true

        let spacer = NSView()
        spacer.setContentHuggingPriority(.defaultLow, for: .horizontal)
        bar.addArrangedSubview(prevButton)
        bar.addArrangedSubview(nextButton)
        bar.addArrangedSubview(positionLabel)
        bar.addArrangedSubview(fontMinusButton)
        bar.addArrangedSubview(fontPlusButton)
        bar.addArrangedSubview(spacer)
        bar.addArrangedSubview(watchButton)
        bar.addArrangedSubview(wallpaperButton)

        NSLayoutConstraint.activate([
            splitView.topAnchor.constraint(equalTo: content.topAnchor, constant: 12),
            splitView.leadingAnchor.constraint(equalTo: content.leadingAnchor, constant: 16),
            splitView.trailingAnchor.constraint(equalTo: content.trailingAnchor, constant: -16),
            splitView.bottomAnchor.constraint(equalTo: content.bottomAnchor),

            zoomView.topAnchor.constraint(equalTo: picturePane.topAnchor),
            zoomView.leadingAnchor.constraint(equalTo: picturePane.leadingAnchor),
            zoomView.trailingAnchor.constraint(equalTo: picturePane.trailingAnchor),
            zoomView.bottomAnchor.constraint(equalTo: picturePane.bottomAnchor),

            pctPill.topAnchor.constraint(equalTo: zoomView.topAnchor, constant: 10),
            pctPill.trailingAnchor.constraint(equalTo: zoomView.trailingAnchor, constant: -10),
            hintPill.centerXAnchor.constraint(equalTo: zoomView.centerXAnchor),
            hintPill.bottomAnchor.constraint(equalTo: zoomView.bottomAnchor, constant: -12),

            titleLabel.topAnchor.constraint(equalTo: textPane.topAnchor, constant: 10),
            titleLabel.leadingAnchor.constraint(equalTo: textPane.leadingAnchor),
            titleLabel.trailingAnchor.constraint(equalTo: textPane.trailingAnchor),

            subLabel.topAnchor.constraint(equalTo: titleLabel.bottomAnchor, constant: 3),
            subLabel.leadingAnchor.constraint(equalTo: titleLabel.leadingAnchor),
            subLabel.trailingAnchor.constraint(equalTo: titleLabel.trailingAnchor),

            modeControl.topAnchor.constraint(equalTo: subLabel.bottomAnchor, constant: 8),
            modeControl.leadingAnchor.constraint(equalTo: textPane.leadingAnchor),
            modeControl.trailingAnchor.constraint(equalTo: textPane.trailingAnchor),

            scroll.topAnchor.constraint(equalTo: modeControl.bottomAnchor, constant: 10),
            scroll.leadingAnchor.constraint(equalTo: textPane.leadingAnchor),
            scroll.trailingAnchor.constraint(equalTo: textPane.trailingAnchor),

            bar.topAnchor.constraint(equalTo: scroll.bottomAnchor, constant: 10),
            bar.leadingAnchor.constraint(equalTo: textPane.leadingAnchor),
            bar.trailingAnchor.constraint(equalTo: textPane.trailingAnchor),
            bar.bottomAnchor.constraint(equalTo: textPane.bottomAnchor, constant: -12),
            bar.heightAnchor.constraint(equalToConstant: 28)
        ])

        refreshFontButtons()
    }

    // MARK: - Presentation

    /// Open on `entry` (converted from the service's current day),
    /// with the rest of the local archive around it for browsing.
    func present(entry: ApodEntry, preloadedImage: NSImage?) {
        let archived = ArchivedEntry(
            date: entry.date, title: entry.title, credit: entry.credit,
            explanation: entry.explanation,
            mediaLabel: entry.isVideo ? "Video" : "Image",
            mediaURL: entry.isVideo ? entry.videoURL : entry.originalURL,
            imageFile: entry.localImageURL, videoFile: entry.localVideoURL)
        if let preloadedImage {
            preloadedImages[entry.date] = preloadedImage
        }

        var all: [ArchivedEntry] = []
        if let dir = ApodConfig.effectiveArchiveDirectory() {
            all = ArchiveLibrary.load(from: dir)
        }
        if let existing = all.firstIndex(where: { $0.date == archived.date }) {
            // The archive copy wins: it knows its media files.
            var merged = all[existing]
            if merged.explanation.isEmpty { merged.explanation = archived.explanation }
            if merged.credit.isEmpty { merged.credit = archived.credit }
            all[existing] = merged
            entries = all
            index = existing
        } else {
            all.append(archived)
            entries = all.sorted { $0.date < $1.date }
            index = entries.firstIndex(where: { $0.date == archived.date }) ?? 0
        }

        updateUI()
        showWindow(nil)
        window?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
        installKeyMonitor()
        // updateUI ran before the window was on screen, when the
        // picture area may not have had its real size yet; with
        // layout forced, restore the splitter against the true
        // height and fit the picture against the true area.
        window?.contentView?.layoutSubtreeIfNeeded()
        applySavedSplitPosition()
        if currentImage != nil { resetZoomToFit() }
    }

    private var current: ArchivedEntry? {
        return entries.indices.contains(index) ? entries[index] : nil
    }

    private func updateUI() {
        guard let entry = current else { return }
        window?.title = "NASA APOD — \(entry.date)"
        titleLabel.stringValue = entry.title
        var sub = entry.date
        if !entry.credit.isEmpty {
            sub += "   ·   " + entry.credit.replacingOccurrences(of: "Credit: ", with: "")
        }
        subLabel.stringValue = sub
        cleanSubText = sub
        modeControl.selectedSegment = Self.segment(forMode: translationMode)
        renderText()
        positionLabel.stringValue = "\(index + 1) / \(entries.count)"
        prevButton.isEnabled = index > 0
        nextButton.isEnabled = index < entries.count - 1
        watchButton.isHidden = !entry.isVideo
        setPicture(nil)

        if let preloaded = preloadedImages[entry.date] {
            setPicture(preloaded)
            return
        }
        if let file = entry.imageFile, let image = NSImage(contentsOf: file) {
            setPicture(image)
            return
        }
        if entry.isVideo {
            let source = entry.videoFile ?? entry.mediaURL
            if let source {
                Task { [weak self] in
                    let frame = await ApodService.firstFrame(for: source)
                    await MainActor.run {
                        guard let self, self.current?.date == entry.date else { return }
                        self.setPicture(frame)
                        if let frame { self.preloadedImages[entry.date] = frame }
                    }
                }
            }
            return
        }
        if let url = entry.mediaURL {
            Task { [weak self] in
                if let (data, _) = try? await URLSession.shared.data(from: url),
                   let image = NSImage(data: data) {
                    await MainActor.run {
                        guard let self, self.current?.date == entry.date else { return }
                        self.setPicture(image)
                        self.preloadedImages[entry.date] = image
                    }
                }
            }
        }
    }

    // MARK: - Translation (2.1.0)

    private static func segment(forMode mode: String) -> Int {
        switch mode {
        case "original": return 0
        case "translated": return 2
        default: return 1
        }
    }

    @objc private func modeChanged() {
        let modes = ["original", "bilingual", "translated"]
        let picked = modes[max(0, min(modeControl.selectedSegment, 2))]
        if picked != settings.translationMode {
            settings.translationMode = picked
        }
        renderText()
    }

    /// Show the current day's explanation in the picked mode —
    /// the Windows RenderText, step for step: original at once;
    /// a cached translation at once; otherwise the original under
    /// a "Translating…" line while the engines work, and the
    /// original again (with the failure noted on the date line)
    /// if both engines fail.
    private func renderText() {
        guard let entry = current else { return }
        let source = entry.explanation
        renderGen += 1
        let gen = renderGen
        subLabel.stringValue = cleanSubText
        explanationView.string = source
        explanationView.scrollToBeginningOfDocument(nil)
        if translationMode == "original" { return }
        let lang = Translator.targetLang()
        if source.trimmingCharacters(in: .whitespaces).isEmpty { return }
        if lang == "en" {
            // Nothing to translate into — say so on the date line
            // instead of silently showing the original (Fred,
            // 2026-12-02: a silent no-op reads as a broken feature).
            subLabel.stringValue = cleanSubText + " · "
                + NSLocalizedString("Already in English — choose a translation language in Settings to see a translation", comment: "Translation note")
            return
        }
        let paras = Translator.splitParagraphs(source)
        if paras.isEmpty { return }
        if let cache = Translator.loadCache(date: entry.date, lang: lang, sourceText: source) {
            explanationView.string = buildDisplay(cache, lang: lang)
            explanationView.scrollToBeginningOfDocument(nil)
            return
        }
        explanationView.string = NSLocalizedString("Translating…", comment: "Translation in progress")
            + "\n\n" + source
        let flat = paras.flatMap { $0 }
        let date = entry.date
        Task { [weak self] in
            let translated = await Translator.translate(flat, targetLang: lang)
            await MainActor.run {
                guard let self, gen == self.renderGen, self.current?.date == date else { return }
                guard let translated, translated.count == flat.count else {
                    self.explanationView.string = source
                    self.explanationView.scrollToBeginningOfDocument(nil)
                    self.subLabel.stringValue = self.cleanSubText + " · "
                        + NSLocalizedString("Translation failed — original shown", comment: "Translation failure note")
                    return
                }
                Translator.saveCache(date: date, lang: lang, sourceText: source,
                                     paras: paras, flatTranslated: translated)
                if let fresh = Translator.loadCache(date: date, lang: lang, sourceText: source) {
                    self.explanationView.string = self.buildDisplay(fresh, lang: lang)
                    self.explanationView.scrollToBeginningOfDocument(nil)
                }
            }
        }
    }

    /// Assemble a cached translation for display: bilingual
    /// stacks each English sentence over its translation;
    /// translated rejoins each paragraph's sentences (no spaces
    /// in Chinese, Japanese or Korean).
    private func buildDisplay(_ cache: Translator.CacheFile, lang: String) -> String {
        var out = ""
        var k = 0
        let noSpace = lang.hasPrefix("zh") || lang == "ja" || lang == "ko"
        for count in cache.paraCounts {
            if translationMode == "bilingual" {
                for _ in 0..<count {
                    let pair = cache.pairs[k]; k += 1
                    if !out.isEmpty { out += "\n\n" }
                    out += pair.en + "\n" + pair.zh
                }
            } else {
                if !out.isEmpty { out += "\n\n" }
                for j in 0..<count {
                    let pair = cache.pairs[k]; k += 1
                    if j > 0 && !noSpace { out += " " }
                    out += pair.zh
                }
            }
        }
        return out
    }

    // MARK: - Picture zoom (2.0.3)

    /// The picture's native pixel size — the yardstick for the fit
    /// scale and for the document's size, as on Windows, whose
    /// canvas measures the image in pixels rather than points.
    private func pixelSize(of image: NSImage) -> NSSize {
        var w = 0
        var h = 0
        for rep in image.representations {
            if let bitmap = rep as? NSBitmapImageRep {
                w = max(w, bitmap.pixelsWide)
                h = max(h, bitmap.pixelsHigh)
            }
        }
        if w > 0 && h > 0 { return NSSize(width: w, height: h) }
        return image.size
    }

    /// min(picture area / image) over both axes: the magnification
    /// at which the whole picture just fits the picture area.
    private var fitScale: CGFloat {
        guard let image = currentImage else { return 1 }
        let area = zoomView.contentSize
        let px = pixelSize(of: image)
        guard area.width > 0, area.height > 0, px.width > 0, px.height > 0 else { return 1 }
        return min(area.width / px.width, area.height / px.height)
    }

    private func setPicture(_ image: NSImage?) {
        currentImage = image
        imageView.image = image
        if let image {
            let px = pixelSize(of: image)
            imageView.frame = NSRect(x: 0, y: 0, width: px.width, height: px.height)
        } else {
            imageView.frame = .zero
        }
        resetZoomToFit()
        updateHint()
    }

    /// Back to the fitted view — magnification at the fit scale,
    /// picture centred. Switching days starts here; Esc and a
    /// double-click land here too (the Windows canvas's ResetZoom,
    /// which likewise shows no percent pill for the reset itself).
    private func resetZoomToFit() {
        let fit = fitScale
        suppressZoomNote = true
        zoomView.minMagnification = fit
        zoomView.maxMagnification = fit * 8
        zoomView.magnification = fit
        let clip = zoomView.contentView
        let centred = clip.constrainBoundsRect(NSRect(origin: .zero, size: clip.bounds.size))
        clip.bounds.origin = centred.origin
        zoomView.reflectScrolledClipView(clip)
        suppressZoomNote = false
        isAtFit = true
        lastMagnification = zoomView.magnification
        window?.invalidateCursorRects(for: imageView)
        updateHint()
    }

    /// Fred's standing-hint rule (2026-12-01): while the picture is
    /// large enough for zooming to reveal real detail — it must
    /// shrink to at most two-thirds to fit — the hint simply stays
    /// at the bottom centre; a smaller picture shows nothing. No
    /// timer, no "seen" flag.
    private func updateHint() {
        hintPill.isHidden = !(currentImage != nil && fitScale <= 0.66)
    }

    /// The magnification pill at the picture's top right (fit =
    /// 100%), shown while zooming and hidden again after ~0.9 s,
    /// as on Windows.
    private func showZoomPercent() {
        let fit = fitScale
        guard fit > 0 else { return }
        let pct = Int((zoomView.magnification / fit * 100).rounded())
        pctPill.label.stringValue = "\(pct)%"
        pctPill.isHidden = false
        pctHideTimer?.invalidate()
        pctHideTimer = Timer.scheduledTimer(withTimeInterval: 0.9, repeats: false) { [weak self] _ in
            self?.pctPill.isHidden = true
        }
    }

    /// The clip view reports window resizes (its frame changed)
    /// and zooms (only its visible rect changed) through the same
    /// notifications. Telling them apart keeps a fitted picture
    /// fitted across resizes, keeps a zoomed picture inside the
    /// allowed range, and catches pinch zooms — which NSScrollView
    /// performs itself — for the percent pill.
    @objc private func clipViewDidChange(_ note: Notification) {
        let clip = zoomView.contentView
        if clip.frame.size != lastClipFrameSize {
            lastClipFrameSize = clip.frame.size
            if currentImage != nil {
                if isAtFit {
                    resetZoomToFit()
                } else {
                    let fit = fitScale
                    zoomView.minMagnification = fit
                    zoomView.maxMagnification = fit * 8
                    if zoomView.magnification < fit {
                        resetZoomToFit()
                    }
                }
            }
            lastMagnification = zoomView.magnification
            updateHint()
            return
        }
        let mag = zoomView.magnification
        if mag != lastMagnification {
            lastMagnification = mag
            if !suppressZoomNote {
                isAtFit = mag <= fitScale * 1.001
                showZoomPercent()
                window?.invalidateCursorRects(for: imageView)
            }
        }
    }

    // MARK: - Splitter (2.0.3)

    /// The splitter's floors: the picture never goes under 120 pt,
    /// the text side never under 150 pt (the delegate methods at
    /// the bottom of the file enforce them while dragging).
    private static let picturePaneMinHeight: CGFloat = 120
    private static let textPaneMinHeight: CGFloat = 150

    /// Put the divider where Settings remembers it — or at the
    /// default 320 pt picture height on first run — clamped to
    /// what the current window height allows.
    private func applySavedSplitPosition() {
        let saved = settings.detailPictureHeight
        var target = saved > 0 ? CGFloat(saved) : 320
        let total = splitView.bounds.height
        if total > 0 {
            let maxPos = total - splitView.dividerThickness - Self.textPaneMinHeight
            target = min(max(target, Self.picturePaneMinHeight), max(maxPos, Self.picturePaneMinHeight))
        }
        splitRestored = true
        splitView.setPosition(target, ofDividerAt: 0)
    }

    /// Remember the picture height whenever the panes resize —
    /// after the saved position has been applied, so the layout
    /// passes of a still-unrestored window cannot overwrite the
    /// stored value. Window resizes leave the picture height
    /// unchanged (the text side absorbs them), so what lands here
    /// is the height the user actually chose.
    @objc private func splitViewDidResize(_ note: Notification) {
        guard splitRestored else { return }
        let height = picturePane.frame.height
        guard height > 0 else { return }
        settings.detailPictureHeight = Double(height)
    }

    // MARK: - Keyboard zoom

    /// + / − step the zoom and Esc returns to fit, as on Windows.
    /// A local event monitor (not a menu shortcut), so the keys
    /// work wherever focus sits inside this window — the font
    /// buttons and the selectable explanation included — without
    /// stealing them from other windows, and never when a Command,
    /// Control or Option modifier is down.
    private func installKeyMonitor() {
        guard keyMonitor == nil else { return }
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard let self, event.window === self.window else { return event }
            let mods = event.modifierFlags.intersection(.deviceIndependentFlagsMask)
            if mods.contains(.command) || mods.contains(.control) || mods.contains(.option) {
                return event
            }
            switch event.keyCode {
            case 24, 69: // "=" / "+" key, keypad "+"
                if self.currentImage != nil { self.zoomView.stepZoom(by: 1.2) }
                return nil
            case 27, 78: // "-" key, keypad "-"
                if self.currentImage != nil { self.zoomView.stepZoom(by: 1.0 / 1.2) }
                return nil
            case 53: // Esc
                guard self.currentImage != nil else { return event }
                self.resetZoomToFit()
                return nil
            default:
                return event
            }
        }
    }

    private func removeKeyMonitor() {
        if let keyMonitor {
            NSEvent.removeMonitor(keyMonitor)
            self.keyMonitor = nil
        }
    }

    // MARK: - Actions

    @objc private func goPrevious() {
        guard index > 0 else { return }
        index -= 1
        updateUI()
    }

    @objc private func goNext() {
        guard index < entries.count - 1 else { return }
        index += 1
        updateUI()
    }

    // MARK: - Explanation font size

    /// The − / + buttons step the explanation's font through this
    /// range and disable at its ends — Fred's spec (2026-11-30):
    /// thresholds, so a button grey-outs instead of silently doing
    /// nothing past the smallest or largest size.
    private static let fontSizeRange: ClosedRange<Double> = 11...20

    @objc private func decreaseFont() {
        setExplanationFontSize(settings.explanationFontSize - 1)
    }

    @objc private func increaseFont() {
        setExplanationFontSize(settings.explanationFontSize + 1)
    }

    private func setExplanationFontSize(_ newValue: Double) {
        let clamped = min(max(newValue, Self.fontSizeRange.lowerBound), Self.fontSizeRange.upperBound)
        settings.explanationFontSize = clamped
        explanationView.font = NSFont.systemFont(ofSize: CGFloat(clamped))
        refreshFontButtons()
    }

    private func refreshFontButtons() {
        let size = settings.explanationFontSize
        fontMinusButton.isEnabled = size > Self.fontSizeRange.lowerBound
        fontPlusButton.isEnabled = size < Self.fontSizeRange.upperBound
    }

    @objc private func watchVideo() {
        guard let entry = current else { return }
        if let file = entry.videoFile {
            NSWorkspace.shared.open(file)
        } else if let url = entry.mediaURL {
            NSWorkspace.shared.open(url)
        }
    }

    /// The button pops the same three-fit menu as the menu-bar
    /// menu; picking a fit sets the wallpaper in it at once.
    @objc private func setAsWallpaper() {
        let menu = NSMenu()
        let choices: [(String, Settings.WallpaperStyle)] = [
            (NSLocalizedString("Fill", comment: "Wallpaper style option"), .fill),
            (NSLocalizedString("Center", comment: "Wallpaper style option"), .center),
            (NSLocalizedString("Fit", comment: "Wallpaper style option"), .fit)
        ]
        for (title, style) in choices {
            let item = NSMenuItem(title: title, action: #selector(applyWallpaperStyle(_:)), keyEquivalent: "")
            item.target = self
            item.representedObject = style.rawValue
            menu.addItem(item)
        }
        menu.popUp(positioning: nil,
                   at: NSPoint(x: 0, y: wallpaperButton.bounds.height + 4),
                   in: wallpaperButton)
    }

    @objc private func applyWallpaperStyle(_ sender: NSMenuItem) {
        let style = Settings.WallpaperStyle(rawValue: sender.representedObject as? String ?? "") ?? .fill
        guard let entry = current else { return }
        Task { [weak self] in
            let file = await Self.wallpaperFile(for: entry)
            guard let file else { return }
            await MainActor.run {
                do {
                    for screen in NSScreen.screens {
                        try NSWorkspace.shared.setDesktopImageURL(file, for: screen, options: style.desktopImageOptions)
                    }
                } catch {
                    logger.error("Failed to set desktop image: \(error.localizedDescription, privacy: .public)")
                }
            }
            _ = self
        }
    }

    /// A JPEG on disk for the wallpaper: the archived picture, a
    /// downloaded original, or a video's first frame — the same
    /// fallbacks as ApodService.wallpaperFile, for archive entries.
    private static func wallpaperFile(for entry: ArchivedEntry) async -> URL? {
        if let file = entry.imageFile {
            return file
        }
        let caches = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask).first!
            .appendingPathComponent("com.otakun.NASAApod", isDirectory: true)
        try? FileManager.default.createDirectory(at: caches, withIntermediateDirectories: true)
        let base = entry.title
            .replacingOccurrences(of: "/", with: "-")
            .replacingOccurrences(of: ":", with: "-")
            .replacingOccurrences(of: "\\", with: "-")
            .trimmingCharacters(in: .whitespaces)
        let target = caches.appendingPathComponent("\(entry.date) \(base).jpg")
        if FileManager.default.fileExists(atPath: target.path) {
            return target
        }
        if entry.isVideo {
            let source = entry.videoFile ?? entry.mediaURL
            guard let source, let frame = await ApodService.firstFrame(for: source),
                  let tiff = frame.tiffRepresentation,
                  let bitmap = NSBitmapImageRep(data: tiff),
                  let jpeg = bitmap.representation(using: .jpeg, properties: [:]) else { return nil }
            do {
                try jpeg.write(to: target)
                return target
            } catch {
                return nil
            }
        }
        guard let url = entry.mediaURL,
              let (data, _) = try? await URLSession.shared.data(from: url) else { return nil }
        do {
            try data.write(to: target)
            return target
        } catch {
            return nil
        }
    }
}

extension DetailWindowController: NSWindowDelegate {
    func windowWillClose(_ notification: Notification) {
        removeKeyMonitor()
    }
}

extension DetailWindowController: NSSplitViewDelegate {
    /// The divider's coordinate is the picture pane's height:
    /// never let the picture drop under its 120 pt floor.
    func splitView(_ splitView: NSSplitView,
                   constrainMinCoordinate proposedMinimumPosition: CGFloat,
                   ofSubviewAt dividerIndex: Int) -> CGFloat {
        return Self.picturePaneMinHeight
    }

    /// …and never let a drag leave the text side under 150 pt.
    func splitView(_ splitView: NSSplitView,
                   constrainMaxCoordinate proposedMaximumPosition: CGFloat,
                   ofSubviewAt dividerIndex: Int) -> CGFloat {
        return splitView.bounds.height - splitView.dividerThickness - Self.textPaneMinHeight
    }
}

/// A small dark rounded label floating over the picture — the
/// macOS twin of the Windows canvas's corner labels (white text on
/// dark grey), used for both the magnification pill and the
/// standing zoom hint.
private final class PillView: NSView {
    let label = NSTextField(labelWithString: "")

    init(horizontalPadding: CGFloat, verticalPadding: CGFloat) {
        super.init(frame: .zero)
        wantsLayer = true
        layer?.backgroundColor = NSColor(white: 70.0 / 255.0, alpha: 0.92).cgColor
        layer?.cornerRadius = 9
        translatesAutoresizingMaskIntoConstraints = false
        label.font = NSFont.systemFont(ofSize: 11)
        label.textColor = .white
        label.translatesAutoresizingMaskIntoConstraints = false
        addSubview(label)
        NSLayoutConstraint.activate([
            label.leadingAnchor.constraint(equalTo: leadingAnchor, constant: horizontalPadding),
            label.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -horizontalPadding),
            label.topAnchor.constraint(equalTo: topAnchor, constant: verticalPadding),
            label.bottomAnchor.constraint(equalTo: bottomAnchor, constant: -verticalPadding)
        ])
        isHidden = true
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }
}

/// An NSClipView that centres the document whenever the document
/// (at the current magnification) is smaller than the visible
/// area — at the fitted scale the picture floats in the middle of
/// the black picture area instead of hugging a corner, as the
/// Windows canvas centres it. Bounds here are in document
/// coordinates, so the plain frame comparison holds at any
/// magnification.
private final class CenteringClipView: NSClipView {
    override func constrainBoundsRect(_ proposedBounds: NSRect) -> NSRect {
        var rect = super.constrainBoundsRect(proposedBounds)
        guard let doc = documentView else { return rect }
        let docSize = doc.frame.size
        if rect.size.width > docSize.width {
            rect.origin.x = (docSize.width - rect.size.width) / 2
        }
        if rect.size.height > docSize.height {
            rect.origin.y = (docSize.height - rect.size.height) / 2
        }
        return rect
    }
}

/// The picture's scroll view. Pinch magnification is NSScrollView's
/// own (allowsMagnification); this subclass adds the Windows
/// canvas's wheel behaviour — a physical wheel (non-precise
/// deltas) zooms in 1.2x steps anchored at the cursor, away from
/// the user zooms in — while precise scrolling (trackpads, Magic
/// Mouse) keeps its native panning.
private final class ZoomScrollView: NSScrollView {
    override func scrollWheel(with event: NSEvent) {
        if event.hasPreciseScrollingDeltas || event.deltaY == 0 || documentView == nil {
            super.scrollWheel(with: event)
            return
        }
        zoom(to: magnification * CGFloat(pow(1.2, Double(event.deltaY))),
             anchoredAtWindowPoint: event.locationInWindow)
    }

    /// One step around the centre of the visible picture (keyboard).
    func stepZoom(by factor: CGFloat) {
        let vis = contentView.bounds
        let centre = contentView.convert(NSPoint(x: vis.midX, y: vis.midY), to: nil)
        zoom(to: magnification * factor, anchoredAtWindowPoint: centre)
    }

    /// Change magnification keeping the document point under the
    /// anchor where it is on screen: remember the point's fraction
    /// across the visible rect, change magnification, then scroll
    /// so the fraction is restored (the clip view clamps the
    /// result to the document's edges and centres it when the
    /// document is the smaller of the two).
    func zoom(to target: CGFloat, anchoredAtWindowPoint windowPoint: NSPoint) {
        guard let doc = documentView else { return }
        let clip = contentView
        let clamped = min(max(target, minMagnification), maxMagnification)
        let docPoint = doc.convert(windowPoint, from: nil)
        let vis = clip.bounds
        let fx = vis.width > 0 ? (docPoint.x - vis.origin.x) / vis.width : 0.5
        let fy = vis.height > 0 ? (docPoint.y - vis.origin.y) / vis.height : 0.5
        magnification = clamped
        let newVis = clip.bounds
        var proposed = newVis
        proposed.origin = NSPoint(x: docPoint.x - fx * newVis.width,
                                  y: docPoint.y - fy * newVis.height)
        let constrained = clip.constrainBoundsRect(proposed)
        clip.bounds.origin = constrained.origin
        reflectScrolledClipView(clip)
    }
}

/// The document: the day's picture at native pixel size. A left
/// drag pans while zoomed past fit (the Windows canvas's drag,
/// with the hand cursors to match), and a double-click asks for a
/// return to fit.
private final class ZoomImageView: NSImageView {
    var onDoubleClick: (() -> Void)?
    private var panStart: (windowPoint: NSPoint, origin: NSPoint)?

    private var isZoomed: Bool {
        guard let scroll = enclosingScrollView else { return false }
        return scroll.magnification > scroll.minMagnification + 0.001
    }

    override func mouseDown(with event: NSEvent) {
        if event.clickCount == 2 {
            onDoubleClick?()
            return
        }
        if isZoomed, let scroll = enclosingScrollView {
            panStart = (event.locationInWindow, scroll.contentView.bounds.origin)
            NSCursor.closedHand.set()
        }
        super.mouseDown(with: event)
    }

    override func mouseDragged(with event: NSEvent) {
        guard let start = panStart, let scroll = enclosingScrollView else {
            super.mouseDragged(with: event)
            return
        }
        let mag = scroll.magnification
        var proposed = scroll.contentView.bounds
        proposed.origin = NSPoint(
            x: start.origin.x - (event.locationInWindow.x - start.windowPoint.x) / mag,
            y: start.origin.y - (event.locationInWindow.y - start.windowPoint.y) / mag)
        let constrained = scroll.contentView.constrainBoundsRect(proposed)
        scroll.contentView.bounds.origin = constrained.origin
        scroll.reflectScrolledClipView(scroll.contentView)
    }

    override func mouseUp(with event: NSEvent) {
        if panStart != nil {
            panStart = nil
            if isZoomed { NSCursor.openHand.set() }
        }
        super.mouseUp(with: event)
    }

    override func resetCursorRects() {
        super.resetCursorRects()
        if isZoomed {
            addCursorRect(visibleRect, cursor: .openHand)
        }
    }
}

private extension ApodEntry {
    var originalURL: URL? {
        if case .image(_, let originalURL) = kind { return originalURL }
        return nil
    }
}
