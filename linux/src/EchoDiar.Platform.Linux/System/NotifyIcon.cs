using System.Text;
using EchoDiar.Platform.Interop;
using Microsoft.UI.Dispatching;
using Tmds.DBus.Protocol;
using Color = Windows.UI.Color;

// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

/// <summary>An item of <see cref="NotifyIcon"/>'s menu; <see cref="Text"/> null is a separator.</summary>
/// <param name="Text">The title; an "&amp;" or "_" shows as itself (no access key).</param>
/// <param name="Click">Runs after the menu closed, on the UI thread (see <see cref="NotifyIcon"/>).</param>
/// <param name="Submenu">Items of a submenu; <paramref name="Click"/> is then unused.</param>
public sealed record NotifyIconMenuItem(
    string? Text, Action? Click = null, bool Enabled = true, bool Checked = false, IReadOnlyList<NotifyIconMenuItem>? Submenu = null)
{
    public static NotifyIconMenuItem Separator { get; } = new((string?)null);
}

/// <summary>What <see cref="NotifyIcon"/> shows.</summary>
public enum NotifyIconGlyph
{
    /// <summary>The icon file given to the constructor.</summary>
    Logo,

    /// <summary>The logo with a dot at the bottom-right (macOS recordingLogo).</summary>
    Record,

    /// <summary>The logo with a dot holding two white bars at the bottom-right (macOS pausedLogo).</summary>
    Pause,

    /// <summary>The logo with a dot holding three white level bars at the bottom-right (macOS processingLogo, not animated).</summary>
    Processing,
}

/// <summary>
/// The tray icon (spikes/decisions.md 1.4): a StatusNotifierItem (<c>org.kde.StatusNotifierItem</c>, at
/// <c>/StatusNotifierItem</c> under the name <c>org.kde.StatusNotifierItem-&lt;pid&gt;-&lt;n&gt;</c>) registered with the
/// <c>org.kde.StatusNotifierWatcher</c>, and its menu as a <c>com.canonical.dbusmenu</c> at <c>/MenuBar</c>, on the shared
/// session connection. Stock Ubuntu's AppIndicator extension (<c>ubuntu-appindicators@ubuntu.com</c>) and KDE host them.
/// A left click (<c>Activate</c>) raises <see cref="Clicked"/>; the host opens the menu itself (a right click), which
/// <see cref="MenuItems"/> builds when the host asks for it: as the menu opens (<c>AboutToShow</c>, or the root's
/// <c>opened</c> event) a changed menu is announced (<c>LayoutUpdated</c>) and the host fetches it (<c>GetLayout</c>).
/// A pick (the <c>clicked</c> event, after the host closed the menu) runs that item's click. The icon is the .ico's
/// frames up to 64 px as <c>IconPixmap</c> (with the glyph's badge), the hover text is the <c>ToolTip</c>.
/// <para>
/// No host (stock GNOME without the extension, checked in the constructor for at most 1 s): the constructor throws, the
/// Windows failure path, so the App runs without a tray (its window's close quits, and it shows at login); a host that
/// appears later gets no icon. A host that restarts while the icon exists gets it again (as Windows' "TaskbarCreated").
/// </para>
/// <para>
/// LINUX-PERMANENT: <see cref="SessionEnding"/> comes from gnome-session (<see cref="GnomeSessionClient"/>), not from
/// the icon's window as on Windows.
/// </para>
/// <para>
/// Threading: create, use and <see cref="Dispose"/> on the UI thread. Events, menu builds and clicks run on that thread
/// (posted through its <see cref="DispatcherQueue"/> from the D-Bus thread, so after the host closed the menu): a
/// handler that throws is logged. Nothing is logged of the menu's or the tooltip's text.
/// </para>
/// </summary>
public sealed class NotifyIcon : IDisposable
{
    private const string WatcherName = "org.kde.StatusNotifierWatcher";
    private const string WatcherPath = "/StatusNotifierWatcher";
    private const string ItemInterface = "org.kde.StatusNotifierItem";
    private const string ItemPath = "/StatusNotifierItem";
    private const string MenuInterface = "com.canonical.dbusmenu";
    private const string MenuPath = "/MenuBar";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";

    /// <summary>Windows' szTip holds 127 characters: the same cut here.</summary>
    private const int MaxTooltip = 127;

    /// <summary>The sizes drawn when the .ico gave no frame (a transparent logo, the badge alone).</summary>
    private static readonly int[] FallbackSizes = [16, 22, 24, 32, 48];

    private static readonly TimeSpan CallWait = TimeSpan.FromSeconds(5);

    /// <summary>How long the constructor waits to learn whether a tray host exists.</summary>
    private static readonly TimeSpan HostWait = TimeSpan.FromSeconds(1);

    /// <summary>The wait before registering with a watcher that just (re)started, so it is ready.</summary>
    private static readonly TimeSpan RestartWait = TimeSpan.FromSeconds(1);

    private static int s_count;

    private readonly int _threadId;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action<string>? _log;
    private readonly string _busName;
    private readonly SortedDictionary<int, uint[]> _logo;
    private readonly CancellationTokenSource _stop = new();
    private readonly GnomeSessionClient _session;

    /// <summary>Guards the fields the D-Bus thread reads: the connection, the tooltip, the pixmap and the menu.</summary>
    private readonly Lock _lock = new();

    private DBusConnection? _connection;
    private string _tooltip;
    private VariantValue _pixmap;

    /// <summary>The menu the host got last (<c>GetLayout</c>): picks are looked up in it.</summary>
    private MenuLayout? _served;

    /// <summary>The menu announced last (served or <c>LayoutUpdated</c>), compared with the next build.</summary>
    private string? _announcedKey;

    private uint _revision;

    /// <summary>The first item id of the menu announced last, and of the next changed menu (ids are never reused).</summary>
    private int _firstId = 1;
    private int _nextFirstId = 1;

    private bool _disposed;

    /// <summary>
    /// Starts the icon on the shared session connection, on the thread pool. Throws
    /// <see cref="InvalidOperationException"/> (with no icon made) when no tray host answers within 1 s, or when called
    /// on a thread without a <see cref="DispatcherQueue"/>; a later failure is logged instead.
    /// </summary>
    /// <param name="iconPath">An .ico file whose frames are PNGs (windows/tools/make-icons.sh).</param>
    public NotifyIcon(string iconPath, string tooltip, Action<string>? log = null)
    {
        _log = log;
        _tooltip = Cut(tooltip);
        _threadId = Environment.CurrentManagedThreadId;
        _dispatcher = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("NotifyIcon needs a UI thread with a DispatcherQueue.");
        if (!HasTrayHost())
        {
            throw new InvalidOperationException($"No tray host: {WatcherName} is not on the session bus.");
        }
        _busName = $"org.kde.StatusNotifierItem-{Environment.ProcessId}-{Interlocked.Increment(ref s_count)}";
        _logo = LoadLogo(iconPath);
        _pixmap = Pixmap(NotifyIconGlyph.Logo, default);
        _session = new GnomeSessionClient(RaiseSessionEnding, Log);
        _ = Task.Run(RunAsync);
    }

    /// <summary>The icon was clicked (<c>Activate</c>). UI thread.</summary>
    public event Action? Clicked;

    /// <summary>
    /// The session ends (gnome-session's <c>EndSession</c>, after every client agreed to log out, shut down or restart):
    /// the process may be ended soon after the handler returns, so it must finish its work before; gnome-session waits
    /// for the answer, which is sent once the handlers have returned. UI thread. LINUX-PERMANENT: from gnome-session, not
    /// from the icon's window; never raised in a session without gnome-session.
    /// </summary>
    public event Action? SessionEnding;

    /// <summary>Builds the menu each time the host asks for it; null or no items: an empty menu. Called on the UI thread.</summary>
    public Func<IReadOnlyList<NotifyIconMenuItem>>? MenuItems { get; set; }

    /// <summary>The hover text, cut to 127 characters.</summary>
    public void SetTooltip(string tooltip)
    {
        CheckThread();
        tooltip = Cut(tooltip);
        lock (_lock)
        {
            if (_disposed || tooltip == _tooltip) return;
            _tooltip = tooltip;
        }
        Emit(ItemPath, ItemInterface, "NewToolTip");
    }

    /// <summary>Shows <paramref name="glyph"/>; <paramref name="fill"/> is the badge's colour (unused for the logo).</summary>
    public void SetGlyph(NotifyIconGlyph glyph, Color fill = default)
    {
        CheckThread();
        if (_disposed) return;
        var pixmap = Pixmap(glyph, fill);
        lock (_lock) _pixmap = pixmap;
        Emit(ItemPath, ItemInterface, "NewIcon");
    }

    /// <summary>Removes the icon (the host drops it once the bus name goes). UI thread only.</summary>
    public void Dispose()
    {
        CheckThread();
        DBusConnection? connection;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            connection = _connection;
            _connection = null;
        }
        _stop.Cancel();
        _session.Dispose();
        if (connection is null) return;
        try
        {
            connection.RemoveMethodHandler(ItemPath);
            connection.RemoveMethodHandler(MenuPath);
        }
        catch (Exception e)
        {
            Log($"could not remove the D-Bus objects ({e.Message})");
        }
        _ = ReleaseNameAsync(connection);
    }

    /// <summary>
    /// Whether <c>org.kde.StatusNotifierWatcher</c> has an owner, asked on the session bus with at most 1 s of wait; false
    /// without a session bus or an answer. A late failure is observed, so it does not reach UnobservedTaskException.
    /// </summary>
    private static bool HasTrayHost()
    {
        var check = Task.Run(async () =>
        {
            var connection = await DBus.SessionAsync().ConfigureAwait(false);
            return await connection.CallMethodAsync(DBus.Build(connection, (ref MessageWriter writer) =>
                {
                    writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus",
                        "NameHasOwner", "s", MessageFlags.None);
                    writer.WriteString(WatcherName);
                }),
                (Message m, object? _) => m.GetBodyReader().ReadBool(), null).ConfigureAwait(false);
        });
        _ = check.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
        try
        {
            return check.Wait(HostWait) && check.Result;
        }
        catch (AggregateException)
        {
            return false;
        }
    }

    /// <summary>
    /// Raises <see cref="SessionEnding"/> on the UI thread for <see cref="GnomeSessionClient"/>: the task completes once
    /// the handlers have returned (at once when the UI thread can't be reached). A handler that throws is logged.
    /// </summary>
    private Task RaiseSessionEnding()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = _dispatcher.TryEnqueue(() =>
        {
            try
            {
                if (!_disposed) SessionEnding?.Invoke();
            }
            catch (Exception e)
            {
                Log($"a session-end handler failed ({e.GetType().Name}: {e.Message})");
            }
            finally
            {
                done.TrySetResult();
            }
        });
        if (!posted)
        {
            Log("could not reach the UI thread for the session's end");
            done.TrySetResult();
        }
        return done.Task;
    }

    private static string Cut(string tooltip) => tooltip.Length > MaxTooltip ? tooltip[..MaxTooltip] : tooltip;

    private void CheckThread()
    {
        if (Environment.CurrentManagedThreadId != _threadId)
        {
            throw new InvalidOperationException("NotifyIcon must be used on the thread that created it.");
        }
    }

    private void Log(string message) => _log?.Invoke($"notify icon: {message}");

    private SortedDictionary<int, uint[]> LoadLogo(string path)
    {
        try
        {
            var frames = NotifyIconPixels.ReadIco(path);
            if (frames.Count == 0) Log($"no PNG frame in {Path.GetFileName(path)}");
            return frames;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"could not read {Path.GetFileName(path)} ({e.GetType().Name})");
            return [];
        }
    }

    /// <summary>The <c>IconPixmap</c> value (<c>a(iiay)</c>): every logo frame with the glyph's badge.</summary>
    private VariantValue Pixmap(NotifyIconGlyph glyph, Color fill)
    {
        var images = new Array<Struct<int, int, Array<byte>>>();
        IEnumerable<(int Size, uint[] Pixels)> frames = _logo.Count > 0
            ? _logo.Select(frame => (frame.Key, frame.Value))
            : FallbackSizes.Select(size => (size, Array.Empty<uint>()));
        foreach (var (size, logo) in frames)
        {
            var pixels = NotifyIconPixels.GlyphPixels(logo, glyph, fill, size);
            images.Add(Struct.Create(size, size, new Array<byte>(NotifyIconPixels.ToNetworkArgb(pixels))));
        }
        return images.AsVariantValue();
    }

    // ---- Registration (thread pool) ----

    private async Task RunAsync()
    {
        DBusConnection connection;
        try
        {
            connection = await DBus.SessionAsync().ConfigureAwait(false);
            lock (_lock)
            {
                if (_disposed) return;
                connection.AddMethodHandler(new ItemObject(this));
                connection.AddMethodHandler(new MenuObject(this));
                _connection = connection;
            }
            await connection.RequestNameAsync(_busName, RequestNameOptions.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"no tray icon: the session bus failed ({e.Message})");
            return;
        }
        await _session.StartAsync(connection).ConfigureAwait(false);
        lock (_lock)
        {
            // Disposed while the name was requested: Dispose released nothing yet.
            if (_disposed)
            {
                _ = ReleaseNameAsync(connection);
                return;
            }
        }
        try
        {
            using var watcher = await connection.WatchNameOwnerAsync(WatcherName).ConfigureAwait(false);
            var loggedMissing = false;
            var first = true;
            while (true)
            {
                var owner = watcher.GetCurrentOwner();
                if (owner is null)
                {
                    if (!loggedMissing)
                    {
                        Log($"no {WatcherName} on the session bus (no tray host): no icon until one starts");
                        loggedMissing = true;
                    }
                    owner = await watcher.WaitForOwnerAsync(_stop.Token).ConfigureAwait(false);
                    await Task.Delay(RestartWait, _stop.Token).ConfigureAwait(false);
                }
                else if (!first)
                {
                    await Task.Delay(RestartWait, _stop.Token).ConfigureAwait(false);
                }
                first = false;
                await RegisterAsync(connection).ConfigureAwait(false);
                // A restarted host (GNOME Shell, the extension turned off and on) has forgotten the item: register again.
                using var changed = CancellationTokenSource.CreateLinkedTokenSource(
                    watcher.GetOwnerChangedCancellationToken(owner), _stop.Token);
                try
                {
                    await Task.Delay(Timeout.Infinite, changed.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
                {
                    // The watcher's owner changed or went away.
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // Disposed.
        }
        catch (Exception e)
        {
            Log($"stopped watching for a tray host ({e.Message})");
        }
    }

    private async Task RegisterAsync(DBusConnection connection)
    {
        try
        {
            await connection.CallMethodAsync(DBus.Build(connection, (ref MessageWriter writer) =>
            {
                writer.WriteMethodCallHeader(WatcherName, WatcherPath, WatcherName, "RegisterStatusNotifierItem", "s",
                    MessageFlags.None);
                writer.WriteString(_busName);
            })).WaitAsync(CallWait).ConfigureAwait(false);
            Log("registered with the tray host");
        }
        catch (Exception e)
        {
            Log($"RegisterStatusNotifierItem failed ({e.Message})");
        }
    }

    private async Task ReleaseNameAsync(DBusConnection connection)
    {
        try
        {
            await connection.ReleaseNameAsync(_busName).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"could not release {_busName} ({e.Message})");
        }
    }

    // ---- UI thread ----

    /// <summary>Runs <paramref name="action"/> on the UI thread unless the icon is disposed by then; a throw is logged.</summary>
    private void Post(Action action)
    {
        var posted = _dispatcher.TryEnqueue(() =>
        {
            if (_disposed) return;
            try
            {
                action();
            }
            catch (Exception e)
            {
                Log($"a handler failed ({e.GetType().Name}: {e.Message})");
            }
        });
        if (!posted) Log("could not reach the UI thread");
    }

    /// <summary>
    /// Answers <paramref name="context"/> from the UI thread (the D-Bus thread goes on reading messages meanwhile): a
    /// throw, or a UI thread that can't be reached, answers with an error.
    /// </summary>
    private void ReplyOnUiThread(MethodContext context, Action<MethodContext> reply)
    {
        context.DisposesAsynchronously = true;
        var posted = _dispatcher.TryEnqueue(() =>
        {
            try
            {
                reply(context);
            }
            catch (Exception e)
            {
                Log($"{context.Request.MemberAsString} failed ({e.GetType().Name}: {e.Message})");
                if (!context.ReplySent) context.ReplyError("org.freedesktop.DBus.Error.Failed", "The menu could not be built.");
            }
            finally
            {
                context.Dispose();
            }
        });
        if (posted) return;
        context.ReplyError("org.freedesktop.DBus.Error.Failed", "The UI thread is gone.");
        context.Dispose();
    }

    /// <summary>
    /// The menu as <see cref="MenuItems"/> builds it now. A menu that shows the same as the one announced last keeps its
    /// ids and becomes the served one (its clicks are the fresh ones). A changed one gets ids never used before and is
    /// announced (a new revision): a click on the older menu, which the host may still show, then finds no item instead
    /// of another one's; it becomes the served one only when <paramref name="serve"/> (a <c>GetLayout</c>). UI thread.
    /// </summary>
    private (MenuLayout Layout, bool Changed, uint Revision) BuildMenu(bool serve)
    {
        IReadOnlyList<NotifyIconMenuItem>? items = null;
        try
        {
            items = MenuItems?.Invoke();
        }
        catch (Exception e)
        {
            Log($"the menu build failed ({e.GetType().Name}: {e.Message})");
        }
        items ??= [];
        lock (_lock)
        {
            var layout = MenuLayout.Build(items, _firstId);
            var changed = layout.Key != _announcedKey;
            if (changed)
            {
                _firstId = _nextFirstId;
                layout = MenuLayout.Build(items, _firstId);
                _nextFirstId = _firstId + layout.ById.Count;
                _announcedKey = layout.Key;
                _revision++;
            }
            if (serve || !changed) _served = layout;
            return (layout, changed, _revision);
        }
    }

    /// <summary>
    /// The menu is opening: rebuilt, and announced (<c>LayoutUpdated</c>) when it differs from the one announced last.
    /// True when it changed. UI thread.
    /// </summary>
    private bool RefreshMenu()
    {
        var (_, changed, revision) = BuildMenu(serve: false);
        if (!changed) return false;
        Emit(MenuPath, MenuInterface, "LayoutUpdated", "ui", (ref MessageWriter writer) =>
        {
            writer.WriteUInt32(revision);
            writer.WriteInt32(0);
        });
        return true;
    }

    /// <summary>The menu to answer a <c>GetLayout</c> with: built now for the root, else the one served last. UI thread.</summary>
    private (uint Revision, MenuLayout Layout) ServeMenu(bool rebuild)
    {
        lock (_lock)
        {
            if (!rebuild && _served is { } served) return (_revision, served);
        }
        var (layout, _, revision) = BuildMenu(serve: true);
        return (revision, layout);
    }

    // ---- D-Bus thread ----

    private delegate void Body(ref MessageWriter writer);

    /// <summary>Sends a signal; dropped before the connection exists or after Dispose. Never throws.</summary>
    private void Emit(string path, string @interface, string member, string? signature = null, Body? body = null)
    {
        DBusConnection? connection;
        lock (_lock) connection = _disposed ? null : _connection;
        if (connection is null) return;
        try
        {
            connection.TrySendMessage(DBus.Build(connection, (ref MessageWriter writer) =>
            {
                writer.WriteSignalHeader(null, path, @interface, member, signature);
                body?.Invoke(ref writer);
            }));
        }
        catch (Exception e)
        {
            Log($"could not send {member} ({e.Message})");
        }
    }

    private VariantValue? ItemProperty(string name)
    {
        lock (_lock)
        {
            return name switch
            {
                "Category" => VariantValue.String("ApplicationStatus"),
                "Id" => VariantValue.String("echodiar"),
                "Title" => VariantValue.String("EchoDiar"),
                "Status" => VariantValue.String("Active"),
                "WindowId" => VariantValue.Int32(0),
                // Empty: the host draws IconPixmap (the badges are drawn here).
                "IconName" => VariantValue.String(""),
                "IconPixmap" => _pixmap,
                "ToolTip" => Struct.Create("", new Array<Struct<int, int, Array<byte>>>(), _tooltip, "").AsVariantValue(),
                // A left click is Activate (the main window); the host opens the menu on a right click.
                "ItemIsMenu" => VariantValue.Bool(false),
                "Menu" => VariantValue.ObjectPath(new ObjectPath(MenuPath)),
                _ => (VariantValue?)null,
            };
        }
    }

    private static readonly string[] ItemProperties =
        ["Category", "Id", "Title", "Status", "WindowId", "IconName", "IconPixmap", "ToolTip", "ItemIsMenu", "Menu"];

    private static VariantValue? MenuProperty(string name) => name switch
    {
        "Version" => VariantValue.UInt32(3),
        "TextDirection" => VariantValue.String("ltr"),
        "Status" => VariantValue.String("normal"),
        "IconThemePath" => VariantValue.Array(Array.Empty<string>()),
        _ => (VariantValue?)null,
    };

    private static readonly string[] MenuProperties = ["Version", "TextDirection", "Status", "IconThemePath"];

    /// <summary><c>org.freedesktop.DBus.Properties</c>: Get and GetAll of <paramref name="interface"/>; Set is refused.</summary>
    private static void ReplyProperties(MethodContext context, string @interface, string[] names, Func<string, VariantValue?> get)
    {
        var request = context.Request;
        switch (request.MemberAsString, request.SignatureAsString)
        {
            case ("Get", "ss"):
            {
                var reader = request.GetBodyReader();
                var asked = reader.ReadString();
                var name = reader.ReadString();
                if (asked != @interface || get(name) is not { } value)
                {
                    context.ReplyError("org.freedesktop.DBus.Error.UnknownProperty", $"No property {name}.");
                    return;
                }
                using var writer = context.CreateReplyWriter("v");
                writer.WriteVariant(value);
                context.Reply(writer.CreateMessage());
                return;
            }
            case ("GetAll", "s"):
            {
                var asked = request.GetBodyReader().ReadString();
                var all = new Dictionary<string, VariantValue>();
                if (asked == @interface)
                {
                    foreach (var name in names)
                    {
                        if (get(name) is { } value) all[name] = value;
                    }
                }
                using var writer = context.CreateReplyWriter("a{sv}");
                writer.WriteDictionary(all);
                context.Reply(writer.CreateMessage());
                return;
            }
            case ("Set", _):
                context.ReplyError("org.freedesktop.DBus.Error.PropertyReadOnly", "The properties are read-only.");
                return;
            default:
                context.ReplyUnknownMethodError();
                return;
        }
    }

    private static void ReplyIntrospection(MethodContext context, string xml)
    {
        using var writer = context.CreateReplyWriter("s");
        writer.WriteString(xml);
        context.Reply(writer.CreateMessage());
    }

    private static void ReplyEmpty(MethodContext context)
    {
        if (context.NoReplyExpected) return;
        using var writer = context.CreateReplyWriter(null);
        context.Reply(writer.CreateMessage());
    }

    private void HandleItem(MethodContext context)
    {
        var request = context.Request;
        if (context.IsDBusIntrospectRequest)
        {
            ReplyIntrospection(context, ItemXml);
            return;
        }
        if (context.IsPropertiesInterfaceRequest)
        {
            ReplyProperties(context, ItemInterface, ItemProperties, ItemProperty);
            return;
        }
        if (request.InterfaceAsString != ItemInterface)
        {
            context.ReplyUnknownMethodError();
            return;
        }
        switch (request.MemberAsString, request.SignatureAsString)
        {
            case ("Activate", "ii"):
                ReplyEmpty(context);
                Post(() => Clicked?.Invoke());
                return;
            // The host draws the menu itself, and a middle click or the wheel does nothing (as on Windows). The XDG
            // activation token is not used: the main window activates itself (X11Windows.Activate).
            case ("SecondaryActivate", "ii"):
            case ("ContextMenu", "ii"):
            case ("Scroll", "is"):
            case ("ProvideXdgActivationToken", "s"):
                ReplyEmpty(context);
                return;
            default:
                context.ReplyUnknownMethodError();
                return;
        }
    }

    private void HandleMenu(MethodContext context)
    {
        var request = context.Request;
        if (context.IsDBusIntrospectRequest)
        {
            ReplyIntrospection(context, MenuXml);
            return;
        }
        if (context.IsPropertiesInterfaceRequest)
        {
            ReplyProperties(context, MenuInterface, MenuProperties, MenuProperty);
            return;
        }
        if (request.InterfaceAsString != MenuInterface)
        {
            context.ReplyUnknownMethodError();
            return;
        }
        switch (request.MemberAsString, request.SignatureAsString)
        {
            case ("GetLayout", "iias"):
            {
                var reader = request.GetBodyReader();
                var parent = reader.ReadInt32();
                var depth = reader.ReadInt32();
                var names = reader.ReadArrayOfString();
                ReplyOnUiThread(context, c =>
                {
                    var (revision, layout) = ServeMenu(rebuild: parent == 0);
                    if (!layout.ById.TryGetValue(parent, out var node))
                    {
                        c.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", "No such menu item.");
                        return;
                    }
                    using var writer = c.CreateReplyWriter("u(ia{sv}av)");
                    writer.WriteUInt32(revision);
                    writer.WriteStructureStart();
                    writer.WriteInt32(node.Id);
                    writer.WriteDictionary(node.Filtered(names));
                    writer.WriteArray(node.ChildValues(depth, names));
                    c.Reply(writer.CreateMessage());
                });
                return;
            }
            case ("GetGroupProperties", "aias"):
            {
                var reader = request.GetBodyReader();
                var ids = reader.ReadArrayOfInt32();
                var names = reader.ReadArrayOfString();
                MenuLayout? served;
                lock (_lock) served = _served;
                using var writer = context.CreateReplyWriter("a(ia{sv})");
                var array = writer.WriteArrayStart(DBusType.Struct);
                if (served is not null)
                {
                    var nodes = ids.Length == 0
                        ? served.ById.Values
                        : ids.Select(id => served.ById.GetValueOrDefault(id)).OfType<MenuNode>();
                    foreach (var node in nodes)
                    {
                        writer.WriteStructureStart();
                        writer.WriteInt32(node.Id);
                        writer.WriteDictionary(node.Filtered(names));
                    }
                }
                writer.WriteArrayEnd(array);
                context.Reply(writer.CreateMessage());
                return;
            }
            case ("GetProperty", "is"):
            {
                var reader = request.GetBodyReader();
                var id = reader.ReadInt32();
                var name = reader.ReadString();
                MenuLayout? served;
                lock (_lock) served = _served;
                if (served?.ById.GetValueOrDefault(id) is not { } node || !node.Properties.TryGetValue(name, out var value))
                {
                    context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", "No such menu item or property.");
                    return;
                }
                using var writer = context.CreateReplyWriter("v");
                writer.WriteVariant(value);
                context.Reply(writer.CreateMessage());
                return;
            }
            case ("Event", "isvu"):
            {
                var reader = request.GetBodyReader();
                var id = reader.ReadInt32();
                var name = reader.ReadString();
                var known = OnMenuEvent(id, name);
                if (!known)
                {
                    context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", "No such menu item.");
                    return;
                }
                ReplyEmpty(context);
                return;
            }
            case ("EventGroup", "a(isvu)"):
            {
                var reader = request.GetBodyReader();
                var unknown = new List<int>();
                var end = reader.ReadArrayStart(DBusType.Struct);
                while (reader.HasNext(end))
                {
                    reader.AlignStruct();
                    var id = reader.ReadInt32();
                    var name = reader.ReadString();
                    reader.ReadVariantValue();
                    reader.ReadUInt32();
                    if (!OnMenuEvent(id, name)) unknown.Add(id);
                }
                using var writer = context.CreateReplyWriter("ai");
                writer.WriteArray(unknown.ToArray());
                context.Reply(writer.CreateMessage());
                return;
            }
            case ("AboutToShow", "i"):
            {
                var id = request.GetBodyReader().ReadInt32();
                if (id != 0)
                {
                    using var writer = context.CreateReplyWriter("b");
                    writer.WriteBool(false);
                    context.Reply(writer.CreateMessage());
                    return;
                }
                ReplyOnUiThread(context, c =>
                {
                    var changed = RefreshMenu();
                    using var writer = c.CreateReplyWriter("b");
                    writer.WriteBool(changed);
                    c.Reply(writer.CreateMessage());
                });
                return;
            }
            case ("AboutToShowGroup", "ai"):
            {
                var ids = request.GetBodyReader().ReadArrayOfInt32();
                ReplyOnUiThread(context, c =>
                {
                    int[] updated = ids.Contains(0) && RefreshMenu() ? [0] : [];
                    using var writer = c.CreateReplyWriter("aiai");
                    writer.WriteArray(updated);
                    writer.WriteArray(Array.Empty<int>());
                    c.Reply(writer.CreateMessage());
                });
                return;
            }
            default:
                context.ReplyUnknownMethodError();
                return;
        }
    }

    /// <summary>
    /// A menu event: <c>clicked</c> on an enabled item of the menu served last posts its click (the host has closed the
    /// menu); <c>opened</c> on the root refreshes the menu as <c>AboutToShow</c> does. False for an unknown item.
    /// </summary>
    private bool OnMenuEvent(int id, string name)
    {
        MenuNode? node;
        lock (_lock) node = _served?.ById.GetValueOrDefault(id);
        if (node is null) return id == 0;
        if (name == "clicked" && node.Click is { } click && node.Enabled) Post(click);
        else if (name == "opened" && id == 0) Post(() => RefreshMenu());
        return true;
    }

    private sealed class ItemObject(NotifyIcon icon) : IPathMethodHandler
    {
        public string Path => ItemPath;

        public bool HandlesChildPaths => false;

        /// <summary>D-Bus thread. Never throws: a throwing handler would close the shared connection.</summary>
        public ValueTask HandleMethodAsync(MethodContext context)
        {
            try
            {
                icon.HandleItem(context);
            }
            catch (Exception e)
            {
                icon.Log($"{context.Request.MemberAsString} failed ({e.GetType().Name}: {e.Message})");
                if (!context.ReplySent && !context.DisposesAsynchronously) context.ReplyError("org.freedesktop.DBus.Error.Failed", "The call failed.");
            }
            return default;
        }
    }

    private sealed class MenuObject(NotifyIcon icon) : IPathMethodHandler
    {
        public string Path => MenuPath;

        public bool HandlesChildPaths => false;

        /// <summary>D-Bus thread. Never throws: a throwing handler would close the shared connection.</summary>
        public ValueTask HandleMethodAsync(MethodContext context)
        {
            try
            {
                icon.HandleMenu(context);
            }
            catch (Exception e)
            {
                icon.Log($"{context.Request.MemberAsString} failed ({e.GetType().Name}: {e.Message})");
                if (!context.ReplySent && !context.DisposesAsynchronously) context.ReplyError("org.freedesktop.DBus.Error.Failed", "The call failed.");
            }
            return default;
        }
    }

    /// <summary>A dbusmenu item: its id, properties, children and click (null for the root, separators and submenus).</summary>
    private sealed class MenuNode(int id, Dictionary<string, VariantValue> properties, Action? click, bool enabled)
    {
        public int Id { get; } = id;

        public Dictionary<string, VariantValue> Properties { get; } = properties;

        public List<MenuNode> Children { get; } = [];

        public Action? Click { get; } = click;

        public bool Enabled { get; } = enabled;

        /// <summary>The properties <paramref name="names"/> asks for (all when empty).</summary>
        public Dictionary<string, VariantValue> Filtered(string[] names) =>
            names.Length == 0 ? Properties : Properties.Where(p => names.Contains(p.Key)).ToDictionary();

        /// <summary>The children as <c>av</c> of <c>(ia{sv}av)</c>, <paramref name="depth"/> levels down (-1: all).</summary>
        public VariantValue[] ChildValues(int depth, string[] names) => depth == 0
            ? []
            : Children.Select(child => Struct.Create(child.Id, new Dict<string, VariantValue>(child.Filtered(names)),
                new Array<VariantValue>(child.ChildValues(depth - 1, names))).AsVariantValue()).ToArray();
    }

    /// <summary>A built menu: the root (id 0), every item by id, and a key that changes when anything shown changes.</summary>
    private sealed class MenuLayout(MenuNode root, Dictionary<int, MenuNode> byId, string key)
    {
        public MenuNode Root { get; } = root;

        public Dictionary<int, MenuNode> ById { get; } = byId;

        public string Key { get; } = key;

        /// <summary>
        /// Ids in tree order from <paramref name="firstId"/> (the root is 0); the key does not depend on them. A submenu
        /// with no item is a plain item (as on Windows); "_" is doubled (dbusmenu's access key mark), so it shows as itself.
        /// </summary>
        public static MenuLayout Build(IReadOnlyList<NotifyIconMenuItem> items, int firstId)
        {
            var root = new MenuNode(0, new() { ["children-display"] = VariantValue.String("submenu") }, null, true);
            var byId = new Dictionary<int, MenuNode> { [0] = root };
            var key = new StringBuilder();
            var next = firstId;
            Add(root, items);
            return new MenuLayout(root, byId, key.ToString());

            void Add(MenuNode parent, IReadOnlyList<NotifyIconMenuItem> children)
            {
                key.Append('(');
                foreach (var item in children)
                {
                    var properties = new Dictionary<string, VariantValue>();
                    var submenu = item.Submenu is { Count: > 0 } ? item.Submenu : null;
                    if (item.Text is null)
                    {
                        properties["type"] = VariantValue.String("separator");
                        key.Append("-;");
                    }
                    else
                    {
                        properties["label"] = VariantValue.String(item.Text.Replace("_", "__"));
                        properties["enabled"] = VariantValue.Bool(item.Enabled);
                        if (item.Checked)
                        {
                            properties["toggle-type"] = VariantValue.String("checkmark");
                            properties["toggle-state"] = VariantValue.Int32(1);
                        }
                        if (submenu is not null) properties["children-display"] = VariantValue.String("submenu");
                        key.Append(item.Text.Length).Append(':').Append(item.Text)
                            .Append(item.Enabled ? 'e' : 'd').Append(item.Checked ? 'c' : 'u').Append(';');
                    }
                    var node = new MenuNode(next++, properties, submenu is null && item.Text is not null ? item.Click : null,
                        item.Enabled);
                    parent.Children.Add(node);
                    byId[node.Id] = node;
                    if (submenu is not null) Add(node, submenu);
                }
                key.Append(')');
            }
        }
    }

    private const string ItemXml = """
        <node>
          <interface name="org.kde.StatusNotifierItem">
            <property name="Category" type="s" access="read"/>
            <property name="Id" type="s" access="read"/>
            <property name="Title" type="s" access="read"/>
            <property name="Status" type="s" access="read"/>
            <property name="WindowId" type="i" access="read"/>
            <property name="IconName" type="s" access="read"/>
            <property name="IconPixmap" type="a(iiay)" access="read"/>
            <property name="ToolTip" type="(sa(iiay)ss)" access="read"/>
            <property name="ItemIsMenu" type="b" access="read"/>
            <property name="Menu" type="o" access="read"/>
            <method name="Activate"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
            <method name="SecondaryActivate"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
            <method name="ContextMenu"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
            <method name="Scroll"><arg name="delta" type="i" direction="in"/><arg name="orientation" type="s" direction="in"/></method>
            <method name="ProvideXdgActivationToken"><arg name="token" type="s" direction="in"/></method>
            <signal name="NewTitle"/>
            <signal name="NewIcon"/>
            <signal name="NewToolTip"/>
            <signal name="NewStatus"><arg name="status" type="s"/></signal>
          </interface>
          <interface name="org.freedesktop.DBus.Properties">
            <method name="Get"><arg type="s" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="out"/></method>
            <method name="GetAll"><arg type="s" direction="in"/><arg type="a{sv}" direction="out"/></method>
          </interface>
        </node>
        """;

    private const string MenuXml = """
        <node>
          <interface name="com.canonical.dbusmenu">
            <property name="Version" type="u" access="read"/>
            <property name="TextDirection" type="s" access="read"/>
            <property name="Status" type="s" access="read"/>
            <property name="IconThemePath" type="as" access="read"/>
            <method name="GetLayout"><arg type="i" direction="in"/><arg type="i" direction="in"/><arg type="as" direction="in"/><arg type="u" direction="out"/><arg type="(ia{sv}av)" direction="out"/></method>
            <method name="GetGroupProperties"><arg type="ai" direction="in"/><arg type="as" direction="in"/><arg type="a(ia{sv})" direction="out"/></method>
            <method name="GetProperty"><arg type="i" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="out"/></method>
            <method name="Event"><arg type="i" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="in"/><arg type="u" direction="in"/></method>
            <method name="EventGroup"><arg type="a(isvu)" direction="in"/><arg type="ai" direction="out"/></method>
            <method name="AboutToShow"><arg type="i" direction="in"/><arg type="b" direction="out"/></method>
            <method name="AboutToShowGroup"><arg type="ai" direction="in"/><arg type="ai" direction="out"/><arg type="ai" direction="out"/></method>
            <signal name="LayoutUpdated"><arg type="u"/><arg type="i"/></signal>
            <signal name="ItemsPropertiesUpdated"><arg type="a(ia{sv})"/><arg type="a(ias)"/></signal>
          </interface>
          <interface name="org.freedesktop.DBus.Properties">
            <method name="Get"><arg type="s" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="out"/></method>
            <method name="GetAll"><arg type="s" direction="in"/><arg type="a{sv}" direction="out"/></method>
          </interface>
        </node>
        """;
}
