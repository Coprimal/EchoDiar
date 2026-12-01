using EchoDiar.App.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI.ViewManagement;

namespace EchoDiar.App.Views;

/// <summary>
/// The Notes tab (macOS NotesView.swift with its NotesEditor): the user's own notes, which the next summary takes into
/// account. For a conversation (<see cref="ShowConversation"/>, the AI panel) the editor waits for its <c>notes.md</c>,
/// read off the UI thread (<see cref="AppViewModel.LoadNotesAsync"/>), behind a placeholder of the same shape, so nothing
/// typed can replace notes not read yet; only text typed after that goes to the model
/// (<see cref="AppViewModel.EditNotes"/>), which saves it about 1 s after typing stops, always into the folder it was
/// typed for. A <c>notes.md</c> that exists but cannot be read is never edited: a message replaces the editor. For the
/// recording (<see cref="ShowRecording"/>, the recording page) the editor shows at once with
/// <see cref="AppViewModel.RecordingNotes"/>, which waits in the model for the recording's folder. <see cref="Detach"/>
/// (the tab, the conversation or the page goes away) writes what was typed at once. The editor is a RichEditBox showing
/// the Markdown as a live preview (<see cref="NotesMarkdownEditor"/>, which also keeps its undo); it breaks lines with
/// <c>\r</c>: every text is compared and handed over with <c>\n</c> (<see cref="NotesMarkdownEditor.CurrentText"/>), so
/// a change of formatting alone is never an edit. Its host makes one when the tab shows and detaches it when the tab
/// goes, as the recording's chat.
/// </summary>
public sealed partial class NotesView : UserControl
{
    /// <summary>How long the placeholder shows without its ring: a ring shown for a frame or two reads as a flicker.</summary>
    private static readonly TimeSpan SpinnerDelay = TimeSpan.FromMilliseconds(150);

    private static readonly UISettings UISettings = new();

    /// <summary>Fades the placeholder's ring in after <see cref="SpinnerDelay"/>.</summary>
    private readonly DispatcherQueueTimer _spinnerTimer;

    private AppViewModel? _model;

    /// <summary>The conversation's folder whose notes are shown; null for the recording's and once detached.</summary>
    private string? _folder;

    /// <summary>The recording's notes are shown (<see cref="ShowRecording"/>).</summary>
    private bool _recording;

    /// <summary>The editor shows notes that can be edited: read (or the recording's) and not detached since.</summary>
    private bool _editable;

    /// <summary>
    /// The text last shown or handed to the model, with <c>\n</c> line breaks: a TextChanged that brings nothing new (the
    /// load's own text, raised after it was set) is not an edit.
    /// </summary>
    private string _text = "";

    /// <summary>Bumped by each show and <see cref="Detach"/>: a read that returns after it is dropped.</summary>
    private int _generation;

    public NotesView()
    {
        InitializeComponent();
        _spinnerTimer = DispatcherQueue.CreateTimer();
        _spinnerTimer.Interval = SpinnerDelay;
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (t, _) =>
        {
            t.Stop();
            LoadingRing.OpacityTransition = UISettings.AnimationsEnabled ? new ScalarTransition() : null;
            LoadingRing.IsActive = true;
            LoadingRing.Opacity = 1;
        };
        UnreadableText.Text = Loc.T("These notes can’t be read, so they can’t be edited.");
        NotesBox.TextChanged += (_, _) => OnTextChanged();
    }

    /// <summary>The notes of the conversation in <paramref name="folder"/>: the placeholder at once, the editor once read.</summary>
    internal void ShowConversation(AppViewModel model, string folder)
    {
        Detach();
        _model = model;
        _folder = folder;
        ShowPane(Placeholder);
        _ = LoadAsync(model, folder, _generation);
    }

    /// <summary>The current recording's notes, in the editor at once.</summary>
    internal void ShowRecording(AppViewModel model)
    {
        Detach();
        _model = model;
        _recording = true;
        ShowEditor(model.RecordingNotes);
    }

    /// <summary>Writes what was typed now and ignores every later edit and read; the host drops the view.</summary>
    internal void Detach()
    {
        // TextChanged is raised asynchronously: hand over text typed in this dispatcher turn before the flush.
        OnTextChanged();
        _generation++;
        _spinnerTimer.Stop();
        if (_model is { } model)
        {
            if (_recording) model.FlushRecordingNotes();
            else if (_folder is { } folder) model.FlushNotes(folder);
        }
        _model = null;
        _folder = null;
        _recording = false;
        _editable = false;
    }

    private async Task LoadAsync(AppViewModel model, string folder, int generation)
    {
        var notes = await model.LoadNotesAsync(folder, forEditing: true);
        if (generation != _generation || model.IsClosing) return;
        if (notes is null) ShowPane(UnreadablePane);
        else ShowEditor(notes);
    }

    /// <summary><paramref name="notes"/> in the editor, which takes edits from now on.</summary>
    private void ShowEditor(string notes)
    {
        _text = AppViewModel.NormalizedNotes(notes);
        // Raises TextChanged later (several times, as it styles), with the same text once normalized: no edit. Undo never
        // takes the editor back before this text (an empty box), which would save over the notes.
        NotesBox.Load(_text);
        // What the editor gives back is what later changes are compared with, so a load alone is never an edit.
        _text = NotesBox.CurrentText();
        _editable = true;
        ShowPane(NotesBox);
    }

    /// <summary>The editor, the placeholder (its ring only after <see cref="SpinnerDelay"/>) or the unreadable message.</summary>
    private void ShowPane(FrameworkElement pane)
    {
        NotesBox.Visibility = Shown(pane == NotesBox);
        Placeholder.Visibility = Shown(pane == Placeholder);
        UnreadablePane.Visibility = Shown(pane == UnreadablePane);
        _spinnerTimer.Stop();
        LoadingRing.IsActive = false;
        LoadingRing.Opacity = 0;
        if (pane == Placeholder) _spinnerTimer.Start();
    }

    /// <summary>A change typed in the editor goes to the model, with <c>\n</c> line breaks; nothing before the notes were read.</summary>
    private void OnTextChanged()
    {
        if (!_editable || _model is not { IsClosing: false } model) return;
        var text = NotesBox.CurrentText();
        if (text == _text) return;
        _text = text;
        if (_recording) model.EditRecordingNotes(text);
        else if (_folder is { } folder) model.EditNotes(text, folder);
    }

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
}
