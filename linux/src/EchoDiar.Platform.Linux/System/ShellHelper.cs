using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EchoDiar.Linux.Core.Shell;
using EchoDiar.Platform.Interop;
using Tmds.DBus.Protocol;

// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

/// <summary>Whether the GNOME Shell helper extension can be used, for the app's "GNOME helper" setting.</summary>
public enum ShellHelperState
{
    /// <summary>The first check has not finished yet.</summary>
    Checking,

    /// <summary>No GNOME Shell session, or a GNOME Shell version the extension does not list.</summary>
    Unsupported,

    /// <summary>The extension is neither in the user's nor in the system's extension folder.</summary>
    NotInstalled,

    /// <summary>Installed, not enabled (or user extensions are off, <see cref="ShellHelper.UserExtensionsOff"/>).</summary>
    Disabled,

    /// <summary>Installed and enabled, but not loaded: GNOME Shell on Wayland loads new extensions only at log in, so
    /// the user must log out and in. Also while the screen is locked (the shell turns extensions off there).</summary>
    NeedsRelogin,

    /// <summary>Loaded: requests and events work.</summary>
    Available,
}

/// <summary>
/// The app's client of the GNOME Shell helper extension (linux/gnome-extension/echodiar-helper@coprimal.dev, protocol in
/// its extension.js header and <see cref="ShellHelperContract"/>): titles and geometry of other apps' windows, the
/// window under the pointer, and global clicks, which a Wayland client cannot read itself.
/// <para>
/// One process-wide client: the extension serves one client at a time and a new connection replaces the current one.
/// The socket is held only while it is needed, since the extension polls the pointer while a client is connected: while
/// <see cref="ButtonPressed"/>, <see cref="WindowGeometryChanged"/> or <see cref="WindowClosed"/> has a handler, and for
/// 10 s after the last request. Before it trusts the socket, the server's <c>SO_PEERCRED</c> pid must be the pid owning
/// <c>org.gnome.Shell</c>; the extension in turn accepts only the process owning <c>dinh.thi.EchoDiar</c>, which the
/// single-instance service (AppInstance) claims on the shared session connection; this class never claims it. That
/// check (and the extension's exe-name check) keeps out other users and programs that do not try to pose as EchoDiar; it
/// is not a boundary against same-user code that deliberately poses as EchoDiar while the app is not running (such code
/// could also rewrite the user-installed extension itself).
/// </para>
/// <para>
/// A dropped connection (the extension's queue cap, a replaced client, the app's bus name gone, the lock screen) is
/// reopened while events have handlers: after 1, 2, 5, 10, then every 30 s, or at once when the shell reports the
/// extension active again (<c>ExtensionStateChanged</c>). An access denial or a protocol mismatch waits 60 s.
/// </para>
/// <para>
/// Threading: everything runs on the thread pool. <see cref="StateChanged"/>, <see cref="ButtonPressed"/>,
/// <see cref="WindowGeometryChanged"/> and <see cref="WindowClosed"/> are raised on a background thread (handlers dispatch
/// to the UI themselves); a handler that throws is logged. Nothing here throws into callers: an unavailable helper, a timeout or a failure is
/// null. Window titles are untrusted: never logged here.
/// </para>
/// </summary>
public static class ShellHelper
{
    /// <summary>The extension's uuid (its folder name and its entry in <c>org.gnome.shell enabled-extensions</c>).</summary>
    public const string Uuid = "echodiar-helper@coprimal.dev";

    private const string AppId = "dinh.thi.EchoDiar";
    private const string Shell = "org.gnome.Shell";
    private const string ShellPath = "/org/gnome/Shell";
    private const string ExtensionsInterface = "org.gnome.Shell.Extensions";
    private const string BusService = "org.freedesktop.DBus";
    private const string BusPath = "/org/freedesktop/DBus";
    private const string ShellSchema = "org.gnome.shell";
    private const string BundleFolder = "gnome-extension";

    // GNOME Shell's ExtensionState (misc/extensionUtils.js): ACTIVE (ENABLED before GNOME 46) and OUT_OF_DATE.
    private const double ExtensionActive = 1;
    private const double ExtensionOutOfDate = 4;

    // Where GNOME Shell looks for system extensions; not the app's XDG_DATA_DIRS, which an AppImage changes.
    private static readonly string[] SystemDataDirs = ["/usr/local/share", "/usr/share"];

    private static readonly TimeSpan BusWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HelloWait = TimeSpan.FromSeconds(5); // the extension checks the peer with 2 bus calls
    private static readonly TimeSpan RequestWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan IdleTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProcessWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan InstallWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RefusedWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    private static readonly Lock s_lock = new();
    private static ShellHelperState s_state = ShellHelperState.Checking;
    private static bool s_userExtensionsOff;
    private static bool s_started;
    private static bool s_versionMismatch;
    private static Task<ShellHelperState>? s_probe;
    private static Connection? s_connection;
    private static Task<Connection?>? s_connecting;
    private static int s_failures;
    private static long s_retryAt; // Environment.TickCount64
    private static bool s_reconnectPending;
    private static Timer? s_idle;
    private static Action<ShellButtonPressed>? s_buttonPressed;
    private static Action<ShellWindowGeometryChanged>? s_geometryChanged;
    private static Action<ShellWindowClosed>? s_windowClosed;

    /// <summary>The last known state; the first read starts the check (<see cref="ShellHelperState.Checking"/> until it
    /// ends, then <see cref="StateChanged"/>).</summary>
    public static ShellHelperState State
    {
        get
        {
            EnsureStarted();
            lock (s_lock) return s_state;
        }
    }

    /// <summary>While <see cref="State"/> is NotInstalled or Disabled: GNOME's user extensions are turned off (stock Ubuntu
    /// 26.04), so the helper stays off until they are on, which also turns on the user's other extensions. Read with the
    /// state: the last known value, never blocks.</summary>
    public static bool UserExtensionsOff
    {
        get
        {
            lock (s_lock) return s_userExtensionsOff;
        }
    }

    /// <summary>The state or <see cref="UserExtensionsOff"/> changed. Background thread.</summary>
    public static event Action<ShellHelperState>? StateChanged;

    /// <summary>Also receives this class's diagnostic lines (never titles or raw lines), e.g. the app's startup trace.
    /// Any thread; must not throw (a throw is ignored).</summary>
    public static Action<string>? Logger { get; set; }

    /// <summary>A mouse button went down anywhere on the desktop. Background thread. While it has a handler the client
    /// stays connected (the extension polls the pointer every 25 ms meanwhile): remove handlers when done.</summary>
    public static event Action<ShellButtonPressed>? ButtonPressed
    {
        add => Subscribe(() => s_buttonPressed += value);
        remove => Unsubscribe(() => s_buttonPressed -= value);
    }

    /// <summary>A normal or dialog window moved, was resized (a drag sends a stream: coalesce), or was minimized or
    /// restored. Background thread. Keeps the client connected while it has a handler, as <see cref="ButtonPressed"/>.</summary>
    public static event Action<ShellWindowGeometryChanged>? WindowGeometryChanged
    {
        add => Subscribe(() => s_geometryChanged += value);
        remove => Unsubscribe(() => s_geometryChanged -= value);
    }

    /// <summary>A normal or dialog window was closed. Background thread. Keeps the client connected while it has a
    /// handler, as <see cref="ButtonPressed"/>. An extension loaded before this event existed never sends it.</summary>
    public static event Action<ShellWindowClosed>? WindowClosed
    {
        add => Subscribe(() => s_windowClosed += value);
        remove => Unsubscribe(() => s_windowClosed -= value);
    }

    /// <summary>The normal and dialog windows, bottom to top; null when the helper is unavailable or does not answer
    /// within 2 s.</summary>
    public static async Task<IReadOnlyList<ShellWindow>?> ListWindowsAsync() =>
        await RequestAsync(ShellHelperMethod.ListWindows).ConfigureAwait(false) is ShellWindowsReply reply ? reply.Windows : null;

    /// <summary>The pointer and the window under it; null when the helper is unavailable or does not answer within 2 s.</summary>
    public static async Task<ShellPointer?> GetPointerAsync() =>
        await RequestAsync(ShellHelperMethod.GetPointer).ConfigureAwait(false) is ShellPointerReply reply ? reply.Pointer : null;

    /// <summary>Checks the state again (after the one running, if any) and returns it. Never throws.</summary>
    public static Task<ShellHelperState> RefreshAsync()
    {
        lock (s_lock)
        {
            var previous = s_probe;
            s_probe = previous is { IsCompleted: false } ? ProbeAfterAsync(previous) : Task.Run(ProbeAndApplyAsync);
            return s_probe;
        }
    }

    /// <summary>
    /// Installs the extension for this user: copies the one bundled next to the app (<c>gnome-extension/&lt;uuid&gt;</c>
    /// in the publish folder) to <c>~/.local/share/gnome-shell/extensions/&lt;uuid&gt;</c> (a system copy from the .deb
    /// is used as it is when nothing is bundled), then adds the uuid to <c>org.gnome.shell enabled-extensions</c> and
    /// removes it from <c>disabled-extensions</c> with <c>gsettings</c>, as <c>gnome-extensions enable</c> does
    /// (the shell's <c>EnableExtension</c> fails for an extension installed after log in, spike 1.7). The other entries
    /// are kept; a list that does not parse is left alone and the install fails. The state is then usually
    /// <see cref="ShellHelperState.NeedsRelogin"/>, or <see cref="ShellHelperState.Disabled"/> while user extensions are
    /// off. <paramref name="turnOnUserExtensions"/> also turns those on (<c>disable-user-extensions</c>), with the user's
    /// other enabled extensions: pass it only when the user was told. Blocks for up to about 30 s: call it off the UI
    /// thread. Returns whether it worked; <paramref name="report"/> gets one line per step. Never throws.
    /// </summary>
    public static bool Install(Action<string>? report = null, bool turnOnUserExtensions = false)
    {
        void Say(string message)
        {
            Log(message);
            report?.Invoke(message);
        }

        try
        {
            if (Wait(RefreshAsync()) == ShellHelperState.Unsupported)
            {
                Say("not installed: no GNOME Shell session, or a GNOME Shell version the extension does not support");
                return false;
            }
            var bundled = BundledFolder();
            if (bundled is not null)
            {
                var target = UserFolder();
                CopyFolder(bundled, target);
                Say($"copied the extension to {target}");
            }
            else if (InstalledFolder() is null)
            {
                Say($"not installed: no extension in {Path.Combine(AppContext.BaseDirectory, BundleFolder, Uuid)}");
                return false;
            }
            if (!EditList("enabled-extensions", add: true) || !EditList("disabled-extensions", add: false))
            {
                Say("not enabled: could not update org.gnome.shell enabled-extensions with gsettings");
                return false;
            }
            Say($"added {Uuid} to org.gnome.shell enabled-extensions");
            if (ReadUserExtensionsOff())
            {
                if (!turnOnUserExtensions)
                {
                    Say("user extensions are turned off (org.gnome.shell disable-user-extensions): turn them on in Extensions");
                }
                else if (GSettings("set", ShellSchema, "disable-user-extensions", "false") is null)
                {
                    Say("not enabled: could not turn on user extensions with gsettings");
                    return false;
                }
                else
                {
                    Say("turned on user extensions (org.gnome.shell disable-user-extensions)");
                }
            }
            var state = Wait(RefreshAsync());
            Say(state == ShellHelperState.NeedsRelogin ? "installed: log out and in to load it" : $"installed: {state}");
            return true;
        }
        catch (Exception e)
        {
            Say($"not installed: {e.Message}");
            return false;
        }
    }

    // ---- State ----

    private static void EnsureStarted()
    {
        lock (s_lock)
        {
            if (s_started) return;
            s_started = true;
        }
        _ = RefreshAsync();
        _ = Task.Run(WatchExtensionStateAsync);
    }

    private static async Task<ShellHelperState> ProbeAfterAsync(Task previous)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // ProbeAndApplyAsync never throws; nothing to do.
        }
        return await ProbeAndApplyAsync().ConfigureAwait(false);
    }

    private static async Task<ShellHelperState> ProbeAndApplyAsync()
    {
        ShellHelperState state;
        try
        {
            state = await ProbeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"no GNOME Shell session ({e.Message})");
            state = ShellHelperState.Unsupported;
        }
        SetState(state, state is ShellHelperState.NotInstalled or ShellHelperState.Disabled && ReadUserExtensionsOff());
        return state;
    }

    private static async Task<ShellHelperState> ProbeAsync()
    {
        if (SocketPath() is null) return ShellHelperState.Unsupported;
        var bus = await DBus.SessionAsync().WaitAsync(BusWait).ConfigureAwait(false);
        var version = await ShellVersionAsync(bus).WaitAsync(BusWait).ConfigureAwait(false);
        var installed = InstalledFolder();
        if ((installed ?? BundledFolder()) is not { } folder) return ShellHelperState.NotInstalled;
        if (!Supports(folder, version)) return ShellHelperState.Unsupported;
        if (installed is null) return ShellHelperState.NotInstalled;
        var loaded = await ExtensionStateAsync(bus).ConfigureAwait(false);
        if (loaded == ExtensionOutOfDate) return ShellHelperState.Unsupported;
        bool mismatch;
        lock (s_lock) mismatch = s_versionMismatch;
        if (loaded == ExtensionActive) return mismatch ? ShellHelperState.NeedsRelogin : ShellHelperState.Available;
        return IsEnabled() ? ShellHelperState.NeedsRelogin : ShellHelperState.Disabled;
    }

    private static void SetState(ShellHelperState state, bool userExtensionsOff = false)
    {
        lock (s_lock)
        {
            if (s_state == state && s_userExtensionsOff == userExtensionsOff) return;
            s_state = state;
            s_userExtensionsOff = userExtensionsOff;
        }
        Log(userExtensionsOff ? $"state {state}, user extensions off" : $"state {state}");
        Raise(StateChanged, state);
        if (state == ShellHelperState.Available) ScheduleReconnect();
    }

    /// <summary>Re-checks the state whenever the shell reports a change of this extension (enabled, disabled, the lock
    /// screen, an error).</summary>
    private static async Task WatchExtensionStateAsync()
    {
        try
        {
            var bus = await DBus.SessionAsync().WaitAsync(BusWait).ConfigureAwait(false);
            await bus.WatchSignalAsync(Shell, ShellPath, ExtensionsInterface, "ExtensionStateChanged",
                (Message m, object? _) => m.GetBodyReader().ReadString(),
                (Notification<string> notification) =>
                {
                    // D-Bus thread: never throws (RefreshAsync only starts a task).
                    if (notification.HasValue && notification.Value == Uuid) _ = RefreshAsync();
                },
                ObserverFlags.None, false, null).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"no extension state events ({e.Message})");
        }
    }

    /// <summary>Whether <paramref name="folder"/>'s metadata.json lists this shell's major version (GNOME 40+ style
    /// "50"), or this exact version.</summary>
    private static bool Supports(string folder, string shellVersion)
    {
        try
        {
            using var metadata = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "metadata.json")));
            if (!metadata.RootElement.TryGetProperty("shell-version", out var versions) ||
                versions.ValueKind != JsonValueKind.Array) return false;
            var major = shellVersion.Split('.')[0];
            foreach (var entry in versions.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { } listed) continue;
                if (listed == major || listed == shellVersion || shellVersion.StartsWith(listed + ".", StringComparison.Ordinal))
                    return true;
            }
            Log($"GNOME Shell {shellVersion} is not in the extension's shell-version");
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log($"could not read the extension's metadata.json ({e.Message})");
            return false;
        }
    }

    /// <summary>In <c>enabled-extensions</c>, not in <c>disabled-extensions</c>, and user extensions not turned off. False
    /// when gsettings cannot tell.</summary>
    private static bool IsEnabled()
    {
        if (GSettings("get", ShellSchema, "enabled-extensions") is not { } enabledText ||
            GSettingsText.ParseStringArray(enabledText) is not { } enabled || !enabled.Contains(Uuid)) return false;
        if (GSettings("get", ShellSchema, "disabled-extensions") is { } disabledText &&
            GSettingsText.ParseStringArray(disabledText) is { } disabled && disabled.Contains(Uuid)) return false;
        return !ReadUserExtensionsOff();
    }

    /// <summary>The shell then ignores all of <c>enabled-extensions</c>, also an extension in a system folder (the .deb's).
    /// False when gsettings cannot tell.</summary>
    private static bool ReadUserExtensionsOff() =>
        GSettings("get", ShellSchema, "disable-user-extensions")?.Trim() == "true";

    // ---- Requests and events ----

    private static async Task<ShellHelperMessage?> RequestAsync(ShellHelperMethod method)
    {
        try
        {
            if (await ConnectAsync().ConfigureAwait(false) is not { } connection) return null;
            try
            {
                return await connection.RequestAsync(method).ConfigureAwait(false);
            }
            finally
            {
                ScheduleIdleClose();
            }
        }
        catch (Exception e)
        {
            Log($"{method} failed ({e.Message})");
            return null;
        }
    }

    private static bool HasSubscribers =>
        s_buttonPressed is not null || s_geometryChanged is not null || s_windowClosed is not null; // under s_lock

    private static void Subscribe(Action change)
    {
        lock (s_lock) change();
        EnsureStarted();
        ScheduleReconnect();
    }

    private static void Unsubscribe(Action change)
    {
        lock (s_lock) change();
        ScheduleIdleClose();
    }

    private static void Raise<T>(Action<T>? handlers, T value)
    {
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<T>>())
        {
            try
            {
                handler(value);
            }
            catch (Exception e)
            {
                Log($"a {typeof(T).Name} handler failed: {e}");
            }
        }
    }

    private static void OnMessage(ShellHelperMessage message)
    {
        switch (message)
        {
            case ShellButtonPressed pressed:
                Action<ShellButtonPressed>? clicks;
                lock (s_lock) clicks = s_buttonPressed;
                Raise(clicks, pressed);
                break;
            case ShellWindowGeometryChanged changed:
                Action<ShellWindowGeometryChanged>? geometry;
                lock (s_lock) geometry = s_geometryChanged;
                Raise(geometry, changed);
                break;
            case ShellWindowClosed closed:
                Action<ShellWindowClosed>? closes;
                lock (s_lock) closes = s_windowClosed;
                Raise(closes, closed);
                break;
            case ShellErrorReply error:
                Log($"the helper reported {error.Error}");
                break;
            case ShellParseFailure failure:
                Log($"skipped a line from the helper ({failure.Reason})");
                break;
        }
    }

    // ---- Connection lifetime ----

    /// <summary>The open connection, or a new one; null when the helper is not available, a recent attempt failed (until
    /// its backoff ends), or this attempt failed.</summary>
    private static Task<Connection?> ConnectAsync()
    {
        EnsureStarted();
        lock (s_lock)
        {
            if (s_connection is { IsOpen: true } open) return Task.FromResult<Connection?>(open);
            if (s_connecting is { IsCompleted: false } pending) return pending;
            if (Environment.TickCount64 < s_retryAt) return Task.FromResult<Connection?>(null);
            s_connecting = Task.Run(OpenAsync);
            return s_connecting;
        }
    }

    private static async Task<Connection?> OpenAsync()
    {
        Task<ShellHelperState>? probe;
        lock (s_lock) probe = s_state == ShellHelperState.Checking ? s_probe : null;
        if (probe is not null) await probe.ConfigureAwait(false);
        lock (s_lock)
        {
            if (s_state != ShellHelperState.Available) return null; // SetState(Available) reconnects
        }
        try
        {
            if (!await OwnsAppNameAsync().ConfigureAwait(false))
                throw new RefusedException($"this process does not own {AppId} on the session bus");
            var connection = await Connection.OpenAsync(SocketPath()!).ConfigureAwait(false);
            lock (s_lock)
            {
                s_connection = connection;
                s_failures = 0;
                s_retryAt = 0;
            }
            ScheduleIdleClose(); // the last handler may have gone while this was connecting; a no-op while handlers exist
            Log("connected");
            connection.Start();
            return connection;
        }
        catch (RefusedException e)
        {
            if (e.VersionMismatch)
            {
                lock (s_lock) s_versionMismatch = true;
                SetState(ShellHelperState.NeedsRelogin);
            }
            Failed(e.Message, RefusedWait);
        }
        catch (Exception e)
        {
            Failed(e.Message, null);
            _ = RefreshAsync(); // the socket may be gone because the extension was turned off
        }
        return null;
    }

    private static void Failed(string why, TimeSpan? wait)
    {
        TimeSpan delay;
        lock (s_lock)
        {
            delay = wait ?? Backoff[Math.Min(s_failures, Backoff.Length - 1)];
            s_failures++;
            s_retryAt = Environment.TickCount64 + (long)delay.TotalMilliseconds;
        }
        Log($"not connected ({why}); next try in {delay.TotalSeconds:0} s");
        ScheduleReconnect();
    }

    /// <summary>While events have handlers, connects once the current backoff ends (at once when there is none).</summary>
    private static void ScheduleReconnect()
    {
        long wait;
        lock (s_lock)
        {
            if (!HasSubscribers || s_reconnectPending || s_connection is { IsOpen: true }) return;
            s_reconnectPending = true;
            wait = Math.Max(0, s_retryAt - Environment.TickCount64);
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(wait)).ConfigureAwait(false);
            bool wanted;
            lock (s_lock)
            {
                s_reconnectPending = false;
                wanted = HasSubscribers;
            }
            if (wanted) await ConnectAsync().ConfigureAwait(false);
        });
    }

    private static void ScheduleIdleClose()
    {
        lock (s_lock)
        {
            if (HasSubscribers || s_connection is null) return;
            s_idle ??= new Timer(_ => CloseIfIdle());
            s_idle.Change(IdleTime, Timeout.InfiniteTimeSpan);
        }
    }

    private static void CloseIfIdle()
    {
        Connection? idle;
        lock (s_lock)
        {
            if (HasSubscribers || s_connection is not { HasPending: false } connection) return;
            idle = connection;
            s_connection = null;
        }
        idle.Close("idle", deliberate: true);
    }

    private static void OnClosed(Connection connection, string why, bool deliberate)
    {
        lock (s_lock)
        {
            if (s_connection == connection) s_connection = null;
            if (!deliberate) s_retryAt = Environment.TickCount64 + (long)Backoff[0].TotalMilliseconds;
        }
        Log($"disconnected ({why})");
        if (deliberate) return;
        ScheduleReconnect();
        _ = RefreshAsync();
    }

    // ---- Bus, files, processes ----

    private static async Task<string> ShellVersionAsync(DBusConnection bus) =>
        await bus.CallMethodAsync(
            DBus.Build(bus, (ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader(Shell, ShellPath, "org.freedesktop.DBus.Properties", "Get", "ss", MessageFlags.None);
                w.WriteString(Shell);
                w.WriteString("ShellVersion");
            }),
            (Message m, object? _) => m.GetBodyReader().ReadVariantValue().GetString(),
            null).ConfigureAwait(false);

    /// <summary>The shell's state number for the extension; null when the shell does not know it (installed after log
    /// in on Wayland) or cannot say.</summary>
    private static async Task<double?> ExtensionStateAsync(DBusConnection bus)
    {
        try
        {
            var info = await bus.CallMethodAsync(
                DBus.Build(bus, (ref MessageWriter w) =>
                {
                    w.WriteMethodCallHeader(Shell, ShellPath, ExtensionsInterface, "GetExtensionInfo", "s", MessageFlags.None);
                    w.WriteString(Uuid);
                }),
                (Message m, object? _) => m.GetBodyReader().ReadDictionaryOfStringToVariantValue(),
                null).WaitAsync(BusWait).ConfigureAwait(false);
            if (!info.TryGetValue("state", out var value)) return null;
            if (value.Type == VariantValueType.Variant) value = value.GetVariantValue();
            return value.Type switch
            {
                VariantValueType.Double => value.GetDouble(),
                VariantValueType.Int32 => value.GetInt32(),
                VariantValueType.UInt32 => value.GetUInt32(),
                _ => null,
            };
        }
        catch (Exception e)
        {
            Log($"no extension info from the shell ({e.Message})");
            return null;
        }
    }

    /// <summary>Whether this process's session connection owns <see cref="AppId"/> (the extension's client check).</summary>
    private static async Task<bool> OwnsAppNameAsync()
    {
        var bus = await DBus.SessionAsync().WaitAsync(BusWait).ConfigureAwait(false);
        try
        {
            var owner = await bus.CallMethodAsync(
                DBus.Build(bus, (ref MessageWriter w) =>
                {
                    w.WriteMethodCallHeader(BusService, BusPath, BusService, "GetNameOwner", "s", MessageFlags.None);
                    w.WriteString(AppId);
                }),
                (Message m, object? _) => m.GetBodyReader().ReadString(),
                null).WaitAsync(BusWait).ConfigureAwait(false);
            return owner == bus.UniqueName;
        }
        catch (DBusErrorReplyException)
        {
            return false; // NameHasNoOwner
        }
    }

    /// <summary>The pid of the process owning <c>org.gnome.Shell</c>; 0 when it cannot be read.</summary>
    private static async Task<long> ShellPidAsync()
    {
        try
        {
            var bus = await DBus.SessionAsync().WaitAsync(BusWait).ConfigureAwait(false);
            return await bus.CallMethodAsync(
                DBus.Build(bus, (ref MessageWriter w) =>
                {
                    w.WriteMethodCallHeader(BusService, BusPath, BusService, "GetConnectionUnixProcessID", "s", MessageFlags.None);
                    w.WriteString(Shell);
                }),
                (Message m, object? _) => (long)m.GetBodyReader().ReadUInt32(),
                null).WaitAsync(BusWait).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"could not read gnome-shell's pid ({e.Message})");
            return 0;
        }
    }

    /// <summary>The socket's server pid (<c>SO_PEERCRED</c>: SOL_SOCKET 1, option 17, <c>struct ucred { pid; uid; gid; }</c>);
    /// 0 when it cannot be read.</summary>
    private static long PeerPid(Socket socket)
    {
        try
        {
            Span<byte> credentials = stackalloc byte[12];
            return socket.GetRawSocketOption(1, 17, credentials) >= 4 ? BitConverter.ToInt32(credentials) : 0;
        }
        catch (Exception e) when (e is SocketException or PlatformNotSupportedException)
        {
            return 0;
        }
    }

    private static string? SocketPath() =>
        Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime
            ? Path.Combine(runtime, "echodiar", "shell-helper.sock")
            : null;

    private static string UserFolder()
    {
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } home && Path.IsPathRooted(home)
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(data, "gnome-shell", "extensions", Uuid);
    }

    /// <summary>The installed copy GNOME Shell uses: the user's, else a system one; null when there is none.</summary>
    private static string? InstalledFolder() =>
        new[] { UserFolder() }.Concat(SystemDataDirs.Select(dir => Path.Combine(dir, "gnome-shell", "extensions", Uuid)))
            .FirstOrDefault(folder => File.Exists(Path.Combine(folder, "metadata.json")));

    private static string? BundledFolder()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, BundleFolder, Uuid);
        return File.Exists(Path.Combine(folder, "metadata.json")) ? folder : null;
    }

    private static void CopyFolder(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to, overwrite: true);
        }
    }

    /// <summary>Adds <see cref="Uuid"/> to, or removes it from, a string-list key of <c>org.gnome.shell</c>, keeping
    /// the other entries. False when the list cannot be read exactly or written.</summary>
    private static bool EditList(string key, bool add)
    {
        if (GSettings("get", ShellSchema, key) is not { } text || GSettingsText.ParseStringArray(text) is not { } list)
            return false;
        if (list.Contains(Uuid) == add) return true;
        IEnumerable<string> edited = add ? [.. list, Uuid] : list.Where(item => item != Uuid);
        return GSettings("set", ShellSchema, key, GSettingsText.FormatStringArray(edited)) is not null;
    }

    /// <summary>Runs <c>gsettings</c> (an argument list, never a shell); its output, or null when it is missing, fails
    /// or takes longer than 5 s.</summary>
    internal static string? GSettings(params string[] args)
    {
        var info = new ProcessStartInfo("gsettings")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(info);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(ProcessWait))
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException)
                {
                    // It exited meanwhile.
                }
                Log($"gsettings {args[0]} {args[2]} took too long");
                return null;
            }
            process.WaitForExit(); // Drains the redirected output.
            if (process.ExitCode == 0) return output.Result;
            Log($"gsettings {args[0]} {args[2]} failed: {error.Result.Trim()}");
            return null;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            Log($"could not run gsettings ({e.Message})");
            return null;
        }
    }

    private static ShellHelperState Wait(Task<ShellHelperState> task) =>
        task.Wait(InstallWait) ? task.Result : ShellHelperState.Checking;

    private static void Log(string message)
    {
        Debug.WriteLine($"EchoDiar: shell helper: {message}");
        try
        {
            Logger?.Invoke(message);
        }
        catch
        {
            // Diagnostics must not change what they report.
        }
    }

    /// <summary>The helper or this process refused the connection: wait longer before the next try.</summary>
    private sealed class RefusedException(string message, bool versionMismatch = false) : Exception(message)
    {
        public bool VersionMismatch { get; } = versionMismatch;
    }

    /// <summary>One verified socket connection: a reader loop and requests matched by id.</summary>
    private sealed class Connection
    {
        private readonly Socket _socket;
        private readonly ShellLineFramer _framer;
        private readonly List<byte[]> _early;
        private readonly ConcurrentDictionary<long, TaskCompletionSource<ShellHelperMessage?>> _pending = new();
        private readonly SemaphoreSlim _write = new(1, 1);
        private readonly CancellationTokenSource _closing = new();
        private long _nextId;
        private int _closed;

        private Connection(Socket socket, ShellLineFramer framer, List<byte[]> early)
        {
            _socket = socket;
            _framer = framer;
            _early = early;
        }

        public bool IsOpen => Volatile.Read(ref _closed) == 0;

        public bool HasPending => !_pending.IsEmpty;

        /// <summary>
        /// Connects, checks that the server is gnome-shell, and reads the first line before writing anything: a hello
        /// of this protocol version. Throws <see cref="RefusedException"/> for a foreign server, an access denial or
        /// another version, and other exceptions for a missing socket or a timeout.
        /// </summary>
        public static async Task<Connection> OpenAsync(string path)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                using var timeout = new CancellationTokenSource(HelloWait);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token).ConfigureAwait(false);
                var peerPid = PeerPid(socket);
                var shellPid = await ShellPidAsync().ConfigureAwait(false);
                if (!ShellHelperContract.IsTrustedServer(peerPid, shellPid))
                    throw new RefusedException($"the socket's server (pid {peerPid}) is not gnome-shell (pid {shellPid})");
                var framer = new ShellLineFramer();
                var buffer = new byte[4096];
                List<byte[]> lines;
                do
                {
                    var read = await socket.ReceiveAsync(buffer, SocketFlags.None, timeout.Token).ConfigureAwait(false);
                    if (read == 0) throw new IOException("the helper closed the connection before its hello");
                    lines = framer.Push(buffer.AsSpan(0, read));
                } while (lines.Count == 0);
                switch (ShellHelperContract.Parse(lines[0]))
                {
                    case ShellHello { Version: ShellHelperContract.ProtocolVersion }:
                        break;
                    case ShellHello hello:
                        throw new RefusedException(
                            $"the helper speaks protocol {hello.Version}, this app {ShellHelperContract.ProtocolVersion}",
                            versionMismatch: true);
                    case ShellErrorReply { Error: ShellHelperError.AccessDenied }:
                        throw new RefusedException("the helper denied access");
                    default:
                        throw new IOException("the helper's first line is not a hello");
                }
                return new Connection(socket, framer, lines.GetRange(1, lines.Count - 1));
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public void Start() => _ = Task.Run(ReadLoopAsync);

        /// <summary>The reply to <paramref name="method"/>; null on a timeout (2 s) or when the connection closes.</summary>
        public async Task<ShellHelperMessage?> RequestAsync(ShellHelperMethod method)
        {
            var id = Interlocked.Increment(ref _nextId);
            var reply = new TaskCompletionSource<ShellHelperMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = reply;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
                timeout.CancelAfter(RequestWait);
                var line = Encoding.UTF8.GetBytes(ShellHelperContract.Request(id, method));
                await _write.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    for (var sent = 0; sent < line.Length;)
                        sent += await _socket.SendAsync(line.AsMemory(sent), SocketFlags.None, timeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    _write.Release();
                }
                return await reply.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (IsOpen) Log($"{method}: no reply within {RequestWait.TotalSeconds:0} s");
                return null;
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException)
            {
                Close(e.Message, deliberate: false);
                return null;
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        /// <summary>Closes once: pending requests get null, then the client learns of it.</summary>
        public void Close(string why, bool deliberate)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            _closing.Cancel();
            _socket.Dispose();
            foreach (var pending in _pending.Values) pending.TrySetResult(null);
            OnClosed(this, why, deliberate);
        }

        private async Task ReadLoopAsync()
        {
            var why = "the helper closed the connection";
            try
            {
                foreach (var line in _early) Handle(line);
                var buffer = new byte[16 * 1024];
                while (IsOpen)
                {
                    var read = await _socket.ReceiveAsync(buffer, SocketFlags.None, _closing.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    var oversize = _framer.OversizeLines;
                    foreach (var line in _framer.Push(buffer.AsSpan(0, read))) Handle(line);
                    if (_framer.OversizeLines != oversize) Log("skipped a line longer than the protocol allows");
                }
            }
            catch (OperationCanceledException)
            {
                why = "closed";
            }
            catch (Exception e)
            {
                why = e.Message;
            }
            Close(why, deliberate: false);
        }

        private void Handle(byte[] line)
        {
            var message = ShellHelperContract.Parse(line);
            long? id = message switch
            {
                ShellWindowsReply reply => reply.Id,
                ShellPointerReply reply => reply.Id,
                ShellErrorReply { Id: { } errorId } => errorId,
                _ => null,
            };
            if (id is { } replyId)
            {
                if (_pending.TryGetValue(replyId, out var pending)) pending.TrySetResult(message);
                return;
            }
            OnMessage(message);
        }
    }
}
