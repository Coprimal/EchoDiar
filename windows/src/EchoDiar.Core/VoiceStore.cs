using System.Text.Json;
using System.Text.Json.Serialization;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Json;
using EchoDiar.Core.Model;

namespace EchoDiar.Core;

/// <summary>The name of a voice to remember is empty or a default label ("Me", "Speaker 2").</summary>
public sealed class VoiceNameException() : Exception("A remembered voice needs a person's name.");

/// <summary>
/// The file could not be read (or did not decode and could not be moved aside), so the store never writes it.
/// </summary>
public sealed class VoiceFileBlockedException()
    : Exception($"{VoiceStore.FileName} could not be read or moved aside; it is not written.");

/// <summary>
/// The one reader and writer of <c>voices.json</c>, the voices the user chose to remember (Swift <c>VoiceStore</c>, with
/// the same rules and format). It is beside <c>settings.json</c>, not in the conversations root, which other programs can
/// read through MCP. Calls are serialized and run off the caller's thread. The file is read lazily, once, on the first
/// call. A missing file reads as nobody. One that does not decode is moved to <c>voices.unreadable.json</c>, in place of
/// an older one, so that no voice is kept under a name <see cref="DeleteAllAsync"/> does not know. One that cannot be
/// read at all (I/O, permission, sharing violation, a directory in its place) is left where it is and never written; the
/// next call reads it again.
/// <para>Names and vectors are never logged.</para>
/// </summary>
/// <param name="root"><see cref="AppPaths.Root"/>.</param>
public sealed class VoiceStore(string root)
{
    internal const string FileName = "voices.json";
    /// <summary>Per person and embedder id.</summary>
    private const int MaxSamples = 3;

    /// <summary>A remembered person.</summary>
    public sealed record Person
    {
        [JsonPropertyName("id")] public required string Id { get; init; }
        [JsonPropertyName("name")] public required string Name { get; init; }
        /// <summary>The oldest first.</summary>
        [JsonPropertyName("samples")] public required IReadOnlyList<Sample> Samples { get; init; }

        /// <summary>The person as <see cref="VoiceMatching"/> takes it.</summary>
        [JsonIgnore]
        public VoiceMatching.Person Voice =>
            new(Id, Samples.Select(s => new VoiceMatching.Sample(s.Embedder, s.Vector)).ToList());
    }

    public sealed record Sample
    {
        [JsonPropertyName("embedder")] public required string Embedder { get; init; }
        [JsonPropertyName("vector")] public required float[] Vector { get; init; }

        [JsonPropertyName("createdAt"), JsonConverter(typeof(AppleDateConverter)), JsonRequired]
        public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    }

    /// <summary>Taken when a "Remember" starts and handed back to save it, seconds later: a delete in between wins.</summary>
    public sealed class Ticket
    {
        /// <param name="personId">Who had the name then: a rename may come before the save or the delete.</param>
        /// <param name="deletions">How many deletions there were.</param>
        internal Ticket(string name, string? personId, int deletions) =>
            (Name, PersonId, Deletions) = (name, personId, deletions);

        internal string Name { get; }
        internal string? PersonId { get; }
        internal int Deletions { get; }
    }

    private sealed record VoiceFile
    {
        [JsonPropertyName("people")] public required IReadOnlyList<Person> People { get; init; }
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path = Path.Combine(root, FileName);
    private readonly string _unreadablePath = Path.Combine(root, "voices.unreadable.json");
    private IReadOnlyList<Person> _people = [];
    private bool _loaded;
    private bool _blocked;
    /// <summary>Since the launch; null = everyone.</summary>
    private readonly List<(string Id, string Name)?> _deletions = [];

    // Read

    public Task<IReadOnlyList<Person>> PeopleAsync() => Run(() =>
    {
        Load();
        return _people;
    });

    /// <summary>
    /// Whether a file could not be read or did not decode (set aside): it may hold voices, so "Delete all" makes sense
    /// with nobody in the list.
    /// </summary>
    public Task<bool> HasUnreadableFileAsync() => Run(() =>
    {
        Load();
        return _blocked || File.Exists(_unreadablePath);
    });

    // Change

    /// <summary>
    /// Starts a "Remember" under <paramref name="name"/>. Throws <see cref="VoiceNameException"/>.
    /// </summary>
    public Task<Ticket> TicketAsync(string name) => Run(() =>
    {
        name = Checked(name);
        Load();
        return new Ticket(name, _people.FirstOrDefault(p => IsSameName(p.Name, name))?.Id, _deletions.Count);
    });

    /// <summary>
    /// Who else sounds like the sample, the most alike first: the people over the similarity limit, without the one the
    /// ticket is for.
    /// </summary>
    public Task<List<Person>> PeopleAlikeAsync(Sample sample, Ticket ticket) => Run(() =>
    {
        Load();
        var others = _people.ToList();
        if (TargetIndex(others, ticket) is >= 0 and var target) others.RemoveAt(target);
        return IdsAlike(sample, others).Select(id => others.First(p => p.Id == id)).ToList();
    });

    /// <summary>
    /// Adds the sample to the person who had the ticket's name (trimmed, any case), also when renamed since, else to
    /// whoever has it now, or to a new one.
    /// <para>
    /// The voices of the people <paramref name="movingFrom"/> (ids; null = none) move to that person: their samples over the
    /// similarity limit against <paramref name="sample"/> go along, and a person is removed when none is left. Nobody
    /// else is touched.
    /// </para>
    /// False = dropped: since the ticket, the user deleted one of these people, or everyone.
    /// </summary>
    public Task<bool> RememberAsync(Sample sample, Ticket ticket, IReadOnlySet<string>? movingFrom = null) => Run(() =>
    {
        movingFrom ??= new HashSet<string>();
        var isDropped = _deletions.Skip(ticket.Deletions).Any(deletion => deletion is not var (id, name)
            || id == ticket.PersonId || movingFrom.Contains(id) || IsSameName(name, ticket.Name));
        if (isDropped) return false;
        Change(people =>
        {
            List<Sample> added = [sample];
            for (var from = 0; from < people.Count; from++)
            {
                if (!movingFrom.Contains(people[from].Id)) continue;
                var samples = people[from].Samples.ToLookup(s => IsAlike(s, sample));
                people[from] = people[from] with { Samples = samples[false].ToList() };
                added.InsertRange(0, samples[true]);
            }
            var index = TargetIndex(people, ticket);
            if (index >= 0)
                people[index] = people[index] with { Samples = Newest(people[index].Samples.Concat(added)) };
            else
                people.Add(new Person { Id = NewId(), Name = ticket.Name, Samples = Newest(added) });
            people.RemoveAll(p => movingFrom.Contains(p.Id) && p.Samples.Count == 0);
        });
        return true;
    });

    /// <summary>
    /// Renames the person; whoever has that name already is merged into them. Throws <see cref="VoiceNameException"/>.
    /// </summary>
    public Task RenameAsync(string id, string name) => Run(() =>
    {
        name = Checked(name);
        Change(people =>
        {
            var index = people.FindIndex(p => p.Id == id);
            if (index < 0) return;
            bool IsMerged(Person person) => person.Id != id && IsSameName(person.Name, name);
            var samples = people[index].Samples.Concat(people.Where(IsMerged).SelectMany(p => p.Samples));
            people[index] = people[index] with { Name = name, Samples = Newest(samples) };
            people.RemoveAll(IsMerged);
        });
        return true;
    });

    public Task DeleteAsync(string id) => Run(() =>
    {
        // One left by a write that was cut off may hold this voice too.
        AtomicFile.DeleteTemporaries(_path);
        Load();
        var person = _people.FirstOrDefault(p => p.Id == id);
        Change(people => people.RemoveAll(p => p.Id == id));
        if (person is not null) _deletions.Add((person.Id, person.Name));
        return true;
    });

    /// <summary>
    /// Removes every file that can hold a voice, also one that could not be read. Throws when one is left.
    /// </summary>
    public Task DeleteAllAsync() => Run(() =>
    {
        _deletions.Add(null);
        // If a file cannot be removed, the next call shows what is left.
        _loaded = false;
        if (!Directory.Exists(root)) return true;
        // Each is tried, also after a failure.
        try { File.Delete(_path); }
        finally
        {
            try { AtomicFile.DeleteTemporaries(_path); }
            finally { File.Delete(_unreadablePath); }
        }
        return true;
    });

    // Rules

    /// <summary>The index of the person the ticket's voice belongs to; -1 = a new one.</summary>
    private static int TargetIndex(List<Person> people, Ticket ticket)
    {
        var index = people.FindIndex(p => p.Id == ticket.PersonId);
        return index >= 0 ? index : people.FindIndex(p => IsSameName(p.Name, ticket.Name));
    }

    /// <summary>The name, trimmed and in the composed form, as Swift compares strings whatever their form.</summary>
    private static string Checked(string name)
    {
        name = name.Trim().Normalize();
        return name.Length > 0 && !IsBuiltInLabel(name) ? name : throw new VoiceNameException();
    }

    /// <summary>
    /// True for the labels of <see cref="Transcript.DefaultName"/>, any case (Swift <c>CallNames.isBuiltInLabel</c>):
    /// "Me", "Speaker N".
    /// </summary>
    private static bool IsBuiltInLabel(string name)
    {
        if (IsSameName(name, RecordingSession.Channel.MicSpeaker)) return true;
        const string speaker = "speaker";
        if (!name.StartsWith(speaker, StringComparison.OrdinalIgnoreCase)) return false;
        var number = name[speaker.Length..].TrimStart(' ');
        return number.Length > 0 && number.All(char.IsDigit);
    }

    private static bool IsSameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsAlike(Sample old, Sample added) =>
        IdsAlike(added, [new Person { Id = "", Name = "", Samples = [old] }]).Count > 0;

    private static List<string> IdsAlike(Sample sample, List<Person> people) =>
        VoiceMatching.MatchLimits.Measured.TryGetValue(sample.Embedder, out var limits)
            ? VoiceMatching.PeopleAlike(sample.Vector, people.Select(p => p.Voice).ToList(), sample.Embedder, limits)
            : [];

    /// <summary>
    /// The newest <see cref="MaxSamples"/> of each embedder, the oldest first; of the same date, the later in the list is
    /// newer (LINQ's sort is stable).
    /// </summary>
    private static List<Sample> Newest(IEnumerable<Sample> samples) =>
        samples.OrderBy(s => s.CreatedAt).GroupBy(s => s.Embedder).SelectMany(g => g.TakeLast(MaxSamples))
            .OrderBy(s => s.CreatedAt).ToList();

    /// <summary>As Swift's <c>UUID().uuidString</c>.</summary>
    private static string NewId() => Guid.NewGuid().ToString("D").ToUpperInvariant();

    // Files

    private void Load()
    {
        if (_loaded && !_blocked) return;
        _loaded = true;
        _people = [];
        try
        {
            _people = SwiftJson.Read<VoiceFile>(_path).People;
            _blocked = false;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            _blocked = false;
        }
        catch (JsonException e)
        {
            // Only the type: the text of a decoding error can quote the file.
            try
            {
                File.Move(_path, _unreadablePath, overwrite: true);
                _blocked = false;
                AppLog.Error("voices",
                    $"{FileName} unreadable, moved to {Path.GetFileName(_unreadablePath)}: {e.GetType().Name}");
            }
            catch (Exception moveError)
            {
                Block($"unreadable ({e.GetType().Name}) and not moved aside ({AppLog.Describe(moveError)})");
            }
        }
        catch (Exception e)
        {
            Block($"could not be read ({AppLog.Describe(e)})");
        }
    }

    private void Block(string reason)
    {
        if (!_blocked) AppLog.Error("voices", $"{FileName} {reason}: it is not written");
        _blocked = true;
    }

    /// <summary>Applies <paramref name="edit"/> to a copy and keeps it once it is written.</summary>
    private void Change(Action<List<Person>> edit)
    {
        Load();
        if (_blocked) throw new VoiceFileBlockedException();
        var next = _people.ToList();
        edit(next);
        Directory.CreateDirectory(root);
        AtomicFile.Write(_path, SwiftJson.Serialize(new VoiceFile { People = next }), ownerOnly: true);
        _people = next;
    }

    private async Task<T> Run<T>(Func<T> work)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(work).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}
