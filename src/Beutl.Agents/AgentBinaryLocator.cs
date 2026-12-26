using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Beutl.Agents;

public sealed partial class AgentBinaryLocator(bool probeVersions = true)
{
    private static readonly string[] s_windowsExtensions = [".exe", ".cmd", ".bat"];
    private static readonly ConcurrentDictionary<string, VersionProbe> s_versions = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
    );
    private readonly Func<Task<string?>> _readLoginPath = ReadLoginPathAsync;
    private Lazy<Task<string?>> _loginPath = new(ReadLoginPathAsync);

    // The home whose known install locations are searched; tests give their own.
    internal string HomeDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // Tests read their own login PATH.
    internal Func<Task<string?>> ReadLoginPath
    {
        init
        {
            _readLoginPath = value;
            _loginPath = new(value);
        }
    }

    // "Check again" reads the login PATH again and drops cached versions, which a runtime missing from the old one failed.
    public void RefreshSearchPath()
    {
        Interlocked.Exchange(ref _loginPath, new Lazy<Task<string?>>(_readLoginPath));
        s_versions.Clear();
    }

    public async Task<AgentProviderProbeResult> ProbeAsync(
        AgentProviderDescriptor provider,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? path = Environment.GetEnvironmentVariable("PATH");
        bool customPath = false;
        if (
            provider.Environment?.FirstOrDefault(pair =>
                string.Equals(
                    pair.Key,
                    "PATH",
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal
                )
            ) is
            { Value: { } configuredPath }
        )
        {
            path = configuredPath;
            customPath = true;
        }
        else if (!OperatingSystem.IsWindows())
        {
            string? loginPath = await Volatile
                .Read(ref _loginPath)
                .Value.WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrEmpty(loginPath) && loginPath != path)
                path = string.IsNullOrEmpty(path) ? loginPath : loginPath + Path.PathSeparator + path;
        }
        else
        {
            path = AppendRegistryPath(path);
        }

        string? executable = Resolve(provider.Command, path);
        if (!customPath)
        {
            executable ??= Resolve(provider.Command, string.Join(Path.PathSeparator, KnownLocations()));
            // An npm CLI starts with "#!/usr/bin/env node", which finds the node installed beside it only this way.
            if (Path.GetDirectoryName(executable) is { Length: > 0 } directory)
                path = string.IsNullOrEmpty(path) ? directory : directory + Path.PathSeparator + path;
        }
        return new AgentProviderProbeResult(
            provider,
            executable,
            path,
            executable == null ? $"Could not find an executable for {provider.Command}." : null,
            executable is not null && probeVersions && provider.Kind != AgentProviderKind.Acp
                ? await ProbeVersionAsync(executable, provider, path, cancellationToken).ConfigureAwait(false)
                : null
        );
    }

    public async Task<bool?> CheckAuthenticationAsync(
        AgentProviderProbeResult probe,
        CancellationToken cancellationToken = default
    )
    {
        if (!probeVersions || probe.ExecutablePath is not { } executable)
            return null;

        string[]? arguments = probe.Provider.Kind switch
        {
            AgentProviderKind.ClaudeCode => ["auth", "status", "--text"],
            AgentProviderKind.Codex => ["login", "status"],
            _ => null,
        };
        if (arguments is null)
            return null;

        var result = await RunCliProbeAsync(executable, probe.Provider, probe.SearchPath, arguments, cancellationToken)
            .ConfigureAwait(false);
        return result?.ExitCode switch
        {
            0 => true,
            1 => false,
            _ => null,
        };
    }

    private static async Task<string?> ProbeVersionAsync(
        string executable,
        AgentProviderDescriptor provider,
        string? searchPath,
        CancellationToken cancellationToken
    )
    {
        DateTime lastWrite = File.GetLastWriteTimeUtc(executable);
        var probe = s_versions.AddOrUpdate(
            executable,
            _ => CreateProbe(),
            (_, previous) => previous.LastWrite == lastWrite ? previous : CreateProbe()
        );
        return await probe.Version.Value.WaitAsync(cancellationToken).ConfigureAwait(false);

        VersionProbe CreateProbe() =>
            new(
                lastWrite,
                new Lazy<Task<string?>>(async () =>
                {
                    var result = await RunCliProbeAsync(
                            executable,
                            provider,
                            searchPath,
                            ["--version"],
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                    if (result is not { ExitCode: 0 } completed)
                        return null;
                    var match = CliVersionPattern().Match(completed.Output);
                    return match.Success ? match.Groups["version"].Value : null;
                })
            );
    }

    private static async Task<(int ExitCode, string Output)?> RunCliProbeAsync(
        string executable,
        AgentProviderDescriptor provider,
        string? searchPath,
        string[] arguments,
        CancellationToken cancellationToken
    )
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (provider.Environment is { } environment)
        {
            foreach (var (name, value) in environment)
                start.Environment[name] = value;
        }
        if (searchPath is not null)
            start.Environment["PATH"] = searchPath;

        if (
            OperatingSystem.IsWindows()
            && Path.GetExtension(executable) is { } extension
            && (
                extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            // Delayed expansion passes the path as data after cmd parses metacharacters.
            // The argument list comes exclusively from the built-in probe commands above.
            start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            start.Environment["BEUTL_AGENT_PROBE_EXECUTABLE"] = executable;
            start.Arguments =
                "/d /v:on /s /c \"\"!BEUTL_AGENT_PROBE_EXECUTABLE!\" " + string.Join(' ', arguments) + "\"";
        }
        else
        {
            foreach (string argument in arguments)
                start.ArgumentList.Add(argument);
        }

        var result = await RunProcessAsync(start, TimeSpan.FromSeconds(2), outputLimit: 4096, cancellationToken)
            .ConfigureAwait(false);
        return result is { } completed ? (completed.ExitCode, completed.Stdout + "\n" + completed.Stderr) : null;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)?> RunProcessAsync(
        ProcessStartInfo start,
        TimeSpan timeoutDuration,
        int outputLimit,
        CancellationToken cancellationToken
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutDuration);
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            using var process = Process.Start(start);
            if (process is null)
                return null;

            try
            {
                if (start.RedirectStandardInput)
                    process.StandardInput.Close();
                var stdout = ReadOutputAsync(process.StandardOutput, outputLimit, timeout.Token);
                var stderr = ReadOutputAsync(process.StandardError, outputLimit, timeout.Token);
                await Task.WhenAll(process.WaitForExitAsync(timeout.Token), stdout, stderr).ConfigureAwait(false);
                return (process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
            }
            finally
            {
                AgentWorkerProcess.TryKillProcessTree(process);
            }
        }
        catch (Exception ex)
            when (ex is InvalidOperationException or Win32Exception or IOException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static async Task<string> ReadOutputAsync(
        StreamReader reader,
        int limit,
        CancellationToken cancellationToken
    )
    {
        var buffer = new char[4096];
        var output = new StringBuilder();
        int count;
        // Keep draining after the capture limit so a noisy child cannot block on a full pipe.
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            int capture = Math.Min(count, limit - output.Length);
            if (capture > 0)
                output.Append(buffer, 0, capture);
        }
        return output.ToString();
    }

    private sealed record VersionProbe(DateTime LastWrite, Lazy<Task<string?>> Version);

    [GeneratedRegex(
        @"(?m)^\s*(?:(?:codex(?:-cli)?|claude code)\s+)?v?(?<version>[0-9]+\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z.+-]+)?)(?=\s|$)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase
    )]
    private static partial Regex CliVersionPattern();

    public static string? Resolve(string command, string? searchPath)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        if (
            Path.IsPathRooted(command)
            || command.Contains(Path.DirectorySeparatorChar)
            || command.Contains(Path.AltDirectorySeparatorChar)
        )
            return ResolveCandidate(command);

        foreach (string entry in (searchPath ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string directory = entry.Trim('"');
            if (!Path.IsPathFullyQualified(directory))
                continue;

            if (ResolveCandidate(Path.Combine(directory, command)) is { } match)
                return match;
        }

        return null;
    }

    private static string? ResolveCandidate(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (s_windowsExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                return File.Exists(path) ? Path.GetFullPath(path) : null;

            foreach (string extension in s_windowsExtensions)
            {
                string candidate = path + extension;
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            return null;
        }

        if (!File.Exists(path))
            return null;

        try
        {
            const UnixFileMode executable =
                UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(path) & executable) != 0 ? Path.GetFullPath(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Where agent CLIs install themselves if shell discovery is unavailable or the CLI is not on its PATH.
    private IEnumerable<string> KnownLocations()
    {
        if (string.IsNullOrEmpty(HomeDirectory))
            yield break;

        yield return Path.Combine(HomeDirectory, ".local", "bin");
        yield return Path.Combine(HomeDirectory, ".claude", "local");
        yield return Path.Combine(HomeDirectory, ".volta", "bin");
        yield return Path.Combine(HomeDirectory, ".asdf", "shims");
        string nvm = Path.Combine(HomeDirectory, ".nvm", "versions", "node");
        if (!Directory.Exists(nvm))
            yield break;

        foreach (
            string version in Directory
                .GetDirectories(nvm)
                .OrderByDescending(directory =>
                    Version.TryParse(Path.GetFileName(directory).TrimStart('v'), out Version? parsed) ? parsed : null
                )
        )
        {
            yield return Path.Combine(version, "bin");
        }
    }

    // The process keeps the PATH it started with; the registry has what an installer added since.
    private static string? AppendRegistryPath(string? path)
    {
        var entries = new List<string>((path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        foreach (
            EnvironmentVariableTarget target in new[]
            {
                EnvironmentVariableTarget.Machine,
                EnvironmentVariableTarget.User,
            }
        )
        {
            foreach (
                string entry in (Environment.GetEnvironmentVariable("PATH", target) ?? "").Split(
                    Path.PathSeparator,
                    StringSplitOptions.RemoveEmptyEntries
                )
            )
            {
                if (!entries.Contains(entry, StringComparer.OrdinalIgnoreCase))
                    entries.Add(entry);
            }
        }

        return entries.Count == 0 ? path : string.Join(Path.PathSeparator, entries);
    }

    private static Task<string?> ReadLoginPathAsync()
    {
        string? shell = Environment.GetEnvironmentVariable("SHELL");
        if (string.IsNullOrWhiteSpace(shell) || !Path.IsPathFullyQualified(shell))
            shell = OperatingSystem.IsMacOS() ? "/bin/zsh" : "/bin/bash";
        return ReadLoginPathAsync(shell);
    }

    // The process environment is injectable so tests can use isolated HOME and startup files.
    internal static async Task<string?> ReadLoginPathAsync(
        string shell,
        Action<ProcessStartInfo>? configure = null,
        TimeSpan? interactiveTimeout = null
    )
    {
        TimeSpan loginTimeout = TimeSpan.FromSeconds(3);
        TimeSpan rcTimeout = interactiveTimeout ?? TimeSpan.FromSeconds(5);
        string name = Path.GetFileName(shell);

        if (name == "bash")
        {
            // Bash does not read .bashrc in a login shell unless a profile sources it. Seed the
            // non-login interactive shell with the login PATH to keep .bash_profile additions.
            string? loginPath = await ProbeAsync("-lc", loginTimeout).ConfigureAwait(false);
            return await ProbeAsync("-ic", rcTimeout, loginPath).ConfigureAwait(false) ?? loginPath;
        }
        if (name == "zsh" && await ProbeAsync("-ilc", rcTimeout).ConfigureAwait(false) is { } interactivePath)
            return interactivePath;

        // Avoid running interactive startup files of other shells whose startup behavior we do not know.
        return await ProbeAsync("-lc", loginTimeout).ConfigureAwait(false);

        async Task<string?> ProbeAsync(string arguments, TimeSpan timeout, string? initialPath = null)
        {
            // Shell startup may print a banner. Only accept a complete frame for this invocation.
            string token = Guid.NewGuid().ToString("N");
            string marker = "\u001e" + token + "\u001f";
            string terminator = "\u001f" + token + "\u001e";
            string command = name is "bash" or "zsh"
                ? $"builtin printf '\\036{token}\\037%s\\037{token}\\036' \"$PATH\""
                : $"command printf '\\036{token}\\037'; command printenv PATH; command printf '\\037{token}\\036'";
            // Own a separate process group until the probe exits. A shell can finish after writing the
            // frame but leave a background child holding the capture pipes; the supervisor reaps the group.
            // -p makes the supervisor itself ignore BASH_ENV and imported functions (the actual shell is unchanged).
            const string supervisor = "/bin/bash";
            bool supervise = !OperatingSystem.IsWindows() && File.Exists(supervisor);
            var start = new ProcessStartInfo(supervise ? supervisor : shell)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            if (supervise)
            {
                foreach (
                    string arg in new[]
                    {
                        "-p",
                        "-c",
                        """
                        set -m || exit 1
                        "$@" <&0 &
                        child=$!
                        wait "$child"
                        result=$?
                        kill -KILL -- "-$child" 2>/dev/null
                        exit "$result"
                        """,
                        "beutl-agent-path-probe",
                        shell,
                    }
                )
                {
                    start.ArgumentList.Add(arg);
                }
            }
            start.ArgumentList.Add(arguments);
            start.ArgumentList.Add(command);
            start.Environment["BEUTL_AGENT_PATH_PROBE"] = "1";
            if (initialPath is not null)
                start.Environment["PATH"] = initialPath;
            configure?.Invoke(start);

            var result = await RunProcessAsync(start, timeout, outputLimit: 64 * 1024, CancellationToken.None)
                .ConfigureAwait(false);
            if (result is not { ExitCode: 0, Stdout: var stdout })
                return null;

            int begin = stdout.IndexOf(marker, StringComparison.Ordinal);
            if (begin < 0)
                return null;
            begin += marker.Length;
            int end = stdout.IndexOf(terminator, begin, StringComparison.Ordinal);
            if (end <= begin)
                return null;

            string path = stdout[begin..end];
            if (name is not ("bash" or "zsh"))
                path = path.TrimEnd('\r', '\n'); // printenv appends a newline, unlike the shell builtin.
            if (path.Any(char.IsControl))
                return null;
            // Do not add relative entries to the provider PATH: it runs in the selected project directory.
            path = string.Join(Path.PathSeparator, path.Split(Path.PathSeparator).Where(Path.IsPathFullyQualified));
            return path.Length > 0 ? path : null;
        }
    }
}
