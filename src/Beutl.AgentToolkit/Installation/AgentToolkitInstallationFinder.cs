namespace Beutl.AgentToolkit.Installation;

/// <summary>
/// Lists the installations of a manifest: the ones it records, and the ones earlier Beutl versions made, which
/// recorded only the files and the MCP registrations. Those are told from the folders, by the agents that keep their
/// skills, subagents and MCP configuration there.
/// </summary>
internal static class AgentToolkitInstallationFinder
{
    private const string SkillFileName = "SKILL.md";
    private const string UniversalAgentId = "universal";

    // preferredAgentId decides between agents that share a folder, such as the many that read .agents/skills.
    public static IReadOnlyList<AgentToolkitInstallation> Find(
        AgentToolkitInstallManifest manifest,
        string? preferredAgentId = null,
        string? userProfile = null
    )
    {
        userProfile ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        List<AgentToolkitInstallation> found = [.. manifest.Installations ?? []];
        var rest = Places.Of(manifest);
        foreach (AgentToolkitInstallation installation in found)
            rest = rest.Without(installation);

        // A registration beside folders that were named by hand belongs to them, not to an agent that reads a file of
        // that name, so the folders are told first.
        Take(() => FindAgent(rest, preferredAgentId, userProfile, hasFolder: true));
        Take(() => rest.Skills.Count + rest.Subagents.Count > 0 ? CreateCustom(rest) : null);
        Take(() => FindAgent(rest, preferredAgentId, userProfile, hasFolder: false));
        // A registration that the CLI of no known agent keeps has no folder to show.
        rest = rest with { McpTargets = [.. rest.McpTargets.Where(target => target.IsConfigFile)] };
        Take(() => rest.McpTargets.Count > 0 ? CreateCustom(rest) : null);
        return found;

        void Take(Func<AgentToolkitInstallation?> next)
        {
            while (next() is { } installation)
            {
                found.Add(installation);
                rest = rest.Without(installation);
            }
        }
    }

    // The MCP registrations of installs from before those were recorded, which are of the old layout. A configuration
    // file that names a Beutl server has one; a CLI is not asked, so isCliExpected decides for the agents that use it.
    public static IReadOnlyList<InstalledMcpTarget> FindUnrecordedMcp(
        AgentToolkitInstallManifest manifest,
        string userProfile,
        bool isCliExpected
    )
    {
        var places = Places.Of(manifest);
        string[] projects =
        [
            .. AgentCatalog
                .Agents.SelectMany(places.GetProjectRoots)
                .Concat(
                    places.Skills.Concat(places.Subagents).Select(folder => Path.GetDirectoryName(folder) ?? folder)
                )
                .Distinct(AgentToolkitInstallManifestStore.PathComparer),
        ];
        var found = new List<InstalledMcpTarget>();
        foreach (AgentDefinition agent in AgentCatalog.Agents)
        {
            Look(agent, AgentInstallScope.Global, userProfile);
            foreach (string project in projects)
                Look(agent, AgentInstallScope.Project, project);
        }

        return [.. found.DistinctBy(target => target.Location, AgentToolkitInstallManifestStore.PathComparer)];

        void Look(AgentDefinition agent, AgentInstallScope scope, string root)
        {
            var target = AgentToolkitTarget.Resolve(agent.Id, scope, root, new AgentToolkitOverrides(), root);
            if (target.UseCliForMcp)
            {
                if (
                    isCliExpected
                    && places.CreateInstallation(agent, scope, root) is not { Skills: null, Subagents: null }
                )
                    found.Add(new InstalledMcpTarget(target.CliLocation, IsConfigFile: false, 0));
            }
            else if (target.McpConfigFileName is { } file && FindServer(target.McpConfigRoot, file) is { } path)
            {
                found.Add(
                    new InstalledMcpTarget(path, IsConfigFile: true, 0) { ConfigFormat = target.McpConfigFormat }
                );
            }
        }
    }

    // The path of a configuration file with a Beutl server in it, as an install records it: the update then replaces it.
    private static string? FindServer(string root, string file)
    {
        try
        {
            string path = AgentToolkitInstaller.GetSafeTargetPath(root, file);
            string text = File.Exists(path) ? File.ReadAllText(path) : "";
            return AgentToolkitInstaller.ServerNames().Any(name => text.Contains(name, StringComparison.Ordinal))
                ? path
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Whether both are the installation for one agent, scope and folder, whatever each holds.
    public static bool IsSame(AgentToolkitInstallation first, AgentToolkitInstallation second) =>
        first.AgentId == second.AgentId && first.Scope == second.Scope && IsSamePath(first.Root, second.Root);

    public static bool IsSamePath(string first, string second)
    {
        if (AgentToolkitInstallManifestStore.PathComparer.Equals(first, second))
            return true;

        try
        {
            return FilePathComparison.AreSameCanonicalPath(first, second);
        }
        catch (Exception ex)
            when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    // The agent whose folders hold the most of what is left. Several can hold as much: the user profile counts as the
    // global scope, then comes the preferred agent, and then the entry that stands for every agent of a shared folder.
    private static AgentToolkitInstallation? FindAgent(
        Places places,
        string? preferredAgentId,
        string userProfile,
        bool hasFolder
    ) =>
        AgentCatalog
            .Agents.SelectMany(agent =>
                new[] { AgentInstallScope.Global, AgentInstallScope.Project }.SelectMany(scope =>
                    (scope == AgentInstallScope.Global ? [userProfile] : places.GetProjectRoots(agent)).Select(root =>
                        places.CreateInstallation(agent, scope, root)
                    )
                )
            )
            .Where(installation =>
                hasFolder ? installation is not { Skills: null, Subagents: null } : installation.McpLocation is not null
            )
            .OrderByDescending(CountComponents)
            .ThenBy(installation => installation.Scope == AgentInstallScope.Global ? 0 : 1)
            .ThenBy(installation =>
                installation.AgentId == preferredAgentId ? 0
                : installation.AgentId == UniversalAgentId ? 1
                : 2
            )
            .FirstOrDefault();

    private static int CountComponents(AgentToolkitInstallation installation) =>
        (installation.Skills is null ? 0 : 1)
        + (installation.Subagents is null ? 0 : 1)
        + (installation.McpLocation is null ? 0 : 1);

    // Folders no agent is known by were named by hand. What lies side by side in one folder was installed together.
    private static AgentToolkitInstallation CreateCustom(Places places)
    {
        string first = places.Skills.Concat(places.Subagents).FirstOrDefault() ?? places.McpTargets[0].Location;
        string root = Path.GetDirectoryName(first) ?? first;
        InstalledMcpTarget? mcp = places.McpTargets.FirstOrDefault(target => IsIn(target.Location));
        return new AgentToolkitInstallation(AgentToolkitTarget.CustomAgentId, AgentInstallScope.Project, root)
        {
            Skills = places.Skills.FirstOrDefault(IsIn) is { } skills
                ? new InstalledAssets(Path.GetFileName(skills))
                : null,
            Subagents = places.Subagents.FirstOrDefault(IsIn) is { } agents
                ? new InstalledAssets(Path.GetFileName(agents))
                : null,
            McpLocation = mcp?.Location,
            McpConfigFileName = mcp is { IsConfigFile: true } ? Path.GetFileName(mcp.Location) : null,
            McpServersPropertyName = mcp?.ServersPropertyName,
        };

        bool IsIn(string path) => path == first || Path.GetDirectoryName(path) == root;
    }

    // Where the recorded files and registrations are. What is gone from the disk is left out: it was removed by hand,
    // unless its project is gone too, as when a drive is disconnected.
    private sealed record Places(
        IReadOnlyList<string> Skills,
        IReadOnlyList<string> Subagents,
        IReadOnlyList<InstalledMcpTarget> McpTargets
    )
    {
        public static Places Of(AgentToolkitInstallManifest manifest)
        {
            return new Places(
                Distinct(
                    manifest
                        .Files.Where(file =>
                            file.EffectiveKind == AgentToolkitAssetKind.Skill
                            && string.Equals(
                                Path.GetFileName(file.Path),
                                SkillFileName,
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                        // <skills>/<skill>/SKILL.md
                        .Select(file => (file.Path, Path.GetDirectoryName(Path.GetDirectoryName(file.Path))))
                ),
                Distinct(
                    manifest
                        .Files.Where(file => file.EffectiveKind == AgentToolkitAssetKind.Subagent)
                        .Select(file => (file.Path, Path.GetDirectoryName(file.Path)))
                ),
                [
                    .. (manifest.McpTargets ?? []).Where(target =>
                        !target.IsConfigFile || !IsRemoved(target.Location, target.Location)
                    ),
                ]
            );

            static string[] Distinct(IEnumerable<(string Path, string? Folder)> files) =>
                [
                    .. files
                        .Where(file => !string.IsNullOrEmpty(file.Folder) && !IsRemoved(file.Path, file.Folder))
                        .Select(file => file.Folder!)
                        .Distinct(AgentToolkitInstallManifestStore.PathComparer),
                ];

            static bool IsRemoved(string path, string place) =>
                AgentToolkitInstallManifestStore.IsMissing(path) && Directory.Exists(GetRoot(place));
        }

        // The project or the user profile that a folder or a configuration file is in, by the longest of the names the
        // agents have for it there: .warp/.mcp.json, not .mcp.json. One that was named by hand is right in the project.
        private static string? GetRoot(string place) =>
            AgentCatalog
                .Agents.SelectMany(agent =>
                    new[]
                    {
                        agent.ProjectSkillsDirectory,
                        agent.ProjectSubagentsDirectory,
                        agent.ProjectMcp?.ConfigFileName,
                        agent.GlobalSkillsDirectory,
                        agent.GlobalSubagentsDirectory,
                        agent.GlobalMcp?.ConfigFileName,
                    }
                )
                .Select(name => TrimEnd(place, name))
                .OfType<string>()
                .MinBy(root => root.Length)
            ?? Path.GetDirectoryName(place);

        public Places Without(AgentToolkitInstallation installation)
        {
            return new Places(
                [.. Skills.Where(folder => !IsAt(folder, installation.Skills))],
                [.. Subagents.Where(folder => !IsAt(folder, installation.Subagents))],
                [
                    .. McpTargets.Where(target =>
                        !AgentToolkitInstallManifestStore.PathComparer.Equals(target.Location, installation.McpLocation)
                    ),
                ]
            );

            bool IsAt(string folder, InstalledAssets? assets) =>
                assets is not null && IsSamePath(folder, Path.Combine(installation.Root, assets.Directory));
        }

        // The projects the agent could have been installed in to leave some of this behind.
        public IEnumerable<string> GetProjectRoots(AgentDefinition agent) =>
            Skills
                .Select(folder => TrimEnd(folder, agent.ProjectSkillsDirectory))
                .Concat(Subagents.Select(folder => TrimEnd(folder, agent.ProjectSubagentsDirectory)))
                .Concat(
                    McpTargets
                        .Where(target => target.IsConfigFile)
                        .Select(target => TrimEnd(target.Location, agent.ProjectMcp?.ConfigFileName))
                )
                .OfType<string>()
                .Distinct(AgentToolkitInstallManifestStore.PathComparer);

        public AgentToolkitInstallation CreateInstallation(AgentDefinition agent, AgentInstallScope scope, string root)
        {
            var target = AgentToolkitTarget.Resolve(agent.Id, scope, root, new AgentToolkitOverrides(), root);
            return new AgentToolkitInstallation(agent.Id, scope, root)
            {
                Skills = Holds(Skills, target.SkillsDirectory) ? new InstalledAssets(target.SkillsDirectory) : null,
                Subagents =
                    target.SubagentsDirectory is { } agents && Holds(Subagents, agents)
                        ? new InstalledAssets(agents)
                        : null,
                McpLocation = McpTargets.FirstOrDefault(IsRegistration)?.Location,
            };

            // The recorded paths are canonical and the agent's folder can be a link, so the two are compared as canonical
            // paths, which is only worth the cost for a folder that is there.
            bool Holds(IReadOnlyList<string> folders, string directory)
            {
                string path = Path.Combine(root, directory);
                return folders.Contains(path, AgentToolkitInstallManifestStore.PathComparer)
                    || (Directory.Exists(path) && folders.Any(folder => IsSamePath(folder, path)));
            }

            bool IsRegistration(InstalledMcpTarget candidate)
            {
                if (!candidate.IsConfigFile)
                    return target.UseCliForMcp && candidate.Location == target.CliLocation;

                return target.McpConfigFileName is { } file
                    && (candidate.ServersPropertyName ?? target.McpServersPropertyName) == target.McpServersPropertyName
                    && Path.Combine(target.McpConfigRoot, file) is var path
                    && (
                        AgentToolkitInstallManifestStore.PathComparer.Equals(candidate.Location, path)
                        || (File.Exists(path) && IsSamePath(candidate.Location, path))
                    );
            }
        }

        private static string? TrimEnd(string path, string? relative)
        {
            if (string.IsNullOrEmpty(relative))
                return null;

            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            string end = Path.DirectorySeparatorChar + relative;
            return path.Length > end.Length && path.EndsWith(end, comparison) ? path[..^end.Length] : null;
        }
    }
}
