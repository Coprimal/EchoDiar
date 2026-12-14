using System.Diagnostics;
using EchoDiar.Linux.Core.Audio;
using EchoDiar.Platform.Interop;
using EchoDiar.Platform.SystemServices;

namespace EchoDiar.Platform.Audio;

/// <summary>
/// The one long-lived Pulse connection that <see cref="AudioSessions"/>, <see cref="AudioRouteMonitor"/> and
/// <see cref="ProcessActivityWatch"/> read the audio graph through and follow it with (the captures keep their own).
/// Created on the first query, never in a constructor; subscribed to sinks, sources, their streams and the server.
/// <para>
/// Queries are serialized and block their caller (a few milliseconds): never on the UI thread. Without a server they
/// throw an <see cref="IOException"/> at once; a failed connect is retried no sooner than a second later. When the
/// connection is lost, the next query replaces it, and while listeners exist a timer tries every 2 s.
/// </para>
/// <para>
/// Listeners get the facility of each graph event (<see cref="Pa.FacilitySink"/>...), or <see cref="ConnectionEvent"/>
/// when the connection was lost or replaced, on the Pulse mainloop thread with its lock held, or on a timer thread. A
/// listener only takes note (arms a timer) and returns: it must not query, block or throw.
/// </para>
/// </summary>
internal static class PulseGraph
{
    /// <summary>The connection was lost, or a new one was made: what was read before may be stale.</summary>
    public const int ConnectionEvent = -1;

    private const int Mask = Pa.SubscriptionMaskSink | Pa.SubscriptionMaskSource | Pa.SubscriptionMaskSinkInput
        | Pa.SubscriptionMaskSourceOutput | Pa.SubscriptionMaskServer;

    private static readonly TimeSpan ConnectBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReconnectInterval = TimeSpan.FromSeconds(2);

    private static readonly Lock Gate = new(); // the context: queries, connects and replacement
    private static readonly Lock ListenersGate = new(); // writes of s_listeners; never held while blocking
    private static readonly Timer ReconnectTimer = new(_ => Reconnect());
    private static Action<int>[] s_listeners = [];
    private static PulseContext? s_context;
    private static volatile bool s_lost;
    private static long s_retryAt;
    private static long s_connection;

    /// <summary>Counts the connections made: a query that sees another value than before runs on a new connection.</summary>
    public static long Connection => Interlocked.Read(ref s_connection);

    /// <summary>
    /// Runs <paramref name="read"/> on the connection (made or replaced first), inside the gate. Throws an
    /// <see cref="IOException"/> without a server, or when the connection is lost meanwhile.
    /// </summary>
    public static T Query<T>(Func<PulseContext, T> read)
    {
        lock (Gate)
        {
            var context = Connected();
            try
            {
                var result = read(context);
                if (s_lost) throw new IOException("The audio server connection was lost.");
                return result;
            }
            catch (IOException)
            {
                // Only a context that cannot start an operation throws there: replace it next time.
                s_lost = true;
                throw;
            }
        }
    }

    /// <summary>A stream with the host PID of its client (<see cref="AudioStreamSelection.ResolvePid"/>).</summary>
    public static AudioStream Attributed(uint index, Dictionary<string, string> props, uint client,
        Dictionary<uint, Dictionary<string, string>> clients) =>
        new(index, AudioStreamSelection.ResolvePid(props, clients.GetValueOrDefault(client)));

    /// <summary>Whether a stream of <paramref name="pid"/> belongs to the tree rooted at <paramref name="rootPid"/> now, as the captures select.</summary>
    public static bool InTree(int? pid, int rootPid) => AudioStreamSelection.InTree(pid, rootPid, ProcStat.ParentOf);

    /// <summary>Adds a listener until the result is disposed. Does not connect.</summary>
    public static IDisposable Listen(Action<int> listener)
    {
        lock (ListenersGate) s_listeners = [.. s_listeners, listener];
        return new Subscription(listener);
    }

    /// <summary>The connection, made when there is none or it was lost. Inside <see cref="Gate"/>.</summary>
    private static PulseContext Connected()
    {
        if (s_context is not null && s_lost)
        {
            s_context.Dispose(); // never on the mainloop thread: queries and the timer run elsewhere
            s_context = null;
        }
        if (s_context is not null) return s_context;
        var now = Stopwatch.GetTimestamp();
        if (now < s_retryAt) throw new IOException($"{PulseContext.NoServer}.");
        PulseContext? context = null;
        try
        {
            context = new PulseContext();
            s_lost = false; // before the handler: a failure from now on is not overwritten
            context.Failed += OnFailed;
            context.Subscribe(Mask, OnEvent);
        }
        catch (Exception e)
        {
            context?.Dispose();
            s_retryAt = now + (long)(ConnectBackoff.TotalSeconds * Stopwatch.Frequency);
            throw e as IOException ?? new IOException($"{PulseContext.NoServer}: {e.Message}", e);
        }
        s_context = context;
        // A replacement: what listeners read on the old connection may be stale, and its streams have ended.
        if (Interlocked.Increment(ref s_connection) > 1) Notify(ConnectionEvent);
        return context;
    }

    /// <summary>On the mainloop thread, lock held: only flags, notifies and arms the reconnect timer.</summary>
    private static void OnFailed()
    {
        s_lost = true;
        Notify(ConnectionEvent);
        ArmReconnect();
    }

    /// <summary>On the mainloop thread, lock held.</summary>
    private static void OnEvent(int type, uint index) => Notify(type & Pa.EventFacilityMask);

    private static void Notify(int facility)
    {
        foreach (var listener in Volatile.Read(ref s_listeners))
        {
            try
            {
                listener(facility);
            }
            catch (Exception)
            {
                // A listener must not throw; one that does must not end the mainloop thread or skip the others.
            }
        }
    }

    private static void ArmReconnect()
    {
        if (Volatile.Read(ref s_listeners).Length > 0) ReconnectTimer.Change(ReconnectInterval, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The reconnect timer (thread pool): while listeners exist and the connection is lost, tries again.</summary>
    private static void Reconnect()
    {
        if (Volatile.Read(ref s_listeners).Length == 0) return;
        try
        {
            lock (Gate) Connected(); // a new connection notifies the listeners
        }
        catch (Exception)
        {
            ArmReconnect();
        }
    }

    private sealed class Subscription(Action<int> listener) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (ListenersGate)
            {
                var index = Array.FindIndex(s_listeners, l => ReferenceEquals(l, listener));
                if (index >= 0) s_listeners = [.. s_listeners[..index], .. s_listeners[(index + 1)..]];
            }
        }
    }
}
