using System.Collections.Immutable;
using System.Globalization;
using System.Text;

using Beutl.Engine.SourceGenerators.Models;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Beutl.Engine.SourceGenerators.Emit;

public static class EmitHelpers
{
    public static readonly SymbolDisplayFormat TypeDisplayFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public static string GetAccessibility(Accessibility accessibility)
    {
        return accessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            Accessibility.Protected => "protected",
            Accessibility.Private => "private",
            Accessibility.ProtectedOrInternal => "protected internal",
            Accessibility.ProtectedAndInternal => "private protected",
            _ => "internal",
        };
    }

    public static string GetTypeParameterList(INamedTypeSymbol symbol)
    {
        if (symbol.TypeParameters.Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        builder.Append('<');
        for (int i = 0; i < symbol.TypeParameters.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(EscapeIdentifier(symbol.TypeParameters[i].Name));
        }

        builder.Append('>');
        return builder.ToString();
    }

    public static string EscapeIdentifier(string identifier)
        => SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None
            || SyntaxFacts.GetContextualKeywordKind(identifier) != SyntaxKind.None
            ? "@" + identifier
            : identifier;

    public static EquatableArray<string> GetTypeParameterNames(INamedTypeSymbol symbol)
    {
        var builder = ImmutableArray.CreateBuilder<string>();
        for (INamedTypeSymbol? current = symbol; current is not null; current = current.ContainingType)
        {
            foreach (ITypeParameterSymbol tp in current.TypeParameters)
            {
                builder.Add(tp.Name);
            }
        }

        return builder.Count == 0
            ? EquatableArray<string>.Empty
            : new EquatableArray<string>(builder.ToImmutable());
    }

    public static EquatableArray<string> GetTypeConstraintClauses(INamedTypeSymbol symbol)
    {
        if (symbol.TypeParameters.Length == 0)
        {
            return EquatableArray<string>.Empty;
        }

        var result = ImmutableArray.CreateBuilder<string>();
        foreach (ITypeParameterSymbol typeParameter in symbol.TypeParameters)
        {
            var constraints = new List<string>();
            foreach (ITypeSymbol constraintType in typeParameter.ConstraintTypes)
            {
                constraints.Add(constraintType.ToDisplayString(TypeDisplayFormat));
            }

            if (typeParameter.HasUnmanagedTypeConstraint)
            {
                constraints.Add("unmanaged");
            }
            else if (typeParameter.HasValueTypeConstraint)
            {
                constraints.Add("struct");
            }
            else if (typeParameter.HasReferenceTypeConstraint)
            {
                constraints.Add("class");
            }

            if (typeParameter.HasNotNullConstraint)
            {
                constraints.Add("notnull");
            }

            if (typeParameter.HasConstructorConstraint)
            {
                constraints.Add("new()");
            }

            if (constraints.Count == 0)
            {
                continue;
            }

            var sb = new StringBuilder();
            sb.Append("where ").Append(EscapeIdentifier(typeParameter.Name)).Append(" : ");
            for (int i = 0; i < constraints.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }

                sb.Append(constraints[i]);
            }

            result.Add(sb.ToString());
        }

        return new EquatableArray<string>(result.ToImmutable());
    }

    public static EquatableArray<ContainingTypeInfo> CollectContainingTypes(
        ClassDeclarationSyntax classDeclaration,
        INamedTypeSymbol symbol)
    {
        if (symbol.ContainingType is null)
        {
            return EquatableArray<ContainingTypeInfo>.Empty;
        }

        var chain = new List<ContainingTypeInfo>();
        SyntaxNode? parentSyntax = classDeclaration.Parent;
        INamedTypeSymbol? parentSymbol = symbol.ContainingType;

        while (parentSymbol is not null)
        {
            TypeDeclarationSyntax? typeDecl = parentSyntax as TypeDeclarationSyntax;
            bool isPartial = typeDecl?.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)) ?? false;
            string keyword = typeDecl is not null
                ? GetTypeKeyword(typeDecl)
                : GetTypeKeyword(parentSymbol);
            DiagnosticLocationInfo? nonPartialLocation = !isPartial
                ? DiagnosticLocationInfo.From(typeDecl?.Identifier.GetLocation() ?? parentSymbol.Locations.FirstOrDefault())
                : null;

            chain.Add(new ContainingTypeInfo(
                keyword,
                EscapeIdentifier(parentSymbol.Name),
                GetTypeParameterList(parentSymbol),
                parentSymbol.ToDisplayString(),
                isPartial,
                nonPartialLocation));

            parentSyntax = parentSyntax?.Parent;
            parentSymbol = parentSymbol.ContainingType;
        }

        chain.Reverse();
        return new EquatableArray<ContainingTypeInfo>(chain.ToImmutableArray());
    }

    public static bool IsCanonicalBaseListDeclaration(
        INamedTypeSymbol symbol,
        ClassDeclarationSyntax classDeclaration,
        CancellationToken cancellationToken)
    {
        foreach (SyntaxReference syntaxRef in symbol.DeclaringSyntaxReferences)
        {
            if (syntaxRef.GetSyntax(cancellationToken) is ClassDeclarationSyntax decl && decl.BaseList is not null)
            {
                return syntaxRef.SyntaxTree == classDeclaration.SyntaxTree
                    && syntaxRef.Span == classDeclaration.Span;
            }
        }

        return false;
    }

    public static string ToFieldName(string propertyName)
    {
        return "_" + char.ToLowerInvariant(propertyName[0]) + propertyName.Substring(1);
    }

    public static string GetResourceTypeName(ITypeSymbol symbol)
    {
        var name = symbol.ToDisplayString(TypeDisplayFormat);
        if (name.EndsWith("?"))
        {
            return name.Substring(0, name.Length - 1) + ".Resource?";
        }
        return name + ".Resource";
    }

    public static string GetHintName(INamedTypeSymbol symbol)
        => BuildHintName(symbol, "_Resource.g.cs");

    internal static string BuildHintName(INamedTypeSymbol symbol, string suffix)
    {
        string name = symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        var sb = new StringBuilder(name.Length + 32);
        foreach (char c in name)
        {
            sb.Append(c switch
            {
                '<' or '>' or ',' or '.' or ' ' or ':' or '@' => '_',
                _ => c,
            });
        }

        sb.Append(suffix);
        return sb.ToString();
    }

    internal static string? GetNamespaceName(INamedTypeSymbol symbol)
        => symbol.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? ns.ToDisplayString()
            : null;

    internal static EquatableArray<string> ExtractEmittedAttributes(ImmutableArray<AttributeData> attributes)
    {
        if (attributes.IsDefaultOrEmpty)
        {
            return EquatableArray<string>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<string>();
        foreach (AttributeData attr in attributes)
        {
            string? code = TryEmitAttributeInstance(attr);
            if (code is not null)
            {
                builder.Add(code);
            }
        }

        return new EquatableArray<string>(builder.ToImmutable());
    }

    private static string GetTypeKeyword(TypeDeclarationSyntax syntax) => syntax switch
    {
        RecordDeclarationSyntax recordDecl when recordDecl.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) => "record struct",
        RecordDeclarationSyntax => "record",
        StructDeclarationSyntax => "struct",
        InterfaceDeclarationSyntax => "interface",
        _ => "class",
    };

    private static string GetTypeKeyword(INamedTypeSymbol symbol) => (symbol.IsRecord, symbol.TypeKind) switch
    {
        (true, TypeKind.Struct) => "record struct",
        (true, _) => "record",
        (false, TypeKind.Struct) => "struct",
        (false, TypeKind.Interface) => "interface",
        _ => "class",
    };

    private static string? TryEmitAttributeInstance(AttributeData attr)
    {
        if (attr.AttributeClass == null) return null;

        string typeName = attr.AttributeClass.ToDisplayString(TypeDisplayFormat);

        var ctorArgs = new List<string>();
        foreach (TypedConstant arg in attr.ConstructorArguments)
        {
            string? val = TryEmitTypedConstant(arg);
            if (val == null) return null;
            ctorArgs.Add(val);
        }

        var namedArgs = new List<string>();
        foreach (KeyValuePair<string, TypedConstant> kvp in attr.NamedArguments)
        {
            string? val = TryEmitTypedConstant(kvp.Value);
            if (val == null) return null;
            namedArgs.Add($"{kvp.Key} = {val}");
        }

        var sb = new StringBuilder();
        sb.Append($"new {typeName}");

        if (ctorArgs.Count > 0)
        {
            sb.Append('(');
            sb.Append(string.Join(", ", ctorArgs));
            sb.Append(')');
        }
        else if (namedArgs.Count == 0)
        {
            sb.Append("()");
        }

        if (namedArgs.Count > 0)
        {
            sb.Append(" { ");
            sb.Append(string.Join(", ", namedArgs));
            sb.Append(" }");
        }

        return sb.ToString();
    }

    private static string? TryEmitTypedConstant(TypedConstant constant)
    {
        if (constant.IsNull) return "null";

        return constant.Kind switch
        {
            TypedConstantKind.Primitive => TryEmitPrimitive(constant.Value!),
            TypedConstantKind.Enum => constant.Type != null
                ? $"({constant.Type.ToDisplayString(TypeDisplayFormat)}){constant.Value}"
                : null,
            TypedConstantKind.Type => constant.Value is ITypeSymbol typeSymbol
                ? $"typeof({typeSymbol.ToDisplayString(TypeDisplayFormat)})"
                : null,
            TypedConstantKind.Array => TryEmitArray(constant),
            _ => null
        };
    }

    private static string? TryEmitPrimitive(object value)
    {
        return value switch
        {
            string s => $"\"{EscapeString(s)}\"",
            bool b => b ? "true" : "false",
            char c => $"'{EscapeChar(c)}'",
            double d when double.IsPositiveInfinity(d) => "double.PositiveInfinity",
            double d when double.IsNegativeInfinity(d) => "double.NegativeInfinity",
            double d when double.IsNaN(d) => "double.NaN",
            double d => $"{d.ToString("R", CultureInfo.InvariantCulture)}D",
            float f when float.IsPositiveInfinity(f) => "float.PositiveInfinity",
            float f when float.IsNegativeInfinity(f) => "float.NegativeInfinity",
            float f when float.IsNaN(f) => "float.NaN",
            float f => $"{f.ToString("R", CultureInfo.InvariantCulture)}F",
            long l => $"{l}L",
            ulong ul => $"{ul}UL",
            uint ui => $"{ui}U",
            int i => $"{i}",
            short s => $"(short){s}",
            ushort us => $"(ushort){us}",
            byte b => $"(byte){b}",
            sbyte sb2 => $"(sbyte){sb2}",
            decimal dec => $"{dec.ToString(CultureInfo.InvariantCulture)}M",
            _ => value.ToString()
        };
    }

    private static string? TryEmitArray(TypedConstant constant)
    {
        if (constant.Type == null) return null;

        var elements = new List<string>();
        foreach (TypedConstant element in constant.Values)
        {
            string? val = TryEmitTypedConstant(element);
            if (val == null) return null;
            elements.Add(val);
        }

        string typeName = constant.Type.ToDisplayString(TypeDisplayFormat);
        return $"new {typeName} {{ {string.Join(", ", elements)} }}";
    }

    private static string EscapeString(string s)
    {
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
    }

    private static string EscapeChar(char c)
    {
        return c switch
        {
            '\\' => "\\\\",
            '\'' => "\\'",
            '\r' => "\\r",
            '\n' => "\\n",
            '\t' => "\\t",
            _ => c.ToString()
        };
    }
}
