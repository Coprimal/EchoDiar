using System.Diagnostics;
using System.Runtime.Versioning;
using EchoDiar.Linux.Core.Media;

namespace EchoDiar.Linux.Tests.Media;

// A stand-in "ffmpeg" shell script (no real ffmpeg needed): a chatty stderr must not stall a process whose stdout is
// being read, and an abandoned or cancelled ffmpeg must be gone once the wrapper is disposed.
[UnsupportedOSPlatform("windows")]
public sealed class FfmpegProcessTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("echodiar-ffmpeg-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void ALargeStderrDoesNotBlockStdoutAndItsErrorsAreBounded()
    {
        // 2 MB of error lines (far over a pipe buffer), then stdout, then a failure exit code.
        var script = Script("""
            i=0
            while [ $i -lt 40000 ]; do echo "[aac @ 0x1] [error] decode error $i ................................" >&2; i=$((i+1)); done
            printf 'done'
            exit 3
            """);
        using var ffmpeg = FfmpegProcess.Start(new ProcessStartInfo(script), writesInput: false, readsOutput: true);

        using var output = new StreamReader(ffmpeg.Output);
        Assert.Equal("done", output.ReadToEnd());
        var error = Assert.Throws<FfmpegFailedException>(ffmpeg.WaitForSuccess);

        Assert.Equal(3, error.ExitCode);
        Assert.InRange(error.Message.Length, 1, FfmpegLog.MaxErrorChars);
        Assert.Contains("decode error 39999", error.Message);
    }

    [Fact]
    public void DisposingARunningFfmpegKillsAndReapsIt()
    {
        var script = Script("exec sleep 60");
        var ffmpeg = FfmpegProcess.Start(new ProcessStartInfo(script), writesInput: true, readsOutput: true);
        var id = ffmpeg.Id;
        var clock = Stopwatch.StartNew();

        ffmpeg.Dispose();

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30));
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(id));
    }

    [Fact]
    public void WritingToAnFfmpegThatQuitFailsWithIOException()
    {
        var script = Script("exit 1");
        using var ffmpeg = FfmpegProcess.Start(new ProcessStartInfo(script), writesInput: true, readsOutput: false);
        Assert.Equal(1, ffmpeg.WaitForExit());

        Assert.ThrowsAny<IOException>(() =>
        {
            var chunk = new byte[1 << 16];
            for (var i = 0; i < 64; i++) ffmpeg.Input.Write(chunk);
            ffmpeg.CloseInput();
        });
    }

    private string Script(string body)
    {
        var path = Path.Combine(_folder, "ffmpeg");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
