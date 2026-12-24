using EchoDiar.Core;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Model;
using EchoDiar.Platform.Audio;
using EchoDiar.Transcribe;

namespace EchoDiar.App.ViewModels;

/// <summary>A person whose voice is remembered, as Settings lists them: no voice data.</summary>
public sealed record RememberedPerson(string Id, string Name);

/// <summary>What Settings shows of <see cref="VoiceStore"/> (macOS <c>AppModel.RememberedVoices</c>).</summary>
/// <param name="People">In the order they were remembered.</param>
/// <param name="HasUnreadableFile">A voices file could not be read; it may hold voices (<see cref="VoiceStore.HasUnreadableFileAsync"/>).</param>
public sealed record RememberedVoices(IReadOnlyList<RememberedPerson> People, bool HasUnreadableFile);

/// <summary>Whose "Remember this voice" it is: <paramref name="Speaker"/> is the speaker's id in the transcript.</summary>
public readonly record struct VoiceKey(Guid ConversationId, string Speaker);

/// <summary>
/// A "Remember this voice" that is not done (macOS <c>AppModel.VoiceAttempt</c>): being saved while it has neither a
/// question nor a failure. Saved and dropped ones are removed. Never changed: each step is a new instance, which also
/// tells an attempt from a later one of the same speaker. No record, so that printing it never shows a name.
/// </summary>
public sealed class VoiceAttempt(
    string name, CancellationTokenSource cancel, PendingVoice? question = null, string? failure = null)
{
    public string Name { get; } = name;

    /// <summary>The voice is like that of another remembered person: waits for <see cref="AppViewModel.AnswerVoiceQuestion"/>.</summary>
    public PendingVoice? Question { get; } = question;

    /// <summary>The whole sentence to show.</summary>
    public string? Failure { get; } = failure;

    internal CancellationTokenSource Cancel { get; } = cancel;
}

/// <summary>
/// Remembered voices (macOS AppModel+Voices.swift): <see cref="VoiceStore"/> keeps them in <c>voices.json</c> beside
/// <c>settings.json</c>, and the pipeline computes them. <see cref="RememberedVoices"/> is read again after every change,
/// so what Settings lists is what the file holds. Names never reach the log.
/// </summary>
public sealed partial class AppViewModel
{
    private RememberedVoices _rememberedVoices = new([], false);
    private IReadOnlyDictionary<VoiceKey, VoiceAttempt> _voiceAttempts = new Dictionary<VoiceKey, VoiceAttempt>();
    /// <summary>The attempts still running, also dropped ones: they may hold the conversation's audio open.</summary>
    private readonly List<(Guid ConversationId, Task Work)> _voiceWork = [];

    /// <summary>The people whose voice is remembered.</summary>
    public RememberedVoices RememberedVoices
    {
        get => _rememberedVoices;
        private set => SetProperty(ref _rememberedVoices, value);
    }

    /// <summary>The running, waiting or failed "Remember this voice" of each conversation's speakers; in memory only.</summary>
    public IReadOnlyDictionary<VoiceKey, VoiceAttempt> VoiceAttempts
    {
        get => _voiceAttempts;
        private set => SetProperty(ref _voiceAttempts, value);
    }

    /// <summary>Reads the voices off the UI thread.</summary>
    public async Task LoadRememberedVoicesAsync()
    {
        var people = await _services.Voices.PeopleAsync();
        var hasUnreadableFile = await _services.Voices.HasUnreadableFileAsync();
        if (!_closing) RememberedVoices = new([.. people.Select(p => new RememberedPerson(p.Id, p.Name))], hasUnreadableFile);
    }

    // Remember

    /// <summary>
    /// Whether a voice can be remembered under <paramref name="name"/>: not blank, nor a default label ("Me", "Speaker 2"),
    /// in English, as the store refuses them (<see cref="VoiceNameException"/>), or in the app's language.
    /// </summary>
    public static bool CanRememberVoice(string name)
    {
        static string Letters(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c) && !char.IsNumber(c)));
        string[] labels = name.Any(char.IsNumber)
            ? [Transcript.DefaultName(Transcript.Speaker.System(1)), Loc.Format("Speaker %lld", 1)]
            : [Transcript.DefaultName(Transcript.Speaker.Me), Loc.T("Me")];
        // Not ordinal: a decomposed spelling is the same label.
        return !string.IsNullOrWhiteSpace(name)
            && !labels.Any(l => string.Equals(Letters(l), Letters(name), StringComparison.InvariantCultureIgnoreCase));
    }

    /// <summary>
    /// Saves the voice of <paramref name="speaker"/> under <paramref name="name"/> in the background, in place of an
    /// earlier attempt for them. <paramref name="segments"/>: all of the transcript's, as shown at the click.
    /// </summary>
    public void RememberVoice(
        string speaker, Conversation conversation, IReadOnlyList<Transcript.Segment> segments, string name)
    {
        var folder = conversation.Folder;
        _ = RunVoiceAttemptAsync(new VoiceKey(conversation.Id, speaker), name, async cancellationToken =>
        {
            // Not passed on as null: the microphone could then count as the system channel.
            if (ReadSession(folder) is not { } session) return new(RememberVoiceOutcome.Failed);
            // As in SubmitTranscription.
            var systemFileName = session.AudioFileName == AudioCompressor.MicFileName ? AudioCompressor.SystemFileName : null;
            return await _services.Pipeline.RememberVoiceAsync(folder, systemFileName, speaker, segments, name, cancellationToken);
        });
    }

    /// <summary>The answer to "Is this the same person?"; the next step can be the same question about somebody else.</summary>
    public void AnswerVoiceQuestion(VoiceKey key, bool samePerson)
    {
        if (VoiceAttempts.GetValueOrDefault(key) is not { Question: { } pending } attempt) return;
        _ = RunVoiceAttemptAsync(key, attempt.Name, cancellationToken =>
            _services.Pipeline.RememberVoiceAsync(pending, samePerson, cancellationToken));
    }

    /// <summary>Forgets the attempt and cancels it: the speaker got another name, or the user dismissed its failure.</summary>
    public void DropVoiceAttempt(VoiceKey key)
    {
        if (!VoiceAttempts.TryGetValue(key, out var attempt)) return;
        _ = attempt.Cancel.CancelAsync();
        VoiceAttempts = Without(VoiceAttempts, key);
    }

    /// <summary>Drops the attempts of deleted conversations: a voice is not saved after its source is gone.</summary>
    private void DropDeletedVoiceAttempts()
    {
        // Each drop replaces the dictionary, so this one can be read meanwhile.
        foreach (var key in VoiceAttempts.Keys)
        {
            if (Conversations.All(c => c.Id != key.ConversationId)) DropVoiceAttempt(key);
        }
    }

    private bool IsSavingVoice(Guid conversationId) => _voiceWork.Any(w => w.ConversationId == conversationId);

    /// <summary>
    /// Cancels what still reads the conversation's audio for a voice and waits until it let go of the file, which Windows
    /// refuses to move while it is open. The attempt fails with the audio missing, unless it was already done.
    /// </summary>
    private async Task StopSavingVoicesAsync(Guid conversationId)
    {
        // Again for one started meanwhile: the conversation stays on screen during the wait.
        while (_voiceWork.Where(w => w.ConversationId == conversationId && !w.Work.IsCompleted).Select(w => w.Work).ToList()
            is { Count: > 0 } running)
        {
            foreach (var (key, attempt) in VoiceAttempts)
            {
                if (key.ConversationId == conversationId && attempt is { Question: null, Failure: null })
                    _ = attempt.Cancel.CancelAsync();
            }
            await Task.WhenAll(running)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    /// <summary><paramref name="body"/> runs off the UI thread and throws only when cancelled.</summary>
    private async Task RunVoiceAttemptAsync(
        VoiceKey key, string name, Func<CancellationToken, Task<RememberVoiceResult>> body)
    {
        if (VoiceAttempts.GetValueOrDefault(key) is { } earlier) _ = earlier.Cancel.CancelAsync();
        var cancel = new CancellationTokenSource();
        var attempt = new VoiceAttempt(name, cancel);
        VoiceAttempts = With(VoiceAttempts, key, attempt);
        var work = Task.Run(() => body(cancel.Token));
        _voiceWork.Add((key.ConversationId, work));
        RememberVoiceResult result;
        try
        {
            result = await work;
        }
        catch (OperationCanceledException)
        {
            // Shown only when it is still listed: StopSavingVoicesAsync, not a drop or a later attempt.
            result = new(RememberVoiceOutcome.AudioMissing);
        }
        finally
        {
            _voiceWork.Remove((key.ConversationId, work));
        }
        if (result.Outcome == RememberVoiceOutcome.Saved) await LoadRememberedVoicesAsync();
        // Dropped, or replaced by a later attempt.
        if (_closing || !ReferenceEquals(VoiceAttempts.GetValueOrDefault(key), attempt)) return;
        VoiceAttempts = result.Outcome switch
        {
            RememberVoiceOutcome.Saved or RememberVoiceOutcome.Dropped => Without(VoiceAttempts, key),
            RememberVoiceOutcome.SoundsLike => With(VoiceAttempts, key, new VoiceAttempt(name, cancel, question: result.Pending)),
            _ => With(VoiceAttempts, key, new VoiceAttempt(name, cancel, failure: VoiceFailure(result.Outcome, name))),
        };
    }

    private static string VoiceFailure(RememberVoiceOutcome outcome, string name) => outcome switch
    {
        RememberVoiceOutcome.AudioMissing =>
            Loc.Format("Could not remember the voice of %@: the audio is missing.", name),
        RememberVoiceOutcome.ModelMissing =>
            Loc.Format("Could not remember the voice of %@: the speaker model is not installed.", name),
        RememberVoiceOutcome.TooLittleSpeech =>
            Loc.Format("Could not remember the voice of %@: there is too little clear speech (about a minute is needed).", name),
        RememberVoiceOutcome.SeveralVoices =>
            Loc.Format("Could not remember the voice of %@: several people seem to share this speaker.", name),
        _ => Loc.Format("Could not remember the voice of %@: something went wrong.", name),
    };

    // Settings

    /// <summary>
    /// Another remembered person with the name (trimmed, any case), whose voice a rename of <paramref name="id"/> to it
    /// joins.
    /// </summary>
    public RememberedPerson? OtherRememberedPerson(string name, string id) => RememberedVoices.People.FirstOrDefault(p =>
        p.Id != id && string.Equals(p.Name, name.Trim(), StringComparison.InvariantCultureIgnoreCase));

    /// <summary>Returns why it failed, null when done; so do the deletions below.</summary>
    public Task<string?> RenameRememberedVoiceAsync(string id, string name) => ChangeVoicesAsync(
        "rename a voice", voices => voices.RenameAsync(id, name),
        reason => Loc.Format("The voice could not be renamed: %@", reason));

    public async Task<string?> DeleteRememberedVoiceAsync(string id)
    {
        var failure = await ChangeVoicesAsync("delete a voice", voices => voices.DeleteAsync(id),
            reason => Loc.Format("The voice could not be deleted: %@", reason));
        if (failure is null) SettleVoiceQuestions(personId => personId == id);
        return failure;
    }

    public async Task<string?> DeleteAllRememberedVoicesAsync()
    {
        var failure = await ChangeVoicesAsync("delete all voices", voices => voices.DeleteAllAsync(),
            reason => Loc.Format("The voices could not be deleted: %@", reason));
        if (failure is null) SettleVoiceQuestions(_ => true);
        return failure;
    }

    private async Task<string?> ChangeVoicesAsync(string action, Func<VoiceStore, Task> change, Func<string, string> failure)
    {
        string? message = null;
        try
        {
            await change(_services.Voices);
        }
        catch (Exception e)
        {
            // The type only.
            AppLog.Error("voices", $"could not {action}: {e.GetType().Name}");
            message = failure(e.Message);
        }
        // Also after a failure: a voice that is still in the file stays in the list.
        await LoadRememberedVoicesAsync();
        return message;
    }

    /// <summary>
    /// Answers the open questions about people just deleted: nobody is left to be the same person. The store drops the new
    /// voice when its own person, or everyone, was deleted.
    /// </summary>
    private void SettleVoiceQuestions(Func<string, bool> isDeleted)
    {
        if (_closing) return;
        // Each answer replaces the dictionary, so this one can be read meanwhile.
        foreach (var (key, attempt) in VoiceAttempts)
        {
            if (attempt.Question is { } pending && isDeleted(pending.PersonId)) AnswerVoiceQuestion(key, samePerson: false);
        }
    }
}
