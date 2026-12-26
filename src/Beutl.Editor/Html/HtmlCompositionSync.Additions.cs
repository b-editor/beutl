using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.Html;

// What Beutl has added to an element, which a clip that leaves its file takes with it.
internal sealed partial class HtmlCompositionSync
{
    /// <summary>
    /// What an element has that its clip does not give it: more objects than the clip's own, a transition, markers, a track matte, or
    /// an effect, a transform, a blend, a transparency or an animation on what it draws. Empty for an element as it was made.
    /// </summary>
    internal static string[] DescribeAdditions(Element element)
    {
        var additions = new List<string>();
        HtmlClip? tie = HtmlCompositionElements.FindTie(element);
        int contentCount = 0;
        foreach (EngineObject obj in element.Objects)
        {
            if (obj is HtmlClip { ClipId.Value: not null, IsEnabled.Value: false })
            {
                // The clip beside media that ties the element to its file.
                continue;
            }

            if (contentCount++ > 0)
            {
                additions.Add(obj.GetType().Name);
                continue;
            }

            additions.AddRange(DescribeProperties(obj, tie));
        }

        if (element.EnterTransition.Value is not null || element.ExitTransition.Value is not null)
        {
            additions.Add("Transition");
        }

        if (element.Markers.Count > 0)
        {
            additions.Add("Markers");
        }

        if (element.MatteMode.Value != Beutl.Graphics.MatteMode.None)
        {
            additions.Add("TrackMatte");
        }

        return [.. additions];
    }

    private static List<string> DescribeProperties(EngineObject obj, HtmlClip? tie)
    {
        // What a clip is made with, and what the element gives the objects it holds (its time and layer): not additions.
        HashSet<string> own =
        [
            "Source",
            "ClipId",
            "Width",
            "Height",
            "Variables",
            "IsEnabled",
            "OffsetPosition",
            "Speed",
            "Gain",
            "Id",
            "Name",
            "Start",
            "Duration",
            "ZIndex",
        ];
        var found = new List<string>();
        bool comparesLayoutWithTie = obj is SourceImage or SourceVideo && tie is not null;
        JsonObject json;
        JsonObject baseline;
        try
        {
            json = CoreSerializer.SerializeToJsonObject(obj);
            baseline = CoreSerializer.SerializeToJsonObject(
                (ICoreSerializable)Activator.CreateInstance(obj.GetType())!
            );
        }
        catch (Exception ex)
            when (ex
                    is InvalidOperationException
                        or NotSupportedException
                        or JsonException
                        or MissingMethodException
                        or System.Reflection.TargetInvocationException
                        or InvalidCastException
            )
        {
            // An object that cannot be compared with a new one says nothing of what was added to it.
            return found;
        }

        foreach ((string key, JsonNode? value) in json)
        {
            if (own.Contains(key))
            {
                continue;
            }

            if (comparesLayoutWithTie)
            {
                if (key == nameof(Drawable.Opacity))
                {
                    if (!HtmlMediaLayout.KeepsOpacity((Drawable)obj, tie!))
                    {
                        found.Add($"{obj.GetType().Name}.{key}");
                    }

                    continue;
                }

                if (key == nameof(Drawable.Transform))
                {
                    if (!HtmlMediaLayout.KeepsTransform((Drawable)obj, tie!))
                    {
                        found.Add($"{obj.GetType().Name}.{key}");
                    }

                    continue;
                }
            }

            // The ids of what an object holds are new for every object that is made, and are no change.
            if (!JsonNode.DeepEquals(WithoutIds(value), WithoutIds(baseline[key])))
            {
                found.Add($"{obj.GetType().Name}.{key}");
            }
        }

        return found;
    }

    internal static JsonNode? WithoutIds(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach ((string key, JsonNode? value) in obj)
                {
                    if (key != "Id")
                    {
                        copy[key] = WithoutIds(value);
                    }
                }

                return copy;
            case JsonArray array:
                var items = new JsonArray();
                foreach (JsonNode? item in array)
                {
                    items.Add(WithoutIds(item));
                }

                return items;
            default:
                return node?.DeepClone();
        }
    }
}
