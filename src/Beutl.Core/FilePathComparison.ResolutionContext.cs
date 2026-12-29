namespace Beutl;

public static partial class FilePathComparison
{
    internal sealed class ResolutionContext
    {
        // HRESULT_FROM_WIN32(ERROR_NETWORK_ACCESS_DENIED). Windows reports a share that refuses
        // enumeration with this code, and .NET raises it as a plain IOException. Unix raises EACCES
        // and EPERM as UnauthorizedAccessException, and its other I/O errors carry a raw errno.
        private const int NetworkAccessDeniedHResult = unchecked((int)0x80070041);

        private readonly Func<string, string[]> _listDirectory;
        private readonly bool _useNativeEntryNames;
        private readonly Action<string>? _onProbe;

        // A null value records a directory whose listing a root-containment lookup was denied.
        private readonly Dictionary<string, DirectoryEntries?> _directoryEntries =
            new(StringComparer.Ordinal);

        // The entries that were there, by the paths that they were asked for with, as strictly as they were resolved.
        private readonly Dictionary<(string Path, bool RequireListing), (string Path, string? LinkTarget)> _inspected = [];

        public ResolutionContext()
            : this(Directory.GetFileSystemEntries, useNativeEntryNames: true)
        {
        }

        // Lets tests reproduce listing failures that a local filesystem cannot raise, and record
        // which entries a resolution probed.
        internal ResolutionContext(
            Func<string, string[]> listDirectory,
            bool useNativeEntryNames = false,
            Action<string>? onProbe = null)
        {
            _listDirectory = listDirectory;
            _useNativeEntryNames = useNativeEntryNames;
            _onProbe = onProbe;
        }

        internal void RecordProbe(string path) => _onProbe?.Invoke(path);

        // The spelling of an entry on the drive, and what it links to. Paths have most of their folders in common, and Windows takes
        // a while for each question.
        internal (string Path, string? LinkTarget) Inspect(string directory, string component, string candidate, bool requireListing)
        {
            if (_inspected.TryGetValue((candidate, requireListing), out (string Path, string? LinkTarget) known)) return known;
            // It can still be made.
            if (!Path.Exists(candidate)) return (candidate, TryGetLinkTarget(candidate));

            string path = NormalizeExistingEntrySpelling(directory, component, candidate, this, requireListing);
            return _inspected[(candidate, requireListing)] = (path, TryGetLinkTarget(path));
        }

        public string ResolveCanonicalPath(string path)
        {
            return FilePathComparison.ResolveCanonicalPath(path, this, requireListing: true);
        }

        /// <summary>
        /// Resolves <paramref name="path"/> and determines whether it is
        /// <paramref name="canonicalRoot"/> or one of its descendants.
        /// </summary>
        /// <param name="canonicalRoot">A root returned by <see cref="ResolveCanonicalPath(string)"/>.</param>
        /// <param name="path">The path to resolve.</param>
        /// <param name="identity">
        /// The resolved path. It is comparable only with roots resolved by this context.
        /// </param>
        /// <remarks>
        /// Unlike <see cref="ResolveCanonicalPath(string)"/>, an entry beneath an ancestor that cannot be listed keeps its
        /// supplied spelling, and symbolic links are still followed. The answer stays exact because resolving the root
        /// verified the spelling of each of the root's existing ancestors.
        /// </remarks>
        public bool IsSameOrDescendantOfCanonicalRoot(
            string canonicalRoot,
            string path,
            out string identity)
            => TryResolveBelowCanonicalRoot(canonicalRoot, path, out identity);

        /// <summary>
        /// Resolves <paramref name="path"/> starting at <paramref name="canonicalRoot"/> and reports
        /// whether the result is still inside that root, without probing the root's ancestors.
        /// </summary>
        /// <param name="canonicalRoot">A root returned by <see cref="ResolveCanonicalPath(string)"/>.</param>
        /// <param name="path">The path to resolve. A spelling outside the root takes the full resolution.</param>
        /// <param name="identity">
        /// The resolved path. It is comparable only with roots resolved by this context.
        /// </param>
        /// <remarks>
        /// A symbolic link or a <c>..</c> segment can still leave the root; the resolver follows them
        /// with the same rules as <see cref="ResolveCanonicalPath(string)"/>, and containment is
        /// decided on the final identity. The root itself is not re-resolved: as with every result
        /// from this class, the answer is a point-in-time lookup and does not detect the root being
        /// replaced after it was resolved.
        /// </remarks>
        internal bool TryResolveBelowCanonicalRoot(
            string canonicalRoot,
            string path,
            out string identity)
        {
            identity = FilePathComparison.ResolveCanonicalPath(
                path, this, requireListing: false, canonicalRoot);
            return FilePathComparison.IsSameOrDescendantCanonicalPath(canonicalRoot, identity);
        }

        internal string SelectEntry(
            string directory,
            string component,
            string candidate,
            bool requireListing)
        {
            // Query only this entry on macOS. Listing every sibling here makes even an empty
            // project's lifecycle scale with the size of unrelated ancestor/temp directories.
            if (_useNativeEntryNames && OperatingSystem.IsMacOS()
                && TryGetMacExistingEntry(directory, component, candidate) is { } nativeEntry)
            {
                return nativeEntry;
            }

            // A strict resolution retries a denial cached by a containment lookup, so it reports
            // the filesystem error instead of accepting an unverified spelling.
            if (!_directoryEntries.TryGetValue(directory, out DirectoryEntries? entries)
                || entries is null && requireListing)
            {
                entries = ListEntries(directory, requireListing);
                _directoryEntries[directory] = entries;
            }

            return entries?.Select(component, candidate) ?? candidate;
        }

        private DirectoryEntries? ListEntries(string directory, bool requireListing)
        {
            try
            {
                return new DirectoryEntries(_listDirectory(directory));
            }
            catch (Exception ex) when (!requireListing && IsListingDenied(ex))
            {
                return null;
            }
        }

        // Only a refusal to list counts. Other failures, such as a sharing violation, a network
        // error, or a directory that vanished, still abort the lookup.
        private static bool IsListingDenied(Exception exception)
            => exception is UnauthorizedAccessException
                or IOException { HResult: NetworkAccessDeniedHResult };

        internal sealed class DirectoryEntries(string[] paths)
        {
            private readonly Dictionary<string, string> _exact = IndexByName(paths);

            public string Select(string component, string candidate)
                => _exact.TryGetValue(component, out string? exact)
                    ? exact
                    : SelectCanonicalExistingEntry(component, candidate, paths);

            // A directory that changes while it is being listed can report one name twice;
            // both reports carry the same path, so the first one is kept.
            private static Dictionary<string, string> IndexByName(string[] entries)
            {
                var exact = new Dictionary<string, string>(entries.Length, StringComparer.Ordinal);
                foreach (string entry in entries)
                {
                    exact.TryAdd(Path.GetFileName(entry), entry);
                }

                return exact;
            }
        }
    }
}
