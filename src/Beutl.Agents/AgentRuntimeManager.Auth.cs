using Microsoft.Extensions.Logging;

namespace Beutl.Agents;

public sealed partial class AgentRuntimeManager
{
    private readonly object _authGate = new();

    public event Action<string>? AuthStatusChanged;

    public AgentAuthState GetAuthState(string providerId)
    {
        lock (_authGate)
        {
            var state = AgentAuthState.Unknown;
            foreach (var session in _sessions.Values)
            {
                if (session.ProviderId != providerId)
                    continue;
                if (session.AuthState == AgentAuthState.Unauthenticated)
                    return AgentAuthState.Unauthenticated;
                if (session.AuthState == AgentAuthState.Authenticated || state == AgentAuthState.Unknown)
                    state = session.AuthState;
            }
            return state;
        }
    }

    private void SetAuthState(Session session, AgentAuthState state)
    {
        if (session.ProviderId is not { } providerId)
            return;
        lock (_authGate)
        {
            if (state == AgentAuthState.Unknown && session.AuthState == AgentAuthState.Unknown)
                return;
            var previous = GetAuthState(providerId);
            session.AuthState = state;
            // A sign-in in one process invalidates older sign-out reports from its peers.
            if (state is AgentAuthState.Authenticated or AgentAuthState.NotRequired)
            {
                foreach (var other in _sessions.Values)
                    if (other.ProviderId == providerId && other.AuthState == AgentAuthState.Unauthenticated)
                        other.AuthState = AgentAuthState.Unknown;
            }
            if (previous == GetAuthState(providerId))
                return;
        }

        try
        {
            AuthStatusChanged?.Invoke(providerId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An agent auth status consumer failed.");
        }
    }
}
