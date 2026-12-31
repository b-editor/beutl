using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class TargetObjectSearchHelperTests
{
    [Test]
    public void Objects_held_by_a_scene_input_or_a_placement_value_are_not_offered_as_targets()
    {
        var scene = new Scene();
        var element = new Element();
        var shape = new RectShape { Fill = { Value = new SolidColorBrush(Colors.Blue) } };
        element.AddObject(shape);
        scene.Children.Add(element);

        var holder = new RectShape { Fill = { Value = new SolidColorBrush(Colors.Red) } };
        var input = new SceneInput { Name = { Value = "Input" } };
        input.PropertyNames.Add(nameof(RectShape.Fill));
        input.Holder.Value = holder;
        scene.Inputs.Add(input);

        var placementHolder = new RectShape { Fill = { Value = new SolidColorBrush(Colors.Lime) } };
        var placement = new SceneDrawable();
        placement.InputValues.Add(new SceneInputValue { Holder = { Value = placementHolder } });
        element.AddObject(placement);

        var services = new SceneServices(scene);
        CoreObject[] shapes = TargetObjectSearchHelper.GetAvailableTargets<RectShape>(services)
            .Select(target => target.Object).ToArray();
        CoreObject[] brushes = TargetObjectSearchHelper.GetAvailableTargets<Brush>(services)
            .Select(target => target.Object).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(shapes, Is.EqualTo(new[] { shape }));
            Assert.That(brushes, Does.Contain(shape.Fill.Value)
                .And.Not.Contain(holder.Fill.Value).And.Not.Contain(placementHolder.Fill.Value));
        });
    }

    private sealed class SceneServices(Scene scene) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(Scene) ? scene : null;
    }
}
