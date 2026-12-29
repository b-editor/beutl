using Microsoft.Extensions.Logging;

namespace Beutl.Agents;

// Whether the user has to sign in to a provider, as its agents say it. It is live only, never stored.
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
            // What is set now is not what a session that could not be opened left.
            session.IsAuthStateOfFailedOpen = false;
            if (state == AgentAuthState.Unknown && session.AuthState == AgentAuthState.Unknown)
                return;
            var previous = GetAuthState(providerId);
            session.AuthState = state;
            // A sign-in in one process invalidates older sign-out reports from its peers.
            if (state is AgentAuthState.Authenticated or AgentAuthState.NotRequired)
            {
                foreach (var other in _sessions.Values)
                {
                    if (other.ProviderId == providerId && other.AuthState == AgentAuthState.Unauthenticated)
                    {
                        other.AuthState = AgentAuthState.Unknown;
                        other.IsAuthStateOfFailedOpen = false;
                    }
                }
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

    // An agent that is signed out starts no session, so what a session that could not be opened said stays when it was that the
    // user has to sign in. It holds until the next open, which has its own say.
    private void EndFailedOpen(Session session)
    {
        lock (_authGate)
        {
            // A state that was kept already is of an earlier open: this one has said nothing.
            if (!session.IsAuthStateOfFailedOpen && session.AuthState == AgentAuthState.Unauthenticated)
            {
                session.IsAuthStateOfFailedOpen = true;
                return;
            }
        }
        SetAuthState(session, AgentAuthState.Unknown);
    }

    // A new session has said what it has to say by the time it is open. One that said nothing leaves nothing of what was kept,
    // while a reused one has not been asked again.
    private void EndOpen(Session session, bool isNewSession)
    {
        if (isNewSession && session.IsAuthStateOfFailedOpen)
            SetAuthState(session, AgentAuthState.Unknown);
        session.IsAuthStateOfFailedOpen = false;
    }

    private void ForgetAuthStates()
    {
        foreach (var session in _sessions.Values)
            SetAuthState(session, AgentAuthState.Unknown);
    }

    // A worker that ends closes no session, so what its sessions said has to be taken back here. In order with the events, so
    // that what the next worker says stays.
    private void OnConnectionLost() => _timeline.Writer.TryWrite(new(null, null, Action: () =>
    {
        ForgetAuthStates();
        return Task.CompletedTask;
    }));

    // After the events that are on their way, such as what a session said before it failed.
    private Task InTimelineOrderAsync(Action action) => InTimelineAsync(() =>
    {
        action();
        return Task.FromResult(true);
    });
}
