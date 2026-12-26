using Beutl.RuntimeComponents;

namespace Beutl.UnitTests.Core.RuntimeComponents;

// Software that is a file in a folder of its own.
internal sealed class FakeComponent(string directory, string id = "fake") : RuntimeComponent
{
    public string Directory { get; } = directory;

    public string FilePath => Path.Combine(Directory, "installed.txt");

    public bool IsInstalled => File.Exists(FilePath);

    public override string Id { get; } = id;

    public override string DisplayName => Name;

    public RuntimeComponentAutoInstall When { get; init; } = RuntimeComponentAutoInstall.WhenNeeded;

    public override RuntimeComponentAutoInstall AutoInstall => When;

    public RuntimeComponentRefresh Affects { get; init; }

    public override RuntimeComponentRefresh Refresh => Affects;

    public string Name { get; init; } = "Fake";

    public string? For { get; init; }

    internal override string? Purpose => For;

    public string Icon { get; init; } = "PuzzlePiece";

    internal override string IconName => Icon;

    public RuntimeComponentRelease? Release { get; set; }

    public RuntimeComponentInfo? Found { get; set; }

    public RuntimeComponentFailure? Obstacle { get; init; }

    // Waited for before it is told whether the software is there, as for one that a program has to be asked about.
    public Task Looking { get; set; } = Task.CompletedTask;

    public Func<RuntimeComponentInstallContext, CancellationToken, Task>? Installing { get; set; }

    public Func<Task>? Uninstalling { get; set; }

    public int Installations;

    public int CleanUps;

    public override RuntimeComponentFailure? FindObstacle() => Obstacle;

    public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken) =>
        Looking.IsCompletedSuccessfully ? Task.FromResult(Find()) : LookAsync();

    private async Task<RuntimeComponentInfo?> LookAsync()
    {
        await Looking;
        return Find();
    }

    private RuntimeComponentInfo? Find() => Found ?? (IsInstalled ? new RuntimeComponentInfo("1.0", Directory) : null);

    public override Task<RuntimeComponentRelease?> FindReleaseAsync(
        RuntimeComponentInfo? installed,
        HttpClient httpClient,
        CancellationToken cancellationToken
    ) => Task.FromResult(Release);

    public override async Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Installations);
        if (Installing is { } installing)
            await installing(context, cancellationToken);
        Put();
    }

    public void Put()
    {
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(FilePath, "x");
    }

    public override async Task UninstallAsync(CancellationToken cancellationToken)
    {
        if (Uninstalling is { } uninstalling)
            await uninstalling();
        await RuntimeComponentFiles.DeleteDirectoryAsync(Directory, cancellationToken);
    }

    public override Task CleanUpAsync(CancellationToken cancellationToken)
    {
        CleanUps++;
        return Task.CompletedTask;
    }
}
