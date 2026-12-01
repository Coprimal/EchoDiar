using EchoDiar.Core.Notes;

namespace EchoDiar.Tests.Core;

// Guards the Notes editor's own undo (its RichEditBox keeps no undo, which would record formatting): undo never goes
// back before the loaded text, which would save over the notes, redo gives back the exact text undone, and typing is
// one step until a 1 s pause or a command.
public sealed class NotesUndoHistoryTests
{
    private static readonly TimeSpan Start = TimeSpan.FromSeconds(100);

    [Fact]
    public void UndoNeverGoesBeforeTheFloor()
    {
        var history = new NotesUndoHistory();
        history.Reset(new NotesSnapshot("loaded", 6, 0));
        history.Record(new NotesSnapshot("loaded!", 7, 0), NotesUndoKind.Typing, Start);
        Assert.Equal("loaded", history.Undo()?.Text);
        Assert.Null(history.Undo());

        // Past the step limit the oldest steps go, the loaded text with them: undo stops at the oldest step kept.
        for (var i = 1; i <= NotesUndoHistory.MaxSteps + 100; i++)
            history.Record(new NotesSnapshot($"step {i}", 0, 0), NotesUndoKind.Command, Start);
        var undone = 0;
        NotesSnapshot? last = null;
        while (history.Undo() is { } snapshot)
        {
            last = snapshot;
            undone++;
        }
        Assert.Equal(NotesUndoHistory.MaxSteps, undone);
        Assert.Equal("step 100", last?.Text);
    }

    [Fact]
    public void UndoKeepsAtMostMaxCharactersOfText()
    {
        // Each state holds the whole note: past the character limit the oldest go, the floor moving forward.
        var third = NotesUndoHistory.MaxCharacters / 3 + 1;
        var history = new NotesUndoHistory();
        history.Reset(new NotesSnapshot(new string('a', third), 0, 0));
        history.Record(new NotesSnapshot(new string('b', third), 0, 0), NotesUndoKind.Command, Start);
        history.Record(new NotesSnapshot(new string('c', third), 0, 0), NotesUndoKind.Command, Start);

        Assert.Equal('b', history.Undo()?.Text[0]);
        Assert.Null(history.Undo()?.Text[0]);
    }

    [Fact]
    public void RedoAfterUndoReturnsTheExactText()
    {
        var history = new NotesUndoHistory();
        history.Reset(new NotesSnapshot("", 0, 0));
        history.Record(new NotesSnapshot("bold", 4, 0), NotesUndoKind.Typing, Start);
        var wrapped = new NotesSnapshot("**bold**", 2, 4);
        history.Record(wrapped, NotesUndoKind.Command, Start);

        Assert.Equal(new NotesSnapshot("bold", 4, 0), history.Undo());
        Assert.Equal(wrapped, history.Redo());
        Assert.Null(history.Redo());

        // A new change after an undo drops what could be redone.
        history.Undo();
        history.Record(new NotesSnapshot("bolder", 6, 0), NotesUndoKind.Typing, Start);
        Assert.Null(history.Redo());
    }

    [Fact]
    public void TypingIsOneStepUntilAPauseOrACommand()
    {
        var history = new NotesUndoHistory();
        history.Reset(new NotesSnapshot("", 0, 0));
        history.Record(new NotesSnapshot("a", 1, 0), NotesUndoKind.Typing, Start);
        history.Record(new NotesSnapshot("ab", 2, 0), NotesUndoKind.Typing, Start + TimeSpan.FromMilliseconds(900));
        history.Record(new NotesSnapshot("abc", 3, 0), NotesUndoKind.Typing, Start + TimeSpan.FromMilliseconds(1800));
        // A pause of 1 s starts a new step.
        history.Record(new NotesSnapshot("abcd", 4, 0), NotesUndoKind.Typing, Start + TimeSpan.FromMilliseconds(2900));
        // A command is its own step, and typing right after it starts another.
        history.Record(new NotesSnapshot("abcd\n", 5, 0), NotesUndoKind.Command, Start + TimeSpan.FromMilliseconds(3000));
        history.Record(new NotesSnapshot("abcd\ne", 6, 0), NotesUndoKind.Typing, Start + TimeSpan.FromMilliseconds(3100));

        Assert.Equal("abcd\n", history.Undo()?.Text);
        Assert.Equal("abcd", history.Undo()?.Text);
        Assert.Equal("abc", history.Undo()?.Text);
        Assert.Equal("", history.Undo()?.Text);
        Assert.Null(history.Undo());
    }
}
