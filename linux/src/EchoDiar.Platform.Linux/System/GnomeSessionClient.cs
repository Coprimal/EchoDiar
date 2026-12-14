using EchoDiar.Platform.Interop;
using Tmds.DBus.Protocol;

// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

/// <summary>
/// LINUX-PERMANENT: the session's end for <see cref="NotifyIcon.SessionEnding"/>, which Windows gets through the icon's
/// window (WM_ENDSESSION). A gnome-session client (<c>org.gnome.SessionManager.RegisterClient</c> with the app id and
/// <c>DESKTOP_AUTOSTART_ID</c>, then the client object's <c>org.gnome.SessionManager.ClientPrivate</c> signals):
/// <c>QueryEndSession</c> is answered "yes" at once (EchoDiar never blocks a log-out, as on Windows); <c>EndSession</c>
/// runs the ending callback (the icon's <see cref="NotifyIcon.SessionEnding"/> on the UI thread) and answers once it has
/// returned; <c>Stop</c> and <c>CancelEndSession</c> need nothing. Without gnome-session (another desktop, the build
/// VMs) it logs once and does nothing. Signals are handled on the thread pool, never blocking the D-Bus thread.
/// </summary>
internal sealed class GnomeSessionClient : IDisposable
{
    private const string Service = "org.gnome.SessionManager";
    private const string ManagerPath = "/org/gnome/SessionManager";
    private const string ClientPrivate = "org.gnome.SessionManager.ClientPrivate";
    private const string AppId = "dinh.thi.EchoDiar";
    private const string AutostartVariable = "DESKTOP_AUTOSTART_ID";

    private static readonly TimeSpan CallWait = TimeSpan.FromSeconds(5);

    private readonly Func<Task> _ending;
    private readonly Action<string> _log;
    private readonly Lock _lock = new();
    private readonly List<IDisposable> _subscriptions = [];
    private DBusConnection? _connection;
    private string? _clientPath;
    private bool _ended;
    private bool _disposed;

    /// <param name="ending">Runs the session-end handlers; its task completes once they have returned.</param>
    public GnomeSessionClient(Func<Task> ending, Action<string> log)
    {
        _ending = ending;
        _log = log;
    }

    /// <summary>Registers with gnome-session on <paramref name="connection"/>; never throws.</summary>
    public async Task StartAsync(DBusConnection connection)
    {
        // Read once and cleared, so the apps EchoDiar starts don't register under its id (gnome-session's client spec).
        var startupId = Environment.GetEnvironmentVariable(AutostartVariable) ?? "";
        Environment.SetEnvironmentVariable(AutostartVariable, null);
        string clientPath;
        try
        {
            clientPath = await connection.CallMethodAsync(DBus.Build(connection, (ref MessageWriter writer) =>
                {
                    writer.WriteMethodCallHeader(Service, ManagerPath, Service, "RegisterClient", "ss", MessageFlags.None);
                    writer.WriteString(AppId);
                    writer.WriteString(startupId);
                }),
                (Message m, object? _) => m.GetBodyReader().ReadObjectPathAsString(), null)
                .WaitAsync(CallWait).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log($"no session manager client, the session's end is not seen ({e.Message})");
            return;
        }
        var subscriptions = new List<IDisposable>();
        try
        {
            subscriptions.Add(await connection.WatchSignalAsync(Service, clientPath, ClientPrivate, "QueryEndSession",
                (Message m, object? _) => m.GetBodyReader().ReadUInt32(),
                (Notification<uint> signal) =>
                {
                    if (signal.HasValue) _ = RespondAsync();
                },
                ObserverFlags.None, false, null).ConfigureAwait(false));
            subscriptions.Add(await connection.WatchSignalAsync(Service, clientPath, ClientPrivate, "EndSession",
                (Message m, object? _) => m.GetBodyReader().ReadUInt32(),
                (Notification<uint> signal) =>
                {
                    if (signal.HasValue) _ = EndAsync();
                },
                ObserverFlags.None, false, null).ConfigureAwait(false));
        }
        catch (Exception e)
        {
            _log($"session manager signals unavailable ({e.Message})");
            foreach (var subscription in subscriptions) subscription.Dispose();
            _ = UnregisterAsync(connection, clientPath);
            return;
        }
        lock (_lock)
        {
            if (!_disposed)
            {
                _connection = connection;
                _clientPath = clientPath;
                _subscriptions.AddRange(subscriptions);
                subscriptions.Clear();
            }
        }
        if (subscriptions.Count > 0)
        {
            // Disposed while registering.
            foreach (var subscription in subscriptions) subscription.Dispose();
            _ = UnregisterAsync(connection, clientPath);
            return;
        }
        _log("registered with the session manager");
    }

    /// <summary>Stops listening and unregisters, unless the session is already ending (the client goes with it).</summary>
    public void Dispose()
    {
        IDisposable[] subscriptions;
        DBusConnection? connection;
        string? clientPath;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            subscriptions = [.. _subscriptions];
            _subscriptions.Clear();
            connection = _ended ? null : _connection;
            clientPath = _clientPath;
        }
        foreach (var subscription in subscriptions) subscription.Dispose();
        if (connection is not null && clientPath is not null) _ = UnregisterAsync(connection, clientPath);
    }

    private async Task EndAsync()
    {
        lock (_lock)
        {
            if (_ended) return;
            _ended = true;
        }
        _log("the session is ending");
        try
        {
            await _ending().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log($"the session-end handler failed ({e.GetType().Name}: {e.Message})");
        }
        await RespondAsync().ConfigureAwait(false);
    }

    /// <summary><c>EndSessionResponse(true, "")</c> on the client object. Never throws.</summary>
    private async Task RespondAsync()
    {
        DBusConnection? connection;
        string? clientPath;
        lock (_lock)
        {
            connection = _connection;
            clientPath = _clientPath;
        }
        if (connection is null || clientPath is null) return;
        try
        {
            await connection.CallMethodAsync(DBus.Build(connection, (ref MessageWriter writer) =>
            {
                writer.WriteMethodCallHeader(Service, clientPath, ClientPrivate, "EndSessionResponse", "bs", MessageFlags.None);
                writer.WriteBool(true);
                writer.WriteString("");
            })).WaitAsync(CallWait).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log($"EndSessionResponse failed ({e.Message})");
        }
    }

    private async Task UnregisterAsync(DBusConnection connection, string clientPath)
    {
        try
        {
            await connection.CallMethodAsync(DBus.Build(connection, (ref MessageWriter writer) =>
            {
                writer.WriteMethodCallHeader(Service, ManagerPath, Service, "UnregisterClient", "o", MessageFlags.None);
                writer.WriteObjectPath(clientPath);
            })).WaitAsync(CallWait).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log($"UnregisterClient failed ({e.Message})");
        }
    }
}
