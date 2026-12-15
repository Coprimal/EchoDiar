// WinAppSDK app lifecycle APIs for the Linux head, under their Windows names so the linked App code compiles unchanged.
// AppInstance and AppActivationArguments shadow Uno's types (CS0436, suppressed in the csproj): Uno's
// AppInstance.Restart is not implemented, and its AppActivationArguments has no public constructor. The notification
// APIs are in AppNotificationShims.cs.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using EchoDiar.App.Services;
using EchoDiar.Platform.Interop;
using EchoDiar.Platform.SystemServices;
using Tmds.DBus.Protocol;
using Windows.ApplicationModel.Activation;

namespace Microsoft.Windows.AppLifecycle
{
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

    /// <summary>
    /// Single instance over the session bus (spikes/decisions.md 1.4): the main instance owns the well-known name
    /// <c>dinh.thi.EchoDiar</c> and serves <c>dinh.thi.EchoDiar.App.Activate(as)</c> at <c>/dinh/thi/EchoDiar</c>; a second
    /// launch sends its activation there and exits. An activation comes from the command line: <c>--at-login</c> (the
    /// autostart entry, <see cref="LaunchAtLogin.AtLoginArgument"/>) is <see cref="ExtendedActivationKind.StartupTask"/>,
    /// the first <c>echodiar:</c> argument (the .desktop entry's <c>%u</c>) is <see cref="ExtendedActivationKind.Protocol"/>,
    /// anything else <see cref="ExtendedActivationKind.Launch"/>. <c>--wait-pid &lt;pid&gt;</c> (a relaunch) first waits up to
    /// 10 s for that process to exit, so the new process claims the name instead of redirecting to the old one.
    /// <para>
    /// Without a session bus, or when it does not answer within 5 s, every process is its own main instance. The main
    /// instance also registers the app with the desktop (<see cref="EchoDiar.App.DesktopRegistration"/>).
    /// </para>
    /// </summary>
    public sealed class AppInstance
    {
        private const string AppId = "dinh.thi.EchoDiar";
        private const string ObjectPath = "/dinh/thi/EchoDiar";
        private const string Interface = AppId + ".App";
        private const string ActivateMethod = "Activate";
        private const string WaitPidArgument = "--wait-pid";
        private const string Scheme = "echodiar:";

        private static readonly TimeSpan BusWait = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan PreviousInstanceWait = TimeSpan.FromSeconds(10);
        private static readonly AppInstance Current = new(isCurrent: true);
        private static readonly AppActivationArguments Launch = new(ExtendedActivationKind.Launch, null);

        /// <summary>This process's activation, from its command line.</summary>
        private static readonly Lazy<AppActivationArguments> Startup =
            new(() => Parse(Environment.GetCommandLineArgs().Skip(1).ToArray()));

        private bool _ownsName;

        private AppInstance(bool isCurrent) => IsCurrent = isCurrent;

        public string Key { get; private set; } = "";

        public bool IsCurrent { get; }

        /// <summary>A second launch's activation, raised on a D-Bus thread.</summary>
        public event EventHandler<AppActivationArguments>? Activated;

        public static AppInstance GetCurrent() => Current;

        /// <summary>
        /// This process when it is (or becomes) the main instance, else the running main instance. Blocks for the bus
        /// (at most 5 s) and, with <c>--wait-pid</c>, for the previous process (at most 10 s). Never throws.
        /// </summary>
        public static AppInstance FindOrRegisterForKey(string key)
        {
            if (Current._ownsName) return Current;
            WaitForPreviousInstance();
            if (!ClaimName()) return new AppInstance(isCurrent: false) { Key = key };
            Current.Key = key;
            _ = Task.Run(EchoDiar.App.DesktopRegistration.RunAsync);
#if DEBUG
            EchoDiar.App.ShellHelperProbe.StartIfRequested(); // ECHODIAR_SHELL_PROBE=1, once this process owns the name
#endif
            return Current;
        }

        /// <summary>Gives up the well-known name (before a relaunch); waits at most 5 s.</summary>
        public void UnregisterKey()
        {
            Key = "";
            if (!_ownsName) return;
            _ownsName = false;
            try
            {
                Task.Run(async () =>
                {
                    var connection = await DBus.SessionAsync().ConfigureAwait(false);
                    await connection.ReleaseNameAsync(AppId).ConfigureAwait(false);
                }).Wait(BusWait);
            }
            catch (Exception e)
            {
                Log($"could not release {AppId}: {e.GetBaseException().Message}");
            }
        }

        public AppActivationArguments GetActivatedEventArgs() => Startup.Value;

        /// <summary>Sends <paramref name="args"/> to the main instance: its URL for a protocol activation, else nothing.</summary>
        public global::Windows.Foundation.IAsyncAction RedirectActivationToAsync(AppActivationArguments args)
        {
            string[] forwarded = args.Data is ProtocolActivation protocol ? [protocol.Text] : [];
            return DBus.CallAsync((ref MessageWriter writer) =>
            {
                writer.WriteMethodCallHeader(AppId, ObjectPath, Interface, ActivateMethod, "as", MessageFlags.None);
                writer.WriteArray(forwarded);
            }).WaitAsync(BusWait).AsAsyncAction();
        }

        /// <summary>
        /// Starts the app again (the AppImage file, else this binary) with <c>--wait-pid &lt;this pid&gt;</c> and
        /// <paramref name="arguments"/> (split at spaces), then ends this process, as Windows' Restart does on success:
        /// the new process waits for this one to exit before it claims the single-instance name. Not a
        /// <see cref="ChildProcessJob"/> member, so it outlives this process. Returns only when the start failed.
        /// </summary>
        public static global::Windows.ApplicationModel.Core.AppRestartFailureReason Restart(string arguments)
        {
            try
            {
                KeepInheritedFilesFromRelaunch();
                var info = new ProcessStartInfo(EchoDiar.App.DesktopRegistration.Executable()) { UseShellExecute = false };
                info.ArgumentList.Add(WaitPidArgument);
                info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                foreach (var argument in arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    info.ArgumentList.Add(argument);
                using var process = Process.Start(info);
                if (process is null) return global::Windows.ApplicationModel.Core.AppRestartFailureReason.Other;
                Log($"relaunched as process {process.Id}");
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
            {
                Log($"could not relaunch: {e.Message}");
                return global::Windows.ApplicationModel.Core.AppRestartFailureReason.Other;
            }
            Environment.Exit(0);
            return global::Windows.ApplicationModel.Core.AppRestartFailureReason.Other; // Not reached.
        }

        /// <summary>
        /// Marks every file this process inherited (above stderr) close-on-exec, so the relaunch does not inherit it. The
        /// AppImage runtime hands the app the write end of its keep-alive pipe: the old runtime, its mount in /tmp and the
        /// replaced AppImage file stayed until the relaunched app quit, one more after each update (16.4). .NET opens its
        /// own files close-on-exec already. Best effort: a file it cannot mark stays inherited.
        /// </summary>
        private static void KeepInheritedFilesFromRelaunch()
        {
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
                {
                    if (!int.TryParse(Path.GetFileName(entry), NumberStyles.None, CultureInfo.InvariantCulture, out var fd)
                        || fd <= 2) continue;
                    var flags = fcntl(fd, GetFdFlags, 0);
                    if (flags >= 0 && (flags & CloseOnExec) == 0) fcntl(fd, SetFdFlags, flags | CloseOnExec);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log($"could not mark inherited files: {e.Message}");
            }
        }

        private const int GetFdFlags = 1; // F_GETFD
        private const int SetFdFlags = 2; // F_SETFD
        private const int CloseOnExec = 1; // FD_CLOEXEC

        [DllImport("libc", SetLastError = true)]
        private static extern int fcntl(int fd, int command, int argument);

        /// <summary>The activation that <paramref name="args"/> (a command line without the program) asks for.</summary>
        private static AppActivationArguments Parse(IReadOnlyList<string> args)
        {
            for (var i = 0; i < args.Count; i++)
            {
                var arg = args[i];
                if (arg == WaitPidArgument)
                {
                    i++; // its pid
                    continue;
                }
                if (arg == LaunchAtLogin.AtLoginArgument) return new(ExtendedActivationKind.StartupTask, null);
                if (arg.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
                    return new(ExtendedActivationKind.Protocol, new ProtocolActivation(arg));
            }
            return Launch;
        }

        /// <summary><c>--wait-pid &lt;pid&gt;</c>: waits up to 10 s for that process to exit.</summary>
        private static void WaitForPreviousInstance()
        {
            var args = Environment.GetCommandLineArgs();
            var at = Array.IndexOf(args, WaitPidArgument);
            if (at < 1 || at + 1 >= args.Length) return;
            if (!int.TryParse(args[at + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return;
            if (pid <= 0 || pid == Environment.ProcessId) return;
            try
            {
                using var process = Process.GetProcessById(pid);
                if (!process.WaitForExit(PreviousInstanceWait)) Log($"process {pid} still runs after 10 s");
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                // Already gone.
            }
            catch (Exception e) when (e is Win32Exception or NotSupportedException or UnauthorizedAccessException)
            {
                Log($"could not wait for process {pid}: {e.Message}");
            }
        }

        /// <summary>
        /// Serves <c>Activate</c>, then asks for the well-known name: true when this process got it, or when the bus is
        /// missing or slow (then every process is its own main instance).
        /// </summary>
        private static bool ClaimName()
        {
            try
            {
                var claim = Task.Run(async () =>
                {
                    var connection = await DBus.SessionAsync().ConfigureAwait(false);
                    connection.AddMethodHandler(new ActivateHandler());
                    return await connection.TryRequestNameAsync(AppId, RequestNameOptions.None).ConfigureAwait(false);
                });
                if (!claim.Wait(BusWait))
                {
                    Log("the session bus did not answer: running as the main instance");
                    return true;
                }
                Current._ownsName = claim.Result;
                Log(claim.Result ? $"owns {AppId}" : $"{AppId} is taken: redirecting");
                return claim.Result;
            }
            catch (Exception e)
            {
                Log($"no single instance ({e.GetBaseException().Message}): running as the main instance");
                return true;
            }
        }

        private static void Log(string message)
        {
            Debug.WriteLine($"EchoDiar: single instance: {message}");
            StartupTrace.Write($"single instance: {message}");
        }

        /// <summary><c>Activate(as)</c> at <c>/dinh/thi/EchoDiar</c>: replies, then raises <see cref="Activated"/>.</summary>
        private sealed class ActivateHandler : IPathMethodHandler
        {
            public string Path => ObjectPath;

            public bool HandlesChildPaths => false;

            /// <summary>D-Bus thread. Never throws: a throwing handler would close the shared connection.</summary>
            public ValueTask HandleMethodAsync(MethodContext context)
            {
                var request = context.Request;
                if (request.InterfaceAsString != Interface || request.MemberAsString != ActivateMethod ||
                    request.SignatureAsString != "as")
                {
                    context.ReplyUnknownMethodError();
                    return default;
                }
                try
                {
                    var args = request.GetBodyReader().ReadArrayOfString();
                    using (var writer = context.CreateReplyWriter(""))
                    {
                        context.Reply(writer.CreateMessage());
                    }
                    Current.Activated?.Invoke(Current, Parse(args));
                }
                catch (Exception e)
                {
                    Log($"activation failed: {e.Message}");
                }
                return default;
            }
        }
    }

    /// <summary>
    /// An <c>echodiar:</c> activation's data (Uno's <c>ProtocolActivatedEventArgs</c> has no public constructor): the
    /// URL as given, and its <see cref="Uri"/> (null when it does not parse, which the App ignores).
    /// </summary>
    internal sealed class ProtocolActivation(string text) : IProtocolActivatedEventArgs
    {
        public string Text { get; } = text;

        public Uri Uri { get; } = Uri.TryCreate(text, UriKind.Absolute, out var uri) ? uri : null!;

        public ActivationKind Kind => ActivationKind.Protocol;

        public ApplicationExecutionState PreviousExecutionState => ApplicationExecutionState.NotRunning;

        public SplashScreen SplashScreen => null!;
    }
}

namespace EchoDiar.App
{
    /// <summary>
    /// The main instance's desktop registration, at each start, on the thread pool; failures are only logged.
    /// <list type="number">
    /// <item>Installed from the .deb (<c>/usr/share/applications/dinh.thi.EchoDiar.desktop</c>): deletes the user-level
    /// entry this writes, never another, so it does not shadow the .deb's. Otherwise (an AppImage or a publish folder)
    /// writes <c>$XDG_DATA_HOME/applications/dinh.thi.EchoDiar.desktop</c> (<c>~/.local/share</c> when unset), marked
    /// <c>X-EchoDiar-Generated=true</c>, with <c>Exec</c> = the AppImage file or the running binary; rewritten when it
    /// changed, never over a user's own file without the mark; and, when written, makes it the <c>echodiar</c> scheme
    /// handler (<c>xdg-mime default</c>). The entry's icon goes into the user's hicolor theme beside it, and is deleted
    /// with it.</item>
    /// <item>Rewrites a stale autostart entry (<see cref="LaunchAtLogin.RewriteIfStale"/>).</item>
    /// <item><c>org.freedesktop.host.portal.Registry.Register("dinh.thi.EchoDiar")</c> on the shared session connection,
    /// so the portals know an app started outside its launcher scope (an AppImage from a terminal or Files, autostart;
    /// spike 1.4). Portal calls on that connection (GlobalShortcuts, ScreenCast) must come after it.</item>
    /// </list>
    /// </summary>
    internal static class DesktopRegistration
    {
        private const string AppId = "dinh.thi.EchoDiar";
        private const string GeneratedMark = "X-EchoDiar-Generated=true";
        private const string SystemEntry = "/usr/share/applications/" + AppId + ".desktop";
        private static readonly TimeSpan CommandWait = TimeSpan.FromSeconds(5);

        public static async Task RunAsync()
        {
            try
            {
                UpdateUserEntry();
            }
            catch (Exception e)
            {
                Log($"could not update the desktop entry: {e.Message}");
            }
            try
            {
                LaunchAtLogin.RewriteIfStale();
            }
            catch (Exception e)
            {
                Log($"could not update the autostart entry: {e.Message}");
            }
            try
            {
                await DBus.CallAsync((ref MessageWriter writer) =>
                {
                    writer.WriteMethodCallHeader("org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop",
                        "org.freedesktop.host.portal.Registry", "Register", "sa{sv}", MessageFlags.None);
                    writer.WriteString(AppId);
                    writer.WriteDictionary(new Dictionary<string, VariantValue>());
                }).WaitAsync(CommandWait).ConfigureAwait(false);
                Log("registered with the portals");
            }
            catch (Exception e)
            {
                Log($"portal registration failed: {e.Message}");
            }
            finally
            {
                DBus.PortalRegistrationEnded(); // GlobalHotKeys' portal session waits for it
            }
        }

        private static void UpdateUserEntry()
        {
            var path = UserEntryPath();
            var existing = File.Exists(path) ? File.ReadAllText(path) : null;
            var ours = existing is null || existing.Split('\n').Any(line => line.Trim() == GeneratedMark);
            if (File.Exists(SystemEntry))
            {
                if (existing is not null && ours)
                {
                    File.Delete(path);
                    if (File.Exists(UserIconPath())) File.Delete(UserIconPath());
                    Log("deleted the user-level desktop entry: the .deb's is installed");
                }
                return;
            }
            if (!ours) return;
            InstallIcon();
            var entry = Entry(Executable());
            if (existing == entry) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, entry, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, path, overwrite: true);
            Log($"wrote {path}");
            SetSchemeHandler();
        }

        /// <summary>Copies the app's 256 px icon to <see cref="UserIconPath"/>, when it is missing or different there.</summary>
        private static void InstallIcon()
        {
            try
            {
                var icon = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "logo_square_256.png"));
                var path = UserIconPath();
                if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(icon)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, icon);
                // GNOME reads the theme again only when the theme's own folder changed, which a file deeper down does not.
                Directory.SetLastWriteTimeUtc(Path.Combine(UserDataHome(), "icons", "hicolor"), DateTime.UtcNow);
                Log($"wrote {path}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log($"could not install the icon: {e.Message}"); // the entry still works, with a generic icon
            }
        }

        private static string UserEntryPath() => Path.Combine(UserDataHome(), "applications", AppId + ".desktop");

        private static string UserIconPath() =>
            Path.Combine(UserDataHome(), "icons", "hicolor", "256x256", "apps", AppId + ".png");

        /// <summary><c>$XDG_DATA_HOME</c> counts only when it is an absolute path (XDG Base Directory).</summary>
        private static string UserDataHome()
        {
            var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (string.IsNullOrEmpty(data) || !Path.IsPathRooted(data))
                data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            return data;
        }

        /// <summary>The program that starts the app: the AppImage file for an AppImage, else the running binary.</summary>
        internal static string Executable()
        {
            if (AppImageUpdater.RunningAppImage is { } appImage) return appImage;
            return Environment.ProcessPath ?? throw new IOException("The path of the EchoDiar binary is unknown.");
        }

        /// <summary>linux/packaging/dinh.thi.EchoDiar.desktop, with this binary and the generated mark.</summary>
        private static string Entry(string executable) => $"""
            [Desktop Entry]
            Type=Application
            Name=EchoDiar
            Comment=Record any meeting, see who said what, and ask AI about it
            Exec={LaunchAtLogin.QuoteExec(executable)} %u
            Icon={AppId}
            Terminal=false
            StartupWMClass=EchoDiar
            Categories=AudioVideo;Audio;
            MimeType=x-scheme-handler/echodiar;
            {GeneratedMark}

            """;

        private static void SetSchemeHandler()
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo("xdg-mime")
                {
                    ArgumentList = { "default", AppId + ".desktop", "x-scheme-handler/echodiar" },
                    UseShellExecute = false,
                });
                if (process is null) return;
                if (!process.WaitForExit(CommandWait)) Log("xdg-mime did not finish");
                else if (process.ExitCode != 0) Log($"xdg-mime failed ({process.ExitCode})");
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException)
            {
                Log($"no echodiar:// handler set (xdg-mime: {e.Message})");
            }
        }

        private static void Log(string message)
        {
            Debug.WriteLine($"EchoDiar: desktop registration: {message}");
            StartupTrace.Write($"desktop registration: {message}");
        }
    }
}
