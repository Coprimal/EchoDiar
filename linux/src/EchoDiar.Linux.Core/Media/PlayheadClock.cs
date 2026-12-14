namespace EchoDiar.Linux.Core.Media;

/// <summary>
/// The play head of a libVLC player (spike 1.9). libVLC's <c>Time</c> moves in steps of 250–500 ms, so while playing the
/// position runs on from the last step by the time since it was seen, never more than the cap past it (a late step must
/// not let it run away). A seek (<see cref="Reset"/>) moves it at once; a step repeating the last one seen before is
/// ignored, so a step still in flight from before the seek does not pull it back. Paused, it stays where it was: steps
/// that arrive meanwhile are ignored (libVLC's paused time lags what was heard), and play resumes from it. Times are
/// seconds on the caller's monotonic clock. Not thread-safe.
/// </summary>
public sealed class PlayheadClock(double maxRunOn)
{
    private double _anchor;
    private double _anchorTime;
    private double _lastStep = double.NaN;
    private bool _playing;

    /// <summary>Seconds into the file at <paramref name="now"/>.</summary>
    public double Position(double now) =>
        _playing ? _anchor + Math.Clamp(now - _anchorTime, 0, maxRunOn) : _anchor;

    /// <summary>libVLC reported <paramref name="position"/> (its <c>Time</c>), seen at <paramref name="now"/>.</summary>
    public void Step(double position, double now)
    {
        if (position == _lastStep) return;
        _lastStep = position;
        if (!_playing) return;
        _anchor = position;
        _anchorTime = now;
    }

    /// <summary>A seek: the position is <paramref name="position"/> from <paramref name="now"/>.</summary>
    public void Reset(double position, double now)
    {
        _anchor = position;
        _anchorTime = now;
    }

    public void Play(double now)
    {
        if (_playing) return;
        _anchorTime = now;
        _playing = true;
    }

    /// <summary>Freezes the position where it is at <paramref name="now"/>.</summary>
    public void Pause(double now)
    {
        if (!_playing) return;
        _anchor = Position(now);
        _playing = false;
    }
}
