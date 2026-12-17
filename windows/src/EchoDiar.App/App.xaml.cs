using System.Diagnostics;
using System.Globalization;
using EchoDiar.App.Services;
using EchoDiar.App.ViewModels;
using EchoDiar.App.Views;
using EchoDiar.Core;
using EchoDiar.Core.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;

namespace EchoDiar.App;

public partial class App : Application
{
    /// <summary>The library layout under the real %LOCALAPPDATA%\EchoDiar (the manifest excludes it from write virtualization).</summary>
    internal static AppPaths Paths { get; } = new();

    /// <summary>The library root (<see cref="Paths"/>), for the DEBUG harnesses.</summary>
    internal static string DataRoot => Paths.Root;

    /// <summary>
    /// The app language in effect for this run (macOS <c>AppLanguage.atLaunch</c>): read before anything writes the
    /// override; Settings › General offers a relaunch while its choice differs.
    /// </summary>
    internal static AppLanguage LanguageAtLaunch { get; private set; }

    private MainWindow? _window;
    private AppServices? _services;
    private AppViewModel? _model;
    private FloatingPillController? _pill;
    private OnboardingWindow? _onboarding;
    private TrayIcon? _tray;
    private DispatcherQueue? _dispatcher;

    /// <summary>The main window closes for good (Quit, the session's end): its close is no longer turned into a hide.</summary>
    private bool _quitting;

    /// <summary><see cref="Shutdown"/> ran: the session's end runs it before the window closes.</summary>
    private bool _shutDown;

    /// <summary>"Relaunch now" (Settings › General): the app starts again once the window's Closed has stopped everything.</summary>
    private bool _relaunching;

#if DEBUG
    /// <summary>DEBUG <c>--no-backdrop</c>: the window paints the theme's solid background instead of setting a system backdrop (A/B in a VM).</summary>
    internal static bool NoBackdrop { get; } = Environment.GetCommandLineArgs().Contains("--no-backdrop");
#endif

    public App()
    {
        StartupTrace.Start(Paths.Root);
        StartupTrace.Write("App ctor");
        ApplyLanguageOverride();
        InitializeComponent();
        // Logged, not handled: the app still ends as it would.
        UnhandledException += (_, e) =>
        {
            CrashLog.Write(Paths.Root, $"Application.UnhandledException: {e.Message}", e.Exception);
            LogCrash("Application.UnhandledException", e.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            CrashLog.Write(Paths.Root, "AppDomain.UnhandledException", e.ExceptionObject);
            LogCrash("AppDomain.UnhandledException", e.ExceptionObject);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog.Write(Paths.Root, "TaskScheduler.UnobservedTaskException", e.Exception);
            LogCrash("TaskScheduler.UnobservedTaskException", e.Exception);
        };
    }

    /// <summary>
    /// An unhandled exception in <c>app.log</c> too, written before the app may end (nothing when logging is not
    /// configured): <see cref="AppLog.Describe"/> and the stack frames of the exception, then of its inner ones; never
    /// the raw object, whose text quotes paths and response bodies (<c>crash.log</c> keeps it, and is never exported).
    /// </summary>
    private static void LogCrash(string source, object? error)
    {
        try
        {
            if (error is not Exception exception)
            {
                AppLog.ErrorSync("app", $"{source}: {error?.GetType().Name ?? "no exception"}");
            }
            else
            {
                var current = exception;
                for (var depth = 0; current is not null && depth < 8; depth++, current = current.InnerException)
                {
                    AppLog.ErrorSync("app", $"{(depth == 0 ? source : "caused by")}: {AppLog.Describe(current)}");
                    var frames = (current.StackTrace ?? "").Split('\n',
                        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    foreach (var frame in frames) AppLog.ErrorSync("app", $"  {frame}");
                }
            }
            AppLog.Flush();
        }
        catch
        {
            // The crash itself is already in crash.log.
        }
    }

    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        StartupTrace.Write("OnLaunched");
#if DEBUG
        // Off the UI thread: no file work runs there while the window is first shown.
        _ = Task.Run(WriteLaunchProbe);
        // Headless harnesses (--capture-probe, --native-probe, --seed-library, --calendar-probe, --seed-event): no window,
        // exit when done. They run before the single-instance key, so they also work while the app is open. The arguments
        // come on the process command line (Invoke-CommandInDesktopPackage, windows/README.md).
        if (CaptureProbe.TryRun(Environment.GetCommandLineArgs(), Exit)) return;
        if (DebugLibrarySeed.TryRun(Environment.GetCommandLineArgs(), Exit)) return;
        if (CalendarProbe.TryRun(Environment.GetCommandLineArgs(), Exit)) return;
        if (CalendarSeed.TryRun(Environment.GetCommandLineArgs(), Exit)) return;
#endif
        RegisterNotifications();
        // Single instance: a second launch activates the running app's window, then exits.
        StartupTrace.Write("begin FindOrRegisterForKey");
        var main = AppInstance.FindOrRegisterForKey("main");
        StartupTrace.Write($"end FindOrRegisterForKey (current {main.IsCurrent})");
        if (!main.IsCurrent)
        {
            try
            {
                await main.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
            }
            catch (Exception e)
            {
                AppLog.Error("app", $"could not redirect the activation: {AppLog.Describe(e)}");
            }
            UnregisterNotifications();
            Exit();
            return;
        }
        // Only the instance that runs writes or rotates Logs\ (not a second launch, handed off above, nor the DEBUG
        // probes, which return earlier); the rest of the launch does not depend on it.
        StartLogging();

        // Launch at login (Settings › General): only the tray icon, as macOS starts in the menu bar. A launch by a
        // notification click (ExtendedActivationKind.AppNotification, after the app quit) starts as a normal launch.
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        var atLogin = activation.Kind == ExtendedActivationKind.StartupTask;
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        _dispatcher = dispatcher;
        AppInstance.GetCurrent().Activated += (_, e) => dispatcher.TryEnqueue(() => OnRedirectedActivation(e));
        StartupTrace.Write("begin AppServices");
        _services = new AppServices(Paths);
        StartupTrace.Write("end AppServices");
        _model = new AppViewModel(_services, dispatcher);
        _window = new MainWindow(_model);
        // Before StartAsync starts the updater: the Store's dialogs belong to this window.
        _model.Updater.SetWindow(WinRT.Interop.WindowNative.GetWindowHandle(_window));
        _pill = new FloatingPillController(_model, _window, dispatcher);
        // X and Alt+F4 hide the window to the tray (macOS: the menu bar app runs on); Quit closes it.
        _window.AppWindow.Closing += OnMainWindowClosing;
        // An automatic recording start selects the recording only in a shown window (AppViewModel.StartRecordingAsync).
        _model.MainWindowOpen = () => _window?.AppWindow.IsVisible == true;
        // The "What's new" tour waits for the setup window to close.
        _model.SetupWindowOpen = () => _onboarding is not null;
        // A shortcut recorder in Settings › Shortcuts stops taking keys once the window is not in front (macOS
        // didResignKey); the global shortcuts come back.
        _window.Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated) _model?.SetHotKeyCapture(false);
        };
        _window.Closed += (_, _) =>
        {
            _quitting = true;
            // Each apart, and none may stop the recording's stop and the settings write below.
            try
            {
                // No icon is left in the notification area, and no menu opens on a closing app.
                _tray?.Dispose();
            }
            catch (Exception e)
            {
                AppLog.Warning("app", $"could not remove the tray icon: {AppLog.Describe(e)}");
            }
            _tray = null;
            try
            {
                // First, while the model still answers: a pending drag is saved, and the pill's window closes (an
                // open window, even hidden, would keep the app running).
                _pill?.Dispose();
            }
            catch (Exception e)
            {
                AppLog.Warning("app", $"could not close the pill: {AppLog.Describe(e)}");
            }
            _pill = null;
            try
            {
                // An open setup window would keep the app running too; closing it lets go of its mic and loopback.
                // Quitting does not complete the setup (its close button does): it shows again at the next launch.
                _onboarding?.CloseForShutdown();
            }
            catch (Exception e)
            {
                AppLog.Warning("app", $"could not close the onboarding: {AppLog.Describe(e)}");
            }
            _onboarding = null;
            // A closed window fails every call: a redirected launch queued meanwhile finds none.
            _window = null;
            Shutdown();
            if (_relaunching) Restart();
        };
        try
        {
            _tray = new TrayIcon(_model, dispatcher, ShowWindow, Quit, EndSession);
        }
        catch (Exception e)
        {
            // Without the icon the window is the only way back: its close quits, and it shows at login too.
            AppLog.Warning("app", $"could not add the tray icon: {AppLog.Describe(e)}");
            StartupTrace.Write($"tray icon failed: {e.GetType().Name} {e.Message}");
        }
        // At launch (after the main window shows, once the settings are loaded) and from Settings › General.
        _model.OnboardingRequested += ShowOnboarding;
        // A cloud confirmation waits, or the user starts a recording: the window comes back from the tray.
        _model.MainWindowRequested += ShowWindow;
        if (atLogin && _tray is not null)
        {
            StartupTrace.Write("launched at login: tray only");
        }
        else
        {
            StartupTrace.Write("begin Activate");
            _window.Activate();
            StartupTrace.Write("end Activate");
        }
        try
        {
            var start = _model.StartAsync();
            // A launch by an echodiar:// URL: once StartAsync has begun the settings load (a recording command waits for
            // it), so an open selects its conversation as soon as the library is listed.
            HandleProtocolActivation(activation);
            await start;
            StartupTrace.Write("StartAsync done");
        }
        catch (Exception e)
        {
            AppLog.Error("app", $"launch failed: {AppLog.Describe(e)}");
            StartupTrace.Write($"StartAsync failed: {e.GetType().Name} {e.Message}");
        }
    }

    /// <summary>
    /// <c>Logs\app.log</c> and the session marker (macOS <c>startLogging</c>). A marker left by the previous run (a crash, a
    /// kill, a power cut) gives a warning; then the launch line, which the header follows once the settings are loaded
    /// (<see cref="AppViewModel"/>'s <c>LoadAndRecoverAsync</c>).
    /// </summary>
    private static void StartLogging()
    {
        AppLog.Configure(Paths.Root);
        if (AppLog.BeginSession() is { } previous)
        {
            var started = previous.StartedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            AppLog.Warning("app", $"the previous session ended unexpectedly (started {started})");
        }
        AppLog.Info("app", "launch");
    }

    /// <summary>
    /// The end prompt's notification clicks (EndPromptNotifier) reach this process: subscribed before
    /// <c>Register</c>, so a click while the app runs comes through <c>NotificationInvoked</c> instead of a new process, and
    /// before the first <c>GetActivatedEventArgs</c>. Fails in an unpackaged dev run: no notification then.
    /// </summary>
    private void RegisterNotifications()
    {
        try
        {
            AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
            AppNotificationManager.Default.Register();
        }
        catch (Exception e)
        {
            AppLog.Error("app", $"could not register for notifications: {AppLog.Describe(e)}");
            StartupTrace.Write($"notification registration failed: {e.GetType().Name} {e.Message}");
        }
    }

    private static void UnregisterNotifications()
    {
        try
        {
            AppNotificationManager.Default.Unregister();
        }
        catch (Exception e)
        {
            AppLog.Warning("app", $"could not unregister from notifications: {AppLog.Describe(e)}");
        }
    }

    /// <summary>
    /// A notification click, on a background thread. One that launched the app (after it quit) comes through
    /// <c>GetActivatedEventArgs</c> and is left alone; one reaching this handler before the model exists is dropped: the
    /// app just starts, no recording is touched.
    /// </summary>
    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        var activation = EndPromptNotifier.ParseAction(args.Arguments);
        StartupTrace.Write($"end prompt toast invoked: {activation.Response}");
        _dispatcher?.TryEnqueue(() => _model?.HandleEndPromptResponse(activation));
    }

    /// <summary>
    /// A second launch redirected here: a notification click acts as in <see cref="OnNotificationInvoked"/> (its own
    /// response shows the window, or not); an <c>echodiar://</c> URL goes to <see cref="HandleProtocolActivation"/>, which
    /// shows the window only for a conversation it opens (never for a gated or unknown URL); any other shows the window.
    /// </summary>
    private void OnRedirectedActivation(AppActivationArguments args)
    {
        StartupTrace.Write($"redirected activation: {args.Kind}");
        if (args.Kind == ExtendedActivationKind.AppNotification && args.Data is AppNotificationActivatedEventArgs notification)
        {
            _model?.HandleEndPromptResponse(EndPromptNotifier.ParseAction(notification.Arguments));
            return;
        }
        // An echodiar:// URL acts as on macOS: an open of a listed conversation shows the window (AppViewModel.HandleUrl),
        // a recording command does what Record does, and anything else shows nothing (any web page can open such a URL).
        if (args.Kind == ExtendedActivationKind.Protocol)
        {
            HandleProtocolActivation(args);
            return;
        }
        ShowWindow();
    }

    /// <summary>
    /// An <c>echodiar://</c> activation, on the UI thread, once the model exists: routed by <see cref="AppUrl.Parse"/>,
    /// anything else ignored. The URL text is <c>Uri.OriginalString</c>: the projection builds the <see cref="Uri"/> from
    /// the WinRT URI's <c>RawUri</c>, whose normalized forms lowercase the host. It is not always the text as it was
    /// opened: Windows canonicalizes an empty path to <c>/</c> (<c>echodiar://open/?id=</c>), which the parser takes.
    /// Every activation and its outcome go to <see cref="UrlLog"/>.
    /// </summary>
    private void HandleProtocolActivation(AppActivationArguments args)
    {
        if (args.Kind != ExtendedActivationKind.Protocol) return;
        string? text = null;
        try
        {
            text = (args.Data as Windows.ApplicationModel.Activation.IProtocolActivatedEventArgs)?.Uri?.OriginalString;
        }
        catch (Exception e)
        {
            AppLog.Error("app", $"could not read the activation URL: {e.GetType().Name}");
        }
        StartupTrace.Write("protocol activation");
        var url = text is null ? null : AppUrl.Parse(text);
        UrlLog.Received(Paths.Root, text, url);
        if (_model is null)
        {
            UrlLog.Write(Paths.Root, "no model yet, ignored");
            return;
        }
        if (url is not null) _model.HandleUrl(url);
        else AppLog.Info("app", "ignored a URL with no route");
    }

    /// <summary>A redirected launch, the tray icon and its menu: brings the window back (shown if hidden, restored if minimized).</summary>
    private void ShowWindow()
    {
        if (_window is null) return;
        if (_window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }
        _window.AppWindow.Show();
        _window.Activate();
    }

    /// <summary>The onboarding in front: a new window from its first step, or the open one brought back.</summary>
    private void ShowOnboarding()
    {
        if (_window is null || _model is null) return;
        // Raised inside the launch: a failure here must not stop the library from loading.
        try
        {
            if (_onboarding is null)
            {
                var onboarding = new OnboardingWindow(_model, _window.AppWindow.Id);
                onboarding.Closed += (_, _) =>
                {
                    if (_onboarding == onboarding) _onboarding = null;
                };
                _onboarding = onboarding;
            }
            _onboarding.Activate();
        }
        catch (Exception e)
        {
            AppLog.Error("app", $"could not show the onboarding: {AppLog.Describe(e)}");
            StartupTrace.Write($"onboarding failed: {e.GetType().Name} {e.Message}");
        }
    }

    /// <summary>
    /// X or Alt+F4: the window hides and the app runs on in the tray (a recording goes on, the pill too); it opens again
    /// on the list (macOS windowWillClose). Without a tray icon, or once quitting, the window closes.
    /// </summary>
    private void OnMainWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_quitting || _tray is null || _window is not { } window || _model is not { } model) return;
        args.Cancel = true;
        window.SaveFrame();
        sender.Hide();
        model.MainWindowHidden();
    }

    /// <summary>"Quit › Sure to quit": the main window closes for good; its Closed stops everything and the app ends.</summary>
    private void Quit()
    {
        _quitting = true;
        _window?.Close();
    }

    /// <summary>
    /// "Relaunch now" (Settings › General, macOS <c>AppLanguage.relaunch</c>): quits as Quit does, so the window's Closed
    /// stops everything and writes the settings, then <see cref="Restart"/> starts the app again. The caller has checked
    /// that no recording, transcription, AI answer or update install runs.
    /// </summary>
    internal void Relaunch()
    {
        _relaunching = true;
        Quit();
    }

    /// <summary>
    /// The new instance must not find this one's single-instance key (it would redirect to it and exit), so the key goes
    /// first; Restart then ends this process and starts the app again. Should it fail, the app just quits.
    /// </summary>
    private static void Restart()
    {
        try
        {
            AppInstance.GetCurrent().UnregisterKey();
            var failure = AppInstance.Restart("");
            StartupTrace.Write($"relaunch failed: {failure}");
        }
        catch (Exception e)
        {
            AppLog.Error("app", $"could not relaunch: {AppLog.Describe(e)}");
            StartupTrace.Write($"relaunch failed: {e.GetType().Name} {e.Message}");
        }
    }

    /// <summary>
    /// The app language at launch (<see cref="LanguageAtLaunch"/>); a chosen one also sets the culture of every thread
    /// (macOS <c>AppleLocale</c>): the chosen language in the region of Windows' "Regional format" (the region of
    /// <see cref="CultureInfo.CurrentCulture"/>, read before the culture changes), so a French user who picks English
    /// gets en-FR dates and numbers. That setting, not "Country or region" (the GeoID, which
    /// <see cref="RegionInfo.CurrentRegion"/> reads on Windows), is what macOS' <c>Locale.current.region</c> is: the
    /// region the formats come from. A culture Windows doesn't know falls back to
    /// the override tag (the language alone, en-US for English). System leaves the culture to Windows.
    /// </summary>
    private static void ApplyLanguageOverride()
    {
        string tag;
        try
        {
            tag = Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride;
        }
        catch (Exception e)
        {
            AppLog.Warning("app", $"could not read the app language: {AppLog.Describe(e)}");
            return;
        }
        LanguageAtLaunch = AppLanguages.Matching(tag);
        if (LanguageAtLaunch == AppLanguage.System) return;
        string? region = null;
        try
        {
            region = new RegionInfo(CultureInfo.CurrentCulture.Name).TwoLetterISORegionName;
        }
        catch (Exception e)
        {
            AppLog.Warning("app", $"could not read the region: {AppLog.Describe(e)}");
        }
        try
        {
            CultureInfo culture;
            try
            {
                culture = new CultureInfo(LanguageAtLaunch.CultureTag(region));
            }
            catch (CultureNotFoundException)
            {
                culture = new CultureInfo(LanguageAtLaunch.OverrideTag());
            }
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }
        catch (CultureNotFoundException e)
        {
            AppLog.Warning("app", $"no culture for the app language: {AppLog.Describe(e)}");
        }
    }

    /// <summary>
    /// Sign-out, shutdown or restart (WM_ENDSESSION, inside the tray icon's window procedure): the process may end once
    /// this returns, so a running recording is stopped now, synchronously (as before sleep), and the settings written;
    /// the app then quits as usual if it still runs.
    /// </summary>
    private void EndSession()
    {
        StartupTrace.Write("session ending");
        _quitting = true;
        try
        {
            // First, as in Closed: a pending drag is saved while the model still answers. The tray icon stays: this
            // runs inside its window procedure.
            _pill?.Dispose();
        }
        catch (Exception e)
        {
            AppLog.Warning("app", $"could not close the pill: {AppLog.Describe(e)}");
        }
        _pill = null;
        Shutdown();
        _dispatcher?.TryEnqueue(Quit);
    }

    /// <summary>Quit or the session's end: a running recording is stopped so its audio file is finished. Runs once.</summary>
    private void Shutdown()
    {
        if (_shutDown) return;
        _shutDown = true;
        var stopped = _model?.Shutdown() ?? true;
        // After the model's shutdown, which queues the end prompt's removal (best effort: the toast also expires).
        UnregisterNotifications();
        // A clean quit, also when the stop timed out (recovery finishes that session next time): no "ended unexpectedly"
        // at the next launch. Fully qualified: EndSession here is the session-end handler.
        EchoDiar.Core.Diagnostics.AppLog.EndSession();
        // A stop that did not end in time still holds the engine: disposing it would block on it.
        if (stopped) _services?.Dispose();
        // Last, so every line above is written, on both paths (macOS flushSync in willTerminate).
        AppLog.Flush();
    }

#if DEBUG
    // Phase 1 gate: a non-packaged shell must see this file at the real path.
    private static void WriteLaunchProbe()
    {
        try
        {
            Directory.CreateDirectory(Paths.Probes);
            File.WriteAllText(Path.Combine(Paths.Probes, "hello.txt"), DateTimeOffset.Now.ToString("O"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warning("app", $"launch probe failed: {AppLog.Describe(ex)}");
        }
    }
#endif
}
