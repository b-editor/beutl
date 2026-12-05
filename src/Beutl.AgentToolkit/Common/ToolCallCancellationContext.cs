namespace Beutl.AgentToolkit.Common;

// The cancellation token of the MCP tool call that is running in this async flow. ToolErrorMapper uses it to tell
// a cancellation the caller asked for from an unrelated OperationCanceledException.
internal static class ToolCallCancellationContext
{
    private static readonly AsyncLocal<CancellationToken> s_requestToken = new();

    internal static CancellationToken RequestToken => s_requestToken.Value;

    internal static IDisposable Begin(CancellationToken token)
    {
        CancellationToken previous = s_requestToken.Value;
        s_requestToken.Value = token;
        return new Scope(previous);
    }

    private sealed class Scope(CancellationToken previous) : IDisposable
    {
        public void Dispose() => s_requestToken.Value = previous;
    }
}
