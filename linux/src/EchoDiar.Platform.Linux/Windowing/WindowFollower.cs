using System.Diagnostics;
using EchoDiar.Linux.Core.Shell;
using EchoDiar.Platform.Audio;
using EchoDiar.Platform.SystemServices;
using Microsoft.UI.Dispatching;
using Windows.Graphics;

namespace EchoDiar.Platform.Windowing;

/// <summary>
/// Follows the meeting window for "Attach to meeting window" (Linux twin of
/// windows/src/EchoDiar.Platform/Windowing/WindowFollower.cs): the largest visible window of the capture source's process
/// tree. A Wayland client cannot see other apps' windows, so the windows come from the GNOME Shell helper:
/// <see cref="ShellHelper.ListWindowsAsync"/> picks the target (by the helper's window id),
/// <see cref="ShellHelper.WindowGeometryChanged"/> reports it moving, resizing or being minimized, and
/// <see cref="ShellHelper.WindowClosed"/> reports it closed. Nothing polls.
/// <para>
/// LINUX-PERMANENT: the helper sends no event for a new window or a workspace switch. The target is picked again when
/// it is minimized or closed (no window left: null, as on Windows), and when another visible window of the tree moves,
/// resizes or is restored, which is how a new window is usually seen.
/// </para>
/// <para>
/// Without the helper (not installed, disabled, not loaded, another desktop) the follower is inactive: <c>onChange</c>
/// gets null once, at construction, as for a tree with no visible window, and nothing else happens.
/// </para>
/// <para>
/// Threading: create, <see cref="Stop"/> and <see cref="Dispose"/> on the UI thread. The helper raises its events on a
/// background thread; <c>onChange</c> is dispatched to the creating thread's <see cref="DispatcherQueue"/>, so it runs on
/// the UI thread as on Windows. The event handler is attached only while following, so the helper's connection can
/// idle-close after <see cref="Stop"/>. Window titles are never read or logged here.
/// </para>
/// </summary>
public sealed class WindowFollower : IDisposable
{
    /// <summary>Closed ids kept before the set starts over (a closed window is listed for a moment at most).</summary>
    private const int MaxClosed = 1024;

    private readonly Action<RectInt32?> _onChange;
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private readonly DispatcherQueue? _dispatcher;
    private readonly Action<ShellWindowGeometryChanged>? _geometryHandler;
    private readonly Action<ShellWindowClosed>? _closedHandler;
    private readonly Lock _lock = new();

    // Written by a pick (background), read by the event handler (background): replaced as a whole.
    private volatile Selection? _selection;
    private volatile bool _stopped;

    // Under _lock. Closed windows' ids: a closing window can still be listed while its close animation runs, and the
    // shell never reuses an id.
    private readonly HashSet<ulong> _closed = [];
    private bool _picking;
    private bool _pickAgain;
    private RectInt32? _pendingFrame;
    private bool _framePosted;

    // UI thread only.
    private RectInt32? _reported;
    private bool _hasReported;

    /// <summary>
    /// Starts following. <paramref name="onChange"/> gets the target window's frame (X pixels, as the pill's frame;
    /// without the shadows of client-side decorations), null while the tree has no visible window: once the helper has
    /// listed the windows, then on each change. Without the helper: null once, at once.
    /// </summary>
    /// <param name="rootPid">The capture source group's root (<c>AudioProcessGroup.RootPid</c>); its descendants count too.</param>
    public WindowFollower(int rootPid, Action<RectInt32?> onChange)
    {
        RootPid = rootPid;
        _onChange = onChange;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        // Checking: the first state check runs; ListWindowsAsync waits for it.
        if (ShellHelper.State is not (ShellHelperState.Available or ShellHelperState.Checking))
        {
            Report(null);
            return;
        }
        _geometryHandler = OnGeometryChanged;
        _closedHandler = OnWindowClosed;
        ShellHelper.WindowGeometryChanged += _geometryHandler;
        ShellHelper.WindowClosed += _closedHandler;
        RequestPick();
    }

    public int RootPid { get; }

    /// <summary>Detaches from the helper; no <c>onChange</c> call follows. UI thread only (the thread that created it).</summary>
    public void Stop()
    {
        if (Environment.CurrentManagedThreadId != _threadId)
        {
            throw new InvalidOperationException("WindowFollower must be stopped on the thread that created it.");
        }
        if (_stopped) return;
        _stopped = true;
        if (_geometryHandler is not null) ShellHelper.WindowGeometryChanged -= _geometryHandler;
        if (_closedHandler is not null) ShellHelper.WindowClosed -= _closedHandler;
    }

    public void Dispose() => Stop();

    /// <summary>The helper's event (background thread): the target moved or was minimized, or the tree may have a
    /// better target.</summary>
    private void OnGeometryChanged(ShellWindowGeometryChanged change)
    {
        if (_stopped) return;
        // No pick yet, or the last one got no answer (the helper was reconnecting): pick now that events flow.
        if (_selection is not { } selection)
        {
            RequestPick();
            return;
        }
        var window = change.Window;
        if (!Eligible(window) && PickRunning())
        {
            RequestPick(); // the running pick may be choosing the window that was just minimized
        }
        else if (selection.TargetId == window.Id)
        {
            if (Eligible(window)) PostFrame(ToXPixels(window.Rect, selection.Scale));
            else RequestPick();
        }
        else if (Eligible(window) && selection.Tree.Contains(window.Pid))
        {
            RequestPick();
        }
    }

    /// <summary>The helper's event (background thread): a window closed; when it was the target, another is picked.</summary>
    private void OnWindowClosed(ShellWindowClosed change)
    {
        if (_stopped) return;
        lock (_lock)
        {
            if (_closed.Count >= MaxClosed) _closed.Clear();
            _closed.Add(change.WindowId);
        }
        // A running pick may be choosing the window that just closed.
        if (_selection is not { } selection || selection.TargetId == change.WindowId || PickRunning()) RequestPick();
    }

    private bool PickRunning()
    {
        lock (_lock) return _picking;
    }

    /// <summary>Starts a pick, or asks the running one to run again once it ends (a drag sends a stream of events).</summary>
    private void RequestPick()
    {
        lock (_lock)
        {
            if (_picking)
            {
                _pickAgain = true;
                return;
            }
            _picking = true;
        }
        _ = Task.Run(PickLoopAsync);
    }

    private async Task PickLoopAsync()
    {
        while (true)
        {
            try
            {
                await PickAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Debug.WriteLine($"EchoDiar: could not pick the meeting window: {e.GetType().Name}");
            }
            lock (_lock)
            {
                if (!_pickAgain || _stopped)
                {
                    _picking = false;
                    return;
                }
                _pickAgain = false;
            }
        }
    }

    /// <summary>
    /// Takes the largest eligible window of the tree and reports it. When the helper does not answer (unavailable, a
    /// timeout), the current target stays; only a follower that never reported reports null.
    /// </summary>
    private async Task PickAsync()
    {
        var windows = await ShellHelper.ListWindowsAsync().ConfigureAwait(false);
        if (_stopped) return;
        if (windows is null)
        {
            Post(() =>
            {
                if (!_hasReported) Report(null);
            });
            return;
        }
        var tree = AudioSessions.Tree(RootPid, AudioSessions.Snapshot());
        var scale = X11Displays.Scale();
        ShellWindow? best = null;
        lock (_lock)
        {
            foreach (var window in windows)
            {
                if (!Eligible(window) || !tree.Contains(window.Pid) || _closed.Contains(window.Id)) continue;
                if (best is null || Area(window) > Area(best)) best = window;
            }
        }
        _selection = new Selection(best?.Id, tree, scale);
        PostFrame(best is null ? null : ToXPixels(best.Rect, scale));
    }

    /// <summary>Reports <paramref name="frame"/> on the UI thread; frames sent meanwhile replace it (one queued call).</summary>
    private void PostFrame(RectInt32? frame)
    {
        lock (_lock)
        {
            _pendingFrame = frame;
            if (_framePosted) return;
            _framePosted = true;
        }
        Post(() =>
        {
            RectInt32? latest;
            lock (_lock)
            {
                latest = _pendingFrame;
                _framePosted = false;
            }
            Report(latest);
        });
    }

    /// <summary>Runs <paramref name="action"/> on the creating thread unless stopped; inline when it has no dispatcher.</summary>
    private void Post(Action action)
    {
        if (_dispatcher is null)
        {
            if (!_stopped) action();
            return;
        }
        _dispatcher.TryEnqueue(() =>
        {
            if (!_stopped) action();
        });
    }

    private void Report(RectInt32? frame)
    {
        if (_hasReported && Nullable.Equals(frame, _reported)) return;
        _hasReported = true;
        _reported = frame;
        _onChange(frame);
    }

    /// <summary>Not minimized, with a size, and of a known process.</summary>
    private static bool Eligible(ShellWindow window) =>
        !window.Minimized && window.Pid > 0 && window.Rect.Width > 0 && window.Rect.Height > 0;

    private static long Area(ShellWindow window) => (long)window.Rect.Width * window.Rect.Height;

    /// <summary>
    /// LINUX-PERMANENT: the helper's logical pixels as X pixels (logical × <c>Xft.dpi / 96</c>, spike 1.3), the units of
    /// the pill's frame and of <see cref="PillWindowStyle.MonitorFor"/>. Edges are rounded, so adjacent rects stay adjacent.
    /// </summary>
    private static RectInt32 ToXPixels(ShellRect rect, double scale)
    {
        var left = (int)Math.Round(rect.X * scale);
        var top = (int)Math.Round(rect.Y * scale);
        var right = (int)Math.Round((rect.X + (double)rect.Width) * scale);
        var bottom = (int)Math.Round((rect.Y + (double)rect.Height) * scale);
        return new RectInt32(left, top, right - left, bottom - top);
    }

    /// <summary>The last pick: the target's helper window id (null: none), the tree's pids and the scale.</summary>
    private sealed record Selection(ulong? TargetId, HashSet<int> Tree, double Scale);
}
