using System.Reflection;
using Beutl.Animation;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Engine.Expressions;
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
    // to objects, and none of them is an input's own value.
    public static bool CanLink(Scene? scene, IReadOnlyList<IProperty> properties)
    {
        if (scene is null || properties.Count == 0) return false;

        foreach (IProperty property in properties)
        {
            if (property is not IExpressionProperty { IsReference: false }) return false;

            if (property.GetOwnerObject() is not IHierarchical owner
                || !ReferenceEquals(owner.FindHierarchicalParent<Scene>(includeSelf: true), scene))
            {
                return false;
            }

            if (SceneInput.Find(property) is not null) return false;
        }

        return true;
    }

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

    // Adds an input that holds what properties show at time, and their keyframes. It does not link them.
    public static SceneInput Create(Scene scene, IReadOnlyList<IProperty> properties, MediaTime time)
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

        var input = new SceneInput { Name = { Value = CreateName(scene, properties) } };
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

    // Gives the properties what they show, and their own keyframes again, in place of the link.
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

    private static void TakeValue(IProperty from, IProperty to, MediaTime time)
    {
        if (from is IExpressionProperty { HasExpression: true })
        {
            object? value = ObjectRegeneration.CopyOwnedValue(EvaluateProperty(from, time));
            to.SetPropertyAnimation(null);
            to.Value = value;
            return;
        }

        object? valueCopy = ObjectRegeneration.CopyOwnedValue(from.Value);
        IPropertyAnimation? animationCopy = from.GetPropertyAnimation() is { } animation
            ? (IPropertyAnimation?)ObjectRegeneration.CopyOwnedValue(animation)
            : null;
        MediaTime delta = StartOf(from) - StartOf(to);
        if (valueCopy is not null)
            ElementStructureService.ShiftLocalKeyFrames(valueCopy, delta);
        if (animationCopy is not null)
            ElementStructureService.ShiftLocalKeyFrames(animationCopy, delta);

        to.SetPropertyAnimation(animationCopy);
        to.Value = valueCopy;
    }

    private static MediaTime StartOf(IProperty property)
        => (property.GetOwnerObject() as EngineObject)?.Start ?? MediaTime.Zero;

    private static object? EvaluateProperty(IProperty property, MediaTime time)
        => s_evaluate.MakeGenericMethod(property.ValueType)
            .Invoke(null, BindingFlags.DoNotWrapExceptions, null, [property, time], null);

    private static object? EvaluateProperty<T>(IProperty property, MediaTime time)
        => ((IExpressionProperty<T>)property).Evaluate(new EvaluationContext(time));

    private static void SetReference<T>(IProperty property, Guid objectId, string propertyName)
        => ((IExpressionProperty<T>)property).Expression = new ReferenceExpression<T>(objectId, propertyName);

    private static string CreateName(Scene scene, IReadOnlyList<IProperty> properties)
    {
        string? combinedName = properties.Count > 1
            ? properties[0].GetAttributes()?.OfType<CombinedEditorAttribute>().FirstOrDefault()?.GetName()
            : null;
        string propertyName = string.IsNullOrEmpty(combinedName)
            ? Property.GetLocalizedName(properties[0])
            : combinedName;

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
