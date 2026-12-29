using Reactive.Bindings;

namespace Beutl.Editor.Components.OutputTab;

// Follows the exports of one source, one after another, for the views that show how far they are. An export reports every
// frame, which is more often than anyone can read, so it publishes only some of the reports.
internal sealed class OutputProgressTracker : IOutputProgressSource
{
    internal static readonly TimeSpan PublishInterval = TimeSpan.FromMilliseconds(100);

    // The first frames take longer than those after them, so an estimate from them alone is far too long.
    internal static readonly TimeSpan EstimateDelay = TimeSpan.FromSeconds(2);

    private readonly ReactivePropertySlim<OutputProgress> _progress = new();
    private TimeSpan _publishedAt;

    public IReadOnlyReactiveProperty<OutputProgress> Progress => _progress;

    public void Start()
    {
        _publishedAt = TimeSpan.Zero;
        _progress.Value = new OutputProgress(OutputStage.Running);
    }

    // elapsed is the time since the start.
    public void Report(double ratio, TimeSpan elapsed)
    {
        if (ratio <= 0 || elapsed - _publishedAt < PublishInterval)
            return;

        _publishedAt = elapsed;
        _progress.Value = new OutputProgress(
            OutputStage.Running,
            ratio,
            elapsed < EstimateDelay ? null : OutputProgress.EstimateRemaining(ratio, elapsed));
    }

    // Shows how far something else is that makes the export.
    public void Follow(OutputProgress progress) => _progress.Value = progress;

    public void Publish() => _progress.Value = new OutputProgress(OutputStage.Publishing, 1);

    public void CompletePublishing() => _progress.Value = new OutputProgress(OutputStage.Published, 1);
}
