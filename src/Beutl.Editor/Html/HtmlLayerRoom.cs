namespace Beutl.Editor.Html;

/// <summary>A clip of a composition, between the layer that its element is on and the one that the file puts it on.</summary>
/// <param name="Clip">The clip, with the time of its element.</param>
/// <param name="IsSound">Whether it is a sound, which needs a layer of its own but is neither above nor below a picture.</param>
/// <param name="From">The layer of its element; null where it has none yet.</param>
/// <param name="To">The layer that the file puts it on.</param>
/// <param name="Stays">Whether the reading of the file has left it where it is, at the time it had.</param>
/// <param name="IsHeld">Whether it stays there whatever is in the way: it is locked, or a person has just put it there.</param>
internal readonly record struct HtmlClipMove(
    HtmlClipLayerInput Clip,
    bool IsSound,
    int? From,
    int To,
    bool Stays,
    bool IsHeld = false
);

/// <summary>An element of the scene that is not of the composition, or whose clip has left the file.</summary>
/// <param name="Start">The start in seconds.</param>
/// <param name="End">The end in seconds.</param>
/// <param name="Layer">The layer that it is on.</param>
/// <param name="IsSound">Whether it has nothing but sounds, which are neither above nor below a picture.</param>
internal readonly record struct HtmlClipNeighbor(double Start, double End, int Layer, bool IsSound)
{
    public bool PlaysWith(HtmlClipNeighbor other) => HtmlClipLayers.Overlaps(Start, End, other.Start, other.End);
}

/// <summary>
/// Where the clips of a composition go among the other elements of a scene, so that no clip shares its layer with an element that plays at
/// the same time, and what a person has put over the clips, such as a logo, stays over them.
/// </summary>
/// <remarks>
/// <para>
/// An element stays over the clips that it is over, and under those that it is under, whatever lane they ask for. A new clip goes under an
/// element that is over all the clips it plays with, and over one that is under all of them. Where an element is between clips, the lane of a
/// new clip says on which side of it the clip goes.
/// </para>
/// <para>
/// A clip goes on the layer that the file puts it on, or on the nearest free one that is on the right side of those elements and of the other
/// clips. Where there is none, a layer is put in, as a person would do: what is there, and on the layers above it up to the first that holds
/// nothing, goes one layer higher.
/// </para>
/// <para>
/// A sound goes on the next free layer, and moves nothing. A clip that is seen goes on either side of the sounds of the others.
/// </para>
/// <para>
/// What is locked stays. A locked layer on which nothing is seen, as it has only sounds or nothing at all, is passed by what goes higher.
/// Anything else that is locked leaves no room.
/// </para>
/// </remarks>
/// <param name="Clips">The layers of the clips that did not stay, by key.</param>
/// <param name="Shifts">The layers whose content goes to another layer, with that layer.</param>
/// <param name="Blocked">
/// The clips that no room could be made for, as something locked would have had to move. They stay where they are, or have no layer.
/// </param>
internal sealed record HtmlLayerRoom(
    IReadOnlyDictionary<string, int> Clips,
    IReadOnlyDictionary<int, int> Shifts,
    IReadOnlySet<string> Blocked
)
{
    /// <param name="clips">All the clips of the composition.</param>
    /// <param name="leaving">
    /// The elements of the clips that have left the file. They are in nobody's way, and say on which side of the clips the others were.
    /// </param>
    /// <param name="neighbors">The other elements of the scene.</param>
    /// <param name="taken">
    /// The layers that hold something without an element too, such as those that have a name, a color or a setting of their own.
    /// </param>
    /// <param name="locked">The layers that are locked, on which no clip goes.</param>
    /// <param name="held">The layers whose content cannot go to another one, as they are locked or hold a locked element.</param>
    /// <param name="pageLayer">The layer of the page, which every clip is above.</param>
    public static HtmlLayerRoom Make(
        IReadOnlyList<HtmlClipMove> clips,
        IReadOnlyList<HtmlClipNeighbor> leaving,
        IReadOnlyList<HtmlClipNeighbor> neighbors,
        IEnumerable<int> taken,
        IReadOnlySet<int> locked,
        IReadOnlySet<int> held,
        int pageLayer
    )
    {
        ArgumentNullException.ThrowIfNull(clips);
        ArgumentNullException.ThrowIfNull(leaving);
        ArgumentNullException.ThrowIfNull(neighbors);
        ArgumentNullException.ThrowIfNull(taken);
        ArgumentNullException.ThrowIfNull(locked);
        ArgumentNullException.ThrowIfNull(held);
        var blocked = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var stack = new Stack(clips, leaving, neighbors, taken, locked, held, pageLayer);
            HashSet<HtmlClipMove> stuck = stack.PlaceAll();
            blocked.UnionWith(stuck.Select(move => move.Clip.Key));
            if (stuck.Any(move => move.From is not null))
            {
                // They stay where they are, and the others go around them. A new clip gets no element, and is in nobody's way.
                clips =
                [
                    .. clips
                        .Where(move => move.From is not null || !stuck.Contains(move))
                        .Select(move =>
                            stuck.Contains(move)
                                ? move with
                                {
                                    To = move.From!.Value,
                                    Stays = true,
                                    IsHeld = true,
                                }
                                : move
                        ),
                ];
            }
            else if (stack.FindPassed() is { Count: > 0 } passed)
            {
                clips = [.. clips.Select(move => passed.Contains(move) ? move with { Stays = false } : move)];
            }
            else
            {
                return new HtmlLayerRoom(stack.Moved, stack.Shifts, blocked);
            }
        }
    }

    // The layers of the scene while the clips are given theirs.
    private sealed class Stack(
        IReadOnlyList<HtmlClipMove> clips,
        IReadOnlyList<HtmlClipNeighbor> leaving,
        IReadOnlyList<HtmlClipNeighbor> neighbors,
        IEnumerable<int> taken,
        IReadOnlySet<int> locked,
        IReadOnlySet<int> held,
        int pageLayer
    )
    {
        // From the clip that is painted first, so that what a clip paints over has its place when it gets its own.
        private readonly Place[] _places =
        [
            .. clips.OrderBy(clip => clip.Clip, HtmlClipLayers.PaintOrder).Select(clip => new Place(clip)),
        ];

        // The layer that what was on each layer is on now.
        private readonly Dictionary<int, int> _now = clips
            .Where(clip => clip.Stays)
            .Select(clip => clip.To)
            .Concat(neighbors.Select(neighbor => neighbor.Layer))
            .Concat(taken)
            .Distinct()
            .ToDictionary(layer => layer);

        // The layers that stay and have no element that is seen.
        private readonly HashSet<int> _heldUnseen =
        [
            .. held.Except(neighbors.Where(neighbor => !neighbor.IsSound).Select(neighbor => neighbor.Layer)),
        ];

        public Dictionary<string, int> Moved =>
            _places
                .Where(place => place.IsSet && !place.Move.Stays)
                .ToDictionary(place => place.Move.Clip.Key, place => place.Layer, StringComparer.Ordinal);

        public Dictionary<int, int> Shifts => _now.Where(entry => entry.Key != entry.Value).ToDictionary();

        /// <summary>Gives each clip that does not stay its layer, and returns those that there is no room for.</summary>
        public HashSet<HtmlClipMove> PlaceAll()
        {
            var stuck = new HashSet<HtmlClipMove>();
            // The sounds take what the pictures leave.
            foreach (Place place in _places.Where(place => !place.IsSet).OrderBy(place => place.Move.IsSound))
            {
                if (FindLayer(place) is { } layer)
                {
                    place.Layer = layer;
                    place.IsSet = true;
                }
                else
                {
                    stuck.Add(place.Move);
                }
            }

            return stuck;
        }

        /// <summary>
        /// The clips that stayed and are under one now that they are painted over, as that has gone around an element. They cannot stay.
        /// </summary>
        public HashSet<HtmlClipMove> FindPassed() =>
            [
                .. _places
                    .Where(place =>
                        place.Move is { Stays: true, IsHeld: false, IsSound: false }
                        && _places.Any(other =>
                            other is { IsSet: true, Move: { Stays: false, IsSound: false } }
                            && place.PlaysWith(other)
                            && place.PaintsOver(other)
                            && other.Layer > place.Layer
                        )
                    )
                    .Select(place => place.Move),
            ];

        private int? FindLayer(Place place)
        {
            if (place.Move.IsSound)
            {
                int free = place.Layer;
                while (!IsFree(place, free))
                {
                    free++;
                }

                return free;
            }

            Place[] pictures =
            [
                .. _places.Where(other => other.IsSet && !other.Move.IsSound && place.PlaysWith(other)),
            ];
            int low = pictures.Where(place.PaintsOver).Select(other => other.Layer).Append(pageLayer).Max();
            int high = pictures
                .Where(other => !place.PaintsOver(other))
                .Select(other => other.Layer)
                .Where(layer => layer > low)
                .DefaultIfEmpty(int.MaxValue)
                .Min();
            foreach (
                HtmlClipNeighbor neighbor in neighbors
                    .Where(n => !n.IsSound && place.PlaysWith(n))
                    .OrderBy(n => n.Layer)
            )
            {
                int layer = _now[neighbor.Layer];
                if (layer > low && layer < high)
                {
                    (low, high) = IsOver(neighbor, place) ? (low, layer) : (layer, high);
                }
            }

            int wanted = Math.Clamp(place.Layer, low, high - 1);
            for (int layer = wanted; layer > low; layer--)
            {
                if (IsFree(place, layer))
                {
                    return layer;
                }
            }

            for (int layer = wanted + 1; layer < high; layer++)
            {
                if (IsFree(place, layer))
                {
                    return layer;
                }
            }

            return TryPutIn(high) ? high : null;
        }

        // Whether nothing that has its place already is on the layer at the time of the clip.
        private bool IsFree(Place place, int layer) =>
            !locked.Contains(layer)
            && !_places.Any(other => other.IsSet && other.Layer == layer && place.PlaysWith(other))
            && !neighbors.Any(neighbor => _now[neighbor.Layer] == layer && place.PlaysWith(neighbor));

        // Whether the element goes over the clip. It stays over the clips that it was over, and so over what these are painted over.
        private bool IsOver(HtmlClipNeighbor neighbor, Place place)
        {
            Place[] pictures = [.. _places.Where(other => !other.Move.IsSound && other.PlaysWith(neighbor))];
            Place[] under = [.. pictures.Where(other => other.Move.From < neighbor.Layer)];
            if (
                under.Any(other => ReferenceEquals(other, place) || (other.PlaysWith(place) && other.PaintsOver(place)))
            )
            {
                return true;
            }

            if (place.Move.From > neighbor.Layer)
            {
                return false;
            }

            HtmlClipNeighbor[] gone = [.. leaving.Where(other => !other.IsSound && other.PlaysWith(neighbor))];
            bool isOver = under.Length > 0 || gone.Any(other => other.Layer < neighbor.Layer);
            bool isUnder =
                pictures.Any(other => other.Move.From > neighbor.Layer)
                || gone.Any(other => other.Layer > neighbor.Layer);
            return isOver == isUnder ? place.Layer <= _now[neighbor.Layer] : isOver;
        }

        // Whether what goes higher passes the layer: it stays, and nothing on it is seen, so that the picture is the same.
        private bool IsPassed(int layer) =>
            _heldUnseen.Contains(layer)
            && !_places.Any(place => place.IsSet && !place.Move.IsSound && place.Layer == layer);

        // Moves what is on the layer, and on the ones above it up to the first that holds nothing, one layer higher.
        private bool TryPutIn(int layer)
        {
            HashSet<int> full = [.. _now.Values, .. _places.Where(place => place.IsSet).Select(place => place.Layer)];
            var shifts = new Dictionary<int, int>();
            while (full.Contains(layer))
            {
                int next = layer + 1;
                while (IsPassed(next))
                {
                    next++;
                }

                shifts[layer] = next;
                layer = next;
            }

            // What cannot move is where it was.
            if (shifts.Keys.Any(held.Contains))
            {
                return false;
            }

            foreach (int key in _now.Keys.ToArray())
            {
                _now[key] = shifts.GetValueOrDefault(_now[key], _now[key]);
            }

            foreach (Place place in _places)
            {
                place.Layer = shifts.GetValueOrDefault(place.Layer, place.Layer);
            }

            return true;
        }
    }

    // A clip while the layers are worked out.
    private sealed class Place(HtmlClipMove move)
    {
        public HtmlClipMove Move { get; } = move;

        // The layer that it is on now or, until it is set, the one that the file puts it on.
        public int Layer { get; set; } = move.To;

        public bool IsSet { get; set; } = move.Stays;

        public bool PaintsOver(Place other) => HtmlClipLayers.PaintOrder.Compare(Move.Clip, other.Move.Clip) > 0;

        public bool PlaysWith(Place other) => HtmlClipLayers.Overlaps(Move.Clip, other.Move.Clip);

        public bool PlaysWith(HtmlClipNeighbor neighbor) =>
            HtmlClipLayers.Overlaps(Move.Clip.Start, Move.Clip.End, neighbor.Start, neighbor.End);
    }
}
