namespace Beutl.Agents;

// How much is used of a limit of the provider's plan, which counts in a window such as five hours or a week. Model names the
// model that it is for, unless it is for all of them. Once it is reached, the provider takes no more requests until it resets.
public sealed record AgentUsageLimit(
    double UsedPercent,
    int? WindowMinutes = null,
    DateTimeOffset? ResetsAt = null,
    string? Model = null,
    bool IsReached = false
);

// What a provider reported of its plan. Empty without a plan, as with an API key.
public sealed record AgentUsageLimits(IReadOnlyList<AgentUsageLimit> Limits, DateTimeOffset ReportedAt);

public sealed record AgentUsageLimitRequest(
    AgentProviderKind Provider,
    string ExecutablePath,
    string WorkingDirectory,
    IReadOnlyList<string>? Arguments = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    Guid? ThreadId = null
);
