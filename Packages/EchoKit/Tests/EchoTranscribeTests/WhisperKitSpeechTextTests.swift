import EchoCore
@testable import EchoTranscribe
import Foundation
import Testing
import WhisperKit

/// Guards the `[BLANK_AUDIO]` fix: Whisper's non-speech output is dropped, speech with brackets is kept.
struct WhisperKitSpeechTextTests {
    @Test func dropsNonSpeechAnnotationsAndKeepsSpeechWithBrackets() {
        for raw in ["[BLANK_AUDIO]", " [ Silence ] ", "(music)", "*music*", "<|endoftext|>", "[BLANK_AUDIO] (Music)"] {
            #expect(WhisperKitEngine.speechText(raw) == "", "\(raw)")
        }

        #expect(WhisperKitEngine.speechText("Call f(x) and look at a[0] now.") == "Call f(x) and look at a[0] now.")
        #expect(WhisperKitEngine.speechText("(I think) we should go") == "(I think) we should go")
        #expect(WhisperKitEngine.speechText("See the notes [section 2]") == "See the notes [section 2]")
        #expect(WhisperKitEngine.speechText("<|en|> I said (quietly) hello") == "I said (quietly) hello")
        #expect(WhisperKitEngine.speechText("[Music] Hello there (laughs)") == "Hello there")
    }

    /// Guards the "..." lines on a silent mic: text with no letter or digit left is dropped, short speech is kept.
    @Test func dropsPunctuationOnlyText() {
        for raw in ["...", "…", " - ", "?!", "<|endoftext|> ..."] {
            #expect(WhisperKitEngine.speechText(raw) == "", "\(raw)")
        }
        for raw in ["Ok.", "1, 2, 3", "Hum."] {
            #expect(WhisperKitEngine.speechText(raw) == raw)
        }
    }

    /// Guards the "Thank you." hallucinations: a segment over near silence is dropped, one over speech is kept, and a
    /// NaN timestamp counts as silent instead of trapping.
    @Test func dropsSegmentsOverNearSilence() {
        let rate = 16_000
        let quiet = [Float](repeating: 0.001, count: 2 * rate)
        let speech = (0..<(2 * rate)).map { Float(0.1 * sin(2 * Double.pi * 220 * Double($0) / Double(rate))) }
        #expect(WhisperKitEngine.isSilent(quiet, from: 0, to: 2, sampleRate: rate))
        #expect(!WhisperKitEngine.isSilent(quiet + speech, from: 1.5, to: 5, sampleRate: rate))
        #expect(WhisperKitEngine.isSilent(quiet + speech, from: .nan, to: 5, sampleRate: rate))
    }

    /// Guards the subtitle-credit list: Whisper's credits are dropped even where Silero hears speech, or with no
    /// detector, and the meeting's speech is kept, also when it mentions subtitles mid-sentence.
    @Test func dropsSubtitleCreditsAndKeepsSpeech() {
        let rate = 16_000
        let texts = [
            "Sous-titrage Société Radio-Canada", "Sous-titres réalisés par la communauté d'Amara.org",
            "Thanks for watching!", "Hãy đăng ký kênh để ủng hộ kênh nhé!", "- Sous-titrage ST' 501",
            "Subtítulos por la comunidad de Amara.org", "字幕由志愿者社区提供", "Bonjour, on commence la réunion.",
            "Can we enable subtitles by default?", "On doit prévoir le sous-titrage de la vidéo.", "字幕由谁提供？",
            "Untertitel im Auftrag des ZDF, 2021", "Редактор субтитров А.Синецкая", "Субтитры сделал DimaTorzok",
            "Captions by the Example Captioning Team", "– Корректор А. Егорова", "Les sous-titres sont activés",
            "Untertitel der Präsentation müssen wir noch prüfen, bevor wir das Video morgen veröffentlichen.",
            "We still need captions by Friday for the launch video.", "Субтитры создаются автоматически.",
            "Untertitelung des NDR", "Captioned by Example Media", "Sottotitoli a cura di QTSS",
            "Legendas pela comunidade", "Napisy wykonane przez zespół", "Ondertiteling door de NOS",
        ]
        let speech = (0..<(2 * texts.count * rate)).map {
            Float(0.1 * sin(2 * Double.pi * 220 * Double($0) / Double(rate)))
        }
        let segments = texts.enumerated().map { index, text in
            TranscriptionSegment(start: Float(2 * index), end: Float(2 * index + 2), text: " \(text)")
        }
        let results = [TranscriptionResult(
            text: texts.joined(separator: " "), segments: segments, language: "fr", timings: TranscriptionTimings())]
        let voiced = [Float](repeating: 0.9, count: 8 * texts.count)
        for voicing in [voiced, nil] {
            let kept = WhisperKitEngine.speechSegments(
                results, in: speech, offset: 0, detectLanguage: false, voicing: voicing)
            #expect(kept.map(\.text) == [
                "Bonjour, on commence la réunion.", "Can we enable subtitles by default?",
                "On doit prévoir le sous-titrage de la vidéo.", "字幕由谁提供？", "Les sous-titres sont activés",
                "Untertitel der Präsentation müssen wir noch prüfen, bevor wir das Video morgen veröffentlichen.",
                "We still need captions by Friday for the launch video.", "Субтитры создаются автоматически.",
            ])
        }
    }

    /// Guards the "Merci." hallucinations on a noisy mic: the noise passes `isSilent`, so only Silero's voicing drops
    /// the segment, also where breath or keys reach 0.88 on a short window (measured); a spoken "Merci." (frames at
    /// 1.0) or no detector (nil voicing) keeps it. The same voicing gates the whole window before it is decoded, and a
    /// NaN timestamp has no speech instead of trapping.
    @Test func dropsSegmentsSileroHearsNoSpeechIn() {
        let rate = 16_000
        let noise = (0..<(2 * rate)).map { _ in Float.random(in: -0.05...0.05) }
        #expect(!WhisperKitEngine.isSilent(noise, from: 0, to: 2, sampleRate: rate))
        let results = [TranscriptionResult(
            text: " Merci.", segments: [TranscriptionSegment(start: 0, end: 2, text: " Merci.")], language: "fr",
            timings: TranscriptionTimings())]
        let unvoiced = [Float](repeating: 0.1, count: 8)
        var breath = unvoiced
        breath[3] = 0.88
        breath[4] = 0.56
        var voiced = unvoiced
        voiced[3] = 1
        #expect(!WhisperKitEngine.hasSpeech(breath))
        #expect(WhisperKitEngine.hasSpeech(voiced))
        #expect(WhisperKitEngine.hasSpeech(nil))
        #expect(!WhisperKitEngine.hasSpeech(voiced, from: .nan, to: 2))

        for voicing in [unvoiced, breath] {
            #expect(WhisperKitEngine.speechSegments(
                results, in: noise, offset: 0, detectLanguage: false, voicing: voicing).isEmpty)
        }
        for voicing in [voiced, nil] {
            let kept = WhisperKitEngine.speechSegments(
                results, in: noise, offset: 0, detectLanguage: false, voicing: voicing)
            #expect(kept.map(\.text) == ["Merci."])
        }
    }

    /// Guards the vocabulary prompt read-back: with a prompt, a line that is only the prompt is dropped and a leading
    /// read-back is stripped from real speech; without one, the same lines come out as before.
    @Test func dropsPromptEchoOnlyWithAPrompt() throws {
        let prompt = try #require(Vocabulary(["Kubernetes", "Postgres", "Grafana"]).whisperPrompt)
        #expect(prompt == "We talk about Kubernetes, Postgres and Grafana.")
        let echo = " We talk about Kubernetes, Postgres and Grafana."
        let labelled = " We talk about Kubernetes, Postgres and Grafana. So the cluster is down."
        let mention = " Kubernetes is down again."

        #expect(WhisperKitEngine.speechText(echo) == "We talk about Kubernetes, Postgres and Grafana.")
        #expect(WhisperKitEngine.speechText(labelled)
            == "We talk about Kubernetes, Postgres and Grafana. So the cluster is down.")
        #expect(WhisperKitEngine.speechText(mention) == "Kubernetes is down again.")

        #expect(WhisperKitEngine.speechText(echo, prompt: prompt) == "")
        #expect(WhisperKitEngine.speechText(" Kubernetes, Postgres and Grafana", prompt: prompt) == "")
        #expect(WhisperKitEngine.speechText(labelled, prompt: prompt) == "So the cluster is down.")
        #expect(WhisperKitEngine.speechText(mention, prompt: prompt) == "Kubernetes is down again.")
        #expect(WhisperKitEngine.speechText(" [Music] We talk about Kubernetes, Postgres and Grafana. ...",
                                            prompt: prompt) == "")

        let rate = 16_000
        let speech = (0..<(6 * rate)).map { Float(0.1 * sin(2 * Double.pi * 220 * Double($0) / Double(rate))) }
        let segments = [echo, labelled, mention].enumerated().map { index, text in
            TranscriptionSegment(start: Float(2 * index), end: Float(2 * index + 2), text: text)
        }
        let results = [TranscriptionResult(
            text: "", segments: segments, language: "en", timings: TranscriptionTimings())]
        let kept = WhisperKitEngine.speechSegments(
            results, in: speech, offset: 0, detectLanguage: false, voicing: nil, prompt: prompt)
        #expect(kept.map(\.text) == ["So the cluster is down.", "Kubernetes is down again."])
        let unfiltered = WhisperKitEngine.speechSegments(
            results, in: speech, offset: 0, detectLanguage: false, voicing: nil)
        #expect(unfiltered.count == 3)
    }

    /// Guards the Whisper prompt's token cap: WhisperKit's decoder holds 224 tokens and keeps only the prompt's last
    /// 111, so the prompt is cut to whole leading terms within `maxPromptTokens`, keeping its lead-in.
    @Test func promptIsCappedInTokensByLeadingTerms() throws {
        let vocabulary = Vocabulary((10..<60).map { "Term\($0)" })
        let words = { (text: String) in text.split(separator: " ").map { _ in 1 } }
        let fitted = try #require(WhisperKitEngine.fittingPrompt(vocabulary, encode: words))
        #expect(fitted.tokens.count <= WhisperKitEngine.maxPromptTokens)
        #expect(fitted.text.hasPrefix("We talk about Term10, Term11"))
        let kept = (1...50).last(where: { vocabulary.whisperPrompt(maxTerms: $0) == fitted.text }) ?? 0
        #expect(kept > 0)
        #expect(words(vocabulary.whisperPrompt(maxTerms: kept + 1) ?? "").count > WhisperKitEngine.maxPromptTokens)
        // A prompt that fits is kept whole; one term alone over the cap gives no prompt.
        #expect(WhisperKitEngine.fittingPrompt(Vocabulary(["Kubernetes"]), encode: words)?.text
            == "We talk about Kubernetes.")
        #expect(WhisperKitEngine.fittingPrompt(vocabulary) { _ in Array(0...60) } == nil)
    }

    /// Guards that the Silero model ships in `Bundle.module`: without it the speech gate is silently off.
    @Test func bundledVoiceDetectorLoads() async throws {
        let detector = try #require(await WhisperKitEngine.loadVoiceDetector())
        let voicing = try #require(await WhisperKitEngine.voicing(detector, [Float](repeating: 0, count: 16_000)))
        #expect(voicing.count == 4)
        #expect(voicing.allSatisfy { $0 < WhisperKitEngine.speechProbability })
    }
}
