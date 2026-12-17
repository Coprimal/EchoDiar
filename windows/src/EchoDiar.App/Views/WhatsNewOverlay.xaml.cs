using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace EchoDiar.App.Views;

/// <summary>
/// The "What's new" tour's spotlight (macOS <c>SpotlightCover</c> and <c>SpotlightView</c>): dims the window but for a
/// cutout around the target, rings it, and puts the callout below it, else above, right or left, the first side where
/// it fits, always inside the window under the header. It takes every click: only its buttons act. The tour
/// (<see cref="MainWindow"/>) gives it the target's bounds in its own space.
/// </summary>
public sealed partial class WhatsNewOverlay : UserControl
{
    /// <summary>Between the target and the ring's outer edge.</summary>
    private const double RingOutset = 4;

    /// <summary>Between the ring and the callout, and the callout and the window's edges (macOS).</summary>
    private const double Gap = 12;
    private const double EdgeMargin = 12;

    /// <summary>What the last layout was for, so a callout that changes size places itself again.</summary>
    private Rect? _target;
    private Size _room;
    private double _topInset;

    public event Action? BackRequested;
    public event Action? NextRequested;
    public event Action? SkipRequested;

    /// <summary>The keyboard focus left one of the callout's buttons (for the content under it, or nowhere).</summary>
    public event Action? FocusLeft;

    public WhatsNewOverlay()
    {
        InitializeComponent();
        BackButton.Click += (_, _) => BackRequested?.Invoke();
        NextButton.Click += (_, _) => NextRequested?.Invoke();
        SkipButton.Click += (_, _) => SkipRequested?.Invoke();
        // New text, or a font change, can make it taller: it stays inside the window.
        Callout.SizeChanged += (_, _) => PlaceCallout();
        // Bubbles up from the buttons.
        LostFocus += (_, _) => FocusLeft?.Invoke();
    }

    /// <summary>The keyboard focus is on one of the callout's buttons.</summary>
    internal bool HasFocus =>
        XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focused && Contains(focused);

    /// <summary>
    /// The focus to Next (Done on the last stop), as set from code (no focus rectangle after a click); a button just shown
    /// may take it only after the layout, so it tries once more then.
    /// </summary>
    internal void FocusCallout()
    {
        if (NextButton.Focus(FocusState.Programmatic)) return;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (Visibility == Visibility.Visible && XamlRoot is not null) NextButton.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>Tab and Shift+Tab: the focus goes round the callout's shown buttons only (Skip, Back, Next).</summary>
    internal void CycleFocus(bool backward)
    {
        var buttons = new List<Control> { SkipButton };
        if (BackButton.Visibility == Visibility.Visible) buttons.Add(BackButton);
        buttons.Add(NextButton);
        var focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
        var index = buttons.FindIndex(b => ReferenceEquals(b, focused));
        var next = index < 0 ? buttons.Count - 1 : (index + (backward ? buttons.Count - 1 : 1)) % buttons.Count;
        buttons[next].Focus(FocusState.Keyboard);
    }

    /// <summary>Enter on Skip or Back (focused with Tab) presses it; false on Next or elsewhere: Enter is Next.</summary>
    internal bool PressFocusedButton()
    {
        var focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
        if (ReferenceEquals(focused, SkipButton)) SkipRequested?.Invoke();
        else if (ReferenceEquals(focused, BackButton)) BackRequested?.Invoke();
        else return false;
        return true;
    }

    private bool Contains(DependencyObject element)
    {
        for (DependencyObject? e = element; e is not null; e = VisualTreeHelper.GetParent(e))
        {
            if (ReferenceEquals(e, this)) return true;
        }
        return false;
    }

    /// <summary>
    /// A stop: its text, the step counter and buttons (Back from the second stop on, Done on the last), then the
    /// cutout around <paramref name="target"/>.
    /// </summary>
    internal void Show(
        Rect? target, double targetRadius, int position, int count, string title, string message, Size room, double topInset)
    {
        CounterText.Text = Loc.Format("Step %lld of %lld", position, count);
        TitleText.Text = title;
        MessageText.Text = message;
        BackButton.Visibility = position > 1 ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Content = position == count ? Loc.T("Done") : Loc.T("Next");
        Move(target, targetRadius, room, topInset);
        Visibility = Visibility.Visible;
        Announce(title, message);
    }

    /// <summary>
    /// The callout named by its title, its message as help text, and the title's live region raised, so a screen reader
    /// reads each stop as it shows (macOS: VoiceOver's focus moves to the callout's text).
    /// </summary>
    private void Announce(string title, string message)
    {
        AutomationProperties.SetName(Callout, title);
        AutomationProperties.SetHelpText(Callout, message);
        AutomationProperties.SetHelpText(TitleText, message);
        // Made here if no client asked for it yet.
        if (FrameworkElementAutomationPeer.CreatePeerForElement(TitleText) is { } peer
            && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    /// <summary>
    /// The cutout, the ring and the callout for <paramref name="target"/> (in the overlay's space) in a window of
    /// <paramref name="room"/>, the callout below <paramref name="topInset"/>. Null: all dimmed, the callout in the
    /// middle (the target is out of the window after a resize).
    /// </summary>
    internal void Move(Rect? target, double targetRadius, Size room, double topInset)
    {
        _room = room;
        _topInset = topInset;
        if (target is not { } rect)
        {
            _target = null;
            TopRow.Height = new GridLength(Math.Max(room.Height, 0));
            CutoutRow.Height = LeftColumn.Width = CutoutColumn.Width = new GridLength(0);
            Ring.Visibility = Visibility.Collapsed;
            PlaceCallout();
            return;
        }
        // On whole device pixels, so the four dim pieces meet without a seam.
        var scale = XamlRoot?.RasterizationScale ?? 1;
        if (!(scale > 0)) scale = 1;
        double Snap(double value) => Math.Round(value * scale) / scale;
        var left = Snap(rect.Left);
        var top = Snap(rect.Top);
        var width = Math.Max(Snap(rect.Right) - left, 0);
        var height = Math.Max(Snap(rect.Bottom) - top, 0);
        _target = new Rect(left, top, width, height);
        TopRow.Height = new GridLength(top);
        CutoutRow.Height = new GridLength(height);
        LeftColumn.Width = new GridLength(left);
        CutoutColumn.Width = new GridLength(width);
        Canvas.SetLeft(Ring, left - RingOutset);
        Canvas.SetTop(Ring, top - RingOutset);
        Ring.Width = width + 2 * RingOutset;
        Ring.Height = height + 2 * RingOutset;
        Ring.CornerRadius = new CornerRadius(targetRadius + RingOutset);
        Ring.Visibility = Visibility.Visible;
        PlaceCallout();
    }

    /// <summary>Below, above, right or left of the ring, the first side with room, else over the target; clamped to the window.</summary>
    private void PlaceCallout()
    {
        // Its Width (320) holds whatever it is offered.
        Callout.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = Callout.DesiredSize;
        var roomTop = Math.Max(_topInset, EdgeMargin);
        var room = new Rect(
            EdgeMargin, roomTop, Math.Max(_room.Width - 2 * EdgeMargin, 0), Math.Max(_room.Height - roomTop - EdgeMargin, 0));
        var target = _target is { } t
            ? new Rect(t.X - RingOutset, t.Y - RingOutset, t.Width + 2 * RingOutset, t.Height + 2 * RingOutset)
            : room;
        var x = target.X + (target.Width - size.Width) / 2;
        var y = target.Y + (target.Height - size.Height) / 2;
        var below = target.Bottom + Gap;
        var above = target.Top - Gap - size.Height;
        var right = target.Right + Gap;
        var leftSide = target.Left - Gap - size.Width;
        if (below + size.Height <= room.Bottom) y = below;
        else if (above >= room.Top) y = above;
        else if (right + size.Width <= room.Right) x = right;
        else if (leftSide >= room.Left) x = leftSide;
        Canvas.SetLeft(Callout, Math.Max(Math.Min(x, room.Right - size.Width), room.Left));
        Canvas.SetTop(Callout, Math.Max(Math.Min(y, room.Bottom - size.Height), room.Top));
    }
}
