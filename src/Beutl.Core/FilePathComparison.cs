using System.Text;

namespace Beutl;

/// <summary>Compares file paths after resolving their existing filesystem identity.</summary>
/// <remarks>
/// Existing components are rewritten to their on-disk spelling and symbolic links are followed.
/// Dot segments are applied after resolving any preceding symbolic link. Nonexistent suffixes
/// retain their lexical spelling. Results describe a point-in-time lookup and do not lock the
/// inspected entries against concurrent replacement. If several non-exact case/normalization
/// candidates are visible, the supplied spelling is retained rather than guessing which distinct
/// entry the filesystem resolved.
/// </remarks>
public static partial class FilePathComparison
{
    private const int MaxSymbolicLinkHops = 64;

    /// <summary>Determines whether two paths have the same canonical spelling.</summary>
    public static bool AreSameCanonicalPath(string left, string right)
        => AreSameCanonicalPath(CreateResolutionContext(), left, right);

    // Shares a caller's resolution context, so repeated comparisons can reuse its listing cache.
    internal static bool AreSameCanonicalPath(ResolutionContext context, string left, string right)
    {
        ValidatePath(left, nameof(left));
        ValidatePath(right, nameof(right));

        return string.Equals(
            context.ResolveCanonicalPath(left),
            context.ResolveCanonicalPath(right),
            StringComparison.Ordinal);
    }

    /// <summary>Determines whether a path is the root itself or one of its descendants.</summary>
    public static bool IsSameOrDescendant(string root, string path)
    {
        ValidatePath(root, nameof(root));
        ValidatePath(path, nameof(path));

        ResolutionContext context = CreateResolutionContext();
        string canonicalRoot = Path.TrimEndingDirectorySeparator(
            context.ResolveCanonicalPath(root));
        string canonicalPath = Path.TrimEndingDirectorySeparator(
            context.ResolveCanonicalPath(path));
        return IsSameOrDescendantCanonicalPath(canonicalRoot, canonicalPath);
    }

    // Inputs must be canonical paths with trailing directory separators trimmed.
    internal static bool IsSameOrDescendantCanonicalPath(string canonicalRoot, string canonicalPath)
    {
        if (string.Equals(canonicalRoot, canonicalPath, StringComparison.Ordinal))
        {
            return true;
        }

        string prefix = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalRoot
            : canonicalRoot + Path.DirectorySeparatorChar;
        return canonicalPath.StartsWith(prefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// Tries to determine whether two single-component child paths identify the same canonical path.
    /// </summary>
    /// <remarks>
    /// The method returns <see langword="false"/> when case- or normalization-variant children are
    /// both absent or when their filesystem metadata cannot be inspected. A successful result is
    /// only a snapshot; callers that mutate either path still need an operation-specific ownership
    /// mechanism.
    /// </remarks>
    public static bool TryAreSameChildPath(
        string parentPath,
        string leftName,
        string rightName,
        out bool areSame)
        => TryAreSameChildPath(
            CreateResolutionContext(),
            parentPath,
            leftName,
            rightName,
            out areSame);

    internal static bool TryAreSameChildPath(
        ResolutionContext context,
        string parentPath,
        string leftName,
        string rightName,
        out bool areSame)
    {
        ValidatePath(parentPath, nameof(parentPath));
        ValidateChildName(leftName, nameof(leftName));
        ValidateChildName(rightName, nameof(rightName));

        areSame = false;
        if (string.Equals(leftName, rightName, StringComparison.Ordinal))
        {
            areSame = true;
            return true;
        }

        string leftPath = Path.Combine(parentPath, leftName);
        string rightPath = Path.Combine(parentPath, rightName);
        bool leftExists = Path.Exists(leftPath);
        bool rightExists = Path.Exists(rightPath);
        if (!leftExists || !rightExists)
        {
            return leftExists != rightExists;
        }

        try
        {
            // Distinct non-link sibling names cannot converge through their common parent.
            // Keep the full lookup for case/normalization aliases and Windows short names.
            if (!OperatingSystem.IsWindows()
                && !string.Equals(leftName.Normalize(NormalizationForm.FormC), rightName.Normalize(NormalizationForm.FormC), StringComparison.OrdinalIgnoreCase)
                && TryGetLinkTarget(leftPath) is null
                && TryGetLinkTarget(rightPath) is null)
            {
                return true;
            }
            areSame = AreSameCanonicalPath(context, leftPath, rightPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or ArgumentException
                                   or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves symbolic links and the on-disk spelling of each existing path component.
    /// </summary>
    /// <remarks>Any nonexistent suffix is retained exactly as supplied.</remarks>
    public static string ResolveCanonicalPath(string path)
    {
        return CreateResolutionContext().ResolveCanonicalPath(path);
    }

    // Follows links as ResolveCanonicalPath does, and keeps the given spelling of what is in a folder that refuses to be listed. Two results
    // that are the same are the same path. Two that differ need not be different ones. Null when anything else is in the way.
    internal static string? TryResolveAsFarAsListed(string path)
    {
        try
        {
            return ResolveCanonicalPath(path, CreateResolutionContext(), requireListing: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static ResolutionContext CreateResolutionContext()
    {
        return new ResolutionContext();
    }

    private static string ResolveCanonicalPath(
        string path,
        ResolutionContext context,
        bool requireListing,
        string? canonicalRoot = null)
    {
        ValidatePath(path, nameof(path));

        (string root, IEnumerable<string> unresolvedComponents) =
            GetUnresolvedAbsolutePath(path, canonicalRoot);
        var components = new Queue<string>(unresolvedComponents);
        string resolved = root;
        int linkHops = 0;

        while (components.TryDequeue(out string? component))
        {
            if (component == ".")
            {
                continue;
            }

            if (component == "..")
            {
                resolved = Path.GetDirectoryName(resolved) ?? resolved;
                continue;
            }

            string candidate = Path.GetFullPath(Path.Combine(resolved, component));
            context.RecordProbe(candidate);
            (candidate, string? target) = context.Inspect(resolved, component, candidate, requireListing);
            if (target is null)
            {
                resolved = candidate;
                continue;
            }

            linkHops++;
            if (linkHops > MaxSymbolicLinkHops)
            {
                throw new IOException(
                    $"The path '{path}' exceeds the symbolic-link resolution limit.");
            }

            string targetRoot = NormalizeRoot(Path.GetPathRoot(target) ?? string.Empty);
            if (Path.IsPathFullyQualified(target))
            {
                resolved = targetRoot;
            }
            else if (Path.IsPathRooted(target))
            {
                if (!OperatingSystem.IsWindows()
                    || targetRoot.Length != 1
                    || targetRoot[0] is not ('\\' or '/'))
                {
                    throw new IOException(
                        $"The symbolic link '{candidate}' has an unsupported rooted target.");
                }

                resolved = NormalizeRoot(
                    Path.GetPathRoot(resolved)
                    ?? throw new IOException(
                        $"The path '{path}' has no drive root."));
            }

            IEnumerable<string> targetComponents = SplitComponents(target, targetRoot);
            components = new Queue<string>(targetComponents.Concat(components));
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved));
    }

    private static (string Root, IEnumerable<string> Components) GetUnresolvedAbsolutePath(
        string path,
        string? canonicalRoot = null)
    {
        // A root whose canonical spelling is already known needs no ancestor probes: resolving
        // that root once verified every existing ancestor's spelling. Only paths whose prefix
        // matches exactly take this path; aliases, relative paths and other spellings fall back
        // to the full resolution below, so the answer stays exact.
        if (canonicalRoot is not null
            && Path.IsPathFullyQualified(path)
            && IsSameOrDescendantCanonicalPath(
                canonicalRoot,
                Path.TrimEndingDirectorySeparator(path)))
        {
            return (canonicalRoot, SplitComponents(path, canonicalRoot));
        }

        string? suppliedRoot = Path.GetPathRoot(path);
        if (Path.IsPathFullyQualified(path))
        {
            string root = suppliedRoot
                          ?? throw new IOException($"The path '{path}' has no root.");
            return (NormalizeRoot(root), SplitComponents(path, root));
        }

        string basePath;
        string suffix;
        if (OperatingSystem.IsWindows()
            && suppliedRoot is { Length: 2 }
            && suppliedRoot[1] == Path.VolumeSeparatorChar)
        {
            basePath = Path.GetFullPath(suppliedRoot + ".");
            suffix = path[suppliedRoot.Length..];
        }
        else if (Path.IsPathRooted(path))
        {
            string fullPath = Path.GetFullPath(path);
            string root = Path.GetPathRoot(fullPath)
                          ?? throw new IOException($"The path '{path}' has no root.");
            return (
                NormalizeRoot(root),
                SplitComponents(path, suppliedRoot ?? string.Empty));
        }
        else
        {
            basePath = Path.GetFullPath(Environment.CurrentDirectory);
            suffix = path;
        }

        string baseRoot = Path.GetPathRoot(basePath)
                          ?? throw new IOException($"The path '{path}' has no root.");
        return (
            NormalizeRoot(baseRoot),
            SplitComponents(basePath, baseRoot)
                .Concat(SplitComponents(suffix, string.Empty)));
    }

    private static void ValidateChildName(string name, string paramName)
    {
        ValidatePath(name, paramName);
        if (name is "." or ".."
            || Path.IsPathRooted(name)
            || name.AsSpan().IndexOfAny(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar) >= 0
            || OperatingSystem.IsWindows() && name.Contains(Path.VolumeSeparatorChar))
        {
            throw new ArgumentException(
                "A child name must contain exactly one path component.",
                paramName);
        }
    }

    private static void ValidatePath(string path, string paramName)
    {
        ArgumentNullException.ThrowIfNull(path, paramName);
        if (path.Length == 0
            || OperatingSystem.IsWindows() && string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("The path must not be empty.", paramName);
        }
    }

    private static string NormalizeRoot(string root)
    {
        return OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
    }

    private static IEnumerable<string> SplitComponents(string path, string root)
    {
        return path[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
    }

    private static string? TryGetLinkTarget(string path)
    {
        FileSystemInfo info = GetFileSystemInfo(path);
        try
        {
            return info.LinkTarget;
        }
        catch (Exception ex)
            when (ex is IOException
                  or UnauthorizedAccessException
                  or NotSupportedException
                  or ArgumentException)
        {
            throw new IOException(
                $"Could not inspect symbolic-link metadata for '{path}'.",
                ex);
        }
    }

    private static FileSystemInfo GetFileSystemInfo(string path)
    {
        return Directory.Exists(path)
            ? new DirectoryInfo(path)
            : new FileInfo(path);
    }

    private static string NormalizeExistingEntrySpelling(
        string parent,
        string component,
        string candidate,
        ResolutionContext context,
        bool requireListing)
    {
        if (OperatingSystem.IsWindows()
            && TryGetWindowsLongPath(candidate) is { } longPath)
        {
            candidate = longPath;
            component = Path.GetFileName(longPath);
        }

        try
        {
            return context.SelectEntry(parent, component, candidate, requireListing);
        }
        catch (Exception ex)
            when (ex is IOException
                  or UnauthorizedAccessException
                  or NotSupportedException)
        {
            throw new IOException(
                $"Could not normalize the on-disk spelling of '{candidate}'.",
                ex);
        }
    }

    internal static string SelectCanonicalExistingEntry(
        string component,
        string candidate,
        IEnumerable<string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        string normalizedComponent = component.Normalize(NormalizationForm.FormC);
        string? equivalentMatch = null;
        bool equivalentMatchAmbiguous = false;

        foreach (string entry in entries)
        {
            string entryName = Path.GetFileName(entry);
            if (string.Equals(entryName, component, StringComparison.Ordinal))
            {
                return entry;
            }

            if (IsEquivalentEntryName(entryName, component, normalizedComponent))
            {
                TrackUniqueMatch(
                    entry,
                    ref equivalentMatch,
                    ref equivalentMatchAmbiguous);
            }
        }

        return equivalentMatchAmbiguous ? candidate : equivalentMatch ?? candidate;
    }

    // Case-insensitively equal as spelled, or else after NFC normalization, which only runs when the
    // spelled names differ.
    private static bool IsEquivalentEntryName(string entryName, string component, string normalizedComponent)
    {
        return string.Equals(entryName, component, StringComparison.OrdinalIgnoreCase)
               || string.Equals(
                   entryName.Normalize(NormalizationForm.FormC),
                   normalizedComponent,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static void TrackUniqueMatch(
        string entry,
        ref string? match,
        ref bool ambiguous)
    {
        if (match is null)
        {
            match = entry;
        }
        else if (!string.Equals(match, entry, StringComparison.Ordinal))
        {
            ambiguous = true;
        }
    }
}
