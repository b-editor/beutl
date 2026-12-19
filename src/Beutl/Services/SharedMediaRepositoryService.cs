using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

internal sealed record SharedMediaPushFailure(
    string Name,
    string Location,
    IReadOnlyList<string> Files,
    string Reason);

// Commits and pushes the media a project uses in its shared media folders, and pulls those folders when a project
// reports their files missing. One repository is operated on at a time for each folder.
internal sealed class SharedMediaRepositoryService : IDisposable
{
    private readonly GitInstallationLocator _installation;
    private readonly ILogger _logger = Log.CreateLogger<SharedMediaRepositoryService>();
    private readonly object _locationLock = new();
    private readonly Dictionary<string, SemaphoreSlim> _locationGates =
        new(StringComparer.FromComparison(PathBoundary.Comparison));
    private bool _disposed;

    public SharedMediaRepositoryService(GitInstallationLocator installation)
    {
        _installation = installation ?? throw new ArgumentNullException(nameof(installation));
    }

    public async Task<IReadOnlyList<SharedMediaPushFailure>> PublishAsync(
        IReadOnlyList<SharedMediaFileGroup> groups,
        string? projectRepositoryRoot,
        IProgress<string>? progress,
        CancellationToken ct,
        string? projectName = null)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var failures = new List<SharedMediaPushFailure>();
        foreach (SharedMediaFileGroup group in groups)
        {
            ct.ThrowIfCancellationRequested();
            SharedMediaPushFailure? failure = await PublishGroupAsync(
                    group,
                    projectRepositoryRoot,
                    projectName,
                    progress,
                    ct)
                .ConfigureAwait(false);
            if (failure is not null)
                failures.Add(failure);
        }

        return failures;
    }

    public void Dispose()
    {
        lock (_locationLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (SemaphoreSlim gate in _locationGates.Values)
                gate.Dispose();
            _locationGates.Clear();
        }
    }

    private async Task<SharedMediaPushFailure?> PublishGroupAsync(
        SharedMediaFileGroup group,
        string? projectRepositoryRoot,
        string? projectName,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            string key = NormalizeLocation(group.Location);
            SemaphoreSlim gate = GetLocationGate(key);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await PublishGroupCoreAsync(
                        group,
                        projectRepositoryRoot,
                        projectName,
                        progress,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not publish shared media folder {Name} at {Location}.",
                group.Name,
                group.Location);
            return new SharedMediaPushFailure(group.Name, group.Location, group.Files, ex.Message);
        }
    }

    private async Task<SharedMediaPushFailure?> PublishGroupCoreAsync(
        SharedMediaFileGroup group,
        string? projectRepositoryRoot,
        string? projectName,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        using SharedMediaRepository? repository = await SharedMediaRepository.OpenAsync(
                _installation,
                group.Location,
                cancellationToken)
            .ConfigureAwait(false);
        if (repository is null || !repository.IsRepositoryTop)
            return null;
        if (projectRepositoryRoot is not null
            && FilePathComparison.AreSameCanonicalPath(repository.RepositoryRoot, projectRepositoryRoot))
        {
            return null;
        }

        if (await repository.GetRemoteAsync(cancellationToken).ConfigureAwait(false) is null)
            return null;

        string message = $"Add media used by {projectName ?? "project"}";
        try
        {
            await repository.CommitFilesAsync(group.Files, message, cancellationToken).ConfigureAwait(false);
        }
        catch (GitIdentityRequiredException)
        {
            if (!await AdoptProjectIdentityAsync(repository, projectRepositoryRoot, cancellationToken)
                    .ConfigureAwait(false))
            {
                throw;
            }

            await repository.CommitFilesAsync(group.Files, message, cancellationToken).ConfigureAwait(false);
        }

        // The commit may have had nothing new to record while an earlier one still waits to go.
        RemoteOpResult result = await repository.PushAsync(progress, cancellationToken).ConfigureAwait(false);
        if (result is RemoteOpResult.Success)
            return null;

        return new SharedMediaPushFailure(
            group.Name,
            group.Location,
            group.Files,
            VersionControlTabViewModel.GetRemoteResultMessage(result));
    }

    private async Task<bool> AdoptProjectIdentityAsync(
        SharedMediaRepository media,
        string? projectRepositoryRoot,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectRepositoryRoot))
            return false;

        using SharedMediaRepository? projectRepository = await SharedMediaRepository.OpenAsync(
                _installation,
                projectRepositoryRoot,
                cancellationToken)
            .ConfigureAwait(false);
        if (projectRepository is null)
            return false;

        GitIdentity? identity = await projectRepository.GetIdentityAsync(cancellationToken)
            .ConfigureAwait(false);
        if (identity is null)
            return false;

        await media.SetLocalIdentityAsync(identity, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private SemaphoreSlim GetLocationGate(string key)
    {
        lock (_locationLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_locationGates.TryGetValue(key, out SemaphoreSlim? gate))
                _locationGates[key] = gate = new SemaphoreSlim(1, 1);
            return gate;
        }
    }

    private static string NormalizeLocation(string location)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
    }
}
