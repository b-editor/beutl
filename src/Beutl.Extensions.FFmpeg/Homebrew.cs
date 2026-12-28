using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using Beutl.Extensions.FFmpeg.Properties;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.FFmpeg;

// The package manager that FFmpeg is installed with on macOS.
internal static class Homebrew
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(Homebrew));

    // Where the worker looks for the libraries. A Mac with Apple silicon can still have the Homebrew of an Intel Mac in the other folder,
    // whose libraries it cannot load.
    private static readonly string s_prefix = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "/opt/homebrew" : "/usr/local";

    public static string? FindExecutable()
    {
        string brew = Path.Combine(s_prefix, "bin", "brew");
        return File.Exists(brew) ? brew : null;
    }

    // Whether a folder is one that Homebrew has made or linked.
    public static bool Owns(string directory)
        => FindExecutable() is not null && Path.GetFullPath(directory).StartsWith(s_prefix + "/", StringComparison.Ordinal);

    public static async Task<string?> FindVersionAsync(HttpClient client, string formula, CancellationToken cancellationToken)
    {
        using JsonDocument? json = await client
            .GetFromJsonAsync<JsonDocument>($"https://formulae.brew.sh/api/formula/{formula}.json", cancellationToken).ConfigureAwait(false);
        return json?.RootElement.GetProperty("versions").GetProperty("stable").GetString();
    }

    public static async Task InstallAsync(RuntimeComponentInstallContext context, string formula, CancellationToken cancellationToken)
    {
        string work = context.CreateWorkDirectory(Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "tmp"));
        string askPass = Path.Combine(work, "askpass.js");
        await using (Stream script = typeof(Homebrew).Assembly.GetManifestResourceStream("askpass.js")!)
        await using (FileStream file = File.Create(askPass))
            await script.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(askPass, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        string brew = FindExecutable() ?? await InstallHomebrewAsync(context, work, askPass, cancellationToken).ConfigureAwait(false);
        context.Report(Strings.Installing_FFmpeg_via_Homebrew);
        await InstallFormulaAsync(brew, formula, askPass, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task InstallFormulaAsync(string brew, string formula, string askPass, CancellationToken cancellationToken)
    {
        string links = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(brew))!, "opt");
        Dictionary<string, string> before = FindInstalled(links);
        // Looks for a new version first and updates to it, which "reinstall" does not, but leaves the latest one as it is. This is asked for
        // when that is to be installed again, or cannot be loaded.
        await RunAsync(brew, ["install", formula], askPass, "{0}", isInterrupted: true, cancellationToken).ConfigureAwait(false);
        if (before.TryGetValue(formula, out string? installed) && FindInstalled(links).GetValueOrDefault(formula) == installed)
            await RunAsync(brew, ["reinstall", formula], askPass, "{0}", isInterrupted: true, cancellationToken).ConfigureAwait(false);

        // The formula itself keeps the names of its libraries for as long as it has the same major version.
        HashSet<string> updated = FindInstalled(links)
            .Where(link => link.Key != formula && before.TryGetValue(link.Key, out string? version) && version != link.Value)
            .Select(link => link.Key).ToHashSet();
        if (updated.Count > 0)
            await UpdateBrokenDependentsAsync(brew, updated, askPass, cancellationToken).ConfigureAwait(false);
    }

    // Homebrew updates the libraries that a formula needs. Where the formula has a version in its name, as ffmpeg@8 has, it leaves the other
    // programs that use those libraries as they are, and the ones that look for a file that is gone now do not start any more. Only these are
    // updated here, as the user has not asked for the rest.
    internal static async Task UpdateBrokenDependentsAsync(
        string brew, IReadOnlySet<string> updated, string askPass, CancellationToken cancellationToken)
    {
        try
        {
            // It also fails for what does no harm, so what it says counts.
            (_, string output, _) = await RuntimeComponentProcess
                .RunAsync(CreateStartInfo(brew, ["linkage", "--test"], askPass), cancellationToken, isInterrupted: true).ConfigureAwait(false);
            string[] broken = FindBrokenDependents(output, updated);
            if (broken.Length == 0)
                return;

            s_logger.LogInformation("Updating {Broken}, which cannot load the new version of a library", string.Join(", ", broken));
            await RunAsync(brew, ["upgrade", "--formula", .. broken], askPass, "{0}", isInterrupted: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RuntimeComponentException ex)
        {
            // Such as for one that the user keeps at its version. What was to be installed is there.
            s_logger.LogWarning(ex, "Could not update the programs that use {Updated}", string.Join(", ", updated));
        }
    }

    // The links that Homebrew has to the version of everything that is installed.
    private static Dictionary<string, string> FindInstalled(string links)
    {
        var installed = new Dictionary<string, string>();
        var directory = new DirectoryInfo(links);
        if (directory.Exists)
        {
            foreach (FileSystemInfo link in directory.EnumerateFileSystemInfos())
            {
                if (link.LinkTarget is { } target)
                    installed[link.Name] = target;
            }
        }

        return installed;
    }

    // Reads this, where the name at the end is that of the formula which the file belonged to:
    //   ==> Checking ffmpeg linkage
    //   Broken dependencies:
    //     /opt/homebrew/opt/x265/lib/libx265.217.dylib (x265)
    private static string[] FindBrokenDependents(string output, IReadOnlySet<string> updated)
    {
        const string Start = "==> Checking ", End = " linkage";
        var broken = new List<string>();
        string? dependent = null;
        bool isBroken = false;
        foreach (string line in output.Split('\n'))
        {
            if (line.StartsWith(Start, StringComparison.Ordinal) && line.EndsWith(End, StringComparison.Ordinal))
                (dependent, isBroken) = (line[Start.Length..^End.Length], false);
            else if (!line.StartsWith(' '))
                isBroken = line == "Broken dependencies:";
            else if (isBroken && dependent is not null && updated.Contains(line[(line.LastIndexOf('(') + 1)..].TrimEnd(')')))
                broken.Add(dependent);
        }

        return [.. broken.Distinct()];
    }

    private static async Task<string> InstallHomebrewAsync(
        RuntimeComponentInstallContext context, string work, string askPass, CancellationToken cancellationToken)
    {
        string installer = Path.Combine(work, "install.sh");
        await context.DownloadAsync(
            new RuntimeComponentDownload("https://raw.githubusercontent.com/Homebrew/install/HEAD/install.sh"), installer, cancellationToken)
            .ConfigureAwait(false);
        context.Report(Strings.Installing_Homebrew);
        await RunAsync("/bin/bash", [installer], askPass, Strings.Homebrew_installation_failed, isInterrupted: false, cancellationToken)
            .ConfigureAwait(false);
        return FindExecutable() ?? throw new RuntimeComponentException(Strings.Homebrew_not_found_after_installation);
    }

    // Homebrew itself is interrupted and never killed, which could leave packages half installed that other programs use.
    private static async Task RunAsync(
        string fileName, string[] arguments, string askPass, string failureFormat, bool isInterrupted, CancellationToken cancellationToken)
    {
        (int exitCode, _, string error) = await RuntimeComponentProcess
            .RunAsync(CreateStartInfo(fileName, arguments, askPass), cancellationToken, isInterrupted).ConfigureAwait(false);
        if (exitCode == 0)
            return;

        // The end says what stopped it, after the warnings about everything else.
        IEnumerable<string> last = error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(3);
        throw new RuntimeComponentException(string.Format(failureFormat, string.Join(" ", last.DefaultIfEmpty($"exit code {exitCode}"))));
    }

    private static ProcessStartInfo CreateStartInfo(string fileName, string[] arguments, string askPass)
        => new(fileName, arguments)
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
}
