import Darwin
import EchoCore
import Foundation

/// Fills `DiagnosticReport.SystemInfo` (the launch header and `system-info.txt`) from this Mac and the settings. Never
/// reads the Keychain: the settings summary names providers by id or `custom (<kind>)` only.
enum SystemInfoCollector {
    /// `~/Library/Application Support/EchoDiar`, the parent of the conversations root (as `AppModel.init` finds the
    /// `RAG` folder).
    static var libraryRoot: URL { RecordingSession.conversationsRoot.deletingLastPathComponent() }

    /// `<library>/Logs`, where `AppLog` writes `app.log`.
    static var logsDirectory: URL { libraryRoot.appendingPathComponent("Logs", isDirectory: true) }

    static func collect(settings: AppSettings) -> DiagnosticReport.SystemInfo {
        let info = Bundle.main.infoDictionary
        let os = ProcessInfo.processInfo.operatingSystemVersion
        #if DEBUG
        let configuration = "Debug"
        #else
        let configuration = "Release"
        #endif
        #if arch(arm64)
        let processArch = "arm64"
        #else
        let processArch = "x86_64"
        #endif
        // Under Rosetta `hw.machine` reports x86_64: the Mac itself is Apple silicon.
        let translated = sysctlInt("sysctl.proc_translated") == 1
        let cpuArch = translated ? "arm64" : (sysctlString("hw.machine") ?? processArch)
        let free = try? libraryRoot.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey])
            .volumeAvailableCapacityForImportantUsage
        return DiagnosticReport.SystemInfo(
            appName: info?["CFBundleName"] as? String ?? "EchoDiar",
            version: info?["CFBundleShortVersionString"] as? String ?? "?",
            build: info?["CFBundleVersion"] as? String ?? "?",
            configuration: configuration,
            osName: "macOS",
            osVersion: "\(os.majorVersion).\(os.minorVersion).\(os.patchVersion)",
            osBuild: sysctlString("kern.osversion") ?? "unknown",
            cpuArch: cpuArch,
            processArch: processArch,
            isTranslated: translated,
            // A Universal binary runs one of its slices: this process's.
            universalSlice: (Bundle.main.executableArchitectures?.count ?? 0) > 1 ? processArch : nil,
            memoryBytes: ProcessInfo.processInfo.physicalMemory,
            freeDiskBytes: free.flatMap { $0 >= 0 ? UInt64($0) : nil },
            uiLanguage: Locale.preferredLanguages.first ?? "unknown",
            locale: Locale.current.identifier,
            settings: DiagnosticReport.settingsSummary(settings))
    }

    private static func sysctlString(_ name: String) -> String? {
        var size = 0
        guard sysctlbyname(name, nil, &size, nil, 0) == 0, size > 0 else { return nil }
        var bytes = [CChar](repeating: 0, count: size)
        guard sysctlbyname(name, &bytes, &size, nil, 0) == 0 else { return nil }
        return bytes.withUnsafeBufferPointer { String(cString: $0.baseAddress!) }
    }

    /// nil when the name does not exist (`sysctl.proc_translated` on an Intel Mac).
    private static func sysctlInt(_ name: String) -> Int32? {
        var value: Int32 = 0
        var size = MemoryLayout<Int32>.size
        return sysctlbyname(name, &value, &size, nil, 0) == 0 ? value : nil
    }
}
