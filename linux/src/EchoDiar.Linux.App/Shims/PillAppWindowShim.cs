using EchoDiar.Platform.Windowing;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Windows.Foundation;
using Windows.Graphics;

namespace EchoDiar.App.Views
{
    // LINUX-PERMANENT: Uno 7's AppWindow.MoveAndResize and Hide do nothing on X11, and its Show maps a window only the
    // first time (spike 1.1, guard #16). AppWindow can't be shadowed (Uno's Window.AppWindow returns it), so this part
    // of the shared FloatingPillWindow hides Window.AppWindow with a wrapper that does them: the shared code
    // (FloatingPillController, the pill's drag) compiles unchanged and binds to the wrapper.
    public sealed partial class FloatingPillWindow
    {
        private PillAppWindow? _pillAppWindow;

        /// <summary>The pill's AppWindow, with the moves, hiding and showing again that Uno lacks on X11.</summary>
        public new PillAppWindow AppWindow => _pillAppWindow ??= new PillAppWindow(base.AppWindow);
    }
}

namespace EchoDiar.App
{
    /// <summary>
    /// Uno's AppWindow for the pill, with <see cref="MoveAndResize"/> (Uno's Move, then Resize), <see cref="Hide"/> and
    /// a <see cref="Show"/> that works after a hide (both through <see cref="PillVisibility"/>, on the X window).
    /// Everything else is Uno's; it converts to Uno's AppWindow where the App stores or compares one.
    /// </summary>
    public sealed class PillAppWindow(AppWindow inner)
    {
        private bool _shownOnce;

        public static implicit operator AppWindow(PillAppWindow window) => window.Inner;

        public AppWindow Inner { get; } = inner;

        public WindowId Id => Inner.Id;

        public AppWindowPresenter Presenter => Inner.Presenter;

        public PointInt32 Position => Inner.Position;

        public SizeInt32 Size => Inner.Size;

        public event TypedEventHandler<AppWindow, AppWindowChangedEventArgs> Changed
        {
            add => Inner.Changed += value;
            remove => Inner.Changed -= value;
        }

        public event TypedEventHandler<AppWindow, AppWindowClosingEventArgs> Closing
        {
            add => Inner.Closing += value;
            remove => Inner.Closing -= value;
        }

        private nint _xid;

        /// <summary>
        /// The window's XID, read once Uno has it (while the window is open): after a close the lookup falls back to the
        /// window id, which would key <see cref="PillVisibility"/> under another handle.
        /// </summary>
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

        /// <summary>The first show is Uno's (it maps the window); later ones map it again after a <see cref="Hide"/>.</summary>
        public void Show(bool activateWindow)
        {
            if (_shownOnce)
            {
                PillVisibility.SetWanted(Xid, true);
                return;
            }
            _shownOnce = true;
            Inner.Show(activateWindow);
            PillVisibility.FirstShown(Xid);
        }

        public void Hide()
        {
            if (_shownOnce) PillVisibility.SetWanted(Xid, false);
        }

        public void Move(PointInt32 position)
        {
            Inner.Move(position);
            PillVisibility.Moved(Xid);
        }

        /// <summary>The width asked for last.</summary>
        private int _width;

        /// <summary>
        /// GNOME keeps a window inside the screen: a pill at the right edge that moved to the right before it got narrower
        /// stopped at the edge, and its right end stayed too far to the left. So it shrinks first, and grows last.
        /// </summary>
        public void MoveAndResize(RectInt32 rect)
        {
            var shrinks = rect.Width < _width;
            _width = rect.Width;
            if (shrinks) Inner.Resize(new SizeInt32(rect.Width, rect.Height));
            Inner.Move(new PointInt32(rect.X, rect.Y));
            if (!shrinks) Inner.Resize(new SizeInt32(rect.Width, rect.Height));
            PillVisibility.Moved(Xid);
        }
    }
}
