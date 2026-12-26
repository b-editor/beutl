
namespace Beutl.Threading;

internal sealed class DispatcherOperation
{
    private static readonly ContextCallback s_runCallback = static state => ((Action)state!)();

    public DispatcherOperation(Action action, DispatchPriority priority, CancellationToken ct)
    {
        Action = action;
        Priority = priority;
        Token = ct;
        if (!ExecutionContext.IsFlowSuppressed())
        {
            ExecutionContext = ExecutionContext.Capture();
        }
    }

    public Action Action { get; }

    public DispatchPriority Priority { get; }

    public CancellationToken Token { get; }

    public ExecutionContext? ExecutionContext { get; }

    public void Run()
    {
        if (Token.IsCancellationRequested)
        {
            ExecutionContext?.Dispose();
            return;
        }

        if (ExecutionContext is { } ctx)
        {
            try
            {
                ExecutionContext.Run(ctx, s_runCallback, Action);
            }
            finally
            {
                // Release the ExecutionContext even if Action() throws.
                ctx.Dispose();
            }
        }
        else
        {
            Action();
        }
    }
}
