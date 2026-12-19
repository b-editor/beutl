using System.Collections.Immutable;
using System.Text.Json;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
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
            _host.InvokeEdit(() =>
            {
                foreach (string path in paths)
                {
                    if (!_disposed)
                    {
                        Reconcile(path);
                    }
                }
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogError(ex, "Reading the compositions of scene {Scene} again failed.", _scene.Id.Value);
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
        return ReconcileCore(full, force: false, historyName: "Reload HTML composition");
    }

    /// <summary>Reads every composition of the scene again, as <see cref="Reconcile"/> does one.</summary>
    public IReadOnlyList<HtmlCompositionChanges> ReconcileAll(bool force = false)
    {
        ThrowIfDisposed();
        var all = new List<HtmlCompositionChanges>();
        foreach (string path in Paths)
        {
            all.Add(ReconcileCore(path, force, historyName: "Reload HTML composition"));
        }

        return all;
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
        if (!TryReadText(placement, out string text))
        {
            return HtmlCompositionChanges.None(path);
        }

        if (!force && string.Equals(placement.LastText, text, StringComparison.Ordinal))
        {
            return HtmlCompositionChanges.None(path);
        }

        return ReconcileText(placement, text, historyName);
    }

    private HtmlCompositionChanges ReconcileText(Placement placement, string text, string? historyName)
    {
        // The first time a file is read is not a change of it: the elements are what the person has just added or opened, and are
        // brought to the file as they stand, with no step of history.
        if (placement.LastText is null)
        {
            historyName = null;
        }

        HtmlCompositionChanges changes = HtmlCompositionChanges.None(placement.Path);
        void Apply() => changes = ApplyText(placement, text);
        if (historyName is null)
        {
            // What follows from the file, and from what the person did to it, is not a step of its own: undoing what they did
            // brings it back.
            using (HistoryReplay.Enter())
            {
                Apply();
            }
        }
        else
        {
            _host.Edit(Apply, historyName);
        }

        placement.LastText = text;
        if (!changes.IsEmpty || changes.LostAdditions.Count > 0)
        {
            lock (_gate)
            {
                _keptChanges.Add(changes);
                if (_keptChanges.Count > MaxKeptChanges)
                {
                    _keptChanges.RemoveAt(0);
                }
            }
        }

        if (changes.LostAdditions.Count > 0)
        {
            _host.Report(new HtmlCompositionReport(placement.Path, HtmlCompositionReportKind.ClipsRemoved, changes.LostAdditions));
        }

        return changes;
    }

    /// <summary>
    /// Reads each composition of the scene whose file has changed and asks the browser where it puts the images and the videos that the
    /// file has gained, so that reading it into the scene need not wait for the browser. It does not change the scene, and may be
    /// called from any thread; reading the file again does it for itself when it was not.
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
        }

        try
        {
            if (!TryReadText(placement, out string text) || string.Equals(placement.LastText, text, StringComparison.Ordinal))
            {
                return;
            }

            HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(path, text, GetMediaLength);
            if (!plan.Elements.Any(item => IsNewMedia(item, known)))
            {
                return;
            }

            HtmlCompositionPlan laid = HtmlMediaLayouts.Apply(plan, services, include: item => IsNewMedia(item, known));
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

    private static bool IsNewMedia(HtmlPlannedElement item, HashSet<string> known)
        => item.Role == HtmlElementRole.Clip && item.Clip is { Kind: HtmlClipKind.Image or HtmlClipKind.Video } && !known.Contains(item.ClipId);

    private HtmlCompositionChanges ApplyText(Placement placement, string text)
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

        HtmlCompositionPlan plan = prepared ?? HtmlCompositionPlanner.Plan(path, text, GetMediaLength);
        List<HtmlCompositionElements.TiedElement> tied = HtmlCompositionElements.Find(_scene, path);
        var added = new List<string>();
        var removed = new List<string>();
        var updated = new List<string>();
        var lost = new List<HtmlRemovedClip>();

        Interlocked.Increment(ref _suppressed);
        try
        {
            var matched = new HashSet<Element>(ReferenceEqualityComparer.Instance);
            int pageLayer = tied.FirstOrDefault(t => t.Content == HtmlElementContent.Page)?.Element.ZIndex.Value ?? 0;
            Dictionary<string, DirtyKinds> dirty;
            lock (_gate)
            {
                dirty = new Dictionary<string, DirtyKinds>(placement.Dirty, StringComparer.Ordinal);
            }

            // The picture of each video, so that the sound that comes with it is put in a group with it, as the importer does.
            var pictures = new Dictionary<string, Element>(StringComparer.Ordinal);
            foreach (HtmlPlannedElement item in plan.Elements)
            {
                HtmlCompositionElements.TiedElement? existing = FindMatch(tied, item, matched);
                if (existing is null)
                {
                    Element created = HtmlCompositionElements.Create(plan, item);
                    created.ZIndex.Value += pageLayer;
                    if (_host.GetElementUri(created) is { } uri)
                    {
                        created.Uri = uri;
                    }

                    _scene.AddChild(created, ElementOverlapHandling.Allow, _host.AutoAdjustDuration);
                    added.Add(item.Role == HtmlElementRole.Page ? Path.GetFileNameWithoutExtension(path) : item.ClipId);
                    if (item.Clip is { Kind: HtmlClipKind.Video })
                    {
                        if (item.Role == HtmlElementRole.Clip)
                        {
                            pictures[item.ClipId] = created;
                        }
                        else if (item.Role == HtmlElementRole.Audio && pictures.TryGetValue(item.ClipId, out Element? picture))
                        {
                            _scene.Groups.Add(ImmutableHashSet.Create(picture.Id.Value, created.Id.Value));
                        }
                    }

                    continue;
                }

                matched.Add(existing.Element);
                if (item.Clip is { Kind: HtmlClipKind.Video } && item.Role == HtmlElementRole.Clip)
                {
                    pictures[item.ClipId] = existing.Element;
                }

                if (UpdateElement(placement, existing, item, plan, pageLayer, dirty.GetValueOrDefault(item.ClipId)))
                {
                    updated.Add(item.Role == HtmlElementRole.Page ? Path.GetFileNameWithoutExtension(path) : item.ClipId);
                }
            }

            placement.PageLength = plan.Elements[0].Length;

            foreach (HtmlCompositionElements.TiedElement gone in tied.Where(t => !matched.Contains(t.Element)))
            {
                string[] additions = DescribeAdditions(gone.Element);
                if (additions.Length > 0)
                {
                    lost.Add(new HtmlRemovedClip(gone.ClipId, gone.Element.Name.Value, additions));
                }

                _scene.RemoveElementsFromGroups([gone.Element.Id.Value]);
                _scene.RemoveChild(gone.Element);
                removed.Add(gone.ClipId.Length == 0 ? Path.GetFileNameWithoutExtension(path) : gone.ClipId);
            }

            SyncVariables(placement, plan.Variables, HtmlCompositionElements.Find(_scene, path));
            RememberRaw(placement, plan);
            lock (_gate)
            {
                placement.KnownClipIds = [.. plan.Elements.Select(item => item.ClipId)];
            }
        }
        finally
        {
            Interlocked.Decrement(ref _suppressed);
        }

        if (added.Count > 0 && plan.LayoutNotes is { Count: > 0 } layoutNotes)
        {
            _host.Report(new HtmlCompositionReport(path, HtmlCompositionReportKind.MediaLayout, [], string.Join(" ", layoutNotes)));
        }

        return new HtmlCompositionChanges(path, added, removed, updated, lost, plan.Notes);
    }

    // The element that stands for what the plan asks for, or null: it holds the same clip, and holds what a clip of that kind holds.
    private static HtmlCompositionElements.TiedElement? FindMatch(
        List<HtmlCompositionElements.TiedElement> tied, HtmlPlannedElement item, HashSet<Element> matched)
    {
        foreach (HtmlCompositionElements.TiedElement candidate in tied)
        {
            if (matched.Contains(candidate.Element) || candidate.ClipId != item.ClipId)
            {
                continue;
            }

            bool fits = item.Role switch
            {
                HtmlElementRole.Page => candidate.Content == HtmlElementContent.Page,
                HtmlElementRole.Audio => candidate.Content == HtmlElementContent.Sound,
                _ => item.Clip!.Kind switch
                {
                    HtmlClipKind.Audio => candidate.Content == HtmlElementContent.Sound,
                    HtmlClipKind.Video => candidate.Content is HtmlElementContent.Video or HtmlElementContent.Drawn,
                    HtmlClipKind.Image => candidate.Content is HtmlElementContent.Image or HtmlElementContent.Drawn,
                    _ => candidate.Content == HtmlElementContent.Drawn,
                },
            };
            if (fits)
            {
                return candidate;
            }
        }

        return null;
    }

    private bool UpdateElement(
        Placement placement,
        HtmlCompositionElements.TiedElement existing,
        HtmlPlannedElement item,
        HtmlCompositionPlan plan,
        int pageLayer,
        DirtyKinds dirty)
    {
        Element element = existing.Element;
        bool changed = false;
        if (item.Role == HtmlElementRole.Page)
        {
            // The page element is the person's once it is made: it keeps the time they gave it, and goes on following the length
            // of the composition for as long as it has the length the composition last gave it.
            if (placement.PageLength is { } last && SameTime(element.Length.Value, last) && !SameTime(element.Length.Value, item.Length))
            {
                element.Length.Value = item.Length;
                changed = true;
            }

            return changed;
        }

        if (!dirty.HasFlag(DirtyKinds.Timing))
        {
            if (!SameTime(element.Start.Value, item.Start))
            {
                element.Start.Value = item.Start;
                changed = true;
            }

            // A length that nobody could tell (the clip says none, and its media cannot be measured here) is the default, and does not
            // take the place of the length that the element has.
            if (!item.LengthIsGuess && !SameTime(element.Length.Value, item.Length))
            {
                element.Length.Value = item.Length;
                changed = true;
            }
        }

        // A layer is read from the file when what the file says of it has changed, and not because of what the other clips have made of it.
        if (!dirty.HasFlag(DirtyKinds.Layer) && item.Clip is { } clip && RawChanged(placement, clip, layerOnly: true))
        {
            int layer = pageLayer + item.Layer;
            if (element.ZIndex.Value != layer)
            {
                element.ZIndex.Value = layer;
                changed = true;
            }
        }

        if (!dirty.HasFlag(DirtyKinds.Media) && item.Clip is { } media && RawChanged(placement, media, layerOnly: false))
        {
            changed |= UpdateMedia(element, item, media, plan);
        }

        return changed;
    }

    private static bool UpdateMedia(Element element, HtmlPlannedElement item, HtmlClipInfo clip, HtmlCompositionPlan plan)
    {
        bool changed = false;
        // The file that the clip names now, which an element that Beutl draws it with is given in place of the one it had. A source that
        // is not a local file is one that only the page could draw, and the element keeps the file it had.
        string? media = clip.Source is { } src
            ? HtmlCompositionPlanner.ResolveLocalPath(Path.GetDirectoryName(plan.Path) ?? string.Empty, src)
            : null;
        foreach (EngineObject obj in element.Objects)
        {
            switch (obj)
            {
                case SourceImage image:
                    changed |= SetSource(image.Source, media, file => ImageSource.Open(file));
                    break;
                case SourceVideo video when item.Role == HtmlElementRole.Clip:
                    changed |= SetSource(video.Source, media, file => VideoSource.Open(file));
                    changed |= SetIfDifferent(video.OffsetPosition, MediaTime.FromSeconds(clip.MediaStart ?? 0));
                    changed |= SetIfDifferent(video.Speed, (float)((clip.PlaybackRate is > 0 ? clip.PlaybackRate.Value : 1) * 100));
                    break;
                case Sound sound:
                    if (sound is SourceSound source)
                    {
                        changed |= SetSource(source.Source, media, file => SoundSource.Open(file));
                    }

                    changed |= SetIfDifferent(sound.OffsetPosition, MediaTime.FromSeconds(clip.MediaStart ?? 0));
                    changed |= SetIfDifferent(sound.Speed, (float)((clip.PlaybackRate is > 0 ? clip.PlaybackRate.Value : 1) * 100));
                    // No data-volume is a volume of 1, for the sound of a video as for an audio clip.
                    changed |= SetIfDifferent(sound.Gain, (float)((clip.Volume ?? 1) * 100));
                    break;
            }
        }

        return changed;
    }

    // Gives the property the file that the clip names, when it is not the file the property has.
    private static bool SetSource<T>(IProperty<T?> property, string? media, Func<string, T> open)
        where T : MediaSource
    {
        if (media is null
            || (property.Value is { HasUri: true } current && HtmlCompositionElements.SamePath(current.Uri.LocalPath, media)))
        {
            return false;
        }

        property.Value = open(media);
        return true;
    }

    private static bool SetIfDifferent<T>(IProperty<T> property, T value)
    {
        if (EqualityComparer<T>.Default.Equals(property.Value, value))
        {
            return false;
        }

        property.Value = value;
        return true;
    }

    private static bool SameTime(MediaTime a, MediaTime b)
        => Math.Abs(a.Flicks - b.Flicks) <= (long)(Tolerance * MediaTime.FlicksPerSecond);

    private bool RawChanged(Placement placement, HtmlClipInfo clip, bool layerOnly)
    {
        if (!placement.Raw.TryGetValue(clip.Id, out ClipRaw previous))
        {
            return true;
        }

        ClipRaw now = ToRaw(clip);
        return layerOnly
            ? previous.TrackIndex != now.TrackIndex || previous.ZIndex != now.ZIndex
            : previous.Source != now.Source || previous.MediaStart != now.MediaStart
              || previous.PlaybackRate != now.PlaybackRate || previous.Volume != now.Volume;
    }

    private static ClipRaw ToRaw(HtmlClipInfo clip)
        => new(clip.TrackIndex, clip.ZIndex, clip.Source, clip.MediaStart, clip.PlaybackRate, clip.Volume);

    private static void RememberRaw(Placement placement, HtmlCompositionPlan plan)
    {
        placement.Raw.Clear();
        foreach (HtmlClipInfo clip in plan.Composition.Clips)
        {
            placement.Raw[clip.Id] = ToRaw(clip);
        }
    }

    private static void UpdateRaw(Placement placement, HtmlComposition composition, IEnumerable<string> ids)
    {
        foreach (string id in ids)
        {
            if (composition.Clips.FirstOrDefault(c => c.Id == id) is { } clip)
            {
                placement.Raw[id] = ToRaw(clip);
            }
        }
    }

    private void SyncVariables(
        Placement placement, IReadOnlyList<HtmlVariableDeclaration> declarations, List<HtmlCompositionElements.TiedElement> tied)
    {
        var newDefaults = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (HtmlVariableDeclaration declaration in declarations)
        {
            if (declaration.Default is { } value)
            {
                newDefaults[declaration.Id] = value;
            }
        }

        foreach (HtmlClip clip in tied
                     .Where(t => t.Content is HtmlElementContent.Page or HtmlElementContent.Drawn)
                     .SelectMany(t => t.Element.Objects.OfType<HtmlClip>())
                     .Where(c => c.IsEnabled.Value))
        {
            // A variable whose value is still the default that the file had adopts the default it has now.
            foreach (HtmlVariable variable in clip.Variables.ToArray())
            {
                if (placement.Defaults.TryGetValue(variable.Name.Value, out JsonElement previous)
                    && newDefaults.TryGetValue(variable.Name.Value, out JsonElement now)
                    && !JsonEquals(previous, now)
                    && Matches(variable, previous))
                {
                    clip.Variables.Remove(variable);
                }
            }

            clip.SyncVariables(declarations, removeUndeclared: true);
        }

        placement.Defaults.Clear();
        foreach ((string id, JsonElement value) in newDefaults)
        {
            placement.Defaults[id] = value;
        }
    }

    private static bool JsonEquals(JsonElement a, JsonElement b) => a.GetRawText() == b.GetRawText();

    private static bool Matches(HtmlVariable variable, JsonElement declared)
    {
        if (!TryGetJson(variable, out JsonElement value))
        {
            return false;
        }

        return variable switch
        {
            HtmlNumberVariable => declared.ValueKind == JsonValueKind.Number && declared.TryGetDouble(out double d) && Math.Abs(d - value.GetDouble()) < 1e-6,
            HtmlBooleanVariable => declared.ValueKind is JsonValueKind.True or JsonValueKind.False && declared.GetBoolean() == value.GetBoolean(),
            HtmlColorVariable => declared.ValueKind == JsonValueKind.String && string.Equals(declared.GetString(), value.GetString(), StringComparison.OrdinalIgnoreCase),
            _ => declared.ValueKind == JsonValueKind.String ? declared.GetString() == value.GetString() : declared.GetRawText() == value.GetString(),
        };
    }
}
