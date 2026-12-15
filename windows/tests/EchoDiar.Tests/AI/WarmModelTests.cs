using EchoDiar.AI;
using EchoDiar.Core.Models;

namespace EchoDiar.Tests.AI;

// The chat model kept loaded between the questions of one conversation (Swift WarmModel): the next question takes it
// without a load, and it leaves the gate as soon as another owner waits, when idle, at quit, or when its conversation
// is deleted; never while a question uses it.
public sealed class WarmModelTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly WarmModel.ConversationModel Key = new(Guid.NewGuid(), "local", "model");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ModelLoadGate _gate = new();
    private readonly ChatProvider _provider = new();
    private readonly WarmModels _models;

    public WarmModelTests() => _models = new WarmModels(_gate) { Idle = TimeSpan.FromMinutes(5) };

    /// <summary>Counts its loads and unloads; a load waits for <see cref="Loading"/> when set.</summary>
    private sealed class ChatProvider : ILocalLLMProvider
    {
        private int _loads, _unloads;

        public int Loads => Volatile.Read(ref _loads);
        public int Unloads => Volatile.Read(ref _unloads);
        public Task? Loading { get; set; }
        public bool KeepsWarm => true;

        private sealed class Generator : ILocalLLMGenerator
        {
            public Task<string> GenerateAsync(
                IReadOnlyList<LLMMessage> messages, int maxTokens, Action<string> onText,
                CancellationToken cancellationToken = default) => Task.FromResult("Answer");
        }

        public async Task<T> WithLoadedModelAsync<T>(
            string model, Func<ILocalLLMGenerator, Task<T>> body, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _loads);
            try
            {
                if (Loading is { } loading) await loading.WaitAsync(cancellationToken);
                return await body(new Generator());
            }
            finally
            {
                Interlocked.Increment(ref _unloads);
            }
        }

        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(["model"]);

        public ValueTask<int> ContextWindowAsync(string model, CancellationToken cancellationToken = default) => new(32_768);
    }

    private Task<(WarmModel Holder, ILocalLLMGenerator Generator)> Lend(
        WarmModel.ConversationModel? key = null, CancellationToken? token = null) =>
        _models.LendAsync(key ?? Key, _provider, () => { }, () => { }, token ?? Ct).WaitAsync(Limit, Ct);

    private Task<bool> Transcribe() =>
        _gate.WithExclusiveModelAsync(ModelLoadGate.Owner.TranscriptionJob, _ => Task.FromResult(true), Ct).WaitAsync(Limit, Ct);

    [Fact]
    public async Task TheNextQuestionTakesTheLoadedModel()
    {
        var (first, generator) = await Lend();
        first.GiveBack();
        var (second, again) = await Lend();
        second.GiveBack();

        Assert.Same(first, second);
        Assert.Same(generator, again);
        Assert.Equal((1, 0), (_provider.Loads, _provider.Unloads));
    }

    [Fact]
    public async Task AnotherConversationLoadsItsOwn()
    {
        var (first, _) = await Lend();
        first.GiveBack();
        var (second, _) = await Lend(Key with { Conversation = Guid.NewGuid() });

        Assert.NotSame(first, second);
        // The first one left the gate before the second could load: never two models at once.
        Assert.Equal((2, 1), (_provider.Loads, _provider.Unloads));
        second.GiveBack();
    }

    [Fact]
    public async Task AnotherJobGetsTheGateFromAWarmModel()
    {
        var (holder, _) = await Lend();
        holder.GiveBack();

        Assert.True(await Transcribe());
        Assert.Equal(1, _provider.Unloads);
    }

    [Fact]
    public async Task AJobThatWaitsGetsTheGateAfterTheQuestion()
    {
        var (holder, _) = await Lend();
        var job = Transcribe();
        Assert.False(job.IsCompleted);
        Assert.Equal(0, _provider.Unloads);

        holder.GiveBack();
        Assert.True(await job);
        Assert.Equal(1, _provider.Unloads);
    }

    [Fact]
    public async Task AnIdleModelIsFreed()
    {
        _models.Idle = TimeSpan.FromMilliseconds(30);
        var (holder, _) = await Lend();
        holder.GiveBack();

        await holder.Unloaded.WaitAsync(Limit, Ct);
        Assert.Equal(1, _provider.Unloads);
    }

    [Fact]
    public async Task DeletingAConversationFreesOnlyItsModel()
    {
        var (holder, _) = await Lend();
        holder.GiveBack();

        await _models.QuitAsync(Guid.NewGuid()).WaitAsync(Limit, Ct);
        Assert.Equal(0, _provider.Unloads);
        await _models.QuitAsync(Key.Conversation).WaitAsync(Limit, Ct);
        Assert.Equal(1, _provider.Unloads);
    }

    [Fact]
    public async Task ReleasingWaitsForTheQuestion()
    {
        var (holder, _) = await Lend();
        var released = _models.QuitAsync();
        Assert.False(released.IsCompleted);

        holder.GiveBack();
        await released.WaitAsync(Limit, Ct);
        Assert.Equal(1, _provider.Unloads);
    }

    [Fact]
    public async Task ReleasingWaitsForAReplacedModelToo()
    {
        var (holder, _) = await Lend();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var other = Lend(Key with { Conversation = Guid.NewGuid() }, cancel.Token);
        while (!_gate.IsContended) await Task.Delay(5, Ct);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other);

        var released = _models.QuitAsync();
        Assert.False(released.IsCompleted);
        holder.GiveBack();
        await released.WaitAsync(Limit, Ct);
        Assert.Equal((1, 1), (_provider.Loads, _provider.Unloads));
    }

    [Fact]
    public async Task ACancelledQuestionStopsTheLoad()
    {
        _provider.Loading = new TaskCompletionSource().Task;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var lent = Lend(token: cancel.Token);
        while (_provider.Loads == 0) await Task.Delay(5, Ct);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lent);
        Assert.Equal(1, _provider.Unloads);
        Assert.True(await Transcribe());
    }

    [Fact]
    public async Task AFailedLoadReachesTheQuestionAndTheNextOneLoadsAgain()
    {
        _provider.Loading = Task.FromException(new IOException("No such file"));
        await Assert.ThrowsAsync<IOException>(() => Lend());

        _provider.Loading = null;
        var (holder, _) = await Lend();
        holder.GiveBack();
        Assert.Equal((2, 1), (_provider.Loads, _provider.Unloads));
    }
}
