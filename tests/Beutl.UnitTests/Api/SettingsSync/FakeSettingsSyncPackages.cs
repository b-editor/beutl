using Beutl.Api.Services.SettingsSync;

namespace Beutl.UnitTests.Api.SettingsSync;

// The packages of one home in a test: what its installedPackages.json records, and the library of the account, which
// the homes of a test share. Processes on one home share one of these. The installed packages come back reversed on
// every other read, as nothing promises the order the file's entries are read in.
internal sealed class FakeSettingsSyncPackages(HashSet<string> library) : ISettingsSyncPackageSource
{
    private readonly object _gate = new();
    private readonly List<SettingsSyncEnvironmentPackage> _installed = [];
    private int _installedReads;
    private int _libraryRequests;

    // installedPackages.json cannot be read in full.
    public bool Unreadable { get; set; }

    // The server cannot be asked for the library.
    public bool LibraryFails { get; set; }

    // Awaited before the library answers, to hold a request open.
    public Func<Task>? BeforeLibraryAnswers { get; set; }

    public int InstalledReads
    {
        get
        {
            lock (_gate)
                return _installedReads;
        }
    }

    public int LibraryRequests => Volatile.Read(ref _libraryRequests);

    // Installs the package, or another version of it.
    public void Install(string name, string version = "1.0.0")
    {
        lock (_gate)
        {
            _installed.RemoveAll(package => StringComparer.OrdinalIgnoreCase.Equals(package.Name, name));
            _installed.Add(new SettingsSyncEnvironmentPackage(name, version));
        }
    }

    public void Uninstall(string name)
    {
        lock (_gate)
            _installed.RemoveAll(package => StringComparer.OrdinalIgnoreCase.Equals(package.Name, name));
    }

    public IReadOnlyList<SettingsSyncEnvironmentPackage>? GetInstalled()
    {
        lock (_gate)
        {
            int read = _installedReads++;
            if (Unreadable)
                return null;

            return read % 2 == 0 ? [.. _installed] : [.. Enumerable.Reverse(_installed)];
        }
    }

    public async Task<IReadOnlyCollection<string>> GetLibraryAsync(
        string accountId,
        CancellationToken cancellationToken
    )
    {
        Interlocked.Increment(ref _libraryRequests);
        if (BeforeLibraryAnswers is { } hold)
            await hold();

        if (LibraryFails)
            throw new SettingsSyncException(SettingsSyncErrorKind.Offline);

        lock (library)
            return [.. library];
    }
}
