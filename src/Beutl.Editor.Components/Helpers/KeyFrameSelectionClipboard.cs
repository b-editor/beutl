using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.Components.Helpers;

internal static class KeyFrameSelectionClipboard
{
    public static (Type Type, IKeyFrame[] Keys)? Read(string? json)
    {
        if (
            json == null
            || JsonNode.Parse(json) is not JsonObject data
            || !data.TryGetDiscriminator(out Type? type)
            || !type.IsAssignableTo(typeof(KeyFrame)) && !type.IsAssignableTo(typeof(IKeyFrameAnimation))
        )
            return null;
        var source = (ICoreSerializable)Activator.CreateInstance(type)!;
        CoreSerializer.PopulateFromJsonObject(source, data);
        IKeyFrame[] copied = source is IKeyFrameAnimation animation
            ? animation.KeyFrames.ToArray()
            : [(IKeyFrame)source];
        return (type, copied);
    }

    public static IKeyFrame[] Paste(
        IKeyFrameAnimation animation,
        IKeyFrame[] copied,
        MediaTime start,
        HistoryManager history
    )
    {
        if (copied.Length == 0)
            return [];
        if (start < MediaTime.Zero)
            start = MediaTime.Zero;
        double first = copied.Min(x => x.KeyTime.Value.ToSeconds());
        Rational rate = (animation.FindHierarchicalParent<Scene>()).GetFrameRate();
        var pasted = new List<IKeyFrame>();
        history.ExecuteInTransaction(
            () =>
            {
                foreach (var key in copied)
                {
                    ObjectRegenerator.Regenerate(key, key.GetType(), out var cloned);
                    var clone = (IKeyFrame)cloned;
                    clone.KeyTime.Value = start + MediaTime.FromSeconds(key.KeyTime.Value.ToSeconds() - first);
                    IKeyFrame? existing = animation.KeyFrames.FindKeyFrameOnFrame(clone.KeyTime.Value, rate);
                    if (existing != null)
                    {
                        existing.Value = clone.Value;
                        existing.Easing.Value = clone.Easing.Value;
                        pasted.Add(existing);
                    }
                    else
                    {
                        animation.KeyFrames.Add(clone, out _);
                        pasted.Add(clone);
                    }
                }
            },
            CommandNames.PasteKeyFrame
        );
        return pasted.ToArray();
    }
}
