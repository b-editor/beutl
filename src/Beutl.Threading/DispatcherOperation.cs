
namespace Beutl.Threading;

internal sealed class DispatcherOperation
{
    private static readonly ContextCallback s_runCallback = static state => ((Action)state!)();
    private readonly Action? _onCancel;
    private ExecutionContext? _executionContext;
    private int _completed;

    public DispatcherOperation(Action action, DispatchPriority priority, CancellationToken ct, Action? onCancel = null)
    {
        Action = action;
        Priority = priority;
        Token = ct;
        _onCancel = onCancel;
        if (!ExecutionContext.IsFlowSuppressed())
        {
            _executionContext = ExecutionContext.Capture();
        }
    }

    public Action Action { get; }

    public DispatchPriority Priority { get; }

    public CancellationToken Token { get; }

    public ExecutionContext? ExecutionContext => _executionContext;

    public bool HasCancelCallback => _onCancel is not null;

    public void Run()
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
            return;

        ExecutionContext? ctx = Interlocked.Exchange(ref _executionContext, null);
        if (Token.IsCancellationRequested)
        {
            ctx?.Dispose();
            _onCancel?.Invoke();
            return;
        }

        if (ctx is not null)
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

    public void Cancel()
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
            return;

        Interlocked.Exchange(ref _executionContext, null)?.Dispose();
        _onCancel?.Invoke();
    }
}
