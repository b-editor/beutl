using System.Security.Cryptography;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Speech;

// The files of a model for speech. Each one is pinned to a revision of its publisher and checked.
internal abstract class SpeechModelComponent : RuntimeComponent
{
    private const string MarkerName = "beutl-speech.json";
    private static readonly ILogger s_logger = Log.CreateLogger<SpeechModelComponent>();
    private readonly string _root;

    protected SpeechModelComponent(string homeDirectory, string folder)
    {
        _root = Path.Combine(HomeLayout.GetPath(homeDirectory, HomeLayout.SpeechModels), folder);
    }

    protected abstract IReadOnlyList<SpeechModelFile> Files { get; }

    protected abstract string Version { get; }

    public long DownloadSize => Files.Sum(static file => file.Size);

    // Makes what runs of what was downloaded.
    protected virtual Task PrepareAsync(RuntimeComponentInstallContext context, string work, string finished, CancellationToken cancellationToken)
        => Task.CompletedTask;

    public override RuntimeComponentRefresh Refresh => RuntimeComponentRefresh.None;

    private string Folder => Path.Combine(_root, Version);

    // The marker is written last.
    public string? InstalledDirectory => File.Exists(Path.Combine(Folder, MarkerName)) ? Folder : null;

    public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
        => Task.FromResult(InstalledDirectory is { } directory ? new RuntimeComponentInfo(Version, directory) : null);

    public override Task<RuntimeComponentRelease?> FindReleaseAsync(
        RuntimeComponentInfo? installed, HttpClient httpClient, CancellationToken cancellationToken)
        => Task.FromResult<RuntimeComponentRelease?>(new RuntimeComponentRelease(Version, DownloadSize));

    public override async Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
    {
        string work = context.CreateWorkDirectory(_root);
        string finished = Path.Combine(work, "models");
        Directory.CreateDirectory(finished);
        context.TotalDownloadSize = DownloadSize;
        foreach (SpeechModelFile file in Files)
        {
            await context.DownloadAsync(
                new RuntimeComponentDownload(file.Url) { Size = file.Size, Checksum = RuntimeComponentChecksum.FromHex(HashAlgorithmName.SHA256, file.Sha256) },
                Path.Combine(finished, file.Name), cancellationToken).ConfigureAwait(false);
        }

        await PrepareAsync(context, work, finished, cancellationToken).ConfigureAwait(false);
        context.Report(RuntimeComponentInstallStage.Finishing);
        await File.WriteAllTextAsync(Path.Combine(finished, MarkerName), "{}", cancellationToken).ConfigureAwait(false);
        await context.MoveIntoPlaceAsync(
            finished, Folder, () => !context.IsReinstall && InstalledDirectory != null, verify: null, cancellationToken).ConfigureAwait(false);
    }

    public override Task UninstallAsync(CancellationToken cancellationToken)
        => RuntimeComponentFiles.DeleteDirectoryAsync(_root, cancellationToken);

    public override Task CleanUpAsync(CancellationToken cancellationToken)
    {
        RuntimeComponentFiles.DeleteUnusedVersions(_root, Folder, MarkerName, s_logger);
        return Task.CompletedTask;
    }
}

// One that writes languages down.
internal abstract class TranscriptionModelComponent(string homeDirectory, string folder) : SpeechModelComponent(homeDirectory, folder)
{
    internal override string IconName => "TextQuote";

    public abstract SpeechTranscriber CreateTranscriber(string directory, string language);
}

internal sealed record SpeechModelFile(string Url, string Name, long Size, string Sha256);
