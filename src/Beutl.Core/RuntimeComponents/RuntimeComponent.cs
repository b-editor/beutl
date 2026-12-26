namespace Beutl.RuntimeComponents;

/// <summary>When Beutl installs a <see cref="RuntimeComponent"/> without being asked to.</summary>
public enum RuntimeComponentAutoInstall
{
    /// <summary>Only the user installs it.</summary>
    Never,

    /// <summary>When something needs it and asks for it with <see cref="RuntimeComponentInstaller.Start"/>.</summary>
    WhenNeeded,

    /// <summary>When Beutl starts, or loads the extension that needs it, unless the user uninstalled it.</summary>
    AtStartup,
}

/// <summary>What open editors do again once a <see cref="RuntimeComponent"/> is installed.</summary>
public enum RuntimeComponentRefresh
{
    /// <summary>Nothing: no frame depends on it.</summary>
    None,

    /// <summary>They draw their frames, as those that were drawn without it can lack something.</summary>
    Frames,

    /// <summary>They also open their media, as a file that nothing else could open is shown as one that is offline.</summary>
    Media,
}

/// <summary>
/// Software that Beutl or one of its extensions needs and installs while it runs, as it does not ship it, such as FFmpeg: what it is,
/// what of it is installed, and how it is installed and removed.
/// </summary>
/// <remarks>
/// <see cref="RuntimeComponentManager.Register"/> makes the one <see cref="RuntimeComponentInstaller"/> that everything which needs the
/// software asks, and has the settings list it. The methods are called on threads of the pool, apart from
/// <see cref="FindInstalledAsync"/> and <see cref="FindObstacle"/>, which run where the installer is asked, such as on the UI thread.
/// </remarks>
public abstract class RuntimeComponent
{
    /// <summary>A short name that never changes, such as <c>ffmpeg</c>. It is saved, and no other component has the same.</summary>
    public abstract string Id { get; }

    /// <summary>The name people know the software by.</summary>
    public abstract string DisplayName { get; }

    // What it is for, in a few words, for the software of Beutl itself. That of an extension is shown with the name of the extension.
    internal virtual string? Purpose => null;

    // The name of its icon among the Fluent System Icons.
    internal virtual string IconName => "PuzzlePiece";

    /// <summary>
    /// Why it cannot be installed on this machine whatever is tried, or null when it can. Of the kind
    /// <see cref="RuntimeComponentFailureKind.Unsupported"/> where there is no build for the operating system and processor.
    /// </summary>
    public virtual RuntimeComponentFailure? FindObstacle() => null;

    /// <summary>When it is installed without being asked for.</summary>
    public virtual RuntimeComponentAutoInstall AutoInstall => RuntimeComponentAutoInstall.WhenNeeded;

    /// <summary>What open editors do again once it is installed.</summary>
    public virtual RuntimeComponentRefresh Refresh => RuntimeComponentRefresh.None;

    /// <summary>
    /// Whether a notification says that an installation nobody asked for failed. Not for software whose own part of the editor says it.
    /// </summary>
    public virtual bool NotifiesFailure => true;

    /// <summary>
    /// What of it is installed, or null when it is not. One that can be told at once is returned as a completed task. When this fails, it
    /// counts as not installed.
    /// </summary>
    public abstract Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken);

    /// <summary>
    /// What an installation would bring now, or null when that is not known. It may ask a server, and is only asked while the settings
    /// show the component.
    /// </summary>
    /// <param name="installed">What <see cref="FindInstalledAsync"/> found, to compare the version with.</param>
    /// <param name="httpClient">A client to ask the server with.</param>
    public virtual Task<RuntimeComponentRelease?> FindReleaseAsync(
        RuntimeComponentInfo? installed,
        HttpClient httpClient,
        CancellationToken cancellationToken
    ) => Task.FromResult<RuntimeComponentRelease?>(null);

    /// <summary>
    /// Installs it, over what is there if there is something. When it fails or is canceled, what was there before is still there.
    /// </summary>
    /// <param name="context">Reports the progress, and has what an installation usually takes: downloads, archives, a folder to work in.</param>
    public abstract Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken);

    /// <summary>Removes what <see cref="InstallAsync"/> installed.</summary>
    public virtual Task UninstallAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException($"{DisplayName} cannot be uninstalled.");

    /// <summary>
    /// Removes what earlier versions left behind and nothing uses any more. Beutl calls it once, some time after it started.
    /// </summary>
    public virtual Task CleanUpAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Who installed a <see cref="RuntimeComponent"/>.</summary>
public enum RuntimeComponentOrigin
{
    /// <summary>Beutl did, in a folder of its own. It can install it again and remove it.</summary>
    Beutl,

    /// <summary>
    /// A package manager did, such as Homebrew. Beutl can have it install the software again, but does not remove it, as other programs
    /// can use it too.
    /// </summary>
    PackageManager,

    /// <summary>It belongs to the operating system, or to a folder the user chose. An installation puts one of Beutl's own beside it.</summary>
    External,

    /// <summary>It came with this build of Beutl, so there is nothing to install or to remove.</summary>
    Bundled,
}

/// <summary>A <see cref="RuntimeComponent"/> that is installed.</summary>
/// <param name="Version">Its version as people write it, such as <c>8.1.4</c>, or null when it is not known.</param>
/// <param name="Directory">The folder it is in, which the settings open and measure, or null when there is none to show.</param>
/// <param name="Origin">Who installed it.</param>
public sealed record RuntimeComponentInfo(
    string? Version,
    string? Directory,
    RuntimeComponentOrigin Origin = RuntimeComponentOrigin.Beutl
)
{
    /// <summary>The name of the package manager that installed it.</summary>
    public string? Provider { get; init; }

    /// <summary>Whether an installation would change which one is used. Not where the user has named another folder for it.</summary>
    public bool CanInstall { get; init; } = true;

    // Whether nothing needs it any more, so that it is only offered to be removed.
    internal bool IsUnused { get; init; }
}

/// <summary>What an installation of a <see cref="RuntimeComponent"/> would bring.</summary>
/// <param name="Version">Its version, or null when it is not known.</param>
/// <param name="DownloadSize">How many bytes it downloads, or null when that is not known.</param>
/// <param name="IsUpdate">Whether it is newer than what is installed.</param>
public sealed record RuntimeComponentRelease(string? Version, long? DownloadSize, bool IsUpdate = false);
