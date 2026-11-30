import Darwin
import EchoCore
import Foundation

// echodiar-mcp: EchoDiar's read-only MCP server for AI clients, shipped in EchoDiar.app/Contents/Helpers. It speaks
// newline-delimited JSON-RPC 2.0 on stdin/stdout (MCPServer holds the contract) over the real library and settings
// file, and exits 0 at the end of stdin. Stdout carries only replies, one per line, each written at once; nothing
// else is ever printed there. The Windows twin is windows/src/EchoDiar.Mcp/Program.cs.

/// The enclosing app's marketing version: the helper is a loose binary in `EchoDiar.app/Contents/Helpers`, so it has
/// no Info.plist of its own.
func appVersion() -> String {
    guard let executable = Bundle.main.executableURL?.resolvingSymlinksInPath() else { return "unknown" }
    let infoPlist = executable.deletingLastPathComponent().deletingLastPathComponent()
        .appendingPathComponent("Info.plist")
    guard let data = try? Data(contentsOf: infoPlist),
          let info = try? PropertyListSerialization.propertyList(from: data, format: nil) as? [String: Any],
          let version = info["CFBundleShortVersionString"] as? String
    else { return "unknown" }
    return version
}

/// Writes every byte to stdout, retrying after an interruption or a partial write. A closed stdout ends the helper.
func writeOut(_ bytes: [UInt8]) {
    var offset = 0
    while offset < bytes.count {
        let written = bytes[offset...].withUnsafeBytes { write(STDOUT_FILENO, $0.baseAddress, $0.count) }
        if written < 0 {
            if errno == EINTR { continue }
            exit(0)
        }
        offset += written
    }
}

/// Splits stdin's bytes into lines (`\n`, a trailing `\r` dropped, the last line also without a line end), passes each
/// to the server and writes its reply.
struct LineReader {
    /// The longest input line read (1 MiB, Windows' `MaxLineBytes`). A longer line is not buffered: the rest of it is
    /// skipped up to its line end, then it gets one parse error reply, and reading goes on.
    static let maxLineBytes = 1 << 20

    let server: MCPServer
    /// The reply to an over-long line, the server's own parse error.
    let parseError: String
    private var line: [UInt8] = []
    private var tooLong = false

    init(server: MCPServer) {
        self.server = server
        parseError = server.handle(line: "{") ?? ""
    }

    mutating func read(_ bytes: ArraySlice<UInt8>) {
        var start = bytes.startIndex
        while let newline = bytes[start...].firstIndex(of: UInt8(ascii: "\n")) {
            append(bytes[start..<newline])
            endLine()
            start = newline + 1
        }
        append(bytes[start...])
    }

    mutating func finish() {
        if !line.isEmpty || tooLong { endLine() }
    }

    private mutating func append(_ bytes: ArraySlice<UInt8>) {
        guard !tooLong else { return }
        if line.count + bytes.count > Self.maxLineBytes {
            tooLong = true
            line = []
        } else {
            line.append(contentsOf: bytes)
        }
    }

    private mutating func endLine() {
        let reply: String?
        if tooLong {
            reply = parseError
        } else {
            if line.last == UInt8(ascii: "\r") { line.removeLast() }
            reply = server.handle(line: String(decoding: line, as: UTF8.self))
        }
        line = []
        tooLong = false
        if let reply { writeOut(Array((reply + "\n").utf8)) }
    }
}

// A client that closes its end gets EPIPE from write (and the exit 0 above), not a SIGPIPE kill.
signal(SIGPIPE, SIG_IGN)
var reader = LineReader(server: MCPServer(
    root: RecordingSession.conversationsRoot,
    // Only the path: SettingsStore.load() would move an unreadable file aside, and the server reads the file itself.
    settingsURL: SettingsStore().fileURL,
    version: appVersion()))
var chunk = [UInt8](repeating: 0, count: 64 * 1024)
while true {
    let count = chunk.withUnsafeMutableBytes { Darwin.read(STDIN_FILENO, $0.baseAddress, $0.count) }
    if count < 0 {
        if errno == EINTR { continue }
        break
    }
    if count == 0 { break }
    reader.read(chunk[0..<count])
}
reader.finish()
exit(0)
