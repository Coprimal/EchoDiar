using System.ComponentModel;
using System.Diagnostics;
using EchoDiar.Platform.Interop;
using Microsoft.UI.Dispatching;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

/// <summary>
/// Screen lock, sleep and resume (macOS SystemEventsMonitor), for the meeting end monitor; and the capture source's
/// exit (<see cref="WatchProcessExitAsync"/>). Signal-driven over D-Bus: logind's <c>PrepareForSleep</c> (system bus)
/// and GNOME's <c>org.gnome.ScreenSaver.ActiveChanged</c> (session bus); nothing polls.
/// (<see cref="PowerState"/> is the separate power saver status.)
/// <para>
/// Threading: create and <see cref="Dispose"/> on the UI thread. The events are raised on that thread (through its
/// <see cref="DispatcherQueue"/>), so handlers need no dispatch; a handler that throws is logged, not rethrown.
/// </para>
/// <para>
/// Sleep: logind suspends as soon as <c>PrepareForSleep(true)</c> is sent unless a client holds a delay lock, so this
/// holds one (<c>Inhibit("sleep", …, "delay")</c>) from the start, and releases it once the <see cref="SystemSleep"/>
/// handlers have returned; it is taken again on resume. logind waits at most <c>InhibitDelayMaxSec</c> (5 s by
/// default) for it, the counterpart of the about 2 s Windows gives.
/// </para>
/// <para>
/// A service that is missing (no system or session bus, no logind, a desktop other than GNOME) is logged and its
/// events never come: the app runs on without them. The constructor never throws.
/// </para>
/// </summary>
public sealed class SystemEvents : IDisposable
{
    /// <summary>Slack for the process's start time against <c>startedBefore</c> (as <see cref="ProcessInfo"/>).</summary>
    private static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(2);

    /// <summary>The poll interval when the process cannot be waited on.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private const string Login = "org.freedesktop.login1";
    private const string LoginPath = "/org/freedesktop/login1";
    private const string LoginManager = "org.freedesktop.login1.Manager";

    private readonly Action<string>? _log;
    private readonly DispatcherQueue? _dispatcher;
    private readonly Lock _lock = new();
    private readonly List<IDisposable> _subscriptions = [];
    private SafeFileHandle? _sleepLock;
    private volatile bool _disposed;
    private bool? _locked;

    /// <summary>Starts listening, on the thread pool; returns at once.</summary>
    public SystemEvents(Action<string>? log = null)
    {
        _log = log;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _ = Task.Run(ListenToLoginAsync);
        _ = Task.Run(ListenToScreenSaverAsync);
    }

    /// <summary>The session's screen was locked (true) or unlocked (false). UI thread.</summary>
    public event Action<bool>? ScreenLocked;

    /// <summary>The system is about to sleep or hibernate (<c>PrepareForSleep(true)</c>). UI thread; stop quickly.</summary>
    public event Action? SystemSleep;

    /// <summary>The system woke from sleep or hibernation (<c>PrepareForSleep(false)</c>). UI thread.</summary>
    public event Action? SystemResumed;

    /// <summary>Stops listening and releases the sleep lock; no event follows. UI thread.</summary>
    public void Dispose()
    {
        IDisposable[] subscriptions;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            subscriptions = [.. _subscriptions];
            _subscriptions.Clear();
            _sleepLock?.Dispose();
            _sleepLock = null;
        }
        foreach (var subscription in subscriptions) subscription.Dispose();
    }

    /// <summary>
    /// Completes when process <paramref name="pid"/> has exited: the capture source's root (sourceExited). Completes
    /// at once when the pid is not running (a zombie has exited), or runs a process started after
    /// <paramref name="startedBefore"/> (plus 2 s): a dead source's pid reused. Waits with
    /// <see cref="Process.WaitForExitAsync"/>; when that cannot be used, polls <c>/proc</c> every 2 s for the same
    /// process (same start time). Cancelled through <paramref name="cancellationToken"/>
    /// (<see cref="OperationCanceledException"/>). Any thread; completes on a thread-pool thread, so an await on the
    /// UI thread resumes there.
    /// </summary>
    /// <param name="startedBefore">When the source was picked (the recording's start): the process ran before it.</param>
    public static async Task WatchProcessExitAsync(int pid, DateTimeOffset startedBefore, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (pid <= 0) return;
        ProcStat.Entry? first;
        try
        {
            first = ProcStat.Read(pid);
            if (first is not { } stat || stat.HasExited) return; // not running
            if (ProcStat.StartTime(stat) - StartTolerance > startedBefore) return; // reused
        }
        catch (Exception e) when (e is UnauthorizedAccessException or FormatException or IOException)
        {
            first = null; // unreadable: poll below for the entry to go
        }

        if (first is { } known)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                // The pid may have been reused between the two reads: the start time names the process.
                if (ProcStat.Read(pid) is not { } again || again.StartTicks != known.StartTicks) return;
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                return; // exited meanwhile
            }
            catch (Exception e) when (e is Win32Exception or NotSupportedException or UnauthorizedAccessException or FormatException or IOException)
            {
                // Cannot be waited on: poll below.
            }
        }

        using var timer = new PeriodicTimer(PollInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                if (ProcStat.Read(pid) is not { } current || current.HasExited) return; // gone
                if (first is { } original && current.StartTicks != original.StartTicks) return; // reused
            }
            catch (Exception e) when (e is UnauthorizedAccessException or FormatException or IOException)
            {
                // Still there, unreadable: keep polling.
            }
        }
    }

    private async Task ListenToLoginAsync()
    {
        try
        {
            var connection = await DBus.SystemAsync().ConfigureAwait(false);
            var subscription = await connection.WatchSignalAsync(Login, LoginPath, LoginManager, "PrepareForSleep",
                (Message m, object? _) => m.GetBodyReader().ReadBool(),
                (Notification<bool> notification) =>
                {
                    if (notification.HasValue) OnPrepareForSleep(notification.Value);
                },
                ObserverFlags.None, false, null).ConfigureAwait(false);
            if (!Keep(subscription)) return;
            await TakeSleepLockAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"no sleep events (logind): {e.Message}");
        }
    }

    private async Task ListenToScreenSaverAsync()
    {
        try
        {
            var connection = await DBus.SessionAsync().ConfigureAwait(false);
            var subscription = await connection.WatchSignalAsync("org.gnome.ScreenSaver", "/org/gnome/ScreenSaver",
                "org.gnome.ScreenSaver", "ActiveChanged",
                (Message m, object? _) => m.GetBodyReader().ReadBool(),
                (Notification<bool> notification) =>
                {
                    if (notification.HasValue)
                    {
                        var active = notification.Value;
                        Post(() => RaiseScreenLocked(active));
                    }
                },
                ObserverFlags.None, false, null).ConfigureAwait(false);
            Keep(subscription);
        }
        catch (Exception e)
        {
            Log($"no lock events (org.gnome.ScreenSaver): {e.Message}");
        }
    }

    /// <summary>D-Bus thread. Never throws: a throwing signal handler would close the shared connection.</summary>
    private void OnPrepareForSleep(bool sleeping)
    {
        if (sleeping)
        {
            // The lock held now is released after the handlers ran, also when they could not run. Only that one: a
            // handler slower than logind's delay may end after the resume, which took a new lock.
            SafeFileHandle? held;
            lock (_lock) held = _sleepLock;
            if (!Post(() =>
                {
                    try
                    {
                        if (!_disposed) SystemSleep?.Invoke();
                    }
                    finally
                    {
                        ReleaseSleepLock(held);
                    }
                }, always: true))
            {
                ReleaseSleepLock(held);
            }
        }
        else
        {
            _ = Task.Run(TakeSleepLockAsync);
            Post(() => SystemResumed?.Invoke());
        }
    }

    /// <summary>Takes a new delay lock (replacing a held one). Logs a failure; the app then sleeps without warning.</summary>
    private async Task TakeSleepLockAsync()
    {
        try
        {
            var connection = await DBus.SystemAsync().ConfigureAwait(false);
            var handle = await connection.CallMethodAsync(
                DBus.Build(connection, (ref MessageWriter w) =>
                {
                    w.WriteMethodCallHeader(Login, LoginPath, LoginManager, "Inhibit", "ssss", MessageFlags.None);
                    w.WriteString("sleep");
                    w.WriteString("EchoDiar");
                    w.WriteString("Stopping the recording before sleep");
                    w.WriteString("delay");
                }),
                (Message m, object? _) => m.GetBodyReader().ReadHandle<SafeFileHandle>(),
                null).ConfigureAwait(false);
            if (handle is null) return;
            lock (_lock)
            {
                if (_disposed)
                {
                    handle.Dispose();
                    return;
                }
                _sleepLock?.Dispose();
                _sleepLock = handle;
            }
        }
        catch (Exception e)
        {
            Log($"no sleep delay lock (logind Inhibit): {e.Message}");
        }
    }

    private void ReleaseSleepLock(SafeFileHandle? held)
    {
        if (held is null) return;
        lock (_lock)
        {
            if (!ReferenceEquals(_sleepLock, held)) return; // already replaced (and closed) or released
            held.Dispose();
            _sleepLock = null;
        }
    }

    /// <summary>UI thread. GNOME repeats a state at times; only a change is raised.</summary>
    private void RaiseScreenLocked(bool locked)
    {
        if (_locked == locked) return;
        _locked = locked;
        ScreenLocked?.Invoke(locked);
    }

    /// <summary>Keeps a subscription until <see cref="Dispose"/>; false (and disposed) when that already ran.</summary>
    private bool Keep(IDisposable subscription)
    {
        lock (_lock)
        {
            if (!_disposed)
            {
                _subscriptions.Add(subscription);
                return true;
            }
        }
        subscription.Dispose();
        return false;
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the UI thread (inline when there is none), skipped once disposed unless
    /// <paramref name="always"/>; logs what it throws. False when it could not be queued.
    /// </summary>
    private bool Post(Action action, bool always = false)
    {
        void Run()
        {
            try
            {
                if (always || !_disposed) action();
            }
            catch (Exception e)
            {
                Log($"an event handler failed: {e}");
            }
        }

        if (_dispatcher is null)
        {
            Run();
            return true;
        }
        try
        {
            return _dispatcher.TryEnqueue(Run);
        }
        catch (Exception e)
        {
            Log($"could not reach the UI thread: {e.Message}");
            return false;
        }
    }

    private void Log(string message)
    {
        Debug.WriteLine($"EchoDiar: system events: {message}");
        try
        {
            _log?.Invoke($"system events: {message}");
        }
        catch (Exception)
        {
            // A log must not break the caller (a D-Bus callback).
        }
    }
}
