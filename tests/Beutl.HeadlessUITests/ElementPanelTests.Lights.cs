using System.Numerics;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ArrangedProperties.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Language;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using AvaPoint = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// A light and a camera begin with what is used most, and have the numbers of the calculation under Details.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task A_light_points_where_its_two_angles_say()
    {
        using var pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        using Panel_ panel = await Panel_.OpenAsync(() => new DirectionalLight3D());
        Beutl.Controls.ControlConfiguration.SetConfiguration(panel.Window, TestShell.Configuration);
        var light = (DirectionalLight3D)panel.Object;
        Assert.That(ShownFields(panel), Is.EqualTo(new[]
        {
            GraphicsStrings.Direction_Horizontal, GraphicsStrings.Direction_Vertical, GraphicsStrings.Color, GraphicsStrings.Light3D_Intensity,
            GraphicsStrings.Light3D_CastsShadow,
        }));

        panel.Type(NamedField(panel, GraphicsStrings.Direction_Vertical), "90");
        Assert.That(light.Direction.Value.Y / light.Direction.Value.Length(), Is.EqualTo(1).Within(1e-5), "Straight down.");
        panel.Type(NamedField(panel, GraphicsStrings.Direction_Horizontal), "-90");
        panel.Type(NamedField(panel, GraphicsStrings.Direction_Vertical), "0");
        Assert.Multiple(() =>
        {
            Assert.That(Vector3.Distance(Vector3.Normalize(light.Direction.Value), -Vector3.UnitX), Is.LessThan(1e-4), "To the left, as the angle around the axis is kept.");
            Assert.That(light.Direction.Value.Length(), Is.EqualTo(1.5f).Within(1e-3));
        });

        for (int i = 0; i < 3; i++) panel.History.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.That(light.Direction.Value, Is.EqualTo(new Vector3(0.5f, 1, 1)), "The same numbers as before.");

        PropertyEditor field = NamedField(panel, GraphicsStrings.Direction_Horizontal);
        AvaPoint press = HeadlessTestHelpers.Center(field, panel.Window);
        panel.Window.MouseDown(press, MouseButton.Left);
        panel.Window.MouseMove(press + new AvaPoint(4, 0), RawInputModifiers.LeftMouseButton);
        panel.Window.MouseMove(press + new AvaPoint(54, 0), RawInputModifiers.LeftMouseButton);
        panel.Window.MouseUp(press + new AvaPoint(54, 0), MouseButton.Left);
        HeadlessTestHelpers.Render(3);
        Assert.That(light.Direction.Value.Z, Is.Not.EqualTo(1f));
        panel.History.Undo();
        Assert.That(light.Direction.Value, Is.EqualTo(new Vector3(0.5f, 1, 1)));
    }

    [AvaloniaTest]
    public async Task An_angle_leaves_the_other_one_of_each_element_and_of_what_is_under_an_expression()
    {
        DirectionalLight3D[] lights = [new() { Direction = { Value = Vector3.UnitZ } }, new() { Direction = { Value = new Vector3(0, 2, 2) } }];
        using (Panel_ several = await Panel_.OpenAsync([.. lights.Select(light => (Func<EngineObject>)(() => light))]))
        {
            several.Type(NamedField(several, GraphicsStrings.Direction_Horizontal), "90");
            Assert.Multiple(() =>
            {
                Assert.That(Vector3.Distance(lights[0].Direction.Value, Vector3.UnitX), Is.LessThan(1e-4));
                Assert.That(Vector3.Distance(lights[1].Direction.Value, new Vector3(2, 2, 0)), Is.LessThan(1e-3), "Still down by 45 degrees, and as long.");
            });
        }

        var moving = new DirectionalLight3D { Direction = { Value = new Vector3(0, 2, 2), Expression = new StringExpression<Vector3>("new Vector3(0, 0, 1)") } };
        using Panel_ panel = await Panel_.OpenAsync(() => moving);
        panel.Type(NamedField(panel, GraphicsStrings.Direction_Horizontal), "90");
        Assert.That(Vector3.Distance(moving.Direction.Value, new Vector3(2, 2, 0)), Is.LessThan(1e-3));
    }

    [AvaloniaTest]
    public async Task A_reset_and_a_keyframe_are_about_the_one_angle()
    {
        var light = new DirectionalLight3D { Direction = { Value = new Vector3(2, 0, 0) } };
        using (Panel_ panel = await Panel_.OpenAsync(() => light))
        {
            ((PropertyEditorViewModel)NamedField(panel, GraphicsStrings.Direction_Vertical).DataContext!).Reset();
            (float horizontal, float vertical) = DirectionAngleEditorViewModel.ToAngles(light.Direction.Value);
            Assert.Multiple(() =>
            {
                Assert.That(horizontal, Is.EqualTo(90).Within(1e-3));
                Assert.That(vertical, Is.EqualTo(DirectionAngleEditorViewModel.ToAngles(new Vector3(0.5f, 1, 1)).Vertical).Within(1e-3));
                Assert.That(light.Direction.Value.Length(), Is.EqualTo(2).Within(1e-3));
            });
        }

        var turning = new DirectionalLight3D();
        ((IAnimatablePropertyAdapter<Vector3>)PropertyAdapterFactory.CreateAdapter(turning.Direction, turning)).Animation = new KeyFrameAnimation<Vector3>
        {
            KeyFrames =
            {
                new KeyFrame<Vector3> { Value = { Value = Vector3.UnitX } },
                new KeyFrame<Vector3> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = Vector3.UnitZ } },
            },
        };
        using Panel_ moving = await Panel_.OpenAsync(() => turning);
        using var movement = new MovementViewModel((PropertyEditorViewModel)NamedField(moving, GraphicsStrings.Direction_Horizontal).DataContext!);
        float start = 0;
        using IDisposable shown = ((DirectionAngleEditorViewModel)movement.Start.Value!).EditValue.Subscribe(angle => start = angle);
        Assert.That(start, Is.EqualTo(90).Within(1e-3));

        string[] fields = ShownFields(moving);
        ComponentAnimations.Separate(turning.Direction);
        HeadlessTestHelpers.Render(3);
        Assert.That(ShownFields(moving), Is.EqualTo(fields), "Two angles also while the graph editor has the numbers apart.");
        moving.Type(NamedField(moving, GraphicsStrings.Direction_Horizontal), "0");
        Assert.That(Vector3.Distance((Vector3)AnimationOperations.GetEditingValue(turning.Direction.GetPropertyAnimation()!, MediaTime.Zero, null)!, Vector3.UnitZ), Is.LessThan(1e-3));
    }

    [AvaloniaTest]
    public async Task The_numbers_of_a_light_are_under_details_which_are_open_once_one_of_them_was_changed()
    {
        string[] numbers = [GraphicsStrings.PointLight3D_ConstantAttenuation, GraphicsStrings.PointLight3D_LinearAttenuation, GraphicsStrings.PointLight3D_QuadraticAttenuation];
        using (Panel_ plain = await Panel_.OpenAsync(() => new PointLight3D()))
        {
            Assert.That(ShownFields(plain), Has.None.AnyOf(numbers));
            ArrangedPropertiesEditor editor = plain.View.GetVisualDescendants().OfType<ArrangedPropertiesEditor>().Single();
            HeadlessTestHelpers.Click(editor.GetVisualDescendants().OfType<ToggleButton>().Single(toggle => toggle.Name == "detailsToggle"), ticks: 3);
            Assert.That(ShownFields(plain), Is.SupersetOf(numbers));
            Assert.That(((NumberEditor<float>)NamedField(plain, numbers[2])).Text, Is.EqualTo("0.0000032"));
        }

        using Panel_ changed = await Panel_.OpenAsync(() => new PointLight3D { LinearAttenuation = { Value = 0.01f } });
        Assert.That(ShownFields(changed), Is.SupersetOf(numbers));
    }

    [AvaloniaTest]
    public async Task A_camera_leans_by_an_angle_and_has_the_old_numbers_only_where_they_were_used()
    {
        using (Panel_ plain = await OpenCameraAsync(new PerspectiveCamera { NearPlane = { Value = 2 } }))
            Assert.That(ShownFields(plain), Has.Member(GraphicsStrings.Camera3D_Roll).And.Member(GraphicsStrings.Camera3D_NearPlane).And.No.Member(GraphicsStrings.Camera3D_Up));

        using (Panel_ old = await OpenCameraAsync(new PerspectiveCamera { Up = { Value = Vector3.UnitX } }))
            Assert.That(ShownFields(old), Has.Member(GraphicsStrings.Camera3D_Up));

        using Panel_ several = await OpenCameraAsync(new PerspectiveCamera(), new PerspectiveCamera { Up = { Value = Vector3.UnitX } });
        Assert.That(ShownFields(several), Has.Member(GraphicsStrings.Camera3D_Up), "Another of the selected ones has it.");
    }

    private static async Task<Panel_> OpenCameraAsync(params Camera3D[] cameras)
    {
        Panel_ panel = await Panel_.OpenAsync([.. cameras.Select(camera => (Func<EngineObject>)(() => new Scene3D { Camera = { Value = camera } }))]);
        panel.Window.Height = 2400;
        foreach (ToggleButton toggle in panel.View.GetVisualDescendants().OfType<ToggleButton>().Where(toggle => toggle.Name == "expandToggle").ToArray())
            toggle.IsChecked = true;
        HeadlessTestHelpers.Render(5);
        return panel;
    }

    private static PropertyEditor NamedField(Panel_ panel, string name)
        => panel.View.GetVisualDescendants().OfType<PropertyEditor>().Single(field => field.IsEffectivelyVisible && field.FieldName == name);

    // The names of the fields of the object itself that show, in their order.
    private static string[] ShownFields(Panel_ panel)
        =>
        [
            .. panel.View.GetVisualDescendants().OfType<ArrangedPropertiesEditor>().Single().GetVisualDescendants().OfType<PropertyEditor>()
                .Where(field => field.IsEffectivelyVisible && field.FieldName is not null).Select(field => field.FieldName!),
        ];
}
