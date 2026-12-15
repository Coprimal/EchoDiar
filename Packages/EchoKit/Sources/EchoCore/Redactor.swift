import Foundation
import Synchronization

/// Removes what a diagnostic log must never hold: paths (they carry conversation titles and user file names), URL
/// credentials, queries and fragments, API keys and tokens, emails, and the registered literal secrets (keys, custom
/// provider URLs, hosts and names). The contract, shared with the Windows port, is
/// `windows/tests/EchoDiar.Tests/Fixtures/log-redaction.json`: its `notes` give the six ordered steps, and every case
/// must match byte for byte. The text is scanned as Unicode scalars (`"\r\n"` is one `Character` in Swift) with
/// ASCII-only character classes.
public final class Redactor: Sendable {
    /// The one the app logs through: home = `NSHomeDirectory()`, library root set by
    /// `AppLog.configure(logsDirectory:)`.
    public static let shared = Redactor()

    private typealias Text = [Unicode.Scalar]

    private struct State {
        var library: String?
        /// Secret keys, additive (`register(literals:)`).
        var keys: Set<[Unicode.Scalar]> = []
        /// Provider values, replaced as a whole (`setProviderLiterals(_:)`).
        var providers: Set<[Unicode.Scalar]> = []
        /// Both sets, longest first, ties in scalar order.
        var literals: [[Unicode.Scalar]] = []

        mutating func sortLiterals() {
            literals = keys.union(providers).sorted { a, b in
                a.count != b.count ? a.count > b.count : a.lexicographicallyPrecedes(b)
            }
        }
    }

    private let home: String?
    private let state: Mutex<State>

    /// `home` adds path starts (step 6 a); `library` is the library root, replaced with `<library>` (step 1).
    public init(home: String? = NSHomeDirectory(), library: String? = nil) {
        self.home = home
        state = Mutex(State(library: library))
    }

    /// Sets the library root (`nil` = none). `AppLog.configure(logsDirectory:)` sets the logs folder's parent.
    public func setLibrary(_ root: String?) {
        state.withLock { $0.library = root }
    }

    /// Adds secret keys (API key values), replaced with `<redacted>` wherever they occur, for good. Values shorter
    /// than 4 characters are ignored. Thread-safe.
    public func register(literals: [String]) {
        let added = Self.literalSet(literals)
        guard !added.isEmpty else { return }
        state.withLock { state in
            guard !added.isSubset(of: state.keys) else { return }
            state.keys.formUnion(added)
            state.sortLiterals()
        }
    }

    /// Replaces the provider values replaced with `<redacted>` (custom provider base URLs, hosts and display names,
    /// header values) by `literals`: a value no longer set, such as a prefix typed on the way to the full URL, stops
    /// counting. Values shorter than 4 characters are ignored. Thread-safe.
    public func setProviderLiterals(_ literals: [String]) {
        let providers = Self.literalSet(literals)
        state.withLock { state in
            guard providers != state.providers else { return }
            state.providers = providers
            state.sortLiterals()
        }
    }

    private static func literalSet(_ literals: [String]) -> Set<[Unicode.Scalar]> {
        Set(literals.map { Array($0.unicodeScalars) }.filter { $0.count >= 4 })
    }

    /// The six steps of the contract: library root, URLs, literals, secret patterns, emails, paths.
    public func redact(_ text: String) -> String {
        let snapshot = state.withLock { $0 }
        var t = Array(text.unicodeScalars)
        if let library = snapshot.library, !library.isEmpty {
            t = Self.replaceRoot(t, RootForms(library), with: Self.libraryToken)
        }
        t = Self.urls(t)
        for literal in snapshot.literals { t = Self.replaceAll(t, literal, with: Self.redacted) }
        t = Self.secrets(t)
        t = Self.emails(t)
        t = Self.paths(t, home: home.flatMap { $0.isEmpty ? nil : RootForms($0) })
        return Self.string(t)
    }

    /// `redact`, then masks the values of the `.ips` identifier keys (`crashReporterKey`, `sleepWakeUUID`,
    /// `bootSessionUUID`, `deviceIdentifierForVendor`, `userID`) as `"<redacted>"`.
    public func redactCrashReport(_ text: String) -> String {
        let redacted = redact(text)
        let range = NSRange(redacted.startIndex..., in: redacted)
        return Self.crashKeys.stringByReplacingMatches(
            in: redacted, range: range, withTemplate: "$1\"<redacted>\"")
    }

    // MARK: - Character classes (ASCII only)

    private static let redacted = scalars("<redacted>")
    private static let libraryToken = scalars("<library>")
    private static let pathToken = scalars("<path>")
    private static let schemeSeparator = scalars("://")

    private static func scalars(_ s: String) -> Text { Array(s.unicodeScalars) }

    private static func string(_ t: Text) -> String {
        var view = String.UnicodeScalarView()
        view.append(contentsOf: t)
        return String(view)
    }

    private static func isAlpha(_ c: Unicode.Scalar) -> Bool {
        ("A"..."Z").contains(c) || ("a"..."z").contains(c)
    }

    private static func isAlnum(_ c: Unicode.Scalar) -> Bool { isAlpha(c) || ("0"..."9").contains(c) }
    /// A-Z a-z 0-9 _ -
    private static func isName(_ c: Unicode.Scalar) -> Bool { isAlnum(c) || c == "_" || c == "-" }
    private static func isSpace(_ c: Unicode.Scalar) -> Bool { c == " " || c == "\t" || c == "\r" || c == "\n" }
    private static func isQuote(_ c: Unicode.Scalar) -> Bool {
        c == "\"" || c == "'" || c == "\u{201C}" || c == "\u{201D}"
    }

    private static func lower(_ c: Unicode.Scalar) -> Unicode.Scalar {
        ("A"..."Z").contains(c) ? Unicode.Scalar(c.value + 32)! : c
    }

    /// `p` starts at `i`, exact (or ASCII case-insensitive).
    private static func has(_ t: Text, _ i: Int, _ p: Text, caseInsensitive: Bool = false) -> Bool {
        guard i + p.count <= t.count else { return false }
        for k in 0..<p.count {
            let match = caseInsensitive ? lower(t[i + k]) == lower(p[k]) : t[i + k] == p[k]
            if !match { return false }
        }
        return true
    }

    /// Start of text or a non-name character before `i`.
    private static func nameBoundary(_ t: Text, _ i: Int) -> Bool { i == 0 || !isName(t[i - 1]) }

    private static func replaceAll(_ t: Text, _ literal: Text, with replacement: Text) -> Text {
        var out = Text()
        out.reserveCapacity(t.count)
        var i = 0
        while i < t.count {
            if has(t, i, literal) {
                out += replacement
                i += literal.count
            } else {
                out.append(t[i])
                i += 1
            }
        }
        return out
    }

    // MARK: - Roots (library, home)

    /// The written forms of a root: Windows-style (`X:\` or `X:/`) as `\`, `/` and `\\`, matched ASCII
    /// case-insensitively; others as written and JSON-escaped (`\/`), matched exactly. Longest first.
    private struct RootForms {
        let forms: [[Unicode.Scalar]]
        let caseInsensitive: Bool

        init(_ root: String) {
            let r = Array(root.unicodeScalars)
            let windows = r.count >= 3 && Redactor.isAlpha(r[0]) && r[1] == ":" && (r[2] == "\\" || r[2] == "/")
            var list: [[Unicode.Scalar]]
            if windows {
                let back = r.map { $0 == "/" ? "\\" : $0 }
                let slash = back.map { $0 == "\\" ? "/" : $0 }
                let escaped = back.flatMap { $0 == "\\" ? ["\\", "\\"] : [$0] as [Unicode.Scalar] }
                list = [back, slash, escaped]
            } else {
                list = [r, r.flatMap { $0 == "/" ? ["\\", "/"] : [$0] as [Unicode.Scalar] }]
            }
            forms = list.enumerated().sorted { a, b in
                a.element.count != b.element.count ? a.element.count > b.element.count : a.offset < b.offset
            }.map(\.element)
            caseInsensitive = windows
        }
    }

    /// Length of the root form at `i` when the next character is the end or not A-Z a-z 0-9 _ - . ; else 0.
    private static func matchRoot(_ t: Text, _ i: Int, _ root: RootForms) -> Int {
        for form in root.forms where has(t, i, form, caseInsensitive: root.caseInsensitive) {
            let j = i + form.count
            if j == t.count || !(isName(t[j]) || t[j] == ".") { return form.count }
        }
        return 0
    }

    private static func replaceRoot(_ t: Text, _ root: RootForms, with replacement: Text) -> Text {
        var out = Text()
        out.reserveCapacity(t.count)
        var i = 0
        while i < t.count {
            let n = matchRoot(t, i, root)
            if n > 0 {
                out += replacement
                i += n
            } else {
                out.append(t[i])
                i += 1
            }
        }
        return out
    }

    /// `.<ext>` when the last component of `run` has a '.' past its first character followed by 1-5 ASCII letters
    /// or digits, else empty.
    private static func ext(_ run: some Collection<Unicode.Scalar>) -> Text {
        let all = Array(run)
        let last = all.lastIndex(where: { $0 == "/" || $0 == "\\" }).map { Array(all[($0 + 1)...]) } ?? all
        guard let dot = last.lastIndex(of: "."), dot > 0 else { return [] }
        let tail = last[(dot + 1)...]
        guard (1...5).contains(tail.count), tail.allSatisfy(isAlnum) else { return [] }
        return ["."] + tail
    }

    // MARK: - Step 2, URLs

    private static func isSchemeChar(_ c: Unicode.Scalar) -> Bool { isAlnum(c) || c == "+" || c == "." || c == "-" }

    /// Index right after `scheme://` when one starts at `i`.
    private static func schemeEnd(_ t: Text, _ i: Int) -> Int? {
        guard isAlpha(t[i]) else { return nil }
        var j = i + 1
        while j < t.count, isSchemeChar(t[j]) { j += 1 }
        return has(t, j, schemeSeparator) ? j + 3 : nil
    }

    private static func urls(_ t: Text) -> Text {
        var out = Text()
        out.reserveCapacity(t.count)
        var i = 0
        while i < t.count {
            guard i == 0 || !isSchemeChar(t[i - 1]), let start = schemeEnd(t, i) else {
                out.append(t[i])
                i += 1
                continue
            }
            var j = start
            while j < t.count, !(isSpace(t[j]) || isQuote(t[j]) || t[j] == ")") { j += 1 }
            let scheme = Array(t[i..<(start - 3)])
            let isFile = scheme.map(lower) == scalars("file")
            var rest = Array(t[start..<j])
            if let cut = rest.firstIndex(where: { $0 == "?" || $0 == "#" }) { rest = Array(rest[..<cut]) }
            // Userinfo up to the last '@' left, also when the password holds '/'.
            if !isFile, let at = rest.lastIndex(of: "@") { rest = Array(rest[(at + 1)...]) }
            let slash = rest.firstIndex(of: "/")
            var authority = slash.map { Array(rest[..<$0]) } ?? rest
            let path = slash.map { Array(rest[$0...]) } ?? []
            if isFile {
                out += pathToken + ext(path)
            } else {
                // A ':' not followed by a port is what a password cut at its '?' or '#' leaves (`u:p`).
                if let colon = authority.lastIndex(of: ":") {
                    let port = authority[(colon + 1)...]
                    if port.isEmpty || !port.allSatisfy({ ("0"..."9").contains($0) }) { authority = redacted }
                }
                out += scheme + schemeSeparator + authority + path
            }
            i = j
        }
        return out
    }

    // MARK: - Step 4, secret patterns

    private static let headers = [
        "x-goog-api-key", "x-gladia-key", "xi-api-key", "x-api-key", "api-key", "authorization",
        "apikey", "accesstoken", "refreshtoken", "clientsecret", "password", "secret",
    ].map(scalars)
    private static let authWords = ["bearer", "token"].map(scalars)
    private static let queryNames = [
        "api_key", "apikey", "accesstoken", "refreshtoken", "clientsecret", "password", "secret", "token", "key",
    ].map(scalars)
    private static let jsonNames = [
        "authorization", "apikey", "accesstoken", "refreshtoken", "clientsecret", "password", "secret", "token", "key",
    ].map(scalars)
    /// Also match right after '_' or '-', as the end of a compound name (`access_token`, `x-client-secret`).
    private static let compoundWords = ["password", "secret", "token", "key"].map(scalars)

    /// The first of `names` (ASCII case-insensitive, after a name boundary) at `i` directly followed by `next`; with
    /// `compound`, also one of `compoundWords` right after '_' or '-'.
    private static func name(
        _ t: Text, _ i: Int, in names: [Text], followedBy next: Unicode.Scalar, compound: Bool = false
    ) -> Text? {
        let candidates: [Text]
        if nameBoundary(t, i) {
            candidates = names
        } else if compound, t[i - 1] == "_" || t[i - 1] == "-" {
            candidates = compoundWords
        } else {
            return nil
        }
        return candidates.first {
            has(t, i, $0, caseInsensitive: true) && i + $0.count < t.count && t[i + $0.count] == next
        }
    }

    /// The value at `j` in 4a and 4d: the text inside a leading '"' or "'" (up to the same quote, CR or LF), else
    /// the run up to the first `stop` character.
    private static func valueRange(_ t: Text, _ j: Int, stop: (Unicode.Scalar) -> Bool) -> Range<Int> {
        if j < t.count, t[j] == "\"" || t[j] == "'" {
            let quote = t[j]
            var k = j + 1
            while k < t.count, !(t[k] == quote || t[k] == "\r" || t[k] == "\n") { k += 1 }
            return (j + 1)..<k
        }
        var k = j
        while k < t.count, !stop(t[k]) { k += 1 }
        return j..<k
    }

    private static func secrets(_ t: Text) -> Text {
        jsonForms(queryForms(skTokens(authTokens(headerForms(t)))))
    }

    /// 4a: `x-api-key: value` and the other headers: the value up to CR, LF, a quote, ',' or ';', or a quoted value.
    private static func headerForms(_ t: Text) -> Text {
        var out = Text()
        out.reserveCapacity(t.count)
        var i = 0
        while i < t.count {
            guard let header = name(t, i, in: headers, followedBy: ":", compound: true) else {
                out.append(t[i])
                i += 1
                continue
            }
            var j = i + header.count + 1
            while j < t.count, t[j] == " " || t[j] == "\t" { j += 1 }
            let value = valueRange(t, j) { "\r\n\"',;".unicodeScalars.contains($0) }
            out += t[i..<value.lowerBound]
            if !value.isEmpty { out += redacted }
            i = value.upperBound
        }
        return out
    }

    private static func isTokenChar(_ c: Unicode.Scalar) -> Bool { isAlnum(c) || "._~+/=-".unicodeScalars.contains(c) }

    /// 4b: `Bearer <token>` / `Token <token>` with a token of at least 16 characters.
    private static func authTokens(_ t: Text) -> Text {
        var out = Text()
        out.reserveCapacity(t.count)
        var i = 0
        while i < t.count {
            if let word = name(t, i, in: authWords, followedBy: " ") {
                var j = i + word.count
                while j < t.count, t[j] == " " { j += 1 }
                var k = j
                while k < t.count, isTokenChar(t[k]) { k += 1 }
                if k - j >= 16 {
                    out += t[i..<j] + redacted
                    i = k
                    continue
                }
            }
            out.append(t[i])
            i += 1
        }
        return out
    }

    /// 4c: lowercase `sk-` or `sk_` and at least 16 name characters.
    private static func skTokens(_ t: Text) -> Text {
        var out = Text()
        out.reserveCapacity(t.count)
        var i = 0
        let dash = scalars("sk-")
        let underscore = scalars("sk_")
        while i < t.count {
            if has(t, i, dash) || has(t, i, underscore), nameBoundary(t, i) {
                var k = i + 3
                while k < t.count, isName(t[k]) { k += 1 }
                if k - (i + 3) >= 16 {
                    out += redacted
                    i = k
                    continue
                }
            }
            out.append(t[i])
            i += 1
        }
        return out
    }

    /// 4d: `api_key=`, `token=`, `password=` and the others: the value up to '&', '#', whitespace, a quote or ')', or
    /// a quoted value.
    private static func queryForms(_ t: Text) -> Text {
        var out = Text()
        out.reserveCapacity(t.count)
        var i = 0
        while i < t.count {
            if let query = name(t, i, in: queryNames, followedBy: "=", compound: true) {
                let value = valueRange(t, i + query.count + 1) {
                    $0 == "&" || $0 == "#" || isSpace($0) || isQuote($0) || $0 == ")"
                }
                if !value.isEmpty {
                    out += t[i..<value.lowerBound] + redacted
                    i = value.upperBound
                    continue
                }
            }
            out.append(t[i])
            i += 1
        }
        return out
    }

    /// A 4e JSON name: as a whole one of `jsonNames`, or ending with '_' or '-' and one of `compoundWords`.
    private static func isSecretJSONName(_ name: Text) -> Bool {
        if jsonNames.contains(where: { $0.count == name.count && has(name, 0, $0, caseInsensitive: true) }) {
            return true
        }
        return compoundWords.contains { word in
            let at = name.count - word.count
            return at > 0 && (name[at - 1] == "_" || name[at - 1] == "-") && has(name, at, word, caseInsensitive: true)
        }
    }

    /// Index right after the value's opening quote when `"<JSON name>" : "` starts at `i`.
    private static func jsonValueStart(_ t: Text, _ i: Int) -> Int? {
        guard t[i] == "\"" else { return nil }
        var e = i + 1
        while e < t.count, isName(t[e]) { e += 1 }
        guard e > i + 1, e < t.count, t[e] == "\"", isSecretJSONName(Array(t[(i + 1)..<e])) else { return nil }
        var j = e + 1
        while j < t.count, t[j] == " " || t[j] == "\t" { j += 1 }
        guard j < t.count, t[j] == ":" else { return nil }
        j += 1
        while j < t.count, t[j] == " " || t[j] == "\t" { j += 1 }
        guard j < t.count, t[j] == "\"" else { return nil }
        return j + 1
    }

    /// 4e: `"api_key": "value"` and the other JSON names: the value up to an unescaped '"', CR or LF.
    private static func jsonForms(_ t: Text) -> Text {
        var out = Text()
        out.reserveCapacity(t.count)
        var i = 0
        while i < t.count {
            if let j = jsonValueStart(t, i) {
                var k = j
                while k < t.count, !(t[k] == "\"" || t[k] == "\r" || t[k] == "\n") {
                    // A '\' skips the next character (so '\"' does not end the value), but never a line break.
                    k += t[k] == "\\" && k + 1 < t.count && t[k + 1] != "\r" && t[k + 1] != "\n" ? 2 : 1
                }
                if k > j {
                    out += t[i..<j] + redacted
                    i = k
                    continue
                }
            }
            out.append(t[i])
            i += 1
        }
        return out
    }

    // MARK: - Step 5, emails; .ips identifiers

    private static let email = try! NSRegularExpression(
        pattern: #"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+"#)

    private static let crashKeys = try! NSRegularExpression(
        pattern: #"("(?:crashReporterKey|sleepWakeUUID|bootSessionUUID|deviceIdentifierForVendor|userID)""#
            + #"[ \t]*:[ \t]*)(?:"[^"\r\n]*"|-?[0-9]+)"#)

    private static func emails(_ t: Text) -> Text {
        let text = string(t)
        let result = email.stringByReplacingMatches(
            in: text, range: NSRange(text.startIndex..., in: text), withTemplate: "<email>")
        return Array(result.unicodeScalars)
    }

    // MARK: - Step 6, paths

    private static let exempt = [
        "/System/", "/usr/lib/", "/Applications/EchoDiar.app/",
        #"\/System\/"#, #"\/usr\/lib\/"#, #"\/Applications\/EchoDiar.app\/"#,
    ].map(scalars)
    private static let leads = ["/", "~/", #"\/"#].map(scalars)

    private static func pathStarts(_ t: Text, _ i: Int, home: RootForms?) -> Bool {
        if let home, matchRoot(t, i, home) > 0 { return true }
        if isAlpha(t[i]), i + 2 < t.count, t[i + 1] == ":", t[i + 2] == "\\" || t[i + 2] == "/",
            i == 0 || !isAlnum(t[i - 1])
        {
            return true
        }
        guard i == 0 || isSpace(t[i - 1]) || isQuote(t[i - 1]) || t[i - 1] == "(" || t[i - 1] == "=" else {
            return false
        }
        if exempt.contains(where: { has(t, i, $0) }) { return false }
        if isUNC(t, i, backslashes: 2) || isUNC(t, i, backslashes: 1) { return true }
        guard let lead = leads.first(where: { has(t, i, $0) }) else { return false }
        let next = i + lead.count
        return next < t.count && !isSpace(t[next])
    }

    /// (d) A UNC path, `\\server\s…` (`n` = 1) or JSON-escaped `\\\\server\\s…` (`n` = 2, every '\' doubled): a server
    /// of name characters, '.', '?' or '$' (so `\\?\` and `\\.\` count), a separator, then neither whitespace, '\'
    /// nor the end.
    private static func isUNC(_ t: Text, _ i: Int, backslashes n: Int) -> Bool {
        func backslashes(_ at: Int, _ count: Int) -> Bool {
            at + count <= t.count && t[at..<(at + count)].allSatisfy { $0 == "\\" }
        }
        guard backslashes(i, 2 * n) else { return false }
        let server = i + 2 * n
        var j = server
        while j < t.count, isName(t[j]) || t[j] == "." || t[j] == "?" || t[j] == "$" { j += 1 }
        guard j > server, backslashes(j, n) else { return false }
        j += n
        return j < t.count && !isSpace(t[j]) && t[j] != "\\"
    }

    private static func pathEnd(_ t: Text, _ i: Int) -> Int {
        let quote: Unicode.Scalar? = i > 0 && isQuote(t[i - 1]) ? t[i - 1] : nil
        let close: Unicode.Scalar? = quote.map { $0 == "\u{201C}" ? "\u{201D}" : $0 }
        var j = i
        while j < t.count {
            let c = t[j]
            if c == "\r" || c == "\n" { break }
            if let close {
                if c == close { break }
            } else if c == ":", j + 1 < t.count, t[j + 1] == " " {
                break
            }
            j += 1
        }
        return j
    }

    private static func paths(_ t: Text, home: RootForms?) -> Text {
        var out = Text()
        out.reserveCapacity(t.count)
        var i = 0
        while i < t.count {
            if pathStarts(t, i, home: home) {
                let j = pathEnd(t, i)
                out += pathToken + ext(t[i..<j])
                i = j
            } else {
                out.append(t[i])
                i += 1
            }
        }
        return out
    }
}
