//
//  Settings.swift
//  NASA APOD
//
//  Launch-at-login, carried over from BingWallpaper's Settings: the
//  modern SMAppService registration first (with the unregister-first
//  refresh that keeps duplicate Login Items entries from piling up),
//  a per-user LaunchAgent as fallback for ad-hoc signed copies.
//  The archive folder is NOT kept here — it lives in
//  ~/.nasa-apod.conf, the file shared with the plugin and the
//  Windows app (see ApodService).
//

import Foundation
import AppKit
import ServiceManagement
import OSLog

private let logger = Logger(
    subsystem: Logging.subsystem,
    category: Logging.Category.Settings.rawValue
)

public class Settings {
    private let defaults = UserDefaults.standard

    public init() {
        migrateLegacyLoginItemIfNeeded()
    }

    /// `true` when the user's intent is "launch at login enabled".
    ///
    /// On macOS 15+/26 the system frequently keeps a freshly registered
    /// login item in `.requiresApproval` until the user confirms it in
    /// System Settings → General → Login Items. We treat that as "on"
    /// so the checkbox doesn't snap back to off the instant the user
    /// toggles it.
    var launchAtLogin: Bool {
        if LaunchAgentLoginItem.isEnabled {
            return true
        }
        switch SMAppService.mainApp.status {
        case .enabled, .requiresApproval:
            return true
        case .notRegistered, .notFound:
            return false
        @unknown default:
            return false
        }
    }

    /// `true` when the login item is registered but waiting for the
    /// user to approve it in System Settings.
    var launchAtLoginRequiresApproval: Bool {
        return SMAppService.mainApp.status == .requiresApproval
    }

    /// Register or unregister the main app as a login item. Throws on
    /// failure so the caller can surface the error to the user.
    ///
    /// `SMAppService` registration can fail for self-built / ad-hoc
    /// signed copies of the app, so on failure we fall back to a
    /// per-user LaunchAgent, which provides the same behaviour.
    func setLaunchAtLogin(_ newValue: Bool) throws {
        do {
            if newValue {
                // Refresh this copy's registration first: a plain
                // register() on an already registered copy can leave a
                // stale duplicate entry behind in Login Items.
                try? SMAppService.mainApp.unregister()
                try SMAppService.mainApp.register()
            } else {
                try SMAppService.mainApp.unregister()
            }
            // The modern path worked; make sure no fallback agent lingers.
            try? LaunchAgentLoginItem.setEnabled(false)
        } catch {
            let actionString = newValue ? "register" : "unregister"
            logger.error("Failed to \(actionString, privacy: .public) login item with error: \(String(describing: error), privacy: .public). Falling back to LaunchAgent.")
            do {
                try LaunchAgentLoginItem.setEnabled(newValue)
            } catch {
                throw error
            }
        }
    }

    private func migrateLegacyLoginItemIfNeeded() {
        guard defaults.object(forKey: Settings.SM_LOGIN_ENABLED_LEGACY) != nil else { return }
        let wasEnabled = defaults.bool(forKey: Settings.SM_LOGIN_ENABLED_LEGACY)
        defaults.removeObject(forKey: Settings.SM_LOGIN_ENABLED_LEGACY)
        if wasEnabled, SMAppService.mainApp.status != .enabled {
            try? SMAppService.mainApp.register()
        }
    }

    /// Whether hovering over the menu-bar icon pops up a preview of
    /// the current picture. Mirrors the Windows app's HoverPreview
    /// setting, including its 2.0.2 default: OFF — with the icon
    /// tucked away, a pop-up on hover fights the click that opens
    /// the menu (Fred, 2026-11-30). An unset default is false, which
    /// is exactly that default.
    var hoverPreview: Bool {
        get { defaults.bool(forKey: Settings.HOVER_PREVIEW) }
        set { defaults.set(newValue, forKey: Settings.HOVER_PREVIEW) }
    }

    /// How the menu's preview picture is framed (2.0.4, Fred:
    /// "adults take both"): false = the frame follows the picture
    /// (the default — minimal margins, nothing cropped), true = a
    /// fixed 320x240 frame on a dark backing, the way BW's preview
    /// card presents its picture. Mirrors the Windows app's
    /// MenuPreviewFixed setting.
    var menuPreviewFixed: Bool {
        get { defaults.bool(forKey: Settings.MENU_PREVIEW_FIXED) }
        set { defaults.set(newValue, forKey: Settings.MENU_PREVIEW_FIXED) }
    }

    /// Font size of the explanation text in the detail window,
    /// adjusted with the − / + buttons there. Default 14 (the
    /// original fixed 13 was small for reading at arm's length —
    /// Fred, 2026-11-30); the buttons clamp to 11…20 and disable
    /// at the bounds.
    var explanationFontSize: Double {
        get {
            let stored = defaults.double(forKey: Settings.EXPLANATION_FONT_SIZE)
            return stored == 0 ? 14 : stored
        }
        set { defaults.set(newValue, forKey: Settings.EXPLANATION_FONT_SIZE) }
    }

    /// Height of the picture pane in the detail window, chosen by
    /// dragging the splitter between the picture and the text
    /// (2.0.3) and remembered across openings. Zero (unset) means
    /// the window's default of 320.
    var detailPictureHeight: Double {
        get { defaults.double(forKey: Settings.DETAIL_PICTURE_HEIGHT) }
        set { defaults.set(newValue, forKey: Settings.DETAIL_PICTURE_HEIGHT) }
    }

    /// How a picture that is not the screen's shape gets fitted
    /// when set as wallpaper. There is deliberately no stored
    /// preference (decided with Fred, 2026-11-30, after the
    /// inherited empty-options behaviour shipped undiscussed):
    /// the style is picked in the Set-as-Wallpaper menu itself,
    /// at the moment of setting, and applies at once — Fill for
    /// the full-bleed look, Center and Fit for anyone who wants
    /// the whole sky in frame. Digging through Settings for it
    /// would just be a chore.
    enum WallpaperStyle: String {
        case fill, center, fit

        /// The NSWorkspace options expressing this style.
        var desktopImageOptions: [NSWorkspace.DesktopImageOptionKey: Any] {
            switch self {
            case .fill:
                return [.imageScaling: NSImageScaling.scaleProportionallyUpOrDown.rawValue,
                        .allowClipping: true]
            case .fit:
                return [.imageScaling: NSImageScaling.scaleProportionallyUpOrDown.rawValue,
                        .allowClipping: false]
            case .center:
                return [.imageScaling: NSImageScaling.scaleNone.rawValue,
                        .allowClipping: true]
            }
        }
    }

    /// How the explanation window presents the text (2.1.0):
    /// "original", "bilingual" (the default — sentence by
    /// sentence, English over translation) or "translated".
    /// Picked on the mode bar in the window itself and remembered
    /// here; mirrors the Windows app's TranslationMode.
    var translationMode: String {
        get { defaults.string(forKey: Settings.TRANSLATION_MODE) ?? "bilingual" }
        set { defaults.set(newValue, forKey: Settings.TRANSLATION_MODE) }
    }

    /// The language explanations are translated into (2.1.0).
    /// Empty means "follow the system", the Translator maps the
    /// system language onto an engine code. Mirrors the Windows
    /// app's TranslationLanguage.
    var translationLanguage: String {
        get { defaults.string(forKey: Settings.TRANSLATION_LANGUAGE) ?? "" }
        set { defaults.set(newValue, forKey: Settings.TRANSLATION_LANGUAGE) }
    }

    /// The interface language (2.1.0): "" follows the system,
    /// otherwise "zh-Hans" or "en". The Settings window applies
    /// it through the standard AppleLanguages default and
    /// relaunches, the same mechanism as the system's own
    /// per-app language choice. Mirrors the Windows UILanguage.
    var uiLanguage: String {
        get { defaults.string(forKey: Settings.UI_LANGUAGE) ?? "" }
        set { defaults.set(newValue, forKey: Settings.UI_LANGUAGE) }
    }

    private static let SM_LOGIN_ENABLED_LEGACY = "SM_LOGIN_ENABLED"
    private static let TRANSLATION_MODE = "TranslationMode"
    private static let TRANSLATION_LANGUAGE = "TranslationLanguage"
    private static let UI_LANGUAGE = "UILanguage"
    private static let HOVER_PREVIEW = "HoverPreview"
    private static let MENU_PREVIEW_FIXED = "MenuPreviewFixed"
    private static let EXPLANATION_FONT_SIZE = "ExplanationFontSize"
    private static let DETAIL_PICTURE_HEIGHT = "DetailPictureHeight"
}

/// Fallback launch-at-login via a per-user LaunchAgent, used when
/// `SMAppService` registration fails (notably for self-built, ad-hoc
/// signed copies of the app).
enum LaunchAgentLoginItem {
    private static var plistURL: URL {
        let label = Bundle.main.bundleIdentifier ?? "com.otakun.NASAApod"
        return FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/LaunchAgents/\(label).launch.plist")
    }

    static var isEnabled: Bool {
        return FileManager.default.fileExists(atPath: plistURL.path)
    }

    static func setEnabled(_ enabled: Bool) throws {
        if enabled {
            guard let executablePath = Bundle.main.executablePath else {
                throw NSError(domain: "LaunchAgentLoginItem", code: 1, userInfo: [NSLocalizedDescriptionKey: "Could not locate the app executable"])
            }
            let label = Bundle.main.bundleIdentifier ?? "com.otakun.NASAApod"
            let plist: [String: Any] = [
                "Label": label,
                "ProgramArguments": [executablePath],
                "RunAtLoad": true
            ]
            let data = try PropertyListSerialization.data(fromPropertyList: plist, format: .xml, options: 0)
            try FileManager.default.createDirectory(at: plistURL.deletingLastPathComponent(), withIntermediateDirectories: true)
            try data.write(to: plistURL, options: .atomic)
        } else if isEnabled {
            try FileManager.default.removeItem(at: plistURL)
        }
    }
}
