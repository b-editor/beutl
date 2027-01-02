using Beutl.Engine.SourceGenerators.Analysis;
using Beutl.Engine.SourceGenerators.Diagnostics;
using Beutl.Engine.SourceGenerators.Emit;
using Beutl.Engine.SourceGenerators.Models;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Beutl.Engine.SourceGenerators;

[Generator]
public sealed class FallbackTypeGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<FallbackClassInfo> classDeclarations = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
                static (syntaxContext, cancellationToken) => FallbackClassAnalyzer.TryExtract(syntaxContext, cancellationToken))
            .Where(static info => info is not null)
            .Select(static (info, _) => info!.Value);

        context.RegisterSourceOutput(classDeclarations, static (productionContext, info) =>
            Execute(productionContext, info));
    }

    private static void Execute(SourceProductionContext context, FallbackClassInfo info)
    {
        if (!info.IsPartial)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.FallbackMissingPartial,
                info.NonPartialLocation?.ToLocation(),
                info.DisplayName));
            return;
        }

        foreach (ContainingTypeInfo outer in info.ContainingTypes)
        {
            if (!outer.IsPartial)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.FallbackMissingPartial,
                    outer.NonPartialLocation?.ToLocation(),
                    outer.DisplayName));
                return;
            }
        }

        string source = FallbackClassEmitter.Emit(info);
        context.AddSource(info.HintName, source);
    }
}
