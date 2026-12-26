using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Beutl.Language;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Agents;

// Node.js could not be installed, so no agent can run.
public sealed class AgentNodeException(string message) : Exception(message);

// The library that the worker runs the adapters of the agents in. It would be the largest file of a package, and is of no use to those
// who never use an agent, so a published worker has only libnode.json, which names the NuGet package with it. That is downloaded when an
// agent first needs it, and unpacked below the Beutl home. A worker that was only built has the library beside it.
public sealed partial class NodeComponent : RuntimeComponent
{
    public const string ComponentId = "node";

    // Written by the publish of Beutl.Agents.Worker.
    internal const string PackageFileName = "libnode.json";

    // Goes before the path of the library on the command line of the worker.
    internal const string WorkerOption = "--libnode";

    // In every installed version. It says which Node.js the folder holds, and its date when it was last used.
    internal const string MarkerName = "beutl-node.json";
    private const string PackageSource = "https://api.nuget.org/v3-flatcontainer";
    private static readonly ILogger s_logger = Log.CreateLogger<NodeComponent>();
    private readonly string _root;
    private readonly string _workerDirectory;

    public NodeComponent()
        : this(
            BeutlEnvironment.GetHomeDirectoryPath(),
            WorkerAgentRuntimeBridge.FindWorkerDirectory(AppContext.BaseDirectory)
        ) { }

    internal NodeComponent(string homeDirectory, string workerDirectory)
    {
        _root = Path.Combine(homeDirectory, "node");
        _workerDirectory = workerDirectory;
    }

    public override string Id => ComponentId;

    public override string DisplayName => "Node.js";

    internal override string Purpose => ComponentStrings.Node_Purpose;

    internal override string IconName => "Bot";

    // The Agent tab says it, above the message that waits for it.
    public override bool NotifiesFailure => false;

    // Whether the worker can start without a download.
    public bool IsInstalled => ReadPackage() is not { } package || FindLibrary(GetDirectory(package)) is not null;

    // The path of the library that the worker is to load, which starts now. Null for a worker that has its own.
    public string? UseLibrary()
    {
        if (ReadPackage() is not { } package)
            return null;
        string directory = GetDirectory(package);
        string library = FindLibrary(directory)
            ?? throw new AgentNodeException("Node.js, which runs the agents, is not installed.");
        RuntimeComponentFiles.MarkUsed(Path.Combine(directory, MarkerName));
        return library;
    }

    public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
    {
        if (ReadPackage() is not { } package)
            return Task.FromResult<RuntimeComponentInfo?>(
                new RuntimeComponentInfo(null, null, RuntimeComponentOrigin.Bundled)
            );
        string directory = GetDirectory(package);
        return Task.FromResult(
            FindLibrary(directory) is null ? null : new RuntimeComponentInfo(ReadMarker(directory), directory)
        );
    }

    // The worker runs on the version it was published with only, so there is no newer one to offer.
    public override async Task<RuntimeComponentRelease?> FindReleaseAsync(
        RuntimeComponentInfo? installed,
        HttpClient httpClient,
        CancellationToken cancellationToken
    )
    {
        if (installed is not null || ReadPackage() is not { } package)
            return null;
        using var request = new HttpRequestMessage(HttpMethod.Head, package.Url);
        using HttpResponseMessage response = await httpClient
            .SendAsync(request, cancellationToken)
            .ConfigureAwait(false);
        return response.IsSuccessStatusCode
            ? new RuntimeComponentRelease(null, response.Content.Headers.ContentLength)
            : null;
    }

    public override async Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
    {
        Package package = ReadPackage()
            ?? throw new InvalidOperationException("The agent worker has a library of its own.");
        string work = context.CreateWorkDirectory(_root);
        string archive = Path.Combine(work, "package.nupkg");
        await context
            .DownloadAsync(
                new RuntimeComponentDownload(package.Url)
                {
                    Checksum = RuntimeComponentChecksum.FromBase64(HashAlgorithmName.SHA512, package.Sha512),
                },
                archive,
                cancellationToken
            )
            .ConfigureAwait(false);
        string unpacked = Path.Combine(work, "package");
        await context.ExtractAsync(archive, unpacked, cancellationToken).ConfigureAwait(false);

        context.Report(RuntimeComponentInstallStage.Finishing);
        string node = Path.Combine(work, "node");
        Arrange(unpacked, node);
        await File.WriteAllTextAsync(
                Path.Combine(node, MarkerName),
                JsonSerializer.Serialize(new Marker(ReadNodeVersion(unpacked)), AgentJson.Options),
                cancellationToken
            )
            .ConfigureAwait(false);
        if (FindLibrary(node) is null)
            throw new RuntimeComponentException("The package has no libnode.")
            {
                Kind = RuntimeComponentFailureKind.Damaged,
            };

        string directory = GetDirectory(package);
        await context
            .MoveIntoPlaceAsync(
                node,
                directory,
                () => !context.IsReinstall && FindLibrary(directory) is not null,
                verify: null,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // With the versions that other versions of Beutl use: the user does not want any of it.
    public override Task UninstallAsync(CancellationToken cancellationToken) =>
        RuntimeComponentFiles.DeleteDirectoryAsync(_root, cancellationToken);

    public override Task CleanUpAsync(CancellationToken cancellationToken)
    {
        if (ReadPackage() is { } package)
            RuntimeComponentFiles.DeleteUnusedVersions(_root, GetDirectory(package), MarkerName, s_logger);
        return Task.CompletedTask;
    }

    private string GetDirectory(Package package) => Path.Combine(_root, package.FullName);

    private Package? ReadPackage()
    {
        string file = Path.Combine(_workerDirectory, PackageFileName);
        return File.Exists(file)
            ? JsonSerializer.Deserialize<Package>(File.ReadAllBytes(file), AgentJson.Options)
            : null;
    }

    private static string? FindLibrary(string directory) =>
        Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "libnode.*").FirstOrDefault() : null;

    // The library, and the licenses that go with it.
    private static void Arrange(string package, string directory)
    {
        Directory.CreateDirectory(directory);
        string runtimes = Path.Combine(package, "runtimes");
        IEnumerable<string> files = Directory.Exists(runtimes)
            ? Directory.EnumerateFiles(runtimes, "*", SearchOption.AllDirectories)
            : [];
        foreach (
            string file in files
                .Concat([Path.Combine(package, "LICENSE"), Path.Combine(package, "NOTICE.txt")])
                .Where(File.Exists)
                .ToArray()
        )
            File.Move(file, Path.Combine(directory, Path.GetFileName(file)));
    }

    // The package counts its own versions. Its title names that of Node.js: "Node.js 26.15.0 library (libnode) for osx-arm64".
    private static string? ReadNodeVersion(string package) =>
        Directory.EnumerateFiles(package, "*.nuspec").FirstOrDefault() is { } nuspec
        && XDocument.Load(nuspec).Descendants().FirstOrDefault(element => element.Name.LocalName == "title")
            is { } title
        && VersionInTitle().Match(title.Value) is { Success: true } match
            ? match.Groups[1].Value
            : null;

    [GeneratedRegex(@"^Node\.js (\d[\d.]*)")]
    private static partial Regex VersionInTitle();

    private static string? ReadMarker(string directory)
    {
        try
        {
            return JsonSerializer
                .Deserialize<Marker>(File.ReadAllBytes(Path.Combine(directory, MarkerName)), AgentJson.Options)
                ?.Version;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private sealed record Marker(string? Version);

    // The checksum is the one that NuGet keeps beside a package it has unpacked: SHA-512 in Base64.
    private sealed record Package(string Id, string Version, string Sha512)
    {
        public string FullName => $"{Id}.{Version}".ToLowerInvariant();
        public string Url => $"{PackageSource}/{Id.ToLowerInvariant()}/{Version.ToLowerInvariant()}/{FullName}.nupkg";
    }
}
