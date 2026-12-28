using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.ObjectPropertyTab.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class ObjectPropertyTabLifetimeTests
{
    // Each editor listens to its object and to the clock, so one left behind goes on working for a closed tab.
    [AvaloniaTest]
    public async Task Disposing_the_tab_disposes_the_editors_it_keeps_for_going_back()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("object-property-lifetime");
        var tab = new ObjectPropertyTabViewModel(editor);
        var editors = new List<PropertyEditorViewModel>();
        for (int i = 0; i < 2; i++)
        {
            tab.NavigateCore(new RectShape(), false, null);
            editors.AddRange(tab.ChildContext.Value!.Contexts.OfType<PropertyEditorViewModel>());
        }

        Assert.That(editors, Is.Not.Empty.And.All.Matches<PropertyEditorViewModel>(context => !context!.IsDisposed));

        tab.Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(tab.ChildContext.Value, Is.Null);
            Assert.That(editors, Has.All.Matches<PropertyEditorViewModel>(context => context!.IsDisposed));
        });
    }

    [AvaloniaTest]
    public async Task The_title_follows_what_an_element_without_a_name_holds()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("object-property-title");
        var element = new Element();
        element.Objects.Add(new RectShape());
        using var tab = new ObjectPropertyTabViewModel(editor);
        tab.NavigateCore(element, false, null);
        Assert.That(tab.Title.Value, Is.EqualTo(GraphicsStrings.RectShape));

        element.Objects[0] = new EllipseShape();
        Assert.That(tab.Title.Value, Is.EqualTo(GraphicsStrings.EllipseShape));

        element.Name.Value = "Dot";
        Assert.That(tab.Title.Value, Is.EqualTo("Dot"));
    }
}
