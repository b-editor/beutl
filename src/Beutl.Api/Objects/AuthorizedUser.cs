using Beutl.Api.Clients;
using Nito.AsyncEx;

namespace Beutl.Api.Objects;

public class AuthenticatedUser(
    Profile profile,
    AuthResponse response,
    BeutlApiApplication clients,
    DateTime writeTime)
{
    private readonly object _stateGate = new();
    private AuthResponse _response = response;
    private DateTime _writeTime = writeTime;

    public Profile Profile { get; } = profile;

    public string Token
    {
        get
        {
            lock (_stateGate)
                return _response.Token;
        }
    }

    public AsyncLock Lock => clients.Lock;

    // Set once this session has read or saved user.json.
    internal bool HasSavedFile { get; set; }

    // Set when this session ends because another process signed out.
    internal bool SignedOutElsewhere { get; set; }

    public ValueTask RefreshAsync(
        CancellationToken cancellationToken,
        bool force = false)
        => clients.RefreshAuthenticatedUserAsync(this, force, cancellationToken);

    internal (AuthResponse Response, DateTime WriteTime) GetAuthenticationState()
    {
        lock (_stateGate)
            return (_response, _writeTime);
    }

    internal void CommitAuthenticationState(AuthResponse nextResponse, DateTime nextWriteTime)
    {
        ArgumentNullException.ThrowIfNull(nextResponse);
        lock (_stateGate)
        {
            _response = nextResponse;
            _writeTime = nextWriteTime;
        }
    }

    internal void SetWriteTime(DateTime value)
    {
        lock (_stateGate)
            _writeTime = value;
    }
}
