using Beutl.Editor.Components.OutputTab;

namespace Beutl.Services;

internal sealed partial class EditorWorkspace : IOutputRunHost
{
    IDisposable IOutputRunHost.TrackRunningOutput(OutputProfileItem item) => TrackRunningOutput(item);

    // The output keeps the project's session busy and counts among the running outputs of the editor service, which
    // shows those of every project.
    internal IDisposable TrackRunningOutput(IRunningOutput output)
    {
        IDisposable activity = Activity.Begin(SessionActivityKind.Output);
        IDisposable shown = Owner.TrackRunningOutputOfAnyProject(output);
        return Disposable.Create(() =>
        {
            shown.Dispose();
            activity.Dispose();
        });
    }
}
