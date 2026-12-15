// Linux's members of the shared VideoPaneView (windows/src/EchoDiar.App/Views/VideoPaneView.xaml.cs, whose own are
// Windows only), for Uno 7.0.65's libVLC MediaPlayer (spike 1.9 defects 2-7 and 10, spikes/decisions.md 1.9 "Open for
// 6.3"). Same public API, one difference: Released is raised while Player still returns the player.
// - One MediaPlayer for the whole process, never disposed: releasing a player crashes the process. Every pane attaches
//   it; Close pauses it, clears its Source and detaches it (a detached player still playing opens its own window).
// - No audio and no mute: Uno's libVLC instance is EchoDiar's, with no audio output at all (Shims/UnoMediaPlayer.cs);
//   a muted libVLC stream was saved by WirePlumber and muted every later stream of its role (6.4).
// - Pause() pauses only (Uno's toggles, Shims/UnoMediaPlayer.cs), and each opened video plays for a moment, hidden,
//   then pauses: opened paused (Uno's --start-paused), libVLC neither shows a paused seek's frame nor draws the picture
//   again after a resize (white, Uno's window background) until it has played (6.4, measured in the build VM).
// - A size change while paused also seeks to the same position, so the picture is drawn again at the new size; so does
//   showing libVLC's window again while paused: a paused libVLC draws a seek's frame once, and the one drawn while its
//   window was hidden is not on it (after an open the controller's seek can come before the window is shown, or libVLC's
//   first pictures are counted late; the pane stayed black, 16.4).
// - A poster frame (extracted by ffmpeg, Platform's PosterFrames) covers the picture where libVLC draws none: before its
//   first picture of the file (its window is white) and after a seek into a stretch without frames (a macOS recording
//   has them; libVLC drops the frames before a seek's target). The pane's placeholder shows until the poster is there;
//   the poster goes once libVLC draws pictures again while playing (Linux.Core's PosterGate). libVLC's window is hidden
//   under the poster and painted black, not white (Shims/UnoMediaPlayer.cs). 6.4 D.
// - The picture is hidden by Visibility, not Opacity: Uno's X11 host ignores a native element's opacity. A collapsed
//   picture's X11 window is detached by Uno (unmapped, still libVLC's). The video's Source is set only once libVLC has
//   that window (the presenter made by the picture's template): without it libVLC opens a top-level "VLC media player"
//   window of its own (6.4 test VM; the pane starts collapsed in ConversationView).
// - After the end the player is dead: Source is set again (that revives it) and the failure that follows is ignored.
// - Stretch Uniform and UniformToFill are swapped: the picture is sized to the video's aspect with Stretch Fill.
// - No CommandManager, no StorageFile, no HEVC check (not implemented in Uno; libVLC decodes HEVC in software).
using System.Diagnostics;
using EchoDiar.App.Services;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Linux.Core.Media;
using EchoDiar.Platform.Screen;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.UI.ViewManagement;
using VlcPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace EchoDiar.App.Views;

public sealed partial class VideoPaneView
{
    /// <summary>How long the placeholder shows without its ring: a ring shown for a frame or two reads as a flicker.</summary>
    private static readonly TimeSpan SpinnerDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>A failure this soon after the end is Uno's own broken re-open of the file (spike 1.9 defect 5).</summary>
    private const long EndFailureMilliseconds = 2000;

    /// <summary>How often the open's play-then-pause checks that libVLC plays, and how many checks it waits at most.</summary>
    private static readonly TimeSpan KickInterval = TimeSpan.FromMilliseconds(30);
    private const int KickMaxTicks = 20;

    /// <summary>
    /// How long after the last size change (a splitter drag sends many), or after libVLC's window is shown again, a paused
    /// picture is drawn again.
    /// </summary>
    private static readonly TimeSpan RedrawDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>How long after the last seek the poster is extracted (a drag of the play head seeks many times).</summary>
    private static readonly TimeSpan PosterDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>How often libVLC is looked at: has it drawn a picture of this file, does it draw again.</summary>
    private static readonly TimeSpan WatchInterval = TimeSpan.FromMilliseconds(50);

    private static readonly UISettings UISettings = new();

    /// <summary>The process's one video player, made on first use and never disposed (spike 1.9 defect 2).</summary>
    private static MediaPlayer? _shared;

    /// <summary>The pane the shared player is attached to; null when none. UI thread only.</summary>
    private static VideoPaneView? _owner;

    /// <summary>libVLC's player under <see cref="_shared"/>; null when not found (no poster then).</summary>
    private static VlcPlayer? _vlc;

    private readonly DispatcherQueue _dispatcher;

    /// <summary>Fades the placeholder's ring in after <see cref="SpinnerDelay"/>.</summary>
    private readonly DispatcherQueueTimer _spinnerTimer;

    /// <summary>Pauses the just-opened video once libVLC plays it (<see cref="Kick"/>).</summary>
    private readonly DispatcherQueueTimer _kickTimer;

    /// <summary>Draws the paused picture again after a size change or a show (<see cref="RedrawWhenPaused"/>).</summary>
    private readonly DispatcherQueueTimer _redrawTimer;

    /// <summary>Extracts the poster <see cref="PosterDelay"/> after the last seek.</summary>
    private readonly DispatcherQueueTimer _posterTimer;

    /// <summary>Looks at libVLC every <see cref="WatchInterval"/> while the video is open (<see cref="Watch"/>).</summary>
    private readonly DispatcherQueueTimer _watchTimer;

    /// <summary>The poster frame, over the picture and sized like it; collapsed when none.</summary>
    private readonly Image _poster;

    private readonly PosterGate _posterGate = new();

    /// <summary>Stops the running extraction: a newer seek, <see cref="Close"/>.</summary>
    private CancellationTokenSource? _posterCancel;

    /// <summary>Ticks of the running <see cref="_kickTimer"/>; -1 when no open is being played and paused.</summary>
    private int _kickTicks = -1;

    /// <summary>The position of the last seek.</summary>
    private TimeSpan _seekedTo;

    /// <summary>The position of the poster shown; null when none.</summary>
    private TimeSpan? _posterAt;

    /// <summary>
    /// The picture's template is applied, so Uno has made the X11 window libVLC draws into: from then on it can be
    /// collapsed. A collapsed MediaPlayerElement gets no template (the pane starts collapsed in ConversationView).
    /// </summary>
    private bool _pictureTemplated;

    /// <summary>An open that waits for libVLC's window (<see cref="OpenWhenWindow"/>); null when none.</summary>
    private (string Path, int Generation)? _openWaiting;

    /// <summary>A poster is being waited for (<see cref="_posterTimer"/> or its extraction runs).</summary>
    private bool _posterPending;

    /// <summary>
    /// libVLC has drawn a picture of this file while playing (a video output, and pictures in its statistics): before
    /// that it draws none for a paused seek either, and its window stays empty.
    /// </summary>
    private bool _hasPicture;

    /// <summary>The video loaded; null when none.</summary>
    private string? _path;

    /// <summary>Bumped by <see cref="Close"/>, so an open still running or a late player event is dropped.</summary>
    private int _generation;

    /// <summary>The loaded video's width over height as shown; 0 until measured.</summary>
    private double _aspect;

    /// <summary>The video could not be opened: the card stays empty.</summary>
    private bool _failed;

    private bool _showsGap;

    /// <summary><see cref="Environment.TickCount64"/> of the last end of the video.</summary>
    private long _endedAt = long.MinValue;

    public VideoPaneView()
    {
        // Before the MediaPlayerElement makes its first MediaPlayer (when its template is applied).
        UnoMediaPlayer.UseEchoDiarInstance();
        InitializeComponent();
        // Hidden by Visibility instead (UpdateCover), once its template is applied: a collapsed MediaPlayerElement gets
        // none, so libVLC would get no window to draw into and open its own top-level "VLC media player" window.
        Picture.Opacity = 1;
        Picture.Loaded += (_, _) => CheckTemplate();
        Picture.SizeChanged += (_, _) => CheckTemplate();
        _dispatcher = DispatcherQueue;
        _spinnerTimer = DispatcherQueue.CreateTimer();
        _spinnerTimer.Interval = SpinnerDelay;
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (t, _) =>
        {
            t.Stop();
            if (!ShowsLoading) return;
            LoadingRing.OpacityTransition = UISettings.AnimationsEnabled ? new ScalarTransition() : null;
            LoadingRing.IsActive = true;
            LoadingRing.Opacity = 1;
        };
        _kickTimer = DispatcherQueue.CreateTimer();
        _kickTimer.Interval = KickInterval;
        _kickTimer.IsRepeating = true;
        _kickTimer.Tick += (_, _) => OnKickTick();
        _redrawTimer = DispatcherQueue.CreateTimer();
        _redrawTimer.Interval = RedrawDelay;
        _redrawTimer.IsRepeating = false;
        _redrawTimer.Tick += (t, _) =>
        {
            t.Stop();
            Redraw();
        };
        _posterTimer = DispatcherQueue.CreateTimer();
        _posterTimer.Interval = PosterDelay;
        _posterTimer.IsRepeating = false;
        _posterTimer.Tick += (t, _) =>
        {
            t.Stop();
            ExtractPoster();
        };
        _watchTimer = DispatcherQueue.CreateTimer();
        _watchTimer.Interval = WatchInterval;
        _watchTimer.IsRepeating = true;
        _watchTimer.Tick += (_, _) => Watch();
        // Over the picture, under the click layer: the .xaml is Windows', so it is added here.
        _poster = new Image { IsHitTestVisible = false, Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAccessibilityView(_poster, AccessibilityView.Raw);
        var root = (Panel)Picture.Parent;
        root.Children.Insert(root.Children.IndexOf(Picture) + 1, _poster);
        ClickLayer.Tapped += (_, e) =>
        {
            e.Handled = true;
            PlayPauseRequested?.Invoke();
        };
        SizeChanged += (_, _) =>
        {
            FitPicture();
            RedrawWhenPaused();
        };
    }

    /// <summary>The picture was clicked: the playback controller plays or pauses (the pane never does by itself).</summary>
    public event Action? PlayPauseRequested;

    /// <summary>The video is open: <see cref="Player"/> is set and can be driven. Raised on the UI thread.</summary>
    public event Action? Ready;

    /// <summary>
    /// The open video goes away (<see cref="Close"/>, another <see cref="Load"/>, or it failed after
    /// <see cref="Ready"/>). Raised on the UI thread, only after a <see cref="Ready"/>, while <see cref="Player"/> still
    /// returns the shared player (so its handlers can be removed from it); null right after.
    /// </summary>
    public event Action? Released;

    /// <summary>The video is open (<see cref="Ready"/> was raised for it).</summary>
    public bool IsReady { get; private set; }

    /// <summary>
    /// The shared silent player while this pane's video is open, for the playback controller (position, play, pause);
    /// null until <see cref="Ready"/> and after <see cref="Close"/>. Do not dispose it.
    /// </summary>
    public MediaPlayer? Player => IsReady ? _shared : null;

    /// <summary>The play head is outside the recorded picture: "No screen recording at this point" covers it.</summary>
    public bool ShowsGap
    {
        get => _showsGap;
        set
        {
            if (value == _showsGap) return;
            _showsGap = value;
            UpdateCover();
        }
    }

    /// <summary>
    /// Shows <paramref name="videoPath"/> (an mp4) unless it is already loaded: the placeholder at once, the picture
    /// once it is open. Null closes the video (<see cref="Close"/>).
    /// </summary>
    public void Load(string? videoPath)
    {
        if (videoPath == _path) return;
        Close();
        if (videoPath is null) return;
        _path = videoPath;
        _spinnerTimer.Start();
        UpdateCover();
        StartupTrace.Write($"video pane: placeholder for {videoPath}");
        _ = OpenAsync(videoPath, _generation);
    }

    /// <summary>
    /// Stops the video at once and lets its file go (the file can be deleted after it), detaches the shared player and
    /// shows the empty card. Safe to call at any time, again too.
    /// </summary>
    public void Close()
    {
        _generation++;
        _spinnerTimer.Stop();
        StopKick();
        _redrawTimer.Stop();
        _watchTimer.Stop();
        DropPoster();
        Release();
        if (_owner == this) Detach();
        _openWaiting = null;
        _path = null;
        _aspect = 0;
        _failed = false;
        _showsGap = false;
        _hasPicture = false;
        _endedAt = long.MinValue;
        FitPicture();
        UpdateCover();
    }

    /// <summary>Checks and measures the file off the UI thread, then attaches the shared player and opens it.</summary>
    private async Task OpenAsync(string path, int generation)
    {
        double aspect;
        try
        {
            aspect = await Task.Run(() =>
            {
                if (!File.Exists(path)) throw new FileNotFoundException($"{Path.GetFileName(path)} is missing", path);
                return VideoProbe.DisplayAspect(path) ?? 0;
            });
        }
        catch (Exception e)
        {
            if (generation != _generation) return;
            AppLog.Error("playback", $"could not open the {Path.GetExtension(path)} video: {AppLog.Describe(e)}");
            _failed = true;
            _spinnerTimer.Stop();
            UpdateCover();
            return;
        }
        // Closed or another video loaded meanwhile.
        if (generation != _generation) return;
        _aspect = aspect;
        FitPicture();
        _openWaiting = (path, generation);
        OpenWhenWindow();
    }

    /// <summary>
    /// Sets the waiting open's Source once libVLC's player has the picture's X11 window: never before, or libVLC opens a
    /// top-level window of its own (it makes its video output as soon as it decodes, paused too). The window comes with
    /// the picture's template; a still collapsed pane gets it when it is laid out (<see cref="CheckTemplate"/>).
    /// </summary>
    private void OpenWhenWindow()
    {
        if (_openWaiting is not { } open) return;
        if (open.Generation != _generation)
        {
            _openWaiting = null;
            return;
        }
        if (!_pictureTemplated) Picture.ApplyTemplate();
        NoteTemplate();
        try
        {
            var player = Attach();
            TracePoster($"{Path.GetFileName(open.Path)}: libVLC's window 0x{_vlc?.XWindow ?? 0:x}");
            if (_vlc is { } vlc && vlc.XWindow == 0)
            {
                TracePoster($"{Path.GetFileName(open.Path)} waits for libVLC's window");
                return;
            }
            _openWaiting = null;
            // Opens asynchronously: MediaOpened or MediaFailed follows.
            player.Source = MediaSource.CreateFromUri(new Uri(open.Path));
        }
        catch (Exception e)
        {
            _openWaiting = null;
            OnFailed(AppLog.Describe(e));
        }
    }

    /// <summary>The picture was loaded or laid out: <see cref="NoteTemplate"/>, then the open that waits.</summary>
    private void CheckTemplate()
    {
        NoteTemplate();
        if (_pictureTemplated && _openWaiting is not null) OpenWhenWindow();
    }

    /// <summary>
    /// Notes that the picture's presenter and its X11 window exist (a template root alone is not enough: Uno makes the
    /// presenter later), and then paints that window black. When Uno's internals differ (a presenter without the
    /// expected window field), the presenter alone counts.
    /// </summary>
    private void NoteTemplate()
    {
        if (_pictureTemplated) return;
        if (UnoMediaPlayer.PictureWindow(Picture, out var reason) is null &&
            reason is "no presenter" or "no presenter extension")
        {
            return;
        }
        _pictureTemplated = true;
        UnoMediaPlayer.PaintBlack(Picture);
        UpdateCover();
    }

    /// <summary>The shared player, attached to this pane; taken from the pane that still has it.</summary>
    private MediaPlayer Attach()
    {
        var player = _shared ??= CreateSharedPlayer();
        if (_owner == this) return player;
        // The previous conversation's pane is unloaded after this one loads.
        _owner?.Close();
        Picture.SetMediaPlayer(player);
        _owner = this;
        return player;
    }

    /// <summary>Pauses the shared player, clears its Source and detaches it from this pane, in that order (spike 1.9).</summary>
    private void Detach()
    {
        _owner = null;
        try
        {
            if (_shared is { } player)
            {
                player.Pause();
                player.Source = null;
            }
        }
        catch (Exception e)
        {
            AppLog.Warning("playback", $"could not stop the video: {AppLog.Describe(e)}");
        }
        Picture.SetMediaPlayer(null);
    }

    /// <summary>Not ready any more; <see cref="Released"/> first, while <see cref="Player"/> still returns the player.</summary>
    private void Release()
    {
        if (!IsReady) return;
        Released?.Invoke();
        IsReady = false;
    }

    /// <summary>
    /// Silent (no audio output: <see cref="UnoMediaPlayer.UseEchoDiarInstance"/>), not playing by itself, its
    /// <c>Pause()</c> never resuming; its events go to the pane it is attached to, on its UI thread, while that pane's
    /// generation is unchanged. Its CommandManager is not implemented on Linux (and Linux has no system media keys).
    /// </summary>
    private static MediaPlayer CreateSharedPlayer()
    {
        var player = new MediaPlayer { AutoPlay = false };
        if (UnoMediaPlayer.MakePauseIdempotent(player))
        {
            UnoMediaPlayer.ReportSeeks(player, position => Route(pane => pane.OnSeeked(position)));
        }
        _vlc = UnoMediaPlayer.VlcPlayerOf(player);
        player.MediaOpened += (_, _) => Route(pane => pane.OnOpened());
        player.MediaEnded += (_, _) => Route(pane => pane.OnEnded());
        player.MediaFailed += (_, args) =>
        {
            var reason = $"{args.Error} {args.ExtendedErrorCode?.HResult:X8} {args.ErrorMessage}";
            Route(pane => pane.OnFailed(reason));
        };
        return player;
    }

    private static void Route(Action<VideoPaneView> handle)
    {
        var pane = _owner;
        if (pane is null) return;
        var generation = pane._generation;
        pane._dispatcher.TryEnqueue(() =>
        {
            if (_owner == pane && pane._generation == generation) handle(pane);
        });
    }

    /// <summary>The video is open (first open, or the re-open after its end): played for a moment, then ready.</summary>
    private void OnOpened()
    {
        // A late open of the previous source finds this one not parsed yet (no duration).
        if (_shared is not { } player || player.PlaybackSession.NaturalDuration <= TimeSpan.Zero) return;
        if (_kickTicks >= 0) return;
        Kick(player);
    }

    /// <summary>
    /// Plays the just-opened video until libVLC plays it (a few frames; hidden on the first open, silent), then pauses
    /// it and goes on with <see cref="FinishOpen"/>. Opened paused (Uno's <c>--start-paused</c>), libVLC draws no frame
    /// for a paused seek until it has played once (checked in the build VM, 6.4 fixes): the play head's frame after a
    /// switch, after the end and after a size change needs it.
    /// </summary>
    private void Kick(MediaPlayer player)
    {
        try
        {
            player.Play();
        }
        catch (Exception e)
        {
            AppLog.Error("playback", $"could not start the opened video: {AppLog.Describe(e)}");
            FinishOpen();
            return;
        }
        _kickTicks = 0;
        _kickTimer.Start();
    }

    private void OnKickTick()
    {
        if (_kickTicks < 0 || _shared is not { } player || _owner != this)
        {
            StopKick();
            return;
        }
        _kickTicks++;
        // Two ticks at least: libVLC's input must reach its playing state, not only be asked to; and until it has drawn
        // a picture (a file whose first frame comes late has none: the poster covers it).
        var playing = _vlc?.State == LibVLCSharp.Shared.VLCState.Playing && DisplayedPictures(_vlc) > 0;
        if ((!playing || _kickTicks < 2) && _kickTicks < KickMaxTicks) return;
        StopKick();
        try
        {
            player.Pause();
        }
        catch (Exception e)
        {
            AppLog.Warning("playback", $"could not pause the opened video: {AppLog.Describe(e)}");
        }
        FinishOpen();
    }

    private void StopKick()
    {
        _kickTimer.Stop();
        _kickTicks = -1;
    }

    /// <summary>Ready on the first open (the controller then puts it on the play head); nothing more on a re-open.</summary>
    private void FinishOpen()
    {
        if (IsReady) return;
        _spinnerTimer.Stop();
        IsReady = true;
        _watchTimer.Start();
        Watch();
        UpdateCover();
        StartupTrace.Write($"video pane: opened {_path}");
        Ready?.Invoke();
    }

    /// <summary>
    /// Draws the paused picture again <see cref="RedrawDelay"/> after the last size change or after libVLC's window is
    /// shown again (<see cref="UpdateCover"/>).
    /// </summary>
    private void RedrawWhenPaused()
    {
        if (!IsReady || _owner != this) return;
        _redrawTimer.Stop();
        _redrawTimer.Start();
    }

    /// <summary>
    /// A paused video seeks to its own position: libVLC draws that frame again at the new size (after a resize while
    /// paused the picture stayed white, Uno's window background, until it played again: 6.4), or after libVLC's window is
    /// shown again (the frame drawn while it was hidden is lost: 16.4).
    /// </summary>
    private void Redraw()
    {
        if (!IsReady || _owner != this || _kickTicks >= 0 || _shared is not { } player) return;
        try
        {
            var session = player.PlaybackSession;
            if (session.PlaybackState != MediaPlaybackState.Paused) return;
            TracePoster($"drawn again at {session.Position.TotalSeconds:F3} s");
            session.Position = session.Position;
        }
        catch (Exception e)
        {
            AppLog.Warning("playback", $"could not draw the paused video again: {AppLog.Describe(e)}");
        }
    }

    /// <summary>The end: sets the Source again, so the video can be sought and played again (spike 1.9 defect 5).</summary>
    private void OnEnded()
    {
        if (_path is null || _shared is not { } player) return;
        _endedAt = Environment.TickCount64;
        try
        {
            player.Source = MediaSource.CreateFromUri(new Uri(_path));
        }
        catch (Exception e)
        {
            AppLog.Warning("playback", $"could not reopen the video after its end: {AppLog.Describe(e)}");
        }
    }

    /// <summary>The video could not be opened or played: the empty card.</summary>
    private void OnFailed(string reason)
    {
        if (Environment.TickCount64 - _endedAt < EndFailureMilliseconds) return;
        AppLog.Error("playback", $"the {Path.GetExtension(_path)} video failed: {reason}");
        _spinnerTimer.Stop();
        StopKick();
        _watchTimer.Stop();
        DropPoster();
        Release();
        _failed = true;
        UpdateCover();
    }

    /// <summary>
    /// A seek (the playback controller, a redraw): libVLC has drawn nothing for it yet. A poster of another position
    /// goes at once; the new one is extracted <see cref="PosterDelay"/> after the last seek.
    /// </summary>
    private void OnSeeked(TimeSpan position)
    {
        if (!IsReady || _path is null) return;
        _seekedTo = position;
        _posterGate.Request();
        CancelPoster();
        _posterTimer.Stop();
        if (_posterAt == position)
        {
            // A redraw: the poster shown is that position's.
            _posterPending = false;
        }
        else
        {
            HidePoster();
            _posterPending = true;
            _posterTimer.Start();
            if (!_hasPicture) _spinnerTimer.Start();
        }
        UpdateCover();
    }

    /// <summary>Extracts the poster of the last seek off the UI thread; shown only while still wanted and needed.</summary>
    private async void ExtractPoster()
    {
        if (!IsReady || _path is not { } path || _posterGate.Drawn)
        {
            _posterPending = false;
            UpdateCover();
            return;
        }
        var ticket = _posterGate.Ticket;
        var generation = _generation;
        var position = _seekedTo;
        var cancel = _posterCancel = new CancellationTokenSource();
        PosterImage? image;
        try
        {
            image = await Task.Run(() => PosterFrames.Extract(path, position, cancel.Token), cancel.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            AppLog.Warning("playback", $"could not extract a poster at {position}: {AppLog.Describe(e)}");
            image = null;
        }
        if (generation != _generation || cancel.IsCancellationRequested || !_posterGate.Wants(ticket)) return;
        try
        {
            if (image is null || !PosterFrame.Needed(_hasPicture, image.DrawsPromptly))
            {
                TracePoster($"no poster at {position.TotalSeconds:F3} s ({(image is null ? "no frame" : "libVLC draws it")})");
                return;
            }
            var bitmap = new BitmapImage();
            using (var stream = new MemoryStream(image.Bitmap))
            {
                await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            }
            if (generation != _generation || cancel.IsCancellationRequested || !_posterGate.Wants(ticket)) return;
            _poster.Source = bitmap;
            _posterAt = position;
            TracePoster($"poster shown at {position.TotalSeconds:F3} s");
        }
        catch (Exception e)
        {
            AppLog.Warning("playback", $"could not show the poster at {position}: {AppLog.Describe(e)}");
        }
        finally
        {
            if (generation == _generation && _posterGate.Wants(ticket))
            {
                _posterPending = false;
                UpdateCover();
            }
        }
    }

    /// <summary>
    /// One look at libVLC while the video is open: once it has drawn a picture of this file its window is shown, and
    /// once it draws again while playing (<see cref="PosterGate"/>) the poster goes.
    /// </summary>
    private void Watch()
    {
        if (!IsReady || _owner != this)
        {
            _watchTimer.Stop();
            return;
        }
        try
        {
            var displayed = _vlc is { } vlc ? DisplayedPictures(vlc) : 0;
            var hasPicture = _vlc is null || (_vlc.VoutCount > 0 && displayed > 0);
            var changed = hasPicture != _hasPicture;
            _hasPicture = hasPicture;
            if (_posterAt is not null && _vlc is { } player)
            {
                if (_posterGate.Observe(player.State == LibVLCSharp.Shared.VLCState.Playing, hasPicture, displayed))
                {
                    TracePoster($"poster hidden: libVLC draws again at {player.Time / 1000.0:F3} s");
                    HidePoster();
                    changed = true;
                }
            }
            if (changed) UpdateCover();
        }
        catch (Exception e)
        {
            AppLog.Debug("playback", $"could not look at the video player: {AppLog.Describe(e)}");
        }
    }

    /// <summary>
    /// Pictures libVLC has drawn of its current file (its statistics, updated every 250 ms while it plays); 0 when not
    /// known.
    /// </summary>
    private static long DisplayedPictures(VlcPlayer vlc)
    {
        using var media = vlc.Media;
        return media?.Statistics.DisplayedPictures ?? 0;
    }

    /// <summary>Stops the poster's extraction and hides the poster.</summary>
    private void DropPoster()
    {
        _posterTimer.Stop();
        CancelPoster();
        _posterGate.Request();
        _posterPending = false;
        HidePoster();
    }

    private void CancelPoster()
    {
        _posterCancel?.Cancel();
        _posterCancel = null;
    }

    private void HidePoster()
    {
        _poster.Source = null;
        _posterAt = null;
    }

    private static void TracePoster(string message)
    {
        Debug.WriteLine($"EchoDiar: video pane: {message}");
        StartupTrace.Write($"video pane: {message}");
    }

    /// <summary>The picture at the video's aspect, as large as fits (Stretch Fill, which Uno does not swap).</summary>
    private void FitPicture()
    {
        double width = ActualWidth, height = ActualHeight;
        if (_aspect <= 0 || width <= 0 || height <= 0)
        {
            Picture.Width = _poster.Width = double.NaN;
            Picture.Height = _poster.Height = double.NaN;
            _poster.Stretch = Stretch.Uniform;
            return;
        }
        if (width / height > _aspect) width = height * _aspect;
        else height = width / _aspect;
        Picture.Stretch = _poster.Stretch = Stretch.Fill;
        Picture.Width = _poster.Width = width;
        Picture.Height = _poster.Height = height;
    }

    /// <summary>
    /// The placeholder's ring may show: the video is not open yet, or nothing can be shown yet (no picture from libVLC)
    /// while its poster is on the way.
    /// </summary>
    private bool ShowsLoading =>
        (_path is not null && !IsReady && !_failed) ||
        (IsReady && !_showsGap && !_hasPicture && _posterAt is null && _posterPending);

    /// <summary>
    /// What covers the picture, first match: the placeholder until the video is open (its ring once
    /// <see cref="_spinnerTimer"/> fired); the gap note; the poster; libVLC's picture once it has drawn one; else the
    /// placeholder (never libVLC's white window).
    /// </summary>
    private void UpdateCover()
    {
        var note = IsReady && _showsGap ? Loc.T("No screen recording at this point") : null;
        var shows = IsReady && note is null;
        // Collapsed, not transparent: Uno's X11 host ignores a native element's opacity (its window stays on screen,
        // with its last frame after Close), and a XAML element over it does not always cover it (its airspace clip).
        var picture = !_pictureTemplated || (shows && _hasPicture && _posterAt is null)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (picture == Visibility.Visible && Picture.Visibility == Visibility.Collapsed && IsReady)
        {
            // Shown again: what a paused libVLC drew while its window was hidden is not on it.
            TracePoster("libVLC's window shown: drawn again if paused");
            RedrawWhenPaused();
        }
        Picture.Visibility = picture;
        _poster.Visibility = shows && _posterAt is not null ? Visibility.Visible : Visibility.Collapsed;
        NoteText.Text = note ?? "";
        NoteText.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
        if (!ShowsLoading)
        {
            LoadingRing.IsActive = false;
            LoadingRing.Opacity = 0;
        }
    }
}
