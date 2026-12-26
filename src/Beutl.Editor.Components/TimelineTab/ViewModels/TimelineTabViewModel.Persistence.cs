using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class TimelineTabViewModel : IToolLayoutState
{
    public void ReadFromJson(JsonObject json)
    {
        _logger.LogInformation("Reading TimelineViewModel state from JSON.");

        if (
            json.TryGetPropertyValue(nameof(Inlines), out JsonNode? inlinesNode)
            && inlinesNode is JsonArray inlinesArray
        )
        {
            RestoreInlineAnimation(inlinesArray);
        }

        ((IToolLayoutState)this).ReadLayout(json);

        HashSet<Guid>? elementIds = null;
        ReadElementIds(json, nameof(ThumbnailsDisabledElements), ThumbnailsDisabledElements, ref elementIds);
        ReadElementIds(json, nameof(ThumbnailsEnabledElements), ThumbnailsEnabledElements, ref elementIds);
        ReadElementIds(json, nameof(FoldedGroups), FoldedGroups, ref elementIds);
        UpdateGroups();

        _logger.LogInformation("TimelineViewModel state read from JSON successfully.");
    }

    private void ReadElementIds(JsonObject json, string name, CoreList<Guid> list, ref HashSet<Guid>? elementIds)
    {
        if (!json.TryGetPropertyValue(name, out JsonNode? node) || node is not JsonArray array)
            return;

        elementIds ??= Scene.Children.Select(e => e.Id.Value).ToHashSet();
        list.Clear();
        foreach (JsonNode? item in array)
        {
            if (
                item is JsonValue value
                && value.TryGetValue(out string? guidStr)
                && Guid.TryParse(guidStr, out Guid id)
                && elementIds.Contains(id)
            )
            {
                list.Add(id);
            }
        }
    }

    private static JsonArray WriteElementIds(CoreList<Guid> list)
    {
        var array = new JsonArray();
        foreach (Guid id in list)
        {
            array.Add(id.ToString());
        }

        return array;
    }

    private void RestoreInlineAnimation(JsonArray inlinesArray)
    {
        _logger.LogInformation("Restoring inline animations from JSON.");

        static (Guid ElementId, Guid AnimationId) GetIds(JsonObject v)
        {
            return
                v.TryGetPropertyValueAsJsonValue("ElementId", out Guid elementId)
                && v.TryGetPropertyValueAsJsonValue("AnimationId", out Guid anmId)
                ? (elementId, anmId)
                : (Guid.Empty, Guid.Empty);
        }

        foreach (
            (Element element, Guid anmId) in inlinesArray
                .OfType<JsonObject>()
                .Select(GetIds)
                .Where(x => x.AnimationId != Guid.Empty && x.ElementId != Guid.Empty)
                .Join(Scene.Children, x => x.ElementId, y => y.Id.Value, (x, y) => (y, x.AnimationId))
        )
        {
            IAnimatablePropertyAdapter? anmProp = null;
            EngineObject? engineObject = null;

            void FindAndSetAncestor(Span<object> span, IKeyFrameAnimation kfAnm)
            {
                for (int i = 0; i < span.Length; i++)
                {
                    switch (span[i])
                    {
                        case IAnimatablePropertyAdapter anmProp2 when ReferenceEquals(anmProp2.Animation, kfAnm):
                            anmProp = anmProp2;
                            return;
                        case EngineObject engineObject2:
                            engineObject = engineObject2;
                            return;
                    }
                }
            }

            bool Predicate(Stack<object> stack, object obj)
            {
                if (
                    obj is IProperty property
                    && property.GetKeyFrameAnimation() is { } kfAnm
                    && kfAnm.Id.Value == anmId
                )
                {
                    using var pooledArray = new PooledArray<object>(stack.Count);
                    // Walk up the stack to the adapter that holds the animation or to the EngineObject.
                    stack.CopyTo(pooledArray._array, 0);
                    FindAndSetAncestor(pooledArray.Span, kfAnm);
                    return true;
                }

                return false;
            }

            // Matching any IProperty that carries the animation, rather than only top-level animatable
            // properties, also finds animations nested in other objects such as a Pen.
            var searcher = new ObjectSearcher(element, Predicate);

            if (searcher.Search() is IProperty prop && prop.GetKeyFrameAnimation() is { } anm)
            {
                if (anmProp != null)
                {
                    AttachInline(anmProp, element);
                    _logger.LogDebug(
                        "Inline animation attached for element {ElementId} and animation {AnimationId}.",
                        element.Id.Value,
                        anmId
                    );
                }
                else if (engineObject != null)
                {
                    try
                    {
                        Type type = typeof(AnimatablePropertyAdapter<>).MakeGenericType(anm.ValueType);
                        var createdProp = (IAnimatablePropertyAdapter)
                            Activator.CreateInstance(type, prop, engineObject)!;
                        AttachInline(createdProp, element);
                        _logger.LogDebug(
                            "Inline animation created and attached for element {ElementId} and animation {AnimationId}.",
                            element.Id.Value,
                            anmId
                        );
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(
                            ex,
                            "An exception occurred while restoring the inline animation for element {ElementId} and animation {AnimationId}.",
                            element.Id.Value,
                            anmId
                        );
                    }
                }
            }
        }

        _logger.LogInformation("Inline animations restored from JSON successfully.");
    }

    public void WriteToJson(JsonObject json)
    {
        _logger.LogInformation("Writing TimelineViewModel state to JSON.");

        var inlines = new JsonArray();
        foreach (InlineAnimationLayerViewModel item in Inlines.OrderBy(v => v.Index.Value))
        {
            if (item.Property.Animation is IKeyFrameAnimation { Id.Value: Guid anmId })
            {
                Guid elementId = item.Element.Model.Id.Value;

                inlines.Add(new JsonObject { ["AnimationId"] = anmId, ["ElementId"] = elementId });
                _logger.LogDebug(
                    "Inline animation state written to JSON for element {ElementId} and animation {AnimationId}.",
                    elementId,
                    anmId
                );
            }
        }

        json[nameof(Inlines)] = inlines;
        ((IToolLayoutState)this).WriteLayout(json);

        json[nameof(ThumbnailsDisabledElements)] = WriteElementIds(ThumbnailsDisabledElements);
        json[nameof(ThumbnailsEnabledElements)] = WriteElementIds(ThumbnailsEnabledElements);
        json[nameof(FoldedGroups)] = WriteElementIds(FoldedGroups);

        _logger.LogInformation("TimelineViewModel state written to JSON successfully.");
    }

    void IToolLayoutState.ReadLayout(JsonObject json)
    {
        if (
            json.TryGetPropertyValueAsJsonValue(nameof(HeaderWidth), out double headerWidth)
            && double.IsFinite(headerWidth)
            && headerWidth > 0
        )
        {
            HeaderWidth.Value = headerWidth;
        }
    }

    void IToolLayoutState.WriteLayout(JsonObject json) => json[nameof(HeaderWidth)] = HeaderWidth.Value;
}
