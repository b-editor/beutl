using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media.Source;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services.SoundSync;

// A file that an element plays at one speed. All times are in seconds.
internal sealed record SyncSource(Element Element, ITimeMappedSource Media, string Path)
{
    public bool IsPicture => Media is SourceVideo;

    // As it is played.
    public double Speed => (Media.Speed?.Value ?? 100) / 100f * EffectFactor;

    private double EffectFactor => (Media as Sound)?.EffectSpeedFactor ?? 1;

    // Has it played at that speed, by its effects too.
    public void SetSpeed(double speed)
    {
        if (Media.Speed is { } property) property.Value = (float)(100 * speed / EffectFactor);
    }

    // The time of the file at which the element starts.
    public double Offset => Media.OffsetPosition.Value.ToSeconds();

    public double Start => Element.Start.Value.ToSeconds();

    public double Length => Element.Length.Value.ToSeconds();

    // The sound of a video is read from its file, so it does not matter whether it can be heard now.
    public static IEnumerable<SyncSource> Of(Element element)
    {
        if (CutDetectionService.HasEnabledTimeController(element)) yield break;

        foreach (EngineObject content in element.Objects)
        {
            MediaSource? file = content switch
            {
                SourceVideo { IsLoop: { Value: false } isLoop } video when IsConstant(video.Source) && IsConstant(isLoop) => video.Source.Value,
                SourceSound sound when IsConstant(sound.Source) => sound.Source.Value,
                _ => null,
            };
            if (file is { HasUri: true, Uri.IsFile: true } && content is ITimeMappedSource media && IsConstant(media.OffsetPosition)
                && (media.Speed is null || (IsConstant(media.Speed) && media.Speed.Value > 0))
                && content is not Sound { EffectSpeedFactor: null })
            {
                yield return new SyncSource(element, media, System.IO.Path.GetFullPath(file.Uri.LocalPath));
            }
        }

        static bool IsConstant(IProperty property) => CutDetectionService.IsConstant(property);
    }
}

// Elements that move as one, as they are linked, or in one group.
internal sealed class SyncBlock
{
    private SyncBlock(HashSet<Element> elements, bool isLocked)
    {
        Elements = elements;
        IsLocked = isLocked;
        Sources = [.. elements.OrderBy(static element => element.ZIndex.Value).ThenBy(static element => element.Start.Value).SelectMany(SyncSource.Of)];
    }

    public HashSet<Element> Elements { get; }

    public IReadOnlyList<SyncSource> Sources { get; }

    public bool IsLocked { get; }

    public SyncSource? Picture => Sources.FirstOrDefault(static source => source.IsPicture);

    // What stands for it in a message.
    public Element Lead => (Picture ?? Sources[0]).Element;

    // Of the elements, those that something can be heard with. What is in a group that was picked goes with the group.
    public static List<SyncBlock> Create(Scene scene, IEnumerable<Element> elements)
    {
        var sets = new List<HashSet<Element>>();
        foreach (Element element in elements)
        {
            if (!scene.Children.Contains(element) || sets.Exists(set => set.Contains(element))) continue;

            HashSet<Element> set = [.. DuplicateHelper.FindTargets(scene, [element.Id.Value])];
            foreach (HashSet<Element> other in sets.Where(set.Overlaps).ToArray())
            {
                set.UnionWith(other);
                sets.Remove(other);
            }

            sets.Add(set);
        }

        return [.. sets.Select(set => new SyncBlock(set, set.Any(scene.IsElementLocked))).Where(static block => block.Sources.Count > 0)];
    }
}
