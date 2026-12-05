using Beutl.Editor.Components.OutputTab;

namespace Beutl.Services;

internal sealed partial class EditorWorkspace : IOutputRunHost
{
    IDisposable IOutputRunHost.TrackRunningOutput(OutputProfileItem item) => TrackRunningOutput(item);

    IRunningOutput? IOutputRunHost.FindRunningOutputWriting(string destination)
        => FindRunningOutputWriting(destination);

    // The output among those of every project of this window that writes destination, or null.
    internal IRunningOutput? FindRunningOutputWriting(string destination)
    {
        foreach (IRunningOutput output in Owner.RunningOutputs.Value)
        {
            if (output is OutputProfileItem profile
                && profile.RunningDestination is { } profileDestination
                && AreSameDestination(destination, profileDestination))
            {
                return output;
            }
        }

        return null;
    }

    private static bool AreSameDestination(string left, string right)
    {
        try
        {
            return FilePathComparison.AreSameCanonicalPath(left, right);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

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
