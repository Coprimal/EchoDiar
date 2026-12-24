using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using EchoDiar.Core;
using EchoDiar.Core.Json;
using EchoDiar.Core.Model;
using EchoDiar.Core.Models;
using EchoDiar.Transcribe;
using EchoDiar.Transcribe.Engines;

namespace EchoDiar.Tests.Transcribe;

// Measures remembered speakers on whole meetings with the models Windows and Linux use, as VoiceCalibrationTests.swift
// does for macOS (its header explains the two modes). Opt-in: ECHODIAR_VOICE_CORPUS names the corpus folder, and
// ECHODIAR_VOICE_MODE is "corpus" or "embed-only". The ASR segments come from the Swift harness, which runs first. The
// models come from ECHODIAR_TEST_MODELS, as for NativeSmokeTests, and are never downloaded here. The progress goes to
// csharp.log in the folder. The output holds counts and times only, as own calls have real names: such a call is a
// number, and of its errors only the type is printed.
[Trait("Category", "Native")]
public sealed class VoiceCalibrationTests
{
    /// <summary>
    /// Raise it by hand whenever this harness changes what it writes, or the diarizer or the merger change: result files with
    /// another number are made again from the audio.
    /// </summary>
    private const int Harness = 1;
    private const string Stack = "csharp";

    /// <summary>The audio folders, and <c>lumped</c>: the clean audio without a diarizer.</summary>
    private static readonly string[] Conditions = ["clean", "opus", "m4a", "array", "lumped"];

    private sealed record AsrFile(string Engine, List<RawSegment> Segments);

    private sealed record Speaker(
        List<double[]> Segments, double SpeechSeconds, List<double[]> Clips, double? Agreement, float[]? Vector, MissingVoice? Reason);

    private sealed record ResultFile(
        string Embedder, int Harness, VoiceMatching.ClipLimits ClipLimits, string Condition, string Meeting,
        Dictionary<string, Speaker> Speakers);

    /// <param name="PeakMemoryGrowthMB">Of the working set (physical memory of the process, shared pages included), read
    /// every 20 ms, over its value before the first model load. macOS counts the footprint instead.</param>
    private sealed record EmbedOnlyFile(
        string Embedder, int Harness, int Meetings, double SecondsMedian, double SecondsMax, double PeakMemoryGrowthMB);

    // Not SwiftJson: it leaves out the nulls, which the script wants.
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Not a guard: it measures, and fails when it could not measure everything.
    [Fact]
    public async Task Measure()
    {
        var corpus = Environment.GetEnvironmentVariable("ECHODIAR_VOICE_CORPUS");
        Assert.SkipWhen(string.IsNullOrEmpty(corpus), "Set ECHODIAR_VOICE_CORPUS and ECHODIAR_VOICE_MODE to measure voices.");
        var entry = ModelCatalog.Entry("sherpa-pyannote-3")!;
        using var http = new HttpClient();
        var store = new ModelStore(NativeSmokeTests.ModelsRoot, http);
        Assert.True(store.IsInstalled(entry), $"{entry.Id} is not installed in {NativeSmokeTests.ModelsRoot}: run NativeSmokeTests");
        var embedder = new SherpaVoiceEmbedder(entry, store.Folder(entry));
        switch (Environment.GetEnvironmentVariable("ECHODIAR_VOICE_MODE"))
        {
            case "corpus":
                var work = Directory.CreateTempSubdirectory("EchoDiarVoice-").FullName;
                try
                {
                    var diarizer = SherpaDiarizer.Create(entry, store.Folder(entry), null);
                    var problems = await MeasureMeetings(corpus, diarizer, embedder, work);
                    problems.AddRange(await MeasureOwnCalls(corpus, embedder, work));
                    Assert.True(problems.Count == 0, "not measured: " + string.Join("; ", problems));
                }
                finally
                {
                    Directory.Delete(work, recursive: true);
                }
                break;
            case "embed-only":
                await EmbedOnly(corpus, embedder);
                break;
            default:
                Assert.Fail("ECHODIAR_VOICE_MODE must be corpus or embed-only");
                break;
        }
    }

    /// <summary>Every meeting of the splits in every condition; returns what is missing or failed.</summary>
    private static async Task<List<string>> MeasureMeetings(
        string corpus, ISpeakerDiarizer diarizer, SherpaVoiceEmbedder embedder, string work)
    {
        var splits = Read<Dictionary<string, string[]>>(Path.Combine(corpus, "splits.json"));
        var meetings = new[] { "tune", "test", "reserve" }.SelectMany(split => splits.GetValueOrDefault(split) ?? []).ToList();
        var problems = new List<string>();
        var skipped = 0;
        foreach (var (index, meeting) in meetings.Index())
        {
            foreach (var condition in Conditions)
            {
                var name = $"{condition}/{meeting}";
                var result = Path.Combine(corpus, "results", Stack, condition, meeting + ".json");
                var audio = Path.Combine(corpus, "audio", condition == "lumped" ? "clean" : condition, meeting + ".caf");
                var asr = Path.Combine(corpus, "asr", meeting + ".json");
                if (!File.Exists(audio) || !File.Exists(asr))
                {
                    problems.Add($"{name} has no {(File.Exists(audio) ? "ASR segments, run the Swift harness first" : "audio")}");
                    continue;
                }
                if (IsCurrent(result, embedder))
                {
                    skipped++;
                    continue;
                }
                try
                {
                    var channel = Extract(audio, work);
                    var clock = Stopwatch.StartNew();
                    var segments = SavedSegments(result);
                    if (segments is null)
                    {
                        // Without turns, everything is s1, as in the app when it does not tell speakers apart.
                        var turns = condition == "lumped" ? [] : await diarizer.DiarizeAsync(channel, _ => { }, Token);
                        segments = SystemSegments(TranscriptMerger.Merge([], Read<AsrFile>(asr).Segments, turns, []));
                    }
                    var diarized = clock.Elapsed.TotalSeconds;
                    var summary = await WriteResult(result, condition, meeting, segments, channel, embedder);
                    Log(corpus, $"{index + 1}/{meetings.Count} {name}: diarized in {diarized:0.000} s, {summary}");
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    problems.Add($"{name}: {error.GetType().Name}: {error.Message}");
                }
            }
        }
        Log(corpus, $"meetings: {skipped} result files were already there, {problems.Count} could not be made");
        return problems;
    }

    /// <summary>The saved transcripts of the user's own calls; returns what failed, by number.</summary>
    private static async Task<List<string>> MeasureOwnCalls(string corpus, SherpaVoiceEmbedder embedder, string work)
    {
        var root = Path.Combine(corpus, "own-calls");
        // As the script lists them; an unfinished import starts with a dot.
        var calls = !Directory.Exists(root) ? [] : Directory.GetDirectories(root)
            .Where(path => Path.GetFileName(path) is var folder && folder != "results" && !folder.StartsWith('.'))
            .Order(StringComparer.Ordinal).ToList();
        var problems = new List<string>();
        foreach (var (index, call) in calls.Index())
        {
            var name = $"own call {index + 1} of {calls.Count}";
            var folder = Path.GetFileName(call);
            var result = Path.Combine(root, "results", Stack, folder + ".json");
            try
            {
                if (IsCurrent(result, embedder))
                {
                    Log(corpus, $"{name}: already there");
                    continue;
                }
                var segments = SystemSegments(Transcript.Read(call).Segments);
                var channel = Extract(Path.Combine(call, "system.caf"), work);
                Log(corpus, $"{name}: {await WriteResult(result, "own", folder, segments, channel, embedder)}");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                problems.Add($"{name}: {error.GetType().Name}");
            }
        }
        return problems;
    }

    private static Dictionary<string, List<VoiceMatching.Clip>> SystemSegments(List<Transcript.Segment> transcript) =>
        transcript.Where(s => s.Channel == TranscriptChannel.System).GroupBy(s => s.Speaker)
            .ToDictionary(g => g.Key, g => g.Select(s => new VoiceMatching.Clip(s.Start, s.End)).ToList());

    /// <summary>
    /// The speakers' segments of a result that is no longer current. Other clip limits or another embedder change nothing
    /// before the clips, so the long diarization is not repeated.
    /// </summary>
    private static Dictionary<string, List<VoiceMatching.Clip>>? SavedSegments(string file) =>
        TryRead(file) is { Harness: Harness } result ? Segments(result) : null;

    private static Dictionary<string, List<VoiceMatching.Clip>> Segments(ResultFile result) => result.Speakers.ToDictionary(
        s => s.Key, s => s.Value.Segments.Select(p => new VoiceMatching.Clip(p[0], p[1])).ToList());

    /// <summary>
    /// Finds the voices in the system segments by speaker and writes the result file; returns a line of counts.
    /// </summary>
    private static async Task<string> WriteResult(
        string file, string condition, string meeting, Dictionary<string, List<VoiceMatching.Clip>> segments, string channel,
        SherpaVoiceEmbedder embedder)
    {
        var duration = MonoAudio.Duration(channel);
        var clock = Stopwatch.StartNew();
        var heard = await embedder.VoicesAsync(segments, channel, duration, Token);
        var embedded = clock.Elapsed.TotalSeconds;
        var speakers = heard.ToDictionary(h => h.Key, h => new Speaker(
            Pairs(segments[h.Key]), segments[h.Key].Sum(s => s.Seconds), Pairs(h.Value.Clips), h.Value.Voice?.Agreement,
            h.Value.Voice?.Vector, h.Value.Missing));
        Write(file, new ResultFile(embedder.Id, Harness, VoiceMatching.ClipLimits.Standard, condition, meeting, speakers));
        var reasons = heard.Values.Where(h => h.Missing is not null).GroupBy(h => h.Missing).OrderBy(g => g.Key)
            .Select(g => $", {g.Count()} {g.Key}");
        return $"embedded in {embedded:0.000} s, {duration:0} s of audio, {heard.Count} labels, "
            + $"{heard.Values.Count(h => h.Voice is not null)} with a voice{string.Concat(reasons)}";
    }

    private static List<double[]> Pairs(IEnumerable<VoiceMatching.Clip> clips) => clips.Select(c => new[] { c.Start, c.End }).ToList();

    private static bool IsCurrent(string file, SherpaVoiceEmbedder embedder) =>
        TryRead(file) is { Harness: Harness } result && result.Embedder == embedder.Id
        && result.ClipLimits == VoiceMatching.ClipLimits.Standard;

    private static ResultFile? TryRead(string file)
    {
        if (!File.Exists(file)) return null;
        try
        {
            return Read<ResultFile>(file);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The corpus has Int16 files, the engines take Float32 ones. Each call replaces the last copy.</summary>
    private static string Extract(string audio, string work)
    {
        var channel = Path.Combine(work, "system.caf");
        MonoAudio.Extract(0, audio, channel);
        return channel;
    }

    private static async Task EmbedOnly(string corpus, SherpaVoiceEmbedder embedder)
    {
        var stop = Path.Combine(corpus, "stop");
        File.Delete(stop);
        var results = Path.Combine(corpus, "results", Stack, "clean");
        var files = Directory.Exists(results) ? Directory.GetFiles(results, "*.json").Order(StringComparer.Ordinal).ToList() : [];
        Assert.True(files.Count > 0, "no result files of the clean condition: run the corpus mode first");
        var meetings = files.Select(file =>
        {
            var result = Read<ResultFile>(file);
            // Read as it is, not extracted first: writing the copy would add to the load this measures.
            var audio = Path.Combine(corpus, "audio", "clean", result.Meeting + ".caf");
            return (Audio: audio, Duration: MonoAudio.Duration(audio), Segments: Segments(result));
        }).ToList();

        var baseline = Environment.WorkingSet;
        var peak = baseline;
        using var done = new ManualResetEventSlim();
        var sampler = new Thread(() =>
        {
            while (!done.Wait(20)) peak = Math.Max(peak, Environment.WorkingSet);
        });
        sampler.Start();
        var times = new List<double>();
        try
        {
            Log(corpus, $"embedding the clips of {meetings.Count} meetings until the file stop appears");
            do
            {
                var (audio, duration, segments) = meetings[times.Count % meetings.Count];
                var clock = Stopwatch.StartNew();
                await embedder.VoicesAsync(segments, audio, duration, Token);
                times.Add(Math.Round(clock.Elapsed.TotalSeconds, 3));
            }
            while (!File.Exists(stop));
        }
        finally
        {
            done.Set();
            sampler.Join();
        }
        times.Sort();
        var summary = new EmbedOnlyFile(
            embedder.Id, Harness, times.Count, times[times.Count / 2], times[^1], Math.Round((peak - baseline) / 1_048_576.0, 1));
        Write(Path.Combine(corpus, "embed-only", Stack + ".json"), summary);
        Log(corpus, summary.ToString());
    }

    private static T Read<T>(string file) => JsonSerializer.Deserialize<T>(File.ReadAllBytes(file), Json)!;

    /// <summary>Written under another name, then renamed.</summary>
    private static void Write<T>(string file, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        AtomicFile.Write(file, JsonSerializer.SerializeToUtf8Bytes(value, Json));
    }

    /// <summary>Also into a file: <c>dotnet test</c> shows a test's output only when it has ended, or not at all.</summary>
    private static void Log(string corpus, string line)
    {
        TestContext.Current.TestOutputHelper?.WriteLine("VoiceCalibration: " + line);
        File.AppendAllText(Path.Combine(corpus, Stack + ".log"), $"{DateTime.UtcNow:s}Z {line}\n");
    }
}
