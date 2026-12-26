using System.Numerics;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Editor.Services;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Primitives;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

public partial class PlayerViewPlaybackInputTests
{
    [AvaloniaTest]
    [TestCase("Cube")]
    [TestCase("Light")]
    public async Task DeletingSelectedItem_ClearsSelection(string kind)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Object3D cube = scene.Objects.Single();
        var light = new PointLight3D { Position = { Value = new Vector3(5, 6, 7) } };
        if (kind == "Light")
            scene.Lights.Add(light);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            if (kind == "Cube")
                editor.Player.Set3DSelection(scene, [cube], primary: cube);
            else
                editor.Player.Set3DLightSelection(scene, light);
            Assert.That(editor.Player.ShowGizmoTransformHud.Value, Is.True);

            int undoBefore = editor.HistoryManager.UndoCount;
            if (kind == "Cube")
                scene.Objects.Remove(cube);
            else
                scene.Lights.Remove(light);
            editor.HistoryManager.Commit();

            AssertSelectionCleared(editor, scene);
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoBefore + 1));

            editor.HistoryManager.Undo();
            bool inList =
                kind == "Cube"
                    ? scene.Objects.Any(o => o.Id.Value == cube.Id.Value)
                    : scene.Lights.Any(l => l.Id.Value == light.Id.Value);
            Assert.That(inList, Is.True);
            AssertSelectionCleared(editor, scene);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task DeletingSelectedCube_BlocksHudEdits()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Object3D cube = scene.Objects.Single();
        cube.Position.Value = new Vector3(5, 6, 7);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.Set3DSelection(scene, [cube], primary: cube);
            await PreparePreview(view, window);
            Vector3 position = cube.Position.Value;

            scene.Objects.Remove(cube);
            editor.HistoryManager.Commit();

            AssertSelectionCleared(editor, scene);
            Assert.That(editor.Player.PreviewGizmoHudValues(1, 2, 3), Is.False);
            Assert.That(cube.Position.Value, Is.EqualTo(position));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task DeletingOneOfSeveralSelectedCubes_KeepsOtherSelectionAndPromotesPrimary()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var primary = (Cube3D)scene.Objects.Single();
        var second = new Cube3D();
        var third = new Cube3D();
        scene.Objects.Add(second);
        scene.Objects.Add(third);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.Set3DSelection(scene, [primary, second, third], primary: primary);
            Assert.That(editor.Player.ShowGizmoTransformHud.Value, Is.True);

            scene.Objects.Remove(second);
            editor.HistoryManager.Commit();

            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.Selected3DObjects, Is.EqualTo(new[] { primary, third }));
                Assert.That(editor.Player.PrimarySelected3DObject, Is.SameAs(primary));
                Assert.That(scene.GizmoTarget.Value, Is.EqualTo(primary.Id.Value));
                Assert.That(scene.GizmoTargets.Value, Is.EquivalentTo(new[] { primary.Id.Value, third.Id.Value }));
            });

            scene.Objects.Remove(primary);
            editor.HistoryManager.Commit();

            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.Selected3DObjects, Is.EqualTo(new[] { third }));
                Assert.That(editor.Player.PrimarySelected3DObject, Is.SameAs(third));
                Assert.That(scene.GizmoTarget.Value, Is.EqualTo(third.Id.Value));
                Assert.That(scene.GizmoTargets.Value, Is.Null);
                Assert.That(editor.Player.ShowGizmoTransformHud.Value, Is.True);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task DeletingGroupOfSelectedCube_ClearsSelection()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Object3D cube = scene.Objects.Single();
        var group = new Group3D();
        scene.Objects.Remove(cube);
        group.Children.Add(cube);
        scene.Objects.Add(group);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.Set3DSelection(scene, [cube], primary: cube);
            Assert.That(editor.Player.ShowGizmoTransformHud.Value, Is.True);

            scene.Objects.Remove(group);
            editor.HistoryManager.Commit();

            AssertSelectionCleared(editor, scene);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task MovingSelectedCubeIntoGroup_KeepsSelection()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Object3D cube = scene.Objects.Single();
        var group = new Group3D();
        scene.Objects.Add(group);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.Set3DSelection(scene, [cube], primary: cube);
            Assert.That(editor.Player.ShowGizmoTransformHud.Value, Is.True);

            scene.Objects.Remove(cube);
            group.Children.Add(cube);
            editor.HistoryManager.Commit();

            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.Selected3DObjects, Is.EqualTo(new[] { cube }));
                Assert.That(editor.Player.PrimarySelected3DObject, Is.SameAs(cube));
                Assert.That(editor.Player.HasSelected3DObject.Value, Is.True);
                Assert.That(editor.Player.ShowGizmoTransformHud.Value, Is.True);
                Assert.That(scene.GizmoTarget.Value, Is.EqualTo(cube.Id.Value));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task FlowLight_StaysSelected_UntilItsElementIsRemoved()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Element sceneElement = editor.Scene.Children.Single();
        PortalObject? portal = sceneElement.Objects.OfType<PortalObject>().FirstOrDefault();
        if (portal is null)
        {
            portal = new PortalObject();
            sceneElement.Objects.Insert(0, portal);
        }

        portal.Count.Value = 1;
        var light = new PointLight3D { Position = { Value = new Vector3(-180, 120, 0) } };
        ElementAddResult added = await TestShell.AddElementAsync(
            editor,
            () => light,
            MediaTime.Zero,
            MediaTime.FromSeconds(1),
            layer: 1
        );
        Assert.That(added.Elements, Has.Count.EqualTo(1));
        Element lightElement = added.Elements.Single();
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor, sceneElement);
        try
        {
            Point marker = ProjectLightMarker(editor, scene, light, view, window);
            window.MouseDown(marker, MouseButton.Left);
            window.MouseUp(marker, MouseButton.Left);
            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.Selected3DLight, Is.SameAs(light));
                Assert.That(scene.GizmoLight.Value, Is.EqualTo(light.Id.Value));
            });

            editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(2));
            scene.AmbientIntensity.Value = 0.5f;
            editor.HistoryManager.Commit();

            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.Selected3DLight, Is.SameAs(light));
                Assert.That(scene.GizmoLight.Value, Is.EqualTo(light.Id.Value));
                Assert.That(editor.Player.ShowGizmoTransformHud.Value, Is.True);
            });

            editor.Scene.Children.Remove(lightElement);
            editor.HistoryManager.Commit();

            AssertSelectionCleared(editor, scene);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task RemovingSceneElement_ClearsSelectedFlowLightAndActiveScene()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Element sceneElement = editor.Scene.Children.Single();
        PortalObject? portal = sceneElement.Objects.OfType<PortalObject>().FirstOrDefault();
        if (portal is null)
        {
            portal = new PortalObject();
            sceneElement.Objects.Insert(0, portal);
        }

        portal.Count.Value = 1;
        var light = new PointLight3D { Position = { Value = new Vector3(-180, 120, 0) } };
        ElementAddResult added = await TestShell.AddElementAsync(
            editor,
            () => light,
            MediaTime.Zero,
            MediaTime.FromSeconds(1),
            layer: 1
        );
        Assert.That(added.Elements, Has.Count.EqualTo(1));
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor, sceneElement);
        try
        {
            Point marker = ProjectLightMarker(editor, scene, light, view, window);
            window.MouseDown(marker, MouseButton.Left);
            window.MouseUp(marker, MouseButton.Left);
            Assert.That(editor.Player.Selected3DLight, Is.SameAs(light));

            editor.Scene.Children.Remove(sceneElement);
            editor.HistoryManager.Commit();

            AssertSelectionCleared(editor, scene);
            Assert.That(editor.Player.Active3DScene, Is.Null);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task UndoingAddedAndSelectedCube_ClearsSelection()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            var added = new Cube3D();
            scene.Objects.Add(added);
            editor.HistoryManager.Commit();
            editor.Player.Set3DSelection(scene, [added], primary: added);
            Assert.That(editor.Player.ShowGizmoTransformHud.Value, Is.True);

            editor.HistoryManager.Undo();

            AssertSelectionCleared(editor, scene);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task UnrelatedCommit_AndDisablingSelectedCube_KeepSelection()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Object3D cube = scene.Objects.Single();
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.Set3DSelection(scene, [cube], primary: cube);
            Assert.That(editor.Player.ShowGizmoTransformHud.Value, Is.True);

            scene.AmbientIntensity.Value = 0.5f;
            editor.HistoryManager.Commit();

            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.Selected3DObjects, Is.EqualTo(new[] { cube }));
                Assert.That(editor.Player.PrimarySelected3DObject, Is.SameAs(cube));
                Assert.That(editor.Player.HasSelected3DObject.Value, Is.True);
                Assert.That(editor.Player.ShowGizmoTransformHud.Value, Is.True);
                Assert.That(scene.GizmoTarget.Value, Is.EqualTo(cube.Id.Value));
            });

            cube.IsEnabled.Value = false;
            editor.HistoryManager.Commit();

            Assert.That(cube.IsEnabled.Value, Is.False);
            Assert.Multiple(() =>
            {
                Assert.That(editor.Player.Selected3DObjects, Is.EqualTo(new[] { cube }));
                Assert.That(editor.Player.PrimarySelected3DObject, Is.SameAs(cube));
                Assert.That(editor.Player.HasSelected3DObject.Value, Is.True);
                Assert.That(editor.Player.ShowGizmoTransformHud.Value, Is.True);
                Assert.That(scene.GizmoTarget.Value, Is.EqualTo(cube.Id.Value));
            });
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertSelectionCleared(EditViewModel editor, Scene3D scene)
    {
        PlayerViewModel player = editor.Player;
        Assert.Multiple(() =>
        {
            Assert.That(player.Selected3DObjects, Is.Empty);
            Assert.That(player.Selected3DLight, Is.Null);
            Assert.That(player.PrimarySelected3DObject, Is.Null);
            Assert.That(player.HasSelected3DObject.Value, Is.False);
            Assert.That(player.ShowGizmoTransformHud.Value, Is.False);
            Assert.That(scene.GizmoTarget.Value, Is.Null);
            Assert.That(scene.GizmoTargets.Value, Is.Null);
            Assert.That(scene.GizmoLight.Value, Is.Null);
            Assert.That(scene.GizmoMode.Value, Is.EqualTo(GizmoMode.None));
        });
    }
}
