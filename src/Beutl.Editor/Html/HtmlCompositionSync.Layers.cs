using Beutl.Audio;
using Beutl.Engine;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Html;

// The layers of the elements after a composition's file was read.
internal sealed partial class HtmlCompositionSync
{
    // A clip of the file with its element, which is null where it has none yet, and what the reading has done to it.
    private readonly record struct ReadClip(HtmlPlannedElement Item, Element? Element, HtmlClipReading Reading)
    {
        public string Key =>
            Item.Role == HtmlElementRole.Audio ? HtmlCompositionPlanner.AudioKey(Item.ClipId) : Item.ClipId;

        public TimeRange Range => Element?.Range ?? new TimeRange(Item.Start, Item.Length);
    }

    // The layer that the lanes are counted from, which is the page's. Where a person has deleted the element of the page, it is the one that
    // the page was on when the file was last read, or the one under the clips where nothing says that.
    private static int FindPageLayer(Placement placement, IEnumerable<HtmlCompositionElements.TiedElement> tied) =>
        tied.FirstOrDefault(t => t.Content == HtmlElementContent.Page)?.Element.ZIndex.Value
        ?? placement.PageLayer
        ?? tied.Select(t => t.Element.ZIndex.Value - 1).DefaultIfEmpty(0).Min();

    // The layers of the clips that the reading has moved or given another time, and of those that are in their way. Where it makes room, no clip
    // shares its layer with an element of the scene that is not of the composition: the elements that are leaving are in nobody's way.
    private HtmlLayerRoom ArrangeLayers(
        string path,
        List<ReadClip> clips,
        List<HtmlCompositionElements.TiedElement> leaving,
        int pageLayer,
        bool makesRoom
    )
    {
        var placed = new List<(ReadClip Clip, HtmlPlacedClip Place)>();
        foreach (ReadClip clip in clips)
        {
            if (clip.Item.Clip is { } info)
            {
                bool sound = clip.Item.Role == HtmlElementRole.Audio;
                TimeRange range = clip.Range;
                placed.Add(
                    (
                        clip,
                        new HtmlPlacedClip(
                            new HtmlClipLayerInput(
                                clip.Key,
                                range.Start.ToSeconds(),
                                range.End.ToSeconds(),
                                info.ZIndex,
                                info.Order,
                                info.TrackIndex,
                                sound ? 1 : 0
                            ),
                            clip.Element is { } element ? element.ZIndex.Value - pageLayer : clip.Item.Layer,
                            sound || info.Kind == HtmlClipKind.Audio,
                            clip.Reading
                        )
                    )
                );
            }
        }

        IReadOnlyDictionary<string, int> moved = HtmlClipLayers.Rearrange([.. placed.Select(clip => clip.Place)]);
        HtmlClipMove[] moves =
        [
            .. placed.Select(entry => new HtmlClipMove(
                entry.Place.Clip,
                entry.Place.IsSound,
                entry.Clip.Element?.ZIndex.Value,
                pageLayer + moved.GetValueOrDefault(entry.Clip.Key, entry.Place.Layer),
                Stays: !moved.ContainsKey(entry.Clip.Key) && entry.Clip.Reading is not HtmlClipReading.Retimed,
                IsHeld: entry.Clip.Reading == HtmlClipReading.Held
            )),
        ];
        if (!makesRoom || moves.All(move => move.Stays))
        {
            return new HtmlLayerRoom(
                moves
                    .Where(move => !move.Stays)
                    .ToDictionary(move => move.Clip.Key, move => move.To, StringComparer.Ordinal),
                new Dictionary<int, int>(),
                new HashSet<string>()
            );
        }

        HashSet<Element> own = new(
            clips.Select(clip => clip.Element).OfType<Element>().Concat(leaving.Select(tied => tied.Element)),
            ReferenceEqualityComparer.Instance
        );
        HashSet<int> locked =
        [
            .. _scene.Layers.Where(layer => layer.IsLocked.Value).Select(layer => layer.ZIndex.Value),
        ];
        HashSet<int> held =
        [
            .. locked,
            .. _scene.Children.Where(_scene.IsElementLocked).Select(element => element.ZIndex.Value),
        ];
        // Another composition over the clips moves as one, with the layers that are empty between its own, as its lanes are counted from its
        // page.
        IEnumerable<int> compositions = HtmlCompositionElements
            .FindPaths(_scene)
            .Where(other => !HtmlCompositionElements.SamePath(other, path))
            .Select(other =>
                HtmlCompositionElements.Find(_scene, other).Select(tied => tied.Element.ZIndex.Value).ToArray()
            )
            .SelectMany(layers => Enumerable.Range(layers.Min(), layers.Max() - layers.Min() + 1));
        return HtmlLayerRoom.Make(
            moves,
            [.. leaving.Select(tied => ToNeighbor(tied.Element))],
            [.. _scene.Children.Where(element => !own.Contains(element)).Select(ToNeighbor)],
            _scene.Layers.Select(layer => layer.ZIndex.Value).Concat(compositions),
            locked,
            held,
            pageLayer
        );
    }

    private static HtmlClipNeighbor ToNeighbor(Element element)
    {
        TimeRange range = element.Range;
        // The sound of a composition has the page beside it, switched off, which ties it to the file.
        EngineObject[] objects = [.. element.Objects.Where(obj => obj.IsEnabled.Value)];
        bool sound = objects.Length > 0 && objects.All(obj => obj is Sound);
        return new HtmlClipNeighbor(range.Start.ToSeconds(), range.End.ToSeconds(), element.ZIndex.Value, sound);
    }

    // Moves what is on the layers to other ones, as a person does who puts a layer in between: the elements, the names and the settings of
    // the layers, and the layers that track mattes name. The clips that get a layer of their own are not moved here.
    private void ShiftLayers(IReadOnlyDictionary<int, int> shifts, HashSet<Element> placed)
    {
        if (shifts.Count == 0)
        {
            return;
        }

        foreach (Element element in _scene.Children.ToArray())
        {
            if (!placed.Contains(element) && shifts.TryGetValue(element.ZIndex.Value, out int layer))
            {
                element.ZIndex.Value = layer;
            }

            if (
                element.MatteSourceKind.Value == MatteSourceKind.Layer
                && element.MatteSourceZIndex.Value is { } source
                && shifts.TryGetValue(source, out int matte)
            )
            {
                element.MatteSourceZIndex.Value = matte;
            }
        }

        foreach (TimelineLayer header in _scene.Layers.ToArray())
        {
            if (shifts.TryGetValue(header.ZIndex.Value, out int layer))
            {
                header.ZIndex.Value = layer;
            }
        }
    }
}
