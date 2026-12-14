import EchoCore
import Foundation
import Testing

/// Guards which calendar links the app treats as meetings: event content is untrusted, so only https allowlisted hosts.
struct MeetingLinkTests {
    @Test(arguments: [
        // A link inside the notes text is found.
        (nil, nil, "Join: https://us02web.zoom.us/j/123?pwd=x thanks", "Zoom https://us02web.zoom.us/j/123?pwd=x"),
        // Plain http and a look-alike host are refused.
        (URL(string: "http://zoom.us/j/1"), nil, nil, nil),
        (nil, nil, "https://zoom.us.evil.com/j/1", nil),
        // An unrelated https link is not a meeting.
        (nil, "https://example.com/room", nil, nil),
        // The event URL wins over the notes.
        (URL(string: "https://meet.google.com/abc-defg-hij"), nil, "https://zoom.us/j/1",
         "Google Meet https://meet.google.com/abc-defg-hij"),
        // Credentials in the link and a non-default port are refused; the default port is fine.
        (URL(string: "https://user@zoom.us/j/1"), nil, nil, nil),
        (nil, nil, "https://user:pass@zoom.us/j/1", nil),
        (nil, nil, "https://zoom.us:8443/j/1", nil),
        (URL(string: "https://zoom.us:443/j/1"), nil, nil, "Zoom https://zoom.us:443/j/1"),
        // Non-ASCII hosts are refused: a Cyrillic look-alike, and (in the text) a full-width host that IDNA would map
        // onto zoom.us.
        (URL(string: "https://zооm.us/j/1"), nil, nil, nil),
        (nil, nil, "https://ｚｏｏｍ.us/j/1", nil),
        (nil, "Room https://ｍｅｅｔ.google.com/abc-defg-hij", nil, nil),
        // Mainland China: Tencent Meeting, VooV Meeting, Feishu, Lark and DingTalk meeting links count.
        (nil, nil, "腾讯会议：https://meeting.tencent.com/dm/AbCd1234 #腾讯会议：123-456-789",
         "Tencent Meeting https://meeting.tencent.com/dm/AbCd1234"),
        (nil, nil, "https://voovmeeting.com/dm/AbCd1234", "VooV Meeting https://voovmeeting.com/dm/AbCd1234"),
        (nil, "https://vc.feishu.cn/j/123456789", nil, "Feishu https://vc.feishu.cn/j/123456789"),
        (nil, nil, "https://vc.larksuite.com/j/123456789", "Lark https://vc.larksuite.com/j/123456789"),
        (nil, nil, "https://meeting.dingtalk.com/j/AbCd1234", "DingTalk https://meeting.dingtalk.com/j/AbCd1234"),
        // Full-width punctuation or Chinese text right after a link is not part of it.
        (nil, nil, "飞书会议：https://vc.feishu.cn/j/123456789。", "Feishu https://vc.feishu.cn/j/123456789"),
        (nil, "https://meeting.tencent.com/dm/AbCd1234，请准时参加", nil,
         "Tencent Meeting https://meeting.tencent.com/dm/AbCd1234"),
        (nil, nil, "（https://meeting.dingtalk.com/j/AbCd1234）", "DingTalk https://meeting.dingtalk.com/j/AbCd1234"),
        // A Feishu document in the notes is not a meeting: only the meeting hosts count, not the whole domain.
        (nil, nil, "Notes: https://acme.feishu.cn/docx/AbCd", nil),
    ] as [(URL?, String?, String?, String?)])
    func find(url: URL?, location: String?, notes: String?, expected: String?) {
        let link = MeetingLink.find(url: url, location: location, notes: notes)
        #expect(link.map { "\($0.serviceName) \($0.url.absoluteString)" } == expected)
    }
}
