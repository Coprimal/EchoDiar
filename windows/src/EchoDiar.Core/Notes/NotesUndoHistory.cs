namespace EchoDiar.Core.Notes;

/// <summary>What made a change recorded in <see cref="NotesUndoHistory"/>.</summary>
public enum NotesUndoKind
{
    /// <summary>The user's own typing (or a cut): runs of it are one step.</summary>
    Typing,
    /// <summary>An editor command (<see cref="NotesEditing"/>, a paste, a drop): always its own step.</summary>
    Command,
}

/// <summary>The notes' text (<c>\n</c> line breaks) and its selection, in UTF-16 code units.</summary>
public sealed record NotesSnapshot(string Text, int SelectionStart, int SelectionLength);

/// <summary>
/// The Windows Notes editor's undo and redo: its RichEditBox keeps no undo of its own, which would record formatting
/// too. A list of the text's states after each step, starting with the floor (the text as loaded, <see cref="Reset"/>):
/// <see cref="Undo"/> never goes back before it, so undo can't empty notes not typed in this editor and save that.
/// Consecutive typing is one step until it pauses for <see cref="TypingPause"/> or a command comes; a command is one
/// step. At most <see cref="MaxSteps"/> steps are kept, and at most <see cref="MaxCharacters"/> characters of text over
/// all states (each holds the whole note): the oldest go, and the oldest state kept becomes the floor.
/// </summary>
public sealed class NotesUndoHistory
{
    public const int MaxSteps = 500;

    /// <summary>The most characters the states hold together (about 16 MB); the state shown is always kept.</summary>
    public const int MaxCharacters = 8_000_000;

    /// <summary>A pause in typing at least this long ends its step.</summary>
    public static readonly TimeSpan TypingPause = TimeSpan.FromSeconds(1);

    private readonly List<NotesSnapshot> _states = [];

    /// <summary>The sum of the text lengths of <see cref="_states"/>.</summary>
    private long _characters;

    /// <summary>The index in <see cref="_states"/> of the state shown; those after it can be redone.</summary>
    private int _current;

    /// <summary>The state shown came from typing that more typing extends, last recorded at <see cref="_lastTyping"/>.</summary>
    private bool _typing;

    private TimeSpan _lastTyping;

    /// <summary>Forgets every step: <paramref name="loaded"/> is the floor.</summary>
    public void Reset(NotesSnapshot loaded)
    {
        _states.Clear();
        _states.Add(loaded);
        _characters = loaded.Text.Length;
        _current = 0;
        _typing = false;
    }

    /// <summary>
    /// <paramref name="state"/> follows a change made by <paramref name="kind"/> at <paramref name="now"/> (any
    /// monotonic clock): a new step, or the current typing step extended. Drops what could be redone. Nothing before
    /// the first <see cref="Reset"/>, and nothing when the text is the one shown.
    /// </summary>
    public void Record(NotesSnapshot state, NotesUndoKind kind, TimeSpan now)
    {
        if (_states.Count == 0 || state.Text == _states[_current].Text) return;
        for (var i = _current + 1; i < _states.Count; i++) _characters -= _states[i].Text.Length;
        _states.RemoveRange(_current + 1, _states.Count - _current - 1);
        var typing = kind == NotesUndoKind.Typing;
        if (typing && _typing && now - _lastTyping < TypingPause)
        {
            _characters -= _states[_current].Text.Length;
            _states[_current] = state;
        }
        else
        {
            _states.Add(state);
            _current++;
        }
        _characters += state.Text.Length;
        // The state shown (the last) always stays.
        while (_current > 0 && (_states.Count > MaxSteps + 1 || _characters > MaxCharacters))
        {
            _characters -= _states[0].Text.Length;
            _states.RemoveAt(0);
            _current--;
        }
        _typing = typing;
        _lastTyping = now;
    }

    /// <summary>The state before the current step, to show; null at the floor.</summary>
    public NotesSnapshot? Undo()
    {
        if (_current == 0) return null;
        _typing = false;
        return _states[--_current];
    }

    /// <summary>The state after the current one, undone before; null when there is none.</summary>
    public NotesSnapshot? Redo()
    {
        if (_current >= _states.Count - 1) return null;
        _typing = false;
        return _states[++_current];
    }
}
