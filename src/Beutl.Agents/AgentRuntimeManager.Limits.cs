using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Beutl.Agents;

public sealed partial class AgentRuntimeManager
{
    // How long what a provider reported stands for what it would report now.
    private static readonly TimeSpan s_usageLimitsLifetime = TimeSpan.FromMinutes(5);

    // An account without a plan is asked less often, as only another sign-in changes its answer.
    private static readonly TimeSpan s_noPlanLifetime = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<string, AgentUsageLimits> _usageLimits = new(StringComparer.Ordinal);

    // When each provider was last asked.
    private readonly ConcurrentDictionary<string, long> _usageLimitRequests = new(StringComparer.Ordinal);

    // A provider reported the limits of its plan, whichever thread it did so in. The argument is the provider's ID. Raised on
    // the runtime's threads, so a handler must not block.
    public event Action<string>? UsageLimitsChanged;

    // The limits as the provider last reported them, which it does at the end of each turn. Null before the first time.
    public AgentUsageLimits? GetUsageLimits(string providerId) => _usageLimits.GetValueOrDefault(providerId);

    // Asks the provider before a message goes to it, unless it was asked a moment ago. Its CLI is started for that while the
    // thread has no open session. Does nothing without Node.js: that is not worth a download, and who only opens a thread
    // has not asked for one.
    public async Task RequestUsageLimitsAsync(
        AgentProviderDescriptor provider,
        Guid? threadId = null,
        CancellationToken cancellationToken = default
    )
    {
        var known = GetUsageLimits(provider.Id);
        // No ACP agent reports any.
        if (
            provider.Kind == AgentProviderKind.Acp
            || (
                known is not null
                && DateTimeOffset.UtcNow - known.ReportedAt
                    < (known.Limits.Count == 0 ? s_noPlanLifetime : s_usageLimitsLifetime)
            )
            || (
                _usageLimitRequests.TryGetValue(provider.Id, out long asked)
                && Stopwatch.GetElapsedTime(asked) < s_usageLimitsLifetime
            )
            || !_bridge.HasNode
        )
            return;

        _usageLimitRequests[provider.Id] = Stopwatch.GetTimestamp();
        // Not in the project's folder: the plan is the account's, and the settings in a project can run commands as a CLI starts
        // there, which nobody who only writes something has agreed to.
        var limits = await Task.Run(
                () =>
                    DiscoverAsync(
                        provider,
                        (executable, environment, ct) =>
                            _bridge.ReadUsageLimitsAsync(
                                new AgentUsageLimitRequest(
                                    provider.Kind,
                                    executable,
                                    _store.BeutlHome,
                                    provider.Arguments,
                                    environment,
                                    threadId
                                ),
                                ct
                            ),
                        "Could not read the usage limits of agent provider {ProviderId}.",
                        cancellationToken
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);
        // A turn that ended meanwhile may have reported newer ones.
        if (limits is not null && ReferenceEquals(GetUsageLimits(provider.Id), known))
            SetUsageLimits(provider.Id, limits);
    }

    private void SetUsageLimits(string providerId, IReadOnlyList<AgentUsageLimit> limits)
    {
        _usageLimits[providerId] = new AgentUsageLimits(limits, DateTimeOffset.UtcNow);
        try
        {
            UsageLimitsChanged?.Invoke(providerId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An agent usage limits consumer failed.");
        }
    }
}
