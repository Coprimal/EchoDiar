import EchoCore
import Testing

/// Guards the meeting-app table: the apps used in mainland China are detected, and each app the user sees has its own
/// key (its row in Recording settings, its "Always"/"Ignore" choice and the app whose quit ends its meeting).
struct MeetingAppsTests {
    @Test(arguments: [
        ("com.tencent.meeting", "Tencent Meeting"),
        ("com.tencent.WeWorkMac", "WeCom"),
        ("com.electron.lark", "Feishu / Lark"),
        ("com.bytedance.macos.feishu", "Feishu / Lark"),
        ("com.larksuite.larkApp", "Feishu / Lark"),
        ("com.alibaba.DingTalkMac", "DingTalk"),
    ])
    func chineseMeetingAppsAreKnown(bundleID: String, name: String) throws {
        let app = try #require(MeetingApps.app(forBundleID: bundleID))
        #expect(app.name == name)
        #expect(!app.isBrowser)
    }

    @Test
    func everyAppHasItsOwnKey() {
        let keys = MeetingApps.known.map(\.appBundleID)
        #expect(Set(keys).count == keys.count)
        let bundleIDs = MeetingApps.known.flatMap(\.bundleIDs)
        #expect(Set(bundleIDs).count == bundleIDs.count)
    }
}
