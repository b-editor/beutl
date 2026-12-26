using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using Beutl.Extensions.FFmpeg.Properties;
using Beutl.RuntimeComponents;

namespace Beutl.Extensions.FFmpeg;

// The package manager that FFmpeg is installed with on macOS.
internal static class Homebrew
{
    // Where the worker looks for the libraries. A Mac with Apple silicon can still have the Homebrew of an Intel Mac in the other folder,
    // whose libraries it cannot load.
    private static readonly string s_prefix =
        RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "/opt/homebrew" : "/usr/local";

    public static string? FindExecutable()
    {
        string brew = Path.Combine(s_prefix, "bin", "brew");
        return File.Exists(brew) ? brew : null;
    }

    // Whether a folder is one that Homebrew has made or linked.
    public static bool Owns(string directory) =>
        FindExecutable() is not null
        && Path.GetFullPath(directory).StartsWith(s_prefix + "/", StringComparison.Ordinal);

    public static async Task<string?> FindVersionAsync(
        HttpClient client,
        string formula,
        CancellationToken cancellationToken
    )
    {
        using JsonDocument? json = await client
            .GetFromJsonAsync<JsonDocument>($"https://formulae.brew.sh/api/formula/{formula}.json", cancellationToken)
            .ConfigureAwait(false);
        return json?.RootElement.GetProperty("versions").GetProperty("stable").GetString();
    }

    public static async Task InstallAsync(
        RuntimeComponentInstallContext context,
        string formula,
        CancellationToken cancellationToken
    )
    {
        string work = context.CreateWorkDirectory(Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "tmp"));
        string askPass = Path.Combine(work, "askpass.js");
        await using (Stream script = typeof(Homebrew).Assembly.GetManifestResourceStream("askpass.js")!)
        await using (FileStream file = File.Create(askPass))
            await script.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(askPass, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        string brew = FindExecutable()
            ?? await InstallHomebrewAsync(context, work, askPass, cancellationToken).ConfigureAwait(false);
        context.Report(Strings.Installing_FFmpeg_via_Homebrew);
        await InstallFormulaAsync(brew, formula, askPass, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task InstallFormulaAsync(
        string brew,
        string formula,
        string askPass,
        CancellationToken cancellationToken
    )
    {
        // Homebrew has a link to the version that is installed.
        string link = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(brew))!, "opt", formula);
        string? installed = new DirectoryInfo(link).LinkTarget;
        // Looks for a new version first and updates to it, which "reinstall" does not, but leaves the latest one as it is. This is asked for
        // when that is to be installed again, or cannot be loaded.
        await RunAsync(brew, ["install", formula], askPass, "{0}", isInterrupted: true, cancellationToken)
            .ConfigureAwait(false);
        if (installed is not null && new DirectoryInfo(link).LinkTarget == installed)
            await RunAsync(brew, ["reinstall", formula], askPass, "{0}", isInterrupted: true, cancellationToken)
                .ConfigureAwait(false);
    }

    private static async Task<string> InstallHomebrewAsync(
        RuntimeComponentInstallContext context,
        string work,
        string askPass,
        CancellationToken cancellationToken
    )
    {
        string installer = Path.Combine(work, "install.sh");
        await context
            .DownloadAsync(
                new RuntimeComponentDownload("https://raw.githubusercontent.com/Homebrew/install/HEAD/install.sh"),
                installer,
                cancellationToken
            )
            .ConfigureAwait(false);
        context.Report(Strings.Installing_Homebrew);
        await RunAsync(
                "/bin/bash",
                [installer],
                askPass,
                Strings.Homebrew_installation_failed,
                isInterrupted: false,
                cancellationToken
            )
            .ConfigureAwait(false);
        return FindExecutable() ?? throw new RuntimeComponentException(Strings.Homebrew_not_found_after_installation);
    }

    // Homebrew itself is interrupted and never killed, which could leave packages half installed that other programs use.
    private static async Task RunAsync(
        string fileName,
        string[] arguments,
        string askPass,
        string failureFormat,
        bool isInterrupted,
        CancellationToken cancellationToken
    )
    {
        var info = new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            Environment =
            {
                ["NONINTERACTIVE"] = "1",
                // Asks for the password in a dialog, where Homebrew needs that of an administrator.
                ["SUDO_ASKPASS"] = askPass,
            },
        };
        (int exitCode, _, string error) = await RuntimeComponentProcess
            .RunAsync(info, cancellationToken, isInterrupted)
            .ConfigureAwait(false);
        if (exitCode == 0)
            return;

        // The end says what stopped it, after the warnings about everything else.
        IEnumerable<string> last = error
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .TakeLast(3);
        throw new RuntimeComponentException(
            string.Format(failureFormat, string.Join(" ", last.DefaultIfEmpty($"exit code {exitCode}")))
        );
    }
}
