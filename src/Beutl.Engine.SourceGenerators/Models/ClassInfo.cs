namespace Beutl.Engine.SourceGenerators.Models;

// A CoreObject that is not an EngineObject gets only its property scan, and only when it declares properties.
public readonly record struct ClassInfo(
    string HintName,
    string? NamespaceName,
    string TypeName,
    string DisplayName,
    string CurrentTypeDisplay,
    string Accessibility,
    string TypeParameterList,
    EquatableArray<string> TypeParameterNames,
    EquatableArray<string> TypeConstraintClauses,
    EquatableArray<ContainingTypeInfo> ContainingTypes,
    bool IsPartial,
    DiagnosticLocationInfo? NonPartialLocation,
    bool IsEngineObject,
    bool IsAbstract,
    bool IsDrawable,
    string? BaseResourceOwnerDisplay,
    EquatableArray<ValuePropertyInfo> ValueProperties,
    EquatableArray<ObjectPropertyInfo> ObjectProperties,
    EquatableArray<ListPropertyInfo> ListProperties,
    EquatableArray<NodePortPropertyInfo> NodePortProperties,
    EquatableArray<ScannedPropertyInfo> OrderedProperties,
    bool SuppressedResourceGeneration)
{
    public bool ShouldGenerate()
    {
        if (!IsEngineObject)
            return !OrderedProperties.IsEmpty;

        return !SuppressedResourceGeneration
            || !OrderedProperties.IsEmpty
            || NodePortProperties.Length > 0;
    }
}

public readonly record struct ScannedPropertyInfo(
    string Name,
    EquatableArray<string> EmittedAttributes);

public readonly record struct ValuePropertyInfo(
    string Name,
    string ValueTypeDisplay,
    EquatableArray<string> EmittedAttributes,
    bool ExcludeFromResource);

public readonly record struct ObjectPropertyInfo(
    string Name,
    string ResourceTypeName,
    bool IsNullable,
    EquatableArray<string> EmittedAttributes,
    bool ExcludeFromResource);

public readonly record struct ListPropertyInfo(
    string Name,
    string ElementResourceTypeName,
    EquatableArray<string> EmittedAttributes,
    bool ExcludeFromResource);

public enum NodePortKind
{
    Input,
    Output,
    Item
}

public readonly record struct NodePortPropertyInfo(
    string Name,
    string ValueTypeDisplay,
    NodePortKind Kind);
