using Beutl.ProjectSystem;

namespace Beutl.Editor.Html;

// An element that takes a clip over from another one: the clip was cut and pasted, the front piece of a split was deleted, or undo or redo has brought an
// element back. It has its time and its layer before it is in the scene, so there is no edit of it to note. The file is given them, as if the clip had been
// moved there.
internal sealed partial class HtmlCompositionSync
{
    // Where each clip was when its file and the scene last agreed on it, by the path of the file and the id of the clip. A placement goes with the last
    // element of its composition, and all of them can be cut and pasted, so this is kept apart from it.
    private readonly Dictionary<string, Dictionary<string, ClipPlace>> _places = new(PathComparer);

    // The elements that have followed the file for a clip, or for the sound of one.
    private readonly Dictionary<(string ClipId, Guid Element), Follower> _followers = [];

    /// <summary>Where a clip was, and the element that followed the file for it.</summary>
    /// <param name="Element">The id of the element, which is the sound of a video whose picture was deleted; <see cref="Guid.Empty"/> where the clip had none.</param>
    /// <param name="Start">Where the clip started.</param>
    /// <param name="Length">How long it lasted.</param>
    /// <param name="Lane">How far its layer was over the one of the page; null where that says nothing any more.</param>
    /// <param name="Picture">The element that the clip had of its own the last time, such as the picture of a video, also where a sound stands for it since.</param>
    private sealed record ClipPlace(Guid Element, MediaTime Start, MediaTime Length, int? Lane, Guid Picture);

    /// <summary>An element that has followed the file for a clip.</summary>
    /// <param name="Order">Its place in the order in which the elements came to follow the file.</param>
    /// <param name="Takeover">What the file was before it was first written for the element; null when the element was made from the file.</param>
    /// <param name="Picture">The picture that the sound of a video last followed the file with, by its id; null for any other element.</param>
    /// <param name="At">
    /// Where the sound last followed the file with a picture, or null if it never did. A guessed length comes from the picture.
    /// </param>
    private sealed record Follower(int Order, Takeover? Takeover = null, Guid? Picture = null, (MediaTime Start, MediaTime Length)? At = null);

    /// <summary>A write for an element that took a clip over, which undo takes back with the element.</summary>
    /// <param name="PlaceBefore">Where the clip was before it.</param>
    /// <param name="Tags">
    /// The start tags before it and after it, by the id of the clip: the one of the clip, and those of the clips that got another z-index with it, so that the
    /// page goes on painting them in the order of the timeline.
    /// </param>
    private sealed record Takeover(ClipPlace PlaceBefore, IReadOnlyDictionary<string, (string Before, string After)> Tags);

    // An element of the composition has come into the scene or left it, so that a clip can have another one now. The next write looks at that.
    private void NoteChangedElements(string path, Element element, bool isGone)
    {
        if (!_following || Volatile.Read(ref _suppressed) > 0)
        {
            return;
        }

        lock (_gate)
        {
            if (!_placements.TryGetValue(path, out Placement? placement))
            {
                return;
            }

            placement.HasChangedElements = true;
            if (!isGone)
            {
                placement.Undone.Remove(element.Id.Value);
            }
            else if (HistoryReplay.IsUndoing)
            {
                placement.Undone.Add(element.Id.Value);
            }
        }

        _flushTimer.Change(WriteDelay, Timeout.InfiniteTimeSpan);
    }

    // Adds what the elements that take a clip over have of their own to what was done to the elements, so that the file is given it, and not they what the
    // file says. It is compared with where the clip was when the file was last read or written: an element that is there follows what somebody else has made
    // of the file since. Returns the clips and the ids of the elements. A sound that followed the file beside its deleted picture gives only the place it was
    // put at, not its media; those that give their media too are added to mediaTakeovers.
    private List<(string ClipId, Guid Element)> AddTakeovers(
        Placement placement,
        HtmlCompositionPlan plan,
        List<HtmlCompositionElements.TiedElement> tied,
        Dictionary<string, DirtyKinds> dirty,
        List<(string ClipId, Guid Element)>? mediaTakeovers = null)
    {
        var takeovers = new List<(string ClipId, Guid Element)>();
        // Elements that were put back to what the files of the scene hold are brought to the file of the composition.
        if (!placement.HasChangedElements || placement.ReadAnyway || !_places.TryGetValue(placement.Path, out Dictionary<string, ClipPlace>? places))
        {
            return takeovers;
        }

        int pageLayer = FindPageLayer(placement, tied);
        foreach ((HtmlPlannedElement item, Element? own) in Match(plan, tied))
        {
            // The sound of a video stands for the clip where the picture was deleted.
            if (item is not { Role: HtmlElementRole.Clip, Clip: { } clip }
                || !places.TryGetValue(item.ClipId, out ClipPlace? last)
                || (own ?? FindSound(clip, tied)) is not { } element
                || last.Element == element.Id.Value)
            {
                continue;
            }

            // A sound whose own picture is gone has followed the file beside it, so only where it has been put since is the file's: its offset, speed and
            // volume would replace what somebody else has made of the file.
            Follower? follower = _followers.GetValueOrDefault((item.ClipId, element.Id.Value));
            bool isLeftByItsPicture = follower?.Picture == last.Element;
            // Nothing tells that of another sound: one that a lock keeps from the file has not taken it yet, and has nothing to give it.
            if (own is null && !isLeftByItsPicture
                && placement.Deferred.TryGetValue(element.Id.Value, out DeferredEdit? waiting) && waiting.Held)
            {
                continue;
            }

            DirtyKinds kinds = !isLeftByItsPicture && clip.Kind is HtmlClipKind.Video or HtmlClipKind.Audio ? DirtyKinds.Media : DirtyKinds.None;
            // Where such a sound last followed the file tells where it has been put since, also where a lock held it, or the picture, from the file meanwhile:
            // the place of the clip can be another by now.
            (MediaTime start, MediaTime length) = (last.Start, last.Length);
            if (isLeftByItsPicture && follower?.At is { } at)
            {
                (start, length) = at;
            }

            if (!SameTime(element.Start.Value, start))
            {
                kinds |= DirtyKinds.Start;
            }

            if (!SameTime(element.Length.Value, length))
            {
                kinds |= DirtyKinds.Length;
            }

            // A sound has no layer of the clip's.
            if (own is not null && last.Lane is { } lane && element.ZIndex.Value - pageLayer != lane)
            {
                kinds |= DirtyKinds.Layer;
            }

            if (isLeftByItsPicture)
            {
                // Whether it had been put away from that picture, which undo brings back without it then.
                lock (_gate)
                {
                    placement.PutAway[item.ClipId] = kinds == DirtyKinds.None ? Guid.Empty : element.Id.Value;
                }
            }

            takeovers.Add((item.ClipId, element.Id.Value));
            if (kinds.HasFlag(DirtyKinds.Media) && mediaTakeovers is not null)
            {
                mediaTakeovers.Add((item.ClipId, element.Id.Value));
                // The sound that came with a picture that took the clip over takes it over too where it has not followed the file yet.
                Element? sound = clip.Kind == HtmlClipKind.Video && clip.HasAudio
                    ? tied.FirstOrDefault(t => t.ClipId == item.ClipId && t.Content == HtmlElementContent.Sound && !t.IsOfAnotherPiece)?.Element
                    : null;
                if (sound is not null && sound != element && !placement.Followed.Contains(sound.Id.Value))
                {
                    mediaTakeovers.Add((item.ClipId, sound.Id.Value));
                }
            }

            if (kinds != DirtyKinds.None)
            {
                dirty[item.ClipId] = dirty.GetValueOrDefault(item.ClipId) | kinds;
            }
        }

        return takeovers;
    }

    // The sound that follows the file for the video of a clip, or null.
    private static Element? FindSound(HtmlClipInfo clip, List<HtmlCompositionElements.TiedElement> tied)
        => clip.HasAudio
            ? tied.FirstOrDefault(t => t.ClipId == clip.Id && t.Content == HtmlElementContent.Sound)?.Element
            : null;

    // Remembers what the file said of the clips before it was written for the elements that have taken them over. An element that comes back has taken its
    // clip over before, and what the file said before that is what undo goes back to.
    private void RememberTakeovers(Placement placement, WrittenEdits written)
    {
        (string ClipId, Guid Element)[] first = [.. written.Takeovers.Where(takeover => !_followers.ContainsKey(takeover))];
        if (first.Length == 0)
        {
            return;
        }

        Dictionary<string, string> before = HtmlCompositionWriter.ReadTags(written.TextBefore);
        Dictionary<string, string> after = HtmlCompositionWriter.ReadTags(written.Text);
        foreach ((string ClipId, Guid Element) takeover in first)
        {
            Dictionary<string, (string Before, string After)> tags = before
                .Where(tag => tag.Key == takeover.ClipId || (tag.Value != after[tag.Key] && !written.Dirty.ContainsKey(tag.Key)))
                .ToDictionary(tag => tag.Key, tag => (tag.Value, after[tag.Key]), StringComparer.Ordinal);
            _followers[takeover] = new Follower(_followers.Count, new Takeover(_places[placement.Path][takeover.ClipId], tags));
        }
    }

    // Remembers where the clips are, once their file was read or written. unsettled are the clips whose elements have something that the file does not say yet.
    private void RememberPlaces(Placement placement, HtmlCompositionPlan plan, IReadOnlyCollection<string> unsettled)
    {
        List<HtmlCompositionElements.TiedElement> tied = InOrderOfFollowing(placement, plan, HtmlCompositionElements.Find(_scene, placement.Path));
        int pageLayer = FindPageLayer(placement, tied);
        Dictionary<string, ClipPlace>? before = _places.GetValueOrDefault(placement.Path);
        var places = new Dictionary<string, ClipPlace>(StringComparer.Ordinal);
        Element? clipElement = null;
        bool Agrees(Element element, HtmlPlannedElement item) => !unsettled.Contains(item.ClipId) && IsAt(element, item);
        foreach ((HtmlPlannedElement item, Element? element) in Match(plan, tied))
        {
            if (element is not null)
            {
                (string ClipId, Guid Element) key = (item.ClipId, element.Id.Value);
                if (Agrees(element, item))
                {
                    Follower follower = _followers.GetValueOrDefault(key) ?? new Follower(_followers.Count);
                    // The plan has the sound of a video right after its picture. One whose picture was deleted goes on being the sound of that one.
                    _followers[key] = item.Role == HtmlElementRole.Audio && clipElement is not null
                        ? follower with
                        {
                            Picture = clipElement.Id.Value,
                            At = (element.Start.Value, item.LengthIsGuess ? clipElement.Length.Value : element.Length.Value),
                        }
                        : follower;
                }

                // A sound that the file has made the clip itself follows as that, and is no picture's any longer.
                if (item.Role == HtmlElementRole.Clip && _followers.GetValueOrDefault(key) is { Picture: not null } sound)
                {
                    _followers[key] = sound with { Picture = null };
                }
            }

            if (item.Role != HtmlElementRole.Clip)
            {
                continue;
            }

            clipElement = element;
            // With its picture back, the sound follows the file again from the next reading on.
            if (element is not null)
            {
                lock (_gate)
                {
                    placement.PutAway.Remove(item.ClipId);
                }
            }

            // The sound of a video stands for the clip where the picture was deleted.
            Element? standing = element ?? FindSound(item.Clip!, tied);
            ClipPlace? last = before?.GetValueOrDefault(item.ClipId);
            // A sound has no layer of the clip's, and leaves the lane and the picture that the clip had.
            int lane = element is not null ? element.ZIndex.Value - pageLayer : last?.Lane ?? item.Layer;
            Guid picture = element?.Id.Value ?? last?.Picture ?? Guid.Empty;
            if (standing is not null && Agrees(standing, item))
            {
                places[item.ClipId] = new ClipPlace(standing.Id.Value, standing.Start.Value, standing.Length.Value, lane, picture);
            }
            else if (standing is null || last is null)
            {
                // The clip can be moved in the file while it has no element, or one that a lock keeps where it is, and the next element takes it over from
                // there. Its layer is not the one of its lane where something else is in the way, so the layer stays the one that it had.
                MediaTime length = item.LengthIsGuess && last is not null ? last.Length : item.Length;
                places[item.ClipId] = new ClipPlace(standing?.Id.Value ?? Guid.Empty, item.Start, length, lane, picture);
            }
            else
            {
                places[item.ClipId] = last;
            }
        }

        _places[placement.Path] = places;
    }

    // The writes for elements which took clips over and which undo has taken out of the scene again, with the last one first.
    private (string ClipId, Takeover Takeover)[] FindUndoneTakeovers(Placement placement)
    {
        lock (_gate)
        {
            if (placement.Undone.Count == 0)
            {
                return [];
            }

            return
            [
                .. _followers
                    .Where(follower => follower.Value.Takeover is not null && placement.Undone.Contains(follower.Key.Element))
                    .OrderByDescending(follower => follower.Value.Order)
                    .Select(follower => (follower.Key.ClipId, follower.Value.Takeover!)),
            ];
        }
    }

    // Takes back what those writes changed in the start tags. An attribute that something else has changed since is left as it is. Returns the text, and the
    // ids of the clips whose tags were put back.
    private (string Text, IReadOnlyCollection<string> ClipIds) PutTagsBack(Placement placement, string text)
    {
        (string ClipId, Takeover Takeover)[] takeovers = FindUndoneTakeovers(placement);
        if (takeovers.Length == 0)
        {
            return (text, []);
        }

        foreach ((string clipId, Takeover takeover) in takeovers)
        {
            _places[placement.Path][clipId] = takeover.PlaceBefore with { Element = Guid.Empty };
        }

        return HtmlCompositionWriter.TakeBack(
            text, takeovers.SelectMany(t => t.Takeover.Tags).ToLookup(tag => tag.Key, tag => tag.Value, StringComparer.Ordinal));
    }

    // Whether the element is where the file puts its clip. A length that is only a guess says nothing, and any length agrees with it.
    private static bool IsAt(Element element, HtmlPlannedElement item)
        => SameTime(element.Start.Value, item.Start) && (item.LengthIsGuess || SameTime(element.Length.Value, item.Length));

    // What the file asks for, with the element that each clip has, or null where it has none.
    private static IEnumerable<(HtmlPlannedElement Item, Element? Element)> Match(
        HtmlCompositionPlan plan, List<HtmlCompositionElements.TiedElement> tied)
    {
        foreach ((HtmlPlannedElement item, HtmlCompositionElements.TiedElement? match) in MatchTied(plan, tied))
        {
            yield return (item, match?.Element);
        }
    }

    // What the file asks for, with the tied element that each clip has that fits it, or null where it has none.
    private static IEnumerable<(HtmlPlannedElement Item, HtmlCompositionElements.TiedElement? Match)> MatchTied(
        HtmlCompositionPlan plan, List<HtmlCompositionElements.TiedElement> tied)
    {
        var matched = new HashSet<Element>(ReferenceEqualityComparer.Instance);
        foreach (HtmlPlannedElement item in plan.Elements)
        {
            HtmlCompositionElements.TiedElement? match = FindMatch(tied, item, matched);
            if (match is not null)
            {
                matched.Add(match.Element);
            }

            yield return (item, match);
        }
    }
}
