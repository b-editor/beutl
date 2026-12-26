using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.AgentToolkit.Tests.Tools;

[TestFixture]
public sealed class ScriptDrawableTests
{
    private static readonly Type[] s_parameterTypes =
    [
        typeof(NumberScriptParameter),
        typeof(ColorScriptParameter),
        typeof(PointScriptParameter),
        typeof(BooleanScriptParameter),
        typeof(TextScriptParameter),
        typeof(ImageScriptParameter),
    ];

    private LibraryService _library = null!;
    private QueryTools _query = null!;

    [SetUp]
    public void SetUp()
    {
        _library = TypeRegistration.CreateLibraryService();
        _query = new QueryTools(new AgentSessionManager(), new SchemaGenerator(_library), TestFonts.Manager);
    }

    [TearDown]
    public void TearDown() => _library.Dispose();

    [Test]
    public void SchemaDescribesTheDrawableAndAllSixParameterTypes()
    {
        string typeNames = string.Join(
            ',',
            s_parameterTypes.Prepend(typeof(CSharpScriptDrawable)).Select(type => type.Name)
        );
        var result = _query.GetSchema(type: typeNames, includeExamples: true);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        CapabilitySchema schema = result.Value!;
        TypeDescriptor drawable = schema.Types.Single(type => type.Type == typeof(CSharpScriptDrawable).FullName);
        PropertyDescriptor parameters = drawable.Properties.Single(property =>
            property.Name == nameof(CSharpScriptDrawable.Parameters)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(drawable.Category, Is.EqualTo(KnownLibraryItemFormats.Drawable));
            Assert.That(
                drawable.Properties.Single(property => property.Name == nameof(CSharpScriptDrawable.Script)).UsageHint,
                Does.Contain("Canvas").And.Contain("MeasureText")
            );
            Assert.That(parameters.ElementType, Is.EqualTo(typeof(ScriptParameter).FullName));
            Assert.That(parameters.ConcreteTypes, Is.EquivalentTo(s_parameterTypes.Select(type => type.Name)));
            Assert.That(schema.Examples.Select(example => example.Name), Does.Contain("insert-script-drawable"));
            foreach (Type parameterType in s_parameterTypes)
            {
                TypeDescriptor parameter = schema.Types.Single(type => type.Type == parameterType.FullName);
                // A script finds a parameter by its name, so the schema must offer it, as a base field or a property.
                Assert.That(
                    parameter
                        .BaseFields.Select(field => field.Name)
                        .Concat(parameter.Properties.Select(property => property.Name)),
                    Does.Contain(nameof(CoreObject.Name))
                );
                PropertyDescriptor value = parameter.Properties.Single(property =>
                    property.Name == nameof(NumberScriptParameter.Value)
                );
                Assert.That(value.SupportsExpression, Is.True);
                Assert.That(value.Animatable, Is.EqualTo(parameterType != typeof(ImageScriptParameter)));
            }
        }
    }

    [Test]
    public void ExampleAppliesAsACompilableDrawableWithNamedParameters()
    {
        var result = _query.GetExamples(name: "insert-script-drawable");
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        DeclarativeExample example = result.Value!.Examples.Single();
        var scene = new Scene(640, 360, "Script drawable example");
        using var session = new AgentToolkitTestSession(scene);
        var applied = session.CreateEditTools().ApplyEdit(patch: example.Patch, schemaVersion: SchemaVersion.Current);
        Assert.That(applied.IsSuccess, Is.True, applied.Error?.Message);

        var drawable = (CSharpScriptDrawable)scene.Children.Single().Objects.Single();
        var number = (NumberScriptParameter)drawable.Parameters[0];
        var color = (ColorScriptParameter)drawable.Parameters[1];
        var validation = _query.ValidateShader(nameof(CSharpScriptDrawable), drawable.Script.Value);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(drawable.Parameters, Has.Count.EqualTo(2));
            Assert.That(drawable.Script.Value, Does.Contain("Progress"));
            Assert.That(number.Name.Value, Is.EqualTo("lineWidth"));
            Assert.That(number.Value.Value, Is.EqualTo(8));
            Assert.That(color.Name.Value, Is.EqualTo("lineColor"));
            Assert.That(color.Value.Value, Is.EqualTo(Colors.CornflowerBlue));
            Assert.That(validation.Value!.Status, Is.EqualTo("compiled"), validation.Value.Error);
        }
    }

    [TestCase("Canvas.FillRect(0, 0, Width, Height);", "compiled", null)]
    [TestCase("Canvas.UnknownMethod();", "failed", "UnknownMethod")]
    [TestCase("await System.Threading.Tasks.Task.Yield();", "failed", "synchronous")]
    public void ValidateShaderReportsDrawableCompilation(string script, string status, string? error)
    {
        var result = _query.ValidateShader(nameof(CSharpScriptDrawable), script);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Value!.Status, Is.EqualTo(status), result.Value.Error);
            if (error is null)
                Assert.That(result.Value.Error, Is.Null);
            else
                Assert.That(result.Value.Error, Does.Contain(error));
        }
    }
}
