import EchoCore
import Testing
@testable import EchoAI

// Guards what Settings › AI Providers checks in a provider's row (security): the plain-http warning shows whenever a
// key would leave this Mac unencrypted (fail-safe: an unusual spelling of this Mac still warns), the extra headers
// saved in settings.json never hold a key header, and a 404 from a local or custom endpoint hints at the missing /v1.
// The same cases as Windows' ProviderInputTests.cs.
@Suite struct ProviderInputTests {
    private func config(_ baseURL: String, auth: ProviderConfig.AuthStyle = .bearer,
                        kind: ProviderConfig.Kind = .openAICompatible, preset: String? = nil) -> ProviderConfig {
        ProviderConfig(id: "custom", kind: kind, preset: preset, displayName: "Custom", baseURL: baseURL,
                       authStyle: auth, enabled: true)
    }

    @Test(arguments: [
        ("http://192.168.1.20:11434/v1", true),
        ("HTTP://192.168.1.20:11434/v1", true),
        ("http://0.0.0.0:8080/v1", true),
        ("http://localhost.evil.com/v1", true),
        ("http://localhost./v1", true),
        ("  http://example.com/v1  ", true),
        ("https://192.168.1.20/v1", false),
        ("https://api.openai.com/v1", false),
        ("http://127.0.0.1:11434/v1", false),
        ("http://[::1]:8080/v1", false),
        ("HTTP://LocalHost:1234/v1", false),
        ("not a url", false),
    ])
    func plainHTTPToAnotherMachineWarns(baseURL: String, warns: Bool) {
        #expect(ProviderInput.sendsKeyInClear(config(baseURL), hasKey: true) == warns)
    }

    @Test func noKeyNoWarning() {
        #expect(!ProviderInput.sendsKeyInClear(config("http://192.168.1.20/v1"), hasKey: false))
        #expect(!ProviderInput.sendsKeyInClear(config("http://192.168.1.20/v1", auth: .none), hasKey: true))
    }

    @Test func headersAreParsedOnePerLine() {
        let parsed = ProviderInput.parseHeaders(
            "HTTP-Referer: https://example.com\r\n  X-Title :  EchoDiar  \nx-time: 10:30\n\nno colon\n: no name\n"
                + "Bad Name: x\nBad\tTab: x\nBad/Slash: x\nBad(Paren): x\nCafé: x\n")
        #expect(parsed.headers == ["HTTP-Referer": "https://example.com", "X-Title": "EchoDiar", "x-time": "10:30"])
        #expect(parsed.refused.isEmpty)
    }

    @Test func aHeaderTypedTwiceKeepsItsLastValue() {
        #expect(ProviderInput.parseHeaders("X-Title: a\nx-title: b").headers == ["X-Title": "b"])
    }

    @Test func keyHeadersAreRefused() {
        let parsed = ProviderInput.parseHeaders(
            "Authorization: Bearer sk-secret\nproxy-authorization: Basic x\nX-API-KEY: k1\napi-key: k2\n"
                + "x-goog-api-key: k3\nXI-API-KEY: k4\nauthorization: again\nX-Title: kept")
        #expect(parsed.headers == ["X-Title": "kept"])
        #expect(parsed.refused
            == ["Authorization", "proxy-authorization", "X-API-KEY", "api-key", "x-goog-api-key", "XI-API-KEY"])
    }

    @Test(arguments: [
        ("http://192.168.1.20:8080", ProviderConfig.Kind.local, true),
        ("http://192.168.1.20:8080/api", .local, true),
        ("http://192.168.1.20:8080/v1", .local, false),
        ("http://192.168.1.20:8080/V1/", .local, false),
        ("https://gateway.example.com/openai", .openAICompatible, true),
    ])
    func a404WithoutV1SuggestsIt(baseURL: String, kind: ProviderConfig.Kind, hint: Bool) {
        #expect(ProviderInput.suggestsV1(config(baseURL, kind: kind), LLMError.httpStatus(404, "not found")) == hint)
    }

    @Test func onlyA404FromALocalOrCustomEndpointSuggestsV1() {
        let url = "http://192.168.1.20:8080"
        #expect(!ProviderInput.suggestsV1(config(url), LLMError.httpStatus(401, "")))
        #expect(!ProviderInput.suggestsV1(config(url), LLMError.provider("404")))
        #expect(!ProviderInput.suggestsV1(config(url, preset: "openai"), LLMError.httpStatus(404, "")))
    }
}
