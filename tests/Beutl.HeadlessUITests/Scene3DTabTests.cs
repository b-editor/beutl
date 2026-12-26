using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ObjectPropertyTab.ViewModels;
using Beutl.Editor.Components.Scene3DTab;
using Beutl.Editor.Components.Scene3DTab.ViewModels;
using Beutl.Editor.Components.Scene3DTab.Views;
using Beutl.Editor.Components.UndisplayableDataTab;
using Beutl.Editor.Components.UndisplayableDataTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Dock.Model.Controls;
using Dock.Model.Core;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class Scene3DTabTests
{
    [AvaloniaTest]
    public async Task RowsShowNamesLayersAndClickingSelectsInTheViewportAndKeepsTheFrontTab()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-rows");
        var scene3D = new Scene3D();
        var skybox = new ProceduralSkybox();
        scene3D.Skybox.Value = skybox;
        var directional = new DirectionalLight3D();
        var point = new PointLight3D { IsEnabled = { Value = false } };
        scene3D.Lights.Add(directional);
        scene3D.Lights.Add(point);
        var nestedCube = new Cube3D();
        scene3D.Objects.Add(nestedCube);
        Element sceneElement = AddElement(
            scene,
            3,
            0,
            10,
            paired: false,
            new PortalObject { Count = { Value = 1 } },
            scene3D
        );
        sceneElement.Name.Value = "3D Scene";
        var flowCube = new Cube3D();
        Element cubeElement = AddElement(scene, 4, 0, 10, flowCube);
        // Keep the two input objects in the portal's span: 3D Scene at layer 3, cube at layer 4.
        var scenePortal = (PortalObject)sceneElement.Objects[0];
        scenePortal.Count.Value = 1;
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        Window window = ShowEditor(editor, "scene3d-tab");
        try
        {
            editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
            HeadlessTestHelpers.Render(3);
            Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
            Scene3DTabView view = window.GetVisualDescendants().OfType<Scene3DTabView>().Single();
            Assert.That(tab.IsSelected.Value, Is.True);
            Scene3DItemViewModel root = tab.Roots.Single();
            Assert.Multiple(() =>
            {
                Assert.That(root.Name.Value, Is.EqualTo("3D Scene"));
                Assert.That(root.LayerNumber.Value, Is.EqualTo(3));
                Assert.That(root.HasEye.Value, Is.True);
                Assert.That(root.IsHidden.Value, Is.False);
            });
            string[] names = root.Children.Select(row => row.Name.Value).ToArray();
            Assert.That(
                names,
                Is.EqualTo(
                    new[]
                    {
                        GraphicsStrings.Scene3D_Camera,
                        GraphicsStrings.Scene3D_Skybox,
                        TypeDisplayHelpers.GetLocalizedName(typeof(DirectionalLight3D)),
                        TypeDisplayHelpers.GetLocalizedName(typeof(PointLight3D)),
                        TypeDisplayHelpers.GetLocalizedName(typeof(Cube3D)),
                        TypeDisplayHelpers.GetLocalizedName(typeof(Cube3D)),
                    }
                )
            );
            Scene3DItemViewModel cameraRow = root.Children[0];
            Scene3DItemViewModel skyboxRow = root.Children[1];
            Scene3DItemViewModel lightRow = root.Children[2];
            Scene3DItemViewModel hiddenLightRow = root.Children[3];
            Scene3DItemViewModel flowCubeRow = root.Children[4];
            Assert.Multiple(() =>
            {
                Assert.That(cameraRow.HasEye.Value, Is.False);
                Assert.That(skyboxRow.HasEye.Value, Is.True);
                Assert.That(lightRow.LayerNumber.Value, Is.Null);
                Assert.That(lightRow.Element, Is.Null);
                Assert.That(flowCubeRow.Element, Is.SameAs(cubeElement));
                Assert.That(flowCubeRow.LayerNumber.Value, Is.EqualTo(4));
                Assert.That(hiddenLightRow.IsHidden.Value, Is.True);
                Assert.That(hiddenLightRow.LayerNumber.Value, Is.Null);
            });

            var right = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Right)!;
            var objectTab = new ObjectPropertyTabViewModel(editor);
            editor.OpenToolTab(objectTab);
            editor.DockHost.OpenToolTabFromExtension(UndisplayableDataTabExtension.Instance, target: null);
            HeadlessTestHelpers.Render(2);
            var front = right.ActiveDockable;

            TextBlock nameText = RowControl<TextBlock>(view, flowCubeRow, "NameText");
            nameText.BringIntoView();
            HeadlessTestHelpers.Render(2);
            HeadlessTestHelpers.Click(nameText);

            IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.Active3DScene, Is.SameAs(scene3D));
                Assert.That(editor.Player.Selected3DObjects, Is.EqualTo(new Object3D[] { flowCube }));
                Assert.That(selection.SelectedObject.Value, Is.SameAs(cubeElement));
                Assert.That(right.ActiveDockable, Is.SameAs(front));
                Assert.That(
                    (right.ActiveDockable as Beutl.ViewModels.Dock.BeutlToolDockable)?.ToolContext,
                    Is.InstanceOf<UndisplayableDataViewModel>()
                );
                Assert.That(objectTab.ChildContext.Value?.Target, Is.SameAs(flowCube));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task ViewportSelectionSelectsTheRowExpandsAncestorsAndClearsWithoutSelection()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-viewport-selection");
        var scene3D = new Scene3D();
        var group = new Group3D { Name = { Value = "Group" } };
        var leaf = new Cube3D { Name = { Value = "Leaf" } };
        var other = new Sphere3D { Name = { Value = "Other" } };
        group.Children.Add(leaf);
        group.Children.Add(other);
        scene3D.Objects.Add(group);
        Element sceneElement = AddElement(scene, 0, 0, 10, new PortalObject(), scene3D);
        sceneElement.Name.Value = "3D Scene";
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        Window window = ShowEditor(editor, "scene3d-tab");
        try
        {
            editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
            HeadlessTestHelpers.Render(3);
            Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
            Scene3DTabView view = window.GetVisualDescendants().OfType<Scene3DTabView>().Single();
            Scene3DItemViewModel root = tab.Roots.Single();
            Scene3DItemViewModel groupRow = root.Children.Single(child => ReferenceEquals(child.Object, group));
            Scene3DItemViewModel leafRow = groupRow.Children[0];
            Scene3DItemViewModel otherRow = groupRow.Children[1];
            groupRow.IsExpanded.Value = false;
            HeadlessTestHelpers.Render();
            Assert.That(groupRow.IsExpanded.Value, Is.False);

            editor.Player.Set3DSelection(scene3D, [leaf], primary: leaf);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(groupRow.IsExpanded.Value, Is.True, "The ancestors of the selected row must expand.");
                Assert.That(tab.SelectedItem, Is.SameAs(leafRow));
            });

            editor.Player.Set3DSelection(scene3D, [leaf, other], primary: other);
            HeadlessTestHelpers.Render();
            Assert.That(tab.SelectedItem, Is.SameAs(otherRow));

            editor.Player.Set3DSelection(scene3D, []);
            HeadlessTestHelpers.Render();
            Assert.That(tab.SelectedItem, Is.Null);

            TextBlock rootName = RowControl<TextBlock>(view, root, "NameText");
            rootName.BringIntoView();
            HeadlessTestHelpers.Render(2);
            HeadlessTestHelpers.Click(rootName);
            Assert.That(tab.SelectedItem, Is.SameAs(root));
            editor.Player.Set3DSelection(scene3D, []);
            HeadlessTestHelpers.Render();
            Assert.That(tab.SelectedItem, Is.SameAs(root), "The scene row stays selected for the active scene.");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task EyeTogglesVisibilityWithUndoAndRedoAndKeepsTheRow()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-eye");
        var scene3D = new Scene3D();
        var cube = new Cube3D { Name = { Value = "Cube" } };
        AddElement(scene, 0, 0, 10, new PortalObject { Count = { Value = 1 } }, scene3D);
        Element cubeElement = AddElement(scene, 1, 0, 10, cube);
        cubeElement.Name.Value = "Cube Element";
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        Window window = ShowEditor(editor, "scene3d-tab");
        try
        {
            editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
            HeadlessTestHelpers.Render(3);
            Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
            Scene3DTabView view = window.GetVisualDescendants().OfType<Scene3DTabView>().Single();
            Scene3DItemViewModel root = tab.Roots.Single();
            Scene3DItemViewModel row = root.Children.Single(item => ReferenceEquals(item.Object, cube));
            ToggleButton eye = RowControl<ToggleButton>(view, row, "VisibilityButton");
            eye.BringIntoView();
            HeadlessTestHelpers.Render(2);
            int undoBaseline = editor.HistoryManager.UndoCount;

            HeadlessTestHelpers.Click(eye);
            Assert.Multiple(() =>
            {
                Assert.That(cube.IsEnabled.Value, Is.False);
                Assert.That(row.IsHidden.Value, Is.True);
                Assert.That(tab.Roots.Single().Children, Does.Contain(row), "The row must stay where it is.");
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoBaseline + 1));
                Assert.That(eye.IsChecked, Is.False);
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(cube.IsEnabled.Value, Is.True);
                Assert.That(row.IsHidden.Value, Is.False);
                Assert.That(tab.Roots.Single().Children, Does.Contain(row));
                Assert.That(eye.IsChecked, Is.True);
            });

            editor.HistoryManager.Redo();
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(cube.IsEnabled.Value, Is.False);
                Assert.That(row.IsHidden.Value, Is.True);
                Assert.That(tab.Roots.Single().Children, Does.Contain(row));
                Assert.That(eye.IsChecked, Is.False);
            });

            // The same behavior applies to an item nested in the scene.
            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Render(2);
            var nested = new Cube3D { Name = { Value = "Nested" } };
            scene3D.Objects.Add(nested);
            editor.HistoryManager.Commit();
            HeadlessTestHelpers.Render(2);
            row = tab.Roots.Single().Children.Single(item => ReferenceEquals(item.Object, nested));
            eye = RowControl<ToggleButton>(view, row, "VisibilityButton");
            eye.BringIntoView();
            HeadlessTestHelpers.Render(2);
            HeadlessTestHelpers.Click(eye);
            Assert.Multiple(() =>
            {
                Assert.That(nested.IsEnabled.Value, Is.False);
                Assert.That(row.IsHidden.Value, Is.True);
                Assert.That(tab.Roots.Single().Children, Does.Contain(row));
            });
            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(nested.IsEnabled.Value, Is.True);
                Assert.That(row.IsHidden.Value, Is.False);
                Assert.That(tab.Roots.Single().Children, Does.Contain(row));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task LockedLayerOrElementDisablesEdits()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-locked");
        var scene3D = new Scene3D();
        var cube = new Cube3D { Name = { Value = "Cube" } };
        AddElement(scene, 0, 0, 10, new PortalObject { Count = { Value = 1 } }, scene3D);
        Element cubeElement = AddElement(scene, 1, 0, 10, cube);
        cubeElement.Name.Value = "Cube Element";
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        Window window = ShowEditor(editor, "scene3d-tab");
        try
        {
            editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
            HeadlessTestHelpers.Render(3);
            Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
            Scene3DTabView view = window.GetVisualDescendants().OfType<Scene3DTabView>().Single();
            Scene3DItemViewModel root = tab.Roots.Single();
            Scene3DItemViewModel row = root.Children.Single(item => ReferenceEquals(item.Object, cube));
            ToggleButton eye = RowControl<ToggleButton>(view, row, "VisibilityButton");
            eye.BringIntoView();
            HeadlessTestHelpers.Render(2);

            editor.GetRequiredService<ILayerAttributeService>().SetLocked(scene, 1, true);
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(row.CanEdit.Value, Is.False);
                Assert.That(eye.IsEnabled, Is.False);
                Assert.That(tab.CanRenameRow(row), Is.False);
                Assert.That(tab.CanDeleteRow(row), Is.False);
            });
            tab.RenameRow(row, "Blocked");
            tab.DeleteRow(row);
            tab.ToggleVisibility(row);
            Assert.Multiple(() =>
            {
                Assert.That(cube.Name.Value, Is.EqualTo("Cube"));
                Assert.That(scene.Children, Does.Contain(cubeElement));
                Assert.That(cube.IsEnabled.Value, Is.True);
            });

            editor.GetRequiredService<ILayerAttributeService>().SetLocked(scene, 1, false);
            editor.GetRequiredService<IElementAttributeService>().SetLocked(cubeElement, true);
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(row.CanEdit.Value, Is.False);
                Assert.That(eye.IsEnabled, Is.False);
                Assert.That(tab.CanRenameRow(row), Is.False);
                Assert.That(tab.CanDeleteRow(row), Is.False);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task DeleteTimelineItemAndNestedItemWithUndo()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-delete");
        var scene3D = new Scene3D();
        AddElement(scene, 0, 0, 10, new PortalObject { Count = { Value = 2 } }, scene3D);
        var cube = new Cube3D { Name = { Value = "Cube" } };
        Element cubeElement = AddElement(scene, 1, 0, 10, paired: false, new PortalObject(), cube);
        cubeElement.Name.Value = "Cube Element";
        var group = new Group3D { Name = { Value = "Group" } };
        var leaf = new Cube3D { Name = { Value = "Leaf" } };
        var pot = new Cylinder3D { Name = { Value = "Pot" } };
        group.Children.Add(leaf);
        group.Children.Add(pot);
        Element groupElement = AddElement(scene, 2, 0, 10, group);
        groupElement.Name.Value = "Plant";
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        Window window = ShowEditor(editor, "scene3d-tab");
        try
        {
            editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
            HeadlessTestHelpers.Render(3);
            Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
            Scene3DTabView view = window.GetVisualDescendants().OfType<Scene3DTabView>().Single();
            Scene3DItemViewModel root = tab.Roots.Single();
            Scene3DItemViewModel cubeRow = root.Children.Single(item => ReferenceEquals(item.Object, cube));
            Scene3DItemViewModel groupRow = root.Children.Single(item => ReferenceEquals(item.Object, group));
            Scene3DItemViewModel leafRow = groupRow.Children.Single(item => ReferenceEquals(item.Object, leaf));
            Scene3DItemViewModel potRow = groupRow.Children.Single(item => ReferenceEquals(item.Object, pot));

            TextBlock cubeName = RowControl<TextBlock>(view, cubeRow, "NameText");
            cubeName.BringIntoView();
            HeadlessTestHelpers.Render(2);
            int undoBaseline = editor.HistoryManager.UndoCount;
            HeadlessTestHelpers.Click(cubeName);
            window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
            window.KeyRelease(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(scene.Children, Does.Not.Contain(cubeElement));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoBaseline + 1));
                Assert.That(tab.Roots.Single().Children.Any(item => ReferenceEquals(item.Object, cube)), Is.False);
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(scene.Children, Does.Contain(cubeElement));
                Assert.That(tab.Roots.Single().Children.Any(item => ReferenceEquals(item.Object, cube)), Is.True);
            });

            editor.HistoryManager.Redo();
            HeadlessTestHelpers.Render(2);
            Assert.That(scene.Children, Does.Not.Contain(cubeElement));
            undoBaseline = editor.HistoryManager.UndoCount;

            groupRow = tab.Roots.Single().Children.Single(item => ReferenceEquals(item.Object, group));
            leafRow = groupRow.Children.Single(item => ReferenceEquals(item.Object, leaf));
            TextBlock leafName = RowControl<TextBlock>(view, leafRow, "NameText");
            leafName.BringIntoView();
            HeadlessTestHelpers.Render(2);
            HeadlessTestHelpers.Click(leafName);
            Assert.That(
                editor.GetRequiredService<IEditorSelection>().SelectedObject.Value,
                Is.SameAs(groupElement),
                "A child belongs to the element that holds its group."
            );
            window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
            window.KeyRelease(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(group.Children, Does.Not.Contain(leaf));
                Assert.That(group.Children, Does.Contain(pot));
                Assert.That(scene.Children, Does.Contain(groupElement));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoBaseline + 1));
                Assert.That(groupRow.Children.Any(item => ReferenceEquals(item.Object, leaf)), Is.False);
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(group.Children, Does.Contain(leaf));
                Assert.That(groupRow.Children.Any(item => ReferenceEquals(item.Object, leaf)), Is.True);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task DeletingSceneRowDeletesOnlyItsOwnElementAndUnavailableRowsDoNothing()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-delete-scene");
        var scene3D = new Scene3D();
        scene3D.Skybox.Value = new ProceduralSkybox();
        var model = new Model3D { Name = { Value = "Model" } };
        var part = new Beutl.Graphics3D.Models.MeshObject3D { Name = { Value = "Part" } };
        model.Children.Add(part);
        scene3D.Objects.Add(model);
        Element sceneElement = AddElement(scene, 0, 0, 10, new PortalObject { Count = { Value = 1 } }, scene3D);
        sceneElement.Name.Value = "3D Scene";
        var cube = new Cube3D { Name = { Value = "Cube" } };
        Element cubeElement = AddElement(scene, 1, 0, 10, cube);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        Window window = ShowEditor(editor, "scene3d-tab");
        try
        {
            editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
            HeadlessTestHelpers.Render(3);
            Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
            Scene3DItemViewModel root = tab.Roots.Single();
            Scene3DItemViewModel cameraRow = root.Children.Single(item => item.Kind == Scene3DItemKind.Camera);
            Scene3DItemViewModel skyboxRow = root.Children.Single(item => item.Kind == Scene3DItemKind.Skybox);
            Scene3DItemViewModel modelRow = root.Children.Single(item => ReferenceEquals(item.Object, model));
            Scene3DItemViewModel partRow = modelRow.Children.Single(item => ReferenceEquals(item.Object, part));
            Assert.Multiple(() =>
            {
                Assert.That(modelRow.IsExpanded.Value, Is.False);
                Assert.That(tab.CanDeleteRow(cameraRow), Is.False);
                Assert.That(tab.CanDeleteRow(skyboxRow), Is.False);
                Assert.That(tab.CanDeleteRow(partRow), Is.False);
                Assert.That(tab.CanDeleteRow(modelRow), Is.True);
            });
            tab.DeleteRow(cameraRow);
            tab.DeleteRow(skyboxRow);
            tab.DeleteRow(partRow);
            Assert.That(scene3D.Objects, Does.Contain(model));
            Assert.That(model.Children, Does.Contain(part));

            int undoBaseline = editor.HistoryManager.UndoCount;
            tab.DeleteRow(root);
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(scene.Children, Does.Not.Contain(sceneElement));
                Assert.That(scene.Children, Does.Contain(cubeElement));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoBaseline + 1));
                Assert.That(tab.Roots, Is.Empty);
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(scene.Children, Does.Contain(sceneElement));
                Assert.That(tab.Roots, Has.Count.EqualTo(1));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task RenameByF2WritesTheShownSourceForTimelineAndNestedItemsWithUndo()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-rename");
        var scene3D = new Scene3D();
        var nested = new Cube3D();
        scene3D.Objects.Add(nested);
        Element sceneElement = AddElement(scene, 0, 0, 10, new PortalObject { Count = { Value = 2 } }, scene3D);
        sceneElement.Name.Value = "3D Scene";
        var cube = new Cube3D();
        Element cubeElement = AddElement(scene, 1, 0, 10, cube);
        cubeElement.Name.Value = "Cube Element";
        var sphere = new Sphere3D { Name = { Value = "Named Sphere" } };
        Element sphereElement = AddElement(scene, 2, 0, 10, sphere);
        sphereElement.Name.Value = "Sphere Element";
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        Window window = ShowEditor(editor, "scene3d-tab");
        try
        {
            editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
            HeadlessTestHelpers.Render(3);
            Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
            Scene3DTabView view = window.GetVisualDescendants().OfType<Scene3DTabView>().Single();
            Scene3DItemViewModel root = tab.Roots.Single();
            Scene3DItemViewModel cubeRow = root.Children.Single(item => ReferenceEquals(item.Object, cube));
            Scene3DItemViewModel sphereRow = root.Children.Single(item => ReferenceEquals(item.Object, sphere));
            Scene3DItemViewModel nestedRow = root.Children.Single(item => ReferenceEquals(item.Object, nested));
            Assert.Multiple(() =>
            {
                Assert.That(cubeRow.Name.Value, Is.EqualTo("Cube Element"));
                Assert.That(sphereRow.Name.Value, Is.EqualTo("Named Sphere"));
                Assert.That(nestedRow.Name.Value, Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(typeof(Cube3D))));
            });

            int undoBaseline = editor.HistoryManager.UndoCount;
            RenameWithF2(window, tab, view, cubeRow, "Renamed Element");
            Assert.Multiple(() =>
            {
                Assert.That(cubeElement.Name.Value, Is.EqualTo("Renamed Element"));
                Assert.That(cube.Name.Value, Is.EqualTo(string.Empty));
                Assert.That(cubeRow.Name.Value, Is.EqualTo("Renamed Element"));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoBaseline + 1));
            });
            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(cubeElement.Name.Value, Is.EqualTo("Cube Element"));
                Assert.That(cubeRow.Name.Value, Is.EqualTo("Cube Element"));
                Assert.That(
                    tab.Roots.Single().Children.Single(item => ReferenceEquals(item.Object, cube)),
                    Is.SameAs(cubeRow)
                );
            });

            RenameWithF2(window, tab, view, sphereRow, "Renamed Sphere");
            Assert.Multiple(() =>
            {
                Assert.That(sphere.Name.Value, Is.EqualTo("Renamed Sphere"));
                Assert.That(sphereElement.Name.Value, Is.EqualTo("Sphere Element"));
                Assert.That(sphereRow.Name.Value, Is.EqualTo("Renamed Sphere"));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoBaseline + 1));
            });
            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Render(2);
            Assert.That(sphere.Name.Value, Is.EqualTo("Named Sphere"));

            RenameWithF2(window, tab, view, nestedRow, "Renamed Nested");
            Assert.Multiple(() =>
            {
                Assert.That(nested.Name.Value, Is.EqualTo("Renamed Nested"));
                Assert.That(nestedRow.Name.Value, Is.EqualTo("Renamed Nested"));
                Assert.That(nestedRow.LayerNumber.Value, Is.Null);
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoBaseline + 1));
            });
            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(nested.Name.Value, Is.EqualTo(string.Empty));
                Assert.That(nestedRow.Name.Value, Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(typeof(Cube3D))));
                Assert.That(
                    tab.Roots.Single().Children.Single(item => ReferenceEquals(item.Object, nested)),
                    Is.SameAs(nestedRow)
                );
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task SearchFindsAnItemInACollapsedModelAndEscapeClosesIt()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-search");
        var scene3D = new Scene3D();
        var model = new Model3D { Name = { Value = "Car" } };
        var wheel = new MeshObject3D { Name = { Value = "Wheel" } };
        var seat = new MeshObject3D { Name = { Value = "Seat" } };
        model.Children.Add(wheel);
        model.Children.Add(seat);
        scene3D.Objects.Add(model);
        AddElement(scene, 0, 0, 10, scene3D);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        Window window = ShowEditor(editor, "scene3d-tab");
        try
        {
            editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
            HeadlessTestHelpers.Render(3);
            Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
            Scene3DTabView view = window.GetVisualDescendants().OfType<Scene3DTabView>().Single();
            Scene3DItemViewModel root = tab.Roots.Single();
            Scene3DItemViewModel modelRow = root.Children.Single(item => ReferenceEquals(item.Object, model));
            Scene3DItemViewModel wheelRow = modelRow.Children.Single(item => ReferenceEquals(item.Object, wheel));
            Assert.That(modelRow.IsExpanded.Value, Is.False);

            Button searchButton = view.FindControl<Button>("SearchButton")!;
            TextBox searchBox = view.FindControl<TextBox>("SearchBox")!;
            ListBox searchList = view.FindControl<ListBox>("SearchList")!;
            Assert.That(searchBox.IsVisible, Is.False);
            HeadlessTestHelpers.Click(searchButton);
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(tab.IsSearchOpen.Value, Is.True);
                Assert.That(searchBox.IsVisible, Is.True);
                Assert.That(searchBox.IsFocused, Is.True);
            });

            searchBox.Text = "heel";
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(tab.IsSearching.Value, Is.True);
                Assert.That(searchList.IsVisible, Is.True);
                Assert.That(tab.SearchResults, Is.EqualTo(new[] { wheelRow }));
                Assert.That(tab.SelectedItem, Is.Null);
            });

            searchBox.Focus();
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(tab.IsSearchOpen.Value, Is.False);
                Assert.That(searchBox.Text, Is.Empty);
                Assert.That(tab.SearchText.Value, Is.Empty);
                Assert.That(searchList.IsVisible, Is.False);
                Assert.That(modelRow.IsExpanded.Value, Is.False);
            });

            HeadlessTestHelpers.Click(searchButton);
            searchBox.Text = "heel";
            HeadlessTestHelpers.Render(2);
            HeadlessTestHelpers.Click(RowControl<TextBlock>(searchList, wheelRow, "NameText"));
            window.KeyPress(Key.F2, RawInputModifiers.None, PhysicalKey.F2, null);
            window.KeyRelease(Key.F2, RawInputModifiers.None, PhysicalKey.F2, null);
            HeadlessTestHelpers.Render(2);
            Popup popup = window.OpenedPopups.Single(item => item.IsOpen && item.Child is FAPickerFlyoutPresenter);
            Assert.That(
                popup.PlacementTarget?.FindAncestorOfType<ListBox>(),
                Is.SameAs(searchList),
                "The rename box opens at the search result."
            );
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task EmptyStateFollowsThePlayheadAndEditsKeepTheSameRowObjects()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-empty");
        var scene3D = new Scene3D();
        var group = new Group3D { Name = { Value = "Group" } };
        var leaf = new Cube3D { Name = { Value = "Leaf" } };
        group.Children.Add(leaf);
        scene3D.Objects.Add(group);
        Element sceneElement = AddElement(scene, 0, 2, 3, new PortalObject(), scene3D);
        sceneElement.Name.Value = "3D Scene";
        var shape = new Beutl.Graphics.Shapes.RectShape();
        Element otherElement = AddElement(scene, 1, 0, 10, shape);
        otherElement.Name.Value = "Other";
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        Window window = ShowEditor(editor, "scene3d-tab");
        try
        {
            editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
            HeadlessTestHelpers.Render(3);
            Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
            Scene3DTabView view = window.GetVisualDescendants().OfType<Scene3DTabView>().Single();
            Beutl.Controls.EmptyState emptyState = view.FindControl<Beutl.Controls.EmptyState>("EmptyState")!;
            Assert.Multiple(() =>
            {
                Assert.That(tab.IsEmpty.Value, Is.True);
                Assert.That(tab.Roots, Is.Empty);
                Assert.That(emptyState.IsEffectivelyVisible, Is.True);
                Assert.That(emptyState.Title, Is.EqualTo(Strings.Scene3DTabEmptyTitle));
                Assert.That(emptyState.Description, Is.EqualTo(Strings.Scene3DTabEmptyDescription));
            });

            IEditorClock clock = editor.GetRequiredService<IEditorClock>();
            clock.Seek(MediaTime.FromSeconds(3));
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(tab.IsEmpty.Value, Is.False);
                Assert.That(emptyState.IsEffectivelyVisible, Is.False);
                Assert.That(tab.Roots, Has.Count.EqualTo(1));
            });
            Scene3DItemViewModel root = tab.Roots.Single();
            Scene3DItemViewModel groupRow = root.Children.Single(item => ReferenceEquals(item.Object, group));
            Scene3DItemViewModel leafRow = groupRow.Children.Single(item => ReferenceEquals(item.Object, leaf));
            groupRow.IsExpanded.Value = false;
            HeadlessTestHelpers.Render();

            editor.GetRequiredService<IElementAttributeService>().SetName(otherElement, "Edited Elsewhere");
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(tab.Roots.Single(), Is.SameAs(root));
                Assert.That(
                    tab.Roots.Single().Children.Single(item => ReferenceEquals(item.Object, group)),
                    Is.SameAs(groupRow)
                );
                Assert.That(groupRow.Children.Single(item => ReferenceEquals(item.Object, leaf)), Is.SameAs(leafRow));
                Assert.That(groupRow.IsExpanded.Value, Is.False);
            });

            clock.Seek(MediaTime.Zero);
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(tab.IsEmpty.Value, Is.True);
                Assert.That(tab.Roots, Is.Empty);
                Assert.That(emptyState.IsEffectivelyVisible, Is.True);
            });

            clock.Seek(MediaTime.FromSeconds(3));
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(tab.IsEmpty.Value, Is.False);
                Assert.That(tab.Roots.Single().Name.Value, Is.EqualTo("3D Scene"));
                Assert.That(
                    tab.Roots.Single().Children.Select(item => item.Name.Value),
                    Is.EqualTo(new[] { GraphicsStrings.Scene3D_Camera, "Group" })
                );
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task EditsKeepACollapsedGroupAndTheSelectedRow()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-keep");
        var scene3D = new Scene3D();
        var leaf = new Cube3D { Name = { Value = "Leaf" } };
        var group = new Group3D { Name = { Value = "Group" } };
        group.Children.Add(leaf);
        var cube = new Cube3D { Name = { Value = "Cube" } };
        AddElement(scene, 0, 0, 10, new PortalObject { Count = { Value = 2 } }, scene3D);
        Element groupElement = AddElement(scene, 1, 0, 10, group);
        Element cubeElement = AddElement(scene, 2, 0, 10, cube);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        Window window = ShowEditor(editor, "scene3d-tab");
        try
        {
            editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
            HeadlessTestHelpers.Render(3);
            Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
            TreeView tree = window
                .GetVisualDescendants()
                .OfType<Scene3DTabView>()
                .Single()
                .GetVisualDescendants()
                .OfType<TreeView>()
                .Single();
            Scene3DItemViewModel root = tab.Roots.Single();
            Scene3DItemViewModel groupRow = root.Children.Single(item => ReferenceEquals(item.Object, group));
            Scene3DItemViewModel cubeRow = root.Children.Single(item => ReferenceEquals(item.Object, cube));

            editor.Player.Set3DSelection(scene3D, [leaf], primary: leaf);
            HeadlessTestHelpers.Render(2);
            groupRow.IsExpanded.Value = false;
            HeadlessTestHelpers.Render(2);
            cube.Position.Value = new System.Numerics.Vector3(1, 2, 3);
            editor.HistoryManager.Commit();
            HeadlessTestHelpers.Render(2);
            Assert.That(groupRow.IsExpanded.Value, Is.False, "An edit elsewhere must not expand the group again.");

            editor.Player.Set3DSelection(scene3D, [cube], primary: cube);
            HeadlessTestHelpers.Render(2);
            groupElement.ZIndex.Value = 2;
            cubeElement.ZIndex.Value = 1;
            editor.HistoryManager.Commit();
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(
                    root.Children.Where(item => item.Kind == Scene3DItemKind.Object),
                    Is.EqualTo(new[] { cubeRow, groupRow })
                );
                Assert.That(tab.SelectedItem, Is.SameAs(cubeRow));
                Assert.That(tree.SelectedItem, Is.SameAs(cubeRow), "A moved row must stay highlighted.");
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task ElementsWithSeveralObjectsRenameAndDeleteOnlyTheRowsObject()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-several");
        var scene3D = new Scene3D();
        var shape = new Beutl.Graphics.Shapes.RectShape();
        Element sceneElement = AddElement(
            scene,
            0,
            0,
            10,
            paired: false,
            new PortalObject { Count = { Value = 1 } },
            scene3D,
            shape
        );
        var cube = new Cube3D();
        var sphere = new Sphere3D();
        Element pairElement = AddElement(scene, 1, 0, 10, cube, sphere);
        pairElement.Name.Value = "Pair";
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        Window window = ShowEditor(editor, "scene3d-tab");
        try
        {
            editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
            HeadlessTestHelpers.Render(3);
            Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
            Scene3DItemViewModel root = tab.Roots.Single();
            Scene3DItemViewModel cubeRow = root.Children.Single(item => ReferenceEquals(item.Object, cube));
            Assert.That(cubeRow.Name.Value, Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(typeof(Cube3D))));
            Assert.That(tab.RenameTextOf(cubeRow), Is.EqualTo(string.Empty));

            tab.RenameRow(cubeRow, "Left");
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(cube.Name.Value, Is.EqualTo("Left"));
                Assert.That(pairElement.Name.Value, Is.EqualTo("Pair"));
                Assert.That(cubeRow.Name.Value, Is.EqualTo("Left"));
            });

            tab.DeleteRow(root);
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(scene.Children, Does.Contain(sceneElement));
                Assert.That(sceneElement.Objects, Does.Contain(shape));
                Assert.That(sceneElement.Objects, Does.Not.Contain(scene3D));
                Assert.That(tab.Roots, Is.Empty);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task ClosingTheTabReleasesTheContextAndView()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-close");
        var scene3D = new Scene3D();
        scene3D.Objects.Add(new Cube3D { Name = { Value = "Cube" } });
        AddElement(scene, 0, 0, 10, scene3D);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();
        Window window = ShowEditor(editor, "scene3d-tab");
        try
        {
            WeakReference contextRef = OpenScene3DTab(editor);
            HeadlessTestHelpers.Render(3);
            WeakReference viewRef = new(window.GetVisualDescendants().OfType<Scene3DTabView>().Single());
            editor.DockHost.CloseToolTab(editor.FindToolTab<Scene3DTabViewModel>()!);
            HeadlessTestHelpers.Render(3);
            bool contextCollected = await IsCollectedAsync(contextRef);
            bool viewCollected = await IsCollectedAsync(viewRef);
            Assert.Multiple(() =>
            {
                Assert.That(contextCollected, Is.True);
                Assert.That(viewCollected, Is.True);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task ContextMenuSelectsTheRowAndRunsFrameAndShowOnTimeline()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-menu");
        var scene3D = new Scene3D();
        var cube = new Cube3D { Name = { Value = "Cube" } };
        AddElement(scene, 0, 0, 10, new PortalObject { Count = { Value = 1 } }, scene3D);
        Element cubeElement = AddElement(scene, 1, 0, 10, cube);
        cubeElement.Name.Value = "Cube Element";
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        Window window = ShowEditor(editor, "scene3d-tab-menu");
        try
        {
            editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
            HeadlessTestHelpers.Render(3);
            Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
            Scene3DTabView view = window.GetVisualDescendants().OfType<Scene3DTabView>().Single();
            Scene3DItemViewModel root = tab.Roots.Single();
            Scene3DItemViewModel cubeRow = root.Children.Single(item => ReferenceEquals(item.Object, cube));
            TreeView tree = view.GetVisualDescendants().OfType<TreeView>().Single();
            var menu = (FAMenuFlyout)tree.ContextFlyout!;
            FAMenuFlyoutItem frameItem = menu
                .Items.OfType<FAMenuFlyoutItem>()
                .Single(item => item.Text == Strings.Viewport3D_FrameSelected);
            FAMenuFlyoutItem showItem = menu
                .Items.OfType<FAMenuFlyoutItem>()
                .Single(item => item.Text == Strings.Scene3DTabShowOnTimeline);
            FAMenuFlyoutItem renameItem = menu
                .Items.OfType<FAMenuFlyoutItem>()
                .Single(item => item.Text == Strings.Rename);
            FAMenuFlyoutItem deleteItem = menu
                .Items.OfType<FAMenuFlyoutItem>()
                .Single(item => item.Text == Strings.Delete);
            TextBlock cubeText = RowControl<TextBlock>(view, cubeRow, "NameText");
            cubeText.BringIntoView();
            HeadlessTestHelpers.Render(2);

            HeadlessTestHelpers.Click(cubeText, button: MouseButton.Right);
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(tab.SelectedItem, Is.SameAs(cubeRow));
                Assert.That(frameItem.IsEnabled, Is.False);
                Assert.That(showItem.IsEnabled, Is.True);
                Assert.That(renameItem.IsEnabled, Is.True);
                Assert.That(deleteItem.IsEnabled, Is.True);
            });
            menu.Hide();
            HeadlessTestHelpers.Render(2);

            editor.Player.SelectPreviewTool(PreviewTool.Camera3D);
            var camera = (Beutl.Graphics3D.Camera.PerspectiveCamera)scene3D.Camera.Value!;
            System.Numerics.Vector3 before = camera.Position.Value;
            int undoBaseline = editor.HistoryManager.UndoCount;
            HeadlessTestHelpers.Click(cubeText, button: MouseButton.Right);
            HeadlessTestHelpers.Render(3);
            Assert.That(frameItem.IsEnabled, Is.True);
            frameItem.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(camera.Position.Value, Is.Not.EqualTo(before));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoBaseline + 1));
            });
            menu.Hide();
            HeadlessTestHelpers.Render(2);

            HeadlessTestHelpers.Click(cubeText, button: MouseButton.Right);
            HeadlessTestHelpers.Render(3);
            showItem.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            HeadlessTestHelpers.Render(3);
            Assert.That(editor.GetRequiredService<IEditorSelection>().SelectedObject.Value, Is.SameAs(cubeElement));
            menu.Hide();
            HeadlessTestHelpers.Render(2);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static Window ShowEditor(
        EditViewModel editor,
        string name,
        ThemeVariant? theme = null,
        double width = 1280,
        double height = 900
    )
    {
        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = width,
            Height = height,
            RequestedThemeVariant = theme ?? ThemeVariant.Light,
        };
        window.Show();
        HeadlessTestHelpers.Render(5);
        return window;
    }

    private static Element AddElement(
        Scene scene,
        int layer,
        double start,
        double duration,
        params EngineObject[] objects
    ) => AddElement(scene, layer, start, duration, paired: true, objects);

    private static Element AddElement(
        Scene scene,
        int layer,
        double start,
        double duration,
        bool paired,
        params EngineObject[] objects
    )
    {
        var element = new Element
        {
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.belm")),
            ZIndex = { Value = layer },
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(duration) },
        };
        foreach (EngineObject obj in objects)
        {
            if (paired && obj is IFlowOperator)
                element.AddObject(obj);
            else
                element.Objects.Add(obj);
        }

        scene.Children.Add(element);
        return element;
    }

    private static void RenameWithF2(
        Window window,
        Scene3DTabViewModel tab,
        Scene3DTabView view,
        Scene3DItemViewModel row,
        string name
    )
    {
        TextBlock nameText = RowControl<TextBlock>(view, row, "NameText");
        nameText.BringIntoView();
        HeadlessTestHelpers.Render(2);
        HeadlessTestHelpers.Click(nameText);
        TreeView tree = view.GetVisualDescendants().OfType<TreeView>().Single();
        tree.Focus();
        window.KeyPress(Key.F2, RawInputModifiers.None, PhysicalKey.F2, null);
        window.KeyRelease(Key.F2, RawInputModifiers.None, PhysicalKey.F2, null);
        HeadlessTestHelpers.Render(2);
        FAPickerFlyoutPresenter presenter = window
            .OpenedPopups.Where(popup => popup.IsOpen)
            .Select(popup => popup.Child)
            .OfType<FAPickerFlyoutPresenter>()
            .Single();
        TextBox textBox = presenter.GetVisualDescendants().OfType<TextBox>().Single();
        textBox.Text = name;
        textBox.Focus();
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        HeadlessTestHelpers.Render(3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OpenScene3DTab(EditViewModel editor)
    {
        editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
        return new WeakReference(editor.FindToolTab<Scene3DTabViewModel>()!);
    }

    private static async Task<bool> IsCollectedAsync(WeakReference reference)
    {
        for (int i = 0; reference.IsAlive && i < 10; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(50);
            HeadlessTestHelpers.Settle();
        }

        return !reference.IsAlive;
    }

    private static T RowControl<T>(Control view, Scene3DItemViewModel row, string name)
        where T : Control =>
        view.GetVisualDescendants().OfType<T>().SingleOrDefault(item => item.Name == name && item.DataContext == row)
        ?? throw new InvalidOperationException($"The row's {name} control was not realized.");

    [AvaloniaTest]
    public async Task ContextMenuShowsModelCamerasAndLightsOnlyForModelsAndCapturesTheOpenMenu()
    {
        string directory = Directory.CreateTempSubdirectory("scene3d-model-menu-").FullName;
        try
        {
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-model-menu");
            var scene3D = new Scene3D();
            var noItemsModel = new Model3D
            {
                Name = { Value = "NoItems" },
                Source = { Value = LoadSource(WriteSceneModelFile(directory, "none.gltf", [], 0)) },
            };
            var oneModel = new Model3D
            {
                Name = { Value = "OneCamera" },
                Source = { Value = LoadSource(WriteSceneModelFile(directory, "one.gltf", [("MainCam", false)], 2)) },
            };
            var severalModel = new Model3D
            {
                Name = { Value = "Several" },
                Source =
                {
                    Value = LoadSource(
                        WriteSceneModelFile(
                            directory,
                            "several.gltf",
                            [("Wide", false), (null, false), (null, true)],
                            2
                        )
                    ),
                },
            };
            var cube = new Cube3D { Name = { Value = "NotModel" } };
            scene3D.Objects.Add(noItemsModel);
            scene3D.Objects.Add(oneModel);
            scene3D.Objects.Add(severalModel);
            scene3D.Objects.Add(cube);
            Element sceneElement = AddElement(scene, 0, 0, 10, new PortalObject { Count = { Value = 1 } }, scene3D);
            sceneElement.Name.Value = "3D Scene";
            editor.HistoryManager.Commit();
            editor.HistoryManager.Clear();

            Window window = ShowEditor(editor, "scene3d-tab");
            try
            {
                editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
                HeadlessTestHelpers.Render(3);
                Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
                Scene3DTabView view = window.GetVisualDescendants().OfType<Scene3DTabView>().Single();
                Scene3DItemViewModel root = tab.Roots.Single();
                TreeView tree = view.GetVisualDescendants().OfType<TreeView>().Single();
                var menu = (FAMenuFlyout)tree.ContextFlyout!;

                Scene3DItemViewModel noItemsRow = root.Children.Single(item =>
                    ReferenceEquals(item.Object, noItemsModel)
                );
                OpenRowMenu(view, noItemsRow);
                FAMenuFlyoutItem useCamera = MenuItem(menu);
                FAMenuFlyoutSubItem cameraMenu = MenuCameraSubItem(menu);
                FAMenuFlyoutItem addLights = MenuAddLightsItem(menu);
                FAMenuFlyoutSeparator[] separators = [.. menu.Items.OfType<FAMenuFlyoutSeparator>()];
                Assert.Multiple(() =>
                {
                    Assert.That(useCamera.IsVisible, Is.False);
                    Assert.That(cameraMenu.IsVisible, Is.False);
                    Assert.That(addLights.IsVisible, Is.False);
                    Assert.That(separators, Has.Length.EqualTo(2));
                    Assert.That(separators[0].IsVisible, Is.False);
                    Assert.That(separators[1].IsVisible, Is.True);
                });
                menu.Hide();
                HeadlessTestHelpers.Render(2);

                Scene3DItemViewModel oneRow = root.Children.Single(item => ReferenceEquals(item.Object, oneModel));
                OpenRowMenu(view, oneRow);
                Assert.Multiple(() =>
                {
                    Assert.That(useCamera.IsVisible, Is.True);
                    Assert.That(useCamera.IsEnabled, Is.True);
                    Assert.That(cameraMenu.IsVisible, Is.False);
                    Assert.That(addLights.IsVisible, Is.True);
                    Assert.That(addLights.IsEnabled, Is.True);
                    Assert.That(separators[0].IsVisible, Is.True);
                    Assert.That(useCamera.IconSource, Is.Not.Null);
                    Assert.That(addLights.IconSource, Is.Not.Null);
                });
                TestContext.Out.WriteLine(
                    "Capture one camera: " + ThemeCaptureTests.Capture(window, "scene3d-model-menu-one-camera.png")
                );
                menu.Hide();
                HeadlessTestHelpers.Render(2);

                Scene3DItemViewModel severalRow = root.Children.Single(item =>
                    ReferenceEquals(item.Object, severalModel)
                );
                OpenRowMenu(view, severalRow);
                Assert.Multiple(() =>
                {
                    Assert.That(useCamera.IsVisible, Is.False);
                    Assert.That(cameraMenu.IsVisible, Is.True);
                    Assert.That(cameraMenu.IsEnabled, Is.True);
                    Assert.That(addLights.IsVisible, Is.True);
                    Assert.That(
                        cameraMenu.Items.OfType<FAMenuFlyoutItem>().Select(item => item.Text),
                        Is.EqualTo(
                            new[]
                            {
                                "Wide",
                                TypeDisplayHelpers.GetLocalizedName(typeof(PerspectiveCamera)),
                                TypeDisplayHelpers.GetLocalizedName(typeof(OrthographicCamera)),
                            }
                        )
                    );
                });
                TopLevel top = TopLevel.GetTopLevel(cameraMenu)!;
                top.MouseMove(HeadlessTestHelpers.Center(cameraMenu, top));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => TopLevel.GetTopLevel(cameraMenu.Items.OfType<FAMenuFlyoutItem>().First()) is not null,
                    message: "The submenu did not open."
                );
                HeadlessTestHelpers.Render(3);
                TestContext.Out.WriteLine(
                    "Capture several cameras submenu: "
                        + ThemeCaptureTests.Capture(window, "scene3d-model-menu-cameras-submenu.png")
                );
                menu.Hide();
                HeadlessTestHelpers.Render(2);

                Scene3DItemViewModel cubeRow = root.Children.Single(item => ReferenceEquals(item.Object, cube));
                OpenRowMenu(view, cubeRow);
                Assert.Multiple(() =>
                {
                    Assert.That(useCamera.IsVisible, Is.False);
                    Assert.That(cameraMenu.IsVisible, Is.False);
                    Assert.That(addLights.IsVisible, Is.False);
                    Assert.That(separators[0].IsVisible, Is.False);
                });
                menu.Hide();
                HeadlessTestHelpers.Render(2);
            }
            finally
            {
                window.Close();
                HeadlessTestHelpers.Settle();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task ModelCameraAndLightMenuEntriesFollowTheSceneElementLockAndCameraExpression()
    {
        string directory = Directory.CreateTempSubdirectory("scene3d-model-menu-state-").FullName;
        try
        {
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene3d-tab-model-menu-state");
            var scene3D = new Scene3D();
            var model = new Model3D
            {
                Name = { Value = "Model" },
                Source = { Value = LoadSource(WriteSceneModelFile(directory, "model.gltf", [("Cam", false)], 1)) },
            };
            scene3D.Objects.Add(model);
            Element sceneElement = AddElement(scene, 0, 0, 10, new PortalObject { Count = { Value = 1 } }, scene3D);
            sceneElement.Name.Value = "3D Scene";
            editor.HistoryManager.Commit();
            editor.HistoryManager.Clear();

            Window window = ShowEditor(editor, "scene3d-tab");
            try
            {
                editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
                HeadlessTestHelpers.Render(3);
                Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
                Scene3DTabView view = window.GetVisualDescendants().OfType<Scene3DTabView>().Single();
                Scene3DItemViewModel root = tab.Roots.Single();
                Scene3DItemViewModel row = root.Children.Single(item => ReferenceEquals(item.Object, model));
                TreeView tree = view.GetVisualDescendants().OfType<TreeView>().Single();
                var menu = (FAMenuFlyout)tree.ContextFlyout!;
                FAMenuFlyoutItem useCamera = MenuItem(menu);
                FAMenuFlyoutItem addLights = MenuAddLightsItem(menu);

                editor.GetRequiredService<IElementAttributeService>().SetLocked(sceneElement, true);
                HeadlessTestHelpers.Render(2);
                int undoBaseline = editor.HistoryManager.UndoCount;
                Camera3D cameraBefore = scene3D.Camera.Value!;
                Guid cameraId = cameraBefore.Id.Value;
                Light3D[] lightsBefore = [.. scene3D.Lights];
                OpenRowMenu(view, row);
                Assert.Multiple(() =>
                {
                    Assert.That(useCamera.IsVisible, Is.True);
                    Assert.That(useCamera.IsEnabled, Is.False);
                    Assert.That(addLights.IsVisible, Is.True);
                    Assert.That(addLights.IsEnabled, Is.False);
                    Assert.That(tab.CanUseModelCamera(row), Is.False);
                    Assert.That(tab.CanAddModelLights(row), Is.False);
                });
                tab.UseModelCamera(row, 0);
                tab.AddModelLights(row);
                Assert.Multiple(() =>
                {
                    Assert.That(scene3D.Camera.Value, Is.SameAs(cameraBefore));
                    Assert.That(scene3D.Camera.Value!.Id.Value, Is.EqualTo(cameraId));
                    Assert.That(scene3D.Lights, Is.EqualTo(lightsBefore));
                    Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoBaseline));
                });
                menu.Hide();
                HeadlessTestHelpers.Render(2);

                editor.GetRequiredService<IElementAttributeService>().SetLocked(sceneElement, false);
                scene3D.Camera.Expression = new ConstantExpression<Camera3D?>(cameraBefore);
                HeadlessTestHelpers.Render(2);
                int expressionBaseline = editor.HistoryManager.UndoCount;
                OpenRowMenu(view, row);
                Assert.Multiple(() =>
                {
                    Assert.That(useCamera.IsVisible, Is.True);
                    Assert.That(useCamera.IsEnabled, Is.False);
                    Assert.That(addLights.IsEnabled, Is.True);
                    Assert.That(tab.CanUseModelCamera(row), Is.False);
                    Assert.That(tab.CanAddModelLights(row), Is.True);
                });
                tab.UseModelCamera(row, 0);
                Assert.Multiple(() =>
                {
                    Assert.That(scene3D.Camera.Value, Is.SameAs(cameraBefore));
                    Assert.That(scene3D.Camera.HasExpression, Is.True);
                    Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(expressionBaseline));
                });
                menu.Hide();
                HeadlessTestHelpers.Render(2);
            }
            finally
            {
                window.Close();
                HeadlessTestHelpers.Settle();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task UsingModelCameraAndAddingLightsUndoesAndRedoesAsOneStepEach()
    {
        string directory = Directory.CreateTempSubdirectory("scene3d-model-menu-actions-").FullName;
        try
        {
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
                "scene3d-tab-model-menu-actions"
            );
            var scene3D = new Scene3D();
            var existingLight = new DirectionalLight3D { Name = { Value = "Existing Light" } };
            scene3D.Lights.Add(existingLight);
            var model = new Model3D
            {
                Name = { Value = "Model" },
                Source =
                {
                    Value = LoadSource(
                        WriteSceneModelFile(directory, "model.gltf", [("Wide", false), (null, false), (null, true)], 2)
                    ),
                },
            };
            scene3D.Objects.Add(model);
            Element sceneElement = AddElement(scene, 0, 0, 10, new PortalObject { Count = { Value = 1 } }, scene3D);
            sceneElement.Name.Value = "3D Scene";
            editor.HistoryManager.Commit();
            editor.HistoryManager.Clear();

            Window window = ShowEditor(editor, "scene3d-tab");
            try
            {
                editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
                HeadlessTestHelpers.Render(3);
                Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
                Scene3DTabView view = window.GetVisualDescendants().OfType<Scene3DTabView>().Single();
                Scene3DItemViewModel root = tab.Roots.Single();
                Scene3DItemViewModel row = root.Children.Single(item => ReferenceEquals(item.Object, model));
                TreeView tree = view.GetVisualDescendants().OfType<TreeView>().Single();
                var menu = (FAMenuFlyout)tree.ContextFlyout!;
                FAMenuFlyoutSubItem cameraMenu = MenuCameraSubItem(menu);
                FAMenuFlyoutItem addLights = MenuAddLightsItem(menu);

                Camera3D originalCamera = scene3D.Camera.Value!;
                Guid originalCameraId = originalCamera.Id.Value;
                int cameraBaseline = editor.HistoryManager.UndoCount;
                OpenRowMenu(view, row);
                var cameraItems = cameraMenu.Items.OfType<FAMenuFlyoutItem>().ToArray();
                Assert.That(cameraItems, Has.Length.EqualTo(3));
                cameraItems[0].RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                HeadlessTestHelpers.Render(3);
                Camera3D newCamera = scene3D.Camera.Value!;
                Guid newCameraId = newCamera.Id.Value;
                Assert.Multiple(() =>
                {
                    Assert.That(newCamera, Is.Not.SameAs(originalCamera));
                    Assert.That(newCamera.Id.Value, Is.Not.EqualTo(originalCameraId));
                    Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(cameraBaseline + 1));
                    Assert.That(tab.SelectedItem, Is.SameAs(row));
                });
                menu.Hide();
                HeadlessTestHelpers.Render(2);

                editor.HistoryManager.Undo();
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(scene3D.Camera.Value, Is.SameAs(originalCamera));
                    Assert.That(scene3D.Camera.Value!.Id.Value, Is.EqualTo(originalCameraId));
                    Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(cameraBaseline));
                });
                editor.HistoryManager.Redo();
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(scene3D.Camera.Value, Is.SameAs(newCamera));
                    Assert.That(scene3D.Camera.Value!.Id.Value, Is.EqualTo(newCameraId));
                    Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(cameraBaseline + 1));
                });

                Light3D[] originalLights = [.. scene3D.Lights];
                Guid[] originalLightIds = [.. originalLights.Select(light => light.Id.Value)];
                int lightsBaseline = editor.HistoryManager.UndoCount;
                OpenRowMenu(view, row);
                addLights.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                HeadlessTestHelpers.Render(3);
                Light3D[] addedLights = [.. scene3D.Lights.Skip(originalLights.Length)];
                Guid[] addedLightIds = [.. addedLights.Select(light => light.Id.Value)];
                Assert.Multiple(() =>
                {
                    Assert.That(originalLights, Has.Length.EqualTo(1));
                    Assert.That(addedLights, Has.Length.EqualTo(2));
                    Assert.That(addedLights.Select(light => light.Id.Value).Distinct().Count(), Is.EqualTo(2));
                    Assert.That(scene3D.Lights[0], Is.SameAs(originalLights[0]));
                    Assert.That(scene3D.Lights[0].Id.Value, Is.EqualTo(originalLightIds[0]));
                    Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(lightsBaseline + 1));
                    Assert.That(tab.SelectedItem, Is.SameAs(row));
                });
                menu.Hide();
                HeadlessTestHelpers.Render(2);

                editor.HistoryManager.Undo();
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(scene3D.Lights, Has.Count.EqualTo(originalLights.Length));
                    Assert.That(scene3D.Lights[0], Is.SameAs(originalLights[0]));
                    Assert.That(scene3D.Lights[0].Id.Value, Is.EqualTo(originalLightIds[0]));
                    Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(lightsBaseline));
                });
                editor.HistoryManager.Redo();
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(scene3D.Lights, Has.Count.EqualTo(originalLights.Length + 2));
                    Assert.That(scene3D.Lights[0], Is.SameAs(originalLights[0]));
                    for (int i = 0; i < addedLights.Length; i++)
                    {
                        Assert.That(scene3D.Lights[originalLights.Length + i], Is.SameAs(addedLights[i]));
                        Assert.That(scene3D.Lights[originalLights.Length + i].Id.Value, Is.EqualTo(addedLightIds[i]));
                    }
                    Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(lightsBaseline + 1));
                });
            }
            finally
            {
                window.Close();
                HeadlessTestHelpers.Settle();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task ContextMenuShowsModelAnimationsOnlyForModelsAndCapturesTheAnimationSubmenu()
    {
        string directory = Directory.CreateTempSubdirectory("scene3d-model-animation-menu-").FullName;
        try
        {
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
                "scene3d-tab-model-animation-menu"
            );
            var scene3D = new Scene3D();
            var noAnimationModel = new Model3D
            {
                Name = { Value = "NoAnimation" },
                Source = { Value = LoadSource(WriteSceneModelFile(directory, "none.gltf", [], 0)) },
            };
            var oneAnimationModel = new Model3D
            {
                Name = { Value = "OneAnimation" },
                Source =
                {
                    Value = LoadSource(
                        WriteSceneModelFile(
                            directory,
                            "one.gltf",
                            [],
                            0,
                            [
                                new SceneModelAnimation(
                                    "Move",
                                    [new SceneModelChannel(0, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0])]
                                ),
                            ]
                        )
                    ),
                },
            };
            var severalAnimationModel = new Model3D
            {
                Name = { Value = "SeveralAnimations" },
                Source =
                {
                    Value = LoadSource(
                        WriteSceneModelFile(
                            directory,
                            "several.gltf",
                            [],
                            0,
                            [
                                new SceneModelAnimation(
                                    "First",
                                    [new SceneModelChannel(0, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0])]
                                ),
                                new SceneModelAnimation(
                                    "Second",
                                    [
                                        new SceneModelChannel(
                                            0,
                                            "rotation",
                                            [0f, 1f],
                                            [0, 0, 0, 1, 0, 0, MathF.Sqrt(0.5f), MathF.Sqrt(0.5f)]
                                        ),
                                    ]
                                ),
                                new SceneModelAnimation(
                                    null,
                                    [new SceneModelChannel(0, "scale", [0f, 1f], [1, 1, 1, 2, 2, 2])]
                                ),
                            ]
                        )
                    ),
                },
            };
            var cube = new Cube3D { Name = { Value = "NotModel" } };
            scene3D.Objects.Add(noAnimationModel);
            scene3D.Objects.Add(oneAnimationModel);
            scene3D.Objects.Add(severalAnimationModel);
            scene3D.Objects.Add(cube);
            Element sceneElement = AddElement(scene, 0, 0, 10, new PortalObject { Count = { Value = 1 } }, scene3D);
            sceneElement.Name.Value = "3D Scene";
            editor.HistoryManager.Commit();
            editor.HistoryManager.Clear();

            Window window = ShowEditor(editor, "scene3d-tab");
            try
            {
                editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
                HeadlessTestHelpers.Render(3);
                Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
                Scene3DTabView view = window.GetVisualDescendants().OfType<Scene3DTabView>().Single();
                Scene3DItemViewModel root = tab.Roots.Single();
                TreeView tree = view.GetVisualDescendants().OfType<TreeView>().Single();
                var menu = (FAMenuFlyout)tree.ContextFlyout!;
                FAMenuFlyoutItem applyAnimation = MenuAnimationItem(menu);
                FAMenuFlyoutSubItem animationMenu = MenuAnimationSubItem(menu);
                FAMenuFlyoutSeparator[] separators = [.. menu.Items.OfType<FAMenuFlyoutSeparator>()];

                Scene3DItemViewModel noAnimationRow = root.Children.Single(item =>
                    ReferenceEquals(item.Object, noAnimationModel)
                );
                OpenRowMenu(view, noAnimationRow);
                Assert.Multiple(() =>
                {
                    Assert.That(applyAnimation.IsVisible, Is.False);
                    Assert.That(animationMenu.IsVisible, Is.False);
                    Assert.That(separators[0].IsVisible, Is.False);
                });
                menu.Hide();
                HeadlessTestHelpers.Render(2);

                Scene3DItemViewModel oneAnimationRow = root.Children.Single(item =>
                    ReferenceEquals(item.Object, oneAnimationModel)
                );
                OpenRowMenu(view, oneAnimationRow);
                Assert.Multiple(() =>
                {
                    Assert.That(applyAnimation.IsVisible, Is.True);
                    Assert.That(applyAnimation.IsEnabled, Is.True);
                    Assert.That(animationMenu.IsVisible, Is.False);
                    Assert.That(separators[0].IsVisible, Is.True);
                    Assert.That(applyAnimation.IconSource, Is.Not.Null);
                });
                TestContext.Out.WriteLine(
                    "Capture one animation: "
                        + ThemeCaptureTests.Capture(window, "scene3d-model-menu-one-animation.png")
                );
                menu.Hide();
                HeadlessTestHelpers.Render(2);

                Scene3DItemViewModel severalAnimationRow = root.Children.Single(item =>
                    ReferenceEquals(item.Object, severalAnimationModel)
                );
                OpenRowMenu(view, severalAnimationRow);
                Assert.Multiple(() =>
                {
                    Assert.That(applyAnimation.IsVisible, Is.False);
                    Assert.That(animationMenu.IsVisible, Is.True);
                    Assert.That(animationMenu.IsEnabled, Is.True);
                    Assert.That(animationMenu.IconSource, Is.Not.Null);
                    Assert.That(
                        animationMenu.Items.OfType<FAMenuFlyoutItem>().Select(item => item.Text),
                        Is.EqualTo(new[] { "First", "Second", $"{Strings.Animation} 3" })
                    );
                });
                TopLevel top = TopLevel.GetTopLevel(animationMenu)!;
                top.MouseMove(HeadlessTestHelpers.Center(animationMenu, top));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => TopLevel.GetTopLevel(animationMenu.Items.OfType<FAMenuFlyoutItem>().First()) is not null,
                    message: "The animation submenu did not open."
                );
                HeadlessTestHelpers.Render(3);
                TestContext.Out.WriteLine(
                    "Capture several animations submenu: "
                        + ThemeCaptureTests.Capture(window, "scene3d-model-menu-animations-submenu.png")
                );
                menu.Hide();
                HeadlessTestHelpers.Render(2);

                Scene3DItemViewModel cubeRow = root.Children.Single(item => ReferenceEquals(item.Object, cube));
                OpenRowMenu(view, cubeRow);
                Assert.Multiple(() =>
                {
                    Assert.That(applyAnimation.IsVisible, Is.False);
                    Assert.That(animationMenu.IsVisible, Is.False);
                    Assert.That(separators[0].IsVisible, Is.False);
                });
                menu.Hide();
                HeadlessTestHelpers.Render(2);
            }
            finally
            {
                window.Close();
                HeadlessTestHelpers.Settle();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task ApplyingModelAnimationFromMenuFollowsLockAndUndoesRedoesAsOneStep()
    {
        string directory = Directory.CreateTempSubdirectory("scene3d-model-animation-apply-").FullName;
        try
        {
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
                "scene3d-tab-model-animation-apply"
            );
            var scene3D = new Scene3D();
            var model = new Model3D
            {
                Name = { Value = "Model" },
                Source =
                {
                    Value = LoadSource(
                        WriteSceneModelFile(
                            directory,
                            "model.gltf",
                            [],
                            0,
                            [
                                new SceneModelAnimation(
                                    "Move",
                                    [
                                        new SceneModelChannel(0, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0]),
                                        new SceneModelChannel(
                                            0,
                                            "rotation",
                                            [0f, 1f],
                                            [0, 0, 0, 1, 0, 0, MathF.Sqrt(0.5f), MathF.Sqrt(0.5f)]
                                        ),
                                        new SceneModelChannel(1, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0]),
                                        new SceneModelChannel(
                                            1,
                                            "rotation",
                                            [0f, 1f],
                                            [0, 0, 0, 1, 0, 0, MathF.Sqrt(0.5f), MathF.Sqrt(0.5f)]
                                        ),
                                    ]
                                ),
                            ],
                            extraMeshNodes: 1
                        )
                    ),
                },
            };
            scene3D.Objects.Add(model);
            Element sceneElement = AddElement(scene, 0, 0, 10, new PortalObject { Count = { Value = 1 } }, scene3D);
            sceneElement.Name.Value = "3D Scene";
            editor.HistoryManager.Commit();
            editor.HistoryManager.Clear();

            Window window = ShowEditor(editor, "scene3d-tab");
            try
            {
                editor.DockHost.OpenToolTabFromExtension(Scene3DTabExtension.Instance, target: null);
                HeadlessTestHelpers.Render(3);
                Scene3DTabViewModel tab = editor.FindToolTab<Scene3DTabViewModel>()!;
                Scene3DTabView view = window.GetVisualDescendants().OfType<Scene3DTabView>().Single();
                Scene3DItemViewModel root = tab.Roots.Single();
                Scene3DItemViewModel row = root.Children.Single(item => ReferenceEquals(item.Object, model));
                TreeView tree = view.GetVisualDescendants().OfType<TreeView>().Single();
                var menu = (FAMenuFlyout)tree.ContextFlyout!;
                FAMenuFlyoutItem applyAnimation = MenuAnimationItem(menu);
                MeshObject3D[] parts = [.. model.Children.OfType<MeshObject3D>()];
                Assert.That(parts, Has.Length.EqualTo(2));
                MeshObject3D part = parts[0];
                MeshObject3D otherPart = parts[1];

                editor.GetRequiredService<IElementAttributeService>().SetLocked(sceneElement, true);
                HeadlessTestHelpers.Render(2);
                int undoBaseline = editor.HistoryManager.UndoCount;
                OpenRowMenu(view, row);
                Assert.Multiple(() =>
                {
                    Assert.That(applyAnimation.IsVisible, Is.True);
                    Assert.That(applyAnimation.IsEnabled, Is.False);
                    Assert.That(tab.CanApplyModelAnimation(row), Is.False);
                });
                tab.ApplyModelAnimation(row, 0);
                Assert.Multiple(() =>
                {
                    Assert.That(part.Position.GetKeyFrameAnimation(), Is.Null);
                    Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoBaseline));
                });
                menu.Hide();
                HeadlessTestHelpers.Render(2);

                editor.GetRequiredService<IElementAttributeService>().SetLocked(sceneElement, false);
                HeadlessTestHelpers.Render(2);
                Assert.That(tab.CanApplyModelAnimation(row), Is.True);
                int applyBaseline = editor.HistoryManager.UndoCount;
                OpenRowMenu(view, row);
                Assert.That(applyAnimation.IsEnabled, Is.True);
                applyAnimation.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                HeadlessTestHelpers.Render(3);
                KeyFrameAnimation<Vector3>? positionAnimation = part.Position.GetKeyFrameAnimation();
                KeyFrameAnimation<Vector3>? rotationAnimation = part.Rotation.GetKeyFrameAnimation();
                KeyFrameAnimation<Vector3>? otherPositionAnimation = otherPart.Position.GetKeyFrameAnimation();
                KeyFrameAnimation<Vector3>? otherRotationAnimation = otherPart.Rotation.GetKeyFrameAnimation();
                Assert.Multiple(() =>
                {
                    Assert.That(positionAnimation, Is.Not.Null);
                    Assert.That(rotationAnimation, Is.Not.Null);
                    Assert.That(otherPositionAnimation, Is.Not.Null);
                    Assert.That(otherRotationAnimation, Is.Not.Null);
                    Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(applyBaseline + 1));
                    Assert.That(tab.SelectedItem, Is.SameAs(row));
                });
                menu.Hide();
                HeadlessTestHelpers.Render(2);

                editor.HistoryManager.Undo();
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(part.Position.GetKeyFrameAnimation(), Is.Null);
                    Assert.That(part.Rotation.GetKeyFrameAnimation(), Is.Null);
                    Assert.That(otherPart.Position.GetKeyFrameAnimation(), Is.Null);
                    Assert.That(otherPart.Rotation.GetKeyFrameAnimation(), Is.Null);
                    Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(applyBaseline));
                });
                editor.HistoryManager.Redo();
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(part.Position.GetKeyFrameAnimation(), Is.SameAs(positionAnimation));
                    Assert.That(part.Rotation.GetKeyFrameAnimation(), Is.SameAs(rotationAnimation));
                    Assert.That(otherPart.Position.GetKeyFrameAnimation(), Is.SameAs(otherPositionAnimation));
                    Assert.That(otherPart.Rotation.GetKeyFrameAnimation(), Is.SameAs(otherRotationAnimation));
                    Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(applyBaseline + 1));
                });
            }
            finally
            {
                window.Close();
                HeadlessTestHelpers.Settle();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void OpenRowMenu(Scene3DTabView view, Scene3DItemViewModel row)
    {
        TextBlock name = RowControl<TextBlock>(view, row, "NameText");
        name.BringIntoView();
        HeadlessTestHelpers.Render(2);
        HeadlessTestHelpers.Click(name, button: MouseButton.Right);
        HeadlessTestHelpers.Render(3);
    }

    private static FAMenuFlyoutItem MenuItem(FAMenuFlyout menu) =>
        menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.Scene3DTabUseCamera);

    private static FAMenuFlyoutSubItem MenuCameraSubItem(FAMenuFlyout menu) =>
        menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.Scene3DTabUseCamera);

    private static FAMenuFlyoutItem MenuAddLightsItem(FAMenuFlyout menu) =>
        menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.Scene3DTabAddLights);

    private static FAMenuFlyoutItem MenuAnimationItem(FAMenuFlyout menu) =>
        menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.Scene3DTabApplyAnimation);

    private static FAMenuFlyoutSubItem MenuAnimationSubItem(FAMenuFlyout menu) =>
        menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.Scene3DTabApplyAnimation);

    private static ModelSource LoadSource(string path)
    {
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        return source;
    }

    private static string WriteSceneModelFile(
        string directory,
        string fileName,
        (string? Name, bool Orthographic)[] cameras,
        int lightCount,
        SceneModelAnimation[]? animations = null,
        int extraMeshNodes = 0
    )
    {
        var nodes = new List<JsonObject>
        {
            new() { ["name"] = "ModelMesh", ["mesh"] = 0 },
        };
        var cameraJson = new JsonArray();
        for (int i = 0; i < cameras.Length; i++)
        {
            cameraJson.Add(
                cameras[i].Orthographic
                    ? new JsonObject
                    {
                        ["type"] = "orthographic",
                        ["orthographic"] = new JsonObject
                        {
                            ["xmag"] = 4,
                            ["ymag"] = 2,
                            ["znear"] = 0.1,
                            ["zfar"] = 100,
                        },
                    }
                    : new JsonObject
                    {
                        ["type"] = "perspective",
                        ["perspective"] = new JsonObject
                        {
                            ["yfov"] = 1.0471976,
                            ["aspectRatio"] = 1.7777778,
                            ["znear"] = 0.1,
                            ["zfar"] = 100,
                        },
                    }
            );
            var node = new JsonObject { ["camera"] = i };
            if (cameras[i].Name != null)
                node["name"] = cameras[i].Name;
            nodes.Add(node);
        }

        var lightJson = new JsonArray();
        for (int i = 0; i < lightCount; i++)
        {
            lightJson.Add(
                new JsonObject
                {
                    ["type"] = "point",
                    ["color"] = new JsonArray(1, 1, 1),
                    ["intensity"] = 1,
                }
            );
            nodes.Add(
                new JsonObject
                {
                    ["name"] = $"Light{i}",
                    ["extensions"] = new JsonObject { ["KHR_lights_punctual"] = new JsonObject { ["light"] = i } },
                }
            );
        }
        for (int i = 0; i < extraMeshNodes; i++)
        {
            nodes.Add(new JsonObject { ["name"] = $"ExtraMesh{i}", ["mesh"] = 0 });
        }

        var buffer = new List<byte>();
        var bufferViews = new JsonArray();
        var accessors = new JsonArray();

        int AddAccessor(float[] values, int stride, bool addMinMax, string type)
        {
            while (buffer.Count % 4 != 0)
                buffer.Add(0);
            int offset = buffer.Count;
            byte[] bytes = values.SelectMany(BitConverter.GetBytes).ToArray();
            buffer.AddRange(bytes);
            bufferViews.Add(
                new JsonObject
                {
                    ["buffer"] = 0,
                    ["byteOffset"] = offset,
                    ["byteLength"] = bytes.Length,
                    ["target"] = 34962,
                }
            );
            var accessor = new JsonObject
            {
                ["bufferView"] = bufferViews.Count - 1,
                ["componentType"] = 5126,
                ["count"] = values.Length / stride,
                ["type"] = type,
            };
            if (addMinMax)
            {
                if (stride == 1)
                {
                    accessor["min"] = new JsonArray(values.Min());
                    accessor["max"] = new JsonArray(values.Max());
                }
                else
                {
                    accessor["min"] = new JsonArray(0, 0, 0);
                    accessor["max"] = new JsonArray(1, 1, 0);
                }
            }

            accessors.Add(accessor);
            return accessors.Count - 1;
        }

        int positionAccessor = AddAccessor([0, 0, 0, 1, 0, 0, 0, 1, 0], 3, true, "VEC3");
        var gltfAnimations = new JsonArray();
        foreach (SceneModelAnimation animation in animations ?? [])
        {
            var channelsJson = new JsonArray();
            var samplersJson = new JsonArray();
            foreach (SceneModelChannel channel in animation.Channels)
            {
                int input = AddAccessor(channel.Times, 1, true, "SCALAR");
                int output =
                    channel.Path == "rotation"
                        ? AddAccessor(channel.Values, 4, false, "VEC4")
                        : AddAccessor(channel.Values, 3, false, "VEC3");
                samplersJson.Add(
                    new JsonObject
                    {
                        ["input"] = input,
                        ["output"] = output,
                        ["interpolation"] = "LINEAR",
                    }
                );
                channelsJson.Add(
                    new JsonObject
                    {
                        ["sampler"] = samplersJson.Count - 1,
                        ["target"] = new JsonObject { ["node"] = channel.Node, ["path"] = channel.Path },
                    }
                );
            }

            var animationJson = new JsonObject { ["channels"] = channelsJson, ["samplers"] = samplersJson };
            if (animation.Name != null)
                animationJson["name"] = animation.Name;
            gltfAnimations.Add(animationJson);
        }

        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(
                new JsonObject
                {
                    ["nodes"] = new JsonArray([.. Enumerable.Range(0, nodes.Count).Select(i => (JsonNode)i)]),
                }
            ),
            ["nodes"] = new JsonArray([.. nodes.Select(node => (JsonNode)node)]),
            ["meshes"] = new JsonArray(
                new JsonObject
                {
                    ["primitives"] = new JsonArray(
                        new JsonObject
                        {
                            ["attributes"] = new JsonObject { ["POSITION"] = positionAccessor },
                            ["mode"] = 4,
                        }
                    ),
                }
            ),
            ["buffers"] = new JsonArray(
                new JsonObject
                {
                    ["uri"] = "data:application/octet-stream;base64," + Convert.ToBase64String(buffer.ToArray()),
                    ["byteLength"] = buffer.Count,
                }
            ),
            ["bufferViews"] = bufferViews,
            ["accessors"] = accessors,
        };
        if (cameras.Length > 0)
            root["cameras"] = cameraJson;
        if (lightCount > 0)
        {
            root["extensionsUsed"] = new JsonArray("KHR_lights_punctual");
            root["extensions"] = new JsonObject { ["KHR_lights_punctual"] = new JsonObject { ["lights"] = lightJson } };
        }
        if (animations is { Length: > 0 })
            root["animations"] = gltfAnimations;

        string path = Path.Combine(directory, fileName);
        File.WriteAllText(path, root.ToJsonString());
        return path;
    }

    private sealed record SceneModelAnimation(string? Name, SceneModelChannel[] Channels);

    private sealed record SceneModelChannel(int Node, string Path, float[] Times, float[] Values);

    private sealed class ConstantExpression<T>(T value) : IExpression<T>
    {
        public string ExpressionString => "test constant";

        public bool Validate(out string? error)
        {
            error = null;
            return true;
        }

        public T Evaluate(ExpressionContext context) => value;
    }
}
