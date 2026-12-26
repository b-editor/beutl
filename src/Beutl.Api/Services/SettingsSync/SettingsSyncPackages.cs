using Beutl.Api.Clients;
using Beutl.Api.Objects;
using NuGet.Packaging.Core;

namespace Beutl.Api.Services.SettingsSync;

// A package an environment has installed, as its entry in the "environments" document lists it (#5195).
internal sealed record SettingsSyncEnvironmentPackage(string Name, string Version);

// The packages settings sync lists for this environment and suggests from the others: the home's installed packages and
// the account's library, or fakes in tests.
internal interface ISettingsSyncPackageSource
{
    // The packages installedPackages.json records, in any order. Null when they are not known, such as when the file
    // could not be read in full: the list the cloud has then stays, and nothing is suggested.
    IReadOnlyList<SettingsSyncEnvironmentPackage>? GetInstalled();

    // The names of the packages in the account's library. Throws when the account is not the one signed in, or when the
    // server cannot be asked.
    Task<IReadOnlyCollection<string>> GetLibraryAsync(string accountId, CancellationToken cancellationToken);
}

// suggestedPackages.json: the packages this home does not suggest any more, by account. Those are the ones it has
// suggested, and the ones it has had installed, so that removing a package here does not bring a suggestion to install
// it again. The file stays when sync is turned off, and never syncs.
internal sealed class SettingsSyncSuggestedPackagesFile
{
    public Dictionary<string, List<string>> Accounts { get; set; } = new(StringComparer.Ordinal);
}

// The app's packages: the home's installedPackages.json and the library of the signed-in account.
internal sealed class ApiSettingsSyncPackageSource(BeutlApiApplication app) : ISettingsSyncPackageSource
{
    // As many as the Library page asks for at a time.
    internal const int PageSize = 30;

    public IReadOnlyList<SettingsSyncEnvironmentPackage>? GetInstalled()
    {
        // The file, not what this process loaded: another Beutl on the home or the package tool may have changed it, and
        // every process on the home has to list the same packages.
        if (
            !app.GetResource<InstalledPackageRepository>().TryGetCompleteProfilePackages(out PackageIdentity[] packages)
        )
            return null;

        // One per package: the newest version, should the file hold several.
        return
        [
            .. packages
                .GroupBy(package => package.Id, StringComparer.OrdinalIgnoreCase)
                .Select(versions => versions.MaxBy(package => package.Version)!)
                .Select(package => new SettingsSyncEnvironmentPackage(
                    package.Id,
                    package.Version.ToNormalizedString()
                )),
        ];
    }

    public async Task<IReadOnlyCollection<string>> GetLibraryAsync(
        string accountId,
        CancellationToken cancellationToken
    )
    {
        // Every page is bound to the user, so a request made after another account signed in fails instead of answering
        // with that account's library.
        AuthenticatedUser? user = app.AuthenticatedUser.Value;
        if (user is null || user.Profile.Id != accountId)
            throw new SettingsSyncException(SettingsSyncErrorKind.SignedOut);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int start = 0; ; )
        {
            int from = start;
            AcquirePackageResponse[] page = (
                await app.SendAuthenticatedAsync(
                        (_, token) => app.Library.GetLibrary(token, from, PageSize),
                        cancellationToken,
                        user
                    )
                    .ConfigureAwait(false)
            ).Value;
            int known = names.Count;
            foreach (AcquirePackageResponse item in page)
            {
                names.Add(item.Package.Name);
                // A package this sync goes on to install is shown by its name from the start.
                PackageDisplayNames.Default.Remember(item.Package.Name, item.Package.DisplayName);
            }

            // A short page is the last one. A full page that brings nothing new would otherwise be asked for forever.
            if (page.Length < PageSize || names.Count == known)
                return names;

            start += page.Length;
        }
    }
}
