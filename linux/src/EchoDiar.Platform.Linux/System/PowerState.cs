using System.Diagnostics;
using EchoDiar.Platform.Interop;
using Tmds.DBus.Protocol;

// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

/// <summary>
/// The power saver profile (power-profiles-daemon, or tuned-ppd, on the system bus: <c>ActiveProfile</c> is
/// <c>power-saver</c>), the Linux stand-in for the Windows energy saver and the macOS Low Power Mode that defers
/// transcription. GNOME's automatic power saver switches to that profile on a low battery, as Windows turns energy
/// saver on by the battery level. Being on battery alone is not energy saver, on Windows either.
/// <para>
/// Starts off (false) and reads the profile on the thread pool, so creating it never blocks; follows its
/// <c>PropertiesChanged</c> until disposed. With no system bus or no profile service, it stays off and never raises
/// <see cref="Changed"/>; nothing here throws.
/// </para>
/// </summary>
public sealed class PowerState : IDisposable
{
    private const string PowerSaver = "power-saver";

    /// <summary>The current name first; the older name, still provided for compatibility (power-profiles-daemon 0.20+).</summary>
    private static readonly (string Service, string Path)[] Services =
    [
        ("org.freedesktop.UPower.PowerProfiles", "/org/freedesktop/UPower/PowerProfiles"),
        ("net.hadess.PowerProfiles", "/net/hadess/PowerProfiles"),
    ];

    private readonly Lock _lock = new();
    private IDisposable? _subscription;
    private volatile bool _on;
    private volatile bool _disposed;

    public PowerState() => _ = Task.Run(StartAsync);

    /// <summary>The power saver profile is active.</summary>
    public bool IsEnergySaverOn => _on;

    /// <summary>Raised on a thread-pool thread when the status changes.</summary>
    public event Action? Changed;

    public void Dispose()
    {
        IDisposable? subscription;
        lock (_lock)
        {
            _disposed = true;
            subscription = _subscription;
            _subscription = null;
        }
        subscription?.Dispose();
    }

    private async Task StartAsync()
    {
        DBusConnection connection;
        try
        {
            connection = await DBus.SystemAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Debug.WriteLine($"EchoDiar: power state: no system bus: {e.Message}");
            return;
        }
        foreach (var (service, path) in Services)
        {
            try
            {
                var profile = await ActiveProfileAsync(connection, service, path).ConfigureAwait(false);
                // Subscribed before the value is applied, so no change in between is missed; the handler only
                // schedules a read (a signal handler that throws would close the shared connection).
                var subscription = await connection.WatchPropertiesChangedAsync(
                    service, path, service,
                    (Message _, object? _) => true,
                    (Notification<bool> notification) =>
                    {
                        if (notification.HasValue) _ = RefreshAsync(connection, service, path);
                    },
                    ObserverFlags.None, false, null).ConfigureAwait(false);
                lock (_lock)
                {
                    if (_disposed)
                    {
                        subscription.Dispose();
                        return;
                    }
                    _subscription = subscription;
                }
                Apply(profile);
                return;
            }
            catch (Exception e)
            {
                // Not running or not installed (ServiceUnknown): try the other name.
                Debug.WriteLine($"EchoDiar: power state: {service}: {e.Message}");
            }
        }
    }

    private async Task RefreshAsync(DBusConnection connection, string service, string path)
    {
        try
        {
            Apply(await ActiveProfileAsync(connection, service, path).ConfigureAwait(false));
        }
        catch (Exception e)
        {
            Debug.WriteLine($"EchoDiar: power state: could not read the profile: {e.Message}");
        }
    }

    private static Task<string> ActiveProfileAsync(DBusConnection connection, string service, string path) =>
        connection.CallMethodAsync(
            DBus.Build(connection, (ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader(service, path, "org.freedesktop.DBus.Properties", "Get", "ss", MessageFlags.None);
                w.WriteString(service);
                w.WriteString("ActiveProfile");
            }),
            (Message m, object? _) => m.GetBodyReader().ReadVariantValue().GetString(),
            null);

    private void Apply(string profile)
    {
        var on = profile == PowerSaver;
        lock (_lock)
        {
            if (_disposed || _on == on) return;
            _on = on;
        }
        try
        {
            Changed?.Invoke();
        }
        catch (Exception e)
        {
            Debug.WriteLine($"EchoDiar: power state: a Changed handler failed: {e}");
        }
    }
}
