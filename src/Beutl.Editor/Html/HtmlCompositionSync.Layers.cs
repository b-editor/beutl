using Beutl.Media;
using Beutl.Media.Html;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Html;

// The layers of the elements after a composition's file was read.
internal sealed partial class HtmlCompositionSync
{
    // The element of a clip, and what the reading of the file has done to the clip.
    private readonly record struct ReadClip(HtmlPlannedElement Item, Element Element, HtmlClipReading Reading);

    // The layer that the lanes are counted from, which is the page's. Where a person has deleted the element of the page, it is the one
    // that has the most clips where the file puts them.
    private static int FindPageLayer(HtmlCompositionPlan plan, List<HtmlCompositionElements.TiedElement> tied)
    {
        if (tied.FirstOrDefault(t => t.Content == HtmlElementContent.Page) is { } page)
        {
            return page.Element.ZIndex.Value;
        }

        return tied
            .SelectMany(t => plan.Elements.Where(item => Fits(t, item)).Take(1), (t, item) => Math.Max(t.Element.ZIndex.Value - item.Layer, 0))
            .GroupBy(layer => layer)
            .MaxBy(group => group.Count())?.Key ?? 0;
    }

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
