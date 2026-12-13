// WinAppSDK app lifecycle and notification APIs for the Linux head, under their Windows names so the linked App code
// compiles unchanged. AppInstance and AppActivationArguments shadow Uno's types (CS0436, suppressed in the csproj):
// Uno's AppInstance.Restart is not implemented, and its AppActivationArguments has no public constructor.
// Microsoft.Windows.AppNotifications does not exist in Uno.

namespace Microsoft.Windows.AppLifecycle
{
    // LINUX-STUB: 4.3 (activations from redirected launches, notifications and echodiar:// URLs). Until then only Launch.
    /// <summary>An activation: its kind and its data (null for a plain launch).</summary>
    public sealed class AppActivationArguments
    {
        internal AppActivationArguments(ExtendedActivationKind kind, object? data)
        {
            Kind = kind;
            Data = data;
        }

        public ExtendedActivationKind Kind { get; }

        public object? Data { get; }
    }

    // LINUX-STUB: 4.3 (single instance, redirected activations and echodiar:// over D-Bus). Until then every process is
    // its own main instance, launched plainly, and nothing raises Activated.
    public sealed class AppInstance
    {
        private static readonly AppInstance Current = new();
        private static readonly AppActivationArguments Launch = new(ExtendedActivationKind.Launch, null);

        private AppInstance()
        {
        }

        public string Key { get; private set; } = "";

        public bool IsCurrent => true;

        public event EventHandler<AppActivationArguments>? Activated;

        public static AppInstance GetCurrent() => Current;

        public static AppInstance FindOrRegisterForKey(string key)
        {
            Current.Key = key;
            return Current;
        }

        public void UnregisterKey() => Key = "";

        public AppActivationArguments GetActivatedEventArgs() => Launch;

        public global::Windows.Foundation.IAsyncAction RedirectActivationToAsync(AppActivationArguments args) =>
            Task.CompletedTask.AsAsyncAction();

        // LINUX-STUB: 4.4 (relaunch the app). Until then the caller just quits.
        public static global::Windows.ApplicationModel.Core.AppRestartFailureReason Restart(string arguments) =>
            global::Windows.ApplicationModel.Core.AppRestartFailureReason.Other;

        internal void RaiseActivated(AppActivationArguments args) => Activated?.Invoke(this, args);
    }
}

// LINUX-STUB: 4.3 (notifications through org.freedesktop.Notifications). Until then notifications report Unsupported, so
// the App shows none.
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

    public sealed class AppNotification
    {
        internal AppNotification(string payload) => Payload = payload;

        public string Payload { get; }

        public string Tag { get; set; } = "";

        public string Group { get; set; } = "";

        public DateTimeOffset Expiration { get; set; }
    }

    public sealed class AppNotificationActivatedEventArgs
    {
        public IDictionary<string, string> Arguments { get; init; } = new Dictionary<string, string>();
    }

    public sealed class AppNotificationManager
    {
        private AppNotificationManager()
        {
        }

        public static AppNotificationManager Default { get; } = new();

        public AppNotificationSetting Setting => AppNotificationSetting.Unsupported;

        public event global::Windows.Foundation.TypedEventHandler<AppNotificationManager, AppNotificationActivatedEventArgs>?
            NotificationInvoked;

        public void Register()
        {
        }

        public void Unregister()
        {
        }

        public void Show(AppNotification notification)
        {
        }

        public global::Windows.Foundation.IAsyncAction RemoveByTagAndGroupAsync(string tag, string group) =>
            Task.CompletedTask.AsAsyncAction();

        internal void RaiseNotificationInvoked(AppNotificationActivatedEventArgs args) => NotificationInvoked?.Invoke(this, args);
    }
}

// LINUX-STUB: 4.3 (notifications through org.freedesktop.Notifications). Built notifications are never shown yet.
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
        private string _tag = "";
        private string _group = "";

        public AppNotificationBuilder AddArgument(string key, string value) => this;

        public AppNotificationBuilder AddText(string text)
        {
            _texts.Add(text);
            return this;
        }

        public AppNotificationBuilder AddButton(AppNotificationButton button) => this;

        public AppNotificationBuilder MuteAudio() => this;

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

        public AppNotification BuildNotification() => new(string.Join("\n", _texts)) { Tag = _tag, Group = _group };
    }
}
