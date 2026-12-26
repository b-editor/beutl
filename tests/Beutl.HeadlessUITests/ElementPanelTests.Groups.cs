using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Editor.Components;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using RectShape = Beutl.Graphics.Shapes.RectShape;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The panel of an element that holds others: what is in it stands in the place of its portal.
public sealed partial class ElementPanelTests
{
    // The panel of a group from 0 to 2 seconds, with the content on the rows right below it.
    private static async Task<Panel_> OpenGroupAsync(Func<EngineObject> group, params Func<EngineObject>[] content)
    {
        Panel_ panel = await Panel_.OpenAsync([group, .. content]);
        Portal(panel).Count.Value = content.Length;
        for (int i = 1; i <= content.Length; i++)
            panel.Elements[i].Name.Value = $"item {i}";
        panel.Element.Name.Value = "Title";
        panel.History.Commit("test setup");
        Selection(panel).Select(null);
        Selection(panel).Select(panel.Element);
        await panel.RestAsync();
        return panel;
    }

    private static PortalObject Portal(Panel_ panel) => panel.Element.Objects.OfType<PortalObject>().First();

    private static IEditorSelection Selection(Panel_ panel) =>
        (IEditorSelection)panel.EditorContext.GetService(typeof(IEditorSelection))!;

    private static GroupContentViewModel Content(Panel_ panel) => panel.Tab.GroupContent.Value!;

    // The names on the rows of the group's content on the screen.
    private static string[] Rows(Panel_ panel) =>
        [
            .. MemberButtons(panel)
                .Select(button => button.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Single().Text!),
        ];

    private static Button[] MemberButtons(Panel_ panel) =>
        [
            .. panel
                .View.GetVisualDescendants()
                .OfType<GroupContentSection>()
                .Single()
                .GetVisualDescendants()
                .OfType<Button>()
                .Where(button =>
                    button is { IsEffectivelyVisible: true, DataContext: GroupMemberViewModel }
                    && button.Classes.Contains("member")
                ),
        ];

    // The titles of the sections that show, and of the objects that have a heading.
    private static string?[] Titles(Panel_ panel) =>
        [
            .. panel
                .View.GetVisualDescendants()
                .OfType<Avalonia.Controls.TextBlock>()
                .Where(text =>
                    text.IsEffectivelyVisible
                    && (
                        text.Classes.Contains("sectionTitle")
                        || text.Parent?.Parent is Border { Name: null } border
                            && border.Classes.Contains("objectHeading")
                    )
                )
                .Select(text => text.Text),
        ];

    [AvaloniaTest]
    public async Task A_group_lists_what_is_in_it_in_place_of_its_portal()
    {
        using Panel_ panel = await OpenGroupAsync(
            () => new DrawableGroup(),
            () => new TextBlock(),
            () => new RectShape()
        );

        Assert.Multiple(() =>
        {
            Assert.That(Rows(panel), Is.EqualTo(new[] { "item 1", "item 2" }));
            Assert.That(
                Titles(panel),
                Is.EqualTo(
                    new[]
                    {
                        Strings.Group_Content,
                        GraphicsStrings.Placement,
                        GraphicsStrings.Appearance,
                        GraphicsStrings.Effects,
                    }
                ),
                "neither the portal nor what the object could hold itself has a part"
            );
        });

        panel.Elements[2].Name.Value = "";
        await panel.RestAsync();
        Assert.That(Rows(panel)[1], Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(typeof(RectShape))));

        panel.Elements[1].ZIndex.Value = 5;
        await panel.RestAsync();
        Assert.That(Rows(panel), Has.Length.EqualTo(1));

        panel.Element.Objects.Clear();
        await panel.RestAsync();
        Assert.That(panel.Tab.GroupContent.Value, Is.Null);
    }

    [AvaloniaTest]
    public async Task What_is_in_a_group_of_the_group_comes_below_it_and_a_click_selects_the_element()
    {
        using Panel_ panel = await OpenGroupAsync(
            () => new DrawableGroup(),
            () => new DrawableGroup(),
            () => new RectShape()
        );
        panel.Elements[1].Objects.OfType<PortalObject>().Single().Count.Value = 1;
        await panel.RestAsync();

        Assert.That(Rows(panel), Is.EqualTo(new[] { "item 1", "item 2" }));
        Assert.That(Content(panel).Items.Select(item => item.Depth.Value), Is.EqualTo(new[] { 0, 1 }));

        HeadlessTestHelpers.Click(MemberButtons(panel)[1]);
        HeadlessTestHelpers.Render(2);
        Assert.That(Selection(panel).SelectedObject.Value, Is.SameAs(panel.Elements[2]));
        Assert.That(Selection(panel).SelectedElements, Is.EqualTo(new[] { panel.Elements[2] }));
    }

    [AvaloniaTest]
    public async Task The_list_stands_on_the_lines_of_the_panel()
    {
        using Panel_ panel = await OpenGroupAsync(
            () => new Scene3D(),
            [
                () => new Scene3D(),
                () => new PointLight3D(),
                .. Enumerable.Repeat<Func<EngineObject>>(() => new Cube3D(), 10),
            ]
        );
        panel.Elements[1].Objects.OfType<PortalObject>().Single().Count.Value = 1;
        await panel.RestAsync();
        Button[] rows = MemberButtons(panel);
        Assert.Multiple(() =>
        {
            Assert.That(Content(panel).Items.Select(item => item.Depth.Value).Take(3), Is.EqualTo(new[] { 0, 1, 0 }));
            Assert.That(Content(panel).HiddenCount.Value, Is.Positive);
            Assert.That(OffTheLines(panel.View), Is.Empty);
            Assert.That(
                rows.Select(row =>
                    (Avalonia.VisualExtensions.TranslatePoint(row, default, panel.View)!.Value.X, row.Bounds.Width)
                ),
                Is.All.EqualTo((Edge, panel.View.Bounds.Width - (2 * Edge))),
                "a row is as wide as the fields"
            );
        });
    }

    [AvaloniaTest]
    public async Task The_eye_of_a_row_hides_its_element_and_selects_nothing()
    {
        using Panel_ panel = await OpenGroupAsync(
            () => new DrawableGroup(),
            () => new TextBlock(),
            () => new RectShape()
        );
        ToggleButton Eye(int row) => MemberButtons(panel)[row].GetVisualDescendants().OfType<ToggleButton>().Single();
        int undoCount = panel.History.UndoCount;

        HeadlessTestHelpers.Click(Eye(1), move: true);
        await panel.RestAsync();
        Assert.Multiple(() =>
        {
            Assert.That(
                panel.Elements.Select(element => element.IsEnabled.Value),
                Is.EqualTo(new[] { true, true, false })
            );
            Assert.That((Eye(0).IsChecked, Eye(1).IsChecked), Is.EqualTo((true, false)));
            Assert.That(panel.History.UndoCount, Is.EqualTo(undoCount + 1));
            Assert.That(Selection(panel).SelectedElements, Is.EqualTo(new[] { panel.Element }));
        });

        HeadlessTestHelpers.Click(Eye(1), move: true);
        await panel.RestAsync();
        Assert.That(panel.Elements[2].IsEnabled.Value, Is.True);

        // The lock of the group is that of its content too.
        panel.Element.IsLocked.Value = true;
        await panel.RestAsync();
        Assert.That(Eye(0).IsEffectivelyEnabled, Is.False);
        Assert.That(MemberButtons(panel)[0].IsEffectivelyEnabled, Is.True, "a click still selects it");
    }

    [AvaloniaTest]
    public async Task What_the_button_adds_goes_into_the_group_for_all_of_its_time()
    {
        using Panel_ panel = await OpenGroupAsync(() => new DrawableGroup(), () => new RectShape());
        Scene scene = panel.EditorContext.Scene;
        Element other = (
            await TestShell.AddElementAsync(
                panel.EditorContext,
                () => new RectShape(),
                MediaTime.FromSeconds(1),
                MediaTime.FromSeconds(4),
                2
            )
        ).Elements.Single();
        panel.Element.Length.Value = MediaTime.FromSeconds(3);
        panel.History.Commit("test setup");
        int undoCount = panel.History.UndoCount;

        await Content(panel).AddAsync(typeof(EllipseShape), null);
        await panel.RestAsync();
        Element added = scene.Children.Single(element => element.Objects is [EllipseShape]);
        Assert.Multiple(() =>
        {
            Assert.That((added.ZIndex.Value, added.Range), Is.EqualTo((2, panel.Element.Range)));
            Assert.That(other.ZIndex.Value, Is.EqualTo(3), "what was there makes room");
            Assert.That(Portal(panel).Count.Value, Is.EqualTo(2));
            Assert.That(Rows(panel), Has.Length.EqualTo(2));
            Assert.That(panel.History.UndoCount, Is.EqualTo(undoCount + 1));
        });

        panel.History.Undo();
        Assert.That(
            (scene.Children.Contains(added), other.ZIndex.Value, Portal(panel).Count.Value),
            Is.EqualTo((false, 2, 1))
        );
    }

    [AvaloniaTest]
    public async Task The_button_offers_what_the_group_can_use()
    {
        using Panel_ panel = await OpenGroupAsync(() => new DrawableGroup());
        var offered = await OfferedAsync(panel);
        Assert.That(offered, Does.Contain(typeof(TextBlock)).And.Contain(typeof(Beutl.Audio.SourceSound)));
        Assert.That(offered.Where(type => type.IsAssignableTo(typeof(Object3D))), Is.Empty);

        using Panel_ scene = await OpenGroupAsync(() => new Scene3D());
        offered = await OfferedAsync(scene);
        Assert.That(offered, Does.Contain(typeof(Cube3D)).And.Contain(typeof(PointLight3D)));
        Assert.That(offered.Where(type => type.IsAssignableTo(typeof(Drawable))), Is.Empty);

        static async Task<Type[]> OfferedAsync(Panel_ panel)
        {
            var picker = Content(panel)
                .CreatePicker((SceneRenderServices)panel.EditorContext.GetService(typeof(SceneRenderServices))!);
            await HeadlessTestHelpers.WaitUntilAsync(() => picker.Items.Count > 0);
            Assert.That(picker.CanShowAll, Is.False);
            return
            [
                .. picker.Items.Select(item =>
                    item.UserData switch
                    {
                        SingleTypeLibraryItem single => single.ImplementationType,
                        MultipleTypeLibraryItem multiple => multiple.Types[KnownLibraryItemFormats.EngineObject],
                        _ => typeof(object),
                    }
                ),
            ];
        }
    }

    [AvaloniaTest]
    public async Task What_is_dropped_on_the_panel_goes_into_the_group_and_an_effect_on_the_group()
    {
        using Panel_ panel = await OpenGroupAsync(() => new DrawableGroup(), () => new RectShape());
        await DropAsync(typeof(EllipseShape));
        Assert.That(
            panel.EditorContext.Scene.Children.Single(element => element.Objects is [EllipseShape]).ZIndex.Value,
            Is.EqualTo(2)
        );
        Assert.That(panel.Element.Objects, Has.Count.EqualTo(2));

        await DropAsync(typeof(DrawableTimeController));
        Assert.Multiple(() =>
        {
            Assert.That(panel.Element.Objects[^1], Is.InstanceOf<DrawableTimeController>());
            Assert.That(Rows(panel), Has.Length.EqualTo(2), "the element is still a group");
            Assert.That(
                Titles(panel).Take(2),
                Is.EqualTo(new[] { Strings.Group_Content, TypeDisplayHelpers.GetLocalizedName(typeof(DrawableGroup)) }),
                "the two objects are told apart, without the portals"
            );
            Assert.That(
                Titles(panel),
                Does.Contain(TypeDisplayHelpers.GetLocalizedName(typeof(DrawableTimeController)))
            );
        });

        async Task DropAsync(Type type)
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(type)));
            panel.View.RaiseEvent(
                new DragEventArgs(DragDrop.DropEvent, data, panel.View, new Avalonia.Point(50, 500), KeyModifiers.None)
            );
            await panel.RestAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_group_taken_apart_leaves_its_content_selected()
    {
        using Panel_ panel = await OpenGroupAsync(
            () => new DrawableGroup(),
            () => new RectShape(),
            () => new RectShape()
        );
        Button button = panel.View.FindControl<Button>("ungroupButton")!;
        Assert.That(button.IsEffectivelyVisible, Is.True);

        panel.Element.IsLocked.Value = true;
        await panel.RestAsync();
        Assert.That((button.IsVisible, Content(panel).CanAdd.Value), Is.EqualTo((false, false)));
        Assert.That(panel.View.FindControl<Button>("unlockButton")!.IsVisible, Is.True);

        panel.Element.IsLocked.Value = false;
        await panel.RestAsync();
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Render(2);
        Assert.That(panel.EditorContext.Scene.Children, Is.EquivalentTo(panel.Elements.Skip(1)));
        Assert.That(Selection(panel).SelectedElements, Is.EquivalentTo(panel.Elements.Skip(1)));
    }

    [AvaloniaTest]
    public async Task A_long_list_shows_its_first_rows_until_all_are_asked_for()
    {
        using Panel_ panel = await OpenGroupAsync(
            () => new DrawableGroup(),
            [.. Enumerable.Repeat<Func<EngineObject>>(() => new RectShape(), 10)]
        );
        Button more = panel
            .View.GetVisualDescendants()
            .OfType<GroupContentSection>()
            .Single()
            .FindControl<Button>("moreButton")!;
        Assert.That((Rows(panel).Length, more.IsVisible), Is.EqualTo((10, false)));

        await TestShell.AddElementAsync(
            panel.EditorContext,
            () => new RectShape(),
            MediaTime.Zero,
            MediaTime.FromSeconds(2),
            11
        );
        Portal(panel).Count.Value = 11;
        await panel.RestAsync();
        Assert.That((Rows(panel).Length, more.IsVisible), Is.EqualTo((8, true)));
        Assert.That(
            ((Avalonia.Controls.TextBlock)more.Content!).Text,
            Is.EqualTo(string.Format(Strings.Group_ShowMore, 3))
        );

        HeadlessTestHelpers.Click(more);
        await panel.RestAsync();
        Assert.That((Rows(panel).Length, more.IsVisible), Is.EqualTo((11, false)));
    }

    [AvaloniaTest]
    public async Task A_portal_that_is_off_has_its_part_until_it_is_on()
    {
        using Panel_ panel = await OpenGroupAsync(() => new DrawableGroup(), () => new RectShape());
        Portal(panel).IsEnabled.Value = false;
        await panel.RestAsync();
        string portal = TypeDisplayHelpers.GetLocalizedName(typeof(PortalObject));
        Assert.That(Titles(panel), Does.Contain(portal));

        Portal(panel).IsEnabled.Value = true;
        await panel.RestAsync();
        Assert.That(Titles(panel), Does.Not.Contain(portal));
    }

    [AvaloniaTest]
    public async Task Content_of_the_object_itself_shows_while_there_is_some()
    {
        using Panel_ panel = await OpenGroupAsync(() => new DrawableGroup(), () => new RectShape());
        var group = (DrawableGroup)panel.Element.Objects[1];
        ObjectFieldsViewModel fields = panel.Tab.Items[1].Fields;
        Assert.That(fields.Sections[0], Is.InstanceOf<PlacementSectionViewModel>());

        group.Children.Add(new RectShape());
        Assert.That(fields.Sections[0], Is.InstanceOf<FieldsSectionViewModel>());
        Assert.That(fields.Find(group, group.Children.Name), Is.Not.Null);
        await panel.RestAsync();
        Assert.That(
            panel.View.FindControl<Button>("ungroupButton")!.IsVisible,
            Is.False,
            "it would be lost with the group"
        );

        group.Children.Clear();
        await panel.RestAsync();
        Assert.That(fields.Sections[0], Is.InstanceOf<PlacementSectionViewModel>());
        Assert.That(panel.View.FindControl<Button>("ungroupButton")!.IsVisible, Is.True);

        panel.Element.RemoveObject(Portal(panel));
        Assert.That(
            fields.Sections[0],
            Is.InstanceOf<FieldsSectionViewModel>(),
            "without a portal it holds only what is put into it"
        );
    }

    // Its lights are elements in it as its objects are.
    [AvaloniaTest]
    public async Task The_lists_of_a_3D_scene_itself_show_while_there_is_something_in_them()
    {
        using Panel_ panel = await OpenGroupAsync(() => new Scene3D(), () => new Cube3D(), () => new PointLight3D());
        var scene = (Scene3D)panel.Element.Objects[1];
        ObjectFieldsViewModel fields = panel.Tab.Items[1].Fields;
        Assert.That(Rows(panel), Has.Length.EqualTo(2));
        Assert.That(
            new[] { scene.Objects.Name, scene.Lights.Name }.Select(name => fields.Find(scene, name)),
            Is.All.Null
        );
        Assert.That(fields.Find(scene, scene.Camera.Name), Is.Not.Null);

        scene.Lights.Add(new PointLight3D());
        await panel.RestAsync();
        Assert.That(fields.Find(scene, scene.Lights.Name), Is.Not.Null);
        Assert.That(fields.Find(scene, scene.Objects.Name), Is.Null);
        Assert.That(
            panel.View.FindControl<Button>("ungroupButton")!.IsVisible,
            Is.False,
            "the light would be lost with the scene"
        );
    }

    [AvaloniaTest]
    public async Task A_3D_scene_can_be_taken_apart_while_it_has_no_sky()
    {
        using Panel_ panel = await OpenGroupAsync(() => new Scene3D(), () => new Cube3D());
        var scene = (Scene3D)panel.Element.Objects[1];
        Button ungroup = panel.View.FindControl<Button>("ungroupButton")!;
        var sky = new ProceduralSkybox();
        scene.Skybox.Value = sky;
        await panel.RestAsync();
        Assert.That(ungroup.IsVisible, Is.False, "the sky would be lost with the scene");

        sky.IsEnabled.Value = false;
        await panel.RestAsync();
        Assert.That(ungroup.IsVisible, Is.True);

        sky.IsEnabled.Value = true;
        await panel.RestAsync();
        Assert.That(ungroup.IsVisible, Is.False);

        scene.Skybox.Value = null;
        await panel.RestAsync();
        Assert.That(ungroup.IsVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task Several_groups_show_what_they_share_without_a_portal()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new DrawableGroup(), () => new DrawableGroup());
        await panel.RestAsync();
        Assert.That(panel.Tab.GroupContent.Value, Is.Null);
        Assert.That(
            Titles(panel),
            Is.EqualTo(new[] { GraphicsStrings.Placement, GraphicsStrings.Appearance, GraphicsStrings.Effects })
        );
    }
}
