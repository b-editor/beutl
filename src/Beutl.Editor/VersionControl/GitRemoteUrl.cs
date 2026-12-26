using Beutl.Language;

namespace Beutl.Editor.VersionControl;

internal sealed class GitCredentialStorageException()
    : Exception(Strings.VersionControl_RemoteCredentialsSaveFailed) { }

internal sealed class GitRemoteUrl
{
    private readonly string? _username;
    private readonly string? _password;
    private readonly bool _usernameIsSecret;
    private readonly bool _hostedCredential;

    private GitRemoteUrl(
        string url,
        string? username = null,
        string? password = null,
        bool usernameIsSecret = false,
        bool hostedCredential = false,
        bool hostedConnection = false
    )
    {
        Url = url;
        _username = username;
        _password = password;
        _usernameIsSecret = usernameIsSecret;
        _hostedCredential = hostedCredential;
        IsHostedConnection = hostedConnection;
    }

    public string Url { get; }

    public string? Username => _usernameIsSecret ? null : _username;

    public bool HasCredentials => _password is not null;

    // Explicit hosted connections select a repository for both fetch and push.
    // A pasted URL edits the fetch URL and keeps Git's separately configured push URLs.
    public bool IsHostedConnection { get; }

    public static GitRemoteUrl Parse(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (HasInvalidCredentialCharacters(url))
        {
            throw new ArgumentException("Remote URLs must not contain control characters.", nameof(url));
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            if (url.Contains("://", StringComparison.Ordinal))
            {
                throw new ArgumentException("The remote URL is invalid.", nameof(url));
            }

            return new GitRemoteUrl(url);
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException(
                "Remote URLs must not embed credentials in a query or fragment. Use user:password@host or a Git credential helper instead.",
                nameof(url)
            );
        }

        if (string.IsNullOrEmpty(uri.UserInfo))
        {
            return new GitRemoteUrl(url);
        }

        int separator = uri.UserInfo.IndexOf(':');
        if (uri.Scheme is ("http" or "https") && separator >= 0)
        {
            string username = Uri.UnescapeDataString(uri.UserInfo[..separator]);
            string password = Uri.UnescapeDataString(uri.UserInfo[(separator + 1)..]);
            if (HasInvalidCredentialCharacters(username) || HasInvalidCredentialCharacters(password))
            {
                throw new ArgumentException("Remote credentials must not contain control characters.", nameof(url));
            }

            var remote = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty };
            bool usernameIsSecret = password is "" or "x-oauth-basic";
            if (usernameIsSecret && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            {
                // GitHub also accepts the token as the password; the nonempty username is not
                // used for authentication. Keep the token in the helper's password field.
                password = username;
                username = "x-access-token";
                usernameIsSecret = false;
            }

            string clean = remote.Uri.AbsoluteUri;
            return new GitRemoteUrl(
                clean,
                username,
                password,
                usernameIsSecret,
                hostedCredential: HostedGitRemoteUrl.TryParse(clean, out _)
            );
        }

        if (Uri.UnescapeDataString(uri.UserInfo).Contains(':'))
        {
            throw new ArgumentException(
                "Remote URLs must not embed credentials. Configure a Git credential helper instead.",
                nameof(url)
            );
        }

        if (uri.Scheme is not ("ssh" or "git+ssh"))
        {
            throw new ArgumentException(
                "Supply HTTP credentials as user:password@host, or configure a Git credential helper.",
                nameof(url)
            );
        }

        return new GitRemoteUrl(url);
    }

    public static GitRemoteUrl WithHostedCredentials(Uri url, string token)
    {
        if (string.IsNullOrEmpty(token) || HasInvalidCredentialCharacters(token))
            throw new GitCredentialStorageException();

        // Git helpers share entries across clones. Give each token its own key
        // so revoking a failed setup cannot replace another checkout's token.
        return new GitRemoteUrl(
            url.AbsoluteUri,
            $"beutl-{Guid.NewGuid():N}",
            token,
            hostedCredential: true,
            hostedConnection: true
        );
    }

    public string RedactDiagnostics(string value)
    {
        if (_password is { Length: > 0 } password)
            value = value.Replace(password, "***", StringComparison.Ordinal);
        if (_usernameIsSecret && _username is { Length: > 0 } username)
            value = value.Replace(username, "***", StringComparison.Ordinal);
        if (_username is not null && _password is not null)
        {
            string basic = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{_username}:{_password}"));
            value = value.Replace(basic, "***", StringComparison.Ordinal);
        }
        return GitDiagnosticSanitizer.RedactCredentials(value);
    }

    public void AddCredentialOptions(List<string> arguments, string? helper)
    {
        arguments.AddRange(["-c", $"credential.{Url}.useHttpPath=true"]);
        if (Username is { } username)
            arguments.AddRange(["-c", $"credential.{Url}.username={username}"]);
        if (helper is not null)
        {
            arguments.AddRange(["-c", $"credential.{Url}.helper=", "-c", $"credential.{Url}.helper={helper}"]);
        }
    }

    public Dictionary<string, string[]> GetLocalCredentialConfig(string? helper)
    {
        var config = new Dictionary<string, string[]>();
        if (Username is { } username)
            config.Add($"credential.{Url}.username", [username]);
        config.Add($"credential.{Url}.useHttpPath", ["true"]);
        if (helper is not null)
            config.Add($"credential.{Url}.helper", ["", helper]);
        return config;
    }

    public static async Task<Dictionary<string, string[]>> ReadLocalCredentialConfigAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IEnumerable<string> keys,
        CancellationToken cancellationToken
    )
    {
        var config = new Dictionary<string, string[]>();
        foreach (string key in keys)
        {
            string[] arguments = key.EndsWith(".useHttpPath", StringComparison.Ordinal)
                ? ["config", "--local", "--null", "--bool", "--get-all", key]
                : ["config", "--local", "--null", "--get-all", key];
            try
            {
                GitCommandResult result = await runner
                    .RunAsync(repository, arguments, GitCommandOptions.Local, cancellationToken)
                    .ConfigureAwait(false);
                if (result.StdoutTruncated)
                    throw new GitCredentialStorageException();

                // The empty helper entry resets the preceding list.
                config.Add(key, result.Stdout.Split('\0')[..^1]);
            }
            catch (GitOperationException ex) when (ex.ExitCode == 1)
            {
                config.Add(key, []);
            }
        }
        return config;
    }

    public static async Task WriteLocalCredentialConfigAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IReadOnlyDictionary<string, string[]> config,
        CancellationToken cancellationToken,
        GitCommandOptions? options = null
    )
    {
        foreach ((string key, string[] values) in config)
        {
            if (values.Length == 0)
            {
                try
                {
                    await RunAsync(["config", "--local", "--unset-all", key]).ConfigureAwait(false);
                }
                catch (GitOperationException ex) when (ex.ExitCode == 5)
                {
                    // The key is already absent.
                }
            }

            for (int i = 0; i < values.Length; i++)
            {
                await RunAsync(["config", "--local", i == 0 ? "--replace-all" : "--add", key, values[i]])
                    .ConfigureAwait(false);
            }
        }

        Task<GitCommandResult> RunAsync(string[] arguments) =>
            runner.RunAsync(repository, arguments, options ?? GitCommandOptions.Local, cancellationToken);
    }

    // Returns a helper to add to this URL's local configuration, only when none is configured.
    public async Task<string?> StoreCredentialsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken,
        GitCommandOptions? context = null
    )
    {
        if (!HasCredentials)
        {
            return null;
        }

        try
        {
            IReadOnlyList<string?> helpers = await FindCredentialHelpersAsync(
                    repository,
                    runner,
                    context ?? GitCommandOptions.Local,
                    cancellationToken
                )
                .ConfigureAwait(false);
            foreach (string? helper in helpers)
            {
                try
                {
                    await StoreCredentialsWithHelperAsync(
                            repository,
                            runner,
                            helper,
                            context ?? GitCommandOptions.Local,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    return helper;
                }
                catch (Exception ex) when (helper is not null && ex is not OperationCanceledException)
                {
                    // Automatically discovered stores may be unavailable in this session. Try the
                    // next candidate, while an explicitly configured helper still fails immediately.
                }
            }

            throw new GitCredentialStorageException();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Helpers may echo the stdin credentials in their diagnostics. Do not retain their
            // exception, stderr, or stdout in a notification or an inner exception.
            throw new GitCredentialStorageException();
        }
    }

    private async Task StoreCredentialsWithHelperAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string? helper,
        GitCommandOptions context,
        CancellationToken cancellationToken
    )
    {
        List<string> arguments = ["-c", "credential.interactive=false", "-c", "core.askpass="];
        AddCredentialOptions(arguments, helper: null);
        if (helper is not null)
        {
            arguments.AddRange(["-c", "credential.helper=", "-c", $"credential.helper={helper}"]);
        }
        arguments.AddRange(["credential", "approve"]);
        var environment = context.EnvironmentOverrides is null
            ? new Dictionary<string, string?>()
            : new Dictionary<string, string?>(context.EnvironmentOverrides);
        environment["GIT_ASKPASS"] = "";
        environment["SSH_ASKPASS"] = "";
        GitCommandOptions options = context with
        {
            EnvironmentOverrides = environment,
            // Passwords go through stdin, never through arguments or repository configuration.
            StandardInput = $"url={Url}\nusername={_username}\npassword={_password}\n\n",
            MaxStdoutBytes = 64 * 1024,
        };
        await runner.RunAsync(repository, arguments, options, cancellationToken).ConfigureAwait(false);

        // approve succeeds even when a helper fails to store anything. Check the same lookup
        // that the next push/fetch will use before reporting that the remote is configured.
        arguments[^1] = "fill";
        GitCommandResult saved = await runner
            .RunAsync(repository, arguments, options with { StandardInput = $"url={Url}\n\n" }, cancellationToken)
            .ConfigureAwait(false);
        string[] attributes = saved.Stdout.Split('\n').Select(static line => line.TrimEnd('\r')).ToArray();
        if (
            saved.StdoutTruncated
            || !attributes.Contains($"username={_username}", StringComparer.Ordinal)
            || !attributes.Contains($"password={_password}", StringComparer.Ordinal)
        )
        {
            throw new GitCredentialStorageException();
        }
    }

    private async Task<IReadOnlyList<string?>> FindCredentialHelpersAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        GitCommandOptions context,
        CancellationToken cancellationToken
    )
    {
        bool allowManager =
            !_hostedCredential
            || !await UsesPlaintextManagerStoreAsync(repository, runner, context, cancellationToken)
                .ConfigureAwait(false);
        try
        {
            GitCommandResult configured = await runner
                .RunAsync(
                    repository,
                    ["config", "--null", "--get-urlmatch", "credential.helper", Url],
                    context,
                    cancellationToken
                )
                .ConfigureAwait(false);
            string configuredHelper = configured.Stdout.TrimEnd('\0');
            if (configuredHelper.Length > 0)
            {
                if (!_hostedCredential)
                    return [null];

                // The configured chain may also include Git's plaintext "store". Deliberately
                // select the secure helper alone for a token issued by Beutl.
                if (IsSecureHelper(configuredHelper, allowManager))
                    return [configuredHelper];
            }
        }
        catch (GitOperationException ex) when (ex.ExitCode == 1) { }

        GitCommandResult available = await runner
            .RunAsync(repository, ["help", "-a"], context, cancellationToken)
            .ConfigureAwait(false);
        var commands = available
            .Stdout.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.Ordinal);
        GitCommandResult execPath = await runner
            .RunAsync(repository, ["--exec-path"], context, cancellationToken)
            .ConfigureAwait(false);
        string helperDirectory = execPath.Stdout.Trim();
        List<string?> helpers = [];
        foreach (string helper in new[] { "manager", "manager-core", "osxkeychain", "wincred", "libsecret" })
        {
            string executable = $"git-credential-{helper}{(OperatingSystem.IsWindows() ? ".exe" : "")}";
            // Apple's Git installs osxkeychain here without listing it in `git help -a`.
            if (
                IsSecureHelper(helper, allowManager)
                && (commands.Contains($"credential-{helper}") || File.Exists(Path.Combine(helperDirectory, executable)))
            )
            {
                helpers.Add(helper);
            }
        }

        if (!OperatingSystem.IsWindows() && commands.Contains("credential-cache"))
        {
            helpers.Add("cache --timeout=3600");
        }

        return helpers;
    }

    private async Task<bool> UsesPlaintextManagerStoreAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        GitCommandOptions context,
        CancellationToken cancellationToken
    )
    {
        const string variable = "GCM_CREDENTIAL_STORE";
        string? store =
            context.EnvironmentOverrides?.TryGetValue(variable, out string? configured) == true
                ? configured
                : Environment.GetEnvironmentVariable(variable);
        if (store is not null)
            return IsPlaintext(store);

        const string property = "credentialstore";
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            GitCommandResult result = await runner
                .RunAsync(
                    repository,
                    ["config", "--null", "--get-regexp", "^credential(\\..+)?\\.credentialstore$"],
                    context,
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (result.StdoutTruncated)
                throw new GitCredentialStorageException();
            foreach (string entry in GitCliRunner.SplitNullSeparated(result.Stdout))
            {
                int separator = entry.IndexOf('\n');
                if (separator >= 0)
                    settings[entry[..separator]] = entry[(separator + 1)..];
            }
        }
        catch (GitOperationException ex) when (ex.ExitCode == 1)
        {
            return false;
        }

        // GCM also matches scheme-less scopes and parent domains.
        var uri = new Uri(Url);
        string port = uri.IsDefaultPort ? "" : $":{uri.Port}";
        for (string path = uri.AbsolutePath.Trim('/'); path.Length > 0; )
        {
            if (TryGetScopedStore($"{uri.Host}{port}/{path}", out store))
                return IsPlaintext(store);
            int separator = path.LastIndexOf('/');
            path = separator < 0 ? "" : path[..separator];
        }

        for (string host = uri.Host; host.Length > 0; )
        {
            if (TryGetScopedStore(host + port, out store))
                return IsPlaintext(store);
            int separator = host.IndexOf('.');
            if (separator < 0 || host.IndexOf('.', separator + 1) < 0)
                break;
            host = host[(separator + 1)..];
        }

        return IsPlaintext(settings.GetValueOrDefault($"credential.{property}"));

        bool TryGetScopedStore(string scope, out string? value) =>
            settings.TryGetValue($"credential.{uri.Scheme}://{scope}.{property}", out value)
            || settings.TryGetValue($"credential.{scope}.{property}", out value);

        static bool IsPlaintext(string? value) => string.Equals(value, "plaintext", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSecureHelper(string helper, bool allowManager)
    {
        helper = helper.Trim();
        if (helper.StartsWith("cache --timeout=", StringComparison.Ordinal))
            return int.TryParse(helper.AsSpan("cache --timeout=".Length), out _);

        if (helper.Length == 0 || helper[0] == '!')
            return false;
        ReadOnlySpan<char> executable = helper.AsSpan();
        if (executable[0] is '"' or '\'')
        {
            int end = executable[1..].IndexOf(executable[0]);
            if (end < 0)
                return false;
            executable = executable.Slice(1, end);
        }
        else
        {
            int arguments = executable.IndexOfAny(' ', '\t');
            if (arguments >= 0)
                executable = executable[..arguments];
        }
        string name = Path.GetFileNameWithoutExtension(executable).ToString();
        if (name.StartsWith("git-credential-", StringComparison.Ordinal))
            name = name["git-credential-".Length..];
        return name is "osxkeychain" or "wincred" or "libsecret" or "cache"
            || allowManager && name is ("manager" or "manager-core");
    }

    private static bool HasInvalidCredentialCharacters(string value) => value.IndexOfAny(['\0', '\r', '\n']) >= 0;
}
