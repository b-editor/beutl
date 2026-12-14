using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Documents;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using TypeRegistration = Beutl.AgentToolkit.Schema.TypeRegistration;

namespace Beutl.AgentToolkit.Tests.Documents;

public sealed class SceneParameterDocumentTests
{
    private static Scene CreateSceneWithParameter(string dir, out SceneParameter parameter)
    {
        var scene = new Scene(100, 100, "Template") { Uri = new Uri(Path.Combine(dir, "Template.scene")) };
        var text = new TextBlock { Text = { Value = "Stored" } };
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(dir, "text.belm"))
        };
        element.AddObject(text);
        scene.Children.Add(element);
        parameter = new SceneParameter("title", SceneParameterValueKind.String)
            .Bind(text.Id.Value, "Text").WithDefault("Default");
        scene.Parameters.Add(parameter);
        return scene;
    }

    [Test]
    public void Read_shows_parameters_and_Write_applies_an_edited_and_a_new_one()
    {
        string dir = TestWorkspace.CreateDirectory();
        Scene scene = CreateSceneWithParameter(dir, out SceneParameter original);
        var adapter = new DocumentAdapter(TestFonts.Manager);

        JsonObject document = adapter.Read(scene);
        JsonArray parameters = document["Parameters"]!.AsArray();
        Assert.That(parameters, Has.Count.EqualTo(1));
        Assert.That((string?)parameters[0]!["ParameterName"], Is.EqualTo("title"));
        Assert.That((string?)parameters[0]!["StringValue"], Is.EqualTo("Default"));

        parameters[0]!["StringValue"] = "Changed";
        var added = (JsonObject)parameters[0]!.DeepClone();
        added.Remove("Id");
        added["ParameterName"] = "scale";
        added["StringValue"] = null;
        added["TargetObjectId"] = null;
        added["TargetPropertyName"] = null;
        parameters.Add(added);

        adapter.Write(scene, document);

        Assert.Multiple(() =>
        {
            Assert.That(scene.Parameters, Has.Count.EqualTo(2));
            Assert.That(scene.Parameters[0], Is.SameAs(original), "An entry matched by Id keeps its object.");
            Assert.That(original.StringValue.Value, Is.EqualTo("Changed"));
            Assert.That(scene.Parameters[1].ParameterName.Value, Is.EqualTo("scale"));
            Assert.That(scene.Parameters[1].TargetObjectId.Value, Is.Null);
        });

        JsonObject reread = adapter.Read(scene);
        Assert.That(reread["Parameters"]!.AsArray(), Has.Count.EqualTo(2));
        Assert.That((string?)reread["Parameters"]!.AsArray()[0]!["StringValue"], Is.EqualTo("Changed"));
    }

    [Test]
    public void Read_shows_SceneDrawable_overrides_and_Write_applies_a_change()
    {
        string dir = TestWorkspace.CreateDirectory();
        var adapter = new DocumentAdapter(TestFonts.Manager);
        var drawable = new SceneDrawable();
        drawable.ParameterOverrides.Add(SceneParameterOverride.Create("title", "Alpha"));
        drawable.ParameterOverrides.Add(SceneParameterOverride.Create("width", 42d));
        var outer = new Scene(100, 100, "Outer") { Uri = new Uri(Path.Combine(dir, "Outer.scene")) };
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(dir, "instance.belm"))
        };
        element.AddObject(drawable);
        outer.Children.Add(element);

        JsonObject document = adapter.Read(outer);
        JsonArray overrides = document["Elements"]!.AsArray()[0]!["Objects"]!.AsArray()[0]!["ParameterOverrides"]!.AsArray();
        Assert.That(overrides, Has.Count.EqualTo(2));
        Assert.That((string?)overrides[0]!["ParameterName"], Is.EqualTo("title"));

        overrides.Single(entry => (string?)entry!["ParameterName"] == "width")!["NumberValue"] = 7d;
        adapter.Write(outer, document);

        Assert.Multiple(() =>
        {
            Assert.That(drawable.ParameterOverrides, Has.Count.EqualTo(2));
            Assert.That(drawable.ParameterOverrides.Single(o => o.ParameterName.Value == "width").NumberValue.Value,
                Is.EqualTo(7d));
            Assert.That(drawable.ParameterOverrides.Single(o => o.ParameterName.Value == "title").StringValue.Value,
                Is.EqualTo("Alpha"));
        });
    }

    [Test]
    public void Schema_lists_SceneDrawable_parameter_overrides_with_their_element_type()
    {
        using LibraryService library = TypeRegistration.CreateLibraryService();
        CapabilitySchema schema = new SchemaGenerator(library).Generate(typeFilter: nameof(SceneDrawable), includeExamples: false);

        TypeDescriptor sceneDrawable = schema.Types.Single(type => type.Type == typeof(SceneDrawable).FullName);
        PropertyDescriptor overrides = sceneDrawable.Properties.Single(property => property.Name == nameof(SceneDrawable.ParameterOverrides));
        Assert.Multiple(() =>
        {
            Assert.That(overrides.ElementType, Does.Contain(nameof(SceneParameterOverride)));
            Assert.That(overrides.UsageHint, Does.Contain("GetProp"));
        });
    }
}
