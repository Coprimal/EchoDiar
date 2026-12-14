// WinAppSDK notification APIs for the Linux head (Microsoft.Windows.AppNotifications does not exist in Uno), under
// their Windows names so the linked App code compiles unchanged: org.freedesktop.Notifications over the shared session
// connection (spikes/decisions.md 1.4).

using System.Diagnostics;
using System.Globalization;
using EchoDiar.App.Services;
using EchoDiar.Platform.Interop;
using Microsoft.Windows.AppNotifications.Builder;
using Tmds.DBus.Protocol;

namespace Microsoft.Windows.AppNotifications
{
    public enum AppNotificationSetting
    {
        Enabled,
        DisabledForApplication,
        DisabledForUser,
        DisabledByGroupPolicy,
        DisabledByManifest,
        Unsupported,
    }

    /// <summary>A built notification (<see cref="AppNotificationBuilder"/>).</summary>
    public sealed class AppNotification
    {
        internal AppNotification(IReadOnlyList<string> texts, IDictionary<string, string> arguments,
            IReadOnlyList<AppNotificationButton> buttons, bool silent)
        {
            Texts = texts;
            Arguments = arguments;
            Buttons = buttons;
            Silent = silent;
        }

        public string Tag { get; set; } = "";

        public string Group { get; set; } = "";

        /// <summary>When set, the notification is closed at that time.</summary>
        public DateTimeOffset Expiration { get; set; }

        /// <summary>The first is the summary, the others the body, one per line.</summary>
        internal IReadOnlyList<string> Texts { get; }

        /// <summary>A click on the notification itself.</summary>
        internal IDictionary<string, string> Arguments { get; }

        internal IReadOnlyList<AppNotificationButton> Buttons { get; }

        internal bool Silent { get; }
    }

    public sealed class AppNotificationActivatedEventArgs
    {
        public IDictionary<string, string> Arguments { get; init; } = new Dictionary<string, string>();
    }

    /// <summary>
    /// Notifications through <c>org.freedesktop.Notifications</c>: <see cref="Show"/> sends <c>Notify</c> with the
    /// <c>desktop-entry</c> hint (so the desktop shows EchoDiar's name and icon), one action per button plus
    /// <c>default</c> for a click on the notification, and replaces the one shown under the same tag and group.
    /// <c>ActionInvoked</c> for a notification of this process raises <see cref="NotificationInvoked"/> (on a D-Bus
    /// thread) with that action's arguments. Shows and removals run one after the other, in call order.
    /// <para>
    /// <see cref="Setting"/> is <see cref="AppNotificationSetting.Enabled"/> once <see cref="Register"/> has subscribed
    /// to the signals (on the thread pool), <see cref="AppNotificationSetting.Unsupported"/> before, after
    /// <see cref="Unregister"/>, or without a session bus. A click after the app quit does nothing: the desktop does not
    /// start the app for it.
    /// </para>
    /// </summary>
    public sealed class AppNotificationManager
    {
        private const string Service = "org.freedesktop.Notifications";
        private const string ObjectPath = "/org/freedesktop/Notifications";
        private const string DefaultAction = "default";
        private const string ButtonAction = "button-";
        private const string AppId = "dinh.thi.EchoDiar";
        private static readonly TimeSpan CallWait = TimeSpan.FromSeconds(5);

        private readonly Lock _lock = new();

        /// <summary>Per notification shown by this process: its action keys and their arguments.</summary>
        private readonly Dictionary<uint, Dictionary<string, IDictionary<string, string>>> _actions = [];

        /// <summary>The notification shown under each tag and group.</summary>
        private readonly Dictionary<(string Tag, string Group), uint> _ids = [];

        private readonly List<IDisposable> _subscriptions = [];

        /// <summary>The last show or removal queued; never faults.</summary>
        private Task _last = Task.CompletedTask;

        private bool _registered;
        private volatile bool _listening;

        private AppNotificationManager()
        {
        }

        public static AppNotificationManager Default { get; } = new();

        public AppNotificationSetting Setting =>
            _listening ? AppNotificationSetting.Enabled : AppNotificationSetting.Unsupported;

        public event global::Windows.Foundation.TypedEventHandler<AppNotificationManager, AppNotificationActivatedEventArgs>?
            NotificationInvoked;

        /// <summary>Starts listening for clicks, on the thread pool; returns at once and never throws.</summary>
        public void Register()
        {
            lock (_lock)
            {
                if (_registered) return;
                _registered = true;
            }
            _ = Task.Run(ListenAsync);
        }

        /// <summary>Stops listening; no click is raised afterwards.</summary>
        public void Unregister()
        {
            IDisposable[] subscriptions;
            lock (_lock)
            {
                _registered = false;
                _listening = false;
                subscriptions = [.. _subscriptions];
                _subscriptions.Clear();
            }
            foreach (var subscription in subscriptions) subscription.Dispose();
        }

        /// <summary>Queues the notification; a failure is only logged.</summary>
        public void Show(AppNotification notification) => Enqueue(() => NotifyAsync(notification));

        /// <summary>Closes the notification shown under <paramref name="tag"/> and <paramref name="group"/>, if any.</summary>
        public global::Windows.Foundation.IAsyncAction RemoveByTagAndGroupAsync(string tag, string group) =>
            Enqueue(() => CloseAsync((tag, group), null)).AsAsyncAction();

        private async Task ListenAsync()
        {
            var subscriptions = new List<IDisposable>();
            try
            {
                var connection = await DBus.SessionAsync().ConfigureAwait(false);
                subscriptions.Add(await connection.WatchSignalAsync(Service, ObjectPath, Service, "ActionInvoked",
                    (Message m, object? _) =>
                    {
                        var reader = m.GetBodyReader();
                        return (Id: reader.ReadUInt32(), Action: reader.ReadString());
                    },
                    (Notification<(uint Id, string Action)> signal) =>
                    {
                        if (signal.HasValue) OnActionInvoked(signal.Value.Id, signal.Value.Action);
                    },
                    ObserverFlags.None, false, null).ConfigureAwait(false));
                subscriptions.Add(await connection.WatchSignalAsync(Service, ObjectPath, Service, "NotificationClosed",
                    (Message m, object? _) => m.GetBodyReader().ReadUInt32(),
                    (Notification<uint> signal) =>
                    {
                        if (signal.HasValue) Forget(signal.Value);
                    },
                    ObserverFlags.None, false, null).ConfigureAwait(false));
            }
            catch (Exception e)
            {
                Log($"no notifications ({e.Message})");
                foreach (var subscription in subscriptions) subscription.Dispose();
                return;
            }
            lock (_lock)
            {
                // Unregistered meanwhile, or registered again with its own listener.
                if (_registered && !_listening)
                {
                    _subscriptions.AddRange(subscriptions);
                    _listening = true;
                    return;
                }
            }
            foreach (var subscription in subscriptions) subscription.Dispose();
        }

        /// <summary>D-Bus thread. Never throws: a throwing signal handler would close the shared connection.</summary>
        private void OnActionInvoked(uint id, string action)
        {
            IDictionary<string, string>? arguments;
            lock (_lock)
            {
                if (!_listening || !_actions.TryGetValue(id, out var keys) || !keys.TryGetValue(action, out arguments)) return;
            }
            try
            {
                NotificationInvoked?.Invoke(this,
                    new AppNotificationActivatedEventArgs { Arguments = new Dictionary<string, string>(arguments) });
            }
            catch (Exception e)
            {
                Log($"a click handler failed: {e.Message}");
            }
        }

        /// <summary>A notification closed (by the user, a click, expiry or us): its actions are dropped.</summary>
        private void Forget(uint id)
        {
            lock (_lock)
            {
                _actions.Remove(id);
                foreach (var key in _ids.Where(entry => entry.Value == id).Select(entry => entry.Key).ToList()) _ids.Remove(key);
            }
        }

        private Task Enqueue(Func<Task> step)
        {
            lock (_lock)
            {
                _last = _last.ContinueWith(_ => RunLogged(step), CancellationToken.None, TaskContinuationOptions.None,
                    TaskScheduler.Default).Unwrap();
                return _last;
            }
        }

        private static async Task RunLogged(Func<Task> step)
        {
            try
            {
                await step().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log(e.Message);
            }
        }

        private async Task NotifyAsync(AppNotification notification)
        {
            var key = (notification.Tag, notification.Group);
            uint replaces;
            lock (_lock) _ids.TryGetValue(key, out replaces);
            var actions = new List<string> { DefaultAction, "Open" }; // not drawn as a button (a click on the notification)
            var keys = new Dictionary<string, IDictionary<string, string>> { [DefaultAction] = notification.Arguments };
            for (var i = 0; i < notification.Buttons.Count; i++)
            {
                var action = ButtonAction + i.ToString(CultureInfo.InvariantCulture);
                actions.Add(action);
                actions.Add(notification.Buttons[i].Content);
                keys[action] = notification.Buttons[i].Arguments;
            }
            var hints = new Dictionary<string, VariantValue>
            {
                ["desktop-entry"] = VariantValue.String(AppId),
                ["urgency"] = VariantValue.Byte(1),
            };
            if (notification.Silent) hints["suppress-sound"] = VariantValue.Bool(true);
            var summary = notification.Texts.Count > 0 ? notification.Texts[0] : "EchoDiar";
            var body = string.Join("\n", notification.Texts.Skip(1));
            var expiresIn = notification.Expiration == default ? TimeSpan.Zero : notification.Expiration - DateTimeOffset.Now;
            if (expiresIn > TimeSpan.FromDays(1)) expiresIn = TimeSpan.Zero; // not worth a timer (nor in Task.Delay's range)

            var connection = await DBus.SessionAsync().ConfigureAwait(false);
            var id = await connection.CallMethodAsync(
                DBus.Build(connection, (ref MessageWriter writer) =>
                {
                    writer.WriteMethodCallHeader(Service, ObjectPath, Service, "Notify", "susssasa{sv}i", MessageFlags.None);
                    writer.WriteString("EchoDiar");
                    writer.WriteUInt32(replaces);
                    writer.WriteString(AppId);
                    writer.WriteString(summary);
                    writer.WriteString(body);
                    writer.WriteArray(actions.ToArray());
                    writer.WriteDictionary(hints);
                    writer.WriteInt32(expiresIn > TimeSpan.Zero ? (int)Math.Min(expiresIn.TotalMilliseconds, int.MaxValue) : -1);
                }),
                (Message m, object? _) => m.GetBodyReader().ReadUInt32(),
                null).WaitAsync(CallWait).ConfigureAwait(false);
            lock (_lock)
            {
                if (replaces != 0 && replaces != id) _actions.Remove(replaces);
                _actions[id] = keys;
                _ids[key] = id;
            }
            // GNOME Shell ignores the expire timeout: closed here, unless replaced or removed meanwhile.
            if (expiresIn > TimeSpan.Zero) _ = ExpireAsync(key, id, expiresIn);
        }

        private async Task ExpireAsync((string Tag, string Group) key, uint id, TimeSpan delay)
        {
            await Task.Delay(delay).ConfigureAwait(false);
            await Enqueue(() => CloseAsync(key, id)).ConfigureAwait(false);
        }

        /// <summary>Closes the notification under <paramref name="key"/> (only when it is <paramref name="only"/>, if given).</summary>
        private async Task CloseAsync((string Tag, string Group) key, uint? only)
        {
            uint id;
            lock (_lock)
            {
                if (!_ids.TryGetValue(key, out id) || (only is { } wanted && wanted != id)) return;
                _ids.Remove(key);
                _actions.Remove(id);
            }
            await DBus.CallAsync((ref MessageWriter writer) =>
            {
                writer.WriteMethodCallHeader(Service, ObjectPath, Service, "CloseNotification", "u", MessageFlags.None);
                writer.WriteUInt32(id);
            }).WaitAsync(CallWait).ConfigureAwait(false);
        }

        private static void Log(string message)
        {
            Debug.WriteLine($"EchoDiar: notifications: {message}");
            StartupTrace.Write($"notifications: {message}");
        }
    }
}

namespace Microsoft.Windows.AppNotifications.Builder
{
    public enum AppNotificationButtonStyle
    {
        Default,
        Success,
        Critical,
    }

    public sealed class AppNotificationButton
    {
        public AppNotificationButton(string content) => Content = content;

        public string Content { get; }

        public IDictionary<string, string> Arguments { get; } = new Dictionary<string, string>();

        public AppNotificationButtonStyle ButtonStyle { get; private set; }

        /// <summary>org.freedesktop.Notifications actions have no style.</summary>
        public static bool IsButtonStyleSupported() => false;

        public AppNotificationButton AddArgument(string key, string value)
        {
            Arguments[key] = value;
            return this;
        }

        public AppNotificationButton SetButtonStyle(AppNotificationButtonStyle style)
        {
            ButtonStyle = style;
            return this;
        }
    }

    public sealed class AppNotificationBuilder
    {
        private readonly List<string> _texts = [];
        private readonly Dictionary<string, string> _arguments = [];
        private readonly List<AppNotificationButton> _buttons = [];
        private bool _silent;
        private string _tag = "";
        private string _group = "";

        /// <summary>An argument of a click on the notification itself.</summary>
        public AppNotificationBuilder AddArgument(string key, string value)
        {
            _arguments[key] = value;
            return this;
        }

        public AppNotificationBuilder AddText(string text)
        {
            _texts.Add(text);
            return this;
        }

        public AppNotificationBuilder AddButton(AppNotificationButton button)
        {
            _buttons.Add(button);
            return this;
        }

        /// <summary>The <c>suppress-sound</c> hint.</summary>
        public AppNotificationBuilder MuteAudio()
        {
            _silent = true;
            return this;
        }

        public AppNotificationBuilder SetTag(string tag)
        {
            _tag = tag;
            return this;
        }

        public AppNotificationBuilder SetGroup(string group)
        {
            _group = group;
            return this;
        }

        public AppNotification BuildNotification() =>
            new([.. _texts], new Dictionary<string, string>(_arguments), [.. _buttons], _silent) { Tag = _tag, Group = _group };
    }
}
