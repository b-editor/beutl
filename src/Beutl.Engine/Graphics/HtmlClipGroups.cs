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
    RelativePoint TransformOrigin
);

/// <summary>A clip that can share a render with the clips next to it, and what it is there.</summary>
/// <param name="Key">What the page is, and how it is drawn.</param>
/// <param name="ClipId">The <c>id</c> of the clip in the page; empty for the page itself, which is what is left without its clips.</param>
internal readonly record struct HtmlGroupCandidate(HtmlGroupKey Key, string ClipId);

/// <summary>What the render of a clip draws, as the scene decided for the frame it is evaluated in.</summary>
/// <param name="Clips">The parts of the page that the render draws, which are the clips of one group.</param>
/// <param name="DrawsGroup">
/// Whether this clip is the one that draws them: the lowest of the group. The others stay where they are on the timeline, and draw nothing.
/// </param>
/// <param name="Reading">
/// What the first clip of the group reads of what is behind it, which the page cannot give it where something that Beutl draws is
/// behind: the group's render does without, and its picture is drawn as the reading says.
/// </param>
internal sealed record HtmlGroupAssignment(HtmlClipSet Clips, bool DrawsGroup, HtmlClipReading Reading = default);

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
    public void Register(HtmlClip.Resource clip) =>
        (_clips ??= new HashSet<HtmlClip.Resource>(ReferenceEqualityComparer.Instance)).Add(clip);

    /// <summary>
    /// Gives each clip that was evaluated what its render draws, from the frame's resources in drawing order. A clip that is not next to
    /// another one that can share its render is given none, and draws its own part alone, unless the page reads what is behind it where
    /// something that Beutl draws is: then it is given what it reads.
    /// </summary>
    public void Plan(ReadOnlySpan<EngineObject.Resource> frame, int lookahead = 0)
    {
        if (_clips is not { Count: > 0 } clips)
        {
            return;
        }

        Dictionary<HtmlClip.Resource, HtmlGroupAssignment>? assignments = null;
        var run = new List<(HtmlClip.Resource Clip, HtmlGroupCandidate Candidate)>();
        // Whether something is drawn before the run, or the clip, that comes next: what a page reads of what is behind a clip is whole
        // only where nothing is.
        bool below = false;
        bool runBelow = false;
        foreach (EngineObject.Resource resource in frame)
        {
            // An object that draws nothing by itself, such as a portal, is not between anything.
            if (resource is not Drawable.Resource)
            {
                continue;
            }

            if (
                resource is HtmlClip.Resource html
                && clips.Contains(html)
                && html.TryGetGroupCandidate(out HtmlGroupCandidate candidate)
            )
            {
                if (run.Count > 0 && !CanShareRender(run, candidate))
                {
                    Flush(run, runBelow, ref assignments);
                    below = true;
                }

                if (run.Count == 0)
                {
                    runBelow = below;
                }

                run.Add((html, candidate));
            }
            else
            {
                if (run.Count > 0)
                {
                    Flush(run, runBelow, ref assignments);
                    // What the run drew is behind this resource, whether or not anything was behind the run.
                    below = true;
                }

                if (below && resource is HtmlClip.Resource alone && clips.Contains(alone))
                {
                    ReadAlone(alone, ref assignments);
                }

                below = true;
            }
        }

        if (run.Count > 0)
        {
            Flush(run, runBelow, ref assignments);
        }

        foreach (HtmlClip.Resource clip in clips)
        {
            clip.AssignGroup(
                assignments is not null && assignments.TryGetValue(clip, out HtmlGroupAssignment? assignment)
                    ? assignment
                    : null
            );
        }

        Prefetch(frame, clips, lookahead);
        clips.Clear();
    }

    // The frames that the clips of this frame will ask for are drawn together, in the order the clips are drawn in, so that each of them
    // costs the time of the longest and not the time of all. For sequential callers (export and forward playback), standalone clips also
    // pipeline upcoming frames across idle lanes.
    private static void Prefetch(
        ReadOnlySpan<EngineObject.Resource> frame,
        HashSet<HtmlClip.Resource> clips,
        int lookahead
    )
    {
        Dictionary<IHtmlPageProvider, List<HtmlFrameService.FrameJob>>? jobs = null;
        List<HtmlFrameService.FrameJob>? ahead = null;
        foreach (EngineObject.Resource resource in frame)
        {
            if (resource is not HtmlClip.Resource html || !clips.Contains(html))
            {
                continue;
            }

            if (html.TryGetFrameJob(out IHtmlPageProvider? provider, out HtmlFrameService.FrameJob job))
            {
                jobs ??= new Dictionary<IHtmlPageProvider, List<HtmlFrameService.FrameJob>>(
                    ReferenceEqualityComparer.Instance
                );
                if (!jobs.TryGetValue(provider, out List<HtmlFrameService.FrameJob>? list))
                {
                    jobs[provider] = list = [];
                }

                list.Add(job);
            }
        }

        if (jobs is null)
        {
            return;
        }

        foreach ((IHtmlPageProvider provider, List<HtmlFrameService.FrameJob> list) in jobs)
        {
            if (list.Count >= 2)
            {
                HtmlFrameService.For(provider).Prefetch(list);
            }
        }

        if (lookahead <= 0)
        {
            return;
        }

        foreach (EngineObject.Resource resource in frame)
        {
            if (resource is not HtmlClip.Resource html || !clips.Contains(html))
            {
                continue;
            }

            ahead ??= new List<HtmlFrameService.FrameJob>(Math.Min(lookahead, 8));
            ahead.Clear();
            if (
                html.TryGetLookaheadJobs(
                    lookahead,
                    out IHtmlPageProvider provider,
                    out HtmlFrameService.FrameJob current,
                    ahead
                )
            )
            {
                HtmlFrameService.For(provider).PrefetchAhead(in current, ahead);
            }
        }
    }

    // A clip of a composition that Beutl changes, or that is drawn for itself for another reason, with something drawn behind it.
    private static void ReadAlone(
        HtmlClip.Resource clip,
        ref Dictionary<HtmlClip.Resource, HtmlGroupAssignment>? assignments
    )
    {
        if (clip.ClipId is not { Length: > 0 } id)
        {
            return;
        }

        HtmlClipReading reading = ReadingOf(clip.GetClips(includeStyles: true), id, canReadBackdrop: false);
        // The page's render of a clip that Beutl composes by itself does not hold the backdrop that a last resort would give it.
        if (reading.Kind == HtmlReadKind.Mapped)
        {
            assignments ??= new Dictionary<HtmlClip.Resource, HtmlGroupAssignment>(ReferenceEqualityComparer.Instance);
            assignments[clip] = new HtmlGroupAssignment(HtmlClipSet.ForClip(id), DrawsGroup: true, reading);
        }
    }

    // What the page says the clip reads of what is behind it. A clip that the page does not paint reads nothing. Where the browser cannot be
    // given a picture of what is behind a clip, a clip that only that would serve is drawn as the page draws it.
    private static HtmlClipReading ReadingOf(
        IReadOnlyDictionary<string, HtmlClipPaintInfo>? infos,
        string id,
        bool canReadBackdrop
    )
    {
        if (
            infos is null
            || !infos.TryGetValue(id, out HtmlClipPaintInfo? info)
            || info is not { PaintOrder: > 0, Style: { } style }
        )
        {
            return HtmlClipReading.None;
        }

        HtmlClipReading reading = HtmlCssMapping.Classify(style);
        return reading.Kind == HtmlReadKind.LastResort && !canReadBackdrop ? HtmlClipReading.None : reading;
    }

    // The next clip joins the run when it is the same page, drawn the same way, and not a clip the run has already: two elements for one
    // clip draw it twice, which one render of the set would not.
    private static bool CanShareRender(
        List<(HtmlClip.Resource Clip, HtmlGroupCandidate Candidate)> run,
        in HtmlGroupCandidate next
    )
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
        bool below,
        ref Dictionary<HtmlClip.Resource, HtmlGroupAssignment>? assignments
    )
    {
        if (run.Count == 0)
        {
            return;
        }

        // A clip alone may still read what is behind it, where something is.
        if (run.Count >= 2 || (below && run[0].Candidate.ClipId.Length > 0))
        {
            Split(run, below, ref assignments);
        }

        run.Clear();
    }

    // The timeline says which clip is in front, and so does the page. A group is drawn by the page, which paints as it says, so a clip
    // that the timeline puts above one that the page paints above it does not join it: the two are drawn alone and composed in the order
    // of the timeline, as they were before a group was drawn together.
    //
    // Where something is drawn behind the run, a clip whose style reads what is behind it starts a part of its own: its picture is drawn
    // over what Beutl has drawn, and the part's reading says how. A clip that is blended with what is behind it as a whole is alone in
    // its part. A clip that needs the page to draw it over a copy of what is behind it takes the clips above it into its part, which the
    // page draws over that copy, whatever they read.
    private static void Split(
        List<(HtmlClip.Resource Clip, HtmlGroupCandidate Candidate)> run,
        bool below,
        ref Dictionary<HtmlClip.Resource, HtmlGroupAssignment>? assignments
    )
    {
        // One question for the whole run, and only when two clips of the page are next to each other, or something is behind a clip that
        // may read it. It is about the page at the time of this frame: a page can stack its clips differently as it plays.
        int clips = run.Count(static member => member.Candidate.ClipId.Length > 0);
        IReadOnlyDictionary<string, HtmlClipPaintInfo>? infos =
            clips >= 2 || (below && clips >= 1) ? run[0].Clip.GetClips(includeStyles: below) : null;
        bool ordered = clips >= 2;

        var part = new List<(HtmlClip.Resource Clip, HtmlGroupCandidate Candidate)>(run.Count);
        HtmlClipReading reading = HtmlClipReading.None;
        bool hasClip = false;
        // Where the page paints the last clip of the part that it paints at all; 0 while there is none. A clip that the page has and does
        // not paint, because it hides it, is where it does not matter.
        int lastRank = 0;
        // Whether the part holds a clip that the page did not say anything of, which may paint where the timeline does not expect it: no
        // clip goes with it, whichever side of it.
        bool unknown = false;
        // Whether the part has a clip that is blended as a whole, which no clip joins.
        bool closed = false;
        foreach ((HtmlClip.Resource Clip, HtmlGroupCandidate Candidate) member in run)
        {
            bool isPage = member.Candidate.ClipId.Length == 0;
            int rank = 0;
            bool known = false;
            HtmlClipReading memberReading = HtmlClipReading.None;
            if (!isPage && infos is not null)
            {
                known = infos.TryGetValue(member.Candidate.ClipId, out HtmlClipPaintInfo? info);
                if (known)
                {
                    rank = info!.PaintOrder;
                    memberReading = below
                        ? ReadingOf(infos, member.Candidate.ClipId, run[0].Clip.CanReadBackdrop)
                        : HtmlClipReading.None;
                }
            }

            bool reads = memberReading.Kind != HtmlReadKind.None;
            // A clip that is drawn as part of the last resort is read by the page, with the rest of its part.
            bool inLastResort = reading.Kind == HtmlReadKind.LastResort;

            // The page itself is under every clip, so it does not go above one that paints. A page that cannot say how it paints keeps
            // its clips apart, and so does a clip that the page does not have in its answer.
            bool above;
            if (isPage)
            {
                above = !hasClip || (ordered && infos is not null && lastRank == 0 && !unknown && !closed);
            }
            else
            {
                bool ranked = !hasClip || (known && !unknown && !closed && (rank == 0 || lastRank < rank));
                above = reads ? ranked && inLastResort : ranked && !(part.Count > 0 && reads);
            }

            if (!above)
            {
                Assign(part, reading, ref assignments);
                part.Clear();
                reading = HtmlClipReading.None;
                hasClip = false;
                lastRank = 0;
                unknown = false;
                closed = false;
            }

            if (!isPage && part.Count == 0 && reads)
            {
                reading = memberReading;
            }

            part.Add(member);
            if (!isPage)
            {
                hasClip = true;
                unknown |= !known;
                closed |= reading.BlendsPicture;
                if (rank > 0)
                {
                    lastRank = rank;
                }
            }
        }

        Assign(part, reading, ref assignments);
    }

    private static void Assign(
        List<(HtmlClip.Resource Clip, HtmlGroupCandidate Candidate)> part,
        HtmlClipReading reading,
        ref Dictionary<HtmlClip.Resource, HtmlGroupAssignment>? assignments
    )
    {
        // A clip alone is drawn as it is, unless it has something to read.
        if (part.Count < 2 && reading.Kind == HtmlReadKind.None)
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
            assignments[part[i].Clip] = new HtmlGroupAssignment(
                set,
                DrawsGroup: i == 0,
                i == 0 ? reading : HtmlClipReading.None
            );
        }
    }
}
