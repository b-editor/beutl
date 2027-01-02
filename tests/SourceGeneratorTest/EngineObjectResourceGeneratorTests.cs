namespace SourceGeneratorTest;

/// <summary>
/// Drives <c>EngineObjectResourceGenerator</c> against the kept inputs (Class1.cs: Derived /
/// Derived2 / Derived3 : EngineObject) plus the minimal framework stubs, and asserts on the
/// generated <c>Resource</c> nested class and <c>ScanPropertiesCore</c> body.
/// </summary>
[TestFixture]
public class EngineObjectResourceGeneratorTests
{
    [Test]
    public void KeptInputs_GenerateCompilableResources()
    {
        GeneratorHarnessResult result = GeneratorDriverHarness.Run();
        string derived = result.GetSource("Derived_Resource.g.cs");
        string derived2 = result.GetSource("Derived2_Resource.g.cs");
        string derived3 = result.GetSource("Derived3_Resource.g.cs");

        // These assertions all inspect the same generated output. Run and bind it once while
        // retaining diagnostics for every contract, including the absence of fallback output.
        Assert.Multiple(() =>
        {
            Assert.That(
                result.GeneratorDiagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error),
                Is.Empty, "The generators must run without errors.");
            Assert.That(result.CompilationErrors, Is.Empty,
                "Generated Resource sources must compile against the stub inputs: "
                + string.Join(Environment.NewLine, result.CompilationErrors.Select(d => d.ToString())));
            Assert.That(result.HasSource("_Fallback.g.cs"), Is.False,
                "None of the kept Derived* inputs implement IFallback.");

            Assert.That(derived, Does.Contain("partial class Resource"));
            Assert.That(derived, Does.Contain("global::Beutl.Engine.EngineObject.Resource"));
            Assert.That(derived, Does.Contain("public float X"));
            Assert.That(derived, Does.Contain("public float Y"));
            Assert.That(derived, Does.Contain("set => _x = value;"));
            Assert.That(derived, Does.Contain("set => _y = value;"));
            Assert.That(derived, Does.Not.Contain("Version++"));
            Assert.That(derived, Does.Contain("public override void Reconcile"));
            Assert.That(derived, Does.Contain("ResourceReconciler.ReconcileValue(this, context"));
            Assert.That(derived, Does.Contain("ScanPropertiesCore"));
            Assert.That(derived, Does.Contain("yield return X;"));
            Assert.That(derived, Does.Contain("yield return Y;"));
            Assert.That(derived, Does.Contain("X.SetAttributes(\"X\", __attrs_X);"));
            Assert.That(derived, Does.Contain("Y.SetAttributes(\"Y\", __attrs_Y);"));

            Assert.That(derived, Does.Contain("public global::SourceGeneratorTest.TextAlignment TextAlignment"));
            Assert.That(derived, Does.Contain("set => _textAlignment = value;"));
            Assert.That(derived, Does.Contain(
                "ResourceReconciler.ReconcileValue(this, context, ((global::SourceGeneratorTest.Derived)obj).TextAlignment, ref _textAlignment, ref versionBumped);"));
            Assert.That(derived, Does.Contain("yield return TextAlignment;"));
            Assert.That(derived, Does.Contain("TextAlignment.SetAttributes(\"TextAlignment\", __attrs_TextAlignment);"));

            Assert.That(derived2, Does.Contain("Derived.Resource"));
            Assert.That(derived2, Does.Contain("public float Z"));
            Assert.That(derived2, Does.Contain("yield return Z;"));
            Assert.That(derived2, Does.Contain("public float W"));
            Assert.That(derived2, Does.Contain("yield return W;"));
            Assert.That(derived2, Does.Contain("VProperty.SetAttributes(\"VProperty\", __attrs_VProperty);"));

            Assert.That(derived3, Does.Contain("Child"));
            Assert.That(derived3, Does.Contain("ResourceReconciler.ReconcileChild(this, context"));
            Assert.That(derived3, Does.Contain("set => _child = value;"));
            Assert.That(derived3, Does.Contain("set => _optionalChild = value;"));
            Assert.That(derived3, Does.Contain(
                "get => _child ?? throw new global::System.InvalidOperationException"));
            Assert.That(derived3, Does.Contain("_child?.Dispose();"));
            Assert.That(derived3, Does.Contain("Items"));
            Assert.That(derived3, Does.Contain("ResourceReconciler.ReconcileChildren(this, context"));
            Assert.That(derived3, Does.Contain("foreach (var item in"));
            Assert.That(derived3, Does.Contain("item.Dispose();"));
        });
    }

    private const string CoreObjects = """
        namespace SourceGeneratorTest;

        public partial class Settings : CoreObject
        {
            public IProperty<int> Count { get; } = Beutl.Engine.Property.Create(0);

            internal IProperty<int> Internal { get; } = Beutl.Engine.Property.Create(0);
        }

        public partial class EngineType : Beutl.Engine.EngineObject
        {
            public IProperty<int> Shown { get; } = Beutl.Engine.Property.Create(0);

            internal IProperty<int> Internal { get; } = Beutl.Engine.Property.Create(0);
        }

        public class Unmarked : CoreObject
        {
            public IProperty<int> Count { get; } = Beutl.Engine.Property.Create(0);
        }

        public class Empty : CoreObject
        {
        }

        public class Outer
        {
            public partial class Nested : CoreObject
            {
                public IProperty<int> Count { get; } = Beutl.Engine.Property.Create(0);
            }
        }
        """;

    [Test]
    public void ACoreObjectThatIsNotAnEngineObject_GetsOnlyItsPropertyScan()
    {
        GeneratorHarnessResult result = GeneratorDriverHarness.Run(CoreObjects);
        string settings = result.GetSource("Settings_Properties.g.cs");
        string engine = result.GetSource("EngineType_Resource.g.cs");

        Assert.Multiple(() =>
        {
            Assert.That(result.CompilationErrors, Is.Empty,
                string.Join(Environment.NewLine, result.CompilationErrors.Select(d => d.ToString())));
            Assert.That(settings, Does.Contain("Count.SetAttributes(\"Count\", __attrs_Count);"));
            Assert.That(settings, Does.Not.Contain("Internal"));
            Assert.That(settings, Does.Not.Contain("Resource"));
            Assert.That(engine, Does.Contain("yield return Shown;"));
            Assert.That(engine, Does.Not.Contain("Internal"));
            Assert.That(result.HasSource("Empty_Properties.g.cs"), Is.False);
            Assert.That(result.HasSource("Nested_Properties.g.cs"), Is.False);
            Assert.That(
                result.GeneratorDiagnostics.Where(d => d.Id == "BESG001").Select(d => d.GetMessage()),
                Is.EqualTo(new[] { "Type 'SourceGeneratorTest.Unmarked' must be declared partial to generate its property scan" }));
        });
    }

    [Test]
    public void NestedEngineObject_InPartialOuter_GeneratesCompilableNestedPartial()
    {
        const string source = """
            namespace SourceGeneratorTest;

            public partial class PartialOuter<TOuter>
            {
                public partial class NestedEngine : Beutl.Engine.EngineObject
                {
                    public IProperty<int> Value { get; } = Beutl.Engine.Property.Create(0);
                }
            }
            """;

        GeneratorHarnessResult result = GeneratorDriverHarness.Run(source);
        string generated = result.GetSource("NestedEngine_Resource.g.cs");

        Assert.Multiple(() =>
        {
            Assert.That(
                result.GeneratorDiagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error),
                Is.Empty);
            Assert.That(result.CompilationErrors, Is.Empty,
                string.Join(Environment.NewLine, result.CompilationErrors.Select(d => d.ToString())));
            Assert.That(generated, Does.Contain("partial class PartialOuter<TOuter>"));
            Assert.That(generated, Does.Contain("    public partial class NestedEngine"));
            Assert.That(generated, Does.Contain("public new partial class Resource"));
        });
    }

    [Test]
    public void NestedEngineObject_InConstrainedGenericOuter_DoesNotShadowEnclosingTypeParameter()
    {
        const string source = """
            namespace SourceGeneratorTest;

            public partial class ConstrainedOuter<T> where T : struct
            {
                public partial class Inner : Beutl.Engine.EngineObject
                {
                    public IProperty<int> Value { get; } = Beutl.Engine.Property.Create(0);
                }
            }
            """;

        GeneratorHarnessResult result = GeneratorDriverHarness.Run(source);
        string generated = result.GetSource("Inner_Resource.g.cs");

        Assert.Multiple(() =>
        {
            Assert.That(result.CompilationErrors, Is.Empty,
                string.Join(Environment.NewLine, result.CompilationErrors.Select(d => d.ToString())));
            Assert.That(generated, Does.Contain("ScanPropertiesCore<T1>()"));
        });
    }

    [Test]
    public void NestedEngineObject_InKeywordNamedOuter_EscapesIdentifier()
    {
        const string source = """
            namespace SourceGeneratorTest;

            public partial class @event
            {
                public partial class @class : Beutl.Engine.EngineObject
                {
                    public IProperty<int> Value { get; } = Beutl.Engine.Property.Create(0);
                }
            }
            """;

        GeneratorHarnessResult result = GeneratorDriverHarness.Run(source);
        string generated = result.GetSource("class_Resource.g.cs");

        Assert.Multiple(() =>
        {
            Assert.That(result.CompilationErrors, Is.Empty,
                string.Join(Environment.NewLine, result.CompilationErrors.Select(d => d.ToString())));
            Assert.That(generated, Does.Contain("partial class @event"));
            Assert.That(generated, Does.Contain("    public partial class @class"));
        });
    }

    [Test]
    public void NestedEngineObject_InContextualKeywordNamedOuter_EscapesIdentifier()
    {
        const string source = """
            namespace SourceGeneratorTest;

            public partial class @file
            {
                public partial class @required : Beutl.Engine.EngineObject
                {
                    public IProperty<int> Value { get; } = Beutl.Engine.Property.Create(0);
                }
            }
            """;

        GeneratorHarnessResult result = GeneratorDriverHarness.Run(source);
        string generated = result.GetSource("required_Resource.g.cs");

        Assert.Multiple(() =>
        {
            Assert.That(result.CompilationErrors, Is.Empty,
                string.Join(Environment.NewLine, result.CompilationErrors.Select(d => d.ToString())));
            Assert.That(generated, Does.Contain("partial class @file"));
            Assert.That(generated, Does.Contain("    public partial class @required"));
        });
    }

    [Test]
    public void NestedEngineObject_InNonPartialOuter_ReportsDiagnosticWithoutInvalidTopLevelCode()
    {
        const string source = """
            namespace SourceGeneratorTest;

            public class NonPartialOuter
            {
                public partial class NestedEngine : Beutl.Engine.EngineObject
                {
                    public IProperty<int> Value { get; } = Beutl.Engine.Property.Create(0);
                }
            }
            """;

        GeneratorHarnessResult result = GeneratorDriverHarness.Run(source);

        Assert.Multiple(() =>
        {
            Assert.That(result.HasSource("NestedEngine_Resource.g.cs"), Is.False);
            Assert.That(
                result.GeneratorDiagnostics.Where(d => d.Id == "BESG001").Select(d => d.GetMessage()),
                Is.EqualTo(new[] { "Type 'SourceGeneratorTest.NonPartialOuter' must be declared partial to generate Resource nested classes" }));
            Assert.That(result.CompilationErrors, Is.Empty,
                string.Join(Environment.NewLine, result.CompilationErrors.Select(d => d.ToString())));
        });
    }

    [Test]
    public void SplitPartialEngineObject_WithMultipleBaseLists_EmitsSingleCompilableSource()
    {
        const string partA = """
            namespace SourceGeneratorTest;

            public partial class SplitEngine : Beutl.Engine.EngineObject
            {
                public IProperty<int> First { get; } = Beutl.Engine.Property.Create(0);
            }
            """;
        const string partB = """
            namespace SourceGeneratorTest;

            public interface IMarker { }

            public partial class SplitEngine : IMarker
            {
                public IProperty<float> Second { get; } = Beutl.Engine.Property.Create(0f);
            }
            """;

        GeneratorHarnessResult result = GeneratorDriverHarness.Run(partA, partB);
        string generated = result.GetSource("SplitEngine_Resource.g.cs");

        Assert.Multiple(() =>
        {
            Assert.That(result.CompilationErrors, Is.Empty,
                string.Join(Environment.NewLine, result.CompilationErrors.Select(d => d.ToString())));
            Assert.That(generated, Does.Contain("public int First"));
            Assert.That(generated, Does.Contain("public float Second"));
        });
    }

    [Test]
    public void IncrementalPipeline_CachesUnchangedTypesAcrossEdits()
    {
        const string typeA = """
            namespace SourceGeneratorTest;

            public partial class IncrementalA : Beutl.Engine.EngineObject
            {
                public IProperty<int> Value { get; } = Beutl.Engine.Property.Create(0);
            }
            """;
        const string typeB = """
            namespace SourceGeneratorTest;

            public partial class IncrementalB : Beutl.Engine.EngineObject
            {
                public IProperty<int> Other { get; } = Beutl.Engine.Property.Create(0);
            }
            """;

        var parseOptions = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview);
        Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation1 = CreateCompilation(parseOptions, typeA, typeB);

        var driver = Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver.Create(
            generators: [Microsoft.CodeAnalysis.GeneratorExtensions.AsSourceGenerator(new Beutl.Engine.SourceGenerators.EngineObjectResourceGenerator())],
            parseOptions: parseOptions,
            driverOptions: new Microsoft.CodeAnalysis.GeneratorDriverOptions(
                disabledOutputs: Microsoft.CodeAnalysis.IncrementalGeneratorOutputKind.None,
                trackIncrementalGeneratorSteps: true));

        Microsoft.CodeAnalysis.GeneratorDriver run1 = driver.RunGenerators(compilation1);

        // Edit only an unrelated tree (and shift lines in IncrementalA with a comment): all outputs stay cached.
        Microsoft.CodeAnalysis.SyntaxTree editedA = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
            "// leading comment\n" + typeA,
            parseOptions);
        Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation2 = compilation1.ReplaceSyntaxTree(
            compilation1.SyntaxTrees[^2],
            editedA);

        Microsoft.CodeAnalysis.GeneratorDriver run2 = run1.RunGenerators(compilation2);
        Microsoft.CodeAnalysis.GeneratorRunResult stepResult2 = run2.GetRunResult().Results.Single();
        var outputReasons2 = stepResult2.TrackedOutputSteps
            .SelectMany(static kvp => kvp.Value)
            .SelectMany(static step => step.Outputs)
            .Select(static output => output.Reason)
            .ToArray();

        Assert.That(outputReasons2, Is.Not.Empty);
        Assert.That(outputReasons2, Has.All.EqualTo(Microsoft.CodeAnalysis.IncrementalStepRunReason.Cached));

        // Now modify IncrementalA's property list: IncrementalB and the kept types must still stay cached (no .Collect()).
        Microsoft.CodeAnalysis.SyntaxTree changedA = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
            """
            namespace SourceGeneratorTest;

            public partial class IncrementalA : Beutl.Engine.EngineObject
            {
                public IProperty<int> Value { get; } = Beutl.Engine.Property.Create(0);
                public IProperty<float> Added { get; } = Beutl.Engine.Property.Create(0f);
            }
            """,
            parseOptions);
        Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation3 = compilation2.ReplaceSyntaxTree(editedA, changedA);

        Microsoft.CodeAnalysis.GeneratorDriver run3 = run2.RunGenerators(compilation3);
        Microsoft.CodeAnalysis.GeneratorRunResult stepResult3 = run3.GetRunResult().Results.Single();
        var outputReasons3 = stepResult3.TrackedOutputSteps
            .SelectMany(static kvp => kvp.Value)
            .SelectMany(static step => step.Outputs)
            .Select(static output => output.Reason)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(outputReasons3.Count(r => r == Microsoft.CodeAnalysis.IncrementalStepRunReason.Modified), Is.EqualTo(1));
            Assert.That(outputReasons3.Count(r => r == Microsoft.CodeAnalysis.IncrementalStepRunReason.Cached), Is.GreaterThanOrEqualTo(4));
        });
    }

    private static Microsoft.CodeAnalysis.CSharp.CSharpCompilation CreateCompilation(
        Microsoft.CodeAnalysis.CSharp.CSharpParseOptions parseOptions,
        params string[] extraSources)
    {
        var assembly = typeof(GeneratorDriverHarness).Assembly;
        string Read(string name)
        {
            using Stream stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        const string supplementaryStubs = """
            global using Beutl;
            namespace Beutl
            {
                public interface IListProperty<T> : IProperty, System.Collections.Generic.IList<T> { }
            }
            namespace Beutl.Engine
            {
                [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Property)]
                public sealed class SuppressResourceClassGenerationAttribute : System.Attribute { }
            }
            namespace Beutl.Validation
            {
                public interface IValidator { }
                public interface IValidator<T> : IValidator { }
            }
            """;

        var sources = new List<string>
        {
            Read("GeneratorInputs/Class1.cs"),
            Read("GeneratorInputs/EngineObject.cs"),
            Read("GeneratorInputs/IProperty.cs"),
            Read("GeneratorInputs/Property.cs"),
            Read("GeneratorInputs/CompositionContext.cs"),
            supplementaryStubs,
        };
        sources.AddRange(extraSources);

        return Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "SourceGeneratorTest.IncrementalAssembly",
            sources.Select(s => Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(s, parseOptions)),
            CompilationReferences.Framework,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
    }
}
