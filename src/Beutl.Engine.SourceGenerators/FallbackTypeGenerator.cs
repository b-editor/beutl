using System.Collections.Immutable;
using Beutl.Engine.SourceGenerators.Analysis;
using Beutl.Engine.SourceGenerators.Diagnostics;
using Beutl.Engine.SourceGenerators.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Beutl.Engine.SourceGenerators;

[Generator]
public sealed class FallbackTypeGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var classDeclarations = context
            .SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
                static (syntaxContext, cancellationToken) =>
                    FallbackClassAnalyzer.TryExtract(syntaxContext, cancellationToken)
            )
            .Where(static info => info is not null)
            .Select(static (info, _) => info!.Value);

        context.RegisterSourceOutput(classDeclarations.Collect(), static (productionContext, classes) =>
            Execute(productionContext, classes)
        );
    }

    private static void Execute(SourceProductionContext context, ImmutableArray<FallbackClassInfo> classes)
    {
        if (classes.IsDefaultOrEmpty)
        {
            return;
        }

        var processed = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

        foreach (FallbackClassInfo info in classes)
        {
            if (!processed.Add(info.Symbol))
            {
                continue;
            }

            if (!info.IsPartial)
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        DiagnosticDescriptors.FallbackMissingPartial,
                        info.Symbol.Locations.FirstOrDefault(),
                        info.Symbol.ToDisplayString()
                    )
                );
                continue;
            }

            string source = FallbackClassEmitter.Emit(info);
            string hintName = EmitHelpers.BuildHintName(info.Symbol, "_Fallback.g.cs");
            context.AddSource(hintName, source);
        }
    }
}
