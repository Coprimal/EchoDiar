using System.Diagnostics;
using System.Text;

namespace EchoDiar.Linux.Core.Media;

/// <summary>ffmpeg ended with a non-zero exit code; <see cref="Exception.Message"/> carries its error messages.</summary>
public sealed class FfmpegFailedException(int exitCode, string errors)
    : Exception(errors.Length > 0 ? errors : $"ffmpeg exited with code {exitCode}")
{
    public int ExitCode { get; } = exitCode;
}

/// <summary>
/// A running ffmpeg (no shell): standard input and output as raw byte streams when asked for, standard error always
/// read on a background thread into <see cref="Log"/>, so a full stderr pipe never blocks ffmpeg while the caller
/// reads stdout or writes stdin. <see cref="Dispose"/> kills ffmpeg when it still runs (a cancellation, an early stop,
/// a failure) and waits for it, so no process or pipe outlives the object.
/// </summary>
public sealed class FfmpegProcess : IDisposable
{
    private readonly Process _process;

    private FfmpegProcess(Process process) => _process = process;

    public FfmpegLog Log { get; } = new();

    /// <summary>ffmpeg's standard input; only when started with <c>writesInput</c>.</summary>
    public Stream Input => _process.StandardInput.BaseStream;

    /// <summary>ffmpeg's standard output; only when started with <c>readsOutput</c>.</summary>
    public Stream Output => _process.StandardOutput.BaseStream;

    public int Id => _process.Id;

    /// <summary>
    /// Starts <paramref name="info"/> (from <see cref="FfmpegCommand.StartInfo"/>); each stderr line also goes to
    /// <paramref name="onErrorLine"/> when given (on the reader thread). Throws what <see cref="Process.Start()"/>
    /// throws (a <see cref="System.ComponentModel.Win32Exception"/> when it cannot run).
    /// </summary>
    public static FfmpegProcess Start(ProcessStartInfo info, bool writesInput, bool readsOutput,
        Action<string>? onErrorLine = null)
    {
        info.UseShellExecute = false;
        info.RedirectStandardInput = writesInput;
        info.RedirectStandardOutput = readsOutput;
        info.RedirectStandardError = true;
        info.StandardErrorEncoding = Encoding.UTF8;
        var process = new Process { StartInfo = info };
        var ffmpeg = new FfmpegProcess(process);
        process.ErrorDataReceived += (_, e) =>
        {
            ffmpeg.Log.Add(e.Data);
            if (e.Data is not null) onErrorLine?.Invoke(e.Data);
        };
        try
        {
            process.Start();
        }
        catch
        {
            process.Dispose();
            throw;
        }
        process.BeginErrorReadLine();
        return ffmpeg;
    }

    /// <summary>Ends ffmpeg's standard input (its end of stream). Throws <see cref="IOException"/> when ffmpeg is gone.</summary>
    public void CloseInput() => _process.StandardInput.Close();

    /// <summary>Waits for ffmpeg to end and for its stderr to be read; returns its exit code.</summary>
    public int WaitForExit()
    {
        _process.WaitForExit();
        return _process.ExitCode;
    }

    /// <summary>Waits as <see cref="WaitForExit"/>; throws <see cref="FfmpegFailedException"/> for a non-zero exit code.</summary>
    public void WaitForSuccess()
    {
        var code = WaitForExit();
        if (code != 0) throw new FfmpegFailedException(code, Log.Errors);
    }

    /// <summary>Kills ffmpeg when it still runs; any thread (a cancellation). <see cref="WaitForExit"/> then returns.</summary>
    public void Stop()
    {
        try
        {
            if (!_process.HasExited) _process.Kill();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It ended meanwhile.
        }
    }

    public void Dispose()
    {
        Stop();
        _process.WaitForExit();
        try
        {
            _process.Dispose();
        }
        catch (IOException)
        {
            // Closing a standard input whose reader is gone.
        }
    }
}
