using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using RectShape = Beutl.Graphics.Shapes.RectShape;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// An element has one object that it is about, which the element and the list of all its properties agree on.
public sealed partial class ElementPanelTests
{
    private static async Task<EngineObjectPropertyView> ListRowAsync(Panel_ panel, EngineObject obj)
    {
        panel.Tab.ShowsAllProperties.Value = true;
        await panel.RestAsync();
        return panel.View.GetVisualDescendants().OfType<EngineObjectPropertyView>()
            .Single(view => view.DataContext is EngineObjectPropertyViewModel item && ReferenceEquals(item.Model, obj));
    }

    [AvaloniaTest]
    public async Task What_is_dropped_on_an_object_of_a_group_in_the_list_goes_into_the_group_as_an_element()
    {
        using Panel_ panel = await OpenGroupAsync(() => new DrawableGroup(), () => new TextBlock());
        EngineObjectPropertyView row = await ListRowAsync(panel, panel.Element.Objects.OfType<DrawableGroup>().Single());
        using var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(typeof(EllipseShape))));

        row.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, transfer, row, default, KeyModifiers.None));
        await HeadlessTestHelpers.WaitUntilAsync(() => panel.EditorContext.Scene.Children.Count == 3);

        Element added = panel.EditorContext.Scene.Children.Single(element => element.Objects is [EllipseShape]);
        Assert.Multiple(() =>
        {
            Assert.That(panel.Element.Objects.Select(obj => obj.GetType()), Is.EqualTo(new[] { typeof(PortalObject), typeof(DrawableGroup) }));
            Assert.That(GroupElement.Of(panel.Element)!.Value.Holds(added), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Removing_the_only_object_in_the_list_removes_the_element_and_keeps_what_a_group_held()
    {
        using Panel_ panel = await OpenGroupAsync(() => new DrawableGroup(), () => new TextBlock());
        EngineObjectPropertyView row = await ListRowAsync(panel, panel.Element.Objects.OfType<DrawableGroup>().Single());

        row.Remove_Click(null, new RoutedEventArgs());
        HeadlessTestHelpers.Settle();
        Assert.That(panel.EditorContext.Scene.Children, Is.EqualTo(new[] { panel.Elements[1] }));

        panel.History.Undo();
        Assert.That(panel.EditorContext.Scene.Children, Is.EquivalentTo(panel.Elements));
    }

    [AvaloniaTest]
    public async Task Removing_an_object_of_several_elements_keeps_those_that_have_another()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape(), () => new RectShape());
        var ellipse = new EllipseShape();
        panel.Elements[1].Objects.Add(ellipse);
        panel.History.Commit("test setup");
        await HeadlessTestHelpers.WaitUntilAsync(() => panel.Tab.MultipleElements.Value is not null);
        int undoCount = panel.History.UndoCount;

        panel.Tab.Items[0].Remove();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(panel.EditorContext.Scene.Children, Is.EqualTo(new[] { panel.Elements[1] }));
            Assert.That(panel.Elements[1].Objects, Is.EqualTo(new[] { ellipse }));
            Assert.That(panel.History.UndoCount, Is.EqualTo(undoCount + 1));
        });
    }

    [AvaloniaTest]
    public async Task The_eye_in_the_list_and_the_one_on_the_timeline_say_and_do_the_same()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        ElementViewModel onTimeline = panel.EditorContext.FindToolTab<TimelineTabViewModel>()!.GetViewModelFor(panel.Element);
        EngineObject shape = panel.Object;
        ToggleButton eye = (await ListRowAsync(panel, shape)).FindControl<ToggleButton>("VisibilityButton")!;

        HeadlessTestHelpers.Click(eye);
        Assert.That((panel.Element.IsEnabled.Value, shape.IsEnabled.Value, onTimeline.IsEnabled.Value), Is.EqualTo((false, true, false)));
        onTimeline.ToggleEnabled();
        HeadlessTestHelpers.Render(2);
        Assert.That((panel.Element.IsEnabled.Value, eye.IsChecked), Is.EqualTo((true, (bool?)true)));

        // As projects of earlier versions have it.
        shape.IsEnabled.Value = false;
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(2);
        Assert.That((onTimeline.IsEnabled.Value, eye.IsChecked), Is.EqualTo((false, (bool?)false)));
        onTimeline.ToggleEnabled();
        HeadlessTestHelpers.Render(2);
        Assert.That((shape.IsEnabled.Value, onTimeline.IsEnabled.Value, eye.IsChecked), Is.EqualTo((true, true, (bool?)true)));

        panel.Element.Objects.Add(new EllipseShape());
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(2);
        HeadlessTestHelpers.Click(eye);
        Assert.That((panel.Element.IsEnabled.Value, shape.IsEnabled.Value), Is.EqualTo((true, false)), "Beside another object, each has its own.");
    }

    [AvaloniaTest]
    public async Task What_ties_a_picture_to_its_page_is_only_in_the_list()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new SourceImage());
        var tie = new HtmlClip { ClipId = { Value = "logo" }, IsEnabled = { Value = false } };
        panel.Element.Objects.Add(tie);
        panel.History.Commit("test setup");
        await panel.RestAsync();

        Assert.Multiple(() =>
        {
            Assert.That(panel.Tab.Items.Select(item => item.IsInPanel.Value), Is.EqualTo(new[] { true, false }));
            Assert.That(panel.Tab.HasSeveralObjects.Value, Is.False, "The picture needs no heading.");
        });
        Assert.That((await ListRowAsync(panel, tie)).IsEffectivelyVisible, Is.True);

        tie.IsEnabled.Value = true;
        Assert.That(panel.Tab.HasSeveralObjects.Value, Is.True, "It draws the page then.");
    }

    [AvaloniaTest]
    public async Task A_template_saved_from_the_head_of_a_group_has_what_is_in_the_group()
    {
        bool overlays = TestAppBuilder.HeadlessOptions.OverlayPopups;
        TestAppBuilder.HeadlessOptions.OverlayPopups = true;
        try
        {
            using Panel_ panel = await OpenGroupAsync(() => new DrawableGroup(), () => new TextBlock());
            ElementHeadView head = panel.View.GetVisualDescendants().OfType<ElementHeadView>().Single();
            ObjectTemplateItem[] before = TestShell.Templates.GetTemplates();

            typeof(ElementHeadView).GetMethod("SaveAsTemplateClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(head, [null, new RoutedEventArgs()]);
            HeadlessTestHelpers.Render(3);
            panel.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);

            await HeadlessTestHelpers.WaitUntilAsync(() => TestShell.Templates.GetTemplates().Length > before.Length);
            ObjectTemplateItem saved = TestShell.Templates.GetTemplates().Except(before).Single();
            ElementSet content = ElementTemplateResolver.CreateElementSet(saved);
            File.Delete(saved.FilePath!);
            TestShell.Templates.RefreshFromFileSystem();
            Assert.That(content.Elements.SelectMany(element => element.Objects).Select(obj => obj.GetType()),
                Is.EquivalentTo(new[] { typeof(PortalObject), typeof(DrawableGroup), typeof(TextBlock) }));
        }
        finally
        {
            TestAppBuilder.HeadlessOptions.OverlayPopups = overlays;
        }
    }
}
