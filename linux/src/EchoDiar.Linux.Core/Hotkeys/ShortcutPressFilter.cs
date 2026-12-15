namespace EchoDiar.Linux.Core.Hotkeys;

/// <summary>
/// One press of a global shortcut is one action, as Windows' <c>MOD_NOREPEAT</c>: the GlobalShortcuts portal sends
/// <c>Activated</c> again for each key repeat while the keys are held (QA 18.2: holding Ctrl+Alt+R 2.5 s started 13
/// recordings). An <c>Activated</c> counts only when the shortcut is not held (no <c>Deactivated</c> since its last
/// <c>Activated</c>), it does not follow a <c>Deactivated</c> at once (a repeat sent as a release and a press), and the
/// last counted press is <see cref="MinPressGap"/> old. A shortcut whose <c>Deactivated</c> never comes counts as released
/// <see cref="HeldExpiry"/> after its last <c>Activated</c>. Times in milliseconds of one monotonic clock. Not thread-safe.
/// </summary>
public sealed class ShortcutPressFilter
{
    /// <summary>Longer than a key repeat's delay (GNOME's default is 500 ms) and interval.</summary>
    public const long HeldExpiry = 1000;

    /// <summary>A <c>Deactivated</c> this close before an <c>Activated</c> is a key repeat, not a release.</summary>
    public const long RepeatPairGap = 40;

    /// <summary>The shortest time between two counted presses of one shortcut.</summary>
    public const long MinPressGap = 400;

    private const long Never = long.MinValue / 2;

    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);

    /// <summary>The portal's <c>Activated</c> for <paramref name="shortcut"/> at <paramref name="now"/>: whether it is a press.</summary>
    public bool Activated(string shortcut, long now)
    {
        var state = StateOf(shortcut);
        var press = !(state.Held && now - state.LastActivated < HeldExpiry)
            && !(!state.Held && now - state.LastDeactivated < RepeatPairGap)
            && now - state.LastPress >= MinPressGap;
        state.Held = true;
        state.LastActivated = now;
        if (press) state.LastPress = now;
        return press;
    }

    /// <summary>The portal's <c>Deactivated</c> for <paramref name="shortcut"/> at <paramref name="now"/>: its keys were released.</summary>
    public void Deactivated(string shortcut, long now)
    {
        var state = StateOf(shortcut);
        state.Held = false;
        state.LastDeactivated = now;
    }

    private State StateOf(string shortcut)
    {
        if (!_states.TryGetValue(shortcut, out var state)) _states[shortcut] = state = new State();
        return state;
    }

    private sealed class State
    {
        public bool Held;
        public long LastActivated = Never;
        public long LastDeactivated = Never;
        public long LastPress = Never;
    }
}

/// <summary>
/// Keeps a global shortcut's key from running an in-app shortcut as well (QA 18.2: Ctrl+Alt+R held, then the in-app
/// Ctrl+R). When an EchoDiar window gets the focus while the keys are held, XWayland takes the key for pressed, never sees
/// the release GNOME swallowed, and repeats it, as release and press pairs, also after Alt went up. From the shortcut's
/// press the key is refused until Ctrl went up and the key was quiet for <see cref="Quiet"/>. Times in milliseconds of one
/// monotonic clock. Not thread-safe.
/// </summary>
public sealed class ShortcutKeyShield
{
    /// <summary>Longer than a key repeat's delay (GNOME's default is 500 ms): a pause this long is no repeat.</summary>
    public const long Quiet = 1000;

    private bool _armed;
    private bool _ctrlHeld;
    private long _last;

    /// <summary>The global shortcut was pressed.</summary>
    public void Arm(long now) => (_armed, _ctrlHeld, _last) = (true, true, now);

    /// <summary>A Ctrl key went down in the window: a new press, unless it is the focus bringing the held one along.</summary>
    public void CtrlPressed(long now)
    {
        if (now - _last >= Quiet) _ctrlHeld = false;
    }

    /// <summary>A Ctrl key went up in the window.</summary>
    public void CtrlReleased(long now)
    {
        if (_armed && _ctrlHeld) (_ctrlHeld, _last) = (false, now);
    }

    /// <summary>The shortcut's key went down in the window, with Ctrl down or not: whether it is to be refused.</summary>
    public bool Refuses(bool ctrlDown, long now)
    {
        if (!_armed) return false;
        if (!ctrlDown) _ctrlHeld = false;
        if (_ctrlHeld || now - _last < Quiet)
        {
            _last = now;
            return true;
        }
        _armed = false;
        return false;
    }
}
