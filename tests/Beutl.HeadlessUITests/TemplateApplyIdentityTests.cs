using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.PropertyAdapters;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class TemplateApplyIdentityTests
{
    [AvaloniaTest]
    public void A_template_applied_twice_from_the_property_editor_makes_objects_with_their_own_ids()
    {
        var saved = new LinearGradientBrush();
        saved.GradientStops.AddRange([new GradientStop(Colors.Red, 0), new GradientStop(Colors.Blue, 1)]);
        ObjectTemplateItem template = ObjectTemplateItem.CreateFromInstance(saved, "Template");

        Brush first = Apply(template);
        Brush second = Apply(template);

        Guid[] ids = [.. Ids(saved), .. Ids(first), .. Ids(second)];
        Assert.That(ids, Has.Length.EqualTo(9));
        Assert.That(ids, Is.Unique);

        static IEnumerable<Guid> Ids(Brush brush) =>
            [brush.Id.Value, .. ((GradientBrush)brush).GradientStops.Select(stop => stop.Id.Value)];
    }

    private static Brush Apply(ObjectTemplateItem template)
    {
        var shape = new RectShape();
        using var history = new HistoryScope(shape);
        using var viewModel = new BrushEditorViewModel(
            new SimplePropertyAdapter<Brush?>((SimpleProperty<Brush?>)shape.Fill, shape)
        );
        viewModel.Accept(ServiceVisitor.For(history.History));

        Assert.That(viewModel.ApplyTemplate(template), Is.True);
        return viewModel.Value.Value!;
    }
}
