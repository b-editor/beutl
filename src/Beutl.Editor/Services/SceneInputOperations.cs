using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.IO;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.Services;

// Operations on the model for scene inputs: what the property menu runs, without UI or committing to the history.
internal static class SceneInputOperations
{
    private static readonly MethodInfo s_evaluate = typeof(SceneInputOperations)
        .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
        .Single(m => m.Name == nameof(EvaluateProperty) && m.IsGenericMethodDefinition);

    private static readonly MethodInfo s_setReference = typeof(SceneInputOperations)
        .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
        .Single(m => m.Name == nameof(SetReference) && m.IsGenericMethodDefinition);

    // Whether properties can follow an input of scene: objects in that scene hold them, they take expressions other than references
    // to objects, and none of them is an input's own value. An object with properties of its own, such as a brush or a
    // node graph, is left to the rows of these properties.
    public static bool CanLink(Scene? scene, IReadOnlyList<IProperty> properties)
    {
        if (scene is null || properties.Count == 0) return false;

        foreach (IProperty property in properties)
        {
            if (property is not IExpressionProperty { IsReference: false } || HoldsObject(property.ValueType)) return false;

            // The copy that a placement shows of its scene's value goes to the placement with the link.
            if ((SceneInputValue.FindDraftPlacement(property) ?? property.GetOwnerObject()) is not IHierarchical owner
                || !ReferenceEquals(owner.FindHierarchicalParent<Scene>(includeSelf: true), scene))
            {
                return false;
            }

            if (SceneInput.Find(property) is not null) return false;
        }

        return true;
    }

    private static bool HoldsObject(Type valueType)
        => valueType.IsAssignableTo(typeof(EngineObject)) && !valueType.IsAssignableTo(typeof(IFileSource));

    // Whether an input can hold the value of properties: one object that can be created again holds them all.
    public static bool CanCreate(IReadOnlyList<IProperty> properties)
    {
        if (properties.Count == 0) return false;

        if (properties[0].GetOwnerObject() is not EngineObject owner || owner is IFallback || owner is GraphNode)
            return false;
        for (int i = 1; i < properties.Count; i++)
        {
            if (!ReferenceEquals(properties[i].GetOwnerObject(), owner)) return false;
        }

        Type type = owner.GetType();
        return !type.IsAbstract && type.GetConstructor(Type.EmptyTypes) is not null;
    }

    // The inputs of scene whose value has the types of properties, in their order.
    public static IReadOnlyList<SceneInput> FindCompatible(Scene scene, IReadOnlyList<IProperty> properties)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(properties);
        if (properties.Count == 0) return [];

        var compatible = new List<SceneInput>();
        foreach (SceneInput input in scene.Inputs)
        {
            IReadOnlyList<IProperty> valueProperties = input.GetValueProperties();
            if (valueProperties.Count != properties.Count) continue;

            bool sameTypes = true;
            for (int i = 0; i < properties.Count; i++)
            {
                if (valueProperties[i].ValueType != properties[i].ValueType)
                {
                    sameTypes = false;
                    break;
                }
            }

            if (sameTypes) compatible.Add(input);
        }

        return compatible;
    }

    // The input that all of the properties follow, each the property at its own place, or null.
    public static SceneInput? FindFollowed(IReadOnlyList<IProperty> properties)
    {
        if (properties.Count == 0) return null;

        SceneInput? input = null;
        IReadOnlyList<IProperty> valueProperties = [];
        for (int i = 0; i < properties.Count; i++)
        {
            IProperty? followed = PropertyLinks.FindFollowed(properties[i]);
            if (followed is null || SceneInput.Find(followed) is not { } found) return null;

            if (input is null)
            {
                input = found;
                valueProperties = input.GetValueProperties();
                if (valueProperties.Count != properties.Count) return null;
            }
            else if (!ReferenceEquals(found, input))
            {
                return null;
            }

            if (!ReferenceEquals(valueProperties[i], followed)) return null;
        }

        return input;
    }

    // The properties of the scene that follow input, each row's together, in the order of the elements and then of the
    // other inputs.
    public static IReadOnlyList<IReadOnlyList<IProperty>> FindFollowers(Scene scene, SceneInput input)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(input);
        if (input.Holder.Value is not { } holder) return [];

        IReadOnlyList<IProperty> valueProperties = input.GetValueProperties();
        var result = new List<IReadOnlyList<IProperty>>();
        foreach (object item in ChildObjects.Walk(new object[] { scene.Children, scene.Inputs }, static obj => obj is ProjectItem))
        {
            if (item is not CoreObject obj) continue;

            var followers = new List<IProperty>();
            foreach (IProperty property in obj.Properties)
            {
                if (property is not IExpressionProperty) continue;

                // While the type of the holder is missing it has no properties to find, but the links still name it.
                bool follows = valueProperties.Count == 0
                    ? PropertyLinks.FindLinkedObjectId(property) == holder.Id.Value
                    : PropertyLinks.FindFollowed(property) is { } followed
                      && valueProperties.Any(value => ReferenceEquals(value, followed));
                if (follows)
                    followers.Add(property);
            }

            if (followers.Count == 0) continue;
            AppendFollowers(result, followers, valueProperties);
        }

        return result;
    }

    // Properties that one row joins are one entry when each follows the value at its own place, and any other is alone.
    private static void AppendFollowers(
        List<IReadOnlyList<IProperty>> result,
        List<IProperty> followers,
        IReadOnlyList<IProperty> valueProperties)
    {
        var taken = new HashSet<IProperty>(ReferenceEqualityComparer.Instance);
        foreach (IProperty follower in followers)
        {
            if (taken.Contains(follower)) continue;

            string[] joinedNames = follower.GetAttributes()?.OfType<CombinedEditorAttribute>().FirstOrDefault()?.OtherNames ?? [];
            IProperty[] row = [follower, .. followers.Where(other => joinedNames.Contains(other.Name) && !taken.Contains(other))];
            if (!row.Select(PropertyLinks.FindFollowed).SequenceEqual(valueProperties))
                row = [follower];

            taken.UnionWith(row);
            result.Add(row);
        }
    }

    // Removes input after giving every property that follows it what it shows. The properties of locked elements cannot
    // take it: with any of these it changes nothing and gives their elements.
    public static IReadOnlyList<Element> Delete(Scene scene, SceneInput input, MediaTime time)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(input);

        IReadOnlyList<IReadOnlyList<IProperty>> followers = FindFollowers(scene, input);
        var locked = new List<Element>();
        foreach (IReadOnlyList<IProperty> row in followers)
        {
            foreach (IProperty property in row)
            {
                if ((property.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<Element>(includeSelf: true)
                    is { } element
                    && !ElementEditability.IsEditable(element, scene)
                    && !locked.Contains(element))
                {
                    locked.Add(element);
                }
            }
        }

        if (locked.Count > 0) return locked;

        foreach (IReadOnlyList<IProperty> row in followers)
            Unlink(row, time);
        scene.Inputs.Remove(input);
        return [];
    }

    // Gives the properties what they show in place of input, and removes the input when nothing else follows it. Says
    // whether it did.
    public static bool Release(Scene scene, SceneInput input, IReadOnlyList<IProperty> properties, MediaTime time)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(input);

        Unlink(properties, time);
        return FindFollowers(scene, input).Count == 0 && scene.Inputs.Remove(input);
    }

    // How many inputs of scene the properties of element follow, those of the objects nested in it as well.
    public static int CountFollowed(Scene scene, Element element)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(element);

        HashSet<Guid> holders = [.. scene.Inputs.Select(input => input.Holder.Value?.Id.Value).OfType<Guid>()];
        return holders.Count == 0
            ? 0
            : ChildObjects.Walk(element.Objects, static obj => obj is ProjectItem)
                .OfType<CoreObject>()
                .SelectMany(obj => obj.Properties)
                .Select(PropertyLinks.FindLinkedObjectId)
                .OfType<Guid>()
                .Where(holders.Contains)
                .Distinct()
                .Count();
    }

    // What property shows at time, by its keyframes, its expression, or its value.
    public static object? Evaluate(IProperty property, MediaTime time) => EvaluateProperty(property, new EvaluationContext(time));

    // Adds an input that holds what properties show at time, and their keyframes. It does not link them. rowName is what
    // the row that shows them is called, if not by the properties.
    public static SceneInput Create(Scene scene, IReadOnlyList<IProperty> properties, MediaTime time, string? rowName = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(properties);

        var owner = (EngineObject)properties[0].GetOwnerObject()!;
        var holder = (EngineObject)Activator.CreateInstance(owner.GetType())!;
        foreach (IProperty property in properties)
        {
            IProperty target = holder.Properties.First(p => p.Name == property.Name);
            IProperty shown = PropertyLinks.FindEdited(property) ?? property;
            TakeValue(shown, target, time);
        }

        var input = new SceneInput { Name = { Value = CreateName(scene, properties, rowName) } };
        foreach (IProperty property in properties)
            input.PropertyNames.Add(property.Name);
        input.Holder.Value = holder;
        scene.Inputs.Add(input);
        return input;
    }

    // Lets the properties follow input.
    public static void Link(SceneInput input, IReadOnlyList<IProperty> properties)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(properties);
        if (input.Holder.Value is not { } holder) return;

        IReadOnlyList<IProperty> valueProperties = input.GetValueProperties();
        if (valueProperties.Count != properties.Count) return;

        Guid holderId = holder.Id.Value;
        for (int i = 0; i < properties.Count; i++)
        {
            IProperty property = properties[i];
            if (property.GetPropertyAnimation() is not null)
                property.SetPropertyAnimation(null);

            s_setReference.MakeGenericMethod(property.ValueType)
                .Invoke(null, BindingFlags.DoNotWrapExceptions, null,
                    [property, holderId, valueProperties[i].Name], null);
        }
    }

    // Gives the properties what they show, and their own keyframes again, in place of the link. A link that leads nowhere
    // leaves the values they had below it.
    public static void Unlink(IReadOnlyList<IProperty> properties, MediaTime time)
    {
        ArgumentNullException.ThrowIfNull(properties);
        foreach (IProperty property in properties)
        {
            IProperty? edited = PropertyLinks.FindEdited(property);
            if (property is IExpressionProperty expressionProperty)
                expressionProperty.Expression = null;
            if (edited is not null && !ReferenceEquals(edited, property))
                TakeValue(edited, property, time);
        }
    }

    // Gives value what input shows in the placement at time, and the input's keyframes at the times at which they show there.
    // The properties in exceptProperties are left as value has them.
    public static void TakeSceneValue(SceneDrawable placement, Scene scene, SceneInput input, SceneInputValue value, MediaTime time,
        IReadOnlySet<string>? exceptProperties = null)
    {
        ArgumentNullException.ThrowIfNull(placement);
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(value);

        EvaluationContext context = placement.CreateInputContext(scene, time);
        // The keyframes of the scene count from its beginning, those of the placement from the start of its element.
        MediaTime delta = time - placement.Start - context.Time;
        foreach ((IProperty from, IProperty to) in input.GetValueProperties().Zip(value.GetValueProperties()))
        {
            if (exceptProperties?.Contains(from.Name) == true) continue;
            TakeValue(from, to, context, delta, usesOwnClock: true);
        }
    }

    // Gives value the properties that source gives for the same input, as the placement holds them, without moving their times.
    public static void TakePlacementValue(SceneInputValue source, SceneInputValue value)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(value);

        // An expression of a copied property still names the holder it came from, which the draft replaces.
        Dictionary<Guid, Guid> reboundIds = [];
        if (source.Holder.Value is { } sourceHolder && value.Holder.Value is { } targetHolder
            && sourceHolder.Id.Value != targetHolder.Id.Value)
        {
            reboundIds.Add(sourceHolder.Id.Value, targetHolder.Id.Value);
        }

        IReadOnlyList<IProperty> targets = value.GetValueProperties();
        foreach (IProperty from in source.GetValueProperties())
        {
            foreach (IProperty to in targets)
            {
                if (to.Name != from.Name || to.ValueType != from.ValueType) continue;
                TakeOwnedValue(from, to, reboundIds);
                break;
            }
        }
    }

    private static void TakeOwnedValue(IProperty from, IProperty to, IReadOnlyDictionary<Guid, Guid> reboundIds)
    {
        if (to is IExpressionProperty toExpression)
        {
            if (from is IExpressionProperty fromExpression && fromExpression.HasExpression
                && fromExpression.SerializeExpression() is { } node)
            {
                toExpression.Expression = null;
                toExpression.DeserializeExpression(RebindExpression(node, reboundIds));
            }
            else
            {
                toExpression.Expression = null;
            }

            if (toExpression.IsAnimatable)
            {
                IPropertyAnimation? animationCopy = from.GetPropertyAnimation() is { } animation
                    ? (IPropertyAnimation?)ObjectRegeneration.CopyOwnedValue(animation)
                    : null;
                to.SetPropertyAnimation(animationCopy);
            }
        }

        to.Value = ObjectRegeneration.CopyOwnedValue(from.Value);
    }

    private static JsonNode RebindExpression(JsonNode node, IReadOnlyDictionary<Guid, Guid> reboundIds)
    {
        if (reboundIds.Count == 0) return node;

        if (node is JsonValue value && value.TryGetValue(out string? text))
            return JsonValue.Create(RebindText(text, reboundIds));

        if (node is JsonObject obj)
        {
            foreach ((string key, JsonNode? child) in obj.ToArray())
            {
                if (child is null) continue;

                if (key == nameof(IReferenceExpression.ObjectId)
                    && Expression.TryReadObjectId(child, out Guid id)
                    && reboundIds.TryGetValue(id, out Guid reboundId))
                {
                    obj[key] = JsonValue.Create(reboundId);
                }
                else
                {
                    obj[key] = RebindExpression(child, reboundIds);
                }
            }
        }

        return node;
    }

    // A script names an object by the GUID written in its text.
    private static string RebindText(string text, IReadOnlyDictionary<Guid, Guid> reboundIds)
    {
        const int GuidLength = 36;
        StringBuilder? builder = null;
        int i = 0;
        while (i <= text.Length - GuidLength)
        {
            if (Guid.TryParseExact(text.AsSpan(i, GuidLength), "D", out Guid id)
                && reboundIds.TryGetValue(id, out Guid reboundId))
            {
                builder ??= new StringBuilder(text, 0, i, text.Length);
                builder.Append(reboundId.ToString("D"));
                i += GuidLength;
            }
            else
            {
                builder?.Append(text[i]);
                i++;
            }
        }

        if (builder is null) return text;

        builder.Append(text, i, text.Length - i);
        return builder.ToString();
    }

    private static void TakeValue(IProperty from, IProperty to, MediaTime time)
        => TakeValue(from, to, new EvaluationContext(time), StartOf(from) - StartOf(to));

    // usesOwnClock moves keyframes that count from the beginning of the scene they are in, whose time is another one for to.
    private static void TakeValue(
        IProperty from, IProperty to, EvaluationContext context, MediaTime delta, bool usesOwnClock = false)
    {
        if (from is IExpressionProperty { HasExpression: true })
        {
            object? value = ObjectRegeneration.CopyOwnedValue(EvaluateProperty(from, context));
            to.SetPropertyAnimation(null);
            to.Value = value;
            return;
        }

        object? valueCopy = ObjectRegeneration.CopyOwnedValue(from.Value);
        IPropertyAnimation? animationCopy = from.GetPropertyAnimation() is { } animation
            ? (IPropertyAnimation?)ObjectRegeneration.CopyOwnedValue(animation)
            : null;
        foreach (object copy in new[] { valueCopy, animationCopy }.OfType<object>())
        {
            if (usesOwnClock)
            {
                foreach (IKeyFrameAnimation keyFrames in ChildObjects.Walk(copy, static obj => obj is ProjectItem).OfType<IKeyFrameAnimation>())
                    keyFrames.UseGlobalClock.Value = false;
            }

            ElementStructureService.ShiftLocalKeyFrames(copy, delta);
        }

        to.SetPropertyAnimation(animationCopy);
        to.Value = valueCopy;
    }

    private static MediaTime StartOf(IProperty property)
        => (property.GetOwnerObject() as EngineObject)?.Start ?? MediaTime.Zero;

    private static object? EvaluateProperty(IProperty property, EvaluationContext context)
        => s_evaluate.MakeGenericMethod(property.ValueType)
            .Invoke(null, BindingFlags.DoNotWrapExceptions, null, [property, context], null);

    private static object? EvaluateProperty<T>(IProperty property, EvaluationContext context)
        => ((IExpressionProperty<T>)property).Evaluate(context);

    private static void SetReference<T>(IProperty property, Guid objectId, string propertyName)
        => ((IExpressionProperty<T>)property).Expression = new ReferenceExpression<T>(objectId, propertyName);

    // The name of the row that shows properties: the joined one's own, or the property's.
    public static string GetRowName(IReadOnlyList<IProperty> properties)
    {
        string? combinedName = properties.Count > 1
            ? properties[0].GetAttributes()?.OfType<CombinedEditorAttribute>().FirstOrDefault()?.GetName()
            : null;
        return string.IsNullOrEmpty(combinedName) ? Property.GetLocalizedName(properties[0]) : combinedName;
    }

    private static string CreateName(Scene scene, IReadOnlyList<IProperty> properties, string? rowName)
    {
        string propertyName = rowName ?? GetRowName(properties);
        string name = propertyName;
        if ((properties[0].GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<Element>(includeSelf: true)
            is { } element
            && !string.IsNullOrWhiteSpace(element.Name.Value)
            && element.Name.Value != propertyName)
        {
            name = $"{element.Name.Value} {propertyName}";
        }

        string baseName = name;
        if (scene.Inputs.Any(input => input.Name.Value == baseName))
        {
            int suffix = 2;
            while (scene.Inputs.Any(input => input.Name.Value == $"{baseName} {suffix}"))
                suffix++;
            name = $"{baseName} {suffix}";
        }

        return name;
    }
}
