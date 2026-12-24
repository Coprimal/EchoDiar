using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using EchoDiar.Core;
using EchoDiar.Core.Model;
using EchoDiar.Core.Models;
using EchoDiar.Core.Settings;

namespace EchoDiar.AI;

public enum AIUpdateKind { Status, Text }

/// <summary>
/// One update of an <see cref="AIService"/> job (Swift <c>AIService.Update</c>): <see cref="AIUpdateKind.Status"/> is
/// what a long job is doing ("Reading part 2 of 5…"), before the answer starts; <see cref="AIUpdateKind.Text"/> is the
/// next piece of the answer.
/// </summary>
public readonly record struct AIUpdate(AIUpdateKind Kind, string Value)
{
    public static AIUpdate Status(string status) => new(AIUpdateKind.Status, status);
    public static AIUpdate Text(string text) => new(AIUpdateKind.Text, text);
}

/// <summary>
/// Summaries and questions about one conversation (Swift <c>AIService</c>). Each job streams its answer, saves it in
/// the conversation folder when it completes (a new summary version + <c>hasSummary</c>, or two more <c>chat.json</c>
/// messages) and saves nothing when cancelled (the caller's token, or leaving the enumeration early) or failed.
/// <see cref="Stop()"/> ends every job early, <see cref="Stop(Guid)"/> the one with that id (each entry point's
/// <c>jobId</c>; a new one when null), and saves the answer streamed until then (a summary marked stopped); nothing
/// when no text was streamed yet. <see cref="CancelAsync"/> ends a job saving nothing, even after a stop, and waits for
/// it. A title job names an archived chat and saves nothing. A catch-up appends to the recording's
/// <c>catchups.json</c> and never runs on an in-app model. In-app models (<see cref="ILocalLLMProvider"/>) run the
/// whole job inside <see cref="ModelLoadGate"/> (owner LLM), loaded once and unloaded before the gate is released;
/// except the questions of <see cref="Ask"/> on a model that <see cref="ILocalLLMProvider.KeepsWarm"/>, which a
/// <see cref="WarmModel"/> keeps loaded (holding the gate) between the questions of one conversation.
/// </summary>
/// <remarks>
/// The Swift actor's only isolated members are the <c>chat.json</c> and <c>catchups.json</c> appends; here a lock
/// serializes each, so two jobs finishing together cannot drop each other's entries. The running jobs (Swift <c>Jobs</c>, two mutexes) are a list
/// under a second lock that <see cref="Stop"/> snapshots. Each job runs on the thread pool and passes its updates
/// through a channel; leaving the enumeration cancels the job and waits for it, so nothing is written after that.
/// </remarks>
public sealed class AIService(ModelLoadGate gate)
{
    internal const string WaitingStatus = "Waiting for live captions or transcription to finish…";
    internal const string LoadingStatus = "Loading the model…";

    /// <summary>Where the answers of a job come from: a provider's stream, or an in-app model loaded for the whole job.</summary>
    private sealed record Backend(ILLMProvider? Remote, ILocalLLMGenerator? Local);

    /// <summary>The text streamed by a job until it was cancelled; empty for a step that streams nothing (map and merge).</summary>
    private sealed class Interrupted(string text) : Exception
    {
        public string Text { get; } = text;
    }

    /// <summary>
    /// A running job: its id, its cancellation, whether <see cref="Stop()"/> ended it (never once
    /// <see cref="CancelAsync"/> did), and its end.
    /// </summary>
    private sealed class Job(Guid id, CancellationTokenSource cancel)
    {
        private volatile bool _stopped;
        private volatile bool _cancelled;
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Guid Id { get; } = id;
        public CancellationToken Token { get; } = cancel.Token;
        public bool IsStopped => _stopped && !_cancelled;

        /// <summary>Completes once the job has ended, after its file writes.</summary>
        public Task Ended => _ended.Task;

        public void Stop()
        {
            _stopped = true;
            CancelToken();
        }

        /// <summary>Ends the job saving nothing, also after <see cref="Stop()"/>.</summary>
        public void Cancel()
        {
            _cancelled = true;
            CancelToken();
        }

        public void End() => _ended.TrySetResult();

        private void CancelToken()
        {
            try
            {
                cancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The job ended meanwhile.
            }
        }
    }

    private delegate Task Work(Backend backend, Action<AIUpdate> yield, Job job);

    private readonly Lock _jobsLock = new();
    private readonly List<Job> _jobs = [];
    private readonly Lock _chatLock = new();
    private readonly Lock _catchUpLock = new();
    private readonly Lock _vocabularyLock = new();
    /// <summary>The in-app chat model kept loaded between the questions of one conversation.</summary>
    private readonly WarmModels _warm = new(gate);
    /// <summary>The custom vocabulary whose spelling line ends the system message of every summary, question and catch-up.</summary>
    private Vocabulary _vocabulary = new([]);

    /// <summary>
    /// The custom vocabulary terms (the setting, cleaned by <see cref="Vocabulary"/>; null = none); jobs started afterwards
    /// spell them (Swift <c>setSpellingTerms</c>).
    /// </summary>
    public void SetSpellingTerms(IEnumerable<string>? terms)
    {
        var vocabulary = new Vocabulary(terms ?? []);
        lock (_vocabularyLock) _vocabulary = vocabulary;
    }

    /// <summary>
    /// How long a chat model kept warm between questions stays loaded without a question (the "free unused models after"
    /// setting); questions that load one afterwards use it.
    /// </summary>
    public void SetModelIdleMinutes(int minutes) => _warm.Idle = TimeSpan.FromMinutes(minutes);

    /// <summary>
    /// Unloads the chat model kept warm between questions, once no question uses it: only the one of
    /// <paramref name="conversation"/> when given (it is deleted), else any (app quit, a model deleted). Completes once
    /// the model is unloaded.
    /// </summary>
    public Task ReleaseWarmModelAsync(Guid? conversation = null) => _warm.QuitAsync(conversation);

    /// <summary>The vocabulary a job starts with.</summary>
    private Vocabulary SpellingVocabulary()
    {
        lock (_vocabularyLock) return _vocabulary;
    }

    /// <summary>Ends every running job, saving what each has streamed; their enumerations then finish without an error.</summary>
    public void Stop()
    {
        Job[] running;
        lock (_jobsLock) running = [.. _jobs];
        foreach (var job in running) job.Stop();
    }

    /// <summary>
    /// Ends the running job <paramref name="jobId"/> as <see cref="Stop()"/> does, leaving the others running; nothing
    /// when no such job is running.
    /// </summary>
    public void Stop(Guid jobId)
    {
        Job[] running;
        lock (_jobsLock) running = [.. _jobs.Where(job => job.Id == jobId)];
        foreach (var job in running) job.Stop();
    }

    /// <summary>
    /// Cancels the running job <paramref name="jobId"/> without saving anything, also after <see cref="Stop(Guid)"/>, and
    /// returns once it has ended (a write it had already started is then done); at once when it is not running.
    /// </summary>
    public async Task CancelAsync(Guid jobId)
    {
        Job? job;
        lock (_jobsLock)
        {
            job = _jobs.Find(j => j.Id == jobId);
            // Out of the running jobs too, so a Stop meanwhile cannot reach it.
            if (job is not null) _jobs.Remove(job);
        }
        if (job is null) return;
        job.Cancel();
        await job.Ended;
    }

    /// <summary>
    /// Streams a new summary: one pass when the transcript fits, else map over the chunks and reduce the notes until one
    /// group is left; only the last reduce is streamed. <paramref name="language"/> is the summary-language setting;
    /// <paramref name="length"/> applies to the single pass and the last reduce. <paramref name="template"/> gives the
    /// summary's structure (null = General); its id is saved with the summary, as is <paramref name="providerID"/>. The
    /// conversation's <c>notes.md</c>, cut to fit (<see cref="TranscriptChunker.CappedUserNotes"/>), goes with the single
    /// pass and every reduce. <paramref name="systemPrompt"/>, the user's custom summary prompt (null = built-in), is
    /// the whole system message of the single pass and the last reduce (no spelling line); the summary is then saved
    /// with <see cref="SummaryTemplate.CustomPromptID"/>.
    /// </summary>
    public IAsyncEnumerable<AIUpdate> Summarize(
        Conversation conversation, Transcript transcript, ILLMProvider provider, string providerID, string model,
        string language, CancellationToken cancellationToken = default, Guid? jobId = null,
        AnswerLength length = AnswerLength.Full, SummaryTemplate? template = null, string? systemPrompt = null)
    {
        var vocabulary = SpellingVocabulary();
        return RunAsync(jobId, provider, model, async (backend, yield, job) =>
        {
            string summary;
            var cut = false;
            var userNotes = Conversation.ReadNotes(conversation.Folder);
            try
            {
                summary = await SummaryAsync(
                    conversation, transcript, provider, backend, model, language, length, vocabulary, template, userNotes,
                    systemPrompt, yield, job.Token);
            }
            catch (Interrupted interrupted) when (job.IsStopped && interrupted.Text.Length > 0)
            {
                (summary, cut) = (interrupted.Text, true);
            }
            if (job.Token.IsCancellationRequested && !job.IsStopped) throw new OperationCanceledException(job.Token);
            conversation.WriteSummary(
                summary, providerID, model, cut,
                systemPrompt is null ? (template ?? SummaryTemplate.General).Id : SummaryTemplate.CustomPromptID);
        }, cancellationToken);
    }

    /// <summary>
    /// Streams the answer to <paramref name="question"/>, sent with the transcript (or its BM25 excerpts on small
    /// contexts), the saved <paramref name="summary"/> and the last <paramref name="historyLimit"/> messages of
    /// <paramref name="history"/> (0 or less = all of them); then appends the question and the answer to
    /// <c>chat.json</c>. <paramref name="providerID"/> is saved with the answer. <paramref name="language"/> is the
    /// response-language setting (<c>"auto"</c> = the question's language; with <paramref name="followsTranscript"/>,
    /// for a chip, the transcript's, as for a summary); <paramref name="length"/>, how long the answer is.
    /// <paramref name="systemPrompt"/>, the user's custom chat prompt (null = built-in), is the whole system message
    /// (no spelling line).
    /// </summary>
    public IAsyncEnumerable<AIUpdate> Ask(
        string question, Conversation conversation, Transcript transcript, string? summary,
        IReadOnlyList<ChatLog.Message> history, int historyLimit, ILLMProvider provider, string providerID, string model,
        string language, CancellationToken cancellationToken = default, Guid? jobId = null,
        AnswerLength length = AnswerLength.Full, bool followsTranscript = false, string? systemPrompt = null)
    {
        var asked = DateTimeOffset.UtcNow;
        var vocabulary = SpellingVocabulary();
        return RunAsync(jobId, provider, model, async (backend, yield, job) =>
        {
            var turns = Turns(history, historyLimit);
            var answerLanguage = followsTranscript
                ? OutputLanguage.Resolve(language, transcript)
                : OutputLanguage.Answer(language);
            var context = await provider.ContextWindowAsync(model, job.Token);
            var excerpts = TranscriptChunker.QuestionExcerpts(
                conversation, transcript, question, summary, PlanningContext(context, vocabulary), turns, answerLanguage,
                length, systemPrompt);
            var messages = Spelled(PromptBuilder.QuestionMessages(
                conversation, transcript, excerpts, summary, question, turns, answerLanguage, length, systemPrompt),
                vocabulary, systemPrompt);
            var answer = await StoppableAnswerAsync(messages, backend, model, context, yield, job);
            AppendChat(conversation.Folder, [
                new ChatLog.Message { Role = ChatRole.User, Text = question, Timestamp = asked },
                new ChatLog.Message
                {
                    Role = ChatRole.Assistant, Text = answer, Provider = providerID, Model = model,
                    Timestamp = DateTimeOffset.UtcNow,
                },
            ]);
        }, cancellationToken, new WarmModel.ConversationModel(conversation.Id, providerID, model));
    }

    /// <summary>
    /// Streams the answer to a question across the library, sent with the numbered <paramref name="sources"/> and the
    /// last <paramref name="historyLimit"/> messages of <paramref name="history"/> (0 or less = all of them); then
    /// appends the question and the answer, with its <paramref name="references"/>, to <paramref name="folder"/>'s
    /// <c>chat.json</c>. <paramref name="providerID"/>, <paramref name="language"/>, <paramref name="length"/> and
    /// <paramref name="systemPrompt"/> as in <see cref="Ask"/>. The
    /// caller builds the sources and their references from the library index (Swift <c>librarySources</c>).
    /// </summary>
    public IAsyncEnumerable<AIUpdate> AskLibrary(
        string question, IReadOnlyList<PromptBuilder.LibrarySource> sources, IReadOnlyList<ChatLog.Reference> references,
        IReadOnlyList<ChatLog.Message> history, int historyLimit, ILLMProvider provider, string providerID, string model,
        string language, string folder, CancellationToken cancellationToken = default, Guid? jobId = null,
        AnswerLength length = AnswerLength.Full, string? systemPrompt = null)
    {
        var asked = DateTimeOffset.UtcNow;
        var vocabulary = SpellingVocabulary();
        return RunAsync(jobId, provider, model, async (backend, yield, job) =>
        {
            var messages = Spelled(PromptBuilder.LibraryQuestionMessages(
                question, sources, Turns(history, historyLimit), OutputLanguage.Answer(language), length, systemPrompt),
                vocabulary, systemPrompt);
            var context = await provider.ContextWindowAsync(model, job.Token);
            var answer = await StoppableAnswerAsync(messages, backend, model, context, yield, job);
            // The global chat's folder does not exist before its first question.
            Directory.CreateDirectory(folder);
            AppendChat(folder, [
                new ChatLog.Message { Role = ChatRole.User, Text = question, Timestamp = asked },
                new ChatLog.Message
                {
                    Role = ChatRole.Assistant, Text = answer, Provider = providerID, Model = model,
                    Timestamp = DateTimeOffset.UtcNow, References = [.. references],
                },
            ]);
        }, cancellationToken);
    }

    /// <summary>
    /// Streams a catch-up while recording: <paramref name="messages"/> (<see cref="PromptBuilder.CatchUpMessages"/> of
    /// <paramref name="plan"/>), then appends a <see cref="CatchUp"/> covering <paramref name="plan"/> to
    /// <paramref name="folder"/>'s <c>catchups.json</c>, also when stopped with some text (<c>Stopped</c>).
    /// <paramref name="providerID"/> is saved with it and <paramref name="elapsed"/> (seconds of recording when it was
    /// asked for) too. Fails at once with an in-app model (<see cref="ILocalLLMProvider"/>), before entering the job: the
    /// live transcriber holds the model gate for the whole recording. Named with <c>Async</c> because a
    /// <c>CatchUp</c> member would hide the <see cref="CatchUp"/> type here. <paramref name="spellingLine"/> false
    /// sends <paramref name="messages"/> as they are (their system message is the user's custom prompt).
    /// </summary>
    public IAsyncEnumerable<AIUpdate> CatchUpAsync(
        CatchUpPlan plan, IReadOnlyList<LLMMessage> messages, ILLMProvider provider, string providerID, string model,
        double elapsed, string folder, CancellationToken cancellationToken = default, Guid? jobId = null,
        bool spellingLine = true)
    {
        if (provider is ILocalLLMProvider) return Failing(LLMException.Provider("A catch-up needs a provider outside the app."));
        var asked = DateTimeOffset.UtcNow;
        if (spellingLine) messages = PromptBuilder.WithSpellingLine(messages, SpellingVocabulary());
        return RunAsync(jobId, provider, model, async (backend, yield, job) =>
        {
            var context = await provider.ContextWindowAsync(model, job.Token);
            string text;
            var cut = false;
            try
            {
                text = await AnswerAsync(messages, backend, model, context, yield, job.Token);
            }
            catch (Interrupted interrupted) when (job.IsStopped && interrupted.Text.Length > 0)
            {
                (text, cut) = (interrupted.Text, true);
            }
            if (job.Token.IsCancellationRequested && !job.IsStopped) throw new OperationCanceledException(job.Token);
            // Saved under the job's id, so the card shown while it streams keeps its state once saved (as on macOS).
            AppendCatchUp(folder, new CatchUp
            {
                Id = job.Id, CreatedAt = asked, Elapsed = elapsed, ThroughLineID = plan.ThroughLineID, ThroughTime = plan.ThroughTime,
                FullPass = plan.FullPass && !plan.Omitted, Text = text, Provider = providerID, Model = model, Stopped = cut,
            });
        }, cancellationToken);
    }

    /// <summary>
    /// Streams the answer to a question asked while recording: <paramref name="messages"/>
    /// (<see cref="PromptBuilder.LiveQuestionMessages"/>), then appends <paramref name="question"/> and the answer, both
    /// marked <c>Live</c>, to <paramref name="folder"/>'s <c>chat.json</c>, also when stopped with some text.
    /// <paramref name="providerID"/> is saved with the answer. Fails at once with an in-app model
    /// (<see cref="ILocalLLMProvider"/>), as <see cref="CatchUpAsync"/> does. <paramref name="spellingLine"/> as in
    /// <see cref="CatchUpAsync"/>.
    /// </summary>
    public IAsyncEnumerable<AIUpdate> AskLiveAsync(
        string question, IReadOnlyList<LLMMessage> messages, ILLMProvider provider, string providerID, string model,
        string folder, CancellationToken cancellationToken = default, Guid? jobId = null, bool spellingLine = true)
    {
        if (provider is ILocalLLMProvider) return Failing(LLMException.Provider("A catch-up needs a provider outside the app."));
        var asked = DateTimeOffset.UtcNow;
        if (spellingLine) messages = PromptBuilder.WithSpellingLine(messages, SpellingVocabulary());
        return RunAsync(jobId, provider, model, async (backend, yield, job) =>
        {
            var context = await provider.ContextWindowAsync(model, job.Token);
            var answer = await StoppableAnswerAsync(messages, backend, model, context, yield, job);
            AppendChat(folder, [
                new ChatLog.Message { Role = ChatRole.User, Text = question, Timestamp = asked, Live = true },
                new ChatLog.Message
                {
                    Role = ChatRole.Assistant, Text = answer, Provider = providerID, Model = model,
                    Timestamp = DateTimeOffset.UtcNow, Live = true,
                },
            ]);
        }, cancellationToken);
    }

    /// <summary>An enumeration that throws <paramref name="error"/> on its first read.</summary>
    private static async IAsyncEnumerable<AIUpdate> Failing(Exception error)
    {
        await Task.CompletedTask;
        ExceptionDispatchInfo.Throw(error);
        yield break;
    }

    /// <summary>
    /// A short title for <paramref name="chat"/>, from its questions: one text update with the whole cleaned title (none
    /// when the model gave nothing usable), no text streamed before it; an in-app model's job sends its status lines
    /// first.
    /// </summary>
    public IAsyncEnumerable<AIUpdate> Title(
        IReadOnlyList<ChatLog.Message> chat, ILLMProvider provider, string model,
        CancellationToken cancellationToken = default, Guid? jobId = null) =>
        RunAsync(jobId, provider, model, async (backend, yield, job) =>
        {
            var context = await provider.ContextWindowAsync(model, job.Token);
            var answer = await AnswerAsync(PromptBuilder.TitleMessages(chat), backend, model, context, null, job.Token);
            var title = TitleLine(answer);
            if (title.Length > 0) yield(AIUpdate.Text(title));
        }, cancellationToken);

    /// <summary>
    /// A short title for a conversation, from its <paramref name="summary"/>, in the summary-language setting
    /// <paramref name="language"/> (<c>"auto"</c> = the summary's language): one text update with the whole cleaned title
    /// (none when the model gave nothing usable), no text streamed before it.
    /// </summary>
    public IAsyncEnumerable<AIUpdate> ConversationTitle(
        string summary, ILLMProvider provider, string model, string language,
        CancellationToken cancellationToken = default, Guid? jobId = null) =>
        RunAsync(jobId, provider, model, async (backend, yield, job) =>
        {
            var context = await provider.ContextWindowAsync(model, job.Token);
            var answer = await AnswerAsync(
                PromptBuilder.ConversationTitleMessages(summary, OutputLanguage.Answer(language)), backend, model, context,
                null, job.Token);
            var title = TitleLine(answer);
            if (title.Length > 0) yield(AIUpdate.Text(title));
        }, cancellationToken);

    /// <summary>The first non-empty line of a title answer, without surrounding quotes or Markdown marks; at most 60 characters.</summary>
    internal static string TitleLine(string answer)
    {
        foreach (var line in answer.Split(PromptBuilder.NewlineCharacters))
        {
            var trimmed = TrimMarks(line, "*#\"'“”‘’");
            if (trimmed.Length > 0) return PromptBuilder.PrefixCharacters(trimmed, 60).Trim();
        }
        return "";
    }

    // Organize

    /// <summary>The transcript block of an organize prompt whose excerpt is empty.</summary>
    internal const string EmptyTranscriptBlock = "<transcript>\n\n</transcript>";

    /// <summary>
    /// Names, tags and/or files a meeting in one call (<see cref="PromptBuilder.OrganizeMessages"/>, sized to
    /// <paramref name="model"/>'s context window; Swift <c>organize</c>): nothing is streamed, the whole answer goes
    /// through <see cref="ParseOrganizeAnswer"/>; null when it gave nothing usable. The model is not called when no part
    /// is left (<paramref name="tagSlots"/> 0 or less drops the tags) or the transcript excerpt would be empty (a tiny
    /// context window). <paramref name="existingTags"/> (most used first) and <paramref name="folders"/> (paths joined
    /// with " / ") as <see cref="PromptBuilder.OrganizeMessages"/> takes them; <paramref name="language"/>, the
    /// summary-language setting (<c>"auto"</c> = the transcript's language). Without <paramref name="createsTags"/>,
    /// only existing tags are asked for and taken. Runs as job <paramref name="jobId"/>, an in-app model inside the
    /// gate, as <see cref="ConversationTitle"/> does.
    /// </summary>
    public async Task<OrganizeAnswer?> OrganizeAsync(
        Transcript transcript, Conversation conversation, OrganizePart parts, int tagSlots,
        IReadOnlyList<(string Name, string Description)> existingTags,
        IReadOnlyList<(string Path, string Description)> folders, ILLMProvider provider, string model, string language,
        CancellationToken cancellationToken = default, Guid? jobId = null, bool createsTags = true)
    {
        if (tagSlots <= 0) parts &= ~OrganizePart.Tags;
        if (parts == OrganizePart.None) return null;
        // Built before the job, so an in-app model is not loaded for a prompt that is never sent.
        var context = await provider.ContextWindowAsync(model, cancellationToken);
        var messages = PromptBuilder.OrganizeMessages(
            transcript, conversation, parts, tagSlots, existingTags, folders, OutputLanguage.Answer(language), context,
            createsTags);
        if (messages.Count == 0 || messages[^1].Content.Contains(EmptyTranscriptBlock, StringComparison.Ordinal)) return null;
        var answer = new StringBuilder();
        await foreach (var update in RunAsync(jobId, provider, model, async (backend, yield, job) =>
        {
            yield(AIUpdate.Text(await AnswerAsync(messages, backend, model, context, null, job.Token)));
        }, cancellationToken))
        {
            if (update.Kind == AIUpdateKind.Text) answer.Append(update.Value);
        }
        return ParseOrganizeAnswer(
            answer.ToString(), parts, tagSlots, existingTags.Select(t => t.Name).ToList(),
            folders.Select(f => f.Path).ToList(), createsTags);
    }

    /// <summary>Trimmed from the start of an organize answer line: Markdown marks, quotes, bullets and whitespace.</summary>
    private const string OrganizeLeadingMarks = "*#_`\"'“”‘’-•+>";

    /// <summary>Trimmed from both ends of a label or a value: Markdown emphasis, quotes and whitespace (not <c>#</c>: <c>C#</c> stays).</summary>
    private const string OrganizeMarks = "*_`\"'“”‘’";

    /// <summary>
    /// The parts of an organize answer that are requested in <paramref name="parts"/> and usable; null when none is
    /// (Swift <c>parseOrganizeAnswer</c>). Lines are read by their English label (<c>Title:</c>, <c>Tags:</c>,
    /// <c>New tag:</c>, <c>Folder:</c>, any case, Markdown marks, quotes and bullets around it ignored). Angle brackets
    /// around a value are removed as in <see cref="Unbracketed"/>. Title: <see cref="TitleLine"/> without angle
    /// brackets around it, control characters as spaces; the answer format's placeholder is no title. Tags: the
    /// <c>Tags:</c> names (split on <c>;</c> and <c>,</c>), then those of <c>New tag: name — description</c> lines
    /// (else <c> - </c>, else <c>:</c>) with a description, normalized (<see cref="LibraryTags.NormalizedName"/>), an
    /// existing tag's name in its existing spelling, no repeats; a name that is not an existing one as written loses
    /// its angle brackets (<see cref="CleanTagName"/>) and is matched again; the placeholders <c>&lt;name&gt;</c>,
    /// <c>name</c> and <c>none</c> are dropped (the last two unless a tag has that name). A name neither existing nor
    /// described is dropped, then the list is cut to <paramref name="tagSlots"/>. A part of the <c>Tags:</c> line that
    /// is no such name is split again on <c>；</c>, <c>，</c> and <c>、</c>, unless it contains <c> — </c>. Without
    /// <paramref name="createsTags"/>, only existing tags are taken: <c>New tag:</c> lines are ignored, <c>None</c> is
    /// no tag even when one has that name, and the <c>Tags:</c> names are split on <c>;</c>, then a part that is no
    /// existing tag on <c>；</c>, and one that is still none loses what follows its first <c> — </c> (a copied
    /// description) and is split on <c>,</c>, <c>，</c> and <c>、</c>.
    /// <see cref="OrganizeAnswer.NewTagDescriptions"/>: the descriptions of the kept new names, without angle brackets
    /// around them, on one line, at most <see cref="LibraryTags.MaxDescriptionLength"/> characters. Folder: the path of
    /// <paramref name="folderPaths"/> that matches ignoring case and the spaces around "/", as written, else without
    /// angle brackets around it; null for <c>None</c> or an unknown path. Without any label, the first line that is not
    /// empty once cleaned (marks, quotes, a bullet and a leading label of 1-3 words ending in ":" or "：" removed) is
    /// the title, and nothing else is taken.
    /// </summary>
    internal static OrganizeAnswer? ParseOrganizeAnswer(
        string answer, OrganizePart parts, int tagSlots, IReadOnlyList<string> existingTagNames,
        IReadOnlyList<string> folderPaths, bool createsTags = true)
    {
        var lines = answer.Split(PromptBuilder.NewlineCharacters, StringSplitOptions.RemoveEmptyEntries);
        var labeled = lines.Select(OrganizeLabel).OfType<(string Label, string Value)>().ToList();
        string? title = null;
        var tagNames = new List<string>();
        var newTags = new List<(string Name, string Description)>();
        string? folderValue = null;
        if (labeled.Count == 0 && parts.HasFlag(OrganizePart.Title))
        {
            title = lines.Select(UnlabeledTitle).FirstOrDefault(t => t is not null);
        }
        foreach (var (label, value) in labeled)
        {
            switch (label)
            {
                case "title":
                    if (parts.HasFlag(OrganizePart.Title) && title is null) title = OrganizeTitle(value);
                    break;
                case "tags":
                    if (parts.HasFlag(OrganizePart.Tags))
                    {
                        tagNames.AddRange(value.Split(createsTags ? [';', ','] : [';'], StringSplitOptions.RemoveEmptyEntries));
                    }
                    break;
                case "new tag":
                    if (parts.HasFlag(OrganizePart.Tags) && createsTags && NewTag(value) is { } tag) newTags.Add(tag);
                    break;
                case "folder":
                    if (parts.HasFlag(OrganizePart.Folder) && folderValue is null) folderValue = value;
                    break;
            }
        }
        var (tags, descriptions) = OrganizeTags(tagNames, newTags, tagSlots, existingTagNames, createsTags);
        var folder = folderValue is null ? null : FolderPath(folderValue, folderPaths);
        if (title is null && tags.Count == 0 && folder is null) return null;
        return new OrganizeAnswer(title, tags, descriptions, folder);
    }

    /// <summary>The label (lowercased, single spaces) and the value of a labeled organize answer line; null for any other line.</summary>
    private static (string Label, string Value)? OrganizeLabel(string line)
    {
        var text = TrimLeadingMarks(line, OrganizeLeadingMarks);
        var colon = text.IndexOf(':');
        if (colon < 0) return null;
        var label = string.Join(' ', TrimMarks(text[..colon], OrganizeMarks).ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (label is not ("title" or "tags" or "new tag" or "folder")) return null;
        return (label, TrimMarks(text[(colon + 1)..], OrganizeMarks));
    }

    /// <summary>
    /// <paramref name="text"/> without marks at either end, nor the angle brackets a model copies from the answer
    /// format: a pair around the whole text, or one left alone when the value was split (<c>&lt;Hiring</c>). Others stay
    /// (<c>List&lt;T&gt;</c>). Not done by <see cref="OrganizeLabel"/>: a tag or folder stored with brackets still
    /// matches as written.
    /// </summary>
    private static string Unbracketed(string text)
    {
        text = TrimMarks(text, OrganizeMarks);
        while (true)
        {
            var (opens, closes) = (text.StartsWith('<'), text.EndsWith('>'));
            var unclosed = text.Count(c => c == '<') - text.Count(c => c == '>');
            var inner = opens && closes ? text[1..^1] : "";
            var close = inner.IndexOf('>');
            // `<A> and <B>`: the first bracket closes before the last one opens, so they are not a pair.
            var apart = close >= 0 && inner.IndexOf('<') > close;
            if (unclosed == 0 && opens && closes && !apart) text = inner;
            else if (unclosed > 0 && opens) text = text[1..];
            else if (unclosed < 0 && closes) text = text[..^1];
            else return text;
            text = TrimMarks(text, OrganizeMarks);
        }
    }

    /// <summary>
    /// <see cref="TitleLine"/> of the <see cref="Unbracketed"/> value, with control characters as spaces
    /// (<see cref="PromptBuilder.ListText"/>); null when nothing is left or it is the answer format's placeholder.
    /// </summary>
    private static string? OrganizeTitle(string value)
    {
        var title = PromptBuilder.ListText(TitleLine(Unbracketed(TrimMarks(value, OrganizeMarks + "#"))));
        return title.Length == 0 || SameName(title, "at most 6 words, no date") ? null : title;
    }

    /// <summary>
    /// The title of an answer line without labels: marks, quotes and a bullet removed, then a leading label of 1-3 words
    /// ending in ":" or "：" (<c>Tiêu đề:</c>, <c>标题：</c>); null when nothing is left.
    /// </summary>
    private static string? UnlabeledTitle(string line)
    {
        var text = TrimLeadingMarks(line, OrganizeLeadingMarks);
        var colon = text.IndexOfAny([':', '：']);
        if (colon >= 0)
        {
            var words = TrimMarks(text[..colon], OrganizeMarks).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length is >= 1 and <= 3) text = text[(colon + 1)..];
        }
        return OrganizeTitle(text);
    }

    /// <summary>
    /// The name and the description of a <c>New tag:</c> value; null without a separator or a description (the answer
    /// format's placeholder is none).
    /// </summary>
    private static (string Name, string Description)? NewTag(string value)
    {
        string? separator = null;
        var index = -1;
        foreach (var candidate in (string[])[" — ", " - ", ":"])
        {
            index = value.IndexOf(candidate, StringComparison.Ordinal);
            if (index >= 0)
            {
                separator = candidate;
                break;
            }
        }
        if (separator is null) return null;
        var description = PromptBuilder.ListText(PromptBuilder.PrefixCharacters(
            PromptBuilder.ListText(Unbracketed(value[(index + separator.Length)..])),
            LibraryTags.MaxDescriptionLength));
        if (description.Length == 0 || SameName(description, "one-line description")) return null;
        return (value[..index], description);
    }

    /// <summary>
    /// A tag name <see cref="Unbracketed"/> and normalized; null when nothing is left. Repeated until
    /// nothing changes: normalizing can uncover more of them (<c>#&lt;Hiring&gt;</c>, a leading U+200B).
    /// </summary>
    private static string? CleanTagName(string name)
    {
        while (LibraryTags.NormalizedName(Unbracketed(name)) is { } cleaned)
        {
            if (cleaned == name) return cleaned;
            name = cleaned;
        }
        return null;
    }

    /// <summary>The tags of an organize answer and the descriptions of the new ones (see <see cref="ParseOrganizeAnswer"/>).</summary>
    private static (List<string> Tags, Dictionary<string, string> Descriptions) OrganizeTags(
        List<string> names, List<(string Name, string Description)> newTags, int tagSlots,
        IReadOnlyList<string> existingTagNames, bool createsTags = true)
    {
        string? Existing(string name) => existingTagNames.FirstOrDefault(e => SameName(e, name));
        string? Resolved(string raw)
        {
            if (LibraryTags.NormalizedName(TrimMarks(raw, OrganizeMarks)) is not { } written
                || SameName(written, "<name>")) return null;
            var clean = CleanTagName(raw);
            // The answer format's `None`, before a tag of that name.
            if (!createsTags && clean is not null && SameName(clean, "none")) return null;
            if (Existing(written) is { } match) return match;
            if (clean is not { } name || SameName(name, "name") || SameName(name, "none")) return null;
            return Existing(name)
                ?? existingTagNames.FirstOrDefault(e => CleanTagName(e) is { } cleaned && SameName(cleaned, name))
                ?? name;
        }
        var newNames = newTags.Select(t => Resolved(t.Name)).OfType<string>().ToList();
        // NormalizedName drops commas, so `AI, Research` would be the tag `AI Research`.
        bool Known(string raw) => !raw.Contains(',') && Resolved(raw) is { } name
            && (Existing(name) is not null || newNames.Any(n => SameName(n, name)));
        string[] Split(string raw, string marks) =>
            Known(raw) ? [raw] : raw.Split(marks.ToCharArray(), StringSplitOptions.RemoveEmptyEntries);
        // The whole piece goes first at every step: a tag name may contain the full-width marks.
        IEnumerable<string> Pieces(string raw)
        {
            if (createsTags) return raw.Contains(" — ", StringComparison.Ordinal) ? [raw] : Split(raw, "；，、");
            return Split(raw, "；").SelectMany(piece =>
            {
                var dash = Known(piece) ? -1 : piece.IndexOf(" — ", StringComparison.Ordinal);
                return Split(dash < 0 ? piece : piece[..dash], ",，、");
            });
        }
        var tags = new List<string>();
        var descriptions = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string raw, string? description)
        {
            if (Resolved(raw) is not { } name) return;
            var spelling = name;
            if (tags.FirstOrDefault(t => SameName(t, name)) is { } found) spelling = found;
            else tags.Add(name);
            if (description is not null && Existing(name) is null) descriptions.TryAdd(spelling, description);
        }
        foreach (var name in names.SelectMany(Pieces)) Add(name, null);
        foreach (var (name, description) in newTags) Add(name, description);
        tags = tags.Where(t => Existing(t) is not null || descriptions.ContainsKey(t)).ToList();
        tags = tagSlots > 0 ? tags.Take(tagSlots).ToList() : [];
        var kept = descriptions.Where(d => tags.Contains(d.Key)).ToDictionary(StringComparer.Ordinal);
        return (tags, kept);
    }

    /// <summary>
    /// The path of <paramref name="folderPaths"/> that matches <paramref name="value"/> ignoring case and the spaces
    /// around "/", as written, else without angle brackets around it; null for <c>None</c>.
    /// </summary>
    private static string? FolderPath(string value, IReadOnlyList<string> folderPaths)
    {
        static string Key(string path) => string.Join('/', path.Split('/').Select(p => p.Trim()));
        foreach (var candidate in (string[])[value, Unbracketed(value)])
        {
            if (SameName(candidate, "none")) return null;
            if (folderPaths.FirstOrDefault(p => SameName(Key(p), Key(candidate))) is { } path) return path;
        }
        return null;
    }

    /// <summary>Tag and folder names compare ignoring case, as <see cref="LibraryTags"/> does.</summary>
    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The start of <paramref name="text"/> without whitespace and <paramref name="marks"/>.</summary>
    private static string TrimLeadingMarks(string text, string marks)
    {
        var start = 0;
        while (start < text.Length && (char.IsWhiteSpace(text[start]) || marks.Contains(text[start]))) start++;
        return text[start..];
    }

    private static List<LLMMessage> Turns(IReadOnlyList<ChatLog.Message> history, int limit) =>
        PromptBuilder.HistoryTurns(history, limit);

    /// <summary>
    /// <paramref name="messages"/> with <paramref name="vocabulary"/>'s spelling line, unchanged when
    /// <paramref name="systemPrompt"/> (the user's own) replaced their system message.
    /// </summary>
    private static IReadOnlyList<LLMMessage> Spelled(
        IReadOnlyList<LLMMessage> messages, Vocabulary vocabulary, string? systemPrompt) =>
        systemPrompt is null ? PromptBuilder.WithSpellingLine(messages, vocabulary) : messages;

    /// <summary>Serialized so two answers finishing together cannot drop each other's messages.</summary>
    private void AppendChat(string folder, IEnumerable<ChatLog.Message> messages)
    {
        lock (_chatLock)
        {
            var log = ChatLog.Read(folder);
            log.Messages.AddRange(messages);
            log.Write(folder);
        }
    }

    /// <summary>Serialized so two catch-ups finishing together cannot drop each other; an unreadable file is not replaced.</summary>
    private void AppendCatchUp(string folder, CatchUp catchUp)
    {
        lock (_catchUpLock)
        {
            var log = CatchUpLog.Load(folder);
            log.Append(catchUp);
            log.Save(folder);
        }
    }

    /// <summary>
    /// The answer of a question job: the whole answer, or the part streamed until <see cref="Stop"/>. Throws when the
    /// job was cancelled otherwise.
    /// </summary>
    private static async Task<string> StoppableAnswerAsync(
        IReadOnlyList<LLMMessage> messages, Backend backend, string model, int context, Action<AIUpdate> yield, Job job)
    {
        string answer;
        try
        {
            answer = await AnswerAsync(messages, backend, model, context, yield, job.Token);
        }
        catch (Interrupted interrupted) when (job.IsStopped && interrupted.Text.Length > 0)
        {
            answer = interrupted.Text;
        }
        if (job.Token.IsCancellationRequested && !job.IsStopped) throw new OperationCanceledException(job.Token);
        return answer;
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the thread pool; leaving the enumeration early or <paramref name="cancellationToken"/>
    /// cancels it, and <see cref="Stop"/> too (the enumeration then finishes without an error). An in-app model is
    /// loaded inside the gate for the whole job and unloaded before the gate is released, also on error and
    /// cancellation; with <paramref name="warmKey"/>, a model that <see cref="ILocalLLMProvider.KeepsWarm"/> is lent by
    /// the warm holder instead and stays loaded after the job. The enumeration ends only once the job has ended, after
    /// its file writes.
    /// </summary>
    private async IAsyncEnumerable<AIUpdate> RunAsync(
        Guid? jobId, ILLMProvider provider, string model, Work work,
        [EnumeratorCancellation] CancellationToken cancellationToken, WarmModel.ConversationModel? warmKey = null)
    {
        var updates = Channel.CreateUnbounded<AIUpdate>(new UnboundedChannelOptions { SingleReader = true });
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var job = new Job(jobId ?? Guid.NewGuid(), cancel);
        lock (_jobsLock) _jobs.Add(job);
        var task = Task.Run(() => RunJobAsync(job, provider, model, work, updates.Writer, warmKey), CancellationToken.None);
        Exception? failure;
        try
        {
            await foreach (var update in updates.Reader.ReadAllAsync(CancellationToken.None)) yield return update;
        }
        finally
        {
            // The consumer left early: cancel and wait, so nothing is saved afterwards.
            if (!task.IsCompleted) cancel.Cancel();
            failure = await task;
        }
        // Rethrown here, not through the channel, which would wrap it in a ChannelClosedException.
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
    }

    /// <summary>The job's error; null when it completed or was stopped. Never throws.</summary>
    private async Task<Exception?> RunJobAsync(
        Job job, ILLMProvider provider, string model, Work work, ChannelWriter<AIUpdate> updates,
        WarmModel.ConversationModel? warmKey)
    {
        try
        {
            void Yield(AIUpdate update) => updates.TryWrite(update);
            if (provider is ILocalLLMProvider { KeepsWarm: true } chat && warmKey is { } key)
            {
                var (holder, generator) = await _warm.LendAsync(
                    key, chat, () => Yield(AIUpdate.Status(WaitingStatus)), () => Yield(AIUpdate.Status(LoadingStatus)), job.Token);
                try
                {
                    await work(new Backend(null, generator), Yield, job);
                }
                finally
                {
                    holder.GiveBack();
                }
            }
            else if (provider is ILocalLLMProvider local)
            {
                // A recording transcriber holds the gate for the whole recording; a transcription for its run.
                Yield(AIUpdate.Status(WaitingStatus));
                await gate.WithExclusiveModelAsync(ModelLoadGate.Owner.Llm, async token =>
                {
                    Yield(AIUpdate.Status(LoadingStatus));
                    return await local.WithLoadedModelAsync(model, async generator =>
                    {
                        await work(new Backend(null, generator), Yield, job);
                        return true;
                    }, token);
                }, job.Token);
            }
            else
            {
                await work(new Backend(provider, null), Yield, job);
            }
            return null;
        }
        catch (Exception) when (job.IsStopped)
        {
            return null;
        }
        catch (Exception error)
        {
            return job.Token.IsCancellationRequested && error is not OperationCanceledException
                ? new OperationCanceledException(job.Token)
                : error;
        }
        finally
        {
            lock (_jobsLock) _jobs.Remove(job);
            updates.TryComplete();
            job.End();
        }
    }

    // Summary

    private static async Task<string> SummaryAsync(
        Conversation conversation, Transcript transcript, ILLMProvider provider, Backend backend, string model,
        string setting, AnswerLength length, Vocabulary vocabulary, SummaryTemplate? template, string userNotes,
        string? systemPrompt, Action<AIUpdate> yield,
        CancellationToken cancellationToken)
    {
        if (transcript.Segments.Count == 0) throw LLMException.Provider("The transcript is empty.");
        var language = OutputLanguage.Resolve(setting, transcript);
        var context = await provider.ContextWindowAsync(model, cancellationToken);
        var planning = PlanningContext(context, vocabulary);
        userNotes = TranscriptChunker.CappedUserNotes(userNotes, planning);
        var plan = TranscriptChunker.PlanSummary(
            conversation, transcript, language, planning, length, template, userNotes, systemPrompt);
        if (plan is not SummaryPlan.MapReduce { Chunks: var chunks })
        {
            var messages = Spelled(PromptBuilder.SummaryMessages(
                conversation, transcript, language, length, template, userNotes, systemPrompt),
                vocabulary, systemPrompt);
            return await AnswerAsync(messages, backend, model, context, yield, cancellationToken);
        }
        var notes = new List<string>();
        for (var index = 0; index < chunks.Count; index++)
        {
            yield(AIUpdate.Status($"Reading part {index + 1} of {chunks.Count}…"));
            var messages = PromptBuilder.WithSpellingLine(PromptBuilder.MapMessages(
                conversation, transcript, chunks[index], index + 1, chunks.Count,
                notes.Count > 0 ? SummaryLine(notes[^1]) : null, language), vocabulary);
            notes.Add(await AnswerAsync(messages, backend, model, context, null, cancellationToken));
        }
        while (true)
        {
            var groups = TranscriptChunker.ReduceGroups(
                notes, conversation, transcript, language, planning, length, template, userNotes, systemPrompt);
            if (groups.Count <= 1)
            {
                yield(AIUpdate.Status("Writing the summary…"));
                var messages = Spelled(PromptBuilder.ReduceMessages(
                    conversation, transcript, groups.Count > 0 ? groups[0] : [], language, length, template, userNotes,
                    systemPrompt), vocabulary, systemPrompt);
                return await AnswerAsync(messages, backend, model, context, yield, cancellationToken);
            }
            var merged = new List<string>();
            for (var index = 0; index < groups.Count; index++)
            {
                yield(AIUpdate.Status($"Merging notes {index + 1} of {groups.Count}…"));
                // With a custom prompt, the rounds before the last stay built-in, General (length is Full here).
                var messages = PromptBuilder.WithSpellingLine(PromptBuilder.ReduceMessages(
                    conversation, transcript, groups[index], language, template: systemPrompt is null ? template : null,
                    userNotes: userNotes), vocabulary);
                merged.Add(await AnswerAsync(messages, backend, model, context, null, cancellationToken));
            }
            notes = merged;
        }
    }

    /// <summary>
    /// The context window <see cref="TranscriptChunker"/> plans with: <paramref name="context"/> less the tokens of
    /// <paramref name="vocabulary"/>'s spelling line, which <see cref="PromptBuilder.WithSpellingLine"/> adds to the
    /// prompts it sizes.
    /// </summary>
    private static int PlanningContext(int context, Vocabulary vocabulary) =>
        context - PromptBuilder.SpellingLineTokens(vocabulary);

    /// <summary>
    /// The map note's "Summary:" line (the next chunk's context), the text after it when the line has nothing else
    /// (<c>**Summary:**</c>), else the note's start; at most 800 UTF-8 bytes, the room <see cref="TranscriptChunker"/>
    /// keeps for it.
    /// </summary>
    internal static string SummaryLine(string note)
    {
        const string marks = "*# ";
        var text = TrimMarks(note, marks);
        var label = note.IndexOf("summary:", StringComparison.OrdinalIgnoreCase);
        if (label >= 0)
        {
            var rest = note[(label + "summary:".Length)..];
            var newline = rest.IndexOf('\n');
            var line = TrimMarks(newline < 0 ? rest : rest[..newline], marks);
            var after = TrimMarks(rest, marks);
            if (line.Length > 0) text = line;
            else if (after.Length > 0) text = after;
        }
        var allowance = Encoding.UTF8.GetByteCount(TranscriptChunker.PreviousSummaryAllowance);
        var length = 0;
        var bytes = 0;
        while (length < text.Length)
        {
            var next = StringInfo.GetNextTextElementLength(text, length);
            bytes += Encoding.UTF8.GetByteCount(text.AsSpan(length, next));
            if (bytes > allowance) break;
            length += next;
        }
        return text[..length];
    }

    /// <summary><paramref name="text"/> without leading and trailing whitespace, newlines and <paramref name="marks"/>.</summary>
    private static string TrimMarks(string text, string marks)
    {
        bool IsMark(char c) => char.IsWhiteSpace(c) || marks.Contains(c);
        var start = 0;
        var end = text.Length;
        while (start < end && IsMark(text[start])) start++;
        while (end > start && IsMark(text[end - 1])) end--;
        return text[start..end];
    }

    // Streaming

    /// <summary>
    /// The whole answer to <paramref name="messages"/>, passing each piece to <paramref name="yield"/> when set. Throws
    /// <see cref="Interrupted"/> when the job was cancelled (a cancelled stream or generation just ends), with the text
    /// so far when it was streamed, and an error for an empty answer. An in-app model's returned text is the answer,
    /// even when its streamed pieces missed some.
    /// </summary>
    private static async Task<string> AnswerAsync(
        IReadOnlyList<LLMMessage> messages, Backend backend, string model, int context, Action<AIUpdate>? yield,
        CancellationToken cancellationToken)
    {
        var maxTokens = MaxTokens(context);
        string text;
        if (backend.Local is { } generator)
        {
            text = await generator.GenerateAsync(
                messages, maxTokens, piece => yield?.Invoke(AIUpdate.Text(piece)), cancellationToken);
        }
        else
        {
            var streamed = new StringBuilder();
            try
            {
                await foreach (var piece in backend.Remote!.StreamAsync(messages, model, maxTokens, cancellationToken))
                {
                    streamed.Append(piece);
                    if (streamed.Length > MaxAnswerLength)
                        throw LLMException.Provider("The answer is longer than 1,000,000 characters.");
                    yield?.Invoke(AIUpdate.Text(piece));
                }
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                // Stopped or cancelled: the text so far is handled below.
            }
            text = streamed.ToString();
        }
        var answer = text.Trim();
        if (cancellationToken.IsCancellationRequested) throw new Interrupted(yield is null ? "" : answer);
        if (answer.Length == 0) throw LLMException.Provider("The model returned an empty answer.");
        return answer;
    }

    /// <summary>
    /// The longest answer kept from a provider, in characters: answers are capped at 8192 tokens (well under 100K
    /// characters), so only a host that floods small lines reaches it.
    /// </summary>
    internal const int MaxAnswerLength = 1_000_000;

    /// <summary>The 20% of the context <see cref="TranscriptChunker"/> keeps for the answer, from 512 to 8192 tokens.</summary>
    internal static int MaxTokens(int context) =>
        Math.Clamp((int)(context * TranscriptChunker.AnswerReserve), 512, 8_192);
}

/// <summary>
/// What an organize answer gave (<see cref="AIService.ParseOrganizeAnswer"/>; Swift <c>OrganizeAnswer</c>): a cleaned
/// title, the tag names (existing tags in their existing spelling, new ones as written), the descriptions of the new
/// ones (<see cref="NewTagDescriptions"/>: keyed by their name in <see cref="Tags"/>), and a path of the caller's folders.
/// </summary>
public sealed record OrganizeAnswer(
    string? Title, IReadOnlyList<string> Tags, IReadOnlyDictionary<string, string> NewTagDescriptions, string? FolderPath);

/// <summary>
/// <c>[mm:ss]</c> and <c>[h:mm:ss]</c> transcript citations in model answers (Swift <c>TranscriptCitation</c>; minutes may
/// pass 59, as <see cref="PromptBuilder.Timestamp"/> writes them). From 1000 minutes on, the minutes may carry a
/// thousands separator (<c>[1,000:05]</c>, as macOS writes them in some locales) or none (<c>[1000:05]</c>, as Windows
/// writes them).
/// </summary>
public static partial class TranscriptCitation
{
    /// <summary>1-3 digits with thousands groups, or up to 5 plain digits.</summary>
    internal const string Minutes = @"[0-9]{1,3}(?:[,.'  ][0-9]{3})+|[0-9]{1,5}";

    private const string Pattern = @"\[(?<a>" + Minutes + @"):(?<b>[0-9]{2})(?::(?<c>[0-9]{2}))?\](?!\()";

    [GeneratedRegex(Pattern, RegexOptions.CultureInvariant)]
    private static partial Regex CitationRegex();

    [GeneratedRegex(@"\A" + Pattern + @"\z", RegexOptions.CultureInvariant)]
    private static partial Regex WholeRegex();

    /// <summary>Seconds into the recording of <c>"[01:05]"</c>, <c>"[1:02:03]"</c> or <c>"[75:30]"</c>; null when it is not a citation.</summary>
    public static double? Seconds(string citation) =>
        WholeRegex().Match(citation) is { Success: true } match ? Seconds(match) : null;

    /// <summary>
    /// <paramref name="text"/> with every citation turned into a Markdown link to <c>&lt;scheme&gt;:&lt;seconds&gt;</c>;
    /// citations already followed by a link target are left alone.
    /// </summary>
    public static string Linked(string text, string scheme) =>
        CitationRegex().Replace(text, match =>
            Seconds(match) is { } seconds ? $"{match.Value}({scheme}:{(long)seconds})" : match.Value);

    private static double? Seconds(Match match)
    {
        if (!TryNumber(match.Groups["a"].Value, out var a) || !TryNumber(match.Groups["b"].Value, out var b)) return null;
        if (match.Groups["c"].Success)
        {
            if (!TryNumber(match.Groups["c"].Value, out var c) || b >= 60 || c >= 60) return null;
            return a * 3_600 + b * 60 + c;
        }
        if (b >= 60) return null;
        return a * 60 + b;
    }

    /// <summary>The digits of <paramref name="text"/>, thousands separators skipped.</summary>
    private static bool TryNumber(string text, out long value)
    {
        var digits = string.Concat(text.Where(char.IsAsciiDigit));
        return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// The segment a citation of <paramref name="seconds"/> points at (macOS TranscriptView <c>showPendingTime</c>): the
    /// last one whose label (<see cref="PromptBuilder.Timestamp"/>, rounded) is at or before it, else the first; and where
    /// to put the play head, inside that segment so it is the one highlighted. Null without segments.
    /// </summary>
    public static (Transcript.Segment Segment, double At)? SegmentAt(IEnumerable<Transcript.Segment> segments, double seconds)
    {
        var ordered = segments.OrderBy(s => s.Start).ToList();
        if (ordered.Count == 0) return null;
        // The model saw rounded labels: a segment starting at 25.3 s is cited as [00:25], so compare in label units.
        var segment = ordered.LastOrDefault(s => PromptBuilder.RoundedSeconds(s.Start) <= seconds) ?? ordered[0];
        return (segment, Math.Max(segment.Start, Math.Min(seconds, segment.End)));
    }
}

/// <summary>
/// <c>[n mm:ss]</c>, <c>[n h:mm:ss]</c> (also <c>[n, mm:ss]</c>) and <c>[n]</c> source citations in library-chat answers
/// (Swift <c>LibraryCitation</c>), <c>n</c> being a <see cref="ChatLog.Reference"/> number.
/// </summary>
public static partial class LibraryCitation
{
    public const string Scheme = "echodiar-ref";

    /// <summary>An existing Markdown link (kept whole), or a citation not followed by a link target.</summary>
    [GeneratedRegex(
        @"(?<link>\[(?:[^\[\]\n]|\[[^\[\]\n]*\])*\]\([^)\s]*\))"
        + @"|\[(?<n>[0-9]{1,3})(?:,? +(?<t>(?:" + TranscriptCitation.Minutes + @"):[0-9]{2}(?::[0-9]{2})?))?\](?!\()",
        RegexOptions.CultureInvariant)]
    private static partial Regex CitationRegex();

    /// <summary>
    /// <paramref name="text"/> with every citation of a known source turned into a Markdown link to
    /// <c>echodiar-ref:&lt;uuid&gt;:&lt;seconds&gt;</c> (<c>echodiar-ref:&lt;uuid&gt;</c> for <c>[n]</c>), as
    /// <see cref="TranscriptCitation.Linked"/> does; citations of an unknown source and text inside Markdown links are
    /// left alone.
    /// </summary>
    public static string Linked(string text, IReadOnlyList<ChatLog.Reference> references) =>
        CitationRegex().Replace(text, match =>
        {
            if (match.Groups["link"].Success
                || !int.TryParse(match.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                || references.FirstOrDefault(r => r.Number == n) is not { } reference)
                return match.Value;
            var target = $"{Scheme}:{reference.ConversationID.ToString("D").ToUpperInvariant()}";
            if (match.Groups["t"].Success)
            {
                if (TranscriptCitation.Seconds($"[{match.Groups["t"].Value}]") is not { } seconds) return match.Value;
                target += $":{(long)seconds}";
            }
            return $"{match.Value}({target})";
        });

    /// <summary>
    /// The conversation and the moment (null for a summary citation) of an <c>echodiar-ref:&lt;uuid&gt;[:&lt;seconds&gt;]</c>
    /// link; null when it is not one, or its seconds are not within 0...86 400.
    /// </summary>
    public static (Guid Id, double? Seconds)? Parse(Uri url)
    {
        var text = url.OriginalString;
        if (!text.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = text[(Scheme.Length + 1)..].Split(':');
        if (parts.Length is < 1 or > 2 || !Guid.TryParseExact(parts[0], "D", out var id)) return null;
        if (parts.Length == 1) return (id, null);
        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || !double.IsFinite(seconds) || seconds is < 0 or > 86_400)
            return null;
        return (id, seconds);
    }
}
