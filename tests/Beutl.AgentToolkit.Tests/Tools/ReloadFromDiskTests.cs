using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class ReloadFromDiskTests
{
    [Test]
    public void Reload_reconciles_added_renamed_and_removed_scene_exposures()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        var shape = new RectShape();
        element.AddObject(shape);
        var width = new SceneExposedProperty
        {
            ElementId = { Value = element.Id.Value },
            ObjectId = { Value = shape.Id.Value },
            PropertyName = { Value = nameof(RectShape.Width) },
            DisplayName = { Value = "Width" }
        };
        scene.ExposedProperties.Add(width);
        CoreSerializer.StoreToUri(scene, scene.Uri!);

        Scene written = CoreSerializer.RestoreFromUri<Scene>(scene.Uri!);
        written.ExposedProperties.Single().DisplayName.Value = "Custom width";
        var height = new SceneExposedProperty
        {
            ElementId = { Value = element.Id.Value },
            ObjectId = { Value = shape.Id.Value },
            PropertyName = { Value = nameof(RectShape.Height) },
            DisplayName = { Value = "Height" }
        };
        written.ExposedProperties.Add(height);
        CoreSerializer.StoreToUri(written, written.Uri!);

        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        ToolResult<ReloadFromDiskResponse> result = tools.ReloadFromDisk();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(scene.ExposedProperties.Select(p => p.Id.Value), Is.EqualTo(new[] { width.Id.Value, height.Id.Value }));
        Assert.That(scene.ExposedProperties[0], Is.SameAs(width));
        Assert.That(width.DisplayName.Value, Is.EqualTo("Custom width"));

        // The last removal is written by omitting the optional list entirely.
        written.ExposedProperties.Clear();
        CoreSerializer.StoreToUri(written, written.Uri!);
        result = tools.ReloadFromDisk();
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(scene.ExposedProperties, Is.Empty);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        Assert.That(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).ExposedProperties, Is.Empty);

        Assert.That(session.History.Undo(), Is.True);
        Assert.That(scene.ExposedProperties.Select(p => p.Id.Value), Is.EqualTo(new[] { width.Id.Value, height.Id.Value }));
    }

    // A value saved in place of a nested object, or where there was none, is an object with an Id of its own, which the
    // open copy has never held.
    [Test]
    public void Reload_takes_nested_objects_the_files_replaced_or_added()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        var shape = new RectShape { Fill = { Value = new SolidColorBrush(Colors.Red) } };
        element.AddObject(shape);
        CoreSerializer.StoreToUri(scene, scene.Uri!);

        Scene written = CoreSerializer.RestoreFromUri<Scene>(scene.Uri!);
        var writtenShape = (RectShape)written.Children.Single().Objects.Single();
        var fill = new SolidColorBrush(Colors.Blue);
        writtenShape.Fill.Value = fill;
        writtenShape.FilterEffect.Value = new Blur();
        CoreSerializer.StoreToUri(written, written.Uri!);

        using var session = new AgentToolkitTestSession(scene);
        ToolResult<ReloadFromDiskResponse> result = session.CreateEditTools().ReloadFromDisk();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(shape.Fill.Value, Is.TypeOf<SolidColorBrush>());
            Assert.That(((SolidColorBrush)shape.Fill.Value!).Color.Value, Is.EqualTo(Colors.Blue));
            Assert.That(shape.Fill.Value!.Id.Value, Is.EqualTo(fill.Id.Value));
            Assert.That(shape.FilterEffect.Value, Is.TypeOf<Blur>());
        });
    }

    // The files may add an object and a reference to it at once, as a presenter of a brush they add. Opening them takes
    // both, and so does a reload, though the open copy holds neither before it.
    [Test]
    public void Reload_takes_a_reference_to_an_object_the_same_files_add()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        var shape = new RectShape { Fill = { Value = new SolidColorBrush(Colors.Red) } };
        element.AddObject(shape);
        CoreSerializer.StoreToUri(scene, scene.Uri!);

        Scene written = CoreSerializer.RestoreFromUri<Scene>(scene.Uri!);
        Element writtenElement = written.Children.Single();
        var shared = new SolidColorBrush(Colors.Blue);
        writtenElement.AddObject(new RectShape { Fill = { Value = shared } });
        var presenter = new BrushPresenter();
        presenter.Target.Expression = new ReferenceExpression<Brush?>(shared.Id.Value);
        ((RectShape)writtenElement.Objects[0]).Fill.Value = presenter;
        CoreSerializer.StoreToUri(written, written.Uri!);

        using var session = new AgentToolkitTestSession(scene);
        ToolResult<ReloadFromDiskResponse> result = session.CreateEditTools().ReloadFromDisk();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(element.Objects, Has.Count.EqualTo(2));
            Assert.That(shape.Fill.Value, Is.TypeOf<BrushPresenter>());
            Assert.That((((BrushPresenter)shape.Fill.Value!).Target.Expression as ReferenceExpression<Brush?>)?.ObjectId,
                Is.EqualTo(shared.Id.Value));
            Assert.That(((RectShape)element.Objects[1]).Fill.Value?.Id.Value, Is.EqualTo(shared.Id.Value));
        });
    }

    // An element another session added and saved is read from its own file, which the scene loads; a second file for it
    // would load it twice once the open copy is saved.
    [Test]
    public void Reload_keeps_the_file_of_an_element_the_files_added()
    {
        Scene scene = TestWorkspace.CreateScene();
        TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        string directory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;

        Scene written = CoreSerializer.RestoreFromUri<Scene>(scene.Uri!);
        var added = new Element { Start = { Value = MediaTime.FromSeconds(3) }, Length = { Value = MediaTime.FromSeconds(2) } };
        // The name a file session gives an element it adds.
        added.Uri = new Uri(Path.Combine(directory, $"{added.Id.Value:N}.belm"));
        added.AddObject(new RectShape());
        written.Children.Add(added);
        CoreSerializer.StoreToUri(written, written.Uri!);

        using var session = new AgentToolkitTestSession(scene);
        ToolResult<ReloadFromDiskResponse> result = session.CreateEditTools().ReloadFromDisk();
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Element reloaded = scene.Children.Single(element => element.Id.Value == added.Id.Value);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        Scene reopened = CoreSerializer.RestoreFromUri<Scene>(scene.Uri!);

        Assert.Multiple(() =>
        {
            Assert.That(reloaded.Uri!.LocalPath, Is.EqualTo(added.Uri!.LocalPath));
            Assert.That(Directory.GetFiles(directory, "*.belm"), Has.Length.EqualTo(2));
            Assert.That(reopened.Children.Count(element => element.Id.Value == added.Id.Value), Is.EqualTo(1));
        });

        Assert.That(session.History.Undo(), Is.True);
        CoreSerializer.StoreToUri(scene, scene.Uri!);

        Assert.That(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Children.Select(element => element.Id.Value),
            Has.No.Member(added.Id.Value), "Undo takes the element out of the scene that is saved next.");
    }
}
