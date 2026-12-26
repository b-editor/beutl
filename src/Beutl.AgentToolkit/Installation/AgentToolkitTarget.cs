namespace Beutl.AgentToolkit.Installation;

// What is set by hand in place of the agent's own conventions. A blank one follows the agent.
internal sealed record AgentToolkitOverrides(
    string? SkillsDirectory = null,
    string? SubagentsDirectory = null,
    string? McpConfigFileName = null,
    string? McpServersPropertyName = null
);

// Where an install for one agent goes: the folders of its skills and subagents under Root, and where its MCP servers are
// registered, a configuration file or, for Claude Code's user scope, the agent's own CLI.
internal sealed record AgentToolkitTarget(
    string AgentId,
    AgentInstallScope Scope,
    string Root,
    string SkillsDirectory,
    string? SubagentsDirectory,
    SubagentFileFormat SubagentFormat,
    string? McpConfigFileName,
    string McpConfigRoot,
    McpConfigFormat McpConfigFormat,
    string McpServersPropertyName,
    string? McpTypeValue,
    bool UseCliForMcp
)
{
    // The agent whose folders are named by hand.
    public const string CustomAgentId = "custom";

    // CODEX_HOME is relative, so which configuration Codex reads depends on where it starts, and none is written.
    public bool HasRelativeCodexHome { get; init; }

    public bool CanRegisterMcp => McpConfigFileName is not null || UseCliForMcp;

    // The name the manifest has for a registration that the agent's CLI keeps, which has no path to record.
    public string CliLocation => GetCliLocation(AgentId, Scope);

    public static string GetCliLocation(string agentId, AgentInstallScope scope) =>
        $"{AgentCatalog.Find(agentId)?.DisplayName ?? agentId} ({scope})";

    // userProfile is the folder of the global scope, this user's unless given.
    public static AgentToolkitTarget Resolve(
        string agentId,
        AgentInstallScope scope,
        string projectRoot,
        AgentToolkitOverrides overrides,
        string? userProfile = null
    )
    {
        AgentDefinition? agent = AgentCatalog.Find(agentId);
        // Folders named by hand are in the folder chosen, in either scope.
        if (agent is null)
            scope = AgentInstallScope.Project;

        string root =
            agent is not null && scope == AgentInstallScope.Global
                ? userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : projectRoot;

        string skills = FirstNonBlank(overrides.SkillsDirectory) ?? agent?.SkillsDirectory(scope) ?? "skills";
        string? subagents = FirstNonBlank(overrides.SubagentsDirectory)
            ?? (agent is null ? "agents" : agent.SubagentsDirectory(scope));

        AgentMcpLocation? mcp = agent?.Mcp(scope);
        bool codex = mcp?.Format == McpConfigFormat.CodexToml;
        // Codex's path and root table are fixed. Shared JSON overrides belong
        // to other agents and must not redirect a Codex installation.
        string? mcpFile = codex
            ? mcp!.ConfigFileName
            : FirstNonBlank(overrides.McpConfigFileName) ?? (agent is null ? ".mcp.json" : mcp?.ConfigFileName);

        string mcpRoot = root;
        bool relativeCodexHome = false;
        if (
            codex
            && scope == AgentInstallScope.Global
            && Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } codexHome
        )
        {
            if (Path.IsPathFullyQualified(codexHome))
            {
                mcpRoot = Path.GetFullPath(codexHome);
                mcpFile = "config.toml";
            }
            else
            {
                mcpFile = null;
                relativeCodexHome = true;
            }
        }

        string mcpProperty = codex
            ? mcp!.ServersPropertyName
            : FirstNonBlank(overrides.McpServersPropertyName) ?? mcp?.ServersPropertyName ?? "mcpServers";

        return new AgentToolkitTarget(
            agentId,
            scope,
            root,
            skills,
            subagents,
            agent?.SubagentFormat ?? SubagentFileFormat.Markdown,
            mcpFile,
            mcpRoot,
            mcp?.Format ?? McpConfigFormat.Json,
            mcpProperty,
            // A manual file override on an agent without a known MCP location omits the "type" key,
            // which most agents infer from "command".
            mcp?.StdioTypeValue,
            UseCliForMcp: !relativeCodexHome && mcpFile is null && AgentMcpCliCommands.SupportsStdio(agentId, scope)
        )
        {
            HasRelativeCodexHome = relativeCodexHome,
        };
    }

    private static string? FirstNonBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
