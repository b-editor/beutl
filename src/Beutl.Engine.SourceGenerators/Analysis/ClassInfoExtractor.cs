using System.Collections.Immutable;
using Beutl.Engine.SourceGenerators.Models;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Beutl.Engine.SourceGenerators.Analysis;

public static class ClassInfoExtractor
{
    public static ClassInfo? TryExtract(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        if (context.Node is not ClassDeclarationSyntax classDeclaration)
        {
            return null;
        }

        if (context.SemanticModel.GetDeclaredSymbol(classDeclaration, cancellationToken) is not INamedTypeSymbol symbol)
        {
            return null;
        }

        if (KnownTypes.Resolve(context.SemanticModel.Compilation) is not { } types)
        {
            return null;
        }

        if (!TypeAnalysisHelpers.InheritsFrom(symbol, types.CoreObject))
        {
            return null;
        }

        bool isEngineObject =
            types.EngineObject is { } engineObject && TypeAnalysisHelpers.InheritsFrom(symbol, engineObject);

        // The generated declaration is top-level, so a nested CoreObject keeps the reflection scan.
        if (!isEngineObject && symbol.ContainingType is not null)
        {
            return null;
        }

        bool suppressedResourceClassGeneration =
            isEngineObject
            && TypeAnalysisHelpers.HasSuppressResourceClassGenerationAttribute(symbol, types.SuppressAttribute!);
        bool isPartial = classDeclaration.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword));

        var valueProperties = ImmutableArray.CreateBuilder<ValuePropertyInfo>();
        var objectProperties = ImmutableArray.CreateBuilder<ObjectPropertyInfo>();
        var listProperties = ImmutableArray.CreateBuilder<ListPropertyInfo>();
        var orderedProperties = ImmutableArray.CreateBuilder<object>();
        CollectResourceProperties(
            symbol,
            types,
            isEngineObject,
            valueProperties,
            objectProperties,
            listProperties,
            orderedProperties
        );

        var portProperties = ImmutableArray.CreateBuilder<NodePortPropertyInfo>();
        bool isNodeSubclass =
            isEngineObject && types.Node != null && TypeAnalysisHelpers.InheritsFrom(symbol, types.Node);

        if (isNodeSubclass && types.InputPort != null && types.OutputPort != null && types.NodeMember != null)
        {
            CollectNodePortProperties(symbol, types, portProperties);
        }

        INamedTypeSymbol? baseResourceOwner = null;
        if (
            isEngineObject
            && symbol.BaseType is INamedTypeSymbol baseType
            && TypeAnalysisHelpers.InheritsFrom(baseType, types.EngineObject!)
        )
        {
            baseResourceOwner = baseType;
        }

        return new ClassInfo(
            symbol,
            isPartial,
            isEngineObject,
            baseResourceOwner,
            valueProperties.ToImmutable(),
            objectProperties.ToImmutable(),
            listProperties.ToImmutable(),
            portProperties.ToImmutable(),
            orderedProperties.ToImmutable(),
            suppressedResourceClassGeneration
        );
    }

    private static void CollectResourceProperties(
        INamedTypeSymbol symbol,
        KnownTypes types,
        bool isEngineObject,
        ImmutableArray<ValuePropertyInfo>.Builder valueProperties,
        ImmutableArray<ObjectPropertyInfo>.Builder objectProperties,
        ImmutableArray<ListPropertyInfo>.Builder listProperties,
        ImmutableArray<object>.Builder orderedProperties
    )
    {
        foreach (ISymbol member in symbol.GetMembers())
        {
            // The members CoreObject.ScanPropertiesCore reads: public instance properties typed as IProperty.
            if (
                !TryGetOwnInstanceProperty(
                    member,
                    symbol,
                    out IPropertySymbol propertySymbol,
                    out INamedTypeSymbol namedType
                )
                || propertySymbol.DeclaredAccessibility != Accessibility.Public
                || propertySymbol.IsIndexer
                || !(
                    SymbolEqualityComparer.Default.Equals(namedType, types.IPropertyBase)
                    || namedType.AllInterfaces.Contains(types.IPropertyBase, SymbolEqualityComparer.Default)
                )
            )
            {
                continue;
            }

            if (!isEngineObject)
            {
                var scannedOnly = new ValuePropertyInfo(
                    propertySymbol.Name,
                    namedType,
                    propertySymbol.GetAttributes(),
                    true
                );
                valueProperties.Add(scannedOnly);
                orderedProperties.Add(scannedOnly);
                continue;
            }

            var excludeResource = TypeAnalysisHelpers.HasAttribute(propertySymbol, types.SuppressAttribute!);

            if (
                namedType.IsGenericType
                && (
                    SymbolEqualityComparer.Default.Equals(namedType.ConstructedFrom, types.IProperty)
                    || SymbolEqualityComparer.Default.Equals(namedType.ConstructedFrom, types.IExpressionProperty)
                )
            )
            {
                ITypeSymbol valueType = namedType.TypeArguments[0];
                ImmutableArray<AttributeData> propAttrs = propertySymbol.GetAttributes();
                if (
                    TypeAnalysisHelpers.IsEngineObjectType(valueType, types.EngineObject!)
                    && valueType is INamedTypeSymbol engineObjectType
                )
                {
                    var propInfo = new ObjectPropertyInfo(
                        propertySymbol.Name,
                        engineObjectType,
                        propAttrs,
                        excludeResource
                    );
                    objectProperties.Add(propInfo);
                    orderedProperties.Add(propInfo);
                }
                else
                {
                    var propInfo = new ValuePropertyInfo(propertySymbol.Name, valueType, propAttrs, excludeResource);
                    valueProperties.Add(propInfo);
                    orderedProperties.Add(propInfo);
                }

                continue;
            }

            if (
                namedType.IsGenericType
                && SymbolEqualityComparer.Default.Equals(namedType.ConstructedFrom, types.IListProperty)
            )
            {
                ITypeSymbol elementType = namedType.TypeArguments[0];
                ImmutableArray<AttributeData> listAttrs = propertySymbol.GetAttributes();
                if (!TypeAnalysisHelpers.IsEngineObjectType(elementType, types.EngineObject!))
                {
                    // A list of other items, like GraphModel.AllConnections, is registered without a resource.
                    var scanned = new ValuePropertyInfo(propertySymbol.Name, namedType, listAttrs, true);
                    valueProperties.Add(scanned);
                    orderedProperties.Add(scanned);
                    continue;
                }

                var propInfo = new ListPropertyInfo(propertySymbol.Name, elementType, listAttrs, excludeResource);
                listProperties.Add(propInfo);
                orderedProperties.Add(propInfo);
                continue;
            }

            // Another IProperty, like a ValueOnlyProperty<T> member, is registered without a resource.
            var other = new ValuePropertyInfo(propertySymbol.Name, namedType, propertySymbol.GetAttributes(), true);
            valueProperties.Add(other);
            orderedProperties.Add(other);
        }
    }

    private static void CollectNodePortProperties(
        INamedTypeSymbol symbol,
        KnownTypes types,
        ImmutableArray<NodePortPropertyInfo>.Builder portProperties
    )
    {
        foreach (ISymbol member in symbol.GetMembers())
        {
            if (
                !TryGetOwnInstanceProperty(
                    member,
                    symbol,
                    out IPropertySymbol propertySymbol,
                    out INamedTypeSymbol namedType
                ) || !namedType.IsGenericType
            )
                continue;
            if (TypeAnalysisHelpers.HasAttribute(propertySymbol, types.SuppressAttribute!))
                continue;

            NodePortKind? kind = GetNodePortKind(namedType.ConstructedFrom, types);

            if (kind.HasValue)
            {
                ITypeSymbol valueType = namedType.TypeArguments[0];
                portProperties.Add(new NodePortPropertyInfo(propertySymbol.Name, valueType, kind.Value));
            }
        }
    }

    private static NodePortKind? GetNodePortKind(INamedTypeSymbol constructedFrom, KnownTypes types)
    {
        if (SymbolEqualityComparer.Default.Equals(constructedFrom, types.InputPort))
            return NodePortKind.Input;
        if (SymbolEqualityComparer.Default.Equals(constructedFrom, types.OutputPort))
            return NodePortKind.Output;
        if (SymbolEqualityComparer.Default.Equals(constructedFrom, types.NodeMember))
            return NodePortKind.Item;

        return null;
    }

    private static bool TryGetOwnInstanceProperty(
        ISymbol member,
        INamedTypeSymbol owner,
        out IPropertySymbol propertySymbol,
        out INamedTypeSymbol namedType
    )
    {
        propertySymbol = null!;
        namedType = null!;

        if (member is not IPropertySymbol property)
        {
            return false;
        }

        if (!SymbolEqualityComparer.Default.Equals(property.ContainingType, owner))
        {
            return false;
        }

        if (property.IsStatic)
        {
            return false;
        }

        if (property.Type is not INamedTypeSymbol type)
        {
            return false;
        }

        propertySymbol = property;
        namedType = type;
        return true;
    }

    // The engine types are null in Beutl.Core and Beutl.Configuration, which do not reference Beutl.Engine.
    private readonly record struct KnownTypes(
        INamedTypeSymbol CoreObject,
        INamedTypeSymbol? EngineObject,
        INamedTypeSymbol IPropertyBase,
        INamedTypeSymbol IProperty,
        INamedTypeSymbol? IExpressionProperty,
        INamedTypeSymbol IListProperty,
        INamedTypeSymbol? SuppressAttribute,
        INamedTypeSymbol? InputPort,
        INamedTypeSymbol? OutputPort,
        INamedTypeSymbol? NodeMember,
        INamedTypeSymbol? Node
    )
    {
        public static KnownTypes? Resolve(Compilation compilation)
        {
            INamedTypeSymbol? coreObjectSymbol = compilation.GetTypeByMetadataName("Beutl.CoreObject");
            INamedTypeSymbol? iPropertyBaseSymbol = compilation.GetTypeByMetadataName("Beutl.IProperty");
            INamedTypeSymbol? iPropertySymbol = compilation.GetTypeByMetadataName("Beutl.IProperty`1");
            INamedTypeSymbol? iExpressionPropertySymbol = compilation.GetTypeByMetadataName(
                "Beutl.IExpressionProperty`1"
            );
            INamedTypeSymbol? iListPropertySymbol = compilation.GetTypeByMetadataName("Beutl.IListProperty`1");
            if (
                coreObjectSymbol is null
                || iPropertyBaseSymbol is null
                || iPropertySymbol is null
                || iListPropertySymbol is null
            )
            {
                return null;
            }

            INamedTypeSymbol? engineObjectSymbol = compilation.GetTypeByMetadataName("Beutl.Engine.EngineObject");
            INamedTypeSymbol? suppressAttribute = compilation.GetTypeByMetadataName(
                "Beutl.Engine.SuppressResourceClassGenerationAttribute"
            );
            if (engineObjectSymbol is not null && suppressAttribute is null)
            {
                return null;
            }

            INamedTypeSymbol? inputNodePortSymbol = compilation.GetTypeByMetadataName("Beutl.NodeGraph.InputPort`1");
            INamedTypeSymbol? outputNodePortSymbol = compilation.GetTypeByMetadataName("Beutl.NodeGraph.OutputPort`1");
            INamedTypeSymbol? nodeMemberGenericSymbol = compilation.GetTypeByMetadataName(
                "Beutl.NodeGraph.NodeMember`1"
            );
            INamedTypeSymbol? nodeSymbol = compilation.GetTypeByMetadataName("Beutl.NodeGraph.GraphNode");

            return new KnownTypes(
                coreObjectSymbol,
                engineObjectSymbol,
                iPropertyBaseSymbol,
                iPropertySymbol,
                iExpressionPropertySymbol,
                iListPropertySymbol,
                suppressAttribute,
                inputNodePortSymbol,
                outputNodePortSymbol,
                nodeMemberGenericSymbol,
                nodeSymbol
            );
        }
    }
}
