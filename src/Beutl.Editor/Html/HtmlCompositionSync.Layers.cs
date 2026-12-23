using Beutl.Media;
using Beutl.Media.Html;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Html;

// The layers of the elements after a composition's file was read.
internal sealed partial class HtmlCompositionSync
{
    // The element of a clip, and what the reading of the file has done to the clip.
    private readonly record struct ReadClip(HtmlPlannedElement Item, Element Element, HtmlClipReading Reading);

    // The layer that the lanes are counted from, which is the page's. Where a person has deleted the element of the page, it is the one that
    // the page was on when the file was last read, or the one under the clips where nothing says that.
    private static int FindPageLayer(Placement placement, IEnumerable<HtmlCompositionElements.TiedElement> tied)
        => tied.FirstOrDefault(t => t.Content == HtmlElementContent.Page)?.Element.ZIndex.Value
            ?? placement.PageLayer
            ?? tied.Select(t => t.Element.ZIndex.Value - 1).DefaultIfEmpty(0).Min();

    // The clips whose elements go to another layer, with that layer: those whose layer the file has changed, and those in their way.
    private static List<(ReadClip Clip, int Layer)> FindNewLayers(List<ReadClip> clips, int pageLayer)
    {
        IReadOnlyDictionary<string, int> layers = HtmlClipLayers.Rearrange(
        [
            .. from clip in clips
               where clip.Item.Clip is not null
               let info = clip.Item.Clip
               let sound = clip.Item.Role == HtmlElementRole.Audio
               let range = clip.Element.Range
               select new HtmlPlacedClip(
                   new HtmlClipLayerInput(
                       KeyOf(clip.Item), range.Start.ToSeconds(), range.End.ToSeconds(), info.ZIndex, info.Order, info.TrackIndex, sound ? 1 : 0),
                   clip.Element.ZIndex.Value - pageLayer,
                   sound || info.Kind == HtmlClipKind.Audio,
                   clip.Reading),
        ]);
        return
        [
            .. from clip in clips
               where layers.ContainsKey(KeyOf(clip.Item))
               let layer = pageLayer + layers[KeyOf(clip.Item)]
               where layer != clip.Element.ZIndex.Value
               select (clip, layer),
        ];
    }

    private static string KeyOf(HtmlPlannedElement item)
        => item.Role == HtmlElementRole.Audio ? HtmlCompositionPlanner.AudioKey(item.ClipId) : item.ClipId;
}
