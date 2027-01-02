namespace SourceGeneratorTest;

/// <summary>
/// Drives <c>FallbackTypeGenerator</c>. The kept Class1.cs inputs do not implement
/// <c>Beutl.Serialization.IFallback</c>, so the baseline produces no fallback source; a dedicated
/// scenario source (a partial class implementing IFallback) exercises the actual emission path.
/// </summary>
[TestFixture]
public class FallbackTypeGeneratorTests
{
    /// <summary>
    /// Stubs for the IFallback contract the generator looks up plus a base type whose virtual
    /// members the generated fallback overrides, and a partial class implementing IFallback.
    /// </summary>
    private const string FallbackScenario = """
        namespace Beutl.Serialization
        {
            public enum FallbackReason { Unknown }

            public interface ICoreSerializationContext { }

            public interface IJsonSerializationContext
            {
                void SetJsonObject(System.Text.Json.Nodes.JsonObject json);
                System.Text.Json.Nodes.JsonObject? GetJsonObject();
            }

            public interface IFallback
            {
                System.Text.Json.Nodes.JsonObject? Json { get; set; }
                FallbackReason Reason { get; set; }
                string? ErrorMessage { get; set; }
                bool TryGetTypeName(out string? result);
            }
        }

        namespace FallbackScenario
        {
            public abstract class Serializable
            {
                public virtual void Serialize(Beutl.Serialization.ICoreSerializationContext context) { }
                public virtual void Deserialize(Beutl.Serialization.ICoreSerializationContext context) { }
            }

            public partial class FallbackObject : Serializable, Beutl.Serialization.IFallback
            {
            }

            // The generated TryGetTypeName calls Json?.TryGetDiscriminator(out result). The real engine
            // resolves Beutl.JsonHelper's JsonNode extension via an enclosing Beutl.* namespace; the
            // scenario is not under Beutl, so co-locate a matching stub to keep the emitted code compiling.
            public static class JsonDiscriminatorExtensions
            {
                public static bool TryGetDiscriminator(this System.Text.Json.Nodes.JsonNode node, out string? result)
                {
                    result = null;
                    return false;
                }
            }
        }
        """;

    [Test]
    public void IFallbackImplementer_GeneratesCompilableFallbackPartial()
    {
        GeneratorHarnessResult result = GeneratorDriverHarness.Run(FallbackScenario);

        Assert.That(result.HasSource("_Fallback.g.cs"), Is.True,
            "A partial class implementing IFallback must get a generated fallback partial.");

        string source = result.GetSource("_Fallback.g.cs");
        Assert.Multiple(() =>
        {
            Assert.That(
                result.GeneratorDiagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error),
                Is.Empty, "The generators must run without errors.");
            Assert.That(result.CompilationErrors, Is.Empty,
                "Generated fallback + Resource sources must compile against the stubs: "
                + string.Join(Environment.NewLine, result.CompilationErrors.Select(d => d.ToString())));
            Assert.That(source, Does.Contain("partial class FallbackObject : global::Beutl.Serialization.IFallback"));
            Assert.That(source, Does.Contain("public global::System.Text.Json.Nodes.JsonObject? Json"));
            Assert.That(source, Does.Contain("public global::Beutl.Serialization.FallbackReason Reason"));
            Assert.That(source, Does.Contain("public string? ErrorMessage"));
            // The serializer keeps and writes back what a fallback was read from.
            Assert.That(source, Does.Not.Contain("void Serialize("));
            Assert.That(source, Does.Not.Contain("void Deserialize("));
            Assert.That(source, Does.Contain("public bool TryGetTypeName("));
        });
    }

    [Test]
    public void IncrementalPipeline_CachesUnchangedFallbackOutputAcrossEdits()
    {
        var parseOptions = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview);
        Microsoft.CodeAnalysis.SyntaxTree tree1 = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(FallbackScenario, parseOptions);
        var compilation1 = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "FallbackIncrementalTest",
            [tree1],
            CompilationReferences.Framework,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));

        var driver = Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver.Create(
            generators: [Microsoft.CodeAnalysis.GeneratorExtensions.AsSourceGenerator(new Beutl.Engine.SourceGenerators.FallbackTypeGenerator())],
            parseOptions: parseOptions,
            driverOptions: new Microsoft.CodeAnalysis.GeneratorDriverOptions(
                disabledOutputs: Microsoft.CodeAnalysis.IncrementalGeneratorOutputKind.None,
                trackIncrementalGeneratorSteps: true));

        Microsoft.CodeAnalysis.GeneratorDriver run1 = driver.RunGenerators(compilation1);

        Microsoft.CodeAnalysis.SyntaxTree tree2 = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
            "// unrelated comment\n" + FallbackScenario,
            parseOptions);
        Microsoft.CodeAnalysis.GeneratorDriver run2 = run1.RunGenerators(compilation1.ReplaceSyntaxTree(tree1, tree2));
        Microsoft.CodeAnalysis.GeneratorRunResult stepResult = run2.GetRunResult().Results.Single();
        var reasons = stepResult.TrackedOutputSteps
            .SelectMany(static kvp => kvp.Value)
            .SelectMany(static step => step.Outputs)
            .Select(static output => output.Reason)
            .ToArray();

        Assert.That(reasons, Is.Not.Empty);
        Assert.That(reasons, Has.All.EqualTo(Microsoft.CodeAnalysis.IncrementalStepRunReason.Cached));
    }
}
