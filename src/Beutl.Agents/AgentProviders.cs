namespace Beutl.Agents;

public enum AgentProviderKind
{
    ClaudeCode,
    Codex,
    Acp,
}

// The mark the Agent tab draws beside a provider. Acp is the generic glyph for a provider with no known brand.
public enum AgentProviderBrand
{
    Acp,
    ClaudeCode,
    Codex,
    Gemini,
    Antigravity,
    GitHubCopilot,
    Cursor,
    OpenCode,
    QwenCode,
    Cline,
    Kimi,
    MistralVibe,
}

public sealed record AgentProviderDescriptor(
    string Id,
    AgentProviderKind Kind,
    string DisplayName,
    string Command,
    IReadOnlyList<string>? Arguments = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    IReadOnlyDictionary<AgentPermissionMode, string>? PermissionModes = null,
    AgentProviderBrand Brand = AgentProviderBrand.Acp
)
{
    public static AgentProviderDescriptor ClaudeCode { get; } =
        new("claude", AgentProviderKind.ClaudeCode, "Claude Code", "claude", Brand: AgentProviderBrand.ClaudeCode);

    public static AgentProviderDescriptor Codex { get; } =
        new("codex", AgentProviderKind.Codex, "Codex", "codex", Brand: AgentProviderBrand.Codex);
}

public sealed record AgentCustomProviderConfig(
    string Id,
    string DisplayName,
    string Command,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string>? Environment = null,
    IReadOnlyDictionary<AgentPermissionMode, string>? PermissionModes = null
)
{
    public AgentProviderDescriptor ToDescriptor() =>
        new(
            Id,
            AgentProviderKind.Acp,
            DisplayName,
            Command,
            Arguments,
            Environment,
            PermissionModes,
            AgentProviderPresets.ResolveBrand(Id, Command)
        );
}

// A coding agent CLI Beutl can start over ACP. The setup page adds one with a click instead of asking for its
// command line, and the provider keeps using the CLI's own sign-in.
public sealed record AgentProviderPreset(
    string Id,
    string DisplayName,
    string Command,
    IReadOnlyList<string> Arguments,
    AgentProviderBrand Brand,
    string? InstallCommand = null
)
{
    public AgentProviderDescriptor ToDescriptor() =>
        new(Id, AgentProviderKind.Acp, DisplayName, Command, Arguments, Brand: Brand);
}

public static class AgentProviderPresets
{
    public static IReadOnlyList<AgentProviderPreset> All { get; } =
    [
        new(
            "gemini-cli",
            "Gemini CLI",
            "gemini",
            ["--acp"],
            AgentProviderBrand.Gemini,
            "npm install -g @google/gemini-cli"
        ),
        new(
            "antigravity",
            "Antigravity",
            "agy",
            ["acp"],
            AgentProviderBrand.Antigravity,
            OperatingSystem.IsWindows()
                ? "irm https://antigravity.google/cli/install.ps1 | iex"
                : "curl -fsSL https://antigravity.google/cli/install.sh | bash"
        ),
        new(
            "github-copilot",
            "GitHub Copilot CLI",
            "copilot",
            ["--acp", "--stdio"],
            AgentProviderBrand.GitHubCopilot,
            "npm install -g @github/copilot"
        ),
        new(
            "cursor",
            "Cursor",
            "cursor-agent",
            ["acp"],
            AgentProviderBrand.Cursor,
            OperatingSystem.IsWindows()
                ? "irm 'https://cursor.com/install?win32=true' | iex"
                : "curl https://cursor.com/install -fsS | bash"
        ),
        new("opencode", "OpenCode", "opencode", ["acp"], AgentProviderBrand.OpenCode, "npm install -g opencode-ai"),
        new(
            "qwen-code",
            "Qwen Code",
            "qwen",
            ["--acp"],
            AgentProviderBrand.QwenCode,
            "npm install -g @qwen-code/qwen-code"
        ),
        new("cline", "Cline", "cline", ["--acp"], AgentProviderBrand.Cline, "npm install -g cline"),
        new("kimi", "Kimi Code CLI", "kimi", ["acp"], AgentProviderBrand.Kimi, "npm install -g @moonshot-ai/kimi-code"),
        new(
            "mistral-vibe",
            "Mistral Vibe",
            "vibe-acp",
            [],
            AgentProviderBrand.MistralVibe,
            "uv tool install mistral-vibe"
        ),
    ];

    public static AgentProviderPreset? Find(string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : All.FirstOrDefault(preset => string.Equals(preset.Id, id.Trim(), StringComparison.Ordinal));

    public static AgentProviderPreset? FindForProvider(AgentProviderDescriptor provider) =>
        FindByCommand(provider.Command) ?? Find(provider.Id);

    // The presets that none of the providers is set up as, by its command or its id.
    public static AgentProviderPreset[] Unconfigured(IEnumerable<AgentProviderDescriptor> providers)
    {
        HashSet<string> configured = providers
            .Select(provider => FindForProvider(provider)?.Id)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        return [.. All.Where(preset => !configured.Contains(preset.Id))];
    }

    public static AgentProviderBrand ResolveBrand(string? id, string? command) =>
        (Find(id) ?? FindByCommand(command))?.Brand ?? AgentProviderBrand.Acp;

    private static AgentProviderPreset? FindByCommand(string? command) =>
        CommandName(command) is { } name
            ? All.FirstOrDefault(preset => string.Equals(preset.Command, name, StringComparison.OrdinalIgnoreCase))
            : null;

    private static string? CommandName(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        string trimmed = command.Trim().Trim('"');
        return Path.GetFileNameWithoutExtension(trimmed);
    }
}

public sealed record AgentProviderProbeResult(
    AgentProviderDescriptor Provider,
    string? ExecutablePath,
    string? SearchPath,
    string? Error,
    string? CliVersion = null
)
{
    private static readonly Version s_minimumClaudeCodeVersion = new(2, 1, 355);

    public bool IsAvailable => ExecutablePath != null;
    public Version? MinimumVersion => Provider.Kind == AgentProviderKind.ClaudeCode ? s_minimumClaudeCodeVersion : null;
    public bool IsOutdated
    {
        get
        {
            if (MinimumVersion is not { } minimum || CliVersion is not { } version)
                return false;
            var core = version.AsSpan();
            int suffix = core.IndexOfAny('-', '+');
            bool prerelease = suffix >= 0 && core[suffix] == '-';
            return Version.TryParse(suffix < 0 ? core : core[..suffix], out var current)
                && (current < minimum || current == minimum && prerelease);
        }
    }
}

public enum AgentPermissionMode
{
    Supervised,
    AutoAcceptEdits,
    Auto,
    FullAccess,
}

public enum AgentPermissionDecision
{
    AllowOnce,
    AllowAlways,
    RejectOnce,
    RejectAlways,
}

public sealed record AgentPermissionOption(AgentPermissionDecision Decision, string Label);

public sealed record AgentPermissionRequest(
    string RequestId,
    Guid ThreadId,
    Guid TurnId,
    string ToolName,
    string? McpServerName = null,
    bool IsReadOnly = false,
    string? Description = null,
    IReadOnlyList<AgentPermissionOption>? Options = null
);

public sealed record AgentQuestionOption(string Label, string? Description = null);

public sealed record AgentQuestion(
    string Id,
    string Text,
    IReadOnlyList<AgentQuestionOption>? Options = null,
    bool IsSecret = false,
    string? Header = null,
    bool MultiSelect = false,
    bool IsOther = true
);

public sealed record AgentUserQuestionRequest(
    string RequestId,
    Guid ThreadId,
    Guid TurnId,
    IReadOnlyList<AgentQuestion> Questions
);
