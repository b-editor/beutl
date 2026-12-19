using Beutl.Engine;
using Beutl.Media;
using Beutl.Media.Html;

namespace Beutl.Graphics;

/// <summary>What makes two clips of a composition one page to draw: the same page, drawn the same way.</summary>
/// <remarks>
/// Clips that differ in any of these cannot share a render: another file or another state of it is another page, another size or
/// density is another picture, other variables are another run of the page, and another place of the picture on the frame is another
/// transform.
/// </remarks>
internal readonly record struct HtmlGroupKey(
    string Folder,
    string EntryFile,
    long Revision,
    int Width,
    int Height,
    float Scale,
    string Variables,
    AlignmentX AlignmentX,
    AlignmentY AlignmentY,
    RelativePoint TransformOrigin);

/// <summary>A clip that can share a render with the clips next to it, and what it is there.</summary>
/// <param name="Key">What the page is, and how it is drawn.</param>
/// <param name="ClipId">The <c>id</c> of the clip in the page; empty for the page itself, which is what is left without its clips.</param>
internal readonly record struct HtmlGroupCandidate(HtmlGroupKey Key, string ClipId);

/// <summary>What the render of a clip draws, as the scene decided for the frame it is evaluated in.</summary>
/// <param name="Clips">The parts of the page that the render draws, which are the clips of one group.</param>
/// <param name="DrawsGroup">
/// Whether this clip is the one that draws them: the lowest of the group. The others stay where they are on the timeline, and draw nothing.
/// </param>
internal sealed record HtmlGroupAssignment(HtmlClipSet Clips, bool DrawsGroup);

/// <summary>
/// The clips of one evaluation of a scene's frame, and the decision which of them are drawn together.
/// </summary>
/// <remarks>
/// <para>
/// A scene draws its elements in layer order, and a clip of a composition draws its part of a page. Clips that are next to each other in
/// that order, with nothing between them that a Beutl element draws, can be one render of the page, composed as the page says; the
/// picture is the same as the clips' own, apart from what a page does with what is behind a clip. Where something is between them, or
/// where Beutl changes how one clip is drawn (an effect, a transform, an opacity, a blend mode, a matte, a transition), the clip is a
/// group of its own, and the page is asked for it alone, as it was before groups.
/// </para>
/// <para>
/// The decision is made on the list of resources the frame is made of, in the order they are drawn, after every clip has been evaluated.
/// That list is what the renderer draws, so whatever an element does to its drawables (a portal that takes the layers above it, a
/// transition, a matte) is already in it: what is not a plain clip stands between the clips around it.
/// </para>
/// </remarks>
internal sealed class HtmlGroupRegistry
{
    private HashSet<HtmlClip.Resource>? _clips;

    /// <summary>Forgets the clips of the frame before, which a frame that was cancelled did not plan.</summary>
    public void Clear() => _clips?.Clear();

    /// <summary>Notes a clip that was evaluated in this frame, so that it is given what it draws.</summary>
    public void Register(HtmlClip.Resource clip)
        => (_clips ??= new HashSet<HtmlClip.Resource>(ReferenceEqualityComparer.Instance)).Add(clip);

    /// <summary>
    /// Gives each clip that was evaluated what its render draws, from the frame's resources in drawing order. A clip that is not
    /// next to another one that can share its render is given none, and draws its own part alone.
    /// </summary>
    public void Plan(ReadOnlySpan<EngineObject.Resource> frame)
    {
        if (_clips is not { Count: > 0 } clips)
        {
            return;
        }

        Dictionary<HtmlClip.Resource, HtmlGroupAssignment>? assignments = null;
        var run = new List<(HtmlClip.Resource Clip, HtmlGroupCandidate Candidate)>();
        foreach (EngineObject.Resource resource in frame)
        {
            // An object that draws nothing by itself, such as a portal, is not between anything.
            if (resource is not Drawable.Resource)
            {
                continue;
            }

            if (resource is HtmlClip.Resource html
                && clips.Contains(html)
                && html.TryGetGroupCandidate(out HtmlGroupCandidate candidate))
            {
                if (run.Count > 0 && !CanShareRender(run, candidate))
                {
                    Flush(run, ref assignments);
                }

                run.Add((html, candidate));
            }
            else
            {
                Flush(run, ref assignments);
            }
        }

        Flush(run, ref assignments);

        foreach (HtmlClip.Resource clip in clips)
        {
            clip.AssignGroup(assignments is not null && assignments.TryGetValue(clip, out HtmlGroupAssignment? assignment) ? assignment : null);
        }

        clips.Clear();
    }

    // The next clip joins the run when it is the same page, drawn the same way, and not a clip the run has already: two elements for one
    // clip draw it twice, which one render of the set would not.
    private static bool CanShareRender(List<(HtmlClip.Resource Clip, HtmlGroupCandidate Candidate)> run, in HtmlGroupCandidate next)
    {
        if (!run[^1].Candidate.Key.Equals(next.Key))
        {
            return false;
        }

        foreach ((_, HtmlGroupCandidate member) in run)
        {
            if (string.Equals(member.ClipId, next.ClipId, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static void Flush(
        List<(HtmlClip.Resource Clip, HtmlGroupCandidate Candidate)> run,
        ref Dictionary<HtmlClip.Resource, HtmlGroupAssignment>? assignments)
    {
        if (run.Count == 0)
        {
            return;
        }

        if (run.Count >= 2)
        {
            Split(run, ref assignments);
        }

        run.Clear();
    }

    // The timeline says which clip is in front, and so does the page. A group is drawn by the page, which paints as it says, so a clip
    // that the timeline puts above one that the page paints above it does not join it: the two are drawn alone and composed in the order
    // of the timeline, as they were before a group was drawn together.
    private static void Split(
        List<(HtmlClip.Resource Clip, HtmlGroupCandidate Candidate)> run,
        ref Dictionary<HtmlClip.Resource, HtmlGroupAssignment>? assignments)
    {
        // One question for the whole run, and only when two clips of the page are next to each other. It is about the page at the time
        // of this frame: a page can stack its clips differently as it plays.
        int clips = run.Count(static member => member.Candidate.ClipId.Length > 0);
        IReadOnlyDictionary<string, int>? order = clips >= 2 ? run[0].Clip.GetPaintOrder() : null;

        var part = new List<(HtmlClip.Resource Clip, HtmlGroupCandidate Candidate)>(run.Count);
        bool hasClip = false;
        // Where the page paints the last clip of the part that it paints at all; 0 while there is none. A clip that the page has and does
        // not paint, because it hides it, is where it does not matter.
        int lastRank = 0;
        // Whether the part holds a clip that the page did not say anything of, which may paint where the timeline does not expect it: no
        // clip goes with it, whichever side of it.
        bool unknown = false;
        foreach ((HtmlClip.Resource Clip, HtmlGroupCandidate Candidate) member in run)
        {
            bool isPage = member.Candidate.ClipId.Length == 0;
            int rank = 0;
            bool known = false;
            if (!isPage && order is not null)
            {
                known = order.TryGetValue(member.Candidate.ClipId, out rank);
            }

            // The page itself is under every clip, so it does not go above one that paints. A page that cannot say how it paints keeps
            // its clips apart, and so does a clip that the page does not have in its answer.
            bool above = isPage
                ? !hasClip || (order is not null && lastRank == 0 && !unknown)
                : !hasClip || (known && !unknown && (rank == 0 || lastRank < rank));
            if (!above)
            {
                Assign(part, ref assignments);
                part.Clear();
                hasClip = false;
                lastRank = 0;
                unknown = false;
            }

            part.Add(member);
            if (!isPage)
            {
                hasClip = true;
                unknown |= !known;
                if (rank > 0)
                {
                    lastRank = rank;
                }
            }
        }

        Assign(part, ref assignments);
    }

    private static void Assign(
        List<(HtmlClip.Resource Clip, HtmlGroupCandidate Candidate)> part,
        ref Dictionary<HtmlClip.Resource, HtmlGroupAssignment>? assignments)
    {
        if (part.Count < 2)
        {
            return;
        }

        bool includesPage = false;
        var ids = new List<string>(part.Count);
        foreach ((_, HtmlGroupCandidate candidate) in part)
        {
            if (candidate.ClipId.Length == 0)
            {
                includesPage = true;
            }
            else
            {
                ids.Add(candidate.ClipId);
            }
        }

        HtmlClipSet set = HtmlClipSet.Create(includesPage, ids);
        assignments ??= new Dictionary<HtmlClip.Resource, HtmlGroupAssignment>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < part.Count; i++)
        {
            assignments[part[i].Clip] = new HtmlGroupAssignment(set, DrawsGroup: i == 0);
        }
    }
}
