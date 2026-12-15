using System.Diagnostics;
using EchoDiar.Core.Settings;
using EchoDiar.Linux.Core.Hotkeys;
using EchoDiar.Platform.Interop;
using Microsoft.UI.Dispatching;
using Tmds.DBus.Protocol;

// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

/// <summary>
/// Global shortcuts (macOS GlobalHotKey.swift) through the xdg-desktop-portal GlobalShortcuts portal: they work while
/// other apps are in front and while EchoDiar's windows are hidden. Each shortcut has an id of the caller's choice; a
/// press (the portal's <c>Activated</c>) raises <see cref="Pressed"/> with it.
/// <para>
/// Portal flow, on the thread pool: after the app's portal registration (<see cref="DBus.PortalRegistration"/>),
/// <c>CreateSession</c> and then <c>BindShortcuts</c> with every registered shortcut, each through the portal's Request
/// object and its <c>Response</c> signal. The first bind of a shortcut shows GNOME's "Add Keyboard Shortcuts" dialog;
/// later ones (and later launches) are silent, as GNOME keeps the grant per app id. A session binds only once, so a change
/// closes the session (<c>Session.Close</c>) and binds the whole set in a new one; the changes of one UI-thread turn (the
/// App registers its three shortcuts in a row) make one session. The shortcut id carries the trigger
/// (<c>1-CTRL-ALT-r</c>, only letters, digits, <c>-</c> and <c>_</c>, as GNOME stores it in dconf): GNOME keeps the trigger
/// it stored for a known id and ignores a new <c>preferred_trigger</c>, so a changed shortcut is a new id, which GNOME
/// asks about.
/// </para>
/// <para>
/// LINUX-PERMANENT: <see cref="Register"/> returns at once, before the portal answers (the dialog waits for the user).
/// It returns an error only for what is already known: a key with no layout-independent keysym, no usable portal
/// (<c>ERROR_NOT_SUPPORTED</c>, or <c>ERROR_ACCESS_DENIED</c> when the portal refuses the app for lack of an app id), or
/// this key for this id refused before (the dialog cancelled: <c>ERROR_ACCESS_DENIED</c>; the bind call failed:
/// <c>ERROR_NOT_SUPPORTED</c>). A refusal that comes later is logged, the id has no shortcut, the next
/// <see cref="Register"/> of the same key reports it, and <see cref="Refused"/> names the key bound before, if any. A
/// Cancel refuses only the keys GNOME's dialog asked about. <see cref="ErrorAlreadyRegistered"/> is never returned (GNOME
/// does not report a clash). Nothing here throws to the caller except <see cref="ObjectDisposedException"/>, as on
/// Windows.
/// </para>
/// <para>
/// Threading: create, register and <see cref="Dispose"/> on the UI thread. <see cref="Pressed"/> is raised on that thread
/// (through its <see cref="DispatcherQueue"/>); a handler that throws is logged.
/// </para>
/// </summary>
public sealed class GlobalHotKeys : IDisposable
{
    /// <summary>ERROR_HOTKEY_ALREADY_REGISTERED: another app (or another id here) has the shortcut. Never returned here.</summary>
    public const int ErrorAlreadyRegistered = 1409;

    /// <summary>ERROR_ACCESS_DENIED: the user cancelled the shortcuts dialog, or the portal refused an app with no app id.</summary>
    private const int ErrorAccessDenied = 5;

    /// <summary>ERROR_NOT_SUPPORTED: the key has no layout-independent keysym, or there is no GlobalShortcuts portal.</summary>
    private const int ErrorNotSupported = 50;

    private const string Portal = "org.freedesktop.portal.Desktop";
    private const string PortalPath = "/org/freedesktop/portal/desktop";
    private const string ShortcutsInterface = "org.freedesktop.portal.GlobalShortcuts";
    private const string RequestInterface = "org.freedesktop.portal.Request";
    private const string SessionInterface = "org.freedesktop.portal.Session";

    // The portal answers a call at once (results come with Response); a first start of xdg-desktop-portal by D-Bus
    // activation can take a few seconds.
    private static readonly TimeSpan CallWait = TimeSpan.FromSeconds(30);

    // Longer than DesktopRegistration's own waits (its xdg-mime commands, then Register).
    private static readonly TimeSpan RegistrationWait = TimeSpan.FromSeconds(20);

    /// <summary>
    /// LINUX-PERMANENT: what GNOME's dialog and its Settings list show for the App's shortcut ids (AppViewModel.HotKeys:
    /// 1 record, 2 pause, 3 mark); Windows needs no description. English: the platform layer has no string catalog.
    /// </summary>
    private static readonly Dictionary<int, string> Descriptions = new()
    {
        [1] = "Start or stop recording",
        [2] = "Pause or resume recording",
        [3] = "Mark this moment",
    };

    private readonly Action<string>? _log;
    private readonly DispatcherQueue? _dispatcher;
    private readonly CancellationTokenSource _disposing = new();
    private readonly Lock _lock = new();

    // Under _lock.
    /// <summary>The shortcuts the caller registered and not refused, by id.</summary>
    private readonly Dictionary<int, WindowsHotKey> _wanted = [];
    /// <summary>Keys the portal refused, by id, with the error <see cref="Register"/> reports for them again.</summary>
    private readonly Dictionary<int, (WindowsHotKey Key, int Error)> _refused = [];
    /// <summary>The shortcut ids GNOME bound in this process (it keeps them per app id): binding them again asks nothing.</summary>
    private readonly HashSet<string> _granted = new(StringComparer.Ordinal);
    /// <summary>The key last bound for each id in this process, for <see cref="Refused"/>.</summary>
    private readonly Dictionary<int, WindowsHotKey> _boundKeys = [];
    /// <summary>Bumped by every change of <see cref="_wanted"/>; the binder works until it has bound the latest.</summary>
    private int _generation;
    private int _boundGeneration;
    /// <summary>Set once the portal is known to be unusable: every <see cref="Register"/> returns it.</summary>
    private int _unavailable;
    /// <summary>The bound session, whose presses count; null while none is (or between two binds).</summary>
    private string? _session;
    private bool _bindPosted;
    private bool _binding;
    private IDisposable? _activatedWatch;
    /// <summary>Key repeats are no presses (as Windows' MOD_NOREPEAT).</summary>
    private readonly ShortcutPressFilter _presses = new();
    private bool _disposed;

    /// <summary>Talks to no service yet: the portal is reached at the first <see cref="Register"/>. Never throws.</summary>
    public GlobalHotKeys(Action<string>? log = null)
    {
        _log = log;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
    }

    /// <summary>A registered shortcut was pressed: its id. UI thread.</summary>
    public event Action<int>? Pressed;

    /// <summary>
    /// LINUX-PERMANENT: the keys of a <see cref="Pressed"/> shortcut are up: its id, once per press. Soon after the
    /// portal's <c>Deactivated</c>, or, as GNOME sends none when Alt goes up before the letter, once no key repeat came
    /// for longer than the user's repeat delay (<see cref="ShortcutPressFilter.ReleaseWait"/>). Never while the repeats
    /// go on. UI thread.
    /// </summary>
    public event Action<int>? Released;

    /// <summary>
    /// LINUX-PERMANENT: the portal refused a key after <see cref="Register"/> returned 0 for it (GNOME's dialog
    /// cancelled): the id, the refused key and the key bound for that id before, which GNOME binds again without asking.
    /// Only raised when there is such a key. UI thread.
    /// </summary>
    public event Action<int, WindowsHotKey, WindowsHotKey>? Refused;

    /// <summary>
    /// Replaces the shortcut <paramref name="id"/> with <paramref name="key"/>. Returns 0 (the portal binds it in the
    /// background), or a Win32-style error when it is already known that it can't be bound; the id then has no
    /// shortcut. UI thread only.
    /// </summary>
    public int Register(int id, WindowsHotKey key)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int error;
        lock (_lock)
        {
            error = _unavailable != 0 ? _unavailable
                : PortalAccelerator.ToTrigger(key.Modifiers, key.VirtualKey) is null ? ErrorNotSupported
                : _refused.TryGetValue(id, out var refused) && refused.Key == key ? refused.Error
                : 0;
            if (error == 0)
            {
                _refused.Remove(id);
                if (!_wanted.TryGetValue(id, out var current) || current != key)
                {
                    _wanted[id] = key;
                    Changed();
                }
                return 0;
            }
        }
        Unregister(id);
        return error;
    }

    /// <summary>Removes the shortcut <paramref name="id"/>, if any. UI thread only.</summary>
    public void Unregister(int id)
    {
        lock (_lock)
        {
            if (!_disposed && _wanted.Remove(id)) Changed();
        }
    }

    /// <summary>Closes the portal session (no press follows) and cancels a bind in progress. UI thread only.</summary>
    public void Dispose()
    {
        string? session;
        IDisposable? watch;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _wanted.Clear();
            session = _session;
            _session = null;
            watch = _activatedWatch;
            _activatedWatch = null;
        }
        _disposing.Cancel();
        watch?.Dispose();
        if (session is not null) _ = Task.Run(() => CloseSessionAsync(session));
    }

    /// <summary>
    /// How Windows writes a shortcut: "Ctrl+Alt+R" (modifiers in the order Ctrl, Alt, Shift, Win); other keys by their
    /// names on a US layout ("Space", "Page Down", "Num 7", ","), any other as "Key &lt;virtual key&gt;"
    /// (<see cref="HotKeyNames"/>).
    /// </summary>
    public static string Describe(WindowsHotKey key)
    {
        var text = "";
        if ((key.Modifiers & WindowsHotKey.ModControl) != 0) text += "Ctrl+";
        if ((key.Modifiers & WindowsHotKey.ModAlt) != 0) text += "Alt+";
        if ((key.Modifiers & WindowsHotKey.ModShift) != 0) text += "Shift+";
        if ((key.Modifiers & WindowsHotKey.ModWin) != 0) text += "Win+";
        return text + HotKeyNames.KeyName(key.VirtualKey);
    }

    /// <summary>
    /// Under <see cref="_lock"/>: the wanted set changed. The bind starts on the next UI-thread turn, so the changes of
    /// this one make a single session.
    /// </summary>
    private void Changed()
    {
        _generation++;
        if (_bindPosted) return;
        _bindPosted = true;
        if (_dispatcher is null || !_dispatcher.TryEnqueue(StartBinding)) _ = Task.Run(StartBinding);
    }

    private void StartBinding()
    {
        lock (_lock)
        {
            _bindPosted = false;
            if (_binding || _disposed) return;
            _binding = true;
        }
        _ = Task.Run(BindLoopAsync);
    }

    /// <summary>Binds until the bound set is the latest wanted one; one loop at a time. Never throws.</summary>
    private async Task BindLoopAsync()
    {
        try
        {
            await WaitForRegistrationAsync().ConfigureAwait(false);
            while (true)
            {
                int generation;
                KeyValuePair<int, WindowsHotKey>[] wanted;
                lock (_lock)
                {
                    if (_disposed || _generation == _boundGeneration)
                    {
                        _binding = false;
                        return;
                    }
                    generation = _generation;
                    wanted = [.. _wanted];
                }
                await BindAsync(generation, wanted).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            if (e is not OperationCanceledException) Log($"bind failed: {e.GetBaseException().Message}");
            lock (_lock) _binding = false;
        }
    }

    private async Task WaitForRegistrationAsync()
    {
        try
        {
            await DBus.PortalRegistration.WaitAsync(RegistrationWait, _disposing.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Log("no portal registration yet; binding anyway");
        }
    }

    /// <summary>
    /// Closes the current session, then (when <paramref name="wanted"/> is not empty) creates one and binds
    /// <paramref name="wanted"/> in it. A session that does not end up as <see cref="_session"/> is closed.
    /// </summary>
    private async Task BindAsync(int generation, KeyValuePair<int, WindowsHotKey>[] wanted)
    {
        string? previous;
        lock (_lock)
        {
            previous = _session;
            _session = null;
        }
        if (previous is not null) await CloseSessionAsync(previous).ConfigureAwait(false);
        if (wanted.Length == 0)
        {
            lock (_lock) _boundGeneration = generation;
            return;
        }

        string session;
        DBusConnection connection;
        try
        {
            connection = await DBus.SessionAsync().ConfigureAwait(false);
            await WatchActivatedAsync(connection).ConfigureAwait(false);
            session = await CreateSessionAsync(connection).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            var error = IsNotAllowed(e) ? ErrorAccessDenied : ErrorNotSupported;
            Log($"no global shortcuts (error {error}): {e.GetBaseException().Message}");
            lock (_lock)
            {
                _unavailable = error;
                _wanted.Clear();
                _boundGeneration = _generation;
            }
            return;
        }

        var adopted = false;
        try
        {
            var shortcuts = wanted
                .Select(w => (
                    Id: ShortcutId(w.Key, w.Value),
                    Description: Descriptions.GetValueOrDefault(w.Key, $"EchoDiar shortcut {w.Key}"),
                    Trigger: PortalAccelerator.ToTrigger(w.Value.Modifiers, w.Value.VirtualKey)!))
                .ToArray();
            // ERROR_ACCESS_DENIED when the portal answers "not approved" (GNOME's Cancel answers 2), ERROR_NOT_SUPPORTED when
            // the call fails (an error reply, the call's time limit, a closed connection).
            int refusal;
            Dictionary<string, string>? bound;
            try
            {
                var (code, results) = await BindShortcutsAsync(connection, session, shortcuts).ConfigureAwait(false);
                // The triggers GNOME bound ("Press <ctrl><alt>r"); a shortcut the user removed in the dialog has none.
                bound = BoundTriggers(results);
                refusal = code == 0 ? 0 : ErrorAccessDenied;
                Log(bound is null
                    ? $"BindShortcuts response {code}, no readable shortcut list"
                    : $"BindShortcuts response {code}: {string.Join(", ", bound.Select(b => $"{b.Key} = {b.Value}"))}");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log($"BindShortcuts failed: {e.GetBaseException().Message}");
                bound = null;
                refusal = ErrorNotSupported;
            }
            List<(int Id, WindowsHotKey Key, WindowsHotKey Previous)> reverts = [];
            lock (_lock)
            {
                if (_disposed || generation != _generation)
                {
                    // Changed meanwhile: the loop binds the new set (asking again for what is new).
                    return;
                }
                // A Cancel refuses only what the dialog asked about: the shortcuts bound before stay wanted and are bound
                // again (silently) in a new session, so changing one shortcut and cancelling keeps the others working.
                var refused = refusal == ErrorAccessDenied ? ShortcutRefusal.Refused(shortcuts.Select(s => s.Id), _granted) : null;
                var rebind = false;
                foreach (var (id, key) in wanted)
                {
                    var shortcutId = ShortcutId(id, key);
                    if (refusal == 0 && (bound is null || bound.ContainsKey(shortcutId)))
                    {
                        _granted.Add(shortcutId);
                        _boundKeys[id] = key;
                        continue;
                    }
                    if (refused is not null && !refused.Contains(shortcutId))
                    {
                        rebind = true;
                        continue;
                    }
                    _refused[id] = (key, refusal == 0 ? ErrorAccessDenied : refusal);
                    _wanted.Remove(id);
                    // Only a refusal in GNOME's dialog: a failed call (ERROR_NOT_SUPPORTED) says nothing about the key.
                    if (refusal != ErrorNotSupported && _boundKeys.TryGetValue(id, out var before) && before != key)
                        reverts.Add((id, key, before));
                }
                _boundGeneration = generation;
                if (rebind) _generation++; // the loop binds what is left
                if (refusal == 0 && _wanted.Count > 0)
                {
                    _session = session;
                    adopted = true;
                }
            }
            foreach (var (id, key, before) in reverts)
            {
                if (_dispatcher is null || !_dispatcher.TryEnqueue(() => OnRefused(id, key, before)))
                    Log($"refusal of shortcut {id} not reported: no UI thread");
            }
        }
        finally
        {
            if (!adopted) await CloseSessionAsync(session).ConfigureAwait(false);
        }
    }

    /// <summary><c>BindShortcuts</c> of <paramref name="shortcuts"/> in <paramref name="session"/>: the response.</summary>
    private Task<(uint Code, Dictionary<string, VariantValue> Results)> BindShortcutsAsync(DBusConnection connection,
        string session, (string Id, string Description, string Trigger)[] shortcuts) =>
            RequestAsync(connection, (ref MessageWriter writer, string token) =>
            {
                writer.WriteMethodCallHeader(Portal, PortalPath, ShortcutsInterface, "BindShortcuts", "oa(sa{sv})sa{sv}",
                    MessageFlags.None);
                writer.WriteObjectPath(session);
                var array = writer.WriteArrayStart(DBusType.Struct);
                foreach (var shortcut in shortcuts)
                {
                    writer.WriteStructureStart();
                    writer.WriteString(shortcut.Id);
                    writer.WriteDictionary(new Dictionary<string, VariantValue>
                    {
                        ["description"] = VariantValue.String(shortcut.Description),
                        ["preferred_trigger"] = VariantValue.String(shortcut.Trigger),
                    });
                }
                writer.WriteArrayEnd(array);
                writer.WriteString(""); // parent_window
                writer.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = VariantValue.String(token) });
            });

    /// <summary><c>CreateSession</c>: the session's object path. Throws when there is no portal or it refuses.</summary>
    private async Task<string> CreateSessionAsync(DBusConnection connection)
    {
        var sessionToken = NewToken();
        var (code, results) = await RequestAsync(connection, (ref MessageWriter writer, string token) =>
        {
            writer.WriteMethodCallHeader(Portal, PortalPath, ShortcutsInterface, "CreateSession", "a{sv}", MessageFlags.None);
            writer.WriteDictionary(new Dictionary<string, VariantValue>
            {
                ["handle_token"] = VariantValue.String(token),
                ["session_handle_token"] = VariantValue.String(sessionToken),
            });
        }).ConfigureAwait(false);
        if (code != 0) throw new InvalidOperationException($"CreateSession answered {code}.");
        if (!results.TryGetValue("session_handle", out var handle))
            throw new InvalidOperationException("CreateSession returned no session handle.");
        // A string in the portals measured (spike 1.4), an object path in the spec.
        return handle.Type == VariantValueType.ObjectPath ? handle.GetObjectPathAsString() : handle.GetString();
    }

    /// <summary>Writes a portal call whose options carry <c>handle_token</c> = the given token.</summary>
    private delegate void RequestBody(ref MessageWriter writer, string token);

    /// <summary>
    /// Calls a portal method that returns a Request handle and waits for the request's <c>Response(u, a{sv})</c>: watched
    /// at the path the token predicts before the call, so it can't be missed. Cancelled by <see cref="Dispose"/>.
    /// </summary>
    private async Task<(uint Code, Dictionary<string, VariantValue> Results)> RequestAsync(DBusConnection connection,
        RequestBody body)
    {
        var sender = connection.UniqueName ?? throw new InvalidOperationException("no unique name on the bus");
        var token = NewToken();
        var expected = $"{PortalPath}/request/{sender.TrimStart(':').Replace('.', '_')}/{token}";
        var response = new TaskCompletionSource<(uint, Dictionary<string, VariantValue>)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = await WatchResponseAsync(connection, expected, response).ConfigureAwait(false);
        var message = DBus.Build(connection, (ref MessageWriter writer) => body(ref writer, token));
        var handle = await connection.CallMethodAsync(message,
                (Message m, object? _) => m.GetBodyReader().ReadObjectPathAsString())
            .WaitAsync(CallWait, _disposing.Token).ConfigureAwait(false);
        // A portal older than handle_token (before 0.9) picks its own request path.
        using var moved = handle == expected ? null : await WatchResponseAsync(connection, handle, response).ConfigureAwait(false);
        // No time limit: the response of BindShortcuts waits for the user in GNOME's dialog.
        return await response.Task.WaitAsync(_disposing.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Watches <c>Response(u response, a{sv} results)</c> at <paramref name="path"/>. The reader and the handler never
    /// throw (a throwing one would close the shared connection); a closed connection ends the wait as a failure.
    /// </summary>
    private static async Task<IDisposable> WatchResponseAsync(DBusConnection connection, string path,
        TaskCompletionSource<(uint, Dictionary<string, VariantValue>)> response) =>
        await connection.WatchSignalAsync<(uint, Dictionary<string, VariantValue>)>(null, path, RequestInterface, "Response",
            (Message m, object? _) =>
            {
                try
                {
                    var reader = m.GetBodyReader();
                    return (reader.ReadUInt32(), reader.ReadDictionaryOfStringToVariantValue());
                }
                catch (Exception)
                {
                    return (2u, new Dictionary<string, VariantValue>());
                }
            },
            (Notification<(uint, Dictionary<string, VariantValue>)> notification) =>
            {
                if (notification.HasValue) response.TrySetResult(notification.Value);
                else if (notification.IsCompletion)
                    response.TrySetException(new IOException("The session bus connection closed."));
            },
            ObserverFlags.EmitOnConnectionClosed, false, null).ConfigureAwait(false);

    /// <summary>
    /// Watches the portal's <c>Activated</c> and <c>Deactivated</c> signals once for this object's lifetime; each is
    /// handled on the UI thread with the time it was received (<see cref="ShortcutPressFilter"/>).
    /// </summary>
    private async Task WatchActivatedAsync(DBusConnection connection)
    {
        lock (_lock)
        {
            if (_activatedWatch is not null) return;
        }
        _ = Task.Run(ReadKeyRepeat);
        var activated = await WatchShortcutSignalAsync(connection, "Activated", OnActivated).ConfigureAwait(false);
        IDisposable deactivated;
        try
        {
            deactivated = await WatchShortcutSignalAsync(connection, "Deactivated", OnDeactivated).ConfigureAwait(false);
        }
        catch
        {
            activated.Dispose(); // the next bind watches both again
            throw;
        }
        var watch = new Watches(activated, deactivated);
        lock (_lock)
        {
            if (_activatedWatch is null && !_disposed)
            {
                _activatedWatch = watch;
                return;
            }
        }
        watch.Dispose();
    }

    /// <summary>Watches the portal signal <paramref name="member"/> (<c>o session, s shortcut_id, t, a{sv}</c>).</summary>
    private async Task<IDisposable> WatchShortcutSignalAsync(DBusConnection connection, string member,
        Action<string, string, long> onUiThread) =>
        await connection.WatchSignalAsync<(string Session, string Shortcut)>(null, PortalPath, ShortcutsInterface, member,
            (Message m, object? _) =>
            {
                try
                {
                    var reader = m.GetBodyReader();
                    return (reader.ReadObjectPathAsString(), reader.ReadString());
                }
                catch (Exception)
                {
                    return ("", "");
                }
            },
            (Notification<(string Session, string Shortcut)> notification) =>
            {
                if (!notification.HasValue) return;
                var (session, shortcut) = notification.Value;
                var received = Environment.TickCount64;
                // No UI thread (created off it, or shutting down): the signal is dropped, Pressed is UI-thread only.
                if (_dispatcher is null || !_dispatcher.TryEnqueue(() => onUiThread(session, shortcut, received)))
                    Log($"{member} of {shortcut} dropped: no UI thread");
            },
            ObserverFlags.None, false, null).ConfigureAwait(false);

    private sealed class Watches(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose()
        {
            first.Dispose();
            second.Dispose();
        }
    }

    /// <summary>UI thread: raises <see cref="Refused"/>, unless disposed meanwhile; a handler that throws is logged.</summary>
    private void OnRefused(int id, WindowsHotKey key, WindowsHotKey previous)
    {
        if (_disposed) return;
        try
        {
            Refused?.Invoke(id, key, previous);
        }
        catch (Exception e)
        {
            Log($"a refusal handler failed: {e}");
        }
    }

    /// <summary>
    /// UI thread: a press. Dropped unless it comes from the bound session, and its shortcut id names an id still
    /// registered with the same keys (a press of an id replaced or unregistered meanwhile), and when it is a key repeat
    /// (<see cref="ShortcutPressFilter"/>).
    /// </summary>
    private void OnActivated(string session, string shortcut, long received)
    {
        int id;
        lock (_lock)
        {
            if (_disposed || session != _session || ParseShortcutId(shortcut) is not { } pressed
                || !_wanted.TryGetValue(pressed.Id, out var registered) || registered != pressed.Key)
                return;
            // A key repeat while the keys are held is no new press (Windows registers with MOD_NOREPEAT).
            if (!_presses.Activated(shortcut, received)) return;
            id = pressed.Id;
        }
        // For the next check of this press and the presses after it: the user may have changed the keyboard settings.
        _ = Task.Run(ReadKeyRepeat);
        try
        {
            Pressed?.Invoke(id);
        }
        catch (Exception e)
        {
            Log($"a shortcut handler failed: {e}");
        }
        // Queued behind the repeats received while the handler ran, as the later looks are.
        if (_dispatcher?.TryEnqueue(() => CheckReleased(id, shortcut)) != true) CheckReleased(id, shortcut);
    }

    /// <summary>UI thread: the portal says <paramref name="shortcut"/> ended (<see cref="CheckReleased"/> tells the App).</summary>
    private void OnDeactivated(string session, string shortcut, long received)
    {
        lock (_lock)
        {
            if (_disposed || session != _session) return;
            _presses.Deactivated(shortcut, received);
        }
        if (ParseShortcutId(shortcut) is { } released) CheckReleased(released.Id, shortcut);
    }

    /// <summary>
    /// UI thread: raises <see cref="Released"/> once the keys of the last press are up, else looks again when they can be.
    /// Each look is queued behind the signals received before it, so a busy UI thread does not make a held key look
    /// released.
    /// </summary>
    private void CheckReleased(int id, string shortcut)
    {
        long? wait;
        lock (_lock) wait = _disposed ? null : _presses.ReleaseWait(shortcut, Environment.TickCount64);
        if (wait is null) return;
        if (wait > 0)
        {
            _ = Task.Delay(TimeSpan.FromMilliseconds(wait.Value), _disposing.Token).ContinueWith(
                _ => _dispatcher?.TryEnqueue(() => CheckReleased(id, shortcut)),
                CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            return;
        }
        try
        {
            Released?.Invoke(id);
        }
        catch (Exception e)
        {
            Log($"a shortcut release handler failed: {e}");
        }
    }

    /// <summary>The user's key repeat settings, for <see cref="ShortcutPressFilter.HeldWait"/>. Off the UI thread (runs gsettings).</summary>
    private void ReadKeyRepeat()
    {
        const string schema = "org.gnome.desktop.peripherals.keyboard";
        var wait = KeyRepeat.ReleaseWait(ShellHelper.GSettings("get", schema, "repeat"),
            ShellHelper.GSettings("get", schema, "delay"), ShellHelper.GSettings("get", schema, "repeat-interval"));
        lock (_lock) _presses.HeldWait = wait;
    }

    /// <summary>
    /// The id, then the trigger with <c>-</c> for <c>+</c> (no mapped keysym has a <c>-</c>): <c>1-CTRL-ALT-r</c>.
    /// </summary>
    private static string ShortcutId(int id, WindowsHotKey key) =>
        $"{id}-{PortalAccelerator.ToTrigger(key.Modifiers, key.VirtualKey)!.Replace('+', '-')}";

    private static (int Id, WindowsHotKey Key)? ParseShortcutId(string shortcut)
    {
        var dash = shortcut.IndexOf('-');
        if (dash <= 0 || !int.TryParse(shortcut.AsSpan(0, dash), out var id)) return null;
        if (!PortalAccelerator.TryParse(shortcut[(dash + 1)..].Replace('-', '+'), out var modifiers, out var virtualKey))
            return null;
        return (id, new WindowsHotKey { VirtualKey = virtualKey, Modifiers = modifiers });
    }

    /// <summary>
    /// The <c>shortcuts</c> of a BindShortcuts response that have a trigger: id → trigger_description. Null when the
    /// list is missing or unreadable: then every shortcut of an approved bind counts as bound.
    /// </summary>
    private static Dictionary<string, string>? BoundTriggers(Dictionary<string, VariantValue> results)
    {
        var bound = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (!results.TryGetValue("shortcuts", out var shortcuts)) return null;
            for (var i = 0; i < shortcuts.Count; i++)
            {
                var shortcut = shortcuts.GetItem(i);
                var options = shortcut.GetItem(1).GetDictionary<string, VariantValue>();
                if (options.TryGetValue("trigger_description", out var trigger))
                    bound[shortcut.GetItem(0).GetString()] = trigger.GetString();
            }
        }
        catch (Exception)
        {
            return null; // an unexpected shape (untrusted reply)
        }
        return bound;
    }

    /// <summary>Closes a portal session (its shortcuts are released). Never throws.</summary>
    private async Task CloseSessionAsync(string session)
    {
        try
        {
            await DBus.CallAsync((ref MessageWriter writer) =>
                    writer.WriteMethodCallHeader(Portal, session, SessionInterface, "Close", null, MessageFlags.None))
                .WaitAsync(CallWait).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"could not close the shortcuts session: {e.GetBaseException().Message}");
        }
    }

    private static bool IsNotAllowed(Exception e) =>
        e.GetBaseException() is DBusErrorReplyException { ErrorName: "org.freedesktop.portal.Error.NotAllowed" };

    private static string NewToken() => "echodiar_" + Guid.NewGuid().ToString("N");

    private void Log(string message)
    {
        Debug.WriteLine($"EchoDiar: global shortcuts: {message}");
        try
        {
            _log?.Invoke($"global shortcuts: {message}");
        }
        catch (Exception)
        {
            // A log must not break the caller (a D-Bus callback).
        }
    }
}
