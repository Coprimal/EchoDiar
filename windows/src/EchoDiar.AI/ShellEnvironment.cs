using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using EchoDiar.Core;
using Microsoft.Win32;

namespace EchoDiar.AI;

/// <summary>
/// A CLI ready to start: <see cref="FileName"/> is a <c>.exe</c> on Windows (the CLI itself, or <c>node.exe</c> for an
/// npm shim) and the CLI's absolute path on Linux, <see cref="LeadingArguments"/> go before the CLI's own arguments (the
/// shim's JS entry), and <see cref="DisplayPath"/> is what the user installed (the <c>.exe</c>, the <c>.cmd</c> shim or
/// the Linux executable), for the settings UI.
/// </summary>
public sealed record CLIExecutable(string FileName, IReadOnlyList<string> LeadingArguments, string DisplayPath);

/// <summary>
/// The user's PATH and executable lookup for spawning subscription CLIs (Swift <c>ShellEnvironment</c>). On Windows the
/// PATH is read from the registry (machine, then user, as Windows builds a new process's PATH), so CLIs installed after
/// EchoDiar started are found; on Linux it is this process's PATH. The known install directories follow. Resolved
/// once, on first use. The rules follow <see cref="Os"/> (a Mac test host counts as Windows).
/// <para>
/// Security (BatBadBut): a <c>.cmd</c>/<c>.bat</c> is never started, as Windows would run it through cmd.exe, whose
/// argument parsing lets transcript text become commands. An npm <c>.cmd</c> shim is parsed to <c>node.exe</c> plus its
/// JS entry instead; a shim in any other format is refused. On Linux a CLI is an executable file (any extension, an npm
/// <c>#!/usr/bin/env node</c> launcher included), started directly by its absolute path, never through a shell.
/// </para>
/// </summary>
public sealed partial class ShellEnvironment
{
    public static ShellEnvironment Shared { get; } =
        new(RegistryPath, System.Environment.GetEnvironmentVariable, HostOsInfo.Current);

    private readonly Lazy<string> _path;
    private readonly Func<string, bool> _isExecutable;

    /// <param name="basePath">The PATH before the known directories (the registry's on Windows).</param>
    /// <param name="variable">Reads an environment variable of this process.</param>
    /// <param name="os">Whose rules to follow: PATH separator, known directories, extensions, child environment.</param>
    /// <param name="isExecutable">
    /// Linux only: whether a path is an executable file (default: it exists and has an execute bit). Tests pass a fake.
    /// </param>
    internal ShellEnvironment(Func<string> basePath, Func<string, string?> variable, HostOs os, Func<string, bool>? isExecutable = null)
    {
        Variable = variable;
        Os = os;
        _isExecutable = isExecutable ?? IsExecutableFile;
        _path = new(() => MergedPath(basePath(), KnownDirectories(variable, os), os));
    }

    internal Func<string, string?> Variable { get; }

    /// <summary>The OS whose rules this lookup follows; pass it on to <see cref="StartInfo"/> and <see cref="BaseEnvironment"/>.</summary>
    internal HostOs Os { get; }

    /// <summary>The PATH directories, then the known install directories; relative and repeated entries dropped.</summary>
    public string Path => _path.Value;

    /// <summary>
    /// <paramref name="override"/> (a <c>.exe</c> or npm <c>.cmd</c> path from settings, <c>~</c> allowed) when set, else
    /// the first <c>&lt;name&gt;.exe</c> on <see cref="Path"/>, else the first <c>&lt;name&gt;.cmd</c> npm shim on it that
    /// parses. A <c>.exe</c> anywhere on the PATH wins over a shim earlier on it: it needs no parsing. Null when none.
    /// On Linux: the override or the first executable <c>&lt;name&gt;</c> on <see cref="Path"/> (<see cref="LinuxExecutable"/>).
    /// </summary>
    public CLIExecutable? Executable(string name, string? @override = null)
    {
        if (Os == HostOs.Linux) return LinuxExecutable(name, @override);
        var path = @override?.Trim() ?? "";
        if (path.Length > 0)
        {
            if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
                path = (Variable("USERPROFILE") ?? "") + path[1..];
            if (!System.IO.Path.IsPathFullyQualified(path)) return null;
            return System.IO.Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".exe" => Native(path),
                ".cmd" => Shim(path),
                _ => null,
            };
        }
        var directories = Directories(Path, Os);
        foreach (var directory in directories)
        {
            if (Native(System.IO.Path.Combine(directory, name + ".exe")) is { } native) return native;
        }
        foreach (var directory in directories)
        {
            if (Shim(System.IO.Path.Combine(directory, name + ".cmd")) is { } shim) return shim;
        }
        return null;
    }

    /// <summary>
    /// <paramref name="override"/> (any executable file; <c>~</c> and <c>~/</c> expand from <c>HOME</c>) when set, else
    /// the first executable <c>&lt;name&gt;</c> on <see cref="Path"/>, with no extension rule. Only absolute paths are
    /// looked at: never the current directory, a relative PATH entry, or a <c>~</c> path while <c>HOME</c> is unset or
    /// relative. Null when none.
    /// </summary>
    private CLIExecutable? LinuxExecutable(string name, string? @override)
    {
        var path = @override?.Trim() ?? "";
        if (path.Length > 0)
        {
            if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal))
            {
                if (Variable("HOME") is not { Length: > 0 } home) return null;
                path = home + path[1..];
            }
            return IsLinuxAbsolute(path) && _isExecutable(path) ? new(path, [], path) : null;
        }
        foreach (var directory in Directories(Path, HostOs.Linux))
        {
            var candidate = LinuxCombine(directory, name);
            if (_isExecutable(candidate)) return new(candidate, [], candidate);
        }
        return null;
    }

    /// <summary>The first line of <c>&lt;executable&gt; --version</c>; null if it fails or takes more than 5 s.</summary>
    public async Task<string?> VersionAsync(CLIExecutable executable, CancellationToken cancellationToken = default)
    {
        try
        {
            var workDirectory = CreateWorkDirectory();
            try
            {
                var info = StartInfo(executable, ["--version"], BaseEnvironment(Path, Variable, Os), workDirectory, Os);
                info.RedirectStandardError = false;
                using var process = Process.Start(info)!;
                process.StandardInput.Close();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    var output = await process.StandardOutput.BaseStream.ReadPrefixAsync(64 * 1024).WaitAsync(timeout.Token);
                    var line = Encoding.UTF8.GetString(output).Split('\n', '\r').FirstOrDefault(text => text.Length > 0);
                    return line?.Trim(' ', '\t');
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        // Kill returns before the process is gone; its working directory can't be deleted until then.
                        process.WaitForExit(1000);
                    }
                }
            }
            finally
            {
                DeleteWorkDirectory(workDirectory);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// How every CLI process starts: the program directly (never through cmd.exe or the shell), arguments as a list
    /// (never a joined string), only <paramref name="environment"/>, stdin/stdout/stderr redirected, no console window.
    /// On Windows only a <c>.exe</c> that is not cmd.exe starts; on Linux any absolute path (<paramref name="os"/>,
    /// default: the host).
    /// </summary>
    internal static ProcessStartInfo StartInfo(
        CLIExecutable executable, IEnumerable<string> arguments, IReadOnlyDictionary<string, string> environment,
        string workingDirectory, HostOs? os = null)
    {
        if ((os ?? HostOsInfo.Current) == HostOs.Linux)
        {
            // A bare or relative name would be looked up by Process.Start (the current directory included).
            if (!IsLinuxAbsolute(executable.FileName))
                throw LLMException.Provider($"{executable.DisplayPath} cannot be started: only an absolute path is run.");
        }
        // Process.Start would hand a .cmd/.bat to cmd.exe (BatBadBut); a resolved CLI is always a .exe.
        else if (!IsLaunchable(executable.FileName))
            throw LLMException.Provider($"{executable.DisplayPath} cannot be started: only a .exe is run, never through cmd.exe.");
        var info = new ProcessStartInfo(executable.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // Never the console code page; no BOM.
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var argument in executable.LeadingArguments.Concat(arguments)) info.ArgumentList.Add(argument);
        info.Environment.Clear();
        foreach (var (name, value) in environment) info.Environment[name] = value;
        return info;
    }

    /// <summary>A new empty folder only this run uses, <c>%TEMP%\EchoDiar-cli-&lt;GUID&gt;</c>, as a CLI's working directory.</summary>
    internal static string CreateWorkDirectory()
    {
        var workDirectory = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "EchoDiar-cli-" + Guid.NewGuid().ToString("D").ToUpperInvariant());
        Directory.CreateDirectory(workDirectory);
        return workDirectory;
    }

    /// <summary>Deletes a <see cref="CreateWorkDirectory"/> folder; one still in use is left for the system to clean.</summary>
    internal static void DeleteWorkDirectory(string workDirectory)
    {
        try
        {
            Directory.Delete(workDirectory, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A grandchild still holds it; the temp folder is cleaned by the system.
        }
    }

    /// <summary>
    /// The environment every CLI gets: PATH, the user's folders and name, HOME (= USERPROFILE on Windows), and nothing
    /// else from EchoDiar (no API keys, no NODE_OPTIONS). On Linux: PATH, <c>HOME</c>, <c>TMPDIR</c>, <c>USER</c>,
    /// <c>LANG</c> and the <c>XDG_*</c> base directories (<paramref name="os"/>, default: the host). Variables this
    /// process lacks are left out.
    /// </summary>
    internal static Dictionary<string, string> BaseEnvironment(string path, Func<string, string?> variable, HostOs? os = null)
    {
        var linux = (os ?? HostOsInfo.Current) == HostOs.Linux;
        var environment = new Dictionary<string, string> { ["PATH"] = path };
        foreach (var name in linux ? LinuxVariables : WindowsVariables)
        {
            if (variable(name) is { Length: > 0 } value) environment[name] = value;
        }
        if (!linux && environment.TryGetValue("USERPROFILE", out var home)) environment["HOME"] = home;
        return environment;
    }

    private static readonly string[] WindowsVariables =
        ["USERPROFILE", "APPDATA", "LOCALAPPDATA", "SystemRoot", "TEMP", "TMP", "USERNAME"];

    private static readonly string[] LinuxVariables =
    [
        "HOME", "TMPDIR", "USER", "LANG", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME",
        "XDG_RUNTIME_DIR", "XDG_CONFIG_DIRS", "XDG_DATA_DIRS",
    ];

    /// <summary>
    /// Windows: <c>%APPDATA%\npm</c>, <c>%USERPROFILE%\.local\bin</c>, <c>%USERPROFILE%\scoop\shims</c>,
    /// <c>%LOCALAPPDATA%\Programs</c>. Linux: <c>~/.local/bin</c>, then the npm prefix's <c>bin</c>
    /// (<c>NPM_CONFIG_PREFIX</c>, else <c>~/.npm-global</c> as on the Mac). <paramref name="os"/> defaults to the host.
    /// </summary>
    internal static List<string> KnownDirectories(Func<string, string?> variable, HostOs? os = null)
    {
        if ((os ?? HostOsInfo.Current) == HostOs.Linux)
        {
            var linux = new List<string>();
            var home = variable("HOME");
            if (home is { Length: > 0 }) linux.Add(LinuxCombine(home, ".local/bin"));
            if ((variable("NPM_CONFIG_PREFIX") ?? variable("npm_config_prefix")) is { Length: > 0 } prefix)
                linux.Add(LinuxCombine(prefix, "bin"));
            else if (home is { Length: > 0 })
                linux.Add(LinuxCombine(home, ".npm-global/bin"));
            return linux;
        }
        var directories = new List<string>();
        void Add(string name, string relative)
        {
            if (variable(name) is { Length: > 0 } root) directories.Add(System.IO.Path.Combine(root, relative));
        }
        Add("APPDATA", "npm");
        Add("USERPROFILE", System.IO.Path.Combine(".local", "bin"));
        Add("USERPROFILE", System.IO.Path.Combine("scoop", "shims"));
        Add("LOCALAPPDATA", "Programs");
        return directories;
    }

    /// <summary>The PATH separator of <paramref name="os"/>: <c>;</c> on Windows (also on the Mac where the tests run), <c>:</c> on Linux.</summary>
    internal static char Separator(HostOs os) => os == HostOs.Linux ? ':' : ';';

    /// <summary><paramref name="basePath"/> then <paramref name="extra"/>, joined with <see cref="Separator"/>; relative and repeated entries dropped.</summary>
    internal static string MergedPath(string basePath, IEnumerable<string> extra, HostOs os) =>
        string.Join(Separator(os), Directories(string.Join(Separator(os), basePath.Split(Separator(os)).Concat(extra)), os));

    /// <summary>
    /// The fully qualified entries of a PATH, deduplicated: on Windows trimmed and unquoted, case-insensitive like
    /// Windows paths; on Linux as written, only those starting with <c>/</c> (an empty entry means the current
    /// directory there), case-sensitive.
    /// </summary>
    internal static List<string> Directories(string path, HostOs os) => os == HostOs.Linux
        ? path.Split(Separator(os)).Where(IsLinuxAbsolute).Distinct(StringComparer.Ordinal).ToList()
        : path.Split(Separator(os))
            .Select(entry => entry.Trim().Trim('"'))
            .Where(entry => entry.Length > 0 && System.IO.Path.IsPathFullyQualified(entry))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Machine PATH, then user PATH (REG_EXPAND_SZ expanded); this process's PATH when the registry has none (always on
    /// Linux).
    /// </summary>
    private static string RegistryPath()
    {
        var parts = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var (root, key) in new[]
                     {
                         (Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment"),
                         (Registry.CurrentUser, "Environment"),
                     })
            {
                try
                {
                    using var subKey = root.OpenSubKey(key);
                    if (subKey?.GetValue("Path") is string value && value.Length > 0) parts.Add(value);
                }
                catch (Exception error) when (error is System.Security.SecurityException or IOException or UnauthorizedAccessException)
                {
                    // Unreadable: fall back below.
                }
            }
        }
        return parts.Count > 0 ? string.Join(Separator(HostOs.Windows), parts) : System.Environment.GetEnvironmentVariable("PATH") ?? "";
    }

    private static CLIExecutable? Native(string path) =>
        IsLaunchable(path) && File.Exists(path) ? new(path, [], path) : null;

    /// <summary>A <c>.exe</c> that is not cmd.exe.</summary>
    private static bool IsLaunchable(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !name.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A POSIX absolute path; checked as text, so the Linux rules give the same answer on every host.</summary>
    private static bool IsLinuxAbsolute(string path) => path.StartsWith('/');

    /// <summary><paramref name="directory"/>/<paramref name="relative"/> with <c>/</c>, whatever the host's separator.</summary>
    private static string LinuxCombine(string directory, string relative) =>
        directory.EndsWith('/') ? directory + relative : directory + "/" + relative;

    /// <summary>An existing file with an execute bit (user, group or other); the default Linux <c>isExecutable</c>.</summary>
    private static bool IsExecutableFile(string path)
    {
        // Linux rules run on a Windows host only in tests, with a fake.
        if (OperatingSystem.IsWindows()) return false;
        try
        {
            const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return File.Exists(path) && (File.GetUnixFileMode(path) & execute) != 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The npm shim at <paramref name="shimPath"/> as <c>node.exe &lt;script&gt;</c>: <c>node.exe</c> next to the shim
    /// when there is one (the shim's own rule), else the first <c>node.exe</c> on <see cref="Path"/>. Null when the shim,
    /// its script or node is missing, or the shim is not in a known format.
    /// </summary>
    private CLIExecutable? Shim(string shimPath)
    {
        string text;
        try
        {
            var info = new FileInfo(shimPath);
            // A real shim is under 1 KB.
            if (!info.Exists || info.Length > 16 * 1024) return null;
            text = File.ReadAllText(shimPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (ShimScript(text) is not { } script) return null;
        var directory = System.IO.Path.GetFullPath(System.IO.Path.GetDirectoryName(shimPath)!);
        var scriptPath = System.IO.Path.GetFullPath(
            System.IO.Path.Combine(directory, script.Replace('\\', System.IO.Path.DirectorySeparatorChar)));
        // The script must stay inside the shim's folder (no `..` out of it); the separator keeps C:\npm2 out of C:\npm. A
        // drive or share root already ends with one (C:\), so it is not doubled.
        var inside = System.IO.Path.EndsInDirectorySeparator(directory) ? directory : directory + System.IO.Path.DirectorySeparatorChar;
        if (!scriptPath.StartsWith(inside, StringComparison.OrdinalIgnoreCase) || !File.Exists(scriptPath)) return null;
        var node = Native(System.IO.Path.Combine(directory, "node.exe"))
                   ?? Directories(Path, Os).Select(entry => Native(System.IO.Path.Combine(entry, "node.exe"))).FirstOrDefault(found => found is not null);
        return node is null ? null : new(node.FileName, [scriptPath], shimPath);
    }

    /// <summary>
    /// The JS entry (relative to the shim's folder, as written in it) of an npm <c>.cmd</c> shim, in one of the formats
    /// npm's cmd-shim writes for a <c>#!/usr/bin/env node</c> script without arguments:
    /// <list type="bullet">
    /// <item>cmd-shim 2-3 (also pnpm): <c>"%~dp0\node.exe"  "%~dp0\&lt;script&gt;" %*</c>.</item>
    /// <item>cmd-shim 4+ (npm 7+): <c>SET "_prog=%dp0%\node.exe"</c> / <c>SET "_prog=node"</c>, then
    /// <c>... &amp; "%_prog%"  "%dp0%\&lt;script&gt;" %*</c>.</item>
    /// </list>
    /// Null for anything else: another program (a bash or pwsh shebang), shebang arguments, text after <c>%*</c>, more
    /// than one script, a script path with cmd metacharacters, or a rooted, drive or UNC script path. Nothing in the
    /// shim is ever run.
    /// </summary>
    internal static string? ShimScript(string text)
    {
        var scripts = OldShimLine().Matches(text).Select(match => match.Groups["script"].Value).ToList();
        var newLines = NewShimLine().Matches(text);
        if (newLines.Count > 0)
        {
            // The program must be node: exactly the two _prog assignments of a node shim.
            var programs = ProgAssignment().Matches(text).Select(match => match.Groups["program"].Value).ToList();
            if (programs.Count != 2 || !programs.Contains(@"%dp0%\node.exe") || !programs.Contains("node")) return null;
            scripts.AddRange(newLines.Select(match => match.Groups["script"].Value));
        }
        if (scripts.Count == 0 || scripts.Distinct(StringComparer.Ordinal).Count() != 1) return null;
        var script = scripts[0];
        if (script.Length == 0 || script.Any(c => char.IsControl(c) || "\"%!^&|<>".Contains(c))) return null;
        // Path.Combine would drop the shim's folder for a drive-rooted, rooted or UNC script (an NTLM leak for UNC).
        if (script.Contains(':') || script[0] is '\\' or '/') return null;
        return script;
    }

    [GeneratedRegex("""^[ \t]*"%~dp0\\node\.exe"[ \t]+"%~dp0\\(?<script>[^"\r\n]*)"[ \t]+%\*[ \t]*\r?$""", RegexOptions.Multiline)]
    private static partial Regex OldShimLine();

    [GeneratedRegex("""^endLocal & goto #_undefined_# 2>NUL \|\| title %COMSPEC% & "%_prog%"[ \t]+"%dp0%\\(?<script>[^"\r\n]*)"[ \t]+%\*[ \t]*\r?$""", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex NewShimLine();

    [GeneratedRegex("""_prog=(?<program>[^"\r\n]*)""", RegexOptions.IgnoreCase)]
    private static partial Regex ProgAssignment();
}

internal static class StreamPrefix
{
    /// <summary>Up to <paramref name="limit"/> bytes, until EOF.</summary>
    public static async Task<byte[]> ReadPrefixAsync(this Stream stream, int limit)
    {
        var buffer = new byte[limit];
        var length = 0;
        while (length < limit && await stream.ReadAsync(buffer.AsMemory(length)) is var count and > 0) length += count;
        return buffer[..length];
    }
}
