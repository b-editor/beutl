namespace Beutl.Editor.VersionControl;

internal enum CombineRefKind
{
    LocalBranch,
    LocalTag,
    // refs/remotes/origin/<name>, which stands for origin's refs/heads/<name>.
    RemoteBranch,
    // A private copy of origin's refs/tags/<name>, fetched without touching the local tags.
    RemoteTag,
}

/// <param name="Name">The local ref name.</param>
/// <param name="Value">What the ref points to: a commit, or for an annotated tag the tag object.</param>
/// <param name="Commit">The commit the ref leads to.</param>
/// <param name="RemoteRef">For a remote kind, the ref on origin it stands for.</param>
internal sealed record CombineRef(
    string Name,
    CombineRefKind Kind,
    string Value,
    string Commit,
    bool IsAnnotatedTag,
    string? RemoteRef = null)
{
    public bool IsTag => Kind is CombineRefKind.LocalTag or CombineRefKind.RemoteTag;

    public bool IsRemote => Kind is CombineRefKind.RemoteBranch or CombineRefKind.RemoteTag;

    // Only the namespace goes, so refs/tags/releases/tags/v1 stays releases/tags/v1.
    public string ShortTagName => Kind == CombineRefKind.RemoteTag
        ? Name[GitCliVersionControlService.CombineRemoteTagRefPrefix.Length..]
        : Name["refs/tags/".Length..];
}

/// <param name="Order">The position in a parents-first topological order.</param>
internal sealed record CombineCommitNode(IReadOnlyList<string> Parents, long CommitterTime, int Order);

/// <summary>
/// Decides, from the commit graph of every ref, which commits each combined root replaces and which
/// commits are recreated on top. Git is not involved, so the decisions are deterministic: the same
/// refs and graph always give the same plan, which a rerun relies on.
/// </summary>
internal sealed class CombineHistoryPlan
{
    private CombineHistoryPlan(
        string baseCommit,
        IReadOnlyList<string> roots,
        IReadOnlyDictionary<string, string> combinedInto,
        IReadOnlyList<string> rewritten,
        IReadOnlyList<CombineRef> touchedRefs,
        IReadOnlySet<string> keptByUntouchedRefs)
    {
        BaseCommit = baseCommit;
        Roots = roots;
        CombinedInto = combinedInto;
        Rewritten = rewritten;
        TouchedRefs = touchedRefs;
        KeptByUntouchedRefs = keptByUntouchedRefs;
    }

    public string BaseCommit { get; }

    // The commits that become a parentless combined commit, the picked one first.
    public IReadOnlyList<string> Roots { get; }

    // Every commit a combined root replaces, mapped to the root's original commit. A root of its
    // own, which a ref inside another root's range gets, replaces only its own commit.
    public IReadOnlyDictionary<string, string> CombinedInto { get; }

    // The commits recreated on top of the roots, parents before children.
    public IReadOnlyList<string> Rewritten { get; }

    public IReadOnlyList<CombineRef> TouchedRefs { get; }

    // Commits that a ref this combine leaves alone still reaches, so they stay.
    public IReadOnlySet<string> KeptByUntouchedRefs { get; }

    public bool HasChanges { get; private init; }

    public IEnumerable<string> RemovedCommits
        => CombinedInto.Keys.Where(commit => !KeptByUntouchedRefs.Contains(commit) && !Roots.Contains(commit));

    public int CombinedSnapshotCount
        => CombinedInto.Keys.Count(commit => !KeptByUntouchedRefs.Contains(commit));

    public bool IsRemovedTag(CombineRef reference)
        => reference.IsTag && CombinedInto.ContainsKey(reference.Commit);

    public IReadOnlyList<string> RemovedTagNames
        => TouchedRefs.Where(IsRemovedTag)
            .Select(static reference => reference.ShortTagName)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// The current branch combines at <paramref name="baseCommit"/>. Every other ref combines there too
    /// when it descends from it, and otherwise at its newest first-parent ancestor committed no later
    /// than it; a ref without one is left alone. A commit that several bases reach goes into the root
    /// of the first of them: the picked one, then the newer bases first.
    /// </summary>
    public static CombineHistoryPlan Create(
        IReadOnlyDictionary<string, CombineCommitNode> graph,
        IReadOnlyList<CombineRef> refs,
        string currentBranchRef,
        string baseCommit)
    {
        if (!graph.TryGetValue(baseCommit, out CombineCommitNode? baseNode))
        {
            throw new InvalidOperationException($"The commit {baseCommit} is not part of the history.");
        }

        HashSet<string> descendants = CollectDescendants(graph, baseCommit);
        HashSet<string> ancestors = Walk(graph, [baseCommit], static _ => false).ToHashSet(StringComparer.Ordinal);
        var bases = new Dictionary<CombineRef, string>();
        var untouched = new List<CombineRef>();
        foreach (CombineRef reference in refs)
        {
            string? refBase;
            if (string.Equals(reference.Name, currentBranchRef, StringComparison.Ordinal))
            {
                if (!descendants.Contains(reference.Commit))
                {
                    throw new InvalidOperationException(
                        "The picked snapshot is not part of the current branch.");
                }

                refBase = baseCommit;
            }
            else if (descendants.Contains(reference.Commit))
            {
                refBase = baseCommit;
            }
            else if (ancestors.Contains(reference.Commit))
            {
                // A ref inside the combined range keeps its own files: it gets a root of its own.
                refBase = reference.Commit;
            }
            else
            {
                refBase = FindFirstParentAtOrBefore(graph, reference.Commit, baseNode.CommitterTime);
            }

            if (refBase is null)
            {
                untouched.Add(reference);
            }
            else
            {
                bases[reference] = refBase;
            }
        }

        IEnumerable<string> orderedBases = bases.Values
            .Where(commit => !string.Equals(commit, baseCommit, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(commit => graph[commit].CommitterTime)
            .ThenBy(static commit => commit, StringComparer.Ordinal)
            .Prepend(baseCommit);
        var combinedInto = new Dictionary<string, string>(StringComparer.Ordinal);
        var roots = new List<string>();
        foreach (string root in orderedBases)
        {
            if (combinedInto.ContainsKey(root))
            {
                continue;
            }

            roots.Add(root);
            foreach (string commit in Walk(graph, [root], combinedInto.ContainsKey))
            {
                combinedInto[commit] = root;
            }
        }

        // A branch or a kept tag whose cut point an earlier root already took still needs a root
        // with its own tree, or its files would change to that root's.
        foreach ((CombineRef reference, string refBase) in bases)
        {
            if (!(reference.IsTag && combinedInto.ContainsKey(reference.Commit)) && !roots.Contains(refBase))
            {
                roots.Add(refBase);
            }
        }

        HashSet<string> keptByUntouched = Walk(
                graph,
                untouched.Select(static reference => reference.Commit),
                static _ => false)
            .ToHashSet(StringComparer.Ordinal);
        string[] rewritten = Walk(
                graph,
                bases.Keys.Select(static reference => reference.Commit),
                combinedInto.ContainsKey)
            .OrderBy(commit => graph[commit].Order)
            .ToArray();
        CombineRef[] touched = refs.Where(bases.ContainsKey).ToArray();
        return new CombineHistoryPlan(
            baseCommit,
            roots,
            combinedInto,
            rewritten,
            touched,
            keptByUntouched)
        {
            // A root that already has no parents only gets a new message; nothing goes away.
            HasChanges = roots.Any(root => graph[root].Parents.Count > 0),
        };
    }

    private static HashSet<string> CollectDescendants(
        IReadOnlyDictionary<string, CombineCommitNode> graph,
        string commit)
    {
        var children = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach ((string child, CombineCommitNode node) in graph)
        {
            foreach (string parent in node.Parents)
            {
                if (!children.TryGetValue(parent, out List<string>? list))
                {
                    children[parent] = list = [];
                }

                list.Add(child);
            }
        }

        var result = new HashSet<string>(StringComparer.Ordinal) { commit };
        var pending = new Stack<string>();
        pending.Push(commit);
        while (pending.TryPop(out string? current))
        {
            if (!children.TryGetValue(current, out List<string>? list))
            {
                continue;
            }

            foreach (string child in list)
            {
                if (result.Add(child))
                {
                    pending.Push(child);
                }
            }
        }

        return result;
    }

    private static string? FindFirstParentAtOrBefore(
        IReadOnlyDictionary<string, CombineCommitNode> graph,
        string commit,
        long committerTime)
    {
        string? current = commit;
        while (current is not null && graph.TryGetValue(current, out CombineCommitNode? node))
        {
            if (node.CommitterTime <= committerTime)
            {
                return current;
            }

            current = node.Parents.Count > 0 ? node.Parents[0] : null;
        }

        return null;
    }

    // Every commit reachable from starts, not entering a commit stop accepts.
    private static List<string> Walk(
        IReadOnlyDictionary<string, CombineCommitNode> graph,
        IEnumerable<string> starts,
        Func<string, bool> stop)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        var pending = new Stack<string>();
        foreach (string start in starts)
        {
            if (!stop(start) && seen.Add(start))
            {
                pending.Push(start);
            }
        }

        while (pending.TryPop(out string? current))
        {
            result.Add(current);
            if (!graph.TryGetValue(current, out CombineCommitNode? node))
            {
                continue;
            }

            foreach (string parent in node.Parents)
            {
                if (!stop(parent) && seen.Add(parent))
                {
                    pending.Push(parent);
                }
            }
        }

        return result;
    }
}
