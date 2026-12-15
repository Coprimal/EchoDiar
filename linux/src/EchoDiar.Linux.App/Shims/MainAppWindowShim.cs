using EchoDiar.Platform.Windowing;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Hosting;
using Windows.Foundation;

namespace EchoDiar.App
{
    // LINUX-PERMANENT: Uno 7's AppWindow.Hide does nothing on X11 (it is not implemented), its Show maps a window only
    // the first time, and its Activate only raises the window (spike 1.1 guard #16, 5.4). AppWindow can't be shadowed
    // (Uno's Window.AppWindow returns it), so this part of the shared MainWindow hides Window.AppWindow with a wrapper
    // that does them, as PillAppWindowShim does for the pill: the shared code (App's hide to the tray and ShowWindow,
    // MainWindow's own AppWindow uses) compiles unchanged and binds to the wrapper.
    public sealed partial class MainWindow
    {
        private MainAppWindow? _mainAppWindow;

        /// <summary>The main window's AppWindow, with the hiding, showing again and activation that Uno lacks on X11.</summary>
        public new MainAppWindow AppWindow => _mainAppWindow ??= MakeAppWindow();

        /// <summary>How long the window's size must stay unchanged before <see cref="RedrawAtCurrentSize"/>.</summary>
        private static readonly TimeSpan ResizeSettled = TimeSpan.FromMilliseconds(150);

        private MainAppWindow MakeAppWindow()
        {
            var appWindow = new MainAppWindow(base.AppWindow);
            var settled = DispatcherQueue.CreateTimer();
            settled.Interval = ResizeSettled;
            settled.IsRepeating = false;
            settled.Tick += (t, _) =>
            {
                t.Stop();
                RedrawAtCurrentSize(appWindow);
            };
            appWindow.Changed += OnChanged;
            Closed += (_, _) =>
            {
                appWindow.Changed -= OnChanged;
                settled.Stop();
            };
            return appWindow;

            void OnChanged(AppWindow sender, AppWindowChangedEventArgs args)
            {
                if (!args.DidSizeChange) return;
                settled.Stop();
                settled.Start();
            }
        }

        /// <summary>
        /// Uno 7.0.65 workaround: after a maximize or restore the window can keep showing a frame drawn for the old size
        /// until something invalidates it. So one more full frame is drawn once the size has settled.
        /// </summary>
        private void RedrawAtCurrentSize(MainAppWindow appWindow)
        {
            // Not a dead read: Uno draws into a child X window and queues its resize without flushing it. The title is a
            // round trip on the same connection, so a resize still queued is applied before the frame below is drawn.
            _ = appWindow.Inner.Title;
            // Uno ignores a set to the same value. Each change marks the whole tree for repaint and requests a frame;
            // frames are recorded on this thread, after this method, so the halved opacity is never drawn.
            var visual = ElementCompositionPreview.GetElementVisual(RootGrid);
            var opacity = visual.Opacity;
            visual.Opacity = opacity / 2;
            visual.Opacity = opacity;
        }
    }

    /// <summary>
    /// Uno's AppWindow for the main window, with a <see cref="Hide"/> (the X window is withdrawn), a <see cref="Show()"/>
    /// that maps it again after a hide and activates it (<see cref="X11Windows.Activate"/>: restored if minimized, raised
    /// and focused under GNOME's focus-stealing prevention), and an <see cref="IsVisible"/> that follows them.
    /// <para>
    /// The App hides the window to the tray inside its <see cref="Closing"/> handler with <c>sender.Hide()</c>, on Uno's
    /// AppWindow (the event's sender), which does nothing: so a close that a handler of this wrapper's
    /// <see cref="Closing"/> cancels withdraws the window (App.OnMainWindowClosing cancels exactly when it hides to the
    /// tray). Everything else is Uno's; it converts to Uno's AppWindow where the App stores or passes one.
    /// </para>
    /// </summary>
    public sealed class MainAppWindow
    {
        private TypedEventHandler<AppWindow, AppWindowClosingEventArgs>? _closing;
        private nint _xid;

        /// <summary>Uno showed the window once (its first map); before that it is not visible.</summary>
        private bool _shownOnce;

        /// <summary>Withdrawn by <see cref="Hide"/> (or a cancelled close) and not shown since.</summary>
        private bool _withdrawn;

        public MainAppWindow(AppWindow inner)
        {
            Inner = inner;
            Inner.Closing += OnClosing;
        }

        public static implicit operator AppWindow(MainAppWindow window) => window.Inner;

        public AppWindow Inner { get; }

        public WindowId Id => Inner.Id;

        public AppWindowPresenter Presenter => Inner.Presenter;

        /// <summary>
        /// Shown and not hidden, as on Windows (a minimized window counts as visible). Uno's own flag is only the first
        /// show here: it never clears on a hide, and clears while the window is fully covered.
        /// </summary>
        public bool IsVisible
        {
            get
            {
                if (Inner.IsVisible) _shownOnce = true;
                return _shownOnce && !_withdrawn;
            }
        }

        public event TypedEventHandler<AppWindow, AppWindowChangedEventArgs> Changed
        {
            add => Inner.Changed += value;
            remove => Inner.Changed -= value;
        }

        /// <summary>Uno's Closing (the sender is Uno's AppWindow); a close a handler cancels withdraws the window.</summary>
        public event TypedEventHandler<AppWindow, AppWindowClosingEventArgs> Closing
        {
            add => _closing += value;
            remove => _closing -= value;
        }

        /// <summary>The window's XID, read once Uno has it (as PillAppWindow does).</summary>
        private nint Xid
        {
            get
            {
                if (_xid != 0) return _xid;
                var id = Win32Interop.GetWindowFromWindowId(Inner.Id);
                if (id != (nint)Inner.Id.Value) _xid = id;
                return id;
            }
        }

        public void SetIcon(string iconPath) => Inner.SetIcon(iconPath);

        public void Show() => Show(true);

        /// <summary>
        /// Maps the window again after a hide (Uno's first show maps it), then, with <paramref name="activateWindow"/>,
        /// activates it.
        /// </summary>
        public void Show(bool activateWindow)
        {
            if (_withdrawn)
            {
                _withdrawn = false;
                if (!X11Windows.MapAgain(Xid)) Services.StartupTrace.Write("main window: could not map the window again");
            }
            Inner.Show(activateWindow);
            if (activateWindow) X11Windows.Activate(Xid);
        }

        public void Hide()
        {
            if (_withdrawn) return;
            if (Inner.IsVisible) _shownOnce = true;
            _withdrawn = true;
            if (!X11Windows.Withdraw(Xid)) Services.StartupTrace.Write("main window: could not withdraw the window");
        }

        private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            _closing?.Invoke(sender, args);
            if (args.Cancel) Hide();
        }
    }
}
