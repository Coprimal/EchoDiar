using EchoDiar.Core;
using EchoDiar.Transcribe.Engines;

namespace EchoDiar.Tests.Transcribe;

// Swift WhisperKitSpeechTextTests: the text and silence rules of WhisperEngine, without loading a model.
public sealed class WhisperSpeechTextTests
{
    // Guards the [BLANK_AUDIO] fix: Whisper's non-speech output is dropped, speech with brackets is kept.
    [Fact]
    public void DropsNonSpeechAnnotationsAndKeepsSpeechWithBrackets()
    {
        foreach (var raw in new[] { "[BLANK_AUDIO]", " [ Silence ] ", "(music)", "*music*", "<|endoftext|>", "[BLANK_AUDIO] (Music)" })
        {
            Assert.True(WhisperEngine.SpeechText(raw) == "", raw);
        }

        Assert.Equal("Call f(x) and look at a[0] now.", WhisperEngine.SpeechText("Call f(x) and look at a[0] now."));
        Assert.Equal("(I think) we should go", WhisperEngine.SpeechText("(I think) we should go"));
        Assert.Equal("See the notes [section 2]", WhisperEngine.SpeechText("See the notes [section 2]"));
        Assert.Equal("I said (quietly) hello", WhisperEngine.SpeechText("<|en|> I said (quietly) hello"));
        Assert.Equal("Hello there", WhisperEngine.SpeechText("[Music] Hello there (laughs)"));
    }

    // Guards the "..." lines on a silent mic: text with no letter or digit left is dropped, short speech is kept.
    [Fact]
    public void DropsPunctuationOnlyText()
    {
        foreach (var raw in new[] { "...", "…", " - ", "?!", "<|endoftext|> ..." })
        {
            Assert.True(WhisperEngine.SpeechText(raw) == "", raw);
        }
        foreach (var raw in new[] { "Ok.", "1, 2, 3", "Hum." })
        {
            Assert.Equal(raw, WhisperEngine.SpeechText(raw));
        }
    }

    // Guards the "Thank you." hallucinations: a segment over near silence is dropped, one over speech is kept, and a
    // NaN or infinite timestamp counts as silent.
    [Fact]
    public void DropsSegmentsOverNearSilence()
    {
        const int rate = 16_000;
        var quiet = Enumerable.Repeat(0.001f, 2 * rate).ToArray();
        var speech = Enumerable.Range(0, 2 * rate).Select(i => (float)(0.1 * Math.Sin(2 * Math.PI * 220 * i / rate))).ToArray();

        Assert.True(WhisperEngine.IsSilent(quiet, 0, 2, rate));
        Assert.False(WhisperEngine.IsSilent([.. quiet, .. speech], 1.5f, 5, rate));
        Assert.True(WhisperEngine.IsSilent([.. quiet, .. speech], float.NaN, 5, rate));
        Assert.True(WhisperEngine.IsSilent([.. quiet, .. speech], 0, float.PositiveInfinity, rate));
    }

    // Guards the subtitle-credit list ("Merci." / "Sous-titrage ST' 501" on silence): Whisper's credits are dropped,
    // the meeting's speech is kept, also when it mentions subtitles mid-sentence.
    [Fact]
    public void DropsSubtitleCreditsAndKeepsSpeech()
    {
        foreach (var (text, credit) in new[]
        {
            ("Sous-titrage Société Radio-Canada", true),
            ("- Sous-titrage ST' 501", true),
            ("Sous-titres réalisés par la communauté d'Amara.org", true),
            ("sous-titres realises par la communaute", true),
            ("Thanks for watching!", true),
            ("Hãy đăng ký kênh để ủng hộ kênh nhé!", true),
            ("Subtítulos por la comunidad de Amara.org", true),
            ("字幕由志愿者社区提供", true),
            ("Bonjour, on commence la réunion.", false),
            ("Can we enable subtitles by default?", false),
            ("On doit prévoir le sous-titrage de la vidéo.", false),
            ("字幕由谁提供？", false),
            ("Untertitel im Auftrag des ZDF, 2021", true),
            ("Редактор субтитров А.Синецкая", true),
            ("Субтитры сделал DimaTorzok", true),
            ("Captions by the Example Captioning Team", true),
            ("– Корректор А. Егорова", true),
            ("Les sous-titres sont activés", false),
            ("Untertitel der Präsentation müssen wir noch prüfen, bevor wir das Video morgen veröffentlichen.", false),
            ("We still need captions by Friday for the launch video.", false),
            ("Субтитры создаются автоматически.", false),
            ("Untertitelung des NDR", true),
            ("Captioned by Example Media", true),
            ("Sottotitoli a cura di QTSS", true),
            ("Legendas pela comunidade", true),
            ("Napisy wykonane przez zespół", true),
            ("Ondertiteling door de NOS", true),
        })
        {
            Assert.True(WhisperEngine.IsSubtitleCredit(text) == credit, text);
        }
    }

    // Guards the vocabulary prompt read-back: with a prompt, a line that is only the prompt is dropped and a leading
    // read-back is stripped from real speech; without one, the same lines come out as before.
    [Fact]
    public void DropsPromptEchoOnlyWithAPrompt()
    {
        var prompt = new Vocabulary(["Kubernetes", "Postgres", "Grafana"]).WhisperPrompt();
        Assert.Equal("We talk about Kubernetes, Postgres and Grafana.", prompt);
        const string echo = " We talk about Kubernetes, Postgres and Grafana.";
        const string labelled = " We talk about Kubernetes, Postgres and Grafana. So the cluster is down.";
        const string mention = " Kubernetes is down again.";

        Assert.Equal("We talk about Kubernetes, Postgres and Grafana.", WhisperEngine.SpeechText(echo));
        Assert.Equal("We talk about Kubernetes, Postgres and Grafana. So the cluster is down.", WhisperEngine.SpeechText(labelled));
        Assert.Equal("Kubernetes is down again.", WhisperEngine.SpeechText(mention));

        Assert.Equal("", WhisperEngine.SpeechText(echo, prompt));
        Assert.Equal("", WhisperEngine.SpeechText(" Kubernetes, Postgres and Grafana", prompt));
        Assert.Equal("So the cluster is down.", WhisperEngine.SpeechText(labelled, prompt));
        Assert.Equal("Kubernetes is down again.", WhisperEngine.SpeechText(mention, prompt));
        Assert.Equal("", WhisperEngine.SpeechText(" [Music] We talk about Kubernetes, Postgres and Grafana. ...", prompt));
    }

    // Guards the Whisper prompt's token cap: the prompt is cut to whole leading terms within MaxPromptTokens, keeping
    // its lead-in; Whisper.net has no tokenizer, so the app counts with EstimatedTokens, which counts high.
    [Fact]
    public void PromptIsCappedInTokensByLeadingTerms()
    {
        var vocabulary = new Vocabulary(Enumerable.Range(10, 50).Select(n => $"Term{n}"));
        static int Words(string text) => text.Split(' ').Length;
        var fitted = WhisperEngine.FittingPrompt(vocabulary, Words);
        Assert.NotNull(fitted);
        Assert.True(Words(fitted) <= WhisperEngine.MaxPromptTokens);
        Assert.StartsWith("We talk about Term10, Term11", fitted);
        var kept = Enumerable.Range(1, 50).LastOrDefault(n => vocabulary.WhisperPrompt(n) == fitted);
        Assert.True(kept > 0);
        Assert.True(Words(vocabulary.WhisperPrompt(kept + 1) ?? "") > WhisperEngine.MaxPromptTokens);
        // A prompt that fits is kept whole; one term alone over the cap gives no prompt.
        Assert.Equal("We talk about Kubernetes.", WhisperEngine.FittingPrompt(new Vocabulary(["Kubernetes"]), Words));
        Assert.Null(WhisperEngine.FittingPrompt(vocabulary, _ => WhisperEngine.MaxPromptTokens + 1));
        Assert.Null(WhisperEngine.WhisperPrompt(new Vocabulary([])));

        // ASCII letters count one per three, whitespace none, any other UTF-8 byte one.
        Assert.Equal(0, WhisperEngine.EstimatedTokens(" "));
        Assert.Equal(8, WhisperEngine.EstimatedTokens("We talk about Kubernetes."));
        Assert.Equal(5, WhisperEngine.EstimatedTokens("Nguy\u1EC5n"));
        Assert.Equal(6, WhisperEngine.EstimatedTokens("字幕"));
        var whisper = WhisperEngine.WhisperPrompt(vocabulary);
        Assert.NotNull(whisper);
        Assert.True(WhisperEngine.EstimatedTokens(whisper) <= WhisperEngine.MaxPromptTokens);
        var terms = Enumerable.Range(1, 50).LastOrDefault(n => vocabulary.WhisperPrompt(n) == whisper);
        Assert.True(WhisperEngine.EstimatedTokens(vocabulary.WhisperPrompt(terms + 1) ?? "") > WhisperEngine.MaxPromptTokens);
    }
}
