using System.Text.RegularExpressions;

namespace Beutl.Agents;

public enum AgentDiagnosticKind
{
    CliMissing,
    AuthRequired,
    OutdatedCli,
    RateLimited,
    McpUnavailable,
    SessionUnavailable,
    Generic,
}

public sealed record AgentDiagnostic(
    AgentDiagnosticKind Kind,
    AgentProviderDescriptor? Provider,
    string? RawMessage,
    string? Command = null,
    string? CliVersion = null,
    Version? MinimumVersion = null
);

public static partial class AgentDiagnosticClassifier
{
    public static AgentDiagnostic? FromProbe(AgentProviderProbeResult probe)
    {
        if (!probe.IsAvailable)
            return Create(AgentDiagnosticKind.CliMissing, probe.Provider, probe.Error);
        return probe.IsOutdated
            ? Create(AgentDiagnosticKind.OutdatedCli, probe.Provider, probe.ExecutablePath) with
            {
                CliVersion = probe.CliVersion,
                MinimumVersion = probe.MinimumVersion,
            }
            : null;
    }

    public static AgentDiagnostic FromFailure(
        string error,
        AgentProviderDescriptor? provider,
        AgentDiagnosticKind? kind = null
    ) => Create(kind ?? Classify(error), provider, error);

    public static bool IsMissingProviderSession(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return false;

        ReadOnlySpan<string> patterns =
        [
            "no conversation found with session id",
            "conversation not found",
            "session not found",
            "unknown session",
            "session does not exist",
            "session has expired",
            "thread not found",
            "thread does not exist",
            "no rollout found for thread",
            "rollout not found",
            "no message found with message.uuid",
            "turn not found",
            "could not find thread",
            "could not find session",
            "could not find conversation",
        ];
        foreach (string pattern in patterns)
        {
            if (error.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static AgentDiagnosticKind Classify(string error)
    {
        bool HasAny(params string[] patterns) =>
            patterns.Any(pattern => error.Contains(pattern, StringComparison.OrdinalIgnoreCase));

        if (
            HasAny(
                "beutl mcp launcher",
                "beutl mcp endpoint",
                "live mcp did not start",
                "live mcp endpoint",
                "mcp server 'beutl' failed"
            )
        )
            return AgentDiagnosticKind.McpUnavailable;
        if (HasAny("could not find an executable for", "executable not found", "command not found"))
            return AgentDiagnosticKind.CliMissing;
        if (
            HasAny(
                "unsupported cli version",
                "claude code version is too old",
                "update claude code",
                "upgrade claude code"
            )
        )
            return AgentDiagnosticKind.OutdatedCli;
        if (
            RateLimitCode().IsMatch(error)
            || HasAny(
                "rate limit",
                "rate_limit",
                "rate-limit",
                "ratelimit",
                "quota",
                "too many requests",
                "usage limit",
                "usage_limit",
                "you've hit your"
            )
        )
            return AgentDiagnosticKind.RateLimited;
        if (
            UnauthorizedCode().IsMatch(error)
            || HasAny(
                "not logged in",
                "not signed in",
                "authentication required",
                "authentication_error",
                "authentication failed",
                "authentication expired",
                "login required",
                "please run /login",
                "please sign in",
                "please log in",
                "missing api key",
                "api key is missing",
                "api key is not set",
                "invalid api key",
                "invalid_api_key",
                "invalid x-api-key",
                "token expired",
                "token has expired",
                "token_expired",
                "credentials have expired",
                "access token could not be refreshed"
            )
            || HasAny("missing environment variable", "required environment variable") && HasAny("_api_key")
        )
            return AgentDiagnosticKind.AuthRequired;
        if (IsMissingProviderSession(error))
            return AgentDiagnosticKind.SessionUnavailable;
        return AgentDiagnosticKind.Generic;
    }

    public static string? GetInstallCommand(AgentProviderDescriptor provider) =>
        provider.Kind switch
        {
            AgentProviderKind.ClaudeCode => "npm install -g @anthropic-ai/claude-code",
            AgentProviderKind.Codex => "npm install -g @openai/codex",
            _ => AgentProviderPresets.FindForProvider(provider)?.InstallCommand,
        };

    private static AgentDiagnostic Create(AgentDiagnosticKind kind, AgentProviderDescriptor? provider, string? message)
    {
        string? command = (kind, provider?.Kind) switch
        {
            (AgentDiagnosticKind.AuthRequired, AgentProviderKind.ClaudeCode) => "claude auth login",
            (AgentDiagnosticKind.AuthRequired, AgentProviderKind.Codex) => "codex login",
            (AgentDiagnosticKind.OutdatedCli, AgentProviderKind.ClaudeCode) => "claude update",
            (AgentDiagnosticKind.OutdatedCli, AgentProviderKind.Codex) => "npm install -g @openai/codex@latest",
            _ => null,
        };
        if (command is null && kind == AgentDiagnosticKind.CliMissing && provider is not null)
            command = GetInstallCommand(provider);

        return new(kind, provider, message, command);
    }

    [GeneratedRegex(@"\b429\b", RegexOptions.CultureInvariant)]
    private static partial Regex RateLimitCode();

    [GeneratedRegex(@"\b401\b|\bunauthorized\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex UnauthorizedCode();
}
