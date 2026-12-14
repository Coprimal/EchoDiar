using System.Diagnostics;
using EchoDiar.Platform.Interop;
using LibVLCSharp.Shared;

namespace EchoDiar.Platform.Screen;

/// <summary>
/// Linux only: what the video pane needs to know about a video before Uno's MediaPlayer opens it, which libVLC reads from
/// the file's header (Uno 7.0.65 does not implement <c>PlaybackSession.NaturalVideoWidth/Height</c>, spike 1.9).
/// </summary>
public static class VideoProbe
{
    private const int ParseTimeoutMilliseconds = 5000;

    /// <summary>
    /// Width over height of the first video track as shown (pixel aspect and a quarter-turn orientation applied); null
    /// when it cannot be read. Blocks: call it off the UI thread.
    /// </summary>
    public static double? DisplayAspect(string path)
    {
        try
        {
            using var media = new Media(LibVlc.WithStereoMode(LibVlc.Mono), path, FromType.FromPath);
            var status = media.Parse(MediaParseOptions.ParseLocal, ParseTimeoutMilliseconds).GetAwaiter().GetResult();
            if (status != MediaParsedStatus.Done) return null;
            foreach (var track in media.Tracks)
            {
                if (track.TrackType != TrackType.Video) continue;
                var video = track.Data.Video;
                if (video.Width == 0 || video.Height == 0) return null;
                var pixel = video.SarNum > 0 && video.SarDen > 0 ? (double)video.SarNum / video.SarDen : 1;
                var aspect = video.Width * pixel / video.Height;
                return video.Orientation >= VideoOrientation.LeftTop ? 1 / aspect : aspect;
            }
            return null;
        }
        catch (Exception e)
        {
            Debug.WriteLine($"EchoDiar: could not read the video size of {path}: {e}");
            return null;
        }
    }
}
