using System.Diagnostics;
using EchoDiar.Core.Audio;
using EchoDiar.Core.Settings;
using EchoDiar.Linux.Core.Media;
using EchoDiar.Platform.Interop;
using LibVLCSharp.Shared;

namespace EchoDiar.Platform.Audio;

/// <summary>
/// Linux twin of windows/src/EchoDiar.Platform/Audio/AudioPlayer.cs: plays a recording's audio file (the recorder's
/// CAF, or the compressor's m4a) on the default output through libVLC (the bundled one, or the system's; spike 1.9):
/// both voices in both ears (<see cref="PlaybackChannels.Mixed"/>, libVLC's Mono stereo mode: (L + R) / 2), or as
/// recorded, mic left and system right (<see cref="PlaybackChannels.Split"/>), switchable while it plays. A mono file
/// plays in both ears either way. Create, control and dispose it on one thread; <see cref="Ended"/> is raised on
/// libVLC's event thread.
/// </summary>
/// <remarks>
/// <para>libVLC's time moves in 250–500 ms steps, so <see cref="Position"/> runs on from the last step
/// (<see cref="PlayheadClock"/>).</para>
/// <para>libVLC resets the stereo mode to its instance's whenever playback starts from stopped, so each start uses a
/// player of the instance for the current mode (<see cref="LibVlc.WithStereoMode"/>); a switch while started applies
/// at once (libVLC restarts its output: a short gap).</para>
/// <para>libVLC is never called from its own event thread (that deadlocks): the end only records state, and the next
/// <see cref="Play"/> starts a stopped player again.</para>
/// </remarks>
public sealed class AudioPlayer : IDisposable
{
    /// <summary>How far the play head may run on past libVLC's last time step (spike 1.9: steps are up to 500 ms).</summary>
    private const double MaxRunOn = 0.6;

    private const int ParseTimeoutMilliseconds = 5000;

    private readonly object _lock = new();
    private readonly string _path;
    private readonly PlayheadClock _clock = new(MaxRunOn);

    private Media _media;
    private MediaPlayer _player;

    /// <summary>How the channels should play.</summary>
    private PlaybackChannels _channels;

    /// <summary>How <see cref="_player"/> plays its next start (its instance's mode).</summary>
    private PlaybackChannels _playerChannels;

    private bool _playing;

    /// <summary>libVLC's player was started and has not ended or failed since: it can pause, resume and seek.</summary>
    private bool _running;

    /// <summary>The last play reached the end: the next <see cref="Play"/> starts from the beginning.</summary>
    private bool _atEnd;

    /// <summary>Where a stopped player starts at the next <see cref="Play"/>.</summary>
    private double _startAt;

    private bool _disposed;

    /// <summary>Opens <paramref name="path"/> (<c>.caf</c> or <c>.m4a</c>); throws when it cannot be read or libVLC cannot be loaded.</summary>
    public AudioPlayer(string path, PlaybackChannels channels)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"{Path.GetFileName(path)} is missing", path);
        _path = path;
        _channels = channels;
        var isCaf = Path.GetExtension(path).Equals(".caf", StringComparison.OrdinalIgnoreCase);
        var cafDuration = isCaf ? CafDuration(path) : 0;
        (_media, _player) = Open(channels);
        try
        {
            Duration = isCaf ? cafDuration : ParsedDuration(_media, path);
        }
        catch
        {
            Release(_media, _player);
            throw;
        }
        _playerChannels = channels;
    }

    /// <summary>The end of the file was played, or libVLC failed (the exception); playback has stopped.</summary>
    public event Action<Exception?>? Ended;

    /// <summary>Seconds of audio in the file.</summary>
    public double Duration { get; }

    /// <summary>The play head in seconds, running on between libVLC's time steps.</summary>
    public double Position
    {
        get
        {
            lock (_lock) return Math.Clamp(_clock.Position(Now()), 0, Duration);
        }
    }

    public bool IsPlaying
    {
        get
        {
            lock (_lock) return _playing;
        }
    }

    /// <summary>Plays from the play head; from the start when the end was reached.</summary>
    public void Play()
    {
        bool resume;
        double start;
        lock (_lock)
        {
            if (_disposed || _playing) return;
            if (_atEnd)
            {
                _atEnd = false;
                _startAt = 0;
                _clock.Reset(0, Now());
            }
            resume = _running;
            start = _startAt;
            _playing = true;
            _running = true;
            _clock.Play(Now());
        }
        if (resume)
        {
            _player.SetPause(false);
            return;
        }
        if (_playerChannels != _channels)
        {
            Release(_media, _player);
            (_media, _player) = Open(_channels);
            _playerChannels = _channels;
        }
        else
        {
            // A player that ended or failed is still "started" for libVLC: only a stop lets it play again.
            _player.Stop();
        }
        if (!_player.Play())
        {
            lock (_lock)
            {
                _playing = false;
                _running = false;
                _clock.Pause(Now());
            }
            throw new IOException("libVLC could not start the playback.");
        }
        if (start > 0) _player.Time = (long)(start * 1000);
    }

    public void Pause()
    {
        lock (_lock)
        {
            if (!_playing) return;
            _playing = false;
            _clock.Pause(Now());
        }
        _player.SetPause(true);
    }

    /// <summary>Moves the play head (clamped to the file); a stopped player starts there at the next <see cref="Play"/>.</summary>
    public void Seek(double seconds)
    {
        seconds = Math.Clamp(seconds, 0, Duration);
        bool running;
        lock (_lock)
        {
            _atEnd = false;
            _startAt = seconds;
            _clock.Reset(seconds, Now());
            running = _running;
        }
        if (running) _player.Time = (long)(seconds * 1000);
    }

    /// <summary>
    /// Switches between mixed and split, keeping the play head and the state: at once while started (libVLC restarts
    /// its output, a short gap), else from the next start.
    /// </summary>
    public void SetChannels(PlaybackChannels channels)
    {
        bool running;
        lock (_lock)
        {
            if (_disposed || channels == _channels) return;
            _channels = channels;
            running = _running;
        }
        if (running) _player.SetChannel(StereoMode(channels));
    }

    /// <summary>Stops the sound at once; libVLC's player is stopped and released off the caller's thread.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _playing = false;
            _running = false;
        }
        Release(_media, _player);
    }

    /// <summary>A player of the file from the instance that starts in <paramref name="channels"/>' mode.</summary>
    private (Media Media, MediaPlayer Player) Open(PlaybackChannels channels)
    {
        var media = new Media(LibVlc.WithStereoMode(StereoMode(channels)), _path, FromType.FromPath);
        try
        {
            var player = new MediaPlayer(media);
            player.TimeChanged += OnTimeChanged;
            player.EndReached += OnEndReached;
            player.EncounteredError += OnError;
            return (media, player);
        }
        catch
        {
            media.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Unhooks <paramref name="player"/>, pauses it (at once, without blocking), and stops and frees it on a pool thread
    /// (stopping blocks). Never muted: WirePlumber would save the mute for the stream's key (6.4).
    /// </summary>
    private void Release(Media media, MediaPlayer player)
    {
        player.TimeChanged -= OnTimeChanged;
        player.EndReached -= OnEndReached;
        player.EncounteredError -= OnError;
        player.SetPause(true);
        _ = Task.Run(() =>
        {
            try
            {
                player.Stop();
                player.Dispose();
                media.Dispose();
            }
            catch (Exception e)
            {
                Debug.WriteLine($"EchoDiar: could not release the audio player: {e}");
            }
        });
    }

    private void OnTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e)
    {
        lock (_lock)
        {
            if (!_disposed) _clock.Step(e.Time / 1000.0, Now());
        }
    }

    private void OnEndReached(object? sender, EventArgs e)
    {
        lock (_lock)
        {
            if (_disposed) return;
            _playing = false;
            _running = false;
            _atEnd = true;
            _clock.Pause(Now());
            _clock.Reset(Duration, Now());
        }
        Ended?.Invoke(null);
    }

    private void OnError(object? sender, EventArgs e)
    {
        lock (_lock)
        {
            if (_disposed) return;
            _playing = false;
            _running = false;
            _clock.Pause(Now());
            _startAt = _clock.Position(Now());
        }
        Ended?.Invoke(new IOException("libVLC could not play the audio."));
    }

    private static AudioOutputChannel StereoMode(PlaybackChannels channels) =>
        channels == PlaybackChannels.Mixed ? LibVlc.Mono : LibVlc.Stereo;

    private static double Now() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    /// <summary>The CAF's length from its header, checked as the Windows player checks it.</summary>
    private static double CafDuration(string path)
    {
        using var reader = new CafFile.Reader(path);
        if (reader.SampleRate is not (>= 1 and <= 384_000) || reader.Channels < 1)
            throw new InvalidDataException($"{Path.GetFileName(path)} has an unsupported format.");
        return reader.Frames / reader.SampleRate;
    }

    /// <summary>libVLC reads the file's header (on a pool thread: its parse completes on libVLC's thread).</summary>
    private static double ParsedDuration(Media media, string path)
    {
        var status = Task.Run(() => media.Parse(MediaParseOptions.ParseLocal, ParseTimeoutMilliseconds))
            .GetAwaiter().GetResult();
        if (status != MediaParsedStatus.Done || media.Duration <= 0)
            throw new InvalidDataException($"{Path.GetFileName(path)} could not be read as audio ({status}).");
        return media.Duration / 1000.0;
    }
}
