extern alias BeutlAnalyzers;

using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using ScanPropertiesFromAnalyzers = BeutlAnalyzers::Beutl.Engine.SourceGenerators.Analyzers.ScanPropertiesCallAnalyzer;

namespace SourceGeneratorTest;

[TestFixture]
public sealed class BeutlAnalyzersTests
{
    private const string Stubs = """
        namespace Beutl
        {
            public interface IProperty { }
            public interface IProperty<T> : IProperty { }

            public class CoreObject
            {
                protected void ScanProperties<T>() where T : CoreObject { }
            }
        }
        """;

    private static readonly CSharpCompilation s_baseCompilation = CSharpCompilation.Create(
        "BeutlAnalyzersTest",
        [CSharpSyntaxTree.ParseText(Stubs)],
        CompilationReferences.Framework,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    private static readonly ImmutableArray<DiagnosticAnalyzer> s_analyzers = LoadAnalyzers();

    [Test]
    public void StandaloneAnalyzerAssembly_ExportsScanPropertiesAndPropertyComparisonRules()
    {
        Assembly assembly = typeof(ScanPropertiesFromAnalyzers).Assembly;
        ImmutableHashSet<string> supportedIds = s_analyzers
            .SelectMany(static a => a.SupportedDiagnostics)
            .Select(static d => d.Id)
            .ToImmutableHashSet();

        Assert.Multiple(() =>
        {
            Assert.That(assembly.GetName().Name, Is.EqualTo("Beutl.Analyzers"));
            Assert.That(supportedIds, Does.Contain("BESG006"));
            Assert.That(supportedIds, Does.Contain("BESG007"));
        });
    }

    [TestCase("", 1)]
    [TestCase("ScanProperties<Example>();", 0)]
    public void StandaloneAnalyzerAssembly_RunsBesg006OnCoreObjects(string constructorBody, int expectedCount)
    {
        string source = $$"""
            using Beutl;
            public sealed class Example : CoreObject
            {
                public Example() { {{constructorBody}} }
                public IProperty<int> Value { get; } = null!;
            }
            """;

        CSharpCompilation compilation = s_baseCompilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(source));
        Assert.That(
            compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error),
            Is.Empty,
            "the test source must compile, or the assertions below prove nothing");

        ImmutableArray<Diagnostic> diagnostics = [.. compilation
            .WithAnalyzers(s_analyzers)
            .GetAnalyzerDiagnosticsAsync()
            .GetAwaiter()
            .GetResult()
            .Where(static d => d.Id == "BESG006")];

        Assert.That(diagnostics, Has.Length.EqualTo(expectedCount));
    }

    private static ImmutableArray<DiagnosticAnalyzer> LoadAnalyzers()
    {
        Assembly assembly = typeof(ScanPropertiesFromAnalyzers).Assembly;
        return [.. assembly.GetTypes()
            .Where(static t => !t.IsAbstract
                && typeof(DiagnosticAnalyzer).IsAssignableFrom(t)
                && t.GetCustomAttribute<DiagnosticAnalyzerAttribute>() is not null)
            .Select(static t => (DiagnosticAnalyzer)Activator.CreateInstance(t)!)];
    }
}
