using EchoDiar.Core.Models;

namespace EchoDiar.AI;

/// <summary>
/// An in-app chat model kept loaded between the questions of one conversation (Swift <c>WarmModel</c>;
/// <see cref="AIService.Ask"/> with an <see cref="ILocalLLMProvider"/> that <see cref="ILocalLLMProvider.KeepsWarm"/>).
/// Its own task holds <see cref="ModelLoadGate"/> (owner LLM) with the loaded model and lends the generator to each
/// question in turn; the question runs in its job's task and gives it back when done. When no question holds it, the
/// holder ends (unloads the model and leaves the gate) as soon as another owner waits for the gate, after
/// <c>idle</c> without a question, or on <see cref="Quit"/>; a question that comes once it has ended needs a new holder.
/// </summary>
internal sealed class WarmModel(WarmModel.ConversationModel key, ModelLoadGate gate, TimeSpan idle)
{
    /// <summary>The conversation, provider and model a holder answers for.</summary>
    internal readonly record struct ConversationModel(Guid Conversation, string ProviderID, string Model);

    private enum Phase
    {
        /// <summary>Waiting for the gate or loading the model.</summary>
        Starting,
        /// <summary>A question holds the generator.</summary>
        Lent,
        Warm,
        Ended,
    }

    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _start = new();
    private readonly TaskCompletionSource<ILocalLLMGenerator> _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _unloaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Phase _phase = Phase.Starting;
    /// <summary>End once the question holding the generator (or waiting for the first lease) gives it back.</summary>
    private bool _ending;
    private ILocalLLMGenerator? _generator;
    private Timer? _idleTimer;

    internal ConversationModel Key { get; } = key;

    /// <summary>
    /// Completes once the model is unloaded and the gate released, and the holder it replaced unloaded too; never
    /// faults.
    /// </summary>
    internal Task Unloaded => _unloaded.Task;

    /// <summary>
    /// Starts the holder's task: waits for the gate (<paramref name="acquired"/> once it has it), loads the model and
    /// lends it to the question that waits in <see cref="FirstLeaseAsync"/>. <paramref name="replaced"/>: the holder
    /// before this one, which may still be unloading.
    /// </summary>
    internal void Start(ILocalLLMProvider provider, Action acquired, WarmModel? replaced)
    {
        gate.Contended += EndIfWarm;
        _ = Task.Run(async () =>
        {
            try
            {
                await gate.WithExclusiveModelAsync(ModelLoadGate.Owner.Llm, async token =>
                {
                    acquired();
                    return await provider.WithLoadedChatModelAsync(Key.Model, async generator =>
                    {
                        lock (_lock)
                        {
                            if (_phase != Phase.Starting) throw new OperationCanceledException();
                            (_phase, _generator) = (Phase.Lent, generator);
                        }
                        _loaded.TrySetResult(generator);
                        await _end.Task;
                        return true;
                    }, token);
                }, _start.Token);
            }
            catch (Exception error)
            {
                lock (_lock) _phase = Phase.Ended;
                // Does nothing once lent: an unload that failed is not the question's error.
                _loaded.TrySetException(error);
            }
            finally
            {
                gate.Contended -= EndIfWarm;
                lock (_lock)
                {
                    _generator = null;
                    _idleTimer?.Dispose();
                }
                if (replaced is not null) await replaced.Unloaded;
                _unloaded.TrySetResult();
            }
        });
    }

    /// <summary>
    /// The generator for the question that started the holder; throws when the holder could not load it, and
    /// <see cref="OperationCanceledException"/> when the question is cancelled before (which ends the holder). Waits for
    /// the holder either way, so a cancelled question ends with the model unloaded.
    /// </summary>
    internal async Task<ILocalLLMGenerator> FirstLeaseAsync(CancellationToken cancellationToken)
    {
        using (cancellationToken.Register(EndIfStarting))
        {
            return await _loaded.Task;
        }
    }

    /// <summary>The generator when the holder is warm and no question holds it; null when it is starting, lent or ended.</summary>
    internal ILocalLLMGenerator? Borrow()
    {
        lock (_lock)
        {
            if (_phase != Phase.Warm) return null;
            _phase = Phase.Lent;
            _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            return _generator;
        }
    }

    /// <summary>
    /// Gives back the generator of <see cref="FirstLeaseAsync"/> or <see cref="Borrow"/>: the holder is warm again at
    /// once (the next question can borrow it), or ended when it was to end or another owner waits.
    /// </summary>
    internal void GiveBack()
    {
        lock (_lock)
        {
            if (_phase != Phase.Lent) return;
            _phase = Phase.Warm;
            _idleTimer ??= new Timer(_ => EndIfWarm());
            _idleTimer.Change(idle, Timeout.InfiniteTimeSpan);
            if (!_ending && !gate.IsContended) return;
        }
        EndIfWarm();
    }

    /// <summary>
    /// Ends the holder once no question needs it: at once when warm, else once the question holding it (or waiting for
    /// its first lease) gives it back.
    /// </summary>
    internal void Retire()
    {
        lock (_lock) _ending = true;
        EndIfWarm();
    }

    /// <summary>
    /// Ends the holder (app quit, its conversation or the model deleted): <see cref="Retire"/>, and cancels its wait
    /// for the gate or its load when starting.
    /// </summary>
    internal void Quit()
    {
        Retire();
        EndIfStarting();
    }

    private void EndIfStarting()
    {
        lock (_lock)
        {
            if (_phase != Phase.Starting) return;
            _phase = Phase.Ended;
        }
        _start.Cancel();
    }

    /// <summary>Ends a warm holder; nothing while a question holds it (checked again once it gives the generator back).</summary>
    private void EndIfWarm()
    {
        lock (_lock)
        {
            if (_phase != Phase.Warm) return;
            _phase = Phase.Ended;
        }
        _end.TrySetResult();
    }
}

/// <summary>
/// The warm chat model of an <see cref="AIService"/> (at most one is lent at a time) and how long it stays loaded unused
/// (Swift <c>WarmModels</c>).
/// </summary>
internal sealed class WarmModels(ModelLoadGate gate)
{
    private readonly Lock _lock = new();
    private WarmModel? _current;

    /// <summary>For the holders started afterwards.</summary>
    internal TimeSpan Idle { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Ends the warm holder, only the one of <paramref name="conversation"/> when given; completes once its model is
    /// unloaded, after the question that uses it.
    /// </summary>
    internal Task QuitAsync(Guid? conversation = null)
    {
        WarmModel? holder;
        lock (_lock) holder = _current;
        if (holder is null || conversation is { } id && holder.Key.Conversation != id) return Task.CompletedTask;
        holder.Quit();
        return holder.Unloaded;
    }

    /// <summary>
    /// The generator for a question about <paramref name="key"/>: the warm holder's when it answers for it and no other
    /// owner waits for the gate, else a new holder's once it has the gate and the model (<paramref name="waiting"/>
    /// first, then <paramref name="loading"/> once it has the gate). The caller gives it back to the returned holder.
    /// </summary>
    internal async Task<(WarmModel Holder, ILocalLLMGenerator Generator)> LendAsync(
        WarmModel.ConversationModel key, ILocalLLMProvider provider, Action waiting, Action loading,
        CancellationToken cancellationToken)
    {
        WarmModel holder;
        WarmModel? replaced;
        lock (_lock)
        {
            replaced = _current;
            if (replaced?.Key == key && !gate.IsContended && replaced.Borrow() is { } generator) return (replaced, generator);
            holder = _current = new WarmModel(key, gate, Idle);
        }
        waiting();
        // At most one holder: the one replaced ends once no question needs it (a warm one at once).
        replaced?.Retire();
        holder.Start(provider, loading, replaced);
        return (holder, await holder.FirstLeaseAsync(cancellationToken));
    }
}
