using System.Collections.Immutable;
using System.Text.Json;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Html;

// Reading what was done to the files into the elements.
internal sealed partial class HtmlCompositionSync
{
    private void ScheduleReload(string path)
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            _reloadPaths.Add(path);
        }

        _reloadTimer.Change(ReadDelay, Timeout.InfiniteTimeSpan);
    }

    private void RunReload()
    {
        if (_disposed)
        {
            return;
        }

        // The timer keeps the history origin of whoever made the sync, which can be an agent that opened the project. A step
        // from here is not theirs (#6670).
        using IDisposable noOrigin = HistoryOriginScope.Enter(null);
        string[] paths;
        lock (_gate)
        {
            paths = [.. _reloadPaths];
            _reloadPaths.Clear();
        }

        try
        {
            // Where the page puts the images and the videos that the file has gained is asked of the browser here, and not where the
            // scene is changed, which a person is waiting for.
            foreach (string path in paths)
            {
                PrepareCore(path);
            }

            // What an agent or a person did to the file is a change of the scene, which waits for the edit that is going on.
            _host.InvokeEdit(() => ReadChanged(paths));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogError(ex, "Reading the compositions of scene {Scene} again failed.", _scene.Id.Value);
        }
    }

    /// <summary>Reads the files that have changed now, which otherwise happens after a moment.</summary>
    /// <remarks>Run it where the scene may be changed, as the host's <see cref="IHtmlCompositionHost.InvokeEdit"/> does.</remarks>
    public void ReadChanged() => ReadChanged(Paths);

    private void ReadChanged(IReadOnlyList<string> paths)
    {
        foreach (string path in paths)
        {
            if (_disposed)
            {
                return;
            }

            Placement? placement;
            lock (_gate)
            {
                _placements.TryGetValue(path, out placement);
            }

            // What Beutl has written itself is seen as a change of the file as well.
            if (placement is { LastText: { } known } && TryReadText(placement, out string text) && !string.Equals(known, text, StringComparison.Ordinal))
            {
                _host.ReadFileChange(() => Reconcile(path));
            }
            else
            {
                Reconcile(path);
            }
        }
    }

    /// <summary>
    /// Reads the file of a composition again and brings the elements of the scene to it, when the file differs from what was last read or
    /// written.
    /// </summary>
    /// <remarks>Run it where the scene may be changed, as the host's <see cref="IHtmlCompositionHost.Invoke"/> does.</remarks>
    public HtmlCompositionChanges Reconcile(string path)
    {
        ThrowIfDisposed();
        string full = HtmlCompositionElements.Normalize(path);
        return ReconcileCore(full, force: false, historyName: ReloadName);
    }

    /// <summary>Reads every composition of the scene again, as <see cref="Reconcile"/> does one.</summary>
    public IReadOnlyList<HtmlCompositionChanges> ReconcileAll(bool force = false)
    {
        ThrowIfDisposed();
        var all = new List<HtmlCompositionChanges>();
        foreach (string path in Paths)
        {
            all.Add(ReconcileCore(path, force, historyName: ReloadName));
        }

        return all;
    }

    /// <summary>
    /// Reads each composition that was added and has not been read, which otherwise happens after a moment: for a host that saves the scene
    /// as soon as it is edited, so that the file of the scene remembers what was read.
    /// </summary>
    /// <remarks>Run it where the scene may be changed, as the host's <see cref="IHtmlCompositionHost.Invoke"/> does.</remarks>
    public void ReadAdded()
    {
        ThrowIfDisposed();
        string[] added;
        lock (_gate)
        {
            added = [.. _placements.Values.Where(placement => placement.LastText is null).Select(placement => placement.Path)];
        }

        foreach (string path in added)
        {
            ReconcileCore(path, force: false, historyName: ReloadName);
        }
    }

    private HtmlCompositionChanges ReconcileCore(string path, bool force, string? historyName)
    {
        // A composition that has no element in the scene is not followed, and what happens to its file does not bring it back.
        Placement? existing;
        lock (_gate)
        {
            _placements.TryGetValue(path, out existing);
        }

        if (existing is null)
        {
            return HtmlCompositionChanges.None(path);
        }

        Placement placement = existing;
        Rewatch(placement);
        if (HoldsOnlyCopies(placement))
        {
            // Whoever shows what the page declares reads it again.
            if (TryReadText(placement, out string shown) && !string.Equals(placement.ShownText, shown, StringComparison.Ordinal))
            {
                placement.ShownText = shown;
                Reconciled?.Invoke(this, EventArgs.Empty);
            }

            return HtmlCompositionChanges.None(path);
        }

        if (!TryReadText(placement, out string text))
        {
            return HtmlCompositionChanges.None(path);
        }

        if (!force && !placement.HasSkippedEdits && placement.Deferred.Count == 0 && !placement.ReadAnyway
            && string.Equals(placement.LastText, text, StringComparison.Ordinal))
        {
            return LayOutPrepared(placement, text, historyName);
        }

        return ReconcileText(placement, text, historyName);
    }

    // Whether clips were pasted from another scene, or from a composition that is gone, without their page. They stay as they are, like any other copy
    // of a clip: the file is of the scene that has the page, or has had it.
    private bool HoldsOnlyCopies(Placement placement)
        => !_scene.SourceParts.Contains(placement.Path, PartOf(string.Empty, sound: false))
           && !HtmlCompositionElements.Find(_scene, placement.Path).Any(t => t.Content == HtmlElementContent.Page);

    // For a text that has been read: lays out the pictures that got another file in it, once the page has been asked about them.
    private HtmlCompositionChanges LayOutPrepared(Placement placement, string text, string? historyName)
    {
        lock (_gate)
        {
            if (placement.Prepared?.Text != text)
            {
                return HtmlCompositionChanges.None(placement.Path);
            }
        }

        // A step of history where one of them was given its file in one. The place of any other is kept out of it (UpdateElement).
        bool isStep = placement.LaidOut.Values.Any(picture => picture is { Source: null, IsStep: true });
        return ReconcileText(placement, text, isStep ? historyName : null);
    }

    // textPlan is the plan of the text, where the caller has just made it.
    private HtmlCompositionChanges ReconcileText(
        Placement placement, string text, string? historyName, HtmlCompositionPlan? beforeWrite = null, HtmlCompositionPlan? textPlan = null,
        bool arranges = true)
    {
        HtmlCompositionChanges changes = HtmlCompositionChanges.None(placement.Path);
        void Apply() => changes = ApplyText(placement, text, beforeWrite: beforeWrite, textPlan: textPlan, arranges: arranges);
        if (historyName is null)
        {
            // What follows from what the person did to the file is not a step of its own: undoing what they did brings it back. Nor is
            // what a scene takes from its files as it is opened.
            using (HistoryReplay.Enter())
            {
                Apply();
            }
        }
        else
        {
            // The host is told of the step before the text counts as read here, and nothing is to be written until it does.
            _isReading = true;
            try
            {
                _host.Edit(Apply, historyName);
            }
            finally
            {
                _isReading = false;
            }
        }

        placement.LastText = text;
        placement.ReadAnyway = false;
        if (!changes.IsEmpty || changes.LostAdditions.Count > 0 || changes.Copies.Count > 0 || changes.Notes.Count > 0)
        {
            Keep([changes]);
        }

        if (changes.LostAdditions.Count > 0)
        {
            _host.Report(new HtmlCompositionReport(placement.Path, HtmlCompositionReportKind.ClipsRemoved, changes.LostAdditions));
        }

        Reconciled?.Invoke(this, EventArgs.Empty);
        return changes;
    }

    /// <summary>
    /// Reads each composition of the scene whose file has changed and asks the browser where it puts the images and the videos that the
    /// file has gained or named another file for, so that reading it into the scene need not wait for the browser. It does not change the
    /// scene, and may be called from any thread; reading the file again does it for itself when it was not.
    /// </summary>
    public void PrepareAll()
    {
        ThrowIfDisposed();
        foreach (string path in Paths)
        {
            PrepareCore(path);
        }
    }

    private void PrepareCore(string path)
    {
        if (_host.Services is not { Pages: not null } services)
        {
            return;
        }

        Placement placement;
        HashSet<string> known;
        Dictionary<string, LaidOutPicture> laidOut;
        lock (_gate)
        {
            if (!_placements.TryGetValue(path, out Placement? found))
            {
                return;
            }

            // The first time a file is read is not a change of it: what the scene has is what the person has just added or opened.
            if (found.LastText is null)
            {
                return;
            }

            placement = found;
            known = [.. placement.KnownClipIds];
            laidOut = placement.LaidOut;
        }

        try
        {
            if (!TryReadText(placement, out string text)
                || (!placement.HasSkippedEdits && !placement.AwaitsLayout && string.Equals(placement.LastText, text, StringComparison.Ordinal)))
            {
                return;
            }

            HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(path, text, GetMediaLength);
            if (!plan.Elements.Any(item => IsNewMedia(item, known) || HasAnotherPicture(item, laidOut)))
            {
                return;
            }

            HtmlCompositionPlan laid = HtmlMediaLayouts.Apply(plan, services, include: item => IsNewMedia(item, known));
            // What is noted of a picture says how its element is made, and one that has another file keeps the element it has.
            laid = laid with { Elements = HtmlMediaLayouts.Apply(laid, services, include: item => HasAnotherPicture(item, laidOut)).Elements };
            lock (_gate)
            {
                placement.Prepared = (text, laid);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Reading it again goes on without the layout, which is what a host without a browser gets.
            s_logger.LogWarning(ex, "The images and the videos of the composition {Path} could not be laid out.", path);
        }
    }

    // Whether the clip, whose picture Beutl draws, names another file than the one its picture was laid out for, whose size its place was
    // worked out for.
    private static bool HasAnotherPicture(HtmlPlannedElement item, Dictionary<string, LaidOutPicture> laidOut)
        => item is { Role: HtmlElementRole.Clip, Clip: { } clip }
           && laidOut.TryGetValue(item.ClipId, out LaidOutPicture picture) && picture.Source != clip.Source;

    // The file that the picture of each clip was laid out for, for the pictures that Beutl draws. One that was given another file here and not
    // laid out for it, as the page was not asked or did not say, has none: the page is asked again when the file is read the next time.
    private Dictionary<string, LaidOutPicture> ReadLaidOut(
        Placement placement, HtmlCompositionPlan plan, HashSet<string> placed, HashSet<string> kept, HashSet<string> given, bool asked)
    {
        var laidOut = new Dictionary<string, LaidOutPicture>(StringComparer.Ordinal);
        HashSet<string> drawn =
        [
            .. HtmlCompositionElements.Find(_scene, placement.Path)
                .Where(t => t.Content is HtmlElementContent.Image or HtmlElementContent.Video)
                .Select(t => t.ClipId),
        ];
        foreach (HtmlClipInfo clip in plan.Composition.Clips.Where(clip => drawn.Contains(clip.Id)))
        {
            bool isKnown = placement.LaidOut.TryGetValue(clip.Id, out LaidOutPicture before);
            if (placed.Contains(clip.Id))
            {
                laidOut[clip.Id] = new LaidOutPicture(clip.Source);
            }
            else if (given.Contains(clip.Id))
            {
                // The page was asked about a picture whose file changed, and gave it no place: it waits no more. A page that was not asked
                // leaves the picture waiting for it.
                bool waits = !asked || !isKnown || before.Source == clip.Source;
                laidOut[clip.Id] = new LaidOutPicture(null, IsStep: before.IsStep || !HistoryReplay.IsActive, Waits: waits);
            }
            else if (isKnown)
            {
                // A picture that waits for another file goes on waiting, unless the prepared plan asked the page and it gave no place.
                bool noPlace = asked && plan.Elements.Any(item =>
                    item is { Role: HtmlElementRole.Clip, Clip: not null } && item.ClipId == clip.Id && item.Layout is null);
                laidOut[clip.Id] = noPlace && before.Waits ? before with { Waits = false } : before;
            }
            else if (!kept.Contains(clip.Id))
            {
                laidOut[clip.Id] = new LaidOutPicture(clip.Source);
            }
        }

        return laidOut;
    }

    private static bool IsNewMedia(HtmlPlannedElement item, HashSet<string> known)
        => item.Role == HtmlElementRole.Clip && item.Clip is { Kind: HtmlClipKind.Image or HtmlClipKind.Video } && !known.Contains(item.ClipId);

    // makesRoom says whether the other elements of the scene make room for the clips. For a page that an agent adds they do not: the agent has
    // said which layer it goes on, and its clips may share theirs with what is there, as any element that an agent adds may.
    // arranges says whether clips can go to other layers at all, which is not so where undo has put them where they were.
    private HtmlCompositionChanges ApplyText(
        Placement placement, string text, bool makesRoom = true, HtmlCompositionPlan? beforeWrite = null, HtmlCompositionPlan? textPlan = null,
        bool arranges = true)
    {
        string path = placement.Path;
        HtmlCompositionPlan? prepared = null;
        lock (_gate)
        {
            if (placement.Prepared is { } ready && string.Equals(ready.Text, text, StringComparison.Ordinal))
            {
                prepared = ready.Plan;
            }

            placement.Prepared = null;
        }

        HtmlCompositionPlan plan = prepared ?? textPlan ?? HtmlCompositionPlanner.Plan(path, text, GetMediaLength);
        TieSoundsToFile(plan);
        List<HtmlCompositionElements.TiedElement> tied = InOrderOfFollowing(placement, plan, HtmlCompositionElements.Find(_scene, path), beforeWrite);
        var added = new List<string>();
        var removed = new List<string>();
        var updated = new List<string>();
        var lost = new List<HtmlRemovedClip>();
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        var deferred = new Dictionary<Guid, DeferredEdit>();
        var missingMedia = new HashSet<string>(StringComparer.Ordinal);
        var unremembered = new HashSet<string>(StringComparer.Ordinal);
        // The clips whose pictures are given another file here, those whose pictures are laid out, and those whose pictures a lock keeps as they
        // are. One that a lock only keeps on its layer takes its file, and is laid out for it.
        var given = new HashSet<string>(StringComparer.Ordinal);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        // What the plan cannot say of the images and the videos that are made here, as no browser was asked about them.
        var unasked = new List<string>();
        bool pageSkipped = false;
        // The layers of the scene whose content went to another one, to make room.
        IReadOnlyDictionary<int, int> shifted = new Dictionary<int, int>();
        // A reading that is no step of history puts nothing into a list of the scene and takes nothing out of one: undo looks there for what
        // the earlier steps have put in, and goes no further back where that is gone. Only what a lock had held back can ask for it then,
        // which waits for the next reading that is a step. A scene that is being opened has no steps yet.
        bool isStep = !HistoryReplay.IsActive || placement.LastText is null;
        Dictionary<string, JsonElement> newDefaults = DefaultsOf(plan.Variables);

        void Skip(string id, Element? element = null)
        {
            skipped.Add(NameOf(path, id));
            if (id.Length == 0) pageSkipped = true;
            if (element is not null) Defer(id, element);
        }

        // A clip that cannot get an element now, which is tried again when the file is read the next time.
        void LeaveOut(HtmlPlannedElement item)
        {
            if (item.Role == HtmlElementRole.Clip) missingMedia.Add(item.ClipId);
            unremembered.Add(PartOf(item));
            Skip(item.ClipId);
        }

        // Something locked keeps the clip on its layer. What the file says of its media it has been given, and is not given again later.
        void SkipLayer(ReadClip clip, Element element, DirtyKinds pending)
        {
            Skip(clip.Item.ClipId);
            Guid id = element.Id.Value;
            if (clip.Reading == HtmlClipReading.Relayered)
            {
                DeferredEdit? waiting = placement.Deferred.GetValueOrDefault(id);
                if (waiting is { Raw: null })
                {
                    // An entry whose baseline was not known keeps it so: what the file says now is not what the element was given.
                    deferred.TryAdd(id, waiting);
                }
                else if (TryGetPrevious(placement, element, clip.Item.Clip!, out ClipRaw previous))
                {
                    // Where its media was held back too, it stays compared with all that it was last given.
                    deferred.TryAdd(id, new DeferredEdit(
                        RawAfterUpdate(clip.Item, previous, pending) with { TrackIndex = previous.TrackIndex, ZIndex = previous.ZIndex },
                        waiting?.Defaults ?? placement.Defaults));
                }
            }
        }

        // The element is compared with what it was last given when the file is read the next time.
        void Defer(string id, Element element)
            => deferred[element.Id.Value] = placement.Deferred.GetValueOrDefault(element.Id.Value)
                ?? new DeferredEdit(placement.Raw.TryGetValue(id, out ClipRaw raw) ? raw : null, placement.Defaults);

        var copies = new List<HtmlCompositionElements.TiedElement>();
        // Where the elements that the file moved or lengthened end, which the scene reaches when it grows with what is added to it.
        MediaTime reached = MediaTime.Zero;

        using (Suppress())
        {
            var matched = new HashSet<Element>(ReferenceEqualityComparer.Instance);
            int pageLayer = FindPageLayer(placement, tied);
            KeyValuePair<DirtyKey, DirtyKinds>[] touched;
            lock (_gate)
            {
                touched = [.. placement.Dirty];
            }

            // What was done to a copy of an element is the copy's own: it does not keep the element that follows the file from being read.
            Dictionary<string, DirtyKinds> dirty = touched.Length == 0
                ? new Dictionary<string, DirtyKinds>(StringComparer.Ordinal)
                : FoldDirty(touched, FindFollowingElements(plan, tied));
            // What an element that takes a clip over has of its own does, as it is still to be written.
            AddTakeovers(placement, plan, tied, dirty);

            // With nothing remembered of the file there is nothing to compare the lanes with, and the page element may have been moved
            // since they were written, so an element that the scene has keeps the layer it was saved on.
            bool comparesLayers = placement.LastText is not null || placement.Raw.Count > 0;
            // What something locked kept on its layer the last time is compared with the other clips again.
            bool wasBlocked = placement.HasSkippedEdits;
            // A locked layer with a clip of the composition on it is a lane that the person has locked: the file puts nothing on it. A clip whose
            // lane falls on a layer that is locked for something else gets another layer, and only the page has no other one.
            bool IsLaneLocked(HtmlPlannedElement item)
                => _scene.IsLayerLocked(pageLayer + item.Layer)
                   && (!makesRoom || item.Role == HtmlElementRole.Page || tied.Any(t => t.Element.ZIndex.Value == pageLayer + item.Layer));

            // The clips of the file, with the elements that they have.
            var clips = new List<ReadClip>();
            // The picture of each video, so that the sound that comes with it is put in a group with it, as the importer does.
            var pictures = new Dictionary<string, Element>(StringComparer.Ordinal);
            // The videos whose picture was deleted: their sound, which would play without it, is not made either.
            var deletedPictures = new HashSet<string>(StringComparer.Ordinal);
            foreach (HtmlPlannedElement item in plan.Elements)
            {
                HtmlCompositionElements.TiedElement? existing = FindMatch(tied, item, matched);
                if (existing is null)
                {
                    // A part that the scene has had and that no element holds was deleted, and is not made again. The sound of another piece does not hold it.
                    string part = PartOf(item);
                    bool deleted = _scene.SourceParts.Contains(path, part) && !tied.Any(t => !t.IsOfAnotherPiece && PartOf(t) == part);
                    if (deleted && item.Role == HtmlElementRole.Clip)
                    {
                        deletedPictures.Add(item.ClipId);
                    }

                    if (deleted || (item.Role == HtmlElementRole.Audio && deletedPictures.Contains(item.ClipId)))
                    {
                        continue;
                    }

                    if (!isStep || IsLaneLocked(item))
                    {
                        LeaveOut(item);
                        continue;
                    }

                    // Its element is made when its layer is known.
                    clips.Add(new ReadClip(item, null, HtmlClipReading.Relayered));
                    continue;
                }

                // Keep the match even when the clip cannot change. A second copy must not take its place.
                matched.Add(existing.Element);
                if (item.Clip is { Kind: HtmlClipKind.Video } && item.Role == HtmlElementRole.Clip)
                {
                    pictures[item.ClipId] = existing.Element;
                }

                DirtyKinds pending = dirty.GetValueOrDefault(item.ClipId);
                // Undo brings a picture back without the sound that had been put away from it when it was deleted.
                (Guid Sound, Guid Picture) putAway;
                lock (_gate)
                {
                    putAway = placement.PutAway.GetValueOrDefault(item.ClipId);
                }

                if (pictures.TryGetValue(item.ClipId, out Element? shown) && putAway == (existing.Element.Id.Value, shown.Id.Value))
                {
                    pending |= DirtyKinds.Timing;
                }

                // A layer is read from the file when what the file says of it has changed, and not because of what the other clips have
                // made of it.
                bool relayered = comparesLayers && !pending.HasFlag(DirtyKinds.Layer) && item.Clip is { } clip
                    && RawChanged(placement, existing.Element, clip, layerOnly: true);
                if (_scene.IsElementLocked(existing.Element))
                {
                    // What the file asks of a locked element it keeps as it is, and is said only where the file would change it.
                    if (WouldChangeLockedElement(placement, existing, item, plan, pending, relayered, prepared is not null, newDefaults))
                    {
                        Skip(item.ClipId, existing.Element);
                    }
                    else if (pending.HasFlag(DirtyKinds.Media) && item.Clip is { } pendingClip
                        && RawChanged(placement, existing.Element, pendingClip, layerOnly: false))
                    {
                        // What the person changes of the media is written first, and what the file says of it is kept to be read after that.
                        Defer(item.ClipId, existing.Element);
                    }

                    if (item.Role == HtmlElementRole.Clip) kept.Add(item.ClipId);
                    clips.Add(new ReadClip(item, existing.Element, HtmlClipReading.Held));
                    continue;
                }

                if (relayered && IsLaneLocked(item))
                {
                    Skip(item.ClipId, existing.Element);
                    if (item.Role == HtmlElementRole.Clip) kept.Add(item.ClipId);
                    clips.Add(new ReadClip(item, existing.Element, HtmlClipReading.Held));
                    continue;
                }

                TimeRange before = existing.Element.Range;
                if (UpdateElement(placement, existing, item, plan, pending, given, placed))
                {
                    updated.Add(NameOf(path, item.ClipId));
                }

                if (comparesLayers && pending.HasFlag(DirtyKinds.Media) && item.Clip is { } held
                    && RawChanged(placement, existing.Element, held, layerOnly: false))
                {
                    // What a person is changing of the media is written first, and what the file says of it is read after that.
                    DeferredEdit? waiting = placement.Deferred.GetValueOrDefault(existing.Element.Id.Value);
                    ClipRaw? previous = waiting is not null
                        ? waiting.Raw
                        : placement.Raw.TryGetValue(item.ClipId, out ClipRaw known) ? known : null;

                    deferred[existing.Element.Id.Value] = new DeferredEdit(
                        previous is { } acceptedFrom ? RawAfterUpdate(item, acceptedFrom, pending) : null,
                        waiting?.Defaults ?? placement.Defaults);
                }

                TimeRange after = existing.Element.Range;
                if (after.End > before.End && after.End > reached)
                {
                    reached = after.End;
                }

                clips.Add(new ReadClip(
                    item,
                    existing.Element,
                    pending.HasFlag(DirtyKinds.Layer) ? HtmlClipReading.Held
                        : relayered ? HtmlClipReading.Relayered
                        : after != before || wasBlocked ? HtmlClipReading.Retimed
                        : HtmlClipReading.Same));
            }

            // The length that the composition last gave the page element, which decides whether the element still follows it. A guess gives
            // it nothing, so that a length that the file says later is compared with the one the element was given, and not with a guess.
            if (!pageSkipped && (!plan.Elements[0].LengthIsGuess || placement.PageLength is null))
            {
                placement.PageLength = plan.Elements[0].Length;
            }

            if (reached > MediaTime.Zero)
            {
                _scene.ExtendDurationToCover(reached, _host.AutoAdjustDuration);
            }

            var leaving = new List<HtmlCompositionElements.TiedElement>();
            foreach (HtmlCompositionElements.TiedElement gone in tied.Where(t => !matched.Contains(t.Element)))
            {
                // Another element already stands for this clip, so this one is a copy of it (it was duplicated or pasted). It is left as it
                // is, and an element is taken away only when the file has no clip of its kind any longer.
                if (plan.Elements.Any(item => Fits(gone, item)))
                {
                    copies.Add(gone);
                    continue;
                }

                // A video whose file is not one that Beutl opens keeps the picture it had, and so its sound.
                if (gone.Content == HtmlElementContent.Sound
                    && plan.Elements.Any(item => item.ClipId == gone.ClipId && item.Clip is { Kind: HtmlClipKind.Video, HasAudio: true }))
                {
                    continue;
                }

                if (!isStep || _scene.IsElementLocked(gone.Element))
                {
                    Skip(gone.ClipId, gone.Element);
                    continue;
                }

                leaving.Add(gone);
            }

            HtmlLayerRoom room = arranges
                ? ArrangeLayers(path, clips, leaving, pageLayer, makesRoom)
                : new HtmlLayerRoom(new Dictionary<string, int>(), new Dictionary<int, int>(), new HashSet<string>(), pageLayer);
            ShiftLayers(
                room.Shifts,
                new HashSet<Element>(
                    clips.Where(clip => room.Clips.ContainsKey(clip.Key)).Select(clip => clip.Element).OfType<Element>(), ReferenceEqualityComparer.Instance));
            // Learning the page layer on import must not add an undo step. Only record a shift made while arranging the elements.
            int pageLayerBefore = pageLayer;
            pageLayer = room.PageLayer;
            placement.PageLayer = pageLayer;
            if (pageLayerBefore != pageLayer)
            {
                // The page can be deleted after undo, before another read can refresh its remembered layer.
                _host.Record(
                    () => SetPageLayer(placement, pageLayer),
                    () => SetPageLayer(placement, pageLayerBefore));
            }
            foreach (ReadClip clip in clips)
            {
                if (clip.Element is not { } element)
                {
                    continue;
                }

                if (room.Blocked.Contains(clip.Key))
                {
                    SkipLayer(clip, element, dirty.GetValueOrDefault(clip.Item.ClipId));
                }
                else
                {
                    if (room.Clips.TryGetValue(clip.Key, out int layer) && layer != element.ZIndex.Value)
                    {
                        element.ZIndex.Value = layer;
                        if (!updated.Contains(clip.Item.ClipId))
                        {
                            updated.Add(clip.Item.ClipId);
                        }
                    }

                    if (clip.Reading == HtmlClipReading.Relayered && clip.Item.Clip is { } layerClip
                        && deferred.TryGetValue(element.Id.Value, out DeferredEdit? relayerWaiting) && relayerWaiting.Raw is { } waitingRaw)
                    {
                        deferred[element.Id.Value] = relayerWaiting with
                        {
                            Raw = waitingRaw with { TrackIndex = layerClip.TrackIndex, ZIndex = layerClip.ZIndex },
                        };
                    }
                }
            }

            foreach (ReadClip clip in clips.Where(clip => clip.Element is null))
            {
                HtmlPlannedElement item = clip.Item;
                // A video whose picture could not be added must not leave an orphan sound.
                if ((item.Clip is not null && !room.Clips.ContainsKey(clip.Key))
                    || (item.Role == HtmlElementRole.Audio && missingMedia.Contains(item.ClipId)))
                {
                    LeaveOut(item);
                    continue;
                }

                Element created = HtmlCompositionElements.Create(plan, item);
                created.ZIndex.Value = room.Clips.GetValueOrDefault(clip.Key, pageLayer + item.Layer);
                if (_host.GetElementUri(created) is { } uri)
                {
                    created.Uri = uri;
                }

                _scene.AddChild(created, ElementOverlapHandling.Allow, _host.AutoAdjustDuration);
                // The element that was made for the clip is the one that follows the file from now on, and not a duplicate of it.
                matched.Add(created);
                added.Add(NameOf(path, item.ClipId));
                if (prepared is null && HtmlMediaLayouts.DescribeUnasked(plan, item) is { } note)
                {
                    unasked.Add(note);
                }

                if (item.Clip is { Kind: HtmlClipKind.Video })
                {
                    if (item.Role == HtmlElementRole.Clip)
                    {
                        pictures[item.ClipId] = created;
                    }
                    else if (item.Role == HtmlElementRole.Audio && pictures.TryGetValue(item.ClipId, out Element? picture))
                    {
                        _scene.Groups.Add(ImmutableHashSet.Create(picture.Id.Value, created.Id.Value));
                        // The sound belongs to this picture even before the picture's new position is written to the file.
                        _followers[(item.ClipId, created.Id.Value)] = new Follower(_followers.Count, Picture: picture.Id.Value);
                    }
                }
            }

            foreach (HtmlCompositionElements.TiedElement gone in leaving)
            {
                string[] additions = DescribeAdditions(gone.Element);
                if (additions.Length > 0)
                {
                    lost.Add(new HtmlRemovedClip(gone.ClipId, gone.Element.Name.Value, additions));
                }

                _scene.RemoveElementsFromGroups([gone.Element.Id.Value]);
                _scene.RemoveChild(gone.Element);
                removed.Add(NameOf(path, gone.ClipId));
            }

            shifted = room.Shifts;
            // A copy of an element is not the page's to give a default to: its variables are its own.
            List<string> redrawn = SyncVariables(
                placement,
                plan.Variables,
                newDefaults,
                [.. HtmlCompositionElements.Find(_scene, path).Where(t =>
                    isStep && !deferred.ContainsKey(t.Element.Id.Value)
                    && !_scene.IsElementLocked(t.Element)
                    && !copies.Any(c => ReferenceEquals(c.Element, t.Element)))]);
            updated.AddRange(redrawn.Except(added).Except(updated).ToArray());
            RememberRaw(placement, plan);
            if (!isStep)
            {
                // The variables that a lock had held back wait as well. What else the file says of their elements, those have been given, so that only a page
                // and what it draws, which have variables, have anything left to wait with. Where the file says what the element has, it waits no longer.
                foreach (HtmlCompositionElements.TiedElement t in tied.Where(t => t.Content is HtmlElementContent.Page or HtmlElementContent.Drawn))
                {
                    if (placement.Deferred.TryGetValue(t.Element.Id.Value, out DeferredEdit? waiting)
                        && !deferred.ContainsKey(t.Element.Id.Value)
                        && VariablesWouldChange(placement, t, plan.Variables, newDefaults, waiting.Defaults)
                        && deferred.TryAdd(
                            t.Element.Id.Value,
                            new DeferredEdit(
                                waiting.Raw is null ? null
                                    : placement.Raw.TryGetValue(t.ClipId, out ClipRaw raw) ? raw : waiting.Raw,
                                waiting.Defaults)))
                    {
                        skipped.Add(NameOf(path, t.ClipId));
                    }
                }
            }

            // What the file holds now has been read, and a part that has left it is forgotten, so that a clip added again with its id
            // is new. A composition whose last element went in this reading has been let go, and nothing is remembered of it.
            if (IsFollowed(placement))
            {
                _scene.SourceParts.Set(path, plan.Elements.Select(PartOf).Except(unremembered));
            }

            Dictionary<string, LaidOutPicture> laidOut = ReadLaidOut(placement, plan, placed, kept, given, asked: prepared is not null);
            lock (_gate)
            {
                placement.Deferred = deferred;
                placement.HasSkippedEdits = skipped.Count > 0;
                placement.KnownClipIds = [.. plan.Elements.Select(item => item.ClipId).Except(missingMedia)];
                // The page was asked about each picture that had another file when the plan was prepared, and has said what it can of it.
                placement.AwaitsLayout = plan.Elements.Any(item =>
                    !kept.Contains(item.ClipId)
                    && HasAnotherPicture(item, laidOut)
                    && (prepared is null || !HasAnotherPicture(item, placement.LaidOut)));
                placement.LaidOut = laidOut;
                if (missingMedia.Count > 0 && prepared is not null)
                {
                    placement.Prepared = (text, prepared);
                }
                placement.Followed = [.. matched.Select(element => element.Id.Value)];
            }

            RememberPlaces(placement, plan, unsettled: dirty.Keys);
            RememberReading(placement);
            if (isStep && placement.LastText is { } textBefore && !string.Equals(textBefore, text, StringComparison.Ordinal))
            {
                object versionBefore = placement.Version;
                placement.Version = new object();
                if (HistoryOriginScope.Current is { Kind: HistoryOriginKind.AgentTurn })
                {
                    placement.UndoneFollowUps.Clear();
                    RecordText(placement, textBefore, versionBefore, text);
                }
                else if (!placement.ReadAnyway)
                {
                    RememberFileChange(placement, textBefore, plan);
                }
            }
        }

        if (placement.AwaitsLayout && (given.Count > 0 || placement.LastText != text))
        {
            // Nobody waits here for the browser: a variable was given another file, for one. The picture has the file already. A reading that
            // found nothing new asks for no other one, which would go on for ever where the page cannot be asked.
            ScheduleReload(path);
        }

        string[] layoutNotes = [.. plan.LayoutNotes ?? [], .. unasked];
        if (added.Count > 0 && layoutNotes.Length > 0)
        {
            _host.Report(new HtmlCompositionReport(path, HtmlCompositionReportKind.MediaLayout, [], string.Join(" ", layoutNotes)));
        }

        // Said once for each copy: it stays as it is every time the file is read, and does not follow it.
        HtmlCopiedElement[] told;
        lock (_gate)
        {
            told =
            [
                .. copies
                    .Where(copy => placement.ReportedCopies.Add(copy.Element.Id.Value))
                    .Select(copy => new HtmlCopiedElement(copy.ClipId, copy.Element.Name.Value)),
            ];
        }

        if (told.Length > 0)
        {
            string names = string.Join(", ", told.Select(copy => NameOf(path, copy.ClipId)).Distinct());
            _host.Report(new HtmlCompositionReport(path, HtmlCompositionReportKind.CopiedElements, [], names));
        }

        IReadOnlyList<string> notes = [.. plan.Notes, .. unasked];
        if (shifted.Count > 0)
        {
            string layers = string.Join(", ", shifted.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key} to {entry.Value}"));
            notes = [.. notes, $"To make room for clips of the file, what else was on some layers went to higher ones: {layers}."];
        }

        if (skipped.Count > 0 && isStep)
        {
            string names = string.Join(", ", skipped);
            string warning = $"Skipped clips with protected elements or locked layers: {names}. Their file may differ from the timeline.";
            notes = [.. notes, warning];
            _host.Report(new HtmlCompositionReport(path, HtmlCompositionReportKind.LockedElements, [], names));
        }

        return new HtmlCompositionChanges(path, added, removed, updated, lost, notes) { Copies = told };
    }

    // How the changes and the reports name a clip, or the page, whose clip id is empty.
    private static string NameOf(string path, string clipId) => clipId.Length == 0 ? Path.GetFileNameWithoutExtension(path) : clipId;

    // Which of two elements that stand for the same clip follows the file is not for the order of the scene to say, which is not the same
    // each time the scene is read from its files. The one that followed the file first goes on doing it, also where undo brings it back
    // beside a copy that has taken its clip over since, and then the one that did the last time. What is known only in
    // memory is gone when the scene is opened again, and then it is the one whose time is the file's (a copy that was moved or trimmed
    // is not), and then the one that is named for the clip, and then the first one on the timeline, and then the same one each time.
    private List<HtmlCompositionElements.TiedElement> InOrderOfFollowing(
        Placement placement, HtmlCompositionPlan plan, List<HtmlCompositionElements.TiedElement> tied, HtmlCompositionPlan? beforeWrite = null)
    {
        if (tied.Count < 2)
        {
            return tied;
        }

        HashSet<Guid> followed;
        Dictionary<Guid, DeferredEdit> deferred;
        lock (_gate)
        {
            followed = placement.Followed;
            deferred = placement.Deferred;
        }

        string pageName = Path.GetFileNameWithoutExtension(placement.Path);
        ILookup<string, HtmlPlannedElement> planned = plan.Elements.ToLookup(item => item.ClipId, StringComparer.Ordinal);
        Follower? FollowerOf(HtmlCompositionElements.TiedElement t) => _followers.GetValueOrDefault((t.ClipId, t.Element.Id.Value));

        // A picture can move before the clip first follows the file. Its sound is then still where the file had it.
        var soundsBefore = beforeWrite?.Elements.Where(item => item.Role == HtmlElementRole.Audio)
            .ToDictionary(item => item.ClipId, StringComparer.Ordinal);
        bool AtFileTime(HtmlCompositionElements.TiedElement t)
            => t.Content == HtmlElementContent.Sound && soundsBefore?.GetValueOrDefault(t.ClipId) is { } audio
                && tied.All(other => other.ClipId != t.ClipId || FollowerOf(other) is null)
                ? IsAt(t.Element, audio)
                : AgreesWithFile(t, planned);

        HtmlCompositionElements.TiedElement[] ordered =
        [
            .. tied
                .OrderBy(t => FollowerOf(t)?.Order ?? int.MaxValue)
                .ThenBy(t => followed.Contains(t.Element.Id.Value) ? 0 : 1)
                .ThenBy(t => AgreesWithFile(t, planned) ? 0 : 1)
                .ThenBy(t => IsNamedForClip(t, pageName) ? 0 : 1)
                .ThenBy(t => t.Element.Start.Value.Flicks)
                .ThenBy(t => t.Element.Id.Value),
        ];

        var pictures = new Dictionary<string, Element>(StringComparer.Ordinal);
        foreach (HtmlCompositionElements.TiedElement t in ordered.Where(IsPicture))
        {
            pictures.TryAdd(t.ClipId, t.Element);
        }

        bool IsOfVideo(HtmlCompositionElements.TiedElement t)
            => t.Content == HtmlElementContent.Sound && planned[t.ClipId].Any(item => item.Role == HtmlElementRole.Audio);

        // Each piece of a video has a sound of its own. The one that has followed the file with the picture that does so now comes first, or with the one that
        // did it last where none is left; where there is a picture, the sound of another one comes last. Of equals, the order above says which, as it does of
        // pictures.
        Dictionary<string, ClipPlace>? places = _places.GetValueOrDefault(placement.Path);
        int RankOfSound(HtmlCompositionElements.TiedElement t)
        {
            if (!IsOfVideo(t))
            {
                return 0;
            }

            if (FollowerOf(t)?.Picture is not { } own)
            {
                return 1;
            }

            if (pictures.TryGetValue(t.ClipId, out Element? picture))
            {
                return own == picture.Id.Value ? 0 : 2;
            }

            return own == places?.GetValueOrDefault(t.ClipId)?.Picture ? 0 : 1;
        }

        HtmlCompositionElements.TiedElement MarkAnotherPiece(HtmlCompositionElements.TiedElement t)
            => IsOfVideo(t) && pictures.TryGetValue(t.ClipId, out Element? picture)
                && IsOfAnotherPiece(t, picture, tied, deferred, placement, AtFileTime(t),
                    places?.GetValueOrDefault(t.ClipId)?.Element == t.Element.Id.Value)
                ? t with { IsOfAnotherPiece = true }
                : t;

        return [.. ordered.OrderBy(RankOfSound).Select(MarkAnotherPiece)];
    }

    // Whether the sound of a video belongs to another piece than the picture that follows the file, which is decided in this order:
    // 1. It last followed the file with a picture or was just created for one. It belongs to this picture if it is the same one, or if it starts
    //    with the sound and plays the same part of the media. Otherwise it belongs to another.
    // 2. Nothing says with which. It belongs to this one
    //    a. if it starts with it, and lasts as long as it where another picture of the clip starts there too;
    //    b. if it has never followed the file and is where the file puts the clip. When reading back a write, use the position before
    //       the write only if no element of this clip in the scene has followed the file;
    //    c. if a lock kept it from the last reading, unless it stood for the clip itself then; or
    //    d. on opening, if a lock held this picture but no sound of the clip at the last reading. The sound must still play what
    //       that reading gave it, at the time it gave it, and start with no other picture of the clip.
    //    Otherwise it belongs to another.
    // Where the clip has no picture in the scene, there is nothing to ask.
    private bool IsOfAnotherPiece(
        HtmlCompositionElements.TiedElement sound,
        Element picture,
        List<HtmlCompositionElements.TiedElement> tied,
        Dictionary<Guid, DeferredEdit> deferred,
        Placement placement,
        bool atFileTime,
        bool stoodForClip)
    {
        bool StartsWith(Element other) => SameTime(sound.Element.Start.Value, other.Start.Value);
        Follower? follower = _followers.GetValueOrDefault((sound.ClipId, sound.Element.Id.Value));
        if (follower?.Picture is { } own)
        {
            return own != picture.Id.Value && !(StartsWith(picture) && PlaysSamePart(sound, picture, placement));
        }

        bool StartsWithAnotherPicture()
            => tied.Any(t => t.ClipId == sound.ClipId && IsPicture(t) && t.Element != picture && StartsWith(t.Element));
        bool IsHeldBehind()
            => placement.LastText is null
               && deferred.ContainsKey(picture.Id.Value)
               && !tied.Any(t => t.ClipId == sound.ClipId && t.Content == HtmlElementContent.Sound && deferred.ContainsKey(t.Element.Id.Value))
               && placement.Raw.TryGetValue(sound.ClipId, out ClipRaw read) && PlaysAs(sound.Element, read)
               && read.Start is { } start
               && SameTime(sound.Element.Start.Value, new MediaTime(start))
               && (read.Length is not { } length || SameTime(sound.Element.Length.Value, new MediaTime(length)));
        bool isWithIt = StartsWith(picture) && (SameTime(sound.Element.Length.Value, picture.Length.Value) || !StartsWithAnotherPicture());
        return !isWithIt
               && !(follower is null && atFileTime)
               && !(deferred.ContainsKey(sound.Element.Id.Value) && !stoodForClip)
               && !(IsHeldBehind() && !StartsWithAnotherPicture());
    }

    // Whether the element draws a video. One of the kind that the clip was before, which a lock keeps in the scene, is no picture of it.
    private static bool IsPicture(HtmlCompositionElements.TiedElement tied)
        => tied.Content is HtmlElementContent.Video or HtmlElementContent.Drawn;

    // Whether the sound plays the part of its media, at the speed and the volume, that the clip said.
    private static bool PlaysAs(Element sound, ClipRaw clip)
        => sound.Objects.OfType<Sound>().FirstOrDefault() is { } heard
           && PlaysSamePart(heard, clip)
           && Math.Abs(heard.Gain.Value - (HtmlMediaDefaults.Volume(clip.Volume) * 100)) < 0.001;

    private static bool PlaysSamePart(Sound heard, ClipRaw clip)
        => SameTime(heard.OffsetPosition.Value, MediaTime.FromSeconds(HtmlMediaDefaults.Start(clip.MediaStart)))
           && Math.Abs(heard.Speed.Value - (HtmlMediaDefaults.Rate(clip.PlaybackRate) * 100)) < 0.001;

    // A video drawn by the page takes its offset and speed from the last reading of the file.
    private static bool PlaysSamePart(HtmlCompositionElements.TiedElement sound, Element picture, Placement placement)
        => sound.Element.Objects.OfType<Sound>().FirstOrDefault() is { } heard
           && (picture.Objects.OfType<SourceVideo>().FirstOrDefault() is { } seen
               ? SameTime(heard.OffsetPosition.Value, seen.OffsetPosition.Value) && Math.Abs(heard.Speed.Value - seen.Speed.Value) < 0.001f
               : placement.Raw.TryGetValue(sound.ClipId, out ClipRaw clip) && PlaysSamePart(heard, clip));

    // Whether the element is where the file puts its clip. The page element is the person's once it is made, and its time says nothing.
    private static bool AgreesWithFile(HtmlCompositionElements.TiedElement tied, ILookup<string, HtmlPlannedElement> planned)
    {
        if (tied.Content == HtmlElementContent.Page)
        {
            return false;
        }

        HtmlPlannedElement? item = planned[tied.ClipId].FirstOrDefault(i => Fits(tied, i));
        return item is not null && IsAt(tied.Element, item);
    }

    // What the scene remembers an element of a clip by: the id of the clip, and for a sound one of its own, so that the sound of a video
    // is deleted, and gained, apart from its picture.
    private static string PartOf(string clipId, bool sound) => sound ? HtmlCompositionPlanner.AudioKey(clipId) : clipId;

    private static string PartOf(HtmlPlannedElement item)
        => PartOf(item.ClipId, item.Role == HtmlElementRole.Audio || item.Clip is { Kind: HtmlClipKind.Audio });

    private static string PartOf(HtmlCompositionElements.TiedElement tied)
        => PartOf(tied.ClipId, tied.Content == HtmlElementContent.Sound);

    private bool IsFollowed(Placement placement)
    {
        lock (_gate)
        {
            return _placements.TryGetValue(placement.Path, out Placement? current) && ReferenceEquals(current, placement);
        }
    }

    // The elements that stand for what the plan asks for. Any other element of the same clips is a copy of one of them: it neither
    // follows the file nor is written to it.
    private static HashSet<Element> FindFollowingElements(HtmlCompositionPlan plan, List<HtmlCompositionElements.TiedElement> tied)
        => new(Match(plan, tied).Select(match => match.Element).OfType<Element>(), ReferenceEqualityComparer.Instance);

    // What was done to the elements that follow the file, by clip. What was done to a copy of an element is the copy's own, and is not the clip's.
    private static Dictionary<string, DirtyKinds> FoldDirty(KeyValuePair<DirtyKey, DirtyKinds>[] touched, HashSet<Element> following)
    {
        var folded = new Dictionary<string, DirtyKinds>(StringComparer.Ordinal);
        foreach ((DirtyKey key, DirtyKinds kinds) in touched)
        {
            if (following.Contains(key.Owner))
            {
                folded[key.ClipId] = folded.GetValueOrDefault(key.ClipId) | kinds;
            }
        }

        return folded;
    }

    private static bool IsNamedForClip(HtmlCompositionElements.TiedElement tied, string pageName)
    {
        string name = tied.Element.Name.Value;
        return tied.Content == HtmlElementContent.Page
            ? string.Equals(name, pageName, StringComparison.Ordinal)
            : string.Equals(name, tied.ClipId, StringComparison.Ordinal) || string.Equals(name, tied.ClipId + HtmlPlannedElement.AudioSuffix, StringComparison.Ordinal);
    }

    // The element that stands for what the plan asks for, or null: it holds the same clip, and holds what a clip of that kind holds. The sound of another
    // piece does not stand for it.
    private static HtmlCompositionElements.TiedElement? FindMatch(
        List<HtmlCompositionElements.TiedElement> tied, HtmlPlannedElement item, HashSet<Element> matched)
    {
        foreach (HtmlCompositionElements.TiedElement candidate in tied)
        {
            if (!matched.Contains(candidate.Element) && !candidate.IsOfAnotherPiece && Fits(candidate, item))
            {
                return candidate;
            }
        }

        return null;
    }

    // Whether an element holds what the plan asks for of the clip: it is tied to the same clip, and holds what a clip of that kind holds.
    private static bool Fits(HtmlCompositionElements.TiedElement candidate, HtmlPlannedElement item)
    {
        if (candidate.ClipId != item.ClipId)
        {
            return false;
        }

        return item.Role switch
        {
            HtmlElementRole.Page => candidate.Content == HtmlElementContent.Page,
            HtmlElementRole.Audio => candidate.Content == HtmlElementContent.Sound,
            _ => item.Clip!.Kind switch
            {
                // Drawn is what a clip whose file is not local is given: the page draws it, as it does a video or an image of the kind.
                HtmlClipKind.Audio => candidate.Content is HtmlElementContent.Sound or HtmlElementContent.Drawn,
                HtmlClipKind.Video => candidate.Content is HtmlElementContent.Video or HtmlElementContent.Drawn,
                HtmlClipKind.Image => candidate.Content is HtmlElementContent.Image or HtmlElementContent.Drawn,
                _ => candidate.Content == HtmlElementContent.Drawn,
            },
        };
    }

    private bool UpdateElement(
        Placement placement,
        HtmlCompositionElements.TiedElement existing,
        HtmlPlannedElement item,
        HtmlCompositionPlan plan,
        DirtyKinds dirty,
        HashSet<string>? given,
        HashSet<string>? placed,
        bool apply = true)
    {
        Element element = existing.Element;
        bool changed = false;
        if (item.Role == HtmlElementRole.Page)
        {
            // The page element is the person's once it is made: it keeps the time they gave it, and goes on following the length
            // of the composition for as long as it has the length the composition last gave it.
            if (!item.LengthIsGuess && placement.PageLength is { } last && SameTime(element.Length.Value, last) && !SameTime(element.Length.Value, item.Length))
            {
                if (apply)
                {
                    element.Length.Value = item.Length;
                }

                changed = true;
            }

            return changed;
        }

        if (!dirty.HasFlag(DirtyKinds.Start) && !SameTime(element.Start.Value, item.Start))
        {
            if (apply)
            {
                element.Start.Value = item.Start;
            }

            changed = true;
        }

        // A length that nobody could tell (the clip says none, and its media cannot be measured here) is the default, and does not
        // take the place of the length that the element has.
        if (!dirty.HasFlag(DirtyKinds.Length) && !item.LengthIsGuess && !SameTime(element.Length.Value, item.Length))
        {
            if (apply)
            {
                element.Length.Value = item.Length;
            }

            changed = true;
        }

        if (!dirty.HasFlag(DirtyKinds.Media) && ChangedMedia(placement, element, item.Clip) is { } media)
        {
            if (apply)
            {
                changed |= UpdateMedia(element, item, media, plan, out bool another);
                if (another)
                {
                    given!.Add(item.ClipId);
                }
            }
            else
            {
                changed |= WouldUpdateMedia(element, item, media, plan, out _);
            }
        }

        // The page was asked about a picture that has another file (issue #5957). An element that has not taken that file keeps its place too.
        if (item.Layout is { } layout
            && existing.Tie is { IsEnabled.Value: false } tie
            && element.Objects.FirstOrDefault(obj => IsPictureOf(obj, item.Clip, plan)) is Drawable picture)
        {
            if (!apply)
            {
                changed |= layout.WouldReplaceOn(picture, tie);
            }
            else
            {
                // Its place belongs to what gave it the file, which can be an earlier reading that was no step of history: undo is not to take
                // back the one without the other.
                bool isLate = !given!.Contains(item.ClipId)
                    && placement.LaidOut.TryGetValue(item.ClipId, out LaidOutPicture before) && before is { Source: null, IsStep: false };
                using (isLate ? HistoryReplay.Enter() : null)
                {
                    changed |= layout.ReplaceOn(picture, tie);
                }

                placed!.Add(item.ClipId);
            }
        }

        return changed;
    }

    // Whether reading the file would change an element that is locked, if it were not locked. It asks what the reading of an unlocked
    // element asks, and leaves the element as it is.
    private bool WouldChangeLockedElement(
        Placement placement,
        HtmlCompositionElements.TiedElement existing,
        HtmlPlannedElement item,
        HtmlCompositionPlan plan,
        DirtyKinds pending,
        bool relayered,
        bool asked,
        Dictionary<string, JsonElement> newDefaults)
    {
        // The file asks for the layer when its track index or z-index changed, even where the arrangement would give the clip the same layer;
        // no trial run of the arrangement is made.
        if (relayered || UpdateElement(placement, existing, item, plan, pending, given: null, placed: null, apply: false))
        {
            return true;
        }

        if (VariablesWouldChange(placement, existing, plan.Variables, newDefaults))
        {
            return true;
        }

        // A picture that still waits to be laid out for another file has something of the file that it has not taken. The page asked about
        // one that it gave no place to, or gives a place to in the prepared plan, which UpdateElement has asked about.
        if (!asked && item is { Role: HtmlElementRole.Clip, Clip: not null }
            && placement.LaidOut.TryGetValue(item.ClipId, out LaidOutPicture waiting) && waiting.Waits
            && waiting.Source != item.Clip.Source)
        {
            return true;
        }

        // A page whose length is not remembered cannot tell a length the file changed from one that the person gave it.
        return item.Role == HtmlElementRole.Page
               && placement.PageLength is null
               && !item.LengthIsGuess
               && !SameTime(existing.Element.Length.Value, item.Length);
    }

    private static bool WouldUpdateMedia(
        Element element, HtmlPlannedElement item, HtmlClipInfo clip, HtmlCompositionPlan plan, out bool another)
        => UpdateMedia(element, item, clip, plan, out another, apply: false);

    /// <param name="another">Whether the picture of the element was given another file.</param>
    private static bool UpdateMedia(
        Element element, HtmlPlannedElement item, HtmlClipInfo clip, HtmlCompositionPlan plan, out bool another, bool apply = true)
    {
        bool changed = false;
        another = false;
        // The file that the clip names now, which an element that Beutl draws it with is given in place of the one it had. A source that
        // is not a local file is one that only the page could draw, and the element keeps the file it had.
        string? media = GetMediaPath(clip, plan);
        double start = HtmlMediaDefaults.Start(clip.MediaStart);
        double rate = HtmlMediaDefaults.Rate(clip.PlaybackRate);
        foreach (EngineObject obj in element.Objects)
        {
            switch (obj)
            {
                case SourceImage image:
                    another |= SetSource(image.Source, media, file => ImageSource.Open(file), apply);
                    break;
                case SourceVideo video when item.Role == HtmlElementRole.Clip:
                    another |= SetSource(video.Source, media, file => VideoSource.Open(file), apply);
                    changed |= SetMediaTiming(video.OffsetPosition, video.Speed, start, rate, apply);
                    break;
                case Sound sound:
                    if (sound is SourceSound source)
                    {
                        changed |= SetSource(source.Source, media, file => SoundSource.Open(file), apply);
                    }

                    changed |= SetMediaTiming(sound.OffsetPosition, sound.Speed, start, rate, apply);
                    // No data-volume is a volume of 1, for the sound of a video as for an audio clip.
                    changed |= SetIfDifferent(sound.Gain, (float)(HtmlMediaDefaults.Volume(clip.Volume) * 100), apply);
                    break;
            }
        }

        return changed || another;
    }

    private static string? GetMediaPath(HtmlClipInfo? clip, HtmlCompositionPlan plan)
        => clip?.Source is { } src ? HtmlCompositionPlanner.ResolveLocalPath(Path.GetDirectoryName(plan.Path) ?? string.Empty, src) : null;

    private static bool IsPictureOf(EngineObject obj, HtmlClipInfo? clip, HtmlCompositionPlan plan)
        => obj switch
        {
            SourceImage image => IsFile(image.Source.Value, GetMediaPath(clip, plan)),
            SourceVideo video => IsFile(video.Source.Value, GetMediaPath(clip, plan)),
            _ => false,
        };

    private static bool IsFile(MediaSource? source, string? path)
        => source is { HasUri: true } && HtmlCompositionElements.SamePath(source.Uri.LocalPath, path);

    // Gives the property the file that the clip names, when it is not the file the property has.
    private static bool SetSource<T>(IProperty<T?> property, string? media, Func<string, T> open, bool apply = true)
        where T : MediaSource
    {
        if (media is null || IsFile(property.Value, media))
        {
            return false;
        }

        if (apply)
        {
            property.Value = open(media);
        }

        return true;
    }

    // Both are set, whether or not the first was different.
    private static bool SetMediaTiming(IProperty<MediaTime> offset, IProperty<float> speed, double start, double rate, bool apply = true)
        => SetIfDifferent(offset, MediaTime.FromSeconds(start), apply) | SetIfDifferent(speed, (float)(rate * 100), apply);

    private static bool SetIfDifferent<T>(IProperty<T> property, T value, bool apply = true)
    {
        if (EqualityComparer<T>.Default.Equals(property.Value, value))
        {
            return false;
        }

        if (apply)
        {
            property.Value = value;
        }

        return true;
    }

    private static bool SameTime(MediaTime a, MediaTime b)
        => Math.Abs(a.Flicks - b.Flicks) <= (long)(Tolerance * MediaTime.FlicksPerSecond);

    // What the clip says of its media when that has changed, or null when it has not. The src is left out where it is the one the
    // element was given last, so that a file the person gave the element since stays: the file is not written to the HTML.
    private static HtmlClipInfo? ChangedMedia(Placement placement, Element element, HtmlClipInfo? clip)
    {
        if (clip is null || !RawChanged(placement, element, clip, layerOnly: false))
        {
            return null;
        }

        return TryGetPrevious(placement, element, clip, out ClipRaw previous) && previous.Source == clip.Source
            ? clip with { Source = null }
            : clip;
    }

    // What the element was last given of the clip; false when nothing says.
    private static bool TryGetPrevious(Placement placement, Element element, HtmlClipInfo clip, out ClipRaw previous)
    {
        if (placement.Deferred.TryGetValue(element.Id.Value, out DeferredEdit? skipped))
        {
            previous = skipped.Raw ?? default;
            return skipped.Raw is not null;
        }

        return placement.Raw.TryGetValue(clip.Id, out previous);
    }

    private static bool RawChanged(Placement placement, Element element, HtmlClipInfo clip, bool layerOnly)
    {
        if (!TryGetPrevious(placement, element, clip, out ClipRaw previous))
        {
            return true;
        }

        return layerOnly
            ? previous.TrackIndex != clip.TrackIndex || previous.ZIndex != clip.ZIndex
            : previous.Source != clip.Source || previous.MediaStart != clip.MediaStart
              || previous.PlaybackRate != clip.PlaybackRate || previous.Volume != clip.Volume;
    }

    private static ClipRaw ToRaw(HtmlPlannedElement item)
    {
        HtmlClipInfo clip = item.Clip!;
        return new ClipRaw(clip.TrackIndex, clip.ZIndex, clip.Source, clip.MediaStart, clip.PlaybackRate, clip.Volume,
            item.Start.Flicks, item.LengthIsGuess ? null : item.Length.Flicks);
    }

    // What the element was last given when UpdateElement has brought it to the file with the person's pending edit not written yet.
    private static ClipRaw RawAfterUpdate(HtmlPlannedElement item, ClipRaw previous, DirtyKinds dirty)
    {
        ClipRaw current = ToRaw(item);
        bool media = dirty.HasFlag(DirtyKinds.Media);
        return new ClipRaw(
            previous.TrackIndex,
            previous.ZIndex,
            media ? previous.Source : current.Source,
            media ? previous.MediaStart : current.MediaStart,
            media ? previous.PlaybackRate : current.PlaybackRate,
            media ? previous.Volume : current.Volume,
            dirty.HasFlag(DirtyKinds.Start) ? previous.Start : current.Start,
            dirty.HasFlag(DirtyKinds.Length) || item.LengthIsGuess ? previous.Length : current.Length);
    }

    private static void RememberRaw(Placement placement, HtmlCompositionPlan plan)
    {
        placement.Raw.Clear();
        foreach (HtmlPlannedElement item in plan.Elements.Where(item => item.Role == HtmlElementRole.Clip))
        {
            placement.Raw[item.ClipId] = ToRaw(item);
        }
    }

    // What the clips that were written have in the file now, so that reading it back leaves their elements where the person put them.
    // Only what the write has written is recorded: the file that a clip names is the file's to say, which the scene never writes, and
    // a change of it that the write did not carry (one of its variables, say) is left for reading to give the element (issue #5957).
    private static void UpdateRaw(Placement placement, HtmlCompositionPlan plan, IReadOnlyDictionary<string, DirtyKinds> written)
    {
        foreach ((string id, DirtyKinds kinds) in written)
        {
            if (plan.Elements.FirstOrDefault(item => item.ClipId == id && item.Role == HtmlElementRole.Clip) is { } item)
            {
                ClipRaw now = ToRaw(item);
                ClipRaw previous = placement.Raw.TryGetValue(id, out ClipRaw raw) ? raw : default;
                bool layer = kinds.HasFlag(DirtyKinds.Layer);
                bool media = kinds.HasFlag(DirtyKinds.Media);
                placement.Raw[id] = new ClipRaw(
                    layer ? now.TrackIndex : previous.TrackIndex,
                    layer ? now.ZIndex : previous.ZIndex,
                    previous.Source,
                    media ? now.MediaStart : previous.MediaStart,
                    media ? now.PlaybackRate : previous.PlaybackRate,
                    media ? now.Volume : previous.Volume,
                    kinds.HasFlag(DirtyKinds.Start) ? now.Start : previous.Start,
                    kinds.HasFlag(DirtyKinds.Length) ? now.Length : previous.Length);
            }
        }
    }

    // A clip that got another z-index with what a person has done, and was not moved, has its element where the timeline is to have it: reading
    // the file back is not to move it. A z-index that the file had been given and that a lock has held back is left for reading.
    private static void UpdateZIndexes(
        Placement placement,
        HtmlComposition before,
        HtmlComposition composition,
        IReadOnlyDictionary<string, DirtyKinds> written,
        List<HtmlCompositionElements.TiedElement> tied)
    {
        // A write can take away the clip of a sound that goes with its video again.
        foreach ((HtmlClipInfo previous, HtmlClipInfo clip) in before.Clips.Join(composition.Clips, c => c.Id, c => c.Id, ValueTuple.Create))
        {
            if (previous.ZIndex == clip.ZIndex || written.GetValueOrDefault(clip.Id).HasFlag(DirtyKinds.Layer))
            {
                continue;
            }

            ClipRaw Update(ClipRaw raw) => raw.ZIndex == previous.ZIndex ? raw with { ZIndex = clip.ZIndex } : raw;
            if (placement.Raw.TryGetValue(clip.Id, out ClipRaw last))
            {
                placement.Raw[clip.Id] = Update(last);
            }

            foreach (Guid id in tied.Where(t => t.ClipId == clip.Id).Select(t => t.Element.Id.Value))
            {
                if (placement.Deferred.TryGetValue(id, out DeferredEdit? deferred) && deferred.Raw is { } kept)
                {
                    placement.Deferred[id] = deferred with { Raw = Update(kept) };
                }
            }
        }
    }

    private static Dictionary<string, JsonElement> DefaultsOf(IReadOnlyList<HtmlVariableDeclaration> declarations)
    {
        var defaults = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (HtmlVariableDeclaration declaration in declarations)
        {
            if (declaration.Default is { } value)
            {
                defaults[declaration.Id] = value;
            }
        }

        return defaults;
    }

    // Each reading replaces the dictionary, even when empty. A deferred element keeps its original reference.
    private static readonly Dictionary<string, JsonElement> s_missingDefaults = new(StringComparer.Ordinal);

    private static bool AdoptsDefault(HtmlVariable variable, Dictionary<string, JsonElement> defaults, Dictionary<string, JsonElement> newDefaults)
        => defaults.TryGetValue(variable.Name.Value, out JsonElement previous)
           && newDefaults.TryGetValue(variable.Name.Value, out JsonElement now)
           && !JsonElement.DeepEquals(previous, now)
           && Matches(variable, previous);

    // Whether syncing the declarations to the element would change its variables, without changing them. Where nothing is remembered of
    // the file, the declared defaults are compared with the values the element has.
    private bool VariablesWouldChange(
        Placement placement,
        HtmlCompositionElements.TiedElement element,
        IReadOnlyList<HtmlVariableDeclaration> declarations,
        Dictionary<string, JsonElement> newDefaults,
        Dictionary<string, JsonElement>? previousDefaults = null)
    {
        Dictionary<string, JsonElement> defaults = previousDefaults
            ?? placement.Deferred.GetValueOrDefault(element.Element.Id.Value)?.Defaults
            ?? placement.Defaults;
        bool remembered = !ReferenceEquals(defaults, s_missingDefaults);
        bool changed = false;
        foreach (HtmlClip clip in element.Element.Objects.OfType<HtmlClip>().Where(c => c.IsEnabled.Value))
        {
            changed |= clip.WouldSyncVariables(
                declarations,
                removeUndeclared: true,
                variable => AdoptsDefault(variable, defaults, newDefaults));

            if (changed || remembered)
            {
                continue;
            }

            foreach (HtmlVariableDeclaration declaration in declarations)
            {
                if (declaration.Default is not { } declared
                    || clip.Variables.FirstOrDefault(variable =>
                        variable.Name.Value == declaration.Id && variable.GetType() == HtmlClip.VariableTypeFor(declaration)) is not { } current)
                {
                    continue;
                }

                if (!Matches(current, declared))
                {
                    changed = true;
                    break;
                }
            }
        }

        return changed;
    }

    // Returns the clips whose elements were given other variables or other values, as the changes name them.
    private List<string> SyncVariables(
        Placement placement,
        IReadOnlyList<HtmlVariableDeclaration> declarations,
        Dictionary<string, JsonElement> newDefaults,
        List<HtmlCompositionElements.TiedElement> tied)
    {
        var given = new List<string>();
        foreach (var item in tied.Where(t => t.Content is HtmlElementContent.Page or HtmlElementContent.Drawn))
        {
            bool changed = false;
            foreach (HtmlClip clip in item.Element.Objects.OfType<HtmlClip>().Where(c => c.IsEnabled.Value))
            {
                var defaults = placement.Deferred.GetValueOrDefault(item.Element.Id.Value)?.Defaults ?? placement.Defaults;
                // A variable whose value is still the default that the file had adopts the default it has now. Defaults are compared
                // as values: one that the scene remembers is not written as the file writes it.
                foreach (HtmlVariable variable in clip.Variables.ToArray())
                {
                    if (AdoptsDefault(variable, defaults, newDefaults))
                    {
                        clip.Variables.Remove(variable);
                        changed = true;
                    }
                }

                changed |= clip.SyncVariables(declarations, removeUndeclared: true);
            }

            if (changed)
            {
                given.Add(NameOf(placement.Path, item.ClipId));
            }
        }

        // Deferred elements retain their previous dictionary until they accept the file.
        placement.Defaults = newDefaults;
        return given;
    }

    private static bool Matches(HtmlVariable variable, JsonElement declared)
    {
        // Colors are compared as colors: #f00, #ff0000 and red are one color, and the file may write the default in any of them.
        if (variable is HtmlColorVariable { Value: var color } && IsPlain(color))
        {
            return declared.ValueKind == JsonValueKind.String
                && HtmlColorVariable.TryParseCss(declared.GetString(), out Color parsed)
                && parsed == color.Value;
        }

        if (!TryGetJson(variable, out JsonElement value))
        {
            return false;
        }

        return variable switch
        {
            HtmlNumberVariable => declared.ValueKind == JsonValueKind.Number && declared.TryGetDouble(out double d) && Math.Abs(d - value.GetDouble()) < 1e-6,
            HtmlBooleanVariable => declared.ValueKind is JsonValueKind.True or JsonValueKind.False && declared.GetBoolean() == value.GetBoolean(),
            _ => declared.ValueKind == JsonValueKind.String ? declared.GetString() == value.GetString() : declared.GetRawText() == value.GetString(),
        };
    }
}
