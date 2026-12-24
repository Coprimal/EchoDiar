namespace EchoDiar.Core;

/// <summary>
/// The clip and match rules of remembered speakers, without a model: which parts of a recording stand for a speaker,
/// how their vectors become one, and which remembered person that is.
/// <para>
/// macOS has the same rules (<c>VoiceMatching.swift</c>), and both run the cases of
/// <c>tests/EchoDiar.Tests/Fixtures/voice-matching.json</c>. All arithmetic is in double.
/// </para>
/// </summary>
public static class VoiceMatching
{
    /// <summary>A stretch of the system channel, in seconds from the start of the recording.</summary>
    public readonly record struct Clip(double Start, double End)
    {
        public double Seconds => End - Start;
    }

    /// <param name="MinSeconds">Of one clip, as <paramref name="MaxSeconds"/>.</param>
    /// <param name="MinTotalSeconds">Of all clips of a speaker together.</param>
    public sealed record ClipLimits(int MaxClips, double MinSeconds, double MaxSeconds, double MinTotalSeconds)
    {
        public static readonly ClipLimits Standard =
            new(MaxClips: 16, MinSeconds: 2, MaxSeconds: 10, MinTotalSeconds: 60);
    }

    /// <summary>The limits of one embedder; a value equal to its limit passes.</summary>
    /// <param name="Margin">Over the second-best person.</param>
    public sealed record MatchLimits(double Similarity, double Margin, double Agreement)
    {
        /// <summary>
        /// By embedder id, measured with <c>scripts/voice-calibration.py</c>. An embedder without limits matches nobody.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, MatchLimits> Measured = new Dictionary<string, MatchLimits>
        {
            ["pyannote-community-1@df2625ac79a7ac6b65ad868fee6d80f320da4232#2"] =
                new(Similarity: 0.7936, Margin: 0.3402, Agreement: 0.7229),
            ["3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced@0743f301363dec56491a490f6d6cbc9d67f9a3bf#2"] =
                new(Similarity: 0.8257, Margin: 0.2561, Agreement: 0.7338),
        };
    }

    /// <summary>One speaker of a recording.</summary>
    /// <param name="Vector">Length 1.</param>
    /// <param name="Agreement">How alike the speaker's clips are, 1 at most.</param>
    public sealed record SpeakerVoice(float[] Vector, double Agreement)
    {
        /// <summary>Several people share the speaker's label: it is neither remembered nor matched.</summary>
        public bool IsSeveralVoices(MatchLimits limits) => Agreement < limits.Agreement;
    }

    public sealed record Sample(string Embedder, float[] Vector);

    /// <summary>A remembered person.</summary>
    /// <param name="Samples">All of them count: the caller keeps only the newest 3 per embedder id.</param>
    public sealed record Person(string Id, IReadOnlyList<Sample> Samples);

    /// <summary>
    /// The clips that stand for a speaker, sorted by start. Rules:
    /// <list type="bullet">
    /// <item>A segment is usable when it lasts at least <c>MinSeconds</c> and overlaps no segment of
    /// <paramref name="others"/>, the other system speakers (touching ends are no overlap). An overlapped segment is
    /// dropped whole.</item>
    /// <item>The recording is split into <c>MaxClips</c> equal slices. A segment belongs to the slice of its midpoint,
    /// <c>floor(midpoint * MaxClips / duration)</c>, limited to the first and last slice.</item>
    /// <item>The longest usable segment of each slice is taken, then the longest ones left, up to <c>MaxClips</c>. The
    /// longest ones alone could all be one dominant talker's, and hide that several people share the label. Segments
    /// are ranked by their whole length; ties go to the earlier start.</item>
    /// <item>A segment longer than <c>MaxSeconds</c> gives its middle <c>MaxSeconds</c>.</item>
    /// <item>Without a duration there are no clips.</item>
    /// </list>
    /// </summary>
    public static List<Clip> SelectClips(IReadOnlyList<Clip> segments, IReadOnlyList<Clip> others, double duration)
    {
        var limits = ClipLimits.Standard;
        if (!(duration > 0)) return [];
        var ranked = segments
            .Where(segment => segment.Seconds >= limits.MinSeconds
                && !others.Any(other => other.Start < segment.End && segment.Start < other.End))
            .OrderByDescending(segment => segment.Seconds)
            .ThenBy(segment => segment.Start);
        var usedSlices = new HashSet<double>();
        List<Clip> longestOfSlice = [], rest = [];
        foreach (var segment in ranked)
        {
            var position = Math.Floor((segment.Start + segment.End) / 2 * limits.MaxClips / duration);
            var slice = Math.Min(limits.MaxClips - 1, Math.Max(0, position));
            (usedSlices.Add(slice) ? longestOfSlice : rest).Add(segment);
        }
        return longestOfSlice.Concat(rest).Take(limits.MaxClips)
            .Select(segment =>
            {
                if (segment.Seconds <= limits.MaxSeconds) return segment;
                var middle = (segment.Start + segment.End) / 2;
                return new Clip(middle - limits.MaxSeconds / 2, middle + limits.MaxSeconds / 2);
            })
            .OrderBy(clip => clip.Start)
            .ToList();
    }

    /// <summary>
    /// False = too little speech: under <c>MinTotalSeconds</c> together. Ask again when the embedder has dropped clips.
    /// </summary>
    public static bool IsEnoughSpeech(IReadOnlyList<Clip> clips) =>
        clips.Sum(clip => clip.Seconds) >= ClipLimits.Standard.MinTotalSeconds;

    /// <summary>
    /// One voice from the vectors of a speaker's clips, all of the same embedder. Rules:
    /// <list type="bullet">
    /// <item>Each vector is normalized to length 1; a zero or non-finite one is skipped.</item>
    /// <item>The voice is their average, normalized again.</item>
    /// <item>The agreement is the lower of two numbers. One is the cosine between a clip and the sum of the <i>other</i>
    /// clips, averaged over all clips. The other shows two people who share the label about evenly, which the average
    /// hides: for every two clips, all clips are divided by which of the two they are more alike (a tie goes to the
    /// first). Of the divisions with at least two clips and a quarter of all clips on each side, it is the lowest
    /// cosine between the sums of the two sides. A cosine with a sum that has no direction is 0.</item>
    /// <item>Null when fewer than two vectors are left, as nothing can agree, or when they cancel each other
    /// out.</item>
    /// </list>
    /// </summary>
    public static SpeakerVoice? Combine(IReadOnlyList<float[]> clipVectors)
    {
        var clips = clipVectors.Select(Normalized).OfType<double[]>().ToList();
        if (clips.Count < 2 || Normalized(Sum(clips)) is not { } vector) return null;
        var agreement = clips.Select((clip, index) => Cosine(clip, Sum(clips.Where((_, i) => i != index)))).Average();
        for (var second = 0; second < clips.Count; second++)
        {
            for (var first = 0; first < second; first++)
            {
                var sides = clips.ToLookup(clip => Dot(clip, clips[first]) >= Dot(clip, clips[second]));
                var smaller = Math.Min(sides[true].Count(), sides[false].Count());
                if (smaller < 2 || smaller * 4 < clips.Count) continue;
                agreement = Math.Min(agreement, Cosine(Sum(sides[true]), Sum(sides[false])));
            }
        }
        return new SpeakerVoice(vector.Select(v => (float)v).ToArray(), agreement);
    }

    /// <summary>
    /// The id of the remembered person this speaker is, or null. Rules:
    /// <list type="bullet">
    /// <item>Only samples of the current <paramref name="embedder"/> id count, and a person is as alike as their best
    /// sample.</item>
    /// <item>The best person must reach the similarity limit, and beat the second-best person by the margin, also when
    /// that one is under the similarity limit. With one person who has such samples there is no margin.</item>
    /// <item>A speaker that is several voices matches nobody.</item>
    /// </list>
    /// Each speaker is judged on its own, so one person can be the match of several speakers. The caller leaves out
    /// speakers that already have a name.
    /// </summary>
    public static string? Match(SpeakerVoice voice, IReadOnlyList<Person> people, string embedder, MatchLimits limits)
    {
        var ranked = Ranking(voice.Vector, people, embedder);
        if (voice.IsSeveralVoices(limits) || ranked.Count == 0 || ranked[0].Similarity < limits.Similarity) return null;
        if (ranked.Count > 1 && ranked[0].Similarity - ranked[1].Similarity < limits.Margin) return null;
        return ranked[0].Id;
    }

    /// <summary>
    /// The ids of the people at or over the similarity limit, the most alike first (ties: the order of
    /// <paramref name="people"/>).
    /// </summary>
    public static List<string> PeopleAlike(
        float[] vector, IReadOnlyList<Person> people, string embedder, MatchLimits limits) =>
        Ranking(vector, people, embedder).Where(p => p.Similarity >= limits.Similarity).Select(p => p.Id).ToList();

    /// <summary>Everyone with a sample of this embedder, the most alike first (LINQ's sort is stable).</summary>
    private static List<(string Id, double Similarity)> Ranking(
        float[] vector, IReadOnlyList<Person> people, string embedder) =>
        people
            .Select(person => (person.Id, Samples: person.Samples.Where(s => s.Embedder == embedder).ToList()))
            .Where(p => p.Samples.Count > 0)
            .Select(p => (p.Id, Similarity: p.Samples.Max(s => Similarity(vector, s.Vector))))
            .OrderByDescending(p => p.Similarity)
            .ToList();

    /// <summary>The cosine of two vectors; 0 when they cannot be compared (another size, zero or non-finite).</summary>
    private static double Similarity(float[] a, float[] b) =>
        a.Length == b.Length ? Cosine(a.Select(v => (double)v).ToArray(), b.Select(v => (double)v).ToArray()) : 0;

    private static double Cosine(double[] a, double[] b) =>
        Normalized(a) is { } first && Normalized(b) is { } second ? Dot(first, second) : 0;

    private static double[]? Normalized(float[] vector) => Normalized(vector.Select(v => (double)v).ToArray());

    /// <summary>Null for a zero or non-finite vector, which has no direction.</summary>
    private static double[]? Normalized(double[] vector)
    {
        var length = Math.Sqrt(Dot(vector, vector));
        return length > 0 && double.IsFinite(length) ? vector.Select(v => v / length).ToArray() : null;
    }

    private static double Dot(double[] a, double[] b) => a.Zip(b, (x, y) => x * y).Sum();

    private static double[] Sum(IEnumerable<double[]> vectors) =>
        vectors.Aggregate((a, b) => a.Zip(b, (x, y) => x + y).ToArray());
}
