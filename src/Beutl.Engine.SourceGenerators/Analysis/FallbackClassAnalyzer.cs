using System.Collections.Immutable;
using System.Text;

using Beutl.Engine.SourceGenerators.Emit;
using Beutl.Engine.SourceGenerators.Models;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Beutl.Engine.SourceGenerators.Analysis;

public readonly record struct FallbackClassInfo(
    string HintName,
    string? NamespaceName,
    string TypeName,
    string DisplayName,
    string TypeParameterList,
    EquatableArray<ContainingTypeInfo> ContainingTypes,
    bool IsPartial,
    DiagnosticLocationInfo? NonPartialLocation,
    EquatableArray<AbstractMethodInfo> AbstractMethods,
    EquatableArray<AbstractMethodInfo> ResourceAbstractMethods);

public readonly record struct AbstractMethodInfo(
    string Accessibility,
    string ReturnTypeDisplay,
    string Name,
    string ParameterList);

public static class FallbackClassAnalyzer
{
    public static FallbackClassInfo? TryExtract(GeneratorSyntaxContext context, CancellationToken cancellationToken)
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

        INamedTypeSymbol? iFallbackSymbol = context.SemanticModel.Compilation
            .GetTypeByMetadataName("Beutl.Serialization.IFallback");

        if (iFallbackSymbol is null)
        {
            return null;
        }

        bool implementsIFallback = symbol.AllInterfaces
            .Any(iface => SymbolEqualityComparer.Default.Equals(iface, iFallbackSymbol));

        if (!implementsIFallback)
        {
            return null;
        }

        bool isPartial = classDeclaration.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword));

        EquatableArray<AbstractMethodInfo> abstractMethods = CollectUnimplementedAbstractMethods(symbol);
        EquatableArray<AbstractMethodInfo> resourceAbstractMethods = CollectResourceAbstractMethods(symbol);
        EquatableArray<ContainingTypeInfo> containingTypes = EmitHelpers.CollectContainingTypes(classDeclaration, symbol);
        DiagnosticLocationInfo? nonPartialLocation = !isPartial
            ? DiagnosticLocationInfo.From(classDeclaration.Identifier.GetLocation())
            : null;

        return new FallbackClassInfo(
            HintName: EmitHelpers.BuildHintName(symbol, "_Fallback.g.cs"),
            NamespaceName: EmitHelpers.GetNamespaceName(symbol),
            TypeName: EmitHelpers.EscapeIdentifier(symbol.Name),
            DisplayName: symbol.ToDisplayString(),
            TypeParameterList: EmitHelpers.GetTypeParameterList(symbol),
            ContainingTypes: containingTypes,
            IsPartial: isPartial,
            NonPartialLocation: nonPartialLocation,
            AbstractMethods: abstractMethods,
            ResourceAbstractMethods: resourceAbstractMethods);
    }

    private static EquatableArray<AbstractMethodInfo> CollectUnimplementedAbstractMethods(INamedTypeSymbol symbol)
    {
        var result = ImmutableArray.CreateBuilder<AbstractMethodInfo>();

        var abstractMethods = new Dictionary<string, IMethodSymbol>();
        for (INamedTypeSymbol? current = symbol.BaseType; current is not null; current = current.BaseType)
        {
            foreach (IMethodSymbol method in current.GetMembers()
                .OfType<IMethodSymbol>()
                .Where(IsAbstractOrdinaryInstance))
            {
                string key = GetMethodSignatureKey(method);
                if (!abstractMethods.ContainsKey(key))
                {
                    abstractMethods[key] = method;
                }
            }
        }

        foreach (string key in symbol.GetMembers()
            .OfType<IMethodSymbol>()
            .Where(IsOrdinaryOverride)
            .Select(GetMethodSignatureKey))
        {
            abstractMethods.Remove(key);
        }

        foreach (KeyValuePair<string, IMethodSymbol> kvp in abstractMethods)
        {
            result.Add(CreateMethodInfo(kvp.Value));
        }

        return new EquatableArray<AbstractMethodInfo>(result.ToImmutable());
    }

    private static EquatableArray<AbstractMethodInfo> CollectResourceAbstractMethods(INamedTypeSymbol symbol)
    {
        var methods = new List<(string Key, IMethodSymbol Method)>();

        for (INamedTypeSymbol? current = symbol.BaseType; current is not null; current = current.BaseType)
        {
            foreach (INamedTypeSymbol nestedType in current.GetTypeMembers("Resource"))
            {
                foreach (IMethodSymbol method in nestedType.GetMembers()
                    .OfType<IMethodSymbol>()
                    .Where(IsAbstractOrdinaryInstance))
                {
                    methods.Add((GetMethodSignatureKey(method), method));
                }
            }
        }

        foreach (INamedTypeSymbol nestedType in symbol.GetTypeMembers("Resource"))
        {
            foreach (string key in nestedType.GetMembers()
                .OfType<IMethodSymbol>()
                .Where(IsOrdinaryOverride)
                .Select(GetMethodSignatureKey))
            {
                methods.RemoveAll(item => item.Key == key);
            }
        }

        var result = ImmutableArray.CreateBuilder<AbstractMethodInfo>(methods.Count);
        foreach ((_, IMethodSymbol method) in methods)
        {
            result.Add(CreateMethodInfo(method));
        }

        return new EquatableArray<AbstractMethodInfo>(result.MoveToImmutable());
    }

    private static AbstractMethodInfo CreateMethodInfo(IMethodSymbol method)
    {
        string accessibility = EmitHelpers.GetAccessibility(method.DeclaredAccessibility);
        string returnType = method.ReturnsVoid
            ? "void"
            : method.ReturnType.ToDisplayString(EmitHelpers.TypeDisplayFormat);

        var paramList = new StringBuilder();
        for (int i = 0; i < method.Parameters.Length; i++)
        {
            if (i > 0)
            {
                paramList.Append(", ");
            }

            IParameterSymbol param = method.Parameters[i];
            string paramType = ResolveParameterType(param.Type, method.ContainingType);

            if (param.RefKind == RefKind.Ref)
                paramList.Append("ref ");
            else if (param.RefKind == RefKind.Out)
                paramList.Append("out ");
            else if (param.RefKind == RefKind.In)
                paramList.Append("in ");

            paramList.Append(paramType);
            paramList.Append(' ');
            paramList.Append(param.Name);
        }

        return new AbstractMethodInfo(accessibility, returnType, method.Name, paramList.ToString());
    }

    /// <summary>
    /// Resolves the display string for a parameter type, handling the case where
    /// a nested "Resource" type resolves to an ancestor's Resource (e.g., EngineObject.Resource)
    /// because the actual Resource type for the method's containing type is generated by another
    /// source generator and not yet visible in the semantic model.
    /// </summary>
    private static string ResolveParameterType(ITypeSymbol paramType, INamedTypeSymbol methodContainingType)
    {
        if (paramType is INamedTypeSymbol namedType
            && namedType.Name == "Resource"
            && namedType.ContainingType is INamedTypeSymbol resourceOwner
            && !SymbolEqualityComparer.Default.Equals(resourceOwner, methodContainingType))
        {
            if (TypeAnalysisHelpers.InheritsFrom(methodContainingType, resourceOwner))
            {
                string containingTypeDisplay = methodContainingType.ToDisplayString(EmitHelpers.TypeDisplayFormat);
                return $"{containingTypeDisplay}.Resource";
            }
        }

        return paramType.ToDisplayString(EmitHelpers.TypeDisplayFormat);
    }

    private static bool IsAbstractOrdinaryInstance(IMethodSymbol method)
        => method is { IsAbstract: true, MethodKind: MethodKind.Ordinary, IsStatic: false };

    private static bool IsOrdinaryOverride(IMethodSymbol method)
        => method is { IsOverride: true, MethodKind: MethodKind.Ordinary };

    private static string GetMethodSignatureKey(IMethodSymbol method)
    {
        var parts = new List<string> { method.Name };
        foreach (IParameterSymbol param in method.Parameters)
        {
            parts.Add(param.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        }

        return string.Join("|", parts);
    }
}
