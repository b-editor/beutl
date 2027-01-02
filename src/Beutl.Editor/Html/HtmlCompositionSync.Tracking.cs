using System.Collections.Specialized;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Html;

// Following the elements of the scene, and the placements of the compositions they belong to.
internal sealed partial class HtmlCompositionSync
{
    private void OnChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            FollowChildren(e);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // What an element holds can be anything a file says; it must never break an edit of the scene.
            s_logger.LogError(ex, "Following the elements of scene {Scene} failed.", _scene.Id.Value);
        }
    }

    private void FollowChildren(NotifyCollectionChangedEventArgs e)
    {
        var left = new HashSet<string>(PathComparer);
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (Element element in _watched.Keys.ToArray())
            {
                if (_tiedPaths.TryGetValue(element, out string? path))
                {
                    left.Add(path);
                }

                Untrack(element);
            }

            foreach (Element element in _scene.Children.ToArray())
            {
                Track(element);
            }

            RetireUnused(left);
            return;
        }

        if (e.OldItems is not null)
        {
            foreach (Element element in e.OldItems.OfType<Element>())
            {
                if (_tiedPaths.TryGetValue(element, out string? path))
                {
                    left.Add(path);
                }

                Untrack(element);
            }
        }

        if (e.NewItems is not null)
        {
            foreach (Element element in e.NewItems.OfType<Element>())
            {
                Track(element);
            }
        }

        RetireUnused(left);
    }

    // A composition that has no element left in the scene (they were deleted, or adding it was undone) is not followed any longer: its file
    // is not watched, and a change of it does not add the composition to the scene again.
    private void RetireUnused(HashSet<string> paths)
    {
        foreach (string path in paths)
        {
            if (_tieCounts.GetValueOrDefault(path) > 0)
            {
                continue;
            }

            Placement? retired;
            lock (_gate)
            {
                _placements.Remove(path, out retired);
                _reloadPaths.Remove(path);
                // Keep the parts for a paste and the full state for undo and redo, outside the saved scene.
                JsonNode? reading = _scene.SourceParts.ReadingOf(path);
                if (_scene.SourceParts.Remove(path) is { } parts && retired is not null)
                {
                    _retired.Add(new RetiredComposition(retired, parts, reading));
                }
            }

            retired?.Watcher?.Dispose();
        }
    }

    private void Track(Element element)
    {
        if (_watched.ContainsKey(element))
        {
            return;
        }

        var subscriptions = new List<IDisposable>();
        _watched[element] = subscriptions;

        // What an element holds can change after it is in the scene, and it may come to hold the clip that ties it to a file.
        void OnObjects(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (!_disposed)
            {
                Untrack(element);
                Track(element);
            }
        }

        element.Objects.CollectionChanged += OnObjects;
        subscriptions.Add(new Unsubscribe(() => element.Objects.CollectionChanged -= OnObjects));

        if (HtmlCompositionElements.FindTie(element) is not { } tie || HtmlCompositionElements.GetPath(tie) is not { } path)
        {
            return;
        }

        Placement placement = EnsurePlacement(path, element);
        placement.TiedElementIds.Add(element.Id.Value);
        _tiedPaths[element] = path;
        _tieCounts[path] = _tieCounts.GetValueOrDefault(path) + 1;
        // Until the file is read, the elements of the scene are all that says which of its parts the scene has had.
        if (placement.LastText is null)
        {
            _scene.SourceParts.Add(path, PartOf(tie.ClipId.Value!, HtmlCompositionElements.GetContent(element, tie) == HtmlElementContent.Sound));
        }

        NoteChangedElements(path, element, isGone: false);

        void Start(object? sender, EventArgs e) => Mark(element, DirtyKinds.Start);
        void Length(object? sender, EventArgs e) => Mark(element, DirtyKinds.Length);
        void Layer(object? sender, EventArgs e) => Mark(element, DirtyKinds.Layer);
        void Media(object? sender, EventArgs e) => Mark(element, DirtyKinds.Media | DirtyKinds.Part);
        void Volume(object? sender, EventArgs e) => Mark(element, DirtyKinds.Media);
        Subscribe(subscriptions, element.Start, Start);
        Subscribe(subscriptions, element.Length, Length);
        Subscribe(subscriptions, element.ZIndex, Layer);
        foreach (EngineObject obj in element.Objects)
        {
            switch (obj)
            {
                case SourceVideo video:
                    Subscribe(subscriptions, video.OffsetPosition, Media);
                    Subscribe(subscriptions, video.Speed, Media);
                    break;
                case Sound sound:
                    Subscribe(subscriptions, sound.OffsetPosition, Media);
                    Subscribe(subscriptions, sound.Speed, Media);
                    Subscribe(subscriptions, sound.Gain, Volume);
                    break;
                case HtmlClip clip when clip.IsEnabled.Value:
                    TrackVariables(element, clip, placement, subscriptions);
                    break;
            }
        }
    }

    private static void Subscribe<T>(List<IDisposable> subscriptions, IProperty<T> property, EventHandler handler)
    {
        void OnChanged(object? sender, PropertyValueChangedEventArgs<T> e) => handler(sender, EventArgs.Empty);
        property.ValueChanged += OnChanged;
        subscriptions.Add(new Unsubscribe(() => property.ValueChanged -= OnChanged));
    }

    private void TrackVariables(Element element, HtmlClip clip, Placement placement, List<IDisposable> subscriptions)
    {
        void Watch(HtmlVariable variable)
        {
            void Changed(object? sender, EventArgs e) => MarkVariable(placement, variable, element);
            switch (variable)
            {
                case HtmlTextVariable text:
                    Subscribe(subscriptions, text.Value, Changed);
                    break;
                case HtmlNumberVariable number:
                    Subscribe(subscriptions, number.Value, Changed);
                    break;
                case HtmlColorVariable color:
                    Subscribe(subscriptions, color.Value, Changed);
                    break;
                case HtmlBooleanVariable boolean:
                    Subscribe(subscriptions, boolean.Value, Changed);
                    break;
            }
        }

        foreach (HtmlVariable variable in clip.Variables)
        {
            Watch(variable);
        }

        void OnVariables(object? sender, NotifyCollectionChangedEventArgs e)
        {
            HtmlVariable[] added = [.. e.NewItems?.OfType<HtmlVariable>() ?? []];
            foreach (HtmlVariable variable in added)
            {
                Watch(variable);
            }

            if (HistoryReplay.IsReplaying)
            {
                MarkSwapped(placement, element, [.. e.OldItems?.OfType<HtmlVariable>() ?? []], added);
            }
        }

        clip.Variables.CollectionChanged += OnVariables;
        subscriptions.Add(new Unsubscribe(() => clip.Variables.CollectionChanged -= OnVariables));
    }

    private void Untrack(Element element)
    {
        if (_tiedPaths.Remove(element, out string? path))
        {
            NoteChangedElements(path, element, isGone: true);
            int count = _tieCounts.GetValueOrDefault(path) - 1;
            if (count > 0)
            {
                _tieCounts[path] = count;
            }
            else
            {
                _tieCounts.Remove(path);
            }
        }

        if (_watched.Remove(element, out List<IDisposable>? subscriptions))
        {
            foreach (IDisposable subscription in subscriptions)
            {
                subscription.Dispose();
            }
        }
    }

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        private Action? _action = action;

        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }

    // ---------------------------------------------------------------- placements

    [Flags]
    private enum DirtyKinds
    {
        None = 0,

        /// <summary>The start of the element was changed.</summary>
        Start = 1,
        Layer = 2,
        Media = 4,

        /// <summary>The length of the element was changed.</summary>
        Length = 8,

        /// <summary>With <see cref="Media"/>: which part of the media it plays, and how fast, and not only its volume.</summary>
        Part = 16,

        /// <summary>Either of the two: what a person moved or trimmed and the file has not been told yet.</summary>
        Timing = Start | Length,
    }

    private sealed record DeferredEdit(ClipRaw? Raw, Dictionary<string, JsonElement> Defaults);

    private sealed class Placement(string path)
    {
        public string Path { get; } = path;

        /// <summary>What the file held when it was last read or written.</summary>
        public string? LastText { get; set; }

        /// <summary>Another one each time somebody else has changed the file, for undo to know the text that it may replace.</summary>
        public object Version { get; set; } = new();

        /// <summary>The text that undo or redo gives the file, until it is written.</summary>
        public string? Replacement { get; set; }

        /// <summary>Whether undo or redo has found a text that it may not replace, until that is said.</summary>
        public bool IsTextKept { get; set; }

        /// <summary>Whether the file was given another text, which was not read yet.</summary>
        public bool HasReplacedText { get; set; }

        /// <summary>What the file held when others were last told of it, while the scene has only copies of its clips.</summary>
        public string? ShownText { get; set; }

        // A blocked addition has no element yet, so it can require a retry even when Deferred is empty.
        public bool HasSkippedEdits { get; set; }

        /// <summary>Whether the file is read whatever it holds, for elements that were put back to what the files of the scene hold.</summary>
        public bool ReadAnyway { get; set; }

        // The last values applied to each locked element. A video and its sound can be locked independently.
        public Dictionary<Guid, DeferredEdit> Deferred { get; set; } = [];

        public Encoding Encoding { get; set; } = new UTF8Encoding(false);

        public FileSystemWatcher? Watcher { get; set; }

        /// <summary>What was changed since the file was written, and how, by the clip and the element that was changed.</summary>
        public Dictionary<DirtyKey, DirtyKinds> Dirty { get; } = new();

        /// <summary>Whether elements have come or gone since the file was written, so that a clip can have another one now.</summary>
        public bool HasChangedElements { get; set; }

        /// <summary>The elements that undo has taken out of the scene since the file was written, and that have not come back, by id.</summary>
        public HashSet<Guid> Undone { get; } = [];

        /// <summary>
        /// The sound that had been put away from the picture of a video when that was deleted, with that picture, by the id of the clip. Undo brings the picture
        /// back without it.
        /// </summary>
        public Dictionary<string, (Guid Sound, Guid Picture)> PutAway { get; } = new(StringComparer.Ordinal);

        /// <summary>Where a cut has ended a clip, and where the clip ended before it, by the id of the clip. Undo takes the cut back.</summary>
        public HashSet<(string ClipId, MediaTime Cut, MediaTime End)> Cuts { get; } = [];

        /// <summary>The ones that undo has taken back, which are forgotten once the file is written.</summary>
        public HashSet<(string ClipId, MediaTime Cut, MediaTime End)> UndoneCuts { get; } = [];

        /// <summary>The variables whose values were changed since the file was written, in the order they were changed.</summary>
        public List<DirtyVariable> DirtyVariables { get; } = [];

        /// <summary>The layer, media and resolved timeline times of each clip at the last reading.</summary>
        public Dictionary<string, ClipRaw> Raw { get; } = new(StringComparer.Ordinal);

        /// <summary>What each variable's default was when the file was last read, as JSON.</summary>
        public Dictionary<string, JsonElement> Defaults { get; set; } = s_missingDefaults;

        /// <summary>How long the page element was made to last when the file was last read; null before it was.</summary>
        public MediaTime? PageLength { get; set; }

        /// <summary>The layer that the lanes were counted from when the file was last read; null before it was.</summary>
        public int? PageLayer { get; set; }

        /// <summary>What was read of the file first, for elements that are put back to a scene file that remembers no reading.</summary>
        public JsonNode? FirstReading { get; set; }

        /// <summary>The clips that the elements of the scene stand for as the file was last read, which are not new when it changes.</summary>
        public HashSet<string> KnownClipIds { get; set; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The file that the picture of each clip was laid out for, for the pictures that Beutl draws, by the id of the clip.
        /// </summary>
        public Dictionary<string, LaidOutPicture> LaidOut { get; set; } = new(StringComparer.Ordinal);

        /// <summary>Whether a picture was given another file since, and the page is to be asked about it.</summary>
        public bool AwaitsLayout { get; set; }

        /// <summary>The copies of the element of a clip that were said not to follow the file, by the id of the element.</summary>
        public HashSet<Guid> ReportedCopies { get; } = [];

        /// <summary>IDs tied to this placement, used when no reading identifies the element during replay.</summary>
        public HashSet<Guid> TiedElementIds { get; } = [];

        /// <summary>The elements that followed the file when it was last read, by id.</summary>
        public HashSet<Guid> Followed { get; set; } = [];

        /// <summary>
        /// The plan of the text of the file, with the images and videos that are new or have another file laid out, made before the scene is
        /// changed.
        /// </summary>
        public (string Text, HtmlCompositionPlan Plan)? Prepared { get; set; }

        /// <summary>Whether the watcher said it lost its folder or its events, which is a reason to start another.</summary>
        public volatile bool WatcherFailed;

        public bool ReportedUnreadable { get; set; }

        /// <summary>The sounds of videos that Beutl gave clips of their own in the file.</summary>
        public IReadOnlyList<SoundSetApart> SoundsApart { get; set; } = [];

        /// <summary>What each edit has changed besides its step of the history, the latest at the end, for undo.</summary>
        public List<FollowUp> FollowUps { get; } = [];

        /// <summary>What undo has taken back of it, for redo.</summary>
        public List<FollowUp> UndoneFollowUps { get; } = [];

        /// <summary>Whether what was changed since the file was written comes from undo, or from redo; null where it comes from an edit.</summary>
        public bool? IsUndo { get; private set; }

        public void NoteReplay() => IsUndo = HistoryReplay.IsReplaying ? HistoryReplay.IsUndoing : null;
    }

    /// <summary>A composition that has no element left, with what the scene remembered of it.</summary>
    private sealed record RetiredComposition(Placement Placement, IReadOnlyCollection<string> Parts, JsonNode? Reading);

    /// <summary>
    /// The element that was changed and the clip it stands for. What was done to a copy of an element is the copy's own, and is not the
    /// clip's, which is for the write and the read to tell when they look at the scene.
    /// </summary>
    private readonly record struct DirtyKey(string ClipId, Element Owner);

    /// <summary>A variable that was changed, and the element that holds it, which tells whether it is one that follows the file.</summary>
    private sealed class DirtyVariable(HtmlVariable variable, Element owner)
    {
        public HtmlVariable Variable { get; } = variable;

        public Element Owner { get; } = owner;
    }

    /// <summary>
    /// The file that a picture was laid out for, or null when it was given another one since, with whether that was a step of history.
    /// </summary>
    private readonly record struct LaidOutPicture(string? Source, bool IsStep = false, bool Waits = false);

    private readonly record struct ClipRaw(
        int? TrackIndex, int? ZIndex, string? Source, double? MediaStart, double? PlaybackRate, double? Volume, long? Start, long? Length);

    // The composition that an element which comes back was of. The same file can have been added anew since that one went.
    private RetiredComposition? FindRetired(string path, Element element)
    {
        RetiredComposition[] retired = [.. _retired.Where(r => PathComparer.Equals(r.Placement.Path, path))];
        // An unread reload can reuse the IDs of elements that already followed the file.
        return retired.LastOrDefault(r => r.Placement.Followed.Contains(element.Id.Value))
            ?? retired.LastOrDefault(r => r.Placement.TiedElementIds.Contains(element.Id.Value))
            ?? retired.LastOrDefault();
    }

    private Placement EnsurePlacement(string path, Element element)
    {
        lock (_gate)
        {
            if (_placements.TryGetValue(path, out Placement? existing))
            {
                return existing;
            }

            var placement = new Placement(path);
            // Undo and redo also restore the reading and any edits waiting to be written.
            if (HistoryReplay.IsReplaying && FindRetired(path, element) is { } retired)
            {
                _retired.Remove(retired);
                placement = retired.Placement;
                _scene.SourceParts.Set(path, retired.Parts);
                _scene.SourceParts.Remember(path, retired.Reading);
                ScheduleFlushUnderGate();
            }
            else
            {
                // A paste needs only the parts to distinguish deleted elements from new clips in the file.
                // During a reload the scene file supplies its own parts.
                if (Volatile.Read(ref _suppressed) == 0 && _retired.LastOrDefault(r => PathComparer.Equals(r.Placement.Path, path)) is { } latest)
                {
                    _scene.SourceParts.Set(path, latest.Parts);
                }

                if (_places.TryGetValue(path, out Dictionary<string, ClipPlace>? places))
                {
                    // The pasted elements may be on different layers.
                    _places[path] = places.ToDictionary(place => place.Key, place => place.Value with { Lane = null }, StringComparer.Ordinal);
                }
            }

            if (_disposed)
            {
                return placement;
            }

            _placements[path] = placement;

            // What the scene remembers of the last reading is what the first one compares with.
            TakeReading(placement);

            if (Watches)
            {
                placement.Watcher = TryWatch(path);
            }

            if (_following)
            {
                // A composition that is added to the scene is read once, so that its elements and the file know each other.
                ScheduleReloadUnderGate(path);
            }

            return placement;
        }
    }

    // A watcher that failed, or that could not be made while its folder was away, is made again.
    private void Rewatch(Placement placement)
    {
        if (!Watches || _disposed)
        {
            return;
        }

        FileSystemWatcher? previous;
        lock (_gate)
        {
            if (_disposed
                || !_placements.TryGetValue(placement.Path, out Placement? current)
                || !ReferenceEquals(current, placement)
                || (placement.Watcher is not null && !placement.WatcherFailed))
            {
                return;
            }

            previous = placement.Watcher;
            placement.WatcherFailed = false;
            placement.Watcher = TryWatch(placement.Path);
        }

        previous?.Dispose();
    }

    private FileSystemWatcher? TryWatch(string path)
    {
        try
        {
            string? folder = Path.GetDirectoryName(path);
            if (folder is null || !Directory.Exists(folder))
            {
                return null;
            }

            string name = Path.GetFileName(path);
            var watcher = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
                IncludeSubdirectories = false,
            };
            void Changed(string? changed)
            {
                if (PathComparer.Equals(changed, name))
                {
                    ScheduleReload(path);
                }
            }

            watcher.Changed += (_, e) => Changed(e.Name);
            watcher.Created += (_, e) => Changed(e.Name);
            watcher.Deleted += (_, e) => Changed(e.Name);
            watcher.Renamed += (_, e) =>
            {
                Changed(e.Name);
                Changed(e.OldName);
            };
            // Events that were lost, or a folder that went: the file is read again, which tells what is the case, and a new
            // watcher is started for a folder that is back.
            watcher.Error += (_, _) =>
            {
                lock (_gate)
                {
                    if (_placements.TryGetValue(path, out Placement? placement))
                    {
                        placement.WatcherFailed = true;
                    }
                }

                ScheduleReload(path);
            };
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "The folder of the composition {Path} could not be watched.", path);
            return null;
        }
    }
}
