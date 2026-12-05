using Beutl.Editor.Components.OutputTab;

namespace Beutl.Services;

internal sealed partial class EditorWorkspace : IOutputRunHost
{
    IDisposable IOutputRunHost.TrackRunningOutput(OutputProfileItem item) => TrackRunningOutput(item);

    IRunningOutput? IOutputRunHost.FindRunningOutputWriting(string destination)
        => FindRunningOutputWriting(destination);

    // The output among those of either kind in every window that writes destination, or null. A profile and an
    // export an agent runs both name their file, so one keeps the other off it.
    internal IRunningOutput? FindRunningOutputWriting(string destination)
    {
        foreach (EditorService editor in Owner.EditorsOfEveryWindow)
        {
            foreach (IRunningOutput output in editor.RunningOutputs.Value)
            {
                if (output.DestinationFile is { } outputDestination
                    && AreSameDestination(destination, outputDestination))
                {
                    return output;
                }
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
            try
            {
                StringComparison comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), comparison);
            }
            catch (Exception inner) when (inner is ArgumentException or IOException or UnauthorizedAccessException)
            {
                return string.Equals(left, right, StringComparison.Ordinal);
            }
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
