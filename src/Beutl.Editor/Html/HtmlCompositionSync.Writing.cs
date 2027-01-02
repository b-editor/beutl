using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Html;

// Writing what was done to the elements, and the values of variables, to the files.
internal sealed partial class HtmlCompositionSync
{
    private void Mark(Element element, DirtyKinds kind)
    {
        if (_disposed || Volatile.Read(ref _suppressed) > 0)
        {
            return;
        }

        try
        {
            if (HtmlCompositionElements.FindTie(element) is not { } tie
                || HtmlCompositionElements.GetPath(tie) is not { } path
                || tie.ClipId.Value is not { Length: > 0 } clipId)
            {
                return;
            }

            Placement placement = EnsurePlacement(path, element);
            var key = new DirtyKey(clipId, element);
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                placement.Dirty[key] = placement.Dirty.GetValueOrDefault(key) | kind;
                placement.NoteReplay();
                ScheduleFlushUnderGate();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogError(ex, "Noting an edit of element {Element} failed.", element.Id.Value);
        }
    }

    private void MarkVariable(Placement placement, HtmlVariable variable, Element owner)
    {
        if (_disposed || Volatile.Read(ref _suppressed) > 0 || string.IsNullOrEmpty(variable.Name.Value))
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // Whether the owner follows the file is for the write to say, which looks at the scene once for all the edits of a moment.
            placement.DirtyVariables.RemoveAll(d => ReferenceEquals(d.Variable, variable));
            placement.DirtyVariables.Add(new DirtyVariable(variable, owner));
            ScheduleFlushUnderGate();
        }
    }

    // A default that the file changed is another variable in the place of the old one. Undo and redo swap the two again, which is an edit of the
    // variable like any other: the file is given the value that came back, where it has another one, and nothing of the one that went.
    private void MarkSwapped(Placement placement, Element owner, HtmlVariable[] gone, HtmlVariable[] back)
    {
        lock (_gate)
        {
            placement.DirtyVariables.RemoveAll(d => gone.Contains(d.Variable));
        }

        foreach (HtmlVariable variable in back)
        {
            if (placement.Defaults.TryGetValue(variable.Name.Value, out JsonElement written) && !Matches(variable, written))
            {
                MarkVariable(placement, variable, owner);
            }
        }
    }

    private void RunFlush()
    {
        if (_disposed)
        {
            return;
        }

        // As in RunReload: a write can end in a step as well.
        using IDisposable noOrigin = HistoryOriginScope.Enter(null);
        try
        {
            _host.Invoke(Flush);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogError(ex, "Writing the compositions of scene {Scene} failed.", _scene.Id.Value);
        }
    }

    /// <summary>Writes what has been done to the elements since the last write, at once and without waiting for the delay.</summary>
    /// <remarks>Run it where the scene may be read, as the host's <see cref="IHtmlCompositionHost.Invoke"/> does.</remarks>
    public void Flush() => Flush(betweenSteps: false);

    /// <summary>
    /// Writes what has been done to the elements since the last write, after a step of the history was made and before another is made or replayed. What
    /// follows from an edit is no step, so the elements have it only once the edit is written. A step that came before that would hold places from before
    /// the edit, and one that is replayed before that would leave the elements somewhere else.
    /// </summary>
    /// <remarks>
    /// It records nothing, and says nothing of a file that cannot be written: that is tried again after a moment. In the middle of reading a file, which
    /// is a step as well, it writes nothing.
    /// </remarks>
    public void FlushBetweenSteps()
    {
        if (!_isReading)
        {
            Flush(betweenSteps: true);
        }
    }

    private void Flush(bool betweenSteps)
    {
        ThrowIfDisposed();
        WriteReplacements(isReported: !betweenSteps);
        Placement[] placements;
        Placement[] undone;
        lock (_gate)
        {
            placements =
            [
                .. _placements.Values.Where(p =>
                    p.Replacement is null && (p.Dirty.Count > 0 || p.DirtyVariables.Count > 0 || p.HasChangedElements)),
            ];
            undone = [.. _retired.Select(retired => retired.Placement).Where(p => FindUndoneTakeovers(p).Length > 0)];
        }

        foreach (Placement placement in undone)
        {
            FlushUndone(placement, isReported: !betweenSteps);
        }

        foreach (Placement placement in placements)
        {
            // Elements that have not been brought to their file yet are brought to it by a step of history, which there cannot be between two others.
            if (!betweenSteps || placement is { LastText: not null, ReadAnyway: false })
            {
                FlushPlacement(placement, isReported: !betweenSteps);
                if (placement.HasReplacedText)
                {
                    LearnReplacedText(placement);
                }
            }
        }
    }

    // Undo can take the last elements of a composition out of the scene, which is not followed any longer then. What was written for them is put back all the
    // same, so that its clips are where they were when it is added again.
    private void FlushUndone(Placement placement, bool isReported)
    {
        if (!TryReadText(placement, out string text))
        {
            return;
        }

        (string before, IReadOnlyCollection<string> putBack) = PutTagsBack(placement, text);
        if (putBack.Count > 0)
        {
            if (!TryWriteText(placement, before, isReported))
            {
                return;
            }

            // Undo and redo can go on with it for the elements that they bring back.
            HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(placement.Path, before, GetMediaLength);
            UpdateRaw(placement, plan, putBack.ToDictionary(id => id, _ => DirtyKinds.Layer | DirtyKinds.Media, StringComparer.Ordinal));
            if (placement.LastText is { } known)
            {
                placement.LastText = PutTagsBack(placement, known).Text;
            }
        }

        lock (_gate)
        {
            placement.Undone.Clear();
        }
    }

    private void FlushPlacement(Placement placement, bool isReported)
    {
        if (HoldsOnlyCopies(placement))
        {
            lock (_gate)
            {
                placement.Dirty.Clear();
                placement.DirtyVariables.Clear();
                placement.HasChangedElements = false;
            }

            return;
        }

        if (!TryReadText(placement, out string text))
        {
            return;
        }

        KeyValuePair<DirtyKey, DirtyKinds>[] touched;
        DirtyVariable[] variables;
        lock (_gate)
        {
            touched = [.. placement.Dirty];
            variables = [.. placement.DirtyVariables];
        }

        // What somebody else has done to the file is read on its own, and what the edits change of it is not known before.
        bool isKnown = placement is { LastText: { } last, ReadAnyway: false } && string.Equals(last, text, StringComparison.Ordinal);
        (string source, SoundSetApart[] apart) = isKnown ? SetSoundsApart(placement, text, touched) : (text, []);
        KeyValuePair<DirtyKey, DirtyKinds>[] edits = apart.Length > 0 ? WithSoundsApart(touched, apart) : touched;
        WrittenEdits written = WriteEdits(placement, source, edits, variables);
        FollowUp[] replayed = isKnown ? TakeReplayed(placement, FindChangedTimes(written.Plan, PlanWritten(placement, written))) : [];
        if (replayed.Length > 0)
        {
            if (placement.IsUndo == true) PutLayersBack(replayed);
            written = WriteEdits(placement, source, edits, variables, replayed);
        }

        (written, SoundSetApart[] together) = isKnown ? PutSoundsBack(placement, written) : (written, []);

        if (!string.Equals(written.Text, text, StringComparison.Ordinal) && !TryWriteText(placement, written.Text, isReported))
        {
            TieSounds(placement, apart, isApart: false);
            TieSounds(placement, together, isApart: true);
            // The next try is to find them again.
            (placement.IsUndo == true ? placement.FollowUps : placement.UndoneFollowUps).AddRange(replayed.Reverse());
            return;
        }

        placement.SoundsApart = [.. placement.SoundsApart.Except(together).Concat(apart)];
        RememberTakeovers(placement, written, together);
        if (written.Problems.Count > 0)
        {
            s_logger.LogInformation("Writing the composition {Path}: {Problems}", placement.Path, string.Join(" ", written.Problems));
        }

        // What somebody else has done to the file since it was last read is a step of history of its own, when it is read after this. The scene
        // takes only what follows from the edits here, which is no step.
        string known = placement.LastText ?? text;
        if (!string.Equals(known, text, StringComparison.Ordinal))
        {
            written = WriteEdits(placement, known, edits, variables);
            ScheduleReload(placement.Path);
        }

        CopyVariables(written.Following, written.Variables);
        // The picture and the sound of a video are two elements that take the offset and the speed that the file gives the clip.
        ApplyMediaFollows(placement, written.Follows);

        lock (_gate)
        {
            foreach ((DirtyKey key, _) in touched)
            {
                placement.Dirty.Remove(key);
            }

            placement.DirtyVariables.RemoveAll(d => Array.IndexOf(variables, d) >= 0);
            placement.HasChangedElements = false;
            placement.Undone.Clear();
            placement.Cuts.ExceptWith(placement.UndoneCuts);
            placement.UndoneCuts.Clear();
        }

        // What the clips that were written have in the file now, so that reading it back leaves their elements where the person put them.
        HtmlCompositionPlan plan = PlanWritten(placement, written);
        UpdateRaw(placement, plan, written.Dirty);
        UpdateZIndexes(placement, written.Plan.Composition, plan.Composition, written.Dirty, written.Following);
        if (!string.Equals(written.Text, known, StringComparison.Ordinal))
        {
            // The clips that follow a clip that was trimmed or moved follow it in the file, so they move in the scene as well. Where the elements
            // have not been brought to the file yet, more than that can be new to them, and this is a step. The host can do more as it makes one, so
            // the text is planned again there.
            bool isStep = placement.LastText is null || placement.ReadAnyway;
            bool isUndone = placement.IsUndo == true;
            Dictionary<IProperty, int?> layers = ReadLayers();
            ReconcileText(placement, written.Text,
                historyName: isStep ? ReloadName : null, beforeWrite: written.Plan, textPlan: isStep ? null : plan,
                arranges: !isUndone || replayed.Length == 0);
            if (isUndone)
            {
                placement.UndoneFollowUps.AddRange(replayed);
            }
            else if (isKnown)
            {
                LayerChange[] moved = FindChangedLayers(layers);
                if (replayed.Length > 0)
                {
                    placement.FollowUps.AddRange(replayed.Select((followUp, i) => followUp with { Layers = i == replayed.Length - 1 ? moved : [] }));
                }
                else
                {
                    if (placement.IsUndo is null) placement.UndoneFollowUps.Clear();
                    Remember(placement, new FollowUp(FindChangedTimes(written.Plan, plan), moved, []));
                }
            }
        }
        else
        {
            // There is nothing to read, but a clip can have another element than when the file was read.
            RememberPlaces(placement, written.Plan, unsettled: []);
        }
    }

    // A text of the file with the edits of the scene in it, what it held before them, and what they are to the elements that follow the file.
    private sealed record WrittenEdits(
        string Text,
        string TextBefore,
        HtmlCompositionPlan Plan,
        List<string> Problems,
        Dictionary<string, DirtyKinds> Dirty,
        List<(string ClipId, Guid Element)> Takeovers,
        List<MediaFollow> Follows,
        List<HtmlCompositionElements.TiedElement> Following,
        IReadOnlyCollection<HtmlVariable> Variables);

    private HtmlCompositionPlan PlanWritten(Placement placement, WrittenEdits written)
        => string.Equals(written.Text, written.TextBefore, StringComparison.Ordinal)
            ? written.Plan
            : HtmlCompositionPlanner.Plan(placement.Path, written.Text, GetMediaLength);

    // Writes the edits into the text, and changes neither the file nor the scene.
    private WrittenEdits WriteEdits(
        Placement placement, string text, KeyValuePair<DirtyKey, DirtyKinds>[] touched, DirtyVariable[] variables, FollowUp[]? replayed = null)
    {
        (text, IReadOnlyCollection<string> putBack) = PutTagsBack(placement, text);
        HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(placement.Path, text, GetMediaLength);
        List<HtmlCompositionElements.TiedElement> tied = InOrderOfFollowing(placement, plan, HtmlCompositionElements.Find(_scene, placement.Path));
        HashSet<Element> following = FindFollowingElements(plan, tied);
        // What was done to a copy of an element is the copy's own, and is not the clip's: the clip is written for what was done to the
        // element that follows the file, and not for a trim of a copy, which would write the length of the element that follows.
        Dictionary<string, DirtyKinds> dirty = FoldDirty(touched, following);
        List<(string ClipId, Guid Element)> takeovers = AddTakeovers(placement, plan, tied, dirty);

        ILookup<Element, DirtyKinds> changed = touched.ToLookup(edit => edit.Key.Owner, edit => edit.Value);
        List<HtmlClipEdit> edits = BuildEdits(placement, plan, tied, dirty, changed, out List<MediaFollow> follows);
        Dictionary<string, HtmlCompositionElements.TiedElement> primaries = FindPrimaries(plan.Composition, tied);
        foreach ((string id, (string? before, string? after)) in (replayed ?? []).SelectMany(followUp => followUp.Links))
        {
            if (!primaries.TryGetValue(id, out HtmlCompositionElements.TiedElement? linked)) continue;

            int index = edits.FindIndex(edit => edit.ClipId == id);
            HtmlClipEdit edit = (index < 0 ? new HtmlClipEdit(id) : edits[index]) with
            {
                Start = linked.Element.Start.Value.ToSeconds(),
                Link = new HtmlClipLink(placement.IsUndo == true ? before : after),
            };
            if (index < 0) edits.Add(edit);
            else edits[index] = edit;
        }

        HtmlWriteResult written = HtmlCompositionWriter.Apply(text, edits, src => GetMediaLength(placement, src));
        string result = written.Text;
        var problems = new List<string>(written.Problems);

        // What was done to the variables of a copy of an element is the copy's own: it is not written as the default of the file, and
        // the other elements do not take it. Two elements can have the same variable changed before one write (an agent can do it in
        // one edit): of each name, the last change that can be written is the value of the file and of every element, so it is the only
        // source of the copy. A later change that cannot be written (keyframes or an expression take the variable over) does not take
        // the place of one that can.
        var last = new Dictionary<string, HtmlVariable>(StringComparer.Ordinal);
        var defaults = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (DirtyVariable edited in variables)
        {
            if (following.Contains(edited.Owner)
                && TryGetJson(edited.Variable, out JsonElement value)
                && !IsOfAnotherType(edited.Variable, plan.Variables))
            {
                string name = edited.Variable.Name.Value;
                last[name] = edited.Variable;
                defaults[name] = value;
            }
        }

        if (defaults.Count > 0)
        {
            HtmlWriteResult withDefaults = HtmlCompositionWriter.SetVariableDefaults(result, defaults);
            result = withDefaults.Text;
            problems.AddRange(withDefaults.Problems);
        }

        foreach (string id in putBack)
        {
            // What such a tag says of the layer and the media is what the clip had before, so that reading it back gives no element another one.
            dirty[id] = dirty.GetValueOrDefault(id) | DirtyKinds.Layer | DirtyKinds.Media;
        }

        return new WrittenEdits(
            result, text, plan, problems, dirty, takeovers, follows, [.. tied.Where(t => following.Contains(t.Element))], last.Values);
    }

    // What an element is to be given because another element of the same clip was changed.
    private sealed record MediaFollow(string ClipId, Element Element, double MediaStart, double PlaybackRate);

    private List<HtmlClipEdit> BuildEdits(
        Placement placement,
        HtmlCompositionPlan plan,
        List<HtmlCompositionElements.TiedElement> tied,
        Dictionary<string, DirtyKinds> dirty,
        ILookup<Element, DirtyKinds> changed,
        out List<MediaFollow> follows)
    {
        follows = [];
        HtmlComposition composition = plan.Composition;
        Dictionary<string, HtmlCompositionElements.TiedElement> primaries = FindPrimaries(composition, tied);

        var edits = new Dictionary<string, HtmlClipEdit>(StringComparer.Ordinal);
        HtmlClipEdit Edit(string id) => edits.TryGetValue(id, out HtmlClipEdit? e) ? e : edits[id] = new HtmlClipEdit(id);

        foreach ((string id, DirtyKinds kinds) in dirty)
        {
            if (!primaries.TryGetValue(id, out HtmlCompositionElements.TiedElement? primary))
            {
                continue;
            }

            Element element = primary.Element;
            // An edit of the sound writes nothing of a picture that a lock keeps from what the file says.
            bool isKeptBack = placement.Deferred.ContainsKey(element.Id.Value)
                && !IsChanged(element, DirtyKinds.Timing) && tied.Any(t => t.ClipId == id && IsChanged(t.Element, DirtyKinds.Timing));
            if ((kinds & DirtyKinds.Timing) != 0 && !isKeptBack)
            {
                // Only what was changed, and only where the file does not say it already: a move is a change of the start, and a clip
                // that says nothing of its length keeps saying nothing of it, whatever length its element has.
                HtmlPlannedElement? planned = plan.Elements.FirstOrDefault(p => p.ClipId == id && p.Role == HtmlElementRole.Clip);
                HtmlClipEdit edit = Edit(id);
                if (kinds.HasFlag(DirtyKinds.Start) && (planned is null || !SameTime(element.Start.Value, planned.Start)))
                {
                    edit = edit with { Start = element.Start.Value.ToSeconds() };
                }

                // A length that is only a guess is written even where it is the length itself: a person who gave it means it, and a
                // file that says none is read again with the length of the media, or with a guess that another session makes.
                if (kinds.HasFlag(DirtyKinds.Length)
                    && (planned is null || planned.LengthIsGuess || !SameTime(element.Length.Value, planned.Length))
                    && !HasOpenLength(composition, planned, element))
                {
                    edit = edit with { Duration = element.Length.Value.ToSeconds() };
                }

                edits[id] = edit;
            }

            if (kinds.HasFlag(DirtyKinds.Media) && composition.Clips.FirstOrDefault(c => c.Id == id) is { Kind: HtmlClipKind.Video or HtmlClipKind.Audio } clip)
            {
                HtmlClipEdit edit = Edit(id);
                if (clip.Kind == HtmlClipKind.Video)
                {
                    // The picture is the element of the clip, and the sound that comes with it is another, which can be what was changed. Where the picture
                    // was deleted, the sound is the element of the clip, and both.
                    Element? sound = tied.FirstOrDefault(t => t.ClipId == id && t.Content == HtmlElementContent.Sound && !t.IsOfAnotherPiece)?.Element;
                    edit = EditVideoMedia(edit, clip, element, sound, kinds.HasFlag(DirtyKinds.Part), e => IsChanged(e, DirtyKinds.Part), follows);
                }
                else
                {
                    foreach (Sound sound in element.Objects.OfType<Sound>())
                    {
                        edit = edit with
                        {
                            MediaStart = sound.OffsetPosition.Value.ToSeconds(),
                            PlaybackRate = sound.Speed.Value / 100d,
                            Volume = sound.Gain.Value / 100d,
                        };
                    }
                }

                edits[id] = edit;
            }
        }

        KeepFollowersOfCuts(placement, plan, tied, primaries, edits);
        AddLayerEdits(plan, primaries, FindPageLayer(placement, tied), dirty, edits);
        return [.. edits.Values];

        bool IsChanged(Element element, DirtyKinds kinds) => changed[element].Any(own => (own & kinds) != 0);
    }

    // A clip that starts after another one follows the end of that one. A cut moves the end in the file to the end of the front piece, and what
    // plays when does not change with it: the following clips get another distance, and the one that they had when the cut is undone.
    private static void KeepFollowersOfCuts(
        Placement placement,
        HtmlCompositionPlan plan,
        List<HtmlCompositionElements.TiedElement> tied,
        Dictionary<string, HtmlCompositionElements.TiedElement> primaries,
        Dictionary<string, HtmlClipEdit> edits)
    {
        foreach (HtmlClipEdit edit in edits.Values.Where(edit => edit.Duration is not null).ToArray())
        {
            if (plan.Elements.FirstOrDefault(p => p.ClipId == edit.ClipId && p.Role == HtmlElementRole.Clip) is not { } planned) continue;

            HtmlCompositionElements.TiedElement primary = primaries[edit.ClipId];
            TimeRange front = primary.Element.Range;
            MediaTime end = planned.Start + planned.Length;
            // The pieces play up to where the clip ended, which a copy that a person has put there does not.
            MediaTime reached = front.End;
            while (reached < end
                && tied.FirstOrDefault(t => t.ClipId == edit.ClipId && t.Content == primary.Content
                    && SameTime(t.Element.Start.Value, reached) && t.Element.Range.End > reached) is { } piece)
            {
                reached = piece.Element.Range.End;
            }

            bool isCut = front.End < end && SameTime(reached, end);
            if (isCut) placement.Cuts.Add((edit.ClipId, front.End, end));
            else if (placement.Cuts.Where(cut => cut.ClipId == edit.ClipId && SameTime(cut.Cut, end) && SameTime(cut.End, front.End)).ToArray() is { Length: > 0 } undone)
                placement.UndoneCuts.UnionWith(undone);
            else continue;

            foreach (HtmlClipInfo follower in plan.Composition.Clips.Where(clip => clip.ReferenceId == edit.ClipId))
            {
                if (primaries.TryGetValue(follower.Id, out HtmlCompositionElements.TiedElement? own)
                    && (!edits.TryGetValue(follower.Id, out HtmlClipEdit? known) || known.Start is null))
                {
                    edits[follower.Id] = (known ?? new HtmlClipEdit(follower.Id)) with { Start = own.Element.Start.Value.ToSeconds() };
                }
            }
        }
    }

    // Whether the element is as long as its clip is without saying so, from where the element starts. A composition that says no length ends with its clips,
    // which the same write can move.
    private static bool HasOpenLength(HtmlComposition composition, HtmlPlannedElement? planned, Element element)
        => planned is { LengthIsGuess: false, Clip.Duration: null }
           && composition.RootDuration is > 0
           && SameTime(
               element.Length.Value,
               MediaTime.FromSeconds(HtmlCompositionPlanner.GetOpenLength(composition, element.Start.Value.ToSeconds())));

    // The offset and the speed of a video are the file's for the picture and for the sound alike, and the gain is the sound's. Whichever
    // of the two has left what the file says is the one that was changed (the picture first, when both have); the other is to follow it.
    // Where neither was changed, the picture has taken the clip over: what it shows is written, and a sound beside it that plays something
    // else is not its own.
    private HtmlClipEdit EditVideoMedia(
        HtmlClipEdit edit, HtmlClipInfo clip, Element picture, Element? soundElement, bool isPartChanged, Func<Element, bool> isChanged, List<MediaFollow> follows)
    {
        SourceVideo? video = picture.Objects.OfType<SourceVideo>().FirstOrDefault();
        Sound? sound = soundElement?.Objects.OfType<Sound>().FirstOrDefault();
        double fileStart = HtmlMediaDefaults.Start(clip.MediaStart);
        double fileRate = HtmlMediaDefaults.Rate(clip.PlaybackRate);

        if (!isPartChanged)
        {
            return sound is null ? edit : edit with { Volume = sound.Gain.Value / 100d };
        }

        if (video is not null && sound is not null && !isChanged(picture) && !isChanged(soundElement!)
            && !(SameTime(video.OffsetPosition.Value, sound.OffsetPosition.Value) && Math.Abs(video.Speed.Value - sound.Speed.Value) < 0.001f))
        {
            (soundElement, sound) = (null, null);
        }

        // A picture that a lock keeps back can differ from the file without having been changed.
        if (sound is not null && isChanged(soundElement!) && !isChanged(picture)) video = null;
        double start = ChooseChanged(fileStart, video?.OffsetPosition.Value.ToSeconds(), sound?.OffsetPosition.Value.ToSeconds());
        double rate = ChooseChanged(fileRate, video is null ? null : video.Speed.Value / 100d, sound is null ? null : sound.Speed.Value / 100d);
        edit = edit with { MediaStart = start, PlaybackRate = rate };
        if (sound is not null)
        {
            edit = edit with { Volume = sound.Gain.Value / 100d };
        }

        follows.Add(new MediaFollow(clip.Id, picture, start, rate));
        if (soundElement is not null)
        {
            follows.Add(new MediaFollow(clip.Id, soundElement, start, rate));
        }

        return edit;

        static double ChooseChanged(double file, double? fromPicture, double? fromSound)
        {
            if (fromPicture is { } p && Math.Abs(p - file) > Tolerance)
            {
                return p;
            }

            if (fromSound is { } s && Math.Abs(s - file) > Tolerance)
            {
                return s;
            }

            return file;
        }
    }

    private void ApplyMediaFollows(Placement placement, List<MediaFollow> follows)
    {
        if (follows.Count == 0)
        {
            return;
        }

        using (HistoryReplay.Enter())
        using (Suppress())
        {
            foreach (MediaFollow follow in follows)
            {
                if (_scene.IsElementLocked(follow.Element))
                {
                    // It is compared with what it was last given once it is unlocked.
                    if (placement.Raw.TryGetValue(follow.ClipId, out ClipRaw raw))
                        placement.Deferred.TryAdd(follow.Element.Id.Value, new DeferredEdit(raw, placement.Defaults));
                    continue;
                }

                foreach (EngineObject obj in follow.Element.Objects)
                {
                    switch (obj)
                    {
                        case SourceVideo video:
                            SetMediaTiming(video.OffsetPosition, video.Speed, follow.MediaStart, follow.PlaybackRate);
                            break;
                        case Sound sound:
                            SetMediaTiming(sound.OffsetPosition, sound.Speed, follow.MediaStart, follow.PlaybackRate);
                            break;
                    }
                }
            }
        }
    }

    // The elements that stand for the clips: the one that draws the clip, or the sound of an audio clip, or of a video whose picture was deleted.
    private static Dictionary<string, HtmlCompositionElements.TiedElement> FindPrimaries(
        HtmlComposition composition, List<HtmlCompositionElements.TiedElement> tied)
    {
        var primaries = new Dictionary<string, HtmlCompositionElements.TiedElement>(StringComparer.Ordinal);
        foreach (HtmlClipInfo clip in composition.Clips)
        {
            HtmlCompositionElements.TiedElement? match = tied
                .Where(t => t.ClipId == clip.Id && t.Content != HtmlElementContent.Page)
                .OrderBy(t => t.Content == HtmlElementContent.Sound && clip.Kind != HtmlClipKind.Audio ? 1 : 0)
                .FirstOrDefault();
            if (match is not null && (match.Content != HtmlElementContent.Sound || clip.Kind == HtmlClipKind.Audio || clip.HasAudio))
            {
                primaries[clip.Id] = match;
            }
        }

        return primaries;
    }

    // A change of layer is the lane (data-track-index), and the z-index where the paint order of the clips that play together
    // is no longer the order of their layers. That can be so after a change of time too, when clips play together that did not.
    private static void AddLayerEdits(
        HtmlCompositionPlan plan,
        Dictionary<string, HtmlCompositionElements.TiedElement> primaries,
        int pageLayer,
        Dictionary<string, DirtyKinds> dirty,
        Dictionary<string, HtmlClipEdit> edits)
    {
        HtmlClipEdit Edit(string id) => edits.GetValueOrDefault(id) ?? new HtmlClipEdit(id);
        static (double Start, double End) ToSeconds(TimeRange range) => (range.Start.ToSeconds(), range.End.ToSeconds());

        Dictionary<string, double?> starts = HtmlCompositionWriter.ResolveStarts(plan.Composition, edits);
        var pictures = new List<HtmlStackedClip>();
        foreach (HtmlPlannedElement item in plan.Elements)
        {
            if (item is not { Role: HtmlElementRole.Clip, Clip: { } clip })
            {
                continue;
            }

            HtmlCompositionElements.TiedElement? primary = primaries.GetValueOrDefault(clip.Id);
            // A sound that stands for its video is on a layer of its own, which is not the clip's: it moves the clip in time alone.
            bool isSound = primary?.Content == HtmlElementContent.Sound && clip.Kind != HtmlClipKind.Audio;
            Element? element = primary?.Element;
            DirtyKinds kinds = element is null ? DirtyKinds.None : dirty.GetValueOrDefault(clip.Id);
            bool isMoved = !isSound && kinds.HasFlag(DirtyKinds.Layer);
            if (isMoved)
            {
                edits[clip.Id] = Edit(clip.Id) with { TrackIndex = Math.Max(0, element!.ZIndex.Value - pageLayer - 1) };
            }

            if (clip.Kind != HtmlClipKind.Audio)
            {
                (double Start, double End) file = ToSeconds(new TimeRange(item.Start, item.Length));
                (double Start, double End) now = element is null ? file : ToSeconds(element.Range);
                (double Start, double End) before = (kinds & DirtyKinds.Timing) != 0 ? file : now;
                if (Edit(clip.Id).Start is null && starts[clip.Id] is { } start)
                {
                    // The write gives it no start of its own: it goes along with the clip that it follows, where that is trimmed or moved in time.
                    now = (now.Start + start - clip.Start, now.End + start - clip.Start);
                }

                pictures.Add(new HtmlStackedClip(
                    new HtmlClipLayerInput(clip.Id, now.Start, now.End, clip.ZIndex, clip.Order, clip.TrackIndex),
                    isSound ? null : element?.ZIndex.Value,
                    isMoved,
                    now == before ? null : before));
            }
        }

        if (pictures.Any(picture => picture.IsMoved || picture.Before is not null))
        {
            foreach ((string id, int zIndex) in HtmlClipLayers.FindZIndexes(pictures))
            {
                edits[id] = Edit(id) with { ZIndex = zIndex };
            }
        }
    }

    // The length of the media file that a clip of the composition names.
    private double? GetMediaLength(Placement placement, string src)
        => HtmlCompositionPlanner.ResolveLocalPath(Path.GetDirectoryName(placement.Path)!, src) is { } local ? GetMediaLength(local) : null;

    // The length of a media file is asked of the host once for as long as the file is as it was: a decoder is opened for it.
    private double? GetMediaLength(string path)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists)
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }

        long ticks = info.LastWriteTimeUtc.Ticks;
        long length = info.Length;
        lock (_gate)
        {
            if (_mediaLengths.TryGetValue(path, out (long Ticks, long Length, double? Seconds) known) && known.Ticks == ticks && known.Length == length)
            {
                return known.Seconds;
            }
        }

        double? seconds = _host.GetMediaLength(path);
        lock (_gate)
        {
            _mediaLengths[path] = (ticks, length, seconds);
        }

        return seconds;
    }

    private bool TryReadText(Placement placement, out string text)
    {
        try
        {
            // A composition is text of a few kilobytes; a file this large is not one, and is not read into memory.
            if (new FileInfo(placement.Path) is { Exists: true, Length: > HtmlCompositionPlanner.MaxFileBytes })
            {
                throw new IOException($"The file is larger than {HtmlCompositionPlanner.MaxFileBytes / (1024 * 1024)} MiB.");
            }

            byte[] bytes = File.ReadAllBytes(placement.Path);
            (text, Encoding encoding) = Decode(bytes);
            placement.Encoding = encoding;
            placement.ReportedUnreadable = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            text = string.Empty;
            bool missing = ex is FileNotFoundException or DirectoryNotFoundException;
            if (!placement.ReportedUnreadable)
            {
                placement.ReportedUnreadable = true;
                _host.Report(new HtmlCompositionReport(
                    placement.Path, missing ? HtmlCompositionReportKind.FileMissing : HtmlCompositionReportKind.FileUnreadable, [], ex.Message));
            }

            return false;
        }
    }

    private static (string Text, Encoding Encoding) Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return (Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3), new UTF8Encoding(true));
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return (Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), new UnicodeEncoding(false, true));
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return (Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), new UnicodeEncoding(true, true));
        }

        return (new UTF8Encoding(false).GetString(bytes), new UTF8Encoding(false));
    }

    private bool TryWriteText(Placement placement, string text, bool isReported)
    {
        try
        {
            WriteText(placement, text);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "The composition {Path} could not be written.", placement.Path);
            if (isReported)
            {
                _host.Report(new HtmlCompositionReport(placement.Path, HtmlCompositionReportKind.WriteFailed, [], ex.Message));
            }

            return false;
        }
    }

    // The new text goes in as a file that replaces the old one at once, so that a reader never sees half of it; a file that is a link is
    // written in place, which keeps it a link.
    private static void WriteText(Placement placement, string text)
    {
        byte[] body = placement.Encoding.GetBytes(text);
        byte[] bytes = [.. placement.Encoding.GetPreamble(), .. body];
        if (new FileInfo(placement.Path).LinkTarget is not null)
        {
            File.WriteAllBytes(placement.Path, bytes);
            return;
        }

        string temp = Path.Combine(
            Path.GetDirectoryName(placement.Path)!, "." + Path.GetFileName(placement.Path) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, placement.Path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (IOException)
            {
            }

            throw;
        }
    }

    // ---------------------------------------------------------------- variables

    // Whether the variable has one value to give the file as its default, and that value.
    private static bool TryGetJson(HtmlVariable variable, out JsonElement value)
    {
        value = default;
        switch (variable)
        {
            case HtmlNumberVariable { Value: var number } when IsPlain(number):
                value = JsonSerializer.SerializeToElement(number.Value);
                return true;
            case HtmlBooleanVariable { Value: var boolean } when IsPlain(boolean):
                value = JsonSerializer.SerializeToElement(boolean.Value);
                return true;
            case HtmlTextVariable { Value: var text } when IsPlain(text):
                value = JsonSerializer.SerializeToElement(text.Value);
                return true;
            case HtmlColorVariable { Value: var color } when IsPlain(color):
                value = JsonSerializer.SerializeToElement(HtmlColorVariable.ToCssHex(color.Value));
                return true;
            default:
                // A value that is animated or taken from an expression has no one value to give the default.
                return false;
        }
    }

    // Whether the file declares the variable as another type by now, for which this one has no value.
    private static bool IsOfAnotherType(HtmlVariable variable, IReadOnlyList<HtmlVariableDeclaration> declarations)
        => declarations.FirstOrDefault(d => d.Id == variable.Name.Value) is { } declaration
            && HtmlClip.VariableTypeFor(declaration) != variable.GetType();

    private static bool IsPlain<T>(IExpressionProperty<T> property)
        => !property.HasExpression && property.GetKeyFrameAnimation() is null;

    // What is set on one clip of the placement is set on the others, which show the same page.
    private void CopyVariables(List<HtmlCompositionElements.TiedElement> tied, IEnumerable<HtmlVariable> changed)
    {
        using (HistoryReplay.Enter())
        using (Suppress())
        {
            foreach (HtmlVariable source in changed)
            {
                foreach (HtmlCompositionElements.TiedElement element in tied)
                {
                    foreach (HtmlClip clip in element.Element.Objects.OfType<HtmlClip>().Where(c => c.IsEnabled.Value))
                    {
                        if (clip.Variables.FirstOrDefault(v => v.Name.Value == source.Name.Value && v.GetType() == source.GetType()) is { } target
                            && !ReferenceEquals(target, source))
                        {
                            CopyValue(source, target);
                        }
                    }
                }
            }
        }
    }

    private static void CopyValue(HtmlVariable source, HtmlVariable target)
    {
        switch (source, target)
        {
            case (HtmlNumberVariable a, HtmlNumberVariable b):
                b.Value.Value = a.Value.Value;
                break;
            case (HtmlBooleanVariable a, HtmlBooleanVariable b):
                b.Value.Value = a.Value.Value;
                break;
            case (HtmlTextVariable a, HtmlTextVariable b):
                b.Value.Value = a.Value.Value;
                break;
            case (HtmlColorVariable a, HtmlColorVariable b):
                b.Value.Value = a.Value.Value;
                break;
        }
    }
}
