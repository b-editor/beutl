namespace Beutl.Services;

internal enum PackageLinkLaunchAction
{
    StartApplication,
    Forwarded,
    Failed,
}

internal sealed record PackageLinkLaunchResult(
    PackageLinkLaunchAction Action,
    PackageLinkBroker? Broker,
    string[] Arguments
);

internal static class PackageLinkLauncher
{
    // How long a start waits for a running process that is still starting itself, before it goes on by itself.
    private static readonly TimeSpan s_startupWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_startupPollInterval = TimeSpan.FromMilliseconds(250);

    public static async Task<PackageLinkLaunchResult> PrepareAsync(
        string[] arguments,
        string? pipeName = null,
        TimeSpan? forwardingTimeout = null,
        TimeSpan? startupWait = null
    )
    {
        if (arguments.Length == 0 || !arguments.All(argument => BeutlLinkRequest.TryParse(argument, out _)))
        {
            if (PackageLinkBroker.TryCreate(pipeName) is { } owner)
                return new(PackageLinkLaunchAction.StartApplication, owner, arguments);

            return await HandOffAsync(arguments, pipeName, startupWait ?? s_startupWait).ConfigureAwait(false);
        }

        using var timeout = new CancellationTokenSource(forwardingTimeout ?? TimeSpan.FromSeconds(10));
        int next = 0;
        while (!timeout.IsCancellationRequested)
        {
            // A failed forward is not permission to start another application. Only a
            // newly acquired ownership lock allows takeover if the previous process exits.
            if (PackageLinkBroker.TryCreate(pipeName) is { } broker)
                return new(PackageLinkLaunchAction.StartApplication, broker, arguments[next..]);

            if (await PackageLinkBroker.TryForwardAsync(arguments[next], pipeName, timeout.Token).ConfigureAwait(false))
            {
                if (++next == arguments.Length)
                    return new(PackageLinkLaunchAction.Forwarded, null, []);
                continue;
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                break;
            }
        }

        return new(PackageLinkLaunchAction.Failed, null, []);
    }

    // Asks the process that owns the pipe to open a window for this start (#5307). Only a start that does not own the pipe
    // waits, and only for an answer of the owner, which never waits for a start, so two starts cannot wait for each other. A
    // start that is refused, gets no answer, or waits longer than startupWait for the owner to finish starting goes on by
    // itself, as every start did before; it owns the pipe if the owner has gone meanwhile.
    private static async Task<PackageLinkLaunchResult> HandOffAsync(
        string[] arguments,
        string? pipeName,
        TimeSpan startupWait
    )
    {
        string[] request = LaunchArguments.Resolve(arguments);
        long deadline = Environment.TickCount64 + (long)startupWait.TotalMilliseconds;
        while (true)
        {
            LaunchAnswer? answer = await PackageLinkBroker
                .TryRequestWindowAsync(request, pipeName)
                .ConfigureAwait(false);
            if (answer == LaunchAnswer.Accepted)
                return new(PackageLinkLaunchAction.Forwarded, null, []);

            if (answer != LaunchAnswer.Starting || Environment.TickCount64 >= deadline)
                break;

            await Task.Delay(s_startupPollInterval).ConfigureAwait(false);
            if (PackageLinkBroker.TryCreate(pipeName) is { } owner)
                return new(PackageLinkLaunchAction.StartApplication, owner, arguments);
        }

        return new(PackageLinkLaunchAction.StartApplication, PackageLinkBroker.TryCreate(pipeName), arguments);
    }
}
