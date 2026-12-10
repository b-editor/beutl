using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class ReloadFromDiskTests
{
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
}
