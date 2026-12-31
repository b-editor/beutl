using Beutl.Editor.VersionControl;

namespace Beutl.Services;

internal partial class VersionControlCoordinator
{
    private static bool PathsEqual(string left, string right)
    {
        return RepositoryInfo.AreSamePath(left, right);
    }

    private static bool NullablePathsEqual(string? left, string? right)
    {
        return left is null || right is null
            ? left is null && right is null
            : PathsEqual(left, right);
    }

    private static bool RepositoriesEqual(RepositoryInfo left, RepositoryInfo right)
    {
        return left.IsNestedInForeignRepo == right.IsNestedInForeignRepo
               && PathsEqual(left.RepoRoot, right.RepoRoot)
               && PathsEqual(left.ProjectRoot, right.ProjectRoot);
    }

    // Walks up from the path to the ancestor that is the root, and reports whether the path stays
    // inside it.
    private static bool TryGetPathRelativeToRoot(string root, string path)
    {
        string fullPath = Path.GetFullPath(path);
        string? ancestor = Path.GetDirectoryName(fullPath);
        while (ancestor is not null)
        {
            try
            {
                if (FilePathComparison.AreSameCanonicalPath(ancestor, root))
                {
                    string relativePath = Path.GetRelativePath(ancestor, fullPath);
                    return relativePath != ".."
                           && !relativePath.StartsWith(
                               $"..{Path.DirectorySeparatorChar}",
                               StringComparison.Ordinal)
                           && !Path.IsPathRooted(relativePath);
                }
            }
            catch (Exception ex) when (IsPathResolutionFailure(ex))
            {
                // An unresolvable or mutated child link must not stop the walk from reaching a
                // resolvable root ancestor.
            }

            ancestor = Path.GetDirectoryName(ancestor);
        }

        return false;
    }

    private static void EnsureProjectFileIsPhysicallyContained(
        RepositoryInfo repository,
        string projectFile)
    {
        if (!IsProjectFileContained(repository.ProjectRoot, projectFile))
        {
            throw new InvalidOperationException(
                $"The project file '{projectFile}' resolves outside the version-controlled project root.");
        }
    }

    internal static bool IsProjectFileContained(string projectRoot, string projectFile)
    {
        try
        {
            return FilePathComparison.IsSameOrDescendant(projectRoot, projectFile);
        }
        catch (Exception ex) when (IsPathResolutionFailure(ex))
        {
            // A folder above the project can be passed through and not listed. The links below it are followed all the same, so a file that
            // leads outside is refused here, too.
            if (FilePathComparison.TryResolveAsFarAsListed(projectRoot) is { } root && FilePathComparison.TryResolveAsFarAsListed(projectFile) is { } file)
                return FilePathComparison.IsSameOrDescendantCanonicalPath(root, file);

            // Only when the path cannot be canonicalized at all - a symbolic-link cycle, or a
            // component that cannot be read. A resolvable path that lands outside has already
            // returned false above, so this fallback cannot turn an escape into containment.
        }

        return TryGetPathRelativeToRoot(projectRoot, projectFile);
    }

    // A path that does not exist, cannot be read or is malformed, as opposed to a failure that has to
    // surface.
    private static bool IsPathResolutionFailure(Exception exception)
    {
        return exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or ArgumentException;
    }
}
