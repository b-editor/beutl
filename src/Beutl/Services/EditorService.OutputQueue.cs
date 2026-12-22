namespace Beutl.Services;

public sealed partial class EditorService
{
    private OutputQueueCoordinator _outputQueue;

    // The application-wide queue of checked output profiles. A service made outside the application has a queue of
    // its own; MainViewModel swaps that for the runtime's, so every window runs through one queue.
    internal OutputQueueCoordinator OutputQueue => _outputQueue;

    internal void UseOutputQueue(OutputQueueCoordinator outputQueue)
    {
        if (ReferenceEquals(_outputQueue, outputQueue))
            return;

        OutputQueueCoordinator previous = _outputQueue;
        previous.Detach(this);
        previous.Dispose();
        _outputQueue = outputQueue;
        outputQueue.Attach(this);
    }
}
