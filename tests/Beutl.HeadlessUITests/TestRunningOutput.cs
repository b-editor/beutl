using Beutl.Editor.Components.OutputTab;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// A running export that a test moves on.
internal sealed class TestRunningOutput(string name, Guid? agentThreadId = null) : IRunningOutput
{
    public ReactivePropertySlim<OutputProgress> Progress { get; } = new();

    public int StopCount { get; private set; }

    public string Name => name;

    public string Title => $"Launch.scene - {name}";

    public string? DestinationFile { get; init; }

    public bool IsByAgent { get; init; } = true;

    public Guid? AgentThreadId => agentThreadId;

    IReadOnlyReactiveProperty<OutputProgress> IRunningOutput.Progress => Progress;

    public void Stop() => StopCount++;

    public void StopWithItsQueue() => StopCount++;
}
