import Foundation
import Testing

/// Source scan behind the offline switch (`NetworkPolicy`): every network session, request and model hub download in
/// `Packages/EchoKit/Sources` and `EchoDiar/` must sit in a file whose gate checks the policy, so a new request site
/// fails here until it goes through a gate (or is listed with the gate that covers it).
///
/// Model hub downloads (rule C): every loader call in `loaders` must pass its offline argument inside its own
/// argument list, which may span lines: `fromPretrained(` needs `offlineMode: true` (the speech-swift loaders default
/// to `offlineMode: false`) and `WhisperKitConfig(` needs `download: false` (WhisperKit defaults to `download: true`).
/// Only arguments of the call itself count (not those of a nested call or inside a string). `WhisperKit.download(`
/// and `HuggingFaceDownloader` are flagged everywhere. `WhisperKit(config)` takes no `download:` argument; the
/// convenience `WhisperKit(...)` init (default `download: true`) is not used, and `download: true` is flagged anyway.
/// `offlineMode: false` / `offlineMode = false` is flagged in any file but `AppSettings.swift`, whatever its receiver
/// or call. Spaces around `:` and `=` are ignored when matching. App code that later needs to turn the setting off
/// adds its file to `offlineSetting` with a comment.
///
/// A source scan cannot see egress that does not appear as these tokens:
/// - Sparkle, the updater (its own sessions inside the framework; gated in `Updater.swift` (`NetworkPolicy.offline`)).
/// - CLI processes (they reach the network themselves; gated in `CLIRunner.run`).
/// - Apple AssetInventory and NaturalLanguage assets (`downloadAndInstall()`, `requestAssets()`; gated in
///   `AppleSpeechAssets` and `AppleTextEmbedder`, which rule D keeps as the only callers).
struct EgressAllowListTests {
    private static let ai = "Packages/EchoKit/Sources/EchoAI/"
    private static let transcribe = "Packages/EchoKit/Sources/EchoTranscribe/"

    /// Files that build a session or socket, each behind a gate.
    private static let sessionMakers: [String: String] = [
        ai + "LLMProvider.swift": "ProviderHTTP.session; requests go through ProviderHTTP.checkPolicy",
        ai + "LocalHostDiscovery.swift": "own probe session; requests go through ProviderHTTP.getJSON",
        ai + "CloudRealtime.swift": "webSocketTask in RealtimeConnection.connect",
        transcribe + "ModelStore.swift": "own session; list and fetch go through ModelStore.checkPolicy",
    ]

    /// Files that only take an injected `URLSession` (default `ProviderHTTP.session`) and send through a gate.
    /// They may name the type, never build a session or send a request themselves.
    private static let sessionTakers: [String: String] = [
        ai + "AnthropicClient.swift": "ProviderHTTP.stream / ProviderHTTP.getJSON",
        ai + "OpenAICompatibleClient.swift": "ProviderHTTP.stream / ProviderHTTP.getJSON",
        ai + "AssemblyAITranscriber.swift": "ProviderHTTP.send -> CloudTranscription sendOnce",
        ai + "DeepgramTranscriber.swift": "ProviderHTTP.send -> CloudTranscription sendOnce",
        ai + "ElevenLabsTranscriber.swift": "ProviderHTTP.send -> CloudTranscription sendOnce",
        ai + "GeminiAudioTranscriber.swift": "ProviderHTTP.send -> CloudTranscription sendOnce",
        ai + "GladiaTranscriber.swift": "ProviderHTTP.send -> CloudTranscription sendOnce; RealtimeConnection.connect",
        ai + "OpenAICompatibleTranscriber.swift": "ProviderHTTP.send -> CloudTranscription sendOnce",
        ai + "SonioxTranscriber.swift": "ProviderHTTP.send -> CloudTranscription sendOnce",
        ai + "SpeechmaticsTranscriber.swift": "ProviderHTTP.send -> CloudTranscription sendOnce",
        ai + "XAITranscriber.swift": "ProviderHTTP.send -> CloudTranscription sendOnce",
        transcribe + "RealtimeLiveStream.swift": "RealtimeConnection.socketURL / RealtimeConnection.connect",
    ]

    /// The gated helpers that send requests (each checks the policy right before sending).
    private static let requestSenders: Set<String> = [
        ai + "CloudTranscription.swift",  // ProviderHTTP.sendOnce
        ai + "LLMProvider.swift",  // ProviderHTTP.stream, ProviderHTTP.getJSON
        transcribe + "ModelStore.swift",  // ModelStore.checkPolicy before list and fetch
    ]

    private static let speechAssets = transcribe + "AppleSpeechAssets.swift"
    private static let textEmbedder = ai + "AppleTextEmbedder.swift"
    /// Files that may write `offlineMode: false` / `offlineMode = false`: the setting itself.
    private static let offlineSetting: Set<String> = ["Packages/EchoKit/Sources/EchoCore/AppSettings.swift"]

    private struct Rule {
        var name: String
        var tokens: [String]
        var allowed: Set<String>
    }

    private static let rules: [Rule] = [
        Rule(
            name: "A: session or socket built outside the allow-list",
            tokens: [
                "URLSession(", "URLSession.shared", "URLSessionConfiguration", ".webSocketTask(", "NWConnection",
                "CFStreamCreatePair",
            ],
            allowed: Set(sessionMakers.keys)),
        Rule(
            name: "A: URLSession in a file not listed with its gate",
            tokens: ["URLSession"],
            allowed: Set(sessionMakers.keys).union(sessionTakers.keys).union(requestSenders)),
        Rule(
            name: "B: request sent outside the gated helpers",
            tokens: [
                ".data(for:", ".data(from:", ".bytes(for:", ".bytes(from:", ".upload(for:", ".download(for:",
                ".download(from:", "dataTask(", "uploadTask(", "downloadTask(",
            ],
            allowed: requestSenders),
        Rule(
            name: "C: model hub download (models load from a local folder only)",
            tokens: ["loadFromHuggingFace", "download: true", "HubApi(", "WhisperKit.download(", "HuggingFaceDownloader"],
            allowed: []),
        Rule(
            name: "C: offline mode turned off outside the setting",
            tokens: ["offlineMode: false", "offlineMode = false"], allowed: offlineSetting),
        Rule(name: "D: Apple Speech asset download outside its gate", tokens: ["downloadAndInstall("], allowed: [speechAssets]),
        Rule(name: "D: NaturalLanguage asset request outside its gate", tokens: ["requestAssets("], allowed: [textEmbedder]),
    ]

    /// Hub loader calls and the argument each must pass to stay offline (rule C).
    private static let loaders: [(call: String, required: String)] = [
        ("fromPretrained(", "offlineMode: true"),
        ("WhisperKitConfig(", "download: false"),
    ]

    struct Violation: CustomStringConvertible {
        var path: String
        var line: Int
        var token: String
        var rule: String
        var description: String { "\(path):\(line): `\(token)` (\(rule))" }
    }

    /// Violations in one file's source; `path` is relative to the checkout root. Pure, so a synthetic line can be
    /// checked without editing a real file.
    static func violations(path: String, source: String) -> [Violation] {
        let active = rules.filter { !$0.allowed.contains(path) }
        let lines = source.split(separator: "\n", omittingEmptySubsequences: false).map(withoutComment)
        var found: [Violation] = []
        for (number, line) in lines.enumerated() {
            let code = normalized(line)
            for rule in active {
                for token in rule.tokens where code.contains(normalized(token[...])) {
                    found.append(Violation(path: path, line: number + 1, token: token, rule: rule.name))
                }
            }
        }
        found += loadersNotOffline(path: path, code: lines.joined(separator: "\n"))
        return found
    }

    /// Every `loaders` call whose own argument list (up to the matching `)`, across lines) lacks its required
    /// argument. `code` is the comment-stripped source.
    private static func loadersNotOffline(path: String, code: String) -> [Violation] {
        var found: [Violation] = []
        for loader in loaders {
            let required = normalized(loader.required[...])
            var searchStart = code.startIndex
            while let match = code.range(of: loader.call, range: searchStart..<code.endIndex) {
                if !normalized(topLevelArguments(code[match.upperBound...])[...]).contains(required) {
                    let line = code[..<match.lowerBound].filter { $0 == "\n" }.count + 1
                    found.append(Violation(
                        path: path, line: line, token: loader.call,
                        rule: "C: \(loader.call) without \(loader.required)"))
                }
                searchStart = match.upperBound
            }
        }
        return found
    }

    /// The text of a call's arguments at its own paren depth, from just after its `(` up to the matching `)` (or the
    /// end): nested calls and string-literal contents (`\"` escapes included) are left out.
    static func topLevelArguments(_ text: Substring) -> String {
        var out = ""
        var depth = 1
        var inString = false
        var index = text.startIndex
        while index < text.endIndex {
            let char = text[index]
            index = text.index(after: index)
            if inString {
                if char == "\\", index < text.endIndex {
                    index = text.index(after: index)
                } else if char == "\"" {
                    inString = false
                }
                continue
            }
            switch char {
            case "\"": inString = true
            case "(": depth += 1
            case ")": depth -= 1
            default: if depth == 1 { out.append(char) }
            }
            if depth == 0 { break }
        }
        return out
    }

    /// `text` without the spaces and tabs around `:` and `=`, so `offlineMode:false` matches `offlineMode: false`.
    static func normalized(_ text: Substring) -> String {
        var out = ""
        var skipBlanks = false
        for char in text {
            if char == ":" || char == "=" {
                while out.last == " " || out.last == "\t" { out.removeLast() }
                out.append(char)
                skipBlanks = true
            } else if skipBlanks && (char == " " || char == "\t") {
                continue
            } else {
                out.append(char)
                skipBlanks = false
            }
        }
        return out
    }

    /// `line` up to a `//` (or `///`) comment that starts outside a string literal. `\"` inside a string does not
    /// close it; string contents are kept, so a token inside a string still counts.
    static func withoutComment(_ line: Substring) -> Substring {
        var inString = false
        var index = line.startIndex
        while index < line.endIndex {
            let char = line[index]
            let next = line.index(after: index)
            if inString {
                if char == "\\" {
                    guard next < line.endIndex else { break }
                    index = line.index(after: next)
                    continue
                }
                if char == "\"" { inString = false }
            } else if char == "\"" {
                inString = true
            } else if char == "/", next < line.endIndex, line[next] == "/" {
                return line[..<index]
            }
            index = next
        }
        return line
    }

    /// The checkout root: `<root>/Packages/EchoKit/Tests/EchoCoreTests/<file>`.
    private static func root(_ file: String = #filePath) -> URL {
        var root = URL(fileURLWithPath: file)
        for _ in 0..<5 { root.deleteLastPathComponent() }
        return root
    }

    /// Every `.swift` file under `Packages/EchoKit/Sources` and `EchoDiar/`, keyed by path relative to the root.
    private static func sources() throws -> [String: String] {
        let root = root()
        var files: [String: String] = [:]
        for folder in ["Packages/EchoKit/Sources", "EchoDiar"] {
            let url = root.appendingPathComponent(folder, isDirectory: true)
            let enumerator = try #require(FileManager.default.enumerator(at: url, includingPropertiesForKeys: nil))
            for case let file as URL in enumerator where file.pathExtension == "swift" {
                let path = folder + "/" + file.path.dropFirst(url.path.count + 1)
                files[path] = try String(contentsOf: file, encoding: .utf8)
            }
        }
        return files
    }

    @Test func sourcesHaveNoUngatedEgress() throws {
        let files = try Self.sources()
        #expect(files.count > 0)
        #expect(files.keys.contains { $0.hasPrefix("EchoDiar/") })

        // A renamed or moved allow-listed file must fail here, not silently drop out of the list.
        let listed = Set(Self.sessionMakers.keys).union(Self.sessionTakers.keys).union(Self.requestSenders)
            .union([Self.speechAssets, Self.textEmbedder]).union(Self.offlineSetting)
        let missing = listed.subtracting(files.keys).sorted()
        #expect(missing.isEmpty, "Allow-listed files not found: \(missing.joined(separator: ", "))")

        let violations = files.keys.sorted().flatMap { Self.violations(path: $0, source: files[$0]!) }
        #expect(violations.isEmpty, "Ungated egress:\n\(violations.map(\.description).joined(separator: "\n"))")
    }

    @Test func matcherFlagsSessionOutsideAllowList() {
        let path = Self.ai + "Synthetic.swift"
        let found = Self.violations(path: path, source: "let s = URLSession(configuration: .default)")
        #expect(found.contains { $0.token == "URLSession(" && $0.line == 1 && $0.path == path })
        #expect(Self.violations(path: Self.ai + "LLMProvider.swift", source: "let s = URLSession(configuration: .default)").isEmpty)
    }

    @Test func matcherIgnoresCommentsButNotStrings() {
        let path = Self.ai + "Synthetic.swift"
        #expect(Self.violations(path: path, source: "// URLSession(configuration: .default)").isEmpty)
        #expect(Self.violations(path: path, source: "let a = 1 /// see `loadFromHuggingFace`").isEmpty)
        let afterURL = Self.violations(path: path, source: "let u = \"https://x.y\"; let s = URLSession.shared")
        #expect(afterURL.contains { $0.token == "URLSession.shared" })
        let escaped = Self.violations(path: path, source: "let q = \"a\\\"//b\"; let t = session.data(for: r)")
        #expect(escaped.contains { $0.token == ".data(for:" })
    }

    @Test func matcherFlagsHubLoadersWithoutOfflineMode() {
        let path = Self.transcribe + "Synthetic.swift"
        let loaderTrue = "let m = try await Qwen3ASRModel.fromPretrained(modelId: r, cacheDir: d, offlineMode: true)"
        #expect(Self.violations(path: path, source: loaderTrue).isEmpty)
        let multiTrue = "let m = try await Foo.fromPretrained(\n    modelId: r,\n    offlineMode: true\n)"
        #expect(Self.violations(path: path, source: multiTrue).isEmpty)

        let multiFalse = "let a = 1\nlet m = try await Foo.fromPretrained(\n    modelId: r,\n    offlineMode: false\n)"
        let found = Self.violations(path: path, source: multiFalse)
        #expect(found.contains { $0.token == "fromPretrained(" && $0.line == 2 })
        #expect(found.contains { $0.token == "offlineMode: false" && $0.line == 4 })

        let noArgument = "let m = try await Foo.fromPretrained(modelId: r, cacheDir: d)"
        #expect(Self.violations(path: path, source: noArgument).contains { $0.token == "fromPretrained(" && $0.line == 1 })
        let nested = "let m = try await Foo.fromPretrained(modelId: id(r), cacheDir: d)\nlet x = f(offlineMode: true)"
        #expect(Self.violations(path: path, source: nested).contains { $0.token == "fromPretrained(" })
        #expect(Self.violations(path: path, source: "let m = Foo.fromPretrained(modelId: \"(\"").count == 1)

        // A paren inside a string does not move the end of the call.
        let openInString = "let m = Foo.fromPretrained(modelId: \"(\", cacheDir: d)\nlet n = Bar.fromPretrained(modelId: r, offlineMode: true)"
        let openFound = Self.violations(path: path, source: openInString)
        #expect(openFound.count == 1 && openFound.contains { $0.token == "fromPretrained(" && $0.line == 1 })
        let closeInString = "let m = Foo.fromPretrained(modelId: \")\", offlineMode: true)"
        #expect(Self.violations(path: path, source: closeInString).isEmpty)
        // Only the call's own arguments count, not a nested call's.
        let nestedArgument = "let m = try await Foo.fromPretrained(modelId: f(offlineMode: true))"
        #expect(Self.violations(path: path, source: nestedArgument).contains { $0.token == "fromPretrained(" })
    }

    @Test func matcherFlagsWhisperKitDownloads() {
        let path = Self.transcribe + "Synthetic.swift"
        let noDownload = "let c = WhisperKitConfig(\n    modelFolder: f.path,\n    load: true\n)\nlet k = try await WhisperKit(c)"
        let found = Self.violations(path: path, source: noDownload)
        #expect(found.count == 1 && found.contains { $0.token == "WhisperKitConfig(" && $0.line == 1 })
        let offline = "let c = WhisperKitConfig(\n    modelFolder: f.path,\n    load: true,\n    download: false\n)"
        #expect(Self.violations(path: path, source: offline).isEmpty)
        #expect(Self.violations(path: path, source: "let u = try await WhisperKit.download(variant: v)")
            .contains { $0.token == "WhisperKit.download(" })
        #expect(Self.violations(path: path, source: "let u = try await HuggingFaceDownloader.downloadWeights(modelId: r, to: d)")
            .contains { $0.token == "HuggingFaceDownloader" })
    }

    @Test func matcherFlagsOfflineModeOffOutsideSettings() {
        let path = Self.transcribe + "Synthetic.swift"
        #expect(Self.violations(path: path, source: "ModelHub.offlineMode=false").contains { $0.token == "offlineMode = false" })
        #expect(Self.violations(path: path, source: "settings.offlineMode = false").contains { $0.token == "offlineMode = false" })
        #expect(Self.violations(path: path, source: "try await SomeModel.download(offlineMode: false)")
            .contains { $0.token == "offlineMode: false" })
        #expect(Self.violations(path: path, source: "let h = Hub(download:true)").contains { $0.token == "download: true" })
        #expect(Self.violations(path: path, source: "if offlineMode == false {}").isEmpty)

        let settings = "Packages/EchoKit/Sources/EchoCore/AppSettings.swift"
        #expect(Self.violations(path: settings, source: "let s = AppSettings(offlineMode: false)").isEmpty)
        #expect(Self.violations(path: settings, source: "settings.offlineMode = false").isEmpty)
    }
}
