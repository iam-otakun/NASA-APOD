//
//  Translator.swift
//  NASA APOD
//
//  The explanation translator (2.1.0) — the macOS twin of the
//  Windows app's Translator layer, ported behaviour for behaviour:
//  the text is split into sentences, translated by Microsoft's
//  free Bing endpoint with Google's free endpoint as fallback, and
//  cached per date on this machine, so each day is translated once
//  and reads back offline. The engine lives in this one file,
//  swappable without touching the rest of the app. Only NASA's
//  public text is ever sent.
//

import Foundation
import CryptoKit
import OSLog

private let logger = Logger(
    subsystem: Logging.subsystem,
    category: Logging.Category.Service.rawValue
)

enum Translator {

    struct Pair: Codable {
        var en: String
        var zh: String

        enum CodingKeys: String, CodingKey {
            case en = "En"
            case zh = "Zh"
        }
    }

    struct CacheFile: Codable {
        var hash: String
        var paraCounts: [Int]
        var pairs: [Pair]

        enum CodingKeys: String, CodingKey {
            case hash = "Hash"
            case paraCounts = "ParaCounts"
            case pairs = "Pairs"
        }
    }

    /// Which engine served the last successful translation
    /// ("microsoft" / "google"); diagnostics only.
    static var lastEngine: String?

    // MARK: - Target language

    /// The Settings override, else "follow the system" — walk the
    /// system's preferred-language list and take the first
    /// language that is not English. The APOD text is English, so
    /// resolving to English would silently show the original in
    /// bilingual mode and leave the user thinking translation is
    /// broken (Fred hit exactly this on this English-system Mac,
    /// 2026-12-02, and asked whether other users would be
    /// confused — they would). Only a list that is English all
    /// the way down resolves to English.
    static func targetLang() -> String {
        let set = Settings().translationLanguage
        if !set.isEmpty { return set }
        for pref in Locale.preferredLanguages {
            let code = mapLanguage(pref)
            if code != "en" { return code }
        }
        return mapLanguage(Locale.current.identifier)
    }

    private static func mapLanguage(_ id: String) -> String {
        if id.hasPrefix("zh") {
            let traditional = id.contains("TW") || id.contains("HK") || id.contains("Hant")
            return traditional ? "zh-Hant" : "zh-Hans"
        }
        let code = String(id.prefix(2)).lowercased()
        return code.count == 2 ? code : "en"
    }

    private static func googleLang(_ ms: String) -> String {
        if ms == "zh-Hans" { return "zh-CN" }
        if ms == "zh-Hant" { return "zh-TW" }
        return ms
    }

    // MARK: - Sentence splitting

    private static let abbrev: Set<String> = [
        "Dr", "Mr", "Mrs", "Ms", "St", "Prof", "Sr", "Jr", "vs", "etc",
        "e.g", "i.e", "U.S", "U.K", "No", "Fig", "Eq", "approx",
        "Jan", "Feb", "Mar", "Apr", "Jun", "Jul", "Aug", "Sep", "Sept",
        "Oct", "Nov", "Dec", "a.m", "p.m", "NASA", "ESA", "JPL"
    ]

    static func splitParagraphs(_ text: String) -> [[String]] {
        var paras: [[String]] = []
        let norm = text.replacingOccurrences(of: "\r\n", with: "\n")
            .replacingOccurrences(of: "\r", with: "\n")
        for raw in norm.components(separatedBy: "\n") {
            let p = raw.trimmingCharacters(in: .whitespaces)
            if p.isEmpty { continue }
            paras.append(splitSentences(p))
        }
        return paras
    }

    private static func isUpper(_ c: Character) -> Bool {
        return c.unicodeScalars.allSatisfy { CharacterSet.uppercaseLetters.contains($0) }
    }

    private static func isDigit(_ c: Character) -> Bool {
        return c.unicodeScalars.allSatisfy { CharacterSet.decimalDigits.contains($0) }
    }

    private static func isLetter(_ c: Character) -> Bool {
        return c.unicodeScalars.allSatisfy { CharacterSet.letters.contains($0) }
    }

    static func splitSentences(_ para: String) -> [String] {
        let chars = Array(para)
        var result: [String] = []
        var start = 0
        var i = 0
        while i < chars.count {
            let c = chars[i]
            if c == "." || c == "!" || c == "?" {
                var end = i + 1
                // An ellipsis run counts as one terminator.
                while end < chars.count && chars[end] == "." { end += 1 }
                // Closing quotes / brackets belong to the sentence.
                while end < chars.count && (chars[end] == "\"" || chars[end] == "’"
                        || chars[end] == "'" || chars[end] == ")" || chars[end] == "]") { end += 1 }
                var boundary = false
                if end >= chars.count {
                    boundary = true
                } else if chars[end].unicodeScalars.allSatisfy({ CharacterSet.whitespaces.contains($0) }) {
                    var next = end
                    while next < chars.count
                            && chars[next].unicodeScalars.allSatisfy({ CharacterSet.whitespaces.contains($0) }) { next += 1 }
                    if next >= chars.count {
                        boundary = true
                    } else {
                        let n = chars[next]
                        if isUpper(n) || isDigit(n) || n == "\"" || n == "‘" || n == "(" || n == "[" {
                            boundary = true
                        }
                    }
                }
                if boundary && c == "." {
                    // Abbreviations and initials do not end a sentence.
                    var b = i - 1
                    while b >= 0 && (isLetter(chars[b]) || chars[b] == ".") { b -= 1 }
                    let token = String(chars[(b + 1)..<i])
                    if abbrev.contains(token) || (token.count == 1 && isUpper(token.first!)) {
                        boundary = false
                    }
                }
                if boundary {
                    let s = String(chars[start..<end]).trimmingCharacters(in: .whitespaces)
                    if !s.isEmpty { result.append(s) }
                    start = end
                    i = end
                    continue
                }
                i = end
                continue
            }
            i += 1
        }
        let tail = String(chars[start..<chars.count]).trimmingCharacters(in: .whitespaces)
        if !tail.isEmpty { result.append(tail) }
        return result
    }

    // MARK: - Per-date cache

    private static var cacheDir: URL {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first!
            .appendingPathComponent("com.otakun.NASAApod", isDirectory: true)
        return base.appendingPathComponent("translations", isDirectory: true)
    }

    private static func cachePath(date: String, lang: String) -> URL {
        return cacheDir.appendingPathComponent("\(date).\(lang).json")
    }

    private static func hashOf(_ text: String) -> String {
        let digest = Insecure.SHA1.hash(data: Data(text.utf8))
        return digest.map { String(format: "%02x", $0) }.joined()
    }

    static func loadCache(date: String, lang: String, sourceText: String) -> CacheFile? {
        let path = cachePath(date: date, lang: lang)
        guard let data = try? Data(contentsOf: path),
              let cf = try? JSONDecoder().decode(CacheFile.self, from: data),
              cf.hash == hashOf(sourceText) else { return nil }
        return cf
    }

    static func saveCache(date: String, lang: String, sourceText: String,
                          paras: [[String]], flatTranslated: [String]) {
        var cf = CacheFile(hash: hashOf(sourceText), paraCounts: [], pairs: [])
        var k = 0
        for para in paras {
            cf.paraCounts.append(para.count)
            for en in para {
                cf.pairs.append(Pair(en: en, zh: flatTranslated[k]))
                k += 1
            }
        }
        do {
            try FileManager.default.createDirectory(at: cacheDir, withIntermediateDirectories: true)
            let data = try JSONEncoder().encode(cf)
            try data.write(to: cachePath(date: date, lang: lang), options: .atomic)
        } catch {
            logger.error("Translation cache save failed: \(error.localizedDescription, privacy: .public)")
        }
    }

    // MARK: - Engines

    static func translate(_ sentences: [String], targetLang: String) async -> [String]? {
        if sentences.isEmpty { return [] }
        if let r = await translateMicrosoft(sentences, lang: targetLang) {
            lastEngine = "microsoft"
            return r
        }
        if let r = await translateGoogle(sentences, lang: targetLang) {
            lastEngine = "google"
            return r
        }
        lastEngine = nil
        return nil
    }

    private static let userAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36 Edg/120.0"

    private static var session: URLSession = {
        let config = URLSessionConfiguration.default
        config.timeoutIntervalForRequest = 30
        config.httpCookieStorage = .shared
        config.httpCookieAcceptPolicy = .always
        return URLSession(configuration: config)
    }()

    // The Bing Translator page hands out a short-lived abuse-
    // prevention token; scrape it (with its session cookies),
    // translate one sentence per call, and rescrape once if a
    // pass fails — the token is the usual cause.
    private struct BingCreds {
        var token: String
        var key: String
        var ig: String
        var base: String // scheme + host the translator page landed on
        var fetchedAt: Date
    }

    private static var bingCreds: BingCreds?

    private static func fetchBingCreds() async -> BingCreds? {
        do {
            var req = URLRequest(url: URL(string: "https://www.bing.com/translator")!)
            req.setValue(userAgent, forHTTPHeaderField: "User-Agent")
            let (data, response) = try await session.data(for: req)
            guard let http = response as? HTTPURLResponse,
                  (200..<300).contains(http.statusCode),
                  let html = String(data: data, encoding: .utf8) else {
                logger.error("Bing translate: page fetch failed")
                return nil
            }
            let tokenRe = try NSRegularExpression(
                pattern: #"params_AbusePreventionHelper\s*=\s*\[(\d+),"([^"]+)",(\d+)\]"#)
            let range = NSRange(html.startIndex..., in: html)
            guard let m = tokenRe.firstMatch(in: html, range: range),
                  let keyR = Range(m.range(at: 1), in: html),
                  let tokenR = Range(m.range(at: 2), in: html) else {
                logger.error("Bing translate: token not found on page")
                return nil
            }
            // The translate call must go to the host the page
            // actually landed on (www.bing.com redirects to
            // cn.bing.com from China; a cross-host call is answered
            // 200 with an empty body, 2026-12-02).
            let finalURL = response.url ?? URL(string: "https://www.bing.com/translator")!
            let base = "\(finalURL.scheme ?? "https")://\(finalURL.host ?? "www.bing.com")"
            // Page variants differ: "IG":"..." on some, IG:"..."
            // on others — accept both, and treat a missing IG as
            // fatal (an empty one is answered with statusCode 400).
            let igRe = try NSRegularExpression(pattern: #""?IG"?:"([0-9A-Fa-f]+)""#)
            guard let igM = igRe.firstMatch(in: html, range: range),
                  let igR = Range(igM.range(at: 1), in: html) else {
                logger.error("Bing translate: IG not found on page")
                return nil
            }
            return BingCreds(token: String(html[tokenR]), key: String(html[keyR]),
                             ig: String(html[igR]), base: base, fetchedAt: Date())
        } catch {
            logger.error("Bing creds failed: \(error.localizedDescription, privacy: .public)")
            return nil
        }
    }

    private static func translateMicrosoft(_ sentences: [String], lang: String) async -> [String]? {
        for _ in 0..<2 {
            var creds = bingCreds
            if creds == nil || Date().timeIntervalSince(creds!.fetchedAt) > 50 * 60 {
                creds = await fetchBingCreds()
                if creds == nil { return nil }
                bingCreds = creds
            }
            var results: [String] = []
            var ok = true
            for s in sentences {
                if let t = await bingOne(creds!, text: s, lang: lang) {
                    results.append(t)
                } else {
                    ok = false
                    break
                }
            }
            if ok { return results }
            bingCreds = nil // stale token is the usual cause; rescrape and retry once
        }
        return nil
    }

    private static func bingOne(_ creds: BingCreds, text: String, lang: String) async -> String? {
        let urlString = creds.base + "/ttranslatev3?isVertical=1&&IG=" + creds.ig + "&IID=translator.5028.1"
        guard let url = URL(string: urlString) else { return nil }
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        req.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        var comps = URLComponents()
        comps.queryItems = [
            URLQueryItem(name: "fromLang", value: "en"),
            URLQueryItem(name: "to", value: lang),
            URLQueryItem(name: "text", value: text),
            URLQueryItem(name: "token", value: creds.token),
            URLQueryItem(name: "key", value: creds.key)
        ]
        req.httpBody = comps.percentEncodedQuery?.data(using: .utf8)
        do {
            let (data, response) = try await session.data(for: req)
            guard let http = response as? HTTPURLResponse,
                  (200..<300).contains(http.statusCode) else {
                logger.error("Bing translate HTTP \((response as? HTTPURLResponse)?.statusCode ?? -1)")
                return nil
            }
            if data.isEmpty {
                logger.error("Bing translate: empty body")
                return nil
            }
            guard let arr = try JSONSerialization.jsonObject(with: data) as? [[String: Any]],
                  let first = arr.first,
                  let trs = first["translations"] as? [[String: Any]],
                  let text = trs.first?["text"] as? String else {
                logger.error("Bing translate: unexpected body")
                return nil
            }
            return text
        } catch {
            logger.error("Bing translate failed: \(error.localizedDescription, privacy: .public)")
            return nil
        }
    }

    private static func translateGoogle(_ sentences: [String], lang: String) async -> [String]? {
        var results: [String] = []
        for s in sentences {
            if let t = await googleOne(s, lang: googleLang(lang)) {
                results.append(t)
            } else {
                return nil
            }
        }
        return results
    }

    private static func googleOne(_ text: String, lang: String) async -> String? {
        var comps = URLComponents(string: "https://translate.googleapis.com/translate_a/single")!
        comps.queryItems = [
            URLQueryItem(name: "client", value: "gtx"),
            URLQueryItem(name: "sl", value: "en"),
            URLQueryItem(name: "tl", value: lang),
            URLQueryItem(name: "dt", value: "t"),
            URLQueryItem(name: "q", value: text)
        ]
        guard let url = comps.url else { return nil }
        var req = URLRequest(url: url)
        req.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        do {
            let (data, response) = try await session.data(for: req)
            guard let http = response as? HTTPURLResponse,
                  (200..<300).contains(http.statusCode),
                  let root = try JSONSerialization.jsonObject(with: data) as? [Any],
                  let segs = root.first as? [Any] else { return nil }
            var sb = ""
            for segObj in segs {
                if let seg = segObj as? [Any], let piece = seg.first as? String {
                    sb += piece
                }
            }
            return sb
        } catch {
            logger.error("Google translate failed: \(error.localizedDescription, privacy: .public)")
            return nil
        }
    }
}
