using System.Diagnostics;
using System.Runtime.InteropServices;
using EchoDiar.App.ViewModels;
using EchoDiar.Core.Audio;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Settings;
using EchoDiar.Platform.Audio;
using EchoDiar.Platform.SystemServices;
#if HAS_UNO
using EchoDiar.Platform.Windowing;
#endif
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.Security.Authorization.AppCapabilityAccess;

namespace EchoDiar.App.Views;

/// <summary>
/// The "Set up EchoDiar" window (macOS PermissionsOnboarding.swift <c>OnboardingWindow</c> and SetupWizard.swift
/// <c>SetupWizardView</c>): the steps of <see cref="SetupWizardViewModel"/>, which holds every rule; here the Welcome
/// step, the consent notice, microphone access with a live level meter, and a system audio test. A new one is made for
/// each show and closed when done, so "Run setup again" starts from the first step; the main window stays usable
/// meanwhile (macOS). Its close button and Alt+F4 count as "Skip setup"; <see cref="CloseForShutdown"/> (quitting) does
/// not. After <see cref="Window.Closed"/> nothing touches its controls; the meter's mic, the loopback and the tone are let
/// go off the UI thread.
/// </summary>
public sealed partial class OnboardingWindow : Window
{
    /// <summary>The client area in DIPs (macOS 760 × 560 pt): taller, as Windows' text and buttons are.</summary>
    private const double ClientWidth = 800;
    private const double ClientHeight = 600;

    /// <summary>The loading ring shows only when the AI steps take longer than this, so fast loads do not flash it.</summary>
    private static readonly TimeSpan LoadingDelay = TimeSpan.FromMilliseconds(150);

    private const string CopyGlyph = "";
    private const string CopiedGlyph = "";

    /// <summary>15 Hz: the level meters (macOS SystemAudioTest ticks).</summary>
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(67);

    /// <summary>The test listens 3 s at 15 Hz and plays its tone at the fifth tick, inside the capture (macOS).</summary>
    private const int TestTicks = 45;
    private const int ToneTick = 4;
    private const float SilenceThreshold = 0.001f;

    private readonly AppViewModel _model;
    private readonly SetupWizardViewModel _wizard;
    private readonly AppCapability _microphone = AppCapability.Create("microphone");
    private readonly DispatcherQueueTimer _micTimer;
    private readonly DispatcherQueueTimer _loadingTimer;

    /// <summary>The step whose panel or content shows; null before the first <see cref="Render"/>.</summary>
    private SetupStep? _shownStep;

    /// <summary><see cref="StepHost"/>'s content was built for a loaded wizard.</summary>
    private bool _builtLoaded;

    /// <summary>The steps <see cref="StepList"/> lists, in order.</summary>
    private IReadOnlyList<SetupStep> _listedSteps = [];

    /// <summary>The step list's selection is being set from the wizard: its change is not the user's.</summary>
    private bool _syncing;

    /// <summary>Set first in <see cref="Window.Closed"/>: no handler touches a control after it.</summary>
    private bool _closing;

    /// <summary>Set by <see cref="CloseForShutdown"/>: the app quits, and the setup is not completed.</summary>
    private bool _shuttingDown;

    private AppCapabilityAccessStatus _micStatus = AppCapabilityAccessStatus.UserPromptRequired;

    /// <summary>The meter's mic should run (UI thread); the capture itself is opened and closed on <see cref="_micWork"/>.</summary>
    private bool _micWanted;

    /// <summary>Access is on, but no mic could be opened (UI thread): the step says so instead of "on".</summary>
    private bool _micMissing;

    /// <summary>The meter's mic opens and closes in order, off the UI thread: a close queued during a slow open waits for it.</summary>
    private Task _micWork = Task.CompletedTask;

    /// <summary>Touched only on <see cref="_micWork"/>.</summary>
    private MicCapture? _micCapture;

    /// <summary>The loudest sample since the last tick, written by the capture threads.</summary>
    private volatile float _micPeak;
    private volatile float _systemPeak;

    private TestPhase _testPhase;
    private string? _testError;
    private CancellationTokenSource? _testCancel;

    private enum TestPhase { Idle, Running, Heard, Silent, Failed }

    public OnboardingWindow(AppViewModel model, WindowId near)
    {
        _model = model;
        _wizard = new SetupWizardViewModel(model, Close);
        InitializeComponent();
        Title = Loc.T("Set up EchoDiar");
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "EchoDiar.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        // Standard Mica, else Desktop Acrylic; with neither, RootGrid keeps the theme's solid background (as MainWindow).
        SystemBackdrop? backdrop = MicaController.IsSupported() ? new MicaBackdrop { Kind = MicaKind.Base }
            : DesktopAcrylicController.IsSupported() ? new DesktopAcrylicBackdrop()
            : null;
        if (backdrop is not null)
        {
            SystemBackdrop = backdrop;
            RootGrid.Background = null;
        }
        // The standard title bar, in the app's Light or Dark; only Close (macOS: titled and closable).
        AppWindow.TitleBar.PreferredTheme = TitleBarTheme.UseDefaultAppMode;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }
        Place(near);

        ConsentText.Text = $"\"{Loc.T(GeneralSettingsPage.ConsentMessage)}\"";
        MicDeniedText.Text = Loc.T("Turn on EchoDiar in Windows Settings › Privacy & security › Microphone.");
        SystemAudioText.Text = Loc.T(
            "EchoDiar records the other people on the call from your PC's audio. The test plays a short sound and listens for it.");

        _micTimer = DispatcherQueue.CreateTimer();
        _micTimer.Interval = TickInterval;
        _micTimer.Tick += (_, _) => ShowMicLevel();
        _loadingTimer = DispatcherQueue.CreateTimer();
        _loadingTimer.Interval = LoadingDelay;
        _loadingTimer.IsRepeating = false;
        _loadingTimer.Tick += (_, _) =>
        {
            if (!_closing) LoadingRing.Opacity = 1;
        };
        RerunText.Visibility = _wizard.IsRerun ? Visibility.Visible : Visibility.Collapsed;

        CopyConsentButton.Click += (_, _) => CopyConsent();
        OpenMicSettingsButton.Click += (_, _) => SystemSettingsLinks.OpenMicrophonePrivacy();
        AllowMicButton.Click += (_, _) => _ = AllowMicrophoneAsync();
        TestButton.Click += (_, _) => _ = RunTestAsync();
        TestAgainButton.Click += (_, _) => _ = RunTestAsync();
        SkipSetupButton.Click += (_, _) => _wizard.SkipSetup();
        BackButton.Click += (_, _) => _wizard.Back();
        SkipStepButton.Click += (_, _) => _wizard.SkipStep();
        ContinueButton.Click += (_, _) => _wizard.ContinueStep();
        StepList.SelectionChanged += (_, _) => OnStepPicked();

        Activated += OnActivated;
        Closed += OnClosed;
        _wizard.PropertyChanged += (_, _) => Render();
        Render();
        ShowTest();
        _ = _wizard.LoadAsync();
    }

    /// <summary>
    /// Closes the window as the app quits: unlike its close button, this leaves the setup to show again at the next
    /// launch (macOS: quitting never runs <c>windowShouldClose</c>).
    /// </summary>
    public void CloseForShutdown()
    {
        _shuttingDown = true;
        Close();
    }

    /// <summary>Centered on <paramref name="near"/>'s display, at its scale.</summary>
    private void Place(WindowId near)
    {
        var display = DisplayArea.GetFromWindowId(near, DisplayAreaFallback.Primary);
        var work = display.WorkArea;
        AppWindow.Move(new PointInt32(work.X, work.Y));
        var scale = Scale(display);
#if HAS_UNO
        // Linux: Uno 7's ResizeClient does nothing on X11, and the window manager applies this one a moment later, so it
        // is centered by the size asked for.
        var size = new SizeInt32((int)Math.Round(ClientWidth * scale), (int)Math.Round(ClientHeight * scale));
        X11Windows.ResizeClient(Win32Interop.GetWindowFromWindowId(AppWindow.Id), size.Width, size.Height);
#else
        AppWindow.ResizeClient(new SizeInt32((int)Math.Round(ClientWidth * scale), (int)Math.Round(ClientHeight * scale)));
        var size = AppWindow.Size;
#endif
        AppWindow.Move(new PointInt32(
            work.X + Math.Max(0, (work.Width - size.Width) / 2),
            work.Y + Math.Max(0, (work.Height - size.Height) / 2)));
    }

    // Steps

    /// <summary>Shows the wizard's state: the step list, the current step's panel or content, and the buttons.</summary>
    private void Render()
    {
        if (_closing) return;
        var step = _wizard.Current;
        RenderStepList();
        StepTitleText.Text = SetupWizardViewModel.Title(step);
        WelcomePanel.Visibility = step == SetupStep.Welcome ? Visibility.Visible : Visibility.Collapsed;
        ConsentPanel.Visibility = step == SetupStep.Consent ? Visibility.Visible : Visibility.Collapsed;
        MicrophonePanel.Visibility = step == SetupStep.Microphone ? Visibility.Visible : Visibility.Collapsed;
        SystemAudioPanel.Visibility = step == SetupStep.SystemAudio ? Visibility.Visible : Visibility.Collapsed;
        ShowLoading(!_wizard.CanContinue);
        if (step != _shownStep || _wizard.IsLoaded != _builtLoaded)
        {
            StepHost.Child = _wizard.CanContinue ? _wizard.CreateStepContent(step, RootGrid.Resources) : null;
            _builtLoaded = _wizard.IsLoaded;
        }
        SkipSetupButton.Visibility = step != SetupStep.Done ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = step != SetupStep.Welcome ? Visibility.Visible : Visibility.Collapsed;
        SkipStepButton.Visibility = step is not (SetupStep.Welcome or SetupStep.Done) ? Visibility.Visible : Visibility.Collapsed;
        SkipStepButton.IsEnabled = _wizard.CanContinue;
        ContinueButton.IsEnabled = _wizard.CanContinue;
        ContinueButton.Content = step switch
        {
            SetupStep.Welcome => Loc.T("Set up"),
            SetupStep.Done => Loc.T("Finish"),
            _ => Loc.T("Continue"),
        };
        if (step == _shownStep) return;
        _shownStep = step;
        // Each step opens at its top.
        StepScroller.ChangeView(null, 0, null, true);
        if (step == SetupStep.Microphone) RefreshMicrophone();
        else SyncMicMeter();
    }

    /// <summary>
    /// One row per step to show: a check once answered, the current one selected, the ones not visited yet off (macOS
    /// <c>StepRow</c>). The rows are made again only when the steps change, so the list keeps its focus.
    /// </summary>
    private void RenderStepList()
    {
        _syncing = true;
        var steps = _wizard.Steps;
        if (!steps.SequenceEqual(_listedSteps))
        {
            _listedSteps = steps;
            StepList.Items.Clear();
            foreach (var step in steps) StepList.Items.Add(new ListViewItem { Tag = step });
        }
        var answeredStyle = (Style)RootGrid.Resources["StepAnsweredIconStyle"];
        var openStyle = (Style)RootGrid.Resources["StepOpenIconStyle"];
        foreach (var item in StepList.Items.OfType<ListViewItem>())
        {
            var step = (SetupStep)item.Tag;
            var answered = _wizard.Answered.Contains(step);
            var title = SetupWizardViewModel.Title(step);
            // A Grid, not a StackPanel, so a long title is trimmed to the column (macOS lineLimit(1)).
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new FontIcon { Style = answered ? answeredStyle : openStyle, VerticalAlignment = VerticalAlignment.Center });
            var text = new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            item.Content = row;
            item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            item.IsEnabled = _wizard.Visited.Contains(step);
            AutomationProperties.SetName(item, title);
            AutomationProperties.SetItemStatus(item, answered ? Loc.T("Done") : "");
        }
        StepList.SelectedIndex = steps.ToList().IndexOf(_wizard.Current);
        _syncing = false;
    }

    /// <summary>A click (or the arrow keys) in the step list: opens that step when it was visited; only navigates.</summary>
    private void OnStepPicked()
    {
        if (_syncing || _closing) return;
        if (StepList.SelectedItem is ListViewItem { Tag: SetupStep step }) _wizard.GoTo(step);
        // A step not visited yet keeps the current one selected.
        Render();
    }

    /// <summary>The AI steps wait for the models and the keys; the ring runs only while it shows (Uno hidden-ring CPU).</summary>
    private void ShowLoading(bool loading)
    {
        if (loading == LoadingRing.IsActive) return;
        LoadingRing.IsActive = loading;
        LoadingRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        LoadingRing.Opacity = 0;
        if (loading) _loadingTimer.Start();
        else _loadingTimer.Stop();
    }

    /// <summary>The window comes back to the front (from Windows' settings, the consent dialog): access is read again (macOS didBecomeActive).</summary>
    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_closing || args.WindowActivationState == WindowActivationState.Deactivated) return;
        if (_wizard.Current == SetupStep.Microphone) RefreshMicrophone();
    }

    /// <summary>
    /// The close button and Alt+F4 count as "Skip setup" (the pending AI answer is written and the setup completed), once
    /// only: not after Skip setup or Finish, nor when the app quits.
    /// </summary>
    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closing = true;
        Activated -= OnActivated;
        _wizard.Detach();
        if (!_shuttingDown) _wizard.Complete();
        _micTimer.Stop();
        _loadingTimer.Stop();
        LoadingRing.IsActive = false;
        _testCancel?.Cancel();
        _micWanted = false;
        _micWork = _micWork.ContinueWith(_ => StopMic(), TaskScheduler.Default);
    }

    // Before you record

    /// <summary>The message on the clipboard; the button says "Copied" from then on (macOS).</summary>
    private void CopyConsent()
    {
        if (!GeneralSettingsPage.CopyConsentMessage()) return;
        CopyConsentText.Text = Loc.T("Copied");
        CopyConsentIcon.Glyph = CopiedGlyph;
    }

    // Microphone

    /// <summary>Reads the access state (no prompt), shows it, and runs the meter while access is on.</summary>
    private void RefreshMicrophone()
    {
        if (_closing) return;
        _micStatus = MicrophoneAccess();
        // One connected meanwhile opens now (nothing happens when it is open already).
        if (_micMissing && _micWanted) OpenMic();
        ShowMicrophone();
        SyncMicMeter();
    }

    private void ShowMicrophone()
    {
        var missing = _micMissing && _micStatus == AppCapabilityAccessStatus.Allowed;
        var on = _micStatus == AppCapabilityAccessStatus.Allowed && !missing;
        var off = _micStatus is AppCapabilityAccessStatus.DeniedByUser or AppCapabilityAccessStatus.DeniedBySystem
            or AppCapabilityAccessStatus.NotDeclaredByApp;
        MicStatusText.Text = Loc.T(_micStatus switch
        {
            AppCapabilityAccessStatus.Allowed when missing => "No microphone could be opened. Connect one to record your voice.",
            AppCapabilityAccessStatus.Allowed => "Microphone access is on.",
            AppCapabilityAccessStatus.DeniedByUser => "Microphone access is off.",
            AppCapabilityAccessStatus.DeniedBySystem or AppCapabilityAccessStatus.NotDeclaredByApp => "Microphone access is blocked on this PC.",
            _ => "Microphone access has not been requested yet.",
        });
        MicOnIcon.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        MicOffIcon.Visibility = off ? Visibility.Visible : Visibility.Collapsed;
        MicUnknownIcon.Visibility = !on && !off ? Visibility.Visible : Visibility.Collapsed;
        MicTrack.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        MicDeniedText.Visibility = off ? Visibility.Visible : Visibility.Collapsed;
        OpenMicSettingsButton.Visibility = off ? Visibility.Visible : Visibility.Collapsed;
        AllowMicButton.Visibility = !on && !off && !missing ? Visibility.Visible : Visibility.Collapsed;
    }

    private AppCapabilityAccessStatus MicrophoneAccess()
    {
        try
        {
            return _microphone.CheckAccess();
        }
        catch (Exception e)
        {
            AppLog.Warning("app", $"could not read the microphone access: {AppLog.Describe(e)}");
            return AppCapabilityAccessStatus.UserPromptRequired;
        }
    }

    /// <summary>
    /// "Allow Microphone": asks Windows. A full-trust app may get no prompt from the request; opening the mic then shows
    /// the system's consent dialog, and the window's next activation reads the answer.
    /// </summary>
    private async Task AllowMicrophoneAsync()
    {
        AllowMicButton.IsEnabled = false;
        try
        {
            await _microphone.RequestAccessAsync();
        }
        catch (Exception e)
        {
            AppLog.Error("app", $"the microphone access request failed: {AppLog.Describe(e)}");
        }
        if (_closing) return;
        AllowMicButton.IsEnabled = true;
        RefreshMicrophone();
        if (_micStatus != AppCapabilityAccessStatus.UserPromptRequired) return;
        var endpointId = _model.Settings.MicDeviceUID;
        _micWork = _micWork.ContinueWith(_ =>
        {
            StartMic(endpointId);
            StopMic();
        }, TaskScheduler.Default);
    }

    /// <summary>The meter runs on the Microphone step while access is on and the window is open.</summary>
    private void SyncMicMeter()
    {
        var wanted = !_closing && _wizard.Current == SetupStep.Microphone && _micStatus == AppCapabilityAccessStatus.Allowed;
        if (wanted == _micWanted) return;
        _micWanted = wanted;
        if (wanted)
        {
            _micPeak = 0;
            OpenMic();
            _micTimer.Start();
        }
        else
        {
            _micWork = _micWork.ContinueWith(_ => StopMic(), TaskScheduler.Default);
            _micTimer.Stop();
            if (!_closing) MicFill.Width = 0;
        }
    }

    /// <summary>Opens the mic a recording would use for the meter; when none opens, the step says so.</summary>
    private void OpenMic()
    {
        var endpointId = _model.Settings.MicDeviceUID;
        _micWork = _micWork.ContinueWith(_ =>
        {
            StartMic(endpointId);
            var missing = _micCapture is null;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_closing || !_micWanted || _micMissing == missing) return;
                _micMissing = missing;
                ShowMicrophone();
            });
        }, TaskScheduler.Default);
    }

    /// <summary>Opens the picked mic, else the default one (the picked one may be gone). On <see cref="_micWork"/>.</summary>
    private void StartMic(string? endpointId)
    {
        if (_micCapture is not null) return;
        string?[] ids = endpointId is null ? [null] : [endpointId, null];
        foreach (var id in ids)
        {
            MicCapture? capture = null;
            try
            {
                capture = new MicCapture(id);
                // Unhandled, a capture error would end the app.
                capture.Failed += e => AppLog.Warning("app", $"the onboarding mic failed: {AppLog.Describe(e)}");
                capture.Start(OnMicSamples);
                _micCapture = capture;
                return;
            }
            catch (Exception e)
            {
                AppLog.Warning("app", $"could not open the mic for the onboarding meter: {AppLog.Describe(e)}");
                capture?.Dispose();
            }
        }
    }

    /// <summary>On <see cref="_micWork"/>.</summary>
    private void StopMic()
    {
        var capture = _micCapture;
        _micCapture = null;
        try
        {
            capture?.Dispose();
        }
        catch (Exception e)
        {
            AppLog.Warning("app", $"could not close the onboarding mic: {AppLog.Describe(e)}");
        }
    }

    private void OnMicSamples(ReadOnlySpan<float> samples, long time, int rate) => _micPeak = Math.Max(_micPeak, Peak(samples));

    private void ShowMicLevel()
    {
        if (_closing) return;
        var peak = _micPeak;
        _micPeak = 0;
        MicFill.Width = MicTrack.ActualWidth * Fraction(peak);
    }

    // System audio

    /// <summary>
    /// macOS SystemAudioTest <c>run</c>: listens 3 s on the default output's loopback (which, unlike the recording's
    /// process loopback, hears EchoDiar's own sound) while a short tone plays at the fifth tick; heard when the loudest
    /// sample passes -60 dBFS.
    /// </summary>
    private async Task RunTestAsync()
    {
        if (_closing || _testPhase == TestPhase.Running) return;
        var cancel = new CancellationTokenSource();
        _testCancel = cancel;
        _testPhase = TestPhase.Running;
        _testError = null;
        _systemPeak = 0;
        ShowTest();

        LoopbackCapture? loopback = null;
        AudioPlayer? player = null;
        string? tone = null;
        var result = TestPhase.Idle;
        try
        {
            var capture = LoopbackCapture.Endpoint();
            loopback = capture;
            // Unhandled, a capture error would end the app.
            capture.Failed += e => AppLog.Warning("app", $"the onboarding loopback failed: {AppLog.Describe(e)}");
            await Task.Run(() => capture.Start(OnSystemSamples));
            tone = await Task.Run(WriteTone);
            var loudest = 0f;
            for (var tick = 0; tick < TestTicks; tick++)
            {
                await Task.Delay(TickInterval, cancel.Token);
                if (tick == ToneTick) player = PlayTone(tone);
                var peak = _systemPeak;
                _systemPeak = 0;
                loudest = Math.Max(loudest, peak);
                if (!_closing) SystemFill.Width = SystemTrack.ActualWidth * Fraction(peak);
            }
            result = loudest > SilenceThreshold ? TestPhase.Heard : TestPhase.Silent;
        }
        catch (OperationCanceledException)
        {
            result = TestPhase.Idle;
        }
        catch (Exception e)
        {
            AppLog.Error("app", $"the system audio test could not start: {AppLog.Describe(e)}");
            result = TestPhase.Failed;
            _testError = e.Message;
        }
        finally
        {
            player?.Dispose();
            var path = tone;
            var capture = loopback;
            _ = Task.Run(() =>
            {
                try
                {
                    capture?.Dispose();
                }
                catch (Exception e)
                {
                    AppLog.Warning("app", $"could not close the onboarding loopback: {AppLog.Describe(e)}");
                }
                DeleteTone(path);
            });
            cancel.Dispose();
            if (_testCancel == cancel) _testCancel = null;
        }
        if (_closing) return;
        _testPhase = result;
        ShowTest();
    }

    private void OnSystemSamples(ReadOnlySpan<float> samples, long time, int rate) =>
        _systemPeak = Math.Max(_systemPeak, Peak(samples));

    /// <summary>Plays the tone on the default output (macOS: afplay); a failure leaves the test to hear silence (macOS).</summary>
    private static AudioPlayer? PlayTone(string path)
    {
        AudioPlayer? player = null;
        try
        {
            player = new AudioPlayer(path, PlaybackChannels.Mixed);
            player.Play();
            return player;
        }
        catch (Exception e)
        {
            AppLog.Error("app", $"could not play the test sound: {AppLog.Describe(e)}");
            player?.Dispose();
            return null;
        }
    }

    /// <summary>A 0.5 s 880 Hz tone with 20 ms fades, as a mono 48 kHz CAF in the temp folder.</summary>
    private static string WriteTone()
    {
        const int rate = 48_000;
        const int frames = rate / 2;
        const int fade = rate / 50;
        var samples = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            var envelope = Math.Min(1.0, Math.Min(i, frames - 1 - i) / (double)fade);
            samples[i] = (float)(0.25 * envelope * Math.Sin(2 * Math.PI * 880 * i / rate));
        }
        var path = Path.Combine(Path.GetTempPath(), $"EchoDiar-test-tone-{Guid.NewGuid():N}.caf");
        try
        {
            using var writer = new CafFile.Writer(path, rate, 1, CafFile.SampleFormat.Float32);
            writer.Append(samples);
            writer.Finish();
        }
        catch
        {
            // A half-written file is not left in the temp folder; closed first by the using.
            DeleteTone(path);
            throw;
        }
        return path;
    }

    private static void DeleteTone(string? path)
    {
        if (path is null) return;
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AppLog.Warning("app", $"could not delete the test sound: {AppLog.Describe(e)}");
        }
    }

    /// <summary>The step's controls for the test's phase (macOS SystemAudioStep).</summary>
    private void ShowTest()
    {
        if (_closing) return;
        var phase = _testPhase;
        TestButton.Visibility = phase == TestPhase.Idle ? Visibility.Visible : Visibility.Collapsed;
        ListeningPanel.Visibility = phase == TestPhase.Running ? Visibility.Visible : Visibility.Collapsed;
        ResultPanel.Visibility = phase is TestPhase.Heard or TestPhase.Silent or TestPhase.Failed ? Visibility.Visible : Visibility.Collapsed;
        HeardIcon.Visibility = phase == TestPhase.Heard ? Visibility.Visible : Visibility.Collapsed;
        SilentIcon.Visibility = phase == TestPhase.Silent ? Visibility.Visible : Visibility.Collapsed;
        FailedIcon.Visibility = phase == TestPhase.Failed ? Visibility.Visible : Visibility.Collapsed;
        ResultText.Text = phase switch
        {
            TestPhase.Heard => Loc.T("System audio works."),
            TestPhase.Silent => Loc.T("EchoDiar heard only silence."),
            TestPhase.Failed => Loc.T("The test could not start."),
            _ => "",
        };
        ResultDetailText.Text = phase switch
        {
            TestPhase.Silent => Loc.T("Check that your speakers or headphones are on and not muted, then test again."),
            TestPhase.Failed => _testError ?? "",
            _ => "",
        };
        ResultDetailText.Visibility = ResultDetailText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (phase != TestPhase.Running) SystemFill.Width = 0;
    }

    // Levels

    private static float Peak(ReadOnlySpan<float> samples)
    {
        var peak = 0f;
        foreach (var sample in samples) peak = Math.Max(peak, Math.Abs(sample));
        return peak;
    }

    /// <summary>A peak level (0...1) on a -60...0 dBFS scale (macOS LevelMeter).</summary>
    private static double Fraction(float level) =>
        level > 0 ? Math.Clamp((20 * Math.Log10(level) + 60) / 60, 0, 1) : 0;

#if HAS_UNO
    // LINUX-PERMANENT: X pixels per DIP, one scale for every monitor under XWayland (spike 1.3).
    private static double Scale(DisplayArea display) => X11Displays.Scale();
#else
    private static double Scale(DisplayArea display)
    {
        var monitor = Win32Interop.GetMonitorFromDisplayId(display.DisplayId);
        return GetDpiForMonitor(monitor, MdtEffectiveDpi, out var dpi, out _) >= 0 && dpi > 0 ? dpi / 96.0 : 1;
    }

    private const int MdtEffectiveDpi = 0;

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);
#endif
}
