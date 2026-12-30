using Beutl.Editor.Components.OutputTab;

namespace Beutl.Services;

internal sealed partial class EditorWorkspace : IOutputRunHost
{
    IDisposable IOutputRunHost.TrackRunningOutput(OutputProfileItem item) => TrackRunningOutput(item);

    IRunningOutput? IOutputRunHost.FindRunningOutputWriting(string destination)
        => FindRunningOutputWriting(destination);

    // The output among those of either kind in every window that writes destination, or null. A profile and an
    // export an agent runs both name their file, so one keeps the other off it.
    internal IRunningOutput? FindRunningOutputWriting(string destination) => FindRunningOutputWriting(Owner, destination);

    internal static IRunningOutput? FindRunningOutputWriting(EditorService editors, string destination)
    {
        foreach (EditorService editor in editors.EditorsOfEveryWindow)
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
            return FilePathComparison.AreSameCanonicalPath(left, right)
                   || AreSameUnpublishedDestination(left, right);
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

    // A destination usually does not exist while its run writes it, and canonical resolution keeps the spelling of a
    // missing name. Two spellings that differ only in case name one file on a volume that ignores case.
    private static bool AreSameUnpublishedDestination(string left, string right)
    {
        string leftPath = Path.GetFullPath(left);
        string rightPath = Path.GetFullPath(right);
        if (string.Equals(leftPath, rightPath, StringComparison.Ordinal))
            return true;

        string leftName = Path.GetFileName(leftPath);
        string rightName = Path.GetFileName(rightPath);
        if (string.Equals(leftName, rightName, StringComparison.Ordinal)
            || !string.Equals(leftName, rightName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? leftDirectory = Path.GetDirectoryName(leftPath);
        string? rightDirectory = Path.GetDirectoryName(rightPath);
        return leftDirectory is not null
               && rightDirectory is not null
               && FilePathComparison.AreSameCanonicalPath(leftDirectory, rightDirectory)
               && NamesIgnoreCase(leftDirectory);
    }

    // Asks the volume whether it resolves a name in another case, without creating anything. An entry already in
    // the destination directory answers for that directory; a directory with no entry to ask about falls back to
    // how its own name resolves in its parent.
    private static bool NamesIgnoreCase(string directory)
    {
        if (FirstEntryWithALetter(directory) is { } entry)
            return FilePathComparison.AreSameCanonicalPath(entry, ToggleNameCase(entry));

        string alternate = ToggleNameCase(directory);
        return !string.Equals(alternate, directory, StringComparison.Ordinal)
               && FilePathComparison.AreSameCanonicalPath(directory, alternate);
    }

    private static string? FirstEntryWithALetter(string directory)
    {
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                // A link can resolve its alternate spelling to a different entry's target, which says nothing
                // about the directory's own case rule.
                if (!string.Equals(ToggleNameCase(entry), entry, StringComparison.Ordinal)
                    && (File.GetAttributes(entry) & FileAttributes.ReparsePoint) == 0)
                {
                    return entry;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // An unreadable directory leaves its own name as the only answer.
        }

        return null;
    }

    private static string ToggleNameCase(string path)
    {
        string name = Path.GetFileName(path);
        for (int i = 0; i < name.Length; i++)
        {
            if (!char.IsLetter(name[i]))
                continue;

            char toggled = char.IsUpper(name[i]) ? char.ToLowerInvariant(name[i]) : char.ToUpperInvariant(name[i]);
            return Path.Combine(Path.GetDirectoryName(path)!, name[..i] + toggled + name[(i + 1)..]);
        }

        return path;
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
