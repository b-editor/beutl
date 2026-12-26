using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

// Suggests the packages other environments of the account use (#5195). Each environment lists its installed packages in
// its entry of "environments". After that document was read, this environment compares the others' lists with its own
// and tells which packages it could install. Nothing is installed or removed here.
internal sealed partial class SettingsSyncService
{
    private readonly ISettingsSyncPackageSource? _packages;

    // The account's library did not have these when this process asked, so it is not asked for them again. Kept in
    // memory only: a package that joins the library later is suggested after a restart. Guarded by _gate.
    private readonly HashSet<string> _outsideLibrary = new(StringComparer.OrdinalIgnoreCase);

    // The account _outsideLibrary is about. Guarded by _gate.
    private string? _outsideLibraryAccountId;

    // Whether "environments" was read since the last look: only then can the other environments' packages, or the ones
    // installed here, have changed. Guarded by _gate.
    private bool _suggestionsDue;

    // Raised with the names of the packages to suggest: each is listed by another environment, is in the account's
    // library, is not installed here and was not suggested before. Raised once per new set, on the thread the cycle
    // runs on.
    public event EventHandler<IReadOnlyList<string>>? PackagesSuggested;

    // The packages installed here as this environment's entry lists them. Null when they are not known, which leaves
    // the entry's list as it is.
    private IReadOnlyList<SettingsSyncEnvironmentPackage>? InstalledPackages()
    {
        try
        {
            return _packages?.GetInstalled();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the installed packages for settings sync.");
            return null;
        }
    }

    private void OnEnvironmentsRead()
    {
        lock (_gate)
            _suggestionsDue = true;
    }

    // Looks for packages to suggest when "environments" was read since the last look, and raises PackagesSuggested for
    // the new ones. The library is asked for only when a candidate is neither known to this home nor known to be outside
    // the library. A look that fails is logged and waits for the next read of "environments"; it never fails a cycle.
    private async Task SuggestPackagesAsync(SettingsSyncAccount? account, CancellationToken cancellationToken)
    {
        // While nobody listens, as before the app subscribes, the look stays owed: a set must not be used up unseen.
        if (_packages is not { } source || account is null || PackagesSuggested is null)
            return;

        lock (_gate)
        {
            if (!_suggestionsDue)
                return;

            _suggestionsDue = false;
        }

        try
        {
            JsonObject? environments = _store.Locked(() =>
                CanSync(_store.ReadState(), account)
                    ? _store.ReadDocument(SettingsSyncEnvironmentsDocument.DocumentName)?.Content
                    : null
            );
            if (environments is null || InstalledPackages() is not { } installed)
                return;

            HashSet<string> here = new(installed.Select(package => package.Name), StringComparer.OrdinalIgnoreCase);
            // A package is told by its name: another version of one installed here is not a suggestion.
            string[] elsewhere =
            [
                .. SettingsSyncEnvironmentsDocument
                    .Read(environments, _environment.Id)
                    .Where(environment => !environment.IsThisEnvironment)
                    .SelectMany(environment => environment.Packages)
                    .Select(package => package.Name)
                    .Where(name => !here.Contains(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase),
            ];

            string[] candidates = _store.Locked(() =>
            {
                SettingsSyncSuggestedPackagesFile file = _store.ReadSuggestedPackages();
                // What is installed here is known from now on, also after it is removed.
                if (Remember(file, account.Id, here).Length > 0)
                    _store.WriteSuggestedPackages(file);

                return Unknown(file, account.Id, elsewhere);
            });
            lock (_gate)
            {
                if (_outsideLibraryAccountId == account.Id)
                    candidates = [.. candidates.Where(name => !_outsideLibrary.Contains(name))];
            }

            if (candidates.Length == 0)
                return;

            HashSet<string> library = new(
                await source.GetLibraryAsync(account.Id, cancellationToken).ConfigureAwait(false),
                StringComparer.OrdinalIgnoreCase
            );
            // The answer may arrive after the app quit, when nobody would see the suggestion. It is the library of the
            // account that asked, which may have signed out since.
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _account)?.Id != account.Id)
                return;

            lock (_gate)
            {
                if (_outsideLibraryAccountId != account.Id)
                {
                    _outsideLibraryAccountId = account.Id;
                    _outsideLibrary.Clear();
                }

                _outsideLibrary.UnionWith(candidates.Where(name => !library.Contains(name)));
            }

            string[] found = [.. candidates.Where(library.Contains)];
            if (found.Length == 0)
                return;

            // Read again under the lock: another process on the home may have suggested them while this one asked.
            string[] suggested = _store.Locked(() =>
            {
                if (!CanSync(_store.ReadState(), account))
                    return [];

                SettingsSyncSuggestedPackagesFile file = _store.ReadSuggestedPackages();
                string[] added = Remember(file, account.Id, found);
                if (added.Length > 0)
                    _store.WriteSuggestedPackages(file);

                return added;
            });
            if (suggested.Length > 0)
                PackagesSuggested?.Invoke(this, suggested);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not look for packages that other environments use.");
        }
    }

    // The names the file does not have for the account, in their order.
    private static string[] Unknown(SettingsSyncSuggestedPackagesFile file, string accountId, IEnumerable<string> names)
    {
        HashSet<string> known = new(file.Accounts.GetValueOrDefault(accountId) ?? [], StringComparer.OrdinalIgnoreCase);
        return [.. names.Where(name => !known.Contains(name))];
    }

    // Adds the names the file does not have for the account, and returns them.
    private static string[] Remember(
        SettingsSyncSuggestedPackagesFile file,
        string accountId,
        IEnumerable<string> names
    )
    {
        string[] added = [.. Unknown(file, accountId, names).Order(StringComparer.OrdinalIgnoreCase)];
        if (added.Length == 0)
            return added;

        if (!file.Accounts.TryGetValue(accountId, out List<string>? known))
            file.Accounts[accountId] = known = [];

        known.AddRange(added);
        return added;
    }
}
