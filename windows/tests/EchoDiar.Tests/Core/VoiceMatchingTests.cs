using System.Text.Json;
using EchoDiar.Core;
using EchoDiar.Core.Models;
using EchoDiar.Transcribe.Engines;

namespace EchoDiar.Tests.Core;

// The clip and match rules of remembered speakers, mirroring the macOS VoiceMatchingTests: every case, named after the
// behavior it guards, is in voice-matching.json, shared with macOS.
public sealed class VoiceMatchingTests
{
    private sealed record ClipCase(string Name, double Duration, double[][] Segments, double[][] Others, double[][] Clips, bool Enough);
    private sealed record ExpectedVoice(float[] Vector, double Agreement);
    private sealed record VectorCase(string Name, float[][] Clips, ExpectedVoice? Expected);
    private sealed record Speaker(float[] Vector, double Agreement, string? Person, string[] Alike);
    private sealed record MatchCase(
        string Name, string Embedder, VoiceMatching.MatchLimits Limits, VoiceMatching.Person[] People, Speaker[] Speakers);

    // MatchLimits: the measured limits per embedder id.
    private sealed record FixtureFile(
        VoiceMatching.ClipLimits ClipLimits, Dictionary<string, VoiceMatching.MatchLimits> MatchLimits,
        ClipCase[] ClipCases, VectorCase[] VectorCases, MatchCase[] MatchCases);

    private static readonly FixtureFile Fixture = JsonSerializer.Deserialize<FixtureFile>(
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "voice-matching.json")),
        new JsonSerializerOptions(JsonSerializerDefaults.Web) { RespectRequiredConstructorParameters = true })!;

    private static bool Close(IEnumerable<double> a, IEnumerable<double> b)
    {
        var (first, second) = (a.ToList(), b.ToList());
        return first.Count == second.Count && first.Zip(second).All(p => Math.Abs(p.First - p.Second) <= 0.000001);
    }

    private static List<VoiceMatching.Clip> Clips(double[][] pairs) =>
        pairs.Select(p => new VoiceMatching.Clip(p[0], p[1])).ToList();

    [Fact]
    public void LimitsEqualTheFixture()
    {
        Assert.Equal(Fixture.ClipLimits, VoiceMatching.ClipLimits.Standard);
        Assert.Equal(Fixture.MatchLimits, VoiceMatching.MatchLimits.Measured);
    }

    // Guards that a new model revision or processing number is measured again: without limits nobody is ever recognized.
    [Fact]
    public void TheEmbedderHasMeasuredLimits() => Assert.Contains(
        new SherpaVoiceEmbedder(ModelCatalog.Entry("sherpa-pyannote-3")!, "").Id, VoiceMatching.MatchLimits.Measured.Keys);

    [Fact]
    public void ClipsMatchEveryFixtureCase()
    {
        Assert.NotEmpty(Fixture.ClipCases);
        foreach (var item in Fixture.ClipCases)
        {
            var clips = VoiceMatching.SelectClips(Clips(item.Segments), Clips(item.Others), item.Duration);
            Assert.True(
                Close(clips.SelectMany(c => new[] { c.Start, c.End }), item.Clips.SelectMany(c => c)),
                $"{item.Name}: {string.Join(", ", clips)}");
            Assert.True(VoiceMatching.IsEnoughSpeech(clips) == item.Enough, item.Name);
        }
    }

    [Fact]
    public void SpeakerVectorsMatchEveryFixtureCase()
    {
        Assert.NotEmpty(Fixture.VectorCases);
        foreach (var item in Fixture.VectorCases)
        {
            var voice = VoiceMatching.Combine(item.Clips);
            Assert.True(voice is null == item.Expected is null, item.Name);
            if (voice is null || item.Expected is null) continue;
            Assert.True(
                Close(voice.Vector.Select(v => (double)v), item.Expected.Vector.Select(v => (double)v)),
                $"{item.Name}: {string.Join(", ", voice.Vector)}");
            Assert.True(Math.Abs(voice.Agreement - item.Expected.Agreement) <= 0.000001, $"{item.Name}: {voice.Agreement}");
        }
    }

    // JSON has no NaN or infinity, so this rule cannot be in the fixture.
    [Fact]
    public void NonFiniteClipVectorsAreSkipped()
    {
        var voice = VoiceMatching.Combine([[1, 0], [float.NaN, 0], [0, float.PositiveInfinity], [1, 0]]);
        Assert.NotNull(voice);
        Assert.Equal([1f, 0f], voice.Vector);
        Assert.Equal(1, voice.Agreement);
    }

    [Fact]
    public void MatchesMatchEveryFixtureCase()
    {
        Assert.NotEmpty(Fixture.MatchCases);
        foreach (var item in Fixture.MatchCases)
        {
            foreach (var (index, speaker) in item.Speakers.Index())
            {
                var voice = new VoiceMatching.SpeakerVoice(speaker.Vector, speaker.Agreement);
                var match = VoiceMatching.Match(voice, item.People, item.Embedder, item.Limits);
                Assert.True(match == speaker.Person, $"{item.Name}, speaker {index}: {match}");
                var alike = VoiceMatching.PeopleAlike(speaker.Vector, item.People, item.Embedder, item.Limits);
                Assert.True(alike.SequenceEqual(speaker.Alike), $"{item.Name}, speaker {index}: {string.Join(", ", alike)}");
            }
        }
    }
}
