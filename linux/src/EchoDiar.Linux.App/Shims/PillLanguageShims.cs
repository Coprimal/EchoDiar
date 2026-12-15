using System.Runtime.CompilerServices;
using EchoDiar.App.ViewModels;
using EchoDiar.Linux.Core.Hotkeys;
using EchoDiar.Platform.Windowing;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;

namespace EchoDiar.App.Views
{
    // LINUX-PERMANENT: Uno 7 draws a flyout inside its own window (X11 has no popup windows there), so the pill's language
    // menu was cut to the pill's height (QA 18.2). On Linux the shared FloatingPillWindow's language button calls this
    // instead of opening its flyout.
    public sealed partial class FloatingPillWindow
    {
        /// <summary>A click within this long after the list closed (it lost the focus to that click) does not open it again.</summary>
        private static readonly TimeSpan ReopenGuard = TimeSpan.FromMilliseconds(300);

        private PillLanguageWindow? _languageWindow;
        private long _languageClosedAt;

        /// <summary>The language button: opens the list under (or above) the pill, or closes it when it is open.</summary>
        private void ToggleLanguageWindow()
        {
            if (_languageWindow is { } open)
            {
                open.CloseOnce();
                return;
            }
            if (_closing || !_attached || Environment.TickCount64 - _languageClosedAt < ReopenGuard.TotalMilliseconds) return;
            // Kept open while the pointer is over the pill; closed once the pill is gone or hidden.
            var window = new PillLanguageWindow(_model, () => _attached && !_closing && _hovering, () => _attached && !_closing);
            _languageWindow = window;
            _menuOpen = true; // as the flyout's Opening: the controls stay, the foreground is not handed back
            void OnPillClosed(object sender, WindowEventArgs args) => window.CloseOnce();
            // A press anywhere on the pill but the language button (which toggles) closes the list, focus or not.
            void OnPillPressed(object sender, PointerRoutedEventArgs e)
            {
                if (!IsIn(e.OriginalSource as DependencyObject, LanguageButton)) window.CloseOnce();
            }
            var pressed = new PointerEventHandler(OnPillPressed);
            Closed += OnPillClosed;
            RootCanvas.AddHandler(UIElement.PointerPressedEvent, pressed, true);
            window.Closed += (_, _) =>
            {
                Closed -= OnPillClosed;
                RootCanvas.RemoveHandler(UIElement.PointerPressedEvent, pressed);
                _languageWindow = null;
                _languageClosedAt = Environment.TickCount64;
                // Closed by a pick, Escape or a press on the pill while the list had the focus: the window that had it
                // before the pointer came gets it back. Not when the focus went elsewhere (a click into another window),
                // nor when the foreground is now another window.
                if (window.HadFocus && !window.ClosedByFocusLoss && !_closing && _returnTo != 0)
                {
                    var foreground = PillWindowStyle.ForegroundWindow();
                    if (foreground == 0 || foreground == window.Xid || PillWindowStyle.IsPillOrOwned(foreground, Hwnd))
                        PillWindowStyle.SetForeground(_returnTo);
                }
                OnMenuClosed(this, EventArgs.Empty);
            };
            var position = AppWindow.Position;
            var size = AppWindow.Size;
            window.ShowNear(new RectInt32(position.X, position.Y, size.Width, size.Height));
        }
    }

    /// <summary>
    /// LINUX-PERMANENT: the pill's language list in a small window of its own, just under the pill (above it when there is
    /// no room under it), right-aligned with it: the flyout's items (<see cref="LanguageOptions.Groups"/>, named by
    /// <see cref="LanguageOptions.Name"/>, the current one marked, a pick calls <see cref="AppViewModel.SetRecordingLanguage"/>
    /// as <see cref="LanguageOptions.Fill"/> does), as rows of a plain list, sized from their count (a
    /// <see cref="MenuFlyoutPresenter"/> outside a flyout measured to one item, QA 18.2). Closes on a pick, on Escape and
    /// when it loses the focus (it asks for it as a pager, which GNOME's focus-stealing prevention lets through), on a
    /// press on the pill, when the pill is hidden, and a moment after the pointer left it (not while it is over the pill).
    /// X pixels throughout (the AppWindow's units on X11).
    /// </summary>
    internal sealed class PillLanguageWindow : Window
    {
        private const double GapDips = 4;
        private const double WidthDips = 220;
        private const double RowDips = 32;
        private const double SeparatorDips = 9; // 1 px line, 4 px above and below
        private const double PaddingDips = 4;
        private const double GlyphColumnDips = 24;

        /// <summary>How long the list waits for the pointer to come to it after it opens, and after it left it.</summary>
        private static readonly TimeSpan FirstVisitWait = TimeSpan.FromSeconds(4);
        private static readonly TimeSpan LeaveWait = TimeSpan.FromSeconds(1.5);
        private static readonly TimeSpan FocusCheck = TimeSpan.FromMilliseconds(100);

        private readonly Func<bool> _pointerOverPill;
        private readonly Func<bool> _pillShown;
        private readonly ScrollViewer _scroller = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _leaveTimer;
        private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _focusTimer;
        private readonly int _rows;
        private readonly int _separators;
        private readonly double _selectedOffsetDips;
        private Button? _selectedRow;
        private RectInt32 _pill;
        private nint _xid;
        private bool _wasForeground;
        private bool _closed;

        /// <param name="pointerOverPill">The pointer is over the pill: the list stays open.</param>
        /// <param name="pillShown">The pill is still shown: else the list closes.</param>
        public PillLanguageWindow(AppViewModel model, Func<bool> pointerOverPill, Func<bool> pillShown)
        {
            Title = "EchoDiar";
            _pointerOverPill = pointerOverPill;
            _pillShown = pillShown;
            var selection = model.RecordingLanguage;
            var list = new StackPanel { Padding = new Thickness(PaddingDips) };
            foreach (var group in LanguageOptions.Groups(selection, model.Settings.RecentLanguages, model.SupportedLanguages()))
            {
                if (list.Children.Count > 0)
                {
                    list.Children.Add(new Border
                    {
                        Height = 1,
                        Margin = new Thickness(8, (SeparatorDips - 1) / 2, 8, (SeparatorDips - 1) / 2),
                        Background = ThemeBrush("DividerStrokeColorDefaultBrush"),
                    });
                    _separators++;
                }
                foreach (var code in group)
                {
                    var selected = code == selection;
                    if (selected) _selectedOffsetDips = _rows * RowDips + _separators * SeparatorDips;
                    var row = Row(LanguageOptions.Name(code), selected);
                    row.Click += (_, _) =>
                    {
                        model.SetRecordingLanguage(code);
                        CloseOnce();
                    };
                    if (selected) _selectedRow = row;
                    list.Children.Add(row);
                    _rows++;
                }
            }
            _scroller.Content = list;
            var root = new Border
            {
                Background = ThemeBrush("SolidBackgroundFillColorBaseBrush"),
                BorderBrush = ThemeBrush("SurfaceStrokeColorFlyoutBrush"),
                BorderThickness = new Thickness(1),
                Child = _scroller,
            };
            root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnKeyDown), handledEventsToo: true);
            root.PointerEntered += (_, _) => _leaveTimer.Stop();
            root.PointerExited += (_, _) => RestartLeaveTimer(LeaveWait);
            root.Loaded += OnLoaded;
            Content = root;

            _leaveTimer = DispatcherQueue.CreateTimer();
            _leaveTimer.IsRepeating = false;
            _leaveTimer.Tick += (_, _) => OnLeaveTimer();
            _focusTimer = DispatcherQueue.CreateTimer();
            _focusTimer.Interval = FocusCheck;
            _focusTimer.Tick += (_, _) => CheckFocus();
            Activated += OnActivated;
            Closed += (_, _) =>
            {
                _closed = true;
                _leaveTimer.Stop();
                _focusTimer.Stop();
            };
        }

        /// <summary>The list had the keyboard focus at some point (so the focus goes back when it closes).</summary>
        public bool HadFocus { get; private set; }

        /// <summary>The list closed because it lost the focus (to another window): the focus stays where it went.</summary>
        public bool ClosedByFocusLoss { get; private set; }

        /// <summary>The list's X window; 0 before <see cref="ShowNear"/>.</summary>
        public nint Xid => _xid;

        /// <summary>Shows the list beside <paramref name="pill"/> (the pill's frame) and asks for the focus.</summary>
        public void ShowNear(RectInt32 pill)
        {
            _pill = pill;
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
            }
            _xid = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            // No decorations, above the others (the pill is), out of the taskbar, mapped where it is placed.
            PillWindowStyle.Apply(_xid);
            var scale = Scale();
            var height = _rows * RowDips + _separators * SeparatorDips + 2 * PaddingDips + 2; // + the border
            var work = PillWindowStyle.MonitorFor(_pill)?.WorkArea ?? _pill;
            var frame = Frame(_pill, work, Px(WidthDips, scale), Px(height, scale), Px(GapDips, scale));
            AppWindow.Move(new PointInt32(frame.X, frame.Y));
            AppWindow.Resize(new SizeInt32(frame.Width, frame.Height));
            Activate();
            _focusTimer.Start();
            RestartLeaveTimer(FirstVisitWait);
            AskForFocus();
            // Asked again once the window manager has mapped it: an activation before the map is dropped.
            var again = DispatcherQueue.CreateTimer();
            again.Interval = TimeSpan.FromMilliseconds(150);
            again.IsRepeating = false;
            again.Tick += (_, _) => AskForFocus();
            again.Start();
        }

        /// <summary>Closes the window once, on a later turn (not inside the event that asks).</summary>
        public void CloseOnce()
        {
            if (_closed) return;
            _closed = true;
            if (!DispatcherQueue.TryEnqueue(Close)) Close();
        }

        /// <summary>The current language in view and focused (Escape reaches the list once it has the focus).</summary>
        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_closed) return;
            _scroller.ChangeView(null, _selectedOffsetDips, null, true);
            _selectedRow?.Focus(FocusState.Programmatic);
            AskForFocus();
        }

        /// <summary>
        /// <c>_NET_ACTIVE_WINDOW</c> with the pager source (<see cref="PillWindowStyle.SetForeground"/>): an application's
        /// request is refused by GNOME's focus-stealing prevention while another app has the focus.
        /// </summary>
        private void AskForFocus()
        {
            if (!_closed && _xid != 0) PillWindowStyle.SetForeground(_xid);
        }

        private void OnActivated(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated) HadFocus = true;
            else if (HadFocus && !_closed)
            {
                ClosedByFocusLoss = true;
                CloseOnce();
            }
        }

        /// <summary>
        /// A click outside gives the focus to another window (or to none the X server knows, a Wayland one): the list
        /// closes. Asked from the X server, since Uno does not always raise <c>Activated</c> then.
        /// </summary>
        private void CheckFocus()
        {
            if (_closed) return;
            if (PillWindowStyle.ForegroundWindow() == _xid) _wasForeground = true;
            else if (_wasForeground)
            {
                ClosedByFocusLoss = true;
                CloseOnce();
            }
        }

        private void OnKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Escape) return;
            e.Handled = true;
            CloseOnce();
        }

        private void RestartLeaveTimer(TimeSpan wait)
        {
            if (_closed) return;
            _leaveTimer.Stop();
            _leaveTimer.Interval = wait;
            _leaveTimer.Start();
        }

        private void OnLeaveTimer()
        {
            if (!_pillShown()) CloseOnce();
            else if (_pointerOverPill()) RestartLeaveTimer(LeaveWait);
            else CloseOnce();
        }

        /// <summary>A row as the flyout's: the radio bullet when current, then the name.</summary>
        private static Button Row(string name, bool selected)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(GlyphColumnDips) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (selected)
            {
                grid.Children.Add(new FontIcon
                {
                    Glyph = "", // RadioBullet
                    FontSize = 12,
                    FontFamily = (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"],
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            var text = new TextBlock
            {
                Text = name,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            var row = new Button
            {
                Content = grid,
                Height = RowDips,
                Padding = new Thickness(8, 0, 8, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            if (Application.Current.Resources.TryGetValue("SubtleButtonStyle", out var style) && style is Style subtle) row.Style = subtle;
            AutomationProperties.SetName(row, name);
            return row;
        }

        private static Brush? ThemeBrush(string key) =>
            Application.Current.Resources.TryGetValue(key, out var brush) ? brush as Brush : null;

        /// <summary>
        /// Under the pill when the list fits there or there is more room there than above it, else above; as tall as fits
        /// on that side (the list scrolls); its right edge on the pill's, kept inside the work area.
        /// </summary>
        private static RectInt32 Frame(RectInt32 pill, RectInt32 work, int width, int height, int gap)
        {
            width = Math.Min(width, Math.Max(1, work.Width));
            var below = work.Y + work.Height - (pill.Y + pill.Height) - gap;
            var above = pill.Y - work.Y - gap;
            var under = height <= below || below >= above;
            height = Math.Max(1, Math.Min(height, under ? below : above));
            var y = under ? pill.Y + pill.Height + gap : pill.Y - gap - height;
            var x = Math.Clamp(pill.X + pill.Width - width, work.X, Math.Max(work.X, work.X + work.Width - width));
            return new RectInt32(x, y, width, height);
        }

        private double Scale() => PillWindowStyle.MonitorFor(_pill)?.Scale ?? X11Displays.Scale();

        private static int Px(double dips, double scale) => (int)Math.Ceiling(dips * scale);
    }

    /// <summary>
    /// LINUX-PERMANENT: Uno's symbol font (Uno.Fonts.Fluent) has no MicOff glyph (U+F781), so a muted mic is the Mic glyph
    /// (U+E720) with a slash drawn over it, in the icon's foreground. The icon is put in a Grid with the slash the first
    /// time it shows; the Grid takes the icon's place, alignment, margin and visibility.
    /// </summary>
    internal static class MicOffSlash
    {
        private static readonly ConditionalWeakTable<FontIcon, Line> Slashes = new();

        /// <summary>Icons waiting for their Loaded to be wrapped, with the state asked for last.</summary>
        private static readonly ConditionalWeakTable<FontIcon, StrongBox<bool>> Pending = new();

        /// <summary>
        /// Gives <paramref name="icon"/> the Mic glyph, with the slash when <paramref name="muted"/>. An icon whose parent
        /// is not known yet is wrapped once it is loaded, with the state asked for last (the callers show a state once).
        /// </summary>
        public static void Show(FontIcon icon, bool muted)
        {
            icon.Glyph = RecordingCard.MicGlyph;
            if (Slashes.TryGetValue(icon, out var slash))
            {
                slash.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
                return;
            }
            if (Pending.TryGetValue(icon, out var pending))
            {
                pending.Value = muted;
                return;
            }
            if (!muted) return;
            if (Wrap(icon) is { } added)
            {
                added.Visibility = Visibility.Visible;
                return;
            }
            var wanted = new StrongBox<bool>(true);
            Pending.Add(icon, wanted);
            void OnLoaded(object sender, RoutedEventArgs e)
            {
                icon.Loaded -= OnLoaded;
                Pending.Remove(icon);
                Show(icon, wanted.Value);
            }
            icon.Loaded += OnLoaded;
        }

        /// <summary>The icon in a Grid with a slash over it, in its parent's place; null when its parent is not known yet.</summary>
        private static Line? Wrap(FontIcon icon)
        {
            var grid = new Grid
            {
                HorizontalAlignment = icon.HorizontalAlignment,
                VerticalAlignment = icon.VerticalAlignment,
                Margin = icon.Margin,
            };
            switch (Host(icon))
            {
                case ContentControl host:
                    host.Content = null;
                    grid.Children.Add(icon);
                    host.Content = grid;
                    break;
                case Panel panel when panel.Children.IndexOf(icon) is var index and >= 0:
                    panel.Children.RemoveAt(index);
                    grid.Children.Add(icon);
                    panel.Children.Insert(index, grid);
                    break;
                default:
                    return null;
            }
            icon.Margin = new Thickness(0);
            grid.SetBinding(UIElement.VisibilityProperty,
                new Binding { Source = icon, Path = new PropertyPath(nameof(UIElement.Visibility)) });
            var slash = new Line
            {
                IsHitTestVisible = false,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            };
            slash.SetBinding(Shape.StrokeProperty,
                new Binding { Source = icon, Path = new PropertyPath(nameof(IconElement.Foreground)) });
            grid.Children.Add(slash);
            // Corner to corner of the glyph's box (the icon's size), a little inside it.
            grid.SizeChanged += (_, e) =>
            {
                double width = e.NewSize.Width, height = e.NewSize.Height;
                slash.StrokeThickness = Math.Max(1, height * 0.08);
                slash.X1 = width * 0.15;
                slash.Y1 = height * 0.1;
                slash.X2 = width * 0.85;
                slash.Y2 = height * 0.9;
            };
            Slashes.Add(icon, slash);
            return slash;
        }

        /// <summary>
        /// The ContentControl whose Content is the icon (its logical parent, or above the ContentPresenter that shows it),
        /// else its Panel; null when neither is known yet (the next call tries again).
        /// </summary>
        private static FrameworkElement? Host(FontIcon icon)
        {
            if (icon.Parent is Panel panel) return panel;
            DependencyObject? element = icon;
            for (var depth = 0; depth < 4 && element is not null; depth++)
            {
                element = depth == 0 ? icon.Parent ?? VisualTreeHelper.GetParent(icon) : VisualTreeHelper.GetParent(element);
                if (element is ContentControl host && ReferenceEquals(host.Content, icon)) return host;
            }
            return null;
        }
    }

    /// <summary>
    /// LINUX-PERMANENT: after the global record shortcut, its key runs no in-app shortcut of the main window until it was
    /// really let go (<see cref="ShortcutKeyShield"/>). A key marked handled in PreviewKeyDown reaches no keyboard
    /// accelerator in Uno; a TextBox still types it, which is why the window also waits for the keys to go up before it
    /// takes the focus (AppViewModel.OnRecordHotKeyPressed).
    /// </summary>
    internal static class InAppKeyShield
    {
        private static readonly ShortcutKeyShield Shield = new();
        private static VirtualKey _key;
        private static UIElement? _attached;

        /// <summary>The global shortcut with <paramref name="key"/> was pressed. UI thread.</summary>
        public static void Arm(VirtualKey key)
        {
            _key = key;
            Shield.Arm(Environment.TickCount64);
            if (App.OpenMainWindow?.Content is not { } content || ReferenceEquals(content, _attached)) return;
            _attached = content;
            content.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown), handledEventsToo: true);
            content.AddHandler(UIElement.PreviewKeyUpEvent, new KeyEventHandler(OnPreviewKeyUp), handledEventsToo: true);
        }

        private static bool IsCtrl(VirtualKey key) => key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl;

        private static void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            var now = Environment.TickCount64;
            if (IsCtrl(e.Key)) Shield.CtrlPressed(now);
            else if (e.Key == _key && Shield.Refuses(ConversationListView.IsKeyDown(VirtualKey.Control), now)) e.Handled = true;
        }

        private static void OnPreviewKeyUp(object sender, KeyRoutedEventArgs e)
        {
            if (IsCtrl(e.Key)) Shield.CtrlReleased(Environment.TickCount64);
        }
    }
}

namespace EchoDiar.App
{
    public partial class App
    {
        /// <summary>The main window while it is open, for <see cref="Views.InAppKeyShield"/>.</summary>
        internal static Window? OpenMainWindow => (Current as App)?._window;
    }
}
