using System.Net;
using Beutl.Configuration;
using Microsoft.Extensions.Logging;
using NuGet.Packaging.Core;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using Refit;

namespace Beutl.Api.Services;

// What one round of automatic extension updates did, for a caller that follows it up.
internal sealed class ExtensionUpdateRound
{
    private int _failed;

    // Called before an update that is not ready yet starts to download.
    public Action? Downloading { get; init; }

    // Whether the store or a download failed in a way that may pass, so that trying again soon is worth it.
    public bool FailedTransiently => Volatile.Read(ref _failed) != 0;

    internal void Report(Exception failure)
    {
        for (Exception? ex = failure; ex != null; ex = ex.InnerException)
        {
            if (IsTransient(ex))
            {
                Volatile.Write(ref _failed, 1);
                return;
            }
        }
    }

    // A package the store does not have, or refuses, stays so however soon it is asked for again.
    private static bool IsTransient(Exception ex) => ex switch
    {
        ApiException api => IsTransient(api.StatusCode),
        HttpRequestException request => request.StatusCode is not { } status || IsTransient(status),
        FatalProtocolException or OperationCanceledException or TimeoutException or IOException
            or System.Net.Sockets.SocketException => true,
        _ => false,
    };

    private static bool IsTransient(HttpStatusCode status)
        => status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;
}

public sealed partial class PackageManager
{
    internal async Task<(int Staged, IReadOnlyList<PackageUpdate> Remaining)> StageExtensionUpdatesAsync(
        NuGetVersion host, bool appUpdate, CancellationToken cancellationToken, IReadOnlyList<PackageIdentity>? packages = null,
        ExtensionUpdateRound? round = null)
    {
        UpdateConfig policy = _updateConfig;
        if (!policy.ShouldUpdateExtensions(appUpdate)) return (0, []);

        using var lifetime = apiApplication.CreateLifetimeLinkedTokenSource(cancellationToken);
        CancellationToken token = lifetime.Token;
        if (packages == null)
        {
            using var lease = await apiApplication.Lock.LockAsync(token);
            packages = [.. installedPackageRepository.GetLocalPackages()];
        }
        var checkedPackages = packages.ToLookup(p => p.Id, StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<PackageUpdate> available = await CheckUpdatesForHost(host, token, packages, round is null ? null : round.Report).ConfigureAwait(false);
        int staged = 0;
        var remaining = new List<PackageUpdate>();
        var queue = apiApplication.GetResource<PackageChangesQueue>();
        foreach (PackageUpdate update in available)
        {
            token.ThrowIfCancellationRequested();
            string name = update.Package.Name;
            if (update.Package.Tags.Value.GetPackageKind() == PackageKind.Extension
                && checkedPackages[name].MaxBy(p => p.Version) is { } installed
                && update.NewVersion.CanInstall(installed.Version, host))
            {
                try
                {
                    NuGetVersion version = NuGetVersion.Parse(update.NewVersion.Version.Value);
                    bool IsCurrent() => policy.ShouldUpdateExtensions(appUpdate) && queue.AllowsUpdate(installed, version)
                        && installed.Equals(installedPackageRepository.GetLatestLocalPackage(name));
                    var result = await apiApplication.GetResource<PackageInstaller>()
                        .StageExtensionUpdateAsync(installed, update.NewVersion, host, appUpdate, token, IsCurrent, round?.Downloading).ConfigureAwait(false);
                    _logger.LogInformation("Automatic update of {Package} to {Version} for Beutl {Host}: {Result}", name, version, host, result);
                    if (result == ExtensionUpdateStageResult.Ready) staged++;
                    if (result != ExtensionUpdateStageResult.RequiresLicenseAcceptance) continue;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not prepare the update of {Package} for Beutl {Host}.", name, host);
                    round?.Report(ex);
                }
            }
            remaining.Add(update);
        }
        return (policy.ShouldUpdateExtensions(appUpdate) ? staged : 0, remaining);
    }
}
