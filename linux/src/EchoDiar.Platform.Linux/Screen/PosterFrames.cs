using EchoDiar.Linux.Core.Media;

namespace EchoDiar.Platform.Screen;

/// <summary>A poster (<see cref="PosterFrame"/>): the BMP's bytes, and whether libVLC draws its position by itself.</summary>
public sealed record PosterImage(byte[] Bitmap, bool DrawsPromptly);

/// <summary>
/// Linux only: extracts the video pane's poster with the bundled ffmpeg (<see cref="FfmpegLocator"/>, argv only), into a
/// temporary file that is read and deleted before it returns.
/// </summary>
public static class PosterFrames
{
    /// <summary>
    /// The frame shown at <paramref name="position"/> of <paramref name="videoPath"/>; null when there is none (before
    /// the first frame). Blocks: call it off the UI thread. A cancellation stops ffmpeg and throws
    /// <see cref="OperationCanceledException"/>; ffmpeg failing throws <see cref="FfmpegFailedException"/>, and a
    /// missing ffmpeg <see cref="FfmpegNotFoundException"/>. No file and no process is left behind.
    /// </summary>
    public static PosterImage? Extract(string videoPath, TimeSpan position, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = Path.Combine(Path.GetTempPath(), $"echodiar-poster-{Guid.NewGuid():N}.bmp");
        var start = PosterFrame.Start(position);
        var frames = new List<TimeSpan>();
        try
        {
            var info = PosterFrame.Command(videoPath, position, output).StartInfo(FfmpegLocator.ForThisProcess().Locate());
            using var ffmpeg = FfmpegProcess.Start(info, writesInput: false, readsOutput: false, line =>
            {
                if (PosterFrame.FrameTime(line) is not { } time) return;
                lock (frames) frames.Add(start + time);
            });
            int code;
            using (cancellationToken.Register(ffmpeg.Stop))
            {
                code = ffmpeg.WaitForExit();
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (code != 0) throw new FfmpegFailedException(code, ffmpeg.Log.Errors);
            if (!File.Exists(output)) return null;
            lock (frames) return new PosterImage(File.ReadAllBytes(output), PosterFrame.DrawsPromptly(frames, position));
        }
        finally
        {
            try
            {
                File.Delete(output);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"EchoDiar: could not delete the poster {output}: {e.Message}");
            }
        }
    }
}
