using System.ComponentModel;
using EchoDiar.App.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI.ViewManagement;

namespace EchoDiar.App.Views;

/// <summary>
/// The open import placeholder (macOS AudioImportDetail), shown by <see cref="MainWindow"/> for a conversation route whose
/// id is an import's: the loading pane while it is queued or importing, its reason and Remove once it failed.
/// </summary>
public sealed partial class AudioImportView : UserControl
{
    /// <summary>How long the loading pane shows without its ring, as ConversationView's.</summary>
    private static readonly TimeSpan SpinnerDelay = TimeSpan.FromMilliseconds(150);

    private static readonly UISettings UISettings = new();

    private readonly AppViewModel _model;
    private readonly Guid _id;

    /// <summary>Fades the loading pane's ring in after <see cref="SpinnerDelay"/>.</summary>
    private readonly DispatcherQueueTimer _spinnerTimer;

    /// <summary>The failed state shows; null before the first <see cref="Update"/>.</summary>
    private bool? _failedShown;

    public AudioImportView(AppViewModel model, Guid id)
    {
        _model = model;
        _id = id;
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
        RemoveButton.Click += (_, _) => _model.RemoveAudioImport(_id);
        Loaded += (_, _) =>
        {
            _model.PropertyChanged += OnModelChanged;
            Update();
        };
        Unloaded += (_, _) =>
        {
            _model.PropertyChanged -= OnModelChanged;
            _spinnerTimer.Stop();
            _failedShown = null;
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppViewModel.AudioImports)) Update();
    }

    /// <summary>The import gone (removed, or its conversation listed): the route changes in the same update.</summary>
    private void Update()
    {
        if (_model.FindAudioImport(_id) is not { } item) return;
        var failed = item.State == AudioImportState.Failed;
        if (failed) RecordingCard.SetText(ReasonText, item.Failure ?? "");
        if (failed == _failedShown) return;
        _failedShown = failed;
        _spinnerTimer.Stop();
        LoadingRing.IsActive = false;
        LoadingRing.Opacity = 0;
        LoadingPane.Visibility = failed ? Visibility.Collapsed : Visibility.Visible;
        FailedPane.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        if (!failed) _spinnerTimer.Start();
    }
}
