using Reactive.Bindings;

namespace Beutl.Editor.Components.OutputTab;

internal enum OutputStage
{
    // It has to wait for its turn.
    Waiting,
    // The model that isolates voices is downloaded before the sound is mixed.
    Downloading,
    // The subjects of the pictures whose backgrounds are removed are looked for before anything renders.
    Analyzing,
    // The motion in slow videos is followed, so that they have frames in between.
    AnalyzingMotion,
    // The loudness of the sound is measured, so that it can be given another one.
    Measuring,
    Running,
    // Everything is encoded, and the files are put in place, which takes a while for a long image sequence.
    Publishing,
    // The files are in place, so there is nothing left to stop. An agent's export still checks its audio.
    Published,
}

// What an export that another computer makes is at.
internal enum OutputStep
{
    Preparing,
    Sending,
    // The other computer makes something else first.
    Waiting,
    Exporting,
    Receiving,
}

// How far that is. Done and Total are the bytes that are sent or received, and Ratio is that of the step.
internal readonly record struct OutputStepProgress(OutputStep Step, double? Ratio = null, long Done = 0, long Total = 0)
{
    // Nothing is heard of the other computer now.
    public bool IsCutOff { get; init; }

    // Beutl was closed while the other computer exported, and the files are there.
    public bool WasMadeMeanwhile { get; init; }
}

// How far an export is, as it is shown. The ratio and the time the rest takes are null while they are not known. Elsewhere tells
// more of one that another computer makes.
internal readonly record struct OutputProgress(OutputStage Stage, double? Ratio = null, TimeSpan? Remaining = null, OutputStepProgress? Elsewhere = null)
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
