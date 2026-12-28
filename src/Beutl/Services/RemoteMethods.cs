using System.Collections.Concurrent;
using System.Text.Json;
using Beutl.RemoteControl;

namespace Beutl.Services;

// The methods phones and computers call, each behind the capability they must negotiate in initialize to use it, and the
// notifications sent to those that negotiated one.
internal sealed class RemoteMethods
{
    private readonly Dictionary<string, (string Capability, Func<RemoteSession, JsonElement?, CancellationToken, Task<object?>> Handle)> _methods =
        new(StringComparer.Ordinal);
    private readonly List<string> _capabilities = [];
    private readonly List<string> _computerCapabilities = [];
    private readonly ConcurrentDictionary<RemoteSession, byte> _sessions = new();

    public IReadOnlyList<string> Capabilities => _capabilities;

    // Those that only a linked computer gets.
    public IReadOnlyList<string> ComputerCapabilities => _computerCapabilities;

    public void Add<TResult>(string capability, string method, Func<RemoteSession, CancellationToken, Task<TResult>> handle)
        => Register(capability, method, async (session, _, cancellationToken) => await handle(session, cancellationToken).ConfigureAwait(false));

    public void Add<TParams, TResult>(string capability, string method,
        Func<RemoteSession, TParams, CancellationToken, Task<TResult>> handle)
        => Register(capability, method, async (session, parameters, cancellationToken) =>
            await handle(session, ReadParameters<TParams>(parameters), cancellationToken).ConfigureAwait(false));

    public void AddForComputers<TParams, TResult>(string capability, string method,
        Func<RemoteSession, TParams, CancellationToken, Task<TResult>> handle)
    {
        _methods.Add(method, (capability, async (session, parameters, cancellationToken) =>
            await handle(session, ReadParameters<TParams>(parameters), cancellationToken).ConfigureAwait(false)));
        if (!_computerCapabilities.Contains(capability))
            _computerCapabilities.Add(capability);
    }

    private void Register(string capability, string method, Func<RemoteSession, JsonElement?, CancellationToken, Task<object?>> handle)
    {
        _methods.Add(method, (capability, handle));
        AddCapability(capability);
    }

    // A capability can also extend existing methods without adding one of its own.
    public void AddCapability(string capability)
    {
        if (!_capabilities.Contains(capability))
            _capabilities.Add(capability);
    }

    // Called once a session is initialized, on a new session and on one that was initialized again.
    public void Attach(RemoteSession session)
    {
        session.RequestHandler = HandleAsync;
        session.Closed += (_, _) => _sessions.TryRemove(session, out _);
        _sessions.TryAdd(session, 0);
        if (session.IsClosed) _sessions.TryRemove(session, out _);
    }

    // Sends to every session that negotiated the capability. A session that is between transports gets it when it
    // resumes.
    public void Notify<T>(string capability, string method, T parameters, Func<RemoteSession, bool>? where = null)
    {
        JsonElement? element = null;
        foreach (RemoteSession session in _sessions.Keys)
        {
            if (session.IsClosed || !session.Supports(capability))
                continue;
            if (where is not null && !where(session))
                continue;
            element ??= RemoteJson.ToElement(parameters);
            session.Notify(method, element);
        }
    }

    private async Task<JsonElement?> HandleAsync(RemoteSession session, string method, JsonElement? parameters,
        CancellationToken cancellationToken)
    {
        if (!_methods.TryGetValue(method, out var entry))
            throw new RemoteRpcException(RemoteErrorCodes.MethodNotFound, $"Unknown method: {method}");
        if (!session.Supports(entry.Capability))
            throw new RemoteRpcException(RemoteErrorCodes.CapabilityNotNegotiated,
                $"{method} needs the \"{entry.Capability}\" capability.");
        object? result = await entry.Handle(session, parameters, cancellationToken).ConfigureAwait(false);
        return result is null ? null : JsonSerializer.SerializeToElement(result, result.GetType(), RemoteJson.Options);
    }

    private static T ReadParameters<T>(JsonElement? parameters)
    {
        try
        {
            if (parameters is { } element && element.Deserialize<T>(RemoteJson.Options) is { } value)
                return value;
        }
        catch (JsonException ex)
        {
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, ex.Message);
        }
        throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The parameters are missing.");
    }
}
