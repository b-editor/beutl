using System.Collections.Immutable;

using Beutl.Engine.SourceGenerators.Emit;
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

        if (!EmitHelpers.IsCanonicalBaseListDeclaration(symbol, classDeclaration, cancellationToken))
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

        bool isEngineObject = types.EngineObject is { } engineObject && TypeAnalysisHelpers.InheritsFrom(symbol, engineObject);

        // Nested non-EngineObject CoreObjects keep the reflection scan.
        if (!isEngineObject && symbol.ContainingType is not null)
        {
            return null;
        }

        bool suppressedResourceClassGeneration = isEngineObject
            && TypeAnalysisHelpers.HasSuppressResourceClassGenerationAttribute(symbol, types.SuppressAttribute!);
        bool isPartial = classDeclaration.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword));

        var valueProperties = ImmutableArray.CreateBuilder<ValuePropertyInfo>();
        var objectProperties = ImmutableArray.CreateBuilder<ObjectPropertyInfo>();
        var listProperties = ImmutableArray.CreateBuilder<ListPropertyInfo>();
        var orderedProperties = ImmutableArray.CreateBuilder<ScannedPropertyInfo>();
        CollectResourceProperties(symbol, types, isEngineObject, valueProperties, objectProperties, listProperties, orderedProperties);

        var portProperties = ImmutableArray.CreateBuilder<NodePortPropertyInfo>();
        bool isNodeSubclass = isEngineObject && types.Node != null && TypeAnalysisHelpers.InheritsFrom(symbol, types.Node);

        if (isNodeSubclass && types.InputPort != null && types.OutputPort != null && types.NodeMember != null)
        {
            CollectNodePortProperties(symbol, types, portProperties);
        }

        string? baseResourceOwnerDisplay = null;
        if (isEngineObject
            && symbol.BaseType is INamedTypeSymbol baseType
            && TypeAnalysisHelpers.InheritsFrom(baseType, types.EngineObject!))
        {
            baseResourceOwnerDisplay = baseType.ToDisplayString(EmitHelpers.TypeDisplayFormat);
        }

        string hintName = isEngineObject
            ? EmitHelpers.GetHintName(symbol)
            : EmitHelpers.BuildHintName(symbol, "_Properties.g.cs");

        EquatableArray<ContainingTypeInfo> containingTypes = EmitHelpers.CollectContainingTypes(classDeclaration, symbol);
        DiagnosticLocationInfo? nonPartialLocation = !isPartial && !suppressedResourceClassGeneration
            ? DiagnosticLocationInfo.From(classDeclaration.Identifier.GetLocation())
            : null;

        return new ClassInfo(
            HintName: hintName,
            NamespaceName: EmitHelpers.GetNamespaceName(symbol),
            TypeName: EmitHelpers.EscapeIdentifier(symbol.Name),
            DisplayName: symbol.ToDisplayString(),
            CurrentTypeDisplay: symbol.ToDisplayString(EmitHelpers.TypeDisplayFormat),
            Accessibility: EmitHelpers.GetAccessibility(symbol.DeclaredAccessibility),
            TypeParameterList: EmitHelpers.GetTypeParameterList(symbol),
            TypeParameterNames: EmitHelpers.GetTypeParameterNames(symbol),
            TypeConstraintClauses: EmitHelpers.GetTypeConstraintClauses(symbol),
            ContainingTypes: containingTypes,
            IsPartial: isPartial,
            NonPartialLocation: nonPartialLocation,
            IsEngineObject: isEngineObject,
            IsAbstract: symbol.IsAbstract,
            IsDrawable: isEngineObject && IsDrawableType(symbol),
            BaseResourceOwnerDisplay: baseResourceOwnerDisplay,
            ValueProperties: new EquatableArray<ValuePropertyInfo>(valueProperties.ToImmutable()),
            ObjectProperties: new EquatableArray<ObjectPropertyInfo>(objectProperties.ToImmutable()),
            ListProperties: new EquatableArray<ListPropertyInfo>(listProperties.ToImmutable()),
            NodePortProperties: new EquatableArray<NodePortPropertyInfo>(portProperties.ToImmutable()),
            OrderedProperties: new EquatableArray<ScannedPropertyInfo>(orderedProperties.ToImmutable()),
            SuppressedResourceGeneration: suppressedResourceClassGeneration);
    }

    private static bool IsDrawableType(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current != null; current = current.BaseType)
        {
            if (current.ToDisplayString() == "Beutl.Graphics.Drawable")
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectResourceProperties(
        INamedTypeSymbol symbol,
        KnownTypes types,
        bool isEngineObject,
        ImmutableArray<ValuePropertyInfo>.Builder valueProperties,
        ImmutableArray<ObjectPropertyInfo>.Builder objectProperties,
        ImmutableArray<ListPropertyInfo>.Builder listProperties,
        ImmutableArray<ScannedPropertyInfo>.Builder orderedProperties)
    {
        foreach (ISymbol member in symbol.GetMembers())
        {
            // The members CoreObject.ScanPropertiesCore reads: public instance properties typed as IProperty.
            if (!TryGetOwnInstanceProperty(member, symbol, out IPropertySymbol propertySymbol, out INamedTypeSymbol namedType)
                || propertySymbol.DeclaredAccessibility != Accessibility.Public
                || propertySymbol.IsIndexer
                || !(SymbolEqualityComparer.Default.Equals(namedType, types.IPropertyBase)
                     || namedType.AllInterfaces.Contains(types.IPropertyBase, SymbolEqualityComparer.Default)))
            {
                continue;
            }

            EquatableArray<string> emittedAttributes = EmitHelpers.ExtractEmittedAttributes(propertySymbol.GetAttributes());

            if (!isEngineObject)
            {
                var scannedOnly = new ValuePropertyInfo(
                    propertySymbol.Name,
                    namedType.ToDisplayString(EmitHelpers.TypeDisplayFormat),
                    emittedAttributes,
                    ExcludeFromResource: true);
                valueProperties.Add(scannedOnly);
                orderedProperties.Add(new ScannedPropertyInfo(propertySymbol.Name, emittedAttributes));
                continue;
            }

            bool excludeResource = TypeAnalysisHelpers.HasAttribute(propertySymbol, types.SuppressAttribute!);

            if (namedType.IsGenericType
                && (SymbolEqualityComparer.Default.Equals(namedType.ConstructedFrom, types.IProperty)
                    || SymbolEqualityComparer.Default.Equals(namedType.ConstructedFrom, types.IExpressionProperty)))
            {
                ITypeSymbol valueType = namedType.TypeArguments[0];
                if (TypeAnalysisHelpers.IsEngineObjectType(valueType, types.EngineObject!) && valueType is INamedTypeSymbol engineObjectType)
                {
                    var propInfo = new ObjectPropertyInfo(
                        propertySymbol.Name,
                        EmitHelpers.GetResourceTypeName(engineObjectType),
                        engineObjectType.NullableAnnotation == NullableAnnotation.Annotated,
                        emittedAttributes,
                        excludeResource);
                    objectProperties.Add(propInfo);
                    orderedProperties.Add(new ScannedPropertyInfo(propertySymbol.Name, emittedAttributes));
                }
                else
                {
                    var propInfo = new ValuePropertyInfo(
                        propertySymbol.Name,
                        valueType.ToDisplayString(EmitHelpers.TypeDisplayFormat),
                        emittedAttributes,
                        excludeResource);
                    valueProperties.Add(propInfo);
                    orderedProperties.Add(new ScannedPropertyInfo(propertySymbol.Name, emittedAttributes));
                }

                continue;
            }

            if (namedType.IsGenericType && SymbolEqualityComparer.Default.Equals(namedType.ConstructedFrom, types.IListProperty))
            {
                ITypeSymbol elementType = namedType.TypeArguments[0];
                if (!TypeAnalysisHelpers.IsEngineObjectType(elementType, types.EngineObject!))
                {
                    // A list of other items, like GraphModel.AllConnections, is registered without a resource.
                    var scanned = new ValuePropertyInfo(
                        propertySymbol.Name,
                        namedType.ToDisplayString(EmitHelpers.TypeDisplayFormat),
                        emittedAttributes,
                        ExcludeFromResource: true);
                    valueProperties.Add(scanned);
                    orderedProperties.Add(new ScannedPropertyInfo(propertySymbol.Name, emittedAttributes));
                    continue;
                }

                var propInfo = new ListPropertyInfo(
                    propertySymbol.Name,
                    EmitHelpers.GetResourceTypeName(elementType),
                    emittedAttributes,
                    excludeResource);
                listProperties.Add(propInfo);
                orderedProperties.Add(new ScannedPropertyInfo(propertySymbol.Name, emittedAttributes));
                continue;
            }

            // Another IProperty, like a ValueOnlyProperty<T> member, is registered without a resource.
            var other = new ValuePropertyInfo(
                propertySymbol.Name,
                namedType.ToDisplayString(EmitHelpers.TypeDisplayFormat),
                emittedAttributes,
                ExcludeFromResource: true);
            valueProperties.Add(other);
            orderedProperties.Add(new ScannedPropertyInfo(propertySymbol.Name, emittedAttributes));
        }
    }

    private static void CollectNodePortProperties(
        INamedTypeSymbol symbol,
        KnownTypes types,
        ImmutableArray<NodePortPropertyInfo>.Builder portProperties)
    {
        foreach (ISymbol member in symbol.GetMembers())
        {
            if (!TryGetOwnInstanceProperty(member, symbol, out IPropertySymbol propertySymbol, out INamedTypeSymbol namedType)
                || !namedType.IsGenericType)
                continue;
            if (TypeAnalysisHelpers.HasAttribute(propertySymbol, types.SuppressAttribute!))
                continue;

            NodePortKind? kind = GetNodePortKind(namedType.ConstructedFrom, types);

            if (kind.HasValue)
            {
                ITypeSymbol valueType = namedType.TypeArguments[0];
                portProperties.Add(new NodePortPropertyInfo(
                    propertySymbol.Name,
                    valueType.ToDisplayString(EmitHelpers.TypeDisplayFormat),
                    kind.Value));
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
        ISymbol member, INamedTypeSymbol owner, out IPropertySymbol propertySymbol, out INamedTypeSymbol namedType)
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
        INamedTypeSymbol? Node)
    {
        public static KnownTypes? Resolve(Compilation compilation)
        {
            INamedTypeSymbol? coreObjectSymbol = compilation.GetTypeByMetadataName("Beutl.CoreObject");
            INamedTypeSymbol? iPropertyBaseSymbol = compilation.GetTypeByMetadataName("Beutl.IProperty");
            INamedTypeSymbol? iPropertySymbol = compilation.GetTypeByMetadataName("Beutl.IProperty`1");
            INamedTypeSymbol? iExpressionPropertySymbol = compilation.GetTypeByMetadataName("Beutl.IExpressionProperty`1");
            INamedTypeSymbol? iListPropertySymbol = compilation.GetTypeByMetadataName("Beutl.IListProperty`1");
            if (coreObjectSymbol is null || iPropertyBaseSymbol is null || iPropertySymbol is null || iListPropertySymbol is null)
            {
                return null;
            }

            INamedTypeSymbol? engineObjectSymbol = compilation.GetTypeByMetadataName("Beutl.Engine.EngineObject");
            INamedTypeSymbol? suppressAttribute = compilation.GetTypeByMetadataName("Beutl.Engine.SuppressResourceClassGenerationAttribute");
            if (engineObjectSymbol is not null && suppressAttribute is null)
            {
                return null;
            }

            INamedTypeSymbol? inputNodePortSymbol = compilation.GetTypeByMetadataName("Beutl.NodeGraph.InputPort`1");
            INamedTypeSymbol? outputNodePortSymbol = compilation.GetTypeByMetadataName("Beutl.NodeGraph.OutputPort`1");
            INamedTypeSymbol? nodeMemberGenericSymbol = compilation.GetTypeByMetadataName("Beutl.NodeGraph.NodeMember`1");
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
                nodeSymbol);
        }
    }
}
