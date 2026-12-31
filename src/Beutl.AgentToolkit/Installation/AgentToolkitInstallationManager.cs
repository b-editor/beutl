namespace Beutl.AgentToolkit.Installation;

internal enum AgentToolkitInstallationState
{
    UpToDate,
    Outdated,

    // The folder is not there, as when its drive is disconnected.
    FolderMissing,
}

// An installation as it is on the disk now, with what is left of what it installed.
internal sealed record AgentToolkitInstallationStatus(
    AgentToolkitInstallation Installation,
    bool HasSkills,
    bool HasSubagents,
    bool HasMcp,
    AgentToolkitInstallationState State)
{
    // This build ships something newer than what is installed. An Outdated installation without it only differs in the
    // optional skills, which a setting turned on or off since.
    public bool IsBehindBundle { get; init; }
}

// What an install writes for the agent of Target.
internal sealed record AgentToolkitInstallRequest(AgentToolkitTarget Target)
{
    public bool InstallSkills { get; init; } = true;

    public bool InstallSubagents { get; init; } = true;

    public bool InstallMcp { get; init; } = true;

    // Null when no server was found, and nothing is registered then.
    public AgentToolkitMcpServerCommand? McpServer { get; init; }

    public IReadOnlySet<string> OptionalGroups { get; init; } = AgentToolkitOptionalGroups.None;
}

internal sealed record AgentToolkitInstallReport(
    IReadOnlyList<string> InstalledFiles,
    IReadOnlyList<BackedUpFile> BackedUpFiles,
    IReadOnlyList<string> RemovedFiles,
    ManualMcpEdit? ManualMcpEdit,
    IReadOnlyList<string> CliErrors,
    bool McpServerMissing,
    bool McpBlockedByRelativeCodexHome);

// The places of an installation, null where it has nothing.
internal sealed record AgentToolkitDestinations(string? Skills, string? Subagents, string? Mcp)
{
    // What other installations use too, and so stays.
    public IReadOnlyList<string> Shared { get; init; } = [];
}

// ManualRemoval is a configuration file to edit by hand, which Beutl does not rewrite.
internal sealed record AgentToolkitUninstallReport(
    int RemovedFileCount, IReadOnlyList<string> KeptFiles, bool RemovedMcp, string? ManualRemoval, IReadOnlyList<string> CliErrors);

/// <summary>
/// Installs the toolkit for agents, and keeps the record of where each installation is, whether it is what this build
/// ships, and what to remove.
/// </summary>
internal sealed class AgentToolkitInstallationManager
{
    // The settings page and the startup notice of any window change the one manifest, so they take turns.
    private static readonly SemaphoreSlim s_gate = new(1, 1);

    private readonly Lazy<IReadOnlyList<AgentToolkitAsset>> _assets = new(BundledAgentToolkitAssets.Load);

    public string ManifestPath { get; init; } = AgentToolkitInstallManifestStore.GetDefaultPath();

    public IReadOnlyList<AgentToolkitAsset> Assets
    {
        get => _assets.Value;
        init => _assets = new Lazy<IReadOnlyList<AgentToolkitAsset>>(value);
    }

    // The folder of the global scope.
    public string UserProfile { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // The profile whose editors the registered server finds.
    public string BeutlHome { get; init; } = GetBeutlHome();

    // Decides which agent an unrecorded installation in a folder of several agents is shown as.
    public string? PreferredAgentId { get; init; }

    // Whether installs of earlier versions, which recorded no MCP registrations, are expected to have made them.
    public bool ExpectsUnrecordedMcp { get; init; } = true;

    public Func<McpCliCommand, Task<McpCliResult>> RunMcpCli { get; init; } = command => McpCliRunner.RunAsync(command);

    // The server discovers the editors of this profile through BEUTL_HOME and authenticates to
    // them itself, so the agent config never holds a process-specific URL or the bearer token.
    // Absolute, because the agent host starts the server from a working directory of its own.
    // The server reads no settings, so the entry also names the optional skills it is to serve.
    private static Dictionary<string, string> GetMcpServerEnvironment(string beutlHome, IReadOnlySet<string> optionalGroups)
    {
        var environment = new Dictionary<string, string> { [BeutlEnvironment.HomeVariable] = beutlHome };
        if (optionalGroups.Count > 0)
            environment[AgentToolkitOptionalGroups.EnvironmentVariable] = AgentToolkitOptionalGroups.Format(optionalGroups);
        return environment;
    }

    private static string GetBeutlHome() => Path.GetFullPath(BeutlEnvironment.GetHomeDirectoryPath());

    // The command that registers the server with an agent whose registrations only its CLI changes.
    public McpCliCommand? BuildRegistration(
        AgentToolkitTarget target, AgentToolkitMcpServerCommand server, IReadOnlySet<string> optionalGroups)
        => AgentMcpCliCommands.BuildStdio(
            target.AgentId, target.Scope, AgentToolkitInstallOptions.DefaultServerName,
            server.Command, server.Arguments, GetMcpServerEnvironment(BeutlHome, optionalGroups));

    // Where an install for the agent goes, in the global scope under UserProfile.
    public AgentToolkitTarget Resolve(
        string agentId, AgentInstallScope scope, string projectRoot = "", AgentToolkitOverrides? overrides = null)
        => AgentToolkitTarget.Resolve(agentId, scope, projectRoot, overrides ?? new AgentToolkitOverrides(), UserProfile);

    public AgentToolkitTarget GetTarget(AgentToolkitInstallation installation)
        => Resolve(installation.AgentId, installation.Scope, installation.Root, new AgentToolkitOverrides(
            installation.Skills?.Directory, installation.Subagents?.Directory,
            installation.McpConfigFileName, installation.McpServersPropertyName));

    // optionalGroups are the ones the settings turn on now.
    public IReadOnlyList<AgentToolkitInstallationStatus> List(IReadOnlySet<string> optionalGroups)
        => LoadManifest() is { } manifest
            ? [.. manifest.Installations!.Select(installation => Describe(manifest, installation, optionalGroups)).OfType<AgentToolkitInstallationStatus>()]
            : [];

    // The manifest with every installation and registration in it, whichever version wrote it.
    private AgentToolkitInstallManifest? LoadManifest()
    {
        if (AgentToolkitInstallManifestStore.Load(ManifestPath) is not { } manifest)
            return null;

        // Earlier versions recorded a file by the way it was written, which can lead through a link.
        manifest = manifest with { Files = [.. manifest.Files.Select(file => file with { Path = ResolvePath(file.Path) })] };

        // Without the unrecorded registrations, an update would leave their old entries, which hold a token, where they are.
        bool outdated = AgentToolkitInstallManifestStore.IsMcpLayoutOutdated(manifest);
        bool emptyTargets = manifest.McpTargets is { Count: 0 };
        if (manifest.McpTargets is null && outdated)
        {
            manifest = manifest with
            {
                McpTargets = AgentToolkitInstallationFinder.FindUnrecordedMcp(manifest, UserProfile, ExpectsUnrecordedMcp),
            };
        }

        var installations = AgentToolkitInstallationFinder.Find(manifest, PreferredAgentId, UserProfile);
        // Older installers saved an empty list at layout zero after a failed registration.
        // Recover the request on the existing rows without inventing another installation.
        if (emptyTargets && outdated && !installations.Any(item => item.McpPending))
        {
            installations = [.. installations.Select(item => SupportsMcp(GetTarget(item))
                ? item with { McpPending = true, McpLocation = null }
                : item)];
        }

        return WithoutReplacedMcp(manifest with { Installations = installations });
    }

    // Another profile that installs for the same agent writes over the entry of this one, whose manifest does not hear
    // of it. The entry is not this profile's any more then, to update or to remove, until it is installed again.
    private AgentToolkitInstallManifest WithoutReplacedMcp(AgentToolkitInstallManifest manifest)
    {
        foreach (AgentToolkitInstallation installation in manifest.Installations!)
        {
            if (FindMcpTarget(manifest, installation) is { } mcp && IsReplaced(mcp, GetTarget(installation)))
            {
                manifest = manifest with
                {
                    McpTargets = [.. manifest.McpTargets!.Where(target => target != mcp)],
                    Installations =
                    [
                        .. manifest.Installations!.Select(other =>
                            AgentToolkitInstallManifestStore.PathComparer.Equals(other.McpLocation, mcp.Location)
                                ? other with { McpLocation = null, McpPending = false } : other)
                    ],
                };
            }
        }

        return manifest;
    }

    // The entry names the profile it is for. One whose folder is gone is of a profile that was moved, such as this one.
    private bool IsReplaced(InstalledMcpTarget mcp, AgentToolkitTarget target)
    {
        if (McpEntryReader.ReadBeutlHome(mcp, target, UserProfile) is not { } home
            || !Path.IsPathFullyQualified(home)
            || AgentToolkitInstallManifestStore.PathComparer.Equals(home, BeutlHome))
        {
            return false;
        }

        // Anyone who changes a project writes its file. Windows signs in to a share that it is only asked about, so one
        // is taken for another profile's as it is.
        bool isShare = OperatingSystem.IsWindows() && home[1] != Path.VolumeSeparatorChar;
        return isShare || (Directory.Exists(home) && !AgentToolkitInstallationFinder.IsSamePath(home, BeutlHome));
    }

    private static bool SupportsMcp(AgentToolkitTarget target) => target.CanRegisterMcp || target.HasRelativeCodexHome;

    // Null when nothing is left of it: its files were removed by hand.
    private AgentToolkitInstallationStatus? Describe(
        AgentToolkitInstallManifest manifest, AgentToolkitInstallation installation, IReadOnlySet<string> optionalGroups)
    {
        if (!Directory.Exists(installation.Root))
        {
            return new AgentToolkitInstallationStatus(
                installation, installation.Skills is not null, installation.Subagents is not null,
                installation.McpLocation is not null, AgentToolkitInstallationState.FolderMissing);
        }

        InstalledFileRecord[] skills = GetFiles(manifest, installation, installation.Skills, AgentToolkitAssetKind.Skill);
        InstalledFileRecord[] subagents = GetFiles(manifest, installation, installation.Subagents, AgentToolkitAssetKind.Subagent);
        InstalledMcpTarget? mcp = FindMcpTarget(manifest, installation);
        if (skills.Length == 0 && subagents.Length == 0 && mcp is null)
            return null;

        bool behind = installation.McpPending || mcp is { Layout: < AgentToolkitInstallManifest.CurrentMcpLayout }
                      || (skills.Length > 0 && IsBehind(installation, installation.Skills!, AgentToolkitAssetKind.Skill, skills))
                      || (subagents.Length > 0
                          && IsBehind(installation, installation.Subagents!, AgentToolkitAssetKind.Subagent, subagents));
        bool otherSkills = skills.Length > 0
                           && !GetOptionalGroups(installation, installation.Skills!, skills).SetEquals(optionalGroups);
        return new AgentToolkitInstallationStatus(
            installation, skills.Length > 0, subagents.Length > 0, mcp is not null,
            behind || otherSkills ? AgentToolkitInstallationState.Outdated : AgentToolkitInstallationState.UpToDate)
        {
            IsBehindBundle = behind,
        };
    }

    // Compares what an installation took with the same part of what this build ships: a change to an optional group it
    // left out asks for no update.
    private bool IsBehind(
        AgentToolkitInstallation installation, InstalledAssets installed, AgentToolkitAssetKind kind, InstalledFileRecord[] files)
    {
        AgentToolkitAsset[] offered =
        [
            .. Assets.Where(asset => asset.Kind == kind).Offered(GetOptionalGroups(installation, installed, files))
        ];
        if (installed.Hash is { } hash)
            return hash != AgentToolkitInstallManifestStore.ComputeAssetsHash(offered);

        SubagentFileFormat format = AgentCatalog.Find(installation.AgentId)?.SubagentFormat ?? SubagentFileFormat.Markdown;
        string directory = TryGetDirectory(installation.Root, installed.Directory) ?? "";
        Dictionary<string, string> current = offered
            .Select(asset => AgentToolkitInstaller.Render(asset, format))
            .ToDictionary(
                file => Path.GetFullPath(Path.Combine(directory, file.RelativePath)),
                file => AgentToolkitInstallManifestStore.ComputeContentHash(file.Content),
                AgentToolkitInstallManifestStore.PathComparer);
        return current.Any(expected => !files.Any(file =>
                   AgentToolkitInstallManifestStore.PathComparer.Equals(file.Path, expected.Key)
                   && string.Equals(file.Sha256, expected.Value, StringComparison.OrdinalIgnoreCase)))
               // An update removes a file that is no longer shipped, unless it was edited.
               || files.Any(file => !current.ContainsKey(file.Path) && AgentToolkitInstallManifestStore.IsUnedited(file) == true);
    }

    private IReadOnlySet<string> GetOptionalGroups(
        AgentToolkitInstallation installation, InstalledAssets installed, InstalledFileRecord[] files)
    {
        if (installed.Hash is not null)
            return (installed.OptionalGroups ?? []).ToHashSet(StringComparer.Ordinal);

        string directory = TryGetDirectory(installation.Root, installed.Directory) ?? "";
        HashSet<string> paths = files.Select(file => file.Path).ToHashSet(AgentToolkitInstallManifestStore.PathComparer);
        return Assets
            .Where(asset => asset.OptionalGroup is not null
                            && paths.Contains(Path.GetFullPath(Path.Combine(directory, asset.RelativePath))))
            .Select(asset => asset.OptionalGroup!)
            .ToHashSet(StringComparer.Ordinal);
    }

    public Task<AgentToolkitInstallReport> UpdateAsync(
        AgentToolkitInstallationStatus status, AgentToolkitMcpServerCommand? mcpServer, IReadOnlySet<string> optionalGroups)
        => ChangeAsync(() => InstallCoreAsync(CreateUpdate(status, status.Installation, mcpServer, optionalGroups)));

    public Task<AgentToolkitInstallReport> InstallAsync(AgentToolkitInstallRequest request)
        => ChangeAsync(() => InstallCoreAsync(request));

    // Goes on in root with an installation whose folder was moved there or renamed, and brings it up to date.
    public Task<AgentToolkitInstallReport> RelocateAsync(
        AgentToolkitInstallationStatus status, string root, AgentToolkitMcpServerCommand? mcpServer,
        IReadOnlySet<string> optionalGroups)
        => ChangeAsync(() =>
        {
            root = Path.GetFullPath(root);
            if (LoadManifest() is { } manifest)
                AgentToolkitInstallManifestStore.Save(ManifestPath, Relocate(manifest, status.Installation.Root, root));
            return InstallCoreAsync(CreateUpdate(status, status.Installation with { Root = root }, mcpServer, optionalGroups));
        });

    private AgentToolkitInstallRequest CreateUpdate(
        AgentToolkitInstallationStatus status, AgentToolkitInstallation installation,
        AgentToolkitMcpServerCommand? mcpServer, IReadOnlySet<string> optionalGroups)
    {
        AgentToolkitTarget target = GetTarget(installation);
        // Another profile can have installed since the status was read.
        bool isReplaced = installation.McpLocation is { } location
                          && IsReplaced(new InstalledMcpTarget(location, !target.UseCliForMcp, 0), target);
        return new AgentToolkitInstallRequest(target)
        {
            InstallSkills = status.HasSkills,
            InstallSubagents = status.HasSubagents,
            InstallMcp = !isReplaced && (status.HasMcp || status.Installation.McpPending),
            McpServer = mcpServer,
            OptionalGroups = optionalGroups,
        };
    }

    private static async Task<T> ChangeAsync<T>(Func<Task<T>> change)
    {
        await s_gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(change).ConfigureAwait(false);
        }
        finally
        {
            s_gate.Release();
        }
    }

    // Everything recorded in the folder moved with it, whichever agent it is for, so that the files are still told from
    // the ones the user edited. What was already recorded in the new folder comes first.
    private static AgentToolkitInstallManifest Relocate(AgentToolkitInstallManifest manifest, string oldRoot, string newRoot)
    {
        // The files and registrations are recorded by their canonical paths.
        string from = ResolvePath(oldRoot), to = ResolvePath(newRoot);
        StringComparer paths = AgentToolkitInstallManifestStore.PathComparer;
        return manifest with
        {
            Files =
            [
                .. manifest.Files.OrderBy(file => IsInside(file.Path, from))
                    .Select(file => file with { Path = Move(file.Path) }).DistinctBy(file => file.Path, paths)
            ],
            McpTargets =
            [
                .. (manifest.McpTargets ?? []).OrderBy(target => IsInside(target.Location, from))
                    .Select(target => target with { Location = Move(target.Location) }).DistinctBy(target => target.Location, paths)
            ],
            Installations =
            [
                .. manifest.Installations!.OrderBy(IsMoved)
                    .Select(installation => IsMoved(installation)
                        ? installation with
                        {
                            Root = newRoot,
                            McpLocation = installation.McpLocation is { } location ? Move(location) : null,
                        }
                        : installation)
                    .DistinctBy(installation => (installation.AgentId, installation.Scope, ResolvePath(installation.Root)))
            ],
        };

        bool IsMoved(AgentToolkitInstallation installation) => paths.Equals(ResolvePath(installation.Root), from);
        string Move(string path) => IsInside(path, from) ? Path.Combine(to, Path.GetRelativePath(from, path)) : path;
    }

    private static string ResolvePath(string path)
    {
        try
        {
            return FilePathComparison.ResolveCanonicalPath(path);
        }
        catch (Exception ex) when (AgentToolkitInstallManifestStore.IsPathError(ex))
        {
            return path;
        }
    }

    // By the canonical paths alone, for a folder that need not be there.
    private static bool IsInside(string path, string folder)
        => path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar,
            AgentToolkitInstallManifestStore.PathComparison);

    // Tells what was removed by hand, and is no longer recorded, from what is on a drive that is not connected.
    private static Func<string, bool> CreateRemovedCheck(AgentToolkitInstallManifest manifest)
    {
        string[] missingRoots =
            [.. manifest.Installations!.Where(installation => !Directory.Exists(installation.Root)).Select(installation => ResolvePath(installation.Root))];
        return path => AgentToolkitInstallManifestStore.IsMissing(path) && !missingRoots.Any(root => IsInside(path, root));
    }

    private async Task<AgentToolkitInstallReport> InstallCoreAsync(AgentToolkitInstallRequest request)
    {
        AgentToolkitTarget target = request.Target;
        AgentToolkitMcpServerCommand? server = string.IsNullOrWhiteSpace(request.McpServer?.Command) ? null : request.McpServer;
        bool installSubagents = request.InstallSubagents && target.SubagentsDirectory is not null;
        AgentToolkitInstallManifest? previous = LoadManifest();
        AgentToolkitInstallResult result = await AgentToolkitInstaller.InstallAsync(
            new AgentToolkitInstallOptions
            {
                AgentRoot = target.Root,
                SkillsDirectory = target.SkillsDirectory,
                SubagentsDirectory = target.SubagentsDirectory ?? "agents",
                SubagentFormat = target.SubagentFormat,
                InstallSkills = request.InstallSkills,
                InstallSubagents = installSubagents,
                InstallMcp = request.InstallMcp && target.McpConfigFileName is not null && server is not null,
                McpConfigFileName = target.McpConfigFileName ?? ".mcp.json",
                McpConfigRoot = target.McpConfigRoot,
                McpConfigFormat = target.McpConfigFormat,
                McpServersPropertyName = target.McpServersPropertyName,
                McpTypeValue = target.McpTypeValue,
                McpCommand = server?.Command,
                McpArguments = server?.Arguments ?? [],
                McpEnvironment = GetMcpServerEnvironment(BeutlHome, request.OptionalGroups),
                // The recorded hashes tell an untouched earlier install from a file the user edited.
                PreviousFiles = previous?.Files ?? [],
                OptionalGroups = request.OptionalGroups,
            },
            Assets).ConfigureAwait(false);

        var cliErrors = new List<string>();
        InstalledMcpTarget? mcp = result.McpConfigPath is { } configPath
            ? new InstalledMcpTarget(configPath, IsConfigFile: true, AgentToolkitInstallManifest.CurrentMcpLayout)
            {
                ServersPropertyName = target.McpServersPropertyName,
                ConfigFormat = target.McpConfigFormat,
            }
            : request.InstallMcp && target.UseCliForMcp && server is not null
              && await RegisterThroughCliAsync(target, server, request.OptionalGroups, cliErrors).ConfigureAwait(false)
                ? new InstalledMcpTarget(target.CliLocation, IsConfigFile: false, AgentToolkitInstallManifest.CurrentMcpLayout)
                : null;

        IReadOnlyList<string> removed = Record(request, installSubagents, result, mcp);
        return new AgentToolkitInstallReport(
            result.InstalledFiles, result.BackedUpFiles, removed, result.ManualMcpEdit, cliErrors,
            McpServerMissing: request.InstallMcp && server is null && target.CanRegisterMcp,
            McpBlockedByRelativeCodexHome: request.InstallMcp && target.HasRelativeCodexHome);
    }

    // Records the install, and removes the files of an earlier one that this build no longer ships, but only among the
    // components installed this time. The records of everything else are carried over.
    private IReadOnlyList<string> Record(
        AgentToolkitInstallRequest request, bool installedSubagents, AgentToolkitInstallResult result, InstalledMcpTarget? installedMcp)
    {
        AgentToolkitTarget target = request.Target;
        AgentToolkitInstallManifest? previous = LoadManifest();
        HashSet<string> currentPaths = result.AssetFileRecords
            .Select(file => file.Path)
            .ToHashSet(AgentToolkitInstallManifestStore.PathComparer);

        IReadOnlyList<string> removed = [];
        var carriedOver = new List<InstalledFileRecord>();
        InstalledMcpTarget[] otherMcp = [];
        if (previous is not null)
        {
            Func<string, bool> isRemoved = CreateRemovedCheck(previous);
            string root = Path.GetFullPath(target.Root);
            string? skills = request.InstallSkills ? Path.Combine(root, target.SkillsDirectory) : null;
            string? subagents = installedSubagents ? Path.Combine(root, target.SubagentsDirectory!) : null;
            InstalledFileRecord[] inScope =
            [
                .. previous.Files.Where(file =>
                    MatchFile(file, file.EffectiveKind == AgentToolkitAssetKind.Skill ? skills : subagents) == FileMatch.Inside)
            ];
            removed = AgentToolkitInstallManifestStore.RemoveStaleFiles(inScope, currentPaths);

            HashSet<string> gone = removed.ToHashSet(AgentToolkitInstallManifestStore.PathComparer);
            carriedOver.AddRange(previous.Files.Where(file =>
                !currentPaths.Contains(file.Path) && !gone.Contains(file.Path) && !isRemoved(file.Path)));
            otherMcp = [.. (previous.McpTargets ?? []).Where(mcp =>
                !AgentToolkitInstallManifestStore.PathComparer.Equals(mcp.Location, installedMcp?.Location)
                && (!mcp.IsConfigFile || !isRemoved(mcp.Location)))];
        }

        InstalledMcpTarget[] mcpTargets = installedMcp is null ? otherMcp : [installedMcp, .. otherMcp];
        string[] optionalGroups = [.. request.OptionalGroups.Order(StringComparer.Ordinal)];
        var installations = RecordInstallation(previous, request, installedSubagents, installedMcp, optionalGroups);
        AgentToolkitInstallManifestStore.Save(ManifestPath, new AgentToolkitInstallManifest(
            AgentToolkitInstallManifestStore.ComputeAssetsHash(Assets.Offered(request.OptionalGroups)),
            [.. result.AssetFileRecords, .. carriedOver],
            GetMcpLayout(installations, mcpTargets),
            mcpTargets,
            optionalGroups,
            installations));
        return removed;
    }

    // Recompute after removal too. An empty target list at layout zero would suggest a failed registration.
    private static int GetMcpLayout(
        IReadOnlyList<AgentToolkitInstallation> installations, IReadOnlyList<InstalledMcpTarget> targets)
        => installations.Any(item => item.McpPending) ? 0
            : targets.Count > 0 ? targets.Min(target => target.Layout) : AgentToolkitInstallManifest.CurrentMcpLayout;

    // The others are recorded with it, also those that were only told from their files until now.
    private AgentToolkitInstallation[] RecordInstallation(
        AgentToolkitInstallManifest? previous, AgentToolkitInstallRequest request, bool installedSubagents,
        InstalledMcpTarget? installedMcp, string[] optionalGroups)
    {
        AgentToolkitTarget target = request.Target;
        IReadOnlyList<AgentToolkitInstallation> known = previous?.Installations ?? [];
        var installation = new AgentToolkitInstallation(target.AgentId, target.Scope, target.Root);
        AgentToolkitInstallation? earlier = known.FirstOrDefault(other => AgentToolkitInstallationFinder.IsSame(other, installation));
        installation = (earlier ?? installation) with
        {
            McpPending = request.InstallMcp
                ? installedMcp is null && SupportsMcp(target)
                : earlier?.McpPending ?? false,
            Skills = request.InstallSkills
                ? new InstalledAssets(target.SkillsDirectory, Hash(AgentToolkitAssetKind.Skill), optionalGroups)
                : earlier?.Skills,
            Subagents = installedSubagents
                ? new InstalledAssets(target.SubagentsDirectory!, Hash(AgentToolkitAssetKind.Subagent))
                : earlier?.Subagents,
        };
        if (installedMcp is not null || (request.InstallMcp && installation.McpPending))
        {
            // Only what differs from the agent's own is kept, so that the entry follows the agent otherwise.
            AgentToolkitTarget own = Resolve(target.AgentId, target.Scope, target.Root);
            installation = installation with
            {
                McpLocation = installedMcp?.Location ?? (previous is null ? null : FindMcpTarget(previous, installation)?.Location),
                McpConfigFileName = target.McpConfigFileName == own.McpConfigFileName ? null : target.McpConfigFileName,
                McpServersPropertyName = target.McpServersPropertyName == own.McpServersPropertyName ? null : target.McpServersPropertyName,
            };
        }

        AgentToolkitInstallation[] others = [.. known.Where(other => other != earlier)];
        return installation is { Skills: null, Subagents: null, McpLocation: null } ? others : [.. others, installation];

        string Hash(AgentToolkitAssetKind kind) => AgentToolkitInstallManifestStore.ComputeAssetsHash(
            Assets.Where(asset => asset.Kind == kind).Offered(request.OptionalGroups));
    }

    // Asks confirm which of the places to remove, and removes them. Null when there was nothing or confirm said no.
    // fallbackProperty finds the MCP entry of an installation from before the property was recorded.
    public async Task<AgentToolkitUninstallReport?> UninstallAsync(
        AgentToolkitInstallation installation,
        Func<AgentToolkitDestinations, Task<AgentToolkitDestinations?>> confirm,
        string? fallbackProperty = null)
    {
        // Back on the caller's thread to ask.
        (AgentToolkitInstallManifest? manifest, AgentToolkitDestinations? destinations) = await Task.Run(() =>
            LoadManifest() is { } loaded
                ? (loaded, GetDestinations(loaded, installation))
                : default((AgentToolkitInstallManifest?, AgentToolkitDestinations?)));
        if (manifest is null
            || destinations is null or { Skills: null, Subagents: null, Mcp: null, Shared.Count: 0 }
            || await confirm(destinations) is not { } selected)
        {
            return null;
        }

        // The place of what others share is given up, whatever was selected of the rest.
        return await ChangeAsync(() => UninstallCoreAsync(
            manifest, installation, selected with { Shared = destinations.Shared }, fallbackProperty)).ConfigureAwait(false);
    }

    private async Task<AgentToolkitUninstallReport> UninstallCoreAsync(
        AgentToolkitInstallManifest manifest, AgentToolkitInstallation installation,
        AgentToolkitDestinations selected, string? fallbackProperty)
    {
        AgentToolkitTarget target = GetTarget(installation);
        if (!string.IsNullOrWhiteSpace(fallbackProperty))
            target = target with { McpServersPropertyName = fallbackProperty };
        InstalledMcpTarget? mcp = selected.Mcp is null ? null : FindMcpTarget(manifest, installation);
        // Another profile can have installed while the dialog was open.
        if (mcp is not null && IsReplaced(mcp, target))
            mcp = null;
        var cliErrors = new List<string>();
        string? manualRemoval = null;
        if (mcp is { IsConfigFile: false })
        {
            cliErrors.AddRange(await RemoveCliEntriesAsync(installation.AgentId, installation.Scope).ConfigureAwait(false));
        }
        else if (mcp is not null)
        {
            bool isRemoved = await AgentToolkitInstaller.RemoveMcpAsync(
                mcp, target.McpConfigFormat, target.McpServersPropertyName).ConfigureAwait(false);
            manualRemoval = isRemoved ? null : mcp.Location;
        }

        InstalledMcpTarget? removedMcp = cliErrors.Count == 0 && manualRemoval is null ? mcp : null;
        (IReadOnlyList<string> removed, InstalledFileRecord[] kept) = RemoveFiles(manifest, installation, selected, removedMcp);
        return new AgentToolkitUninstallReport(
            removed.Count, [.. kept.Select(file => file.Path)], removedMcp is not null, manualRemoval, cliErrors);
    }

    // Forgets an installation whose folder is gone, with what the manifest has of it. What others share stays recorded.
    public Task ForgetAsync(AgentToolkitInstallation installation) => ChangeAsync(() =>
    {
        if (LoadManifest() is { } manifest)
        {
            AgentToolkitInstallation[] others =
                [.. manifest.Installations!.Where(other => !AgentToolkitInstallationFinder.IsSame(other, installation))];
            string[] forgotten = GetFolders(installation), kept = [.. others.SelectMany(GetFolders)];
            SaveOrDelete(manifest with
            {
                Files =
                [
                    .. manifest.Files.Where(file => !forgotten.Any(folder => IsInside(file.Path, folder))
                                                    || kept.Any(folder => IsInside(file.Path, folder)))
                ],
                McpTargets =
                [
                    .. (manifest.McpTargets ?? []).Where(target =>
                        !IsAt(target, installation) || others.Any(other => IsAt(target, other)))
                ],
                Installations = others,
            });
        }

        return Task.FromResult(true);

        static string[] GetFolders(AgentToolkitInstallation installation) =>
        [
            .. new[] { installation.Skills, installation.Subagents }.OfType<InstalledAssets>()
                .Select(assets => ResolvePath(Path.Combine(installation.Root, assets.Directory)))
        ];
        static bool IsAt(InstalledMcpTarget target, AgentToolkitInstallation installation)
            => AgentToolkitInstallManifestStore.PathComparer.Equals(target.Location, installation.McpLocation);
    });

    private static AgentToolkitDestinations GetDestinations(AgentToolkitInstallManifest manifest, AgentToolkitInstallation installation)
    {
        AgentToolkitInstallation[] others =
            [.. manifest.Installations!.Where(other => !AgentToolkitInstallationFinder.IsSame(other, installation))];
        string? skills = GetPlace(manifest, installation, installation.Skills, AgentToolkitAssetKind.Skill);
        string? subagents = GetPlace(manifest, installation, installation.Subagents, AgentToolkitAssetKind.Subagent);
        string? mcp = FindMcpTarget(manifest, installation)?.Location;
        bool sharesSkills = skills is not null && others.Any(other =>
            IsPlace(skills, GetPlace(manifest, other, other.Skills, AgentToolkitAssetKind.Skill)));
        bool sharesSubagents = subagents is not null && others.Any(other =>
            IsPlace(subagents, GetPlace(manifest, other, other.Subagents, AgentToolkitAssetKind.Subagent)));
        bool sharesMcp = mcp is not null && others.Any(other => IsPlace(mcp, other.McpLocation));
        return new AgentToolkitDestinations(
            sharesSkills ? null : skills, sharesSubagents ? null : subagents, sharesMcp ? null : mcp)
        {
            Shared =
            [
                .. new[] { sharesSkills ? skills : null, sharesSubagents ? subagents : null, sharesMcp ? mcp : null }
                    .OfType<string>()
            ],
        };

        static bool IsPlace(string place, string? other)
            => other is not null && AgentToolkitInstallationFinder.IsSamePath(place, other);
    }

    private static string? GetPlace(
        AgentToolkitInstallManifest manifest, AgentToolkitInstallation installation, InstalledAssets? installed, AgentToolkitAssetKind kind)
        => GetFiles(manifest, installation, installed, kind).Length > 0
            ? TryGetDirectory(installation.Root, installed!.Directory)
            : null;

    private static InstalledFileRecord[] GetFiles(
        AgentToolkitInstallManifest manifest, AgentToolkitInstallation installation, InstalledAssets? installed, AgentToolkitAssetKind kind)
        => installed is not null && TryGetDirectory(installation.Root, installed.Directory) is { } directory
            ? [.. manifest.Files.Where(file => file.EffectiveKind == kind && MatchFile(file, directory) != FileMatch.Outside)]
            : [];

    private static InstalledMcpTarget? FindMcpTarget(AgentToolkitInstallManifest manifest, AgentToolkitInstallation installation)
        => manifest.McpTargets?.FirstOrDefault(target =>
            AgentToolkitInstallManifestStore.PathComparer.Equals(target.Location, installation.McpLocation)
            && (!target.IsConfigFile || !AgentToolkitInstallManifestStore.IsMissing(target.Location)));

    // An unused override may be invalid even though the other components installed successfully.
    private static string? TryGetDirectory(string root, string directory)
    {
        try
        {
            return AgentToolkitInstaller.GetSafeTargetPath(root, directory);
        }
        catch (Exception ex) when (AgentToolkitInstallManifestStore.IsPathError(ex))
        {
            return null;
        }
    }

    private (IReadOnlyList<string> Removed, InstalledFileRecord[] Kept) RemoveFiles(
        AgentToolkitInstallManifest offered, AgentToolkitInstallation installation,
        AgentToolkitDestinations selected, InstalledMcpTarget? removedMcp)
    {
        // Only act on records offered for confirmation. Preserve installs made while the
        // dialog was open or the CLI was running, including their update metadata.
        if (LoadManifest() is not { } current)
            return ([], []);

        var files = new List<InstalledFileRecord>();
        var kept = new List<InstalledFileRecord>();
        foreach (InstalledFileRecord file in current.Files.Intersect(offered.Files))
        {
            string? folder = file.EffectiveKind == AgentToolkitAssetKind.Skill ? selected.Skills : selected.Subagents;
            switch (MatchFile(file, folder))
            {
                case FileMatch.Inside:
                    files.Add(file);
                    break;
                case FileMatch.Inaccessible:
                    kept.Add(file);
                    break;
            }
        }

        // Edited copies now belong to the user. Keep failed deletions registered for retry.
        var edited = new HashSet<InstalledFileRecord>();
        IReadOnlyList<string> removed = AgentToolkitInstallManifestStore.RemoveStaleFiles(files, new HashSet<string>(), edited);
        kept.AddRange(files.Where(file => !AgentToolkitInstallManifestStore.IsMissing(file.Path)));
        HashSet<string> deleted = removed.ToHashSet(AgentToolkitInstallManifestStore.PathComparer);
        Func<string, bool> isRemoved = CreateRemovedCheck(current);
        InstalledFileRecord[] remainingFiles =
            [.. current.Files.Where(file => !deleted.Contains(file.Path) && !edited.Contains(file) && !isRemoved(file.Path))];
        InstalledMcpTarget[] remainingMcp = [.. (current.McpTargets ?? []).Where(target => target != removedMcp)];
        AgentToolkitInstallManifest updated = current with
        {
            Files = remainingFiles,
            McpTargets = remainingMcp,
        };
        SaveOrDelete(updated with { Installations = RecordRemoval(current, updated, installation, selected) });
        return (removed, [.. kept]);
    }

    // What was not selected stays with the installation, and so does what could not be removed. A place that others share
    // stays on the disk, but this installation gives it up.
    private static AgentToolkitInstallation[] RecordRemoval(
        AgentToolkitInstallManifest current, AgentToolkitInstallManifest updated,
        AgentToolkitInstallation installation, AgentToolkitDestinations selected)
    {
        return
        [
            .. current.Installations!
                .Select(other => AgentToolkitInstallationFinder.IsSame(other, installation) ? Reduce(other) : other)
                .Where(other => other is not { Skills: null, Subagents: null, McpLocation: null })
        ];

        AgentToolkitInstallation Reduce(AgentToolkitInstallation reduced)
        {
            string? location = FindMcpTarget(updated, reduced)?.Location;
            bool shared = location is not null && selected.Shared.Contains(location);
            bool gaveUpMcp = shared || (selected.Mcp is not null && location is null);
            return reduced with
            {
                Skills = IsGone(GetPlace(updated, reduced, reduced.Skills, AgentToolkitAssetKind.Skill), selected.Skills)
                    ? null : reduced.Skills,
                Subagents = IsGone(GetPlace(updated, reduced, reduced.Subagents, AgentToolkitAssetKind.Subagent), selected.Subagents)
                    ? null : reduced.Subagents,
                McpLocation = location is null || shared ? null : reduced.McpLocation,
                McpPending = !gaveUpMcp && reduced.McpPending,
            };
        }

        bool IsGone(string? place, string? removed) => place is null || (removed is null && selected.Shared.Contains(place));
    }

    private void SaveOrDelete(AgentToolkitInstallManifest manifest)
    {
        if (manifest is { Files.Count: 0, McpTargets: null or { Count: 0 }, Installations: null or { Count: 0 } })
            File.Delete(ManifestPath);
        else
            AgentToolkitInstallManifestStore.Save(ManifestPath, manifest with
            {
                McpLayout = GetMcpLayout(manifest.Installations!, manifest.McpTargets!),
            });
    }

    private enum FileMatch { Outside, Inside, Inaccessible }

    private static FileMatch MatchFile(InstalledFileRecord file, string? root)
    {
        if (root is null || AgentToolkitInstallManifestStore.IsMissing(file.Path))
            return FileMatch.Outside;

        try
        {
            return FilePathComparison.IsSameOrDescendant(root, file.Path) ? FileMatch.Inside : FileMatch.Outside;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A lexical match can report an inaccessible file, never authorize its deletion.
            string prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            return file.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? FileMatch.Inaccessible : FileMatch.Outside;
        }
    }

    private async Task<IReadOnlyList<string>> RemoveCliEntriesAsync(string agentId, AgentInstallScope scope)
    {
        var errors = new List<string>();
        foreach (string name in AgentToolkitInstaller.ServerNames())
        {
            if (AgentMcpCliCommands.BuildRemove(agentId, scope, name) is not { } command)
                continue;

            McpCliResult result = await RunMcpCli(command).ConfigureAwait(false);
            // Claude reports a missing server as a failure, including on retry after partial removal.
            if (!result.Success && result.Output != $"No MCP server named \"{name}\" in user scope")
                errors.Add($"{command.ToDisplayString()}: {result.Output}");
        }

        return errors;
    }

    // Returns whether the agent's CLI now holds the current entry.
    private async Task<bool> RegisterThroughCliAsync(
        AgentToolkitTarget target, AgentToolkitMcpServerCommand server, IReadOnlySet<string> optionalGroups, List<string> errors)
    {
        if (BuildRegistration(target, server, optionalGroups) is not { } command)
            return false;

        // Adding an existing server fails. Still attempt the add after best-effort cleanup.
        errors.AddRange(await RemoveCliEntriesAsync(target.AgentId, target.Scope).ConfigureAwait(false));
        McpCliResult result = await RunMcpCli(command).ConfigureAwait(false);
        if (!result.Success)
            errors.Add($"{command.ToDisplayString()}: {result.Output}");

        return result.Success;
    }
}
