using Reactive.Bindings;

namespace Beutl.Editor.Components.OutputTab;

internal enum OutputStage
{
    // It has to wait for its turn.
    Waiting,
    Running,

    // Everything is encoded, and the files are put in place, which takes a while for a long image sequence.
    Publishing,

    // The files are in place, so there is nothing left to stop. An agent's export still checks its audio.
    Published,
}

// How far an export is, as it is shown. The ratio and the time the rest takes are null while they are not known.
internal readonly record struct OutputProgress(OutputStage Stage, double? Ratio = null, TimeSpan? Remaining = null)
{
    // The rest is as slow as the part that is done.
    internal static TimeSpan EstimateRemaining(double ratio, TimeSpan elapsed) => elapsed * ((1 / ratio) - 1);
}

// An output context that tells how far its export is.
internal interface IOutputProgressSource
{
    // Published from the threads the export runs on.
    IReadOnlyReactiveProperty<OutputProgress> Progress { get; }
}
