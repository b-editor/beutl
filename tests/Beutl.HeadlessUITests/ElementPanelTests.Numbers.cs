using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.Testing.Headless;
using CornerRadius = Beutl.Media.CornerRadius;
using Point = Avalonia.Point;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

// Fields with several numbers: two follow each other, and three or four are a row of a table.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task Two_numbers_stand_under_those_above_them_and_end_where_every_value_does()
    {
        var shift = new ColorShift { RedOffset = { Value = new(-4, 0) }, GreenOffset = { Value = new(0, 1200) } };
        using Panel_ panel = await Panel_.OpenAsync(() => WithEffects(new RectShape(), shift));
        OpenHeadings(panel.View);
        await panel.RestAsync();
        double[] red = Ends(panel, panel.Field(shift.RedOffset));
        Assert.Multiple(() =>
        {
            Assert.That(red, Has.Length.EqualTo(2));
            Assert.That(Ends(panel, panel.Field(shift.GreenOffset)), Is.EqualTo(red));
            Assert.That(Ends(panel, panel.Field(shift.BlueOffset)), Is.EqualTo(red));
            Assert.That(
                red[1],
                Is.EqualTo(Ends(panel, panel.Field(((RectShape)panel.Object).Height)).Single()).Within(1)
            );
        });
    }

    [AvaloniaTest]
    public async Task Rows_of_three_numbers_make_a_table_that_has_its_letters_once()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new Scene3D());
        OpenHeadings(panel.View);
        await panel.RestAsync();
        Vector3Editor<float>[] rows =
        [
            .. panel.View.GetVisualDescendants().OfType<Vector3Editor<float>>().Where(row => row.IsEffectivelyVisible),
        ];
        Assert.That(rows, Has.Length.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(rows.Select(row => Ends(panel, row)), Is.All.EqualTo(Ends(panel, rows[0])));
            Assert.That(
                rows.Select(row => row.GetVisualDescendants().OfType<VectorLetters>().Single().Bounds.Height),
                Is.EqualTo(new[] { VectorLetters.LineHeight, 0, 0 })
            );
            Assert.That(
                rows.Skip(1).Zip(rows, (row, above) => Box(row).Top - Box(above).Bottom),
                Is.All.EqualTo(VectorFieldPanel.RowGap)
            );
        });

        Rect Box(Control row) => BoundsOf(panel, FieldBorder(row));
    }

    // Though it is mostly the same in every direction, as a size is.
    [AvaloniaTest]
    public async Task The_scale_of_an_object_in_space_is_a_row_of_the_table_of_its_position_and_its_rotation()
    {
        using PointerLockScope pointer = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        var cube = new Cube3D();
        using Panel_ panel = await Panel_.OpenAsync(() => new Scene3D { Objects = { cube } });
        Beutl.Controls.ControlConfiguration.SetConfiguration(panel.Window, TestShell.Configuration);
        panel.Window.Height = 3000;
        OpenHeadings(panel.View);
        await panel.RestAsync();
        Control position = Editor(panel.View, cube.Position);
        Control rotation = Editor(panel.View, cube.Rotation);
        Control scale = Editor(panel.View, cube.Scale);
        Assert.Multiple(() =>
        {
            Assert.That(Boxes(scale).Select(box => box.Text), Is.EqualTo(new[] { "1", "1", "1" }));
            Assert.That(Ends(panel, scale), Is.EqualTo(Ends(panel, position)).And.EqualTo(Ends(panel, rotation)));
            Assert.That(
                BoundsOf(panel, FieldBorder(scale)).Top - BoundsOf(panel, FieldBorder(rotation)).Bottom,
                Is.EqualTo(VectorFieldPanel.RowGap)
            );
        });

        Drag(panel, BoundsOf(panel, FieldBorder(scale)).Position + new Point(20, 16), new Vector(20, 0));
        Assert.That(
            cube.Scale.Value,
            Is.EqualTo(new System.Numerics.Vector3(cube.Scale.Value.X)).And.Not.EqualTo(System.Numerics.Vector3.One),
            "The name changes all of them alike."
        );
    }

    [AvaloniaTest]
    public async Task A_narrow_panel_has_the_name_above_four_numbers_and_their_marks_before_them()
    {
        using Panel_ panel = await Panel_.OpenAsync(() =>
            new RoundedRectShape { CornerRadius = { Value = new(25, 10, 5, 0) } }
        );
        panel.Window.Width = 264;
        HeadlessTestHelpers.Render(4);
        PropertyEditor field = panel.Field(((RoundedRectShape)panel.Object).CornerRadius);
        Rect box = BoundsOf(panel, FieldBorder(field));
        TextBlock name = field
            .GetVisualDescendants()
            .OfType<TextBlock>()
            .Single(text => text.Name == "PART_HeaderTextBlock");
        double[] marks = field
            .GetVisualDescendants()
            .OfType<VectorLetters>()
            .Select(letters => letters.Starts)
            .OfType<double[]>()
            .Single();
        TextPresenter[] numbers = [.. field.GetVisualDescendants().OfType<TextPresenter>()];
        Assert.Multiple(() =>
        {
            Assert.That(BoundsOf(panel, name).Center.Y, Is.LessThan(box.Top));
            Assert.That(field.IsNameCut, Is.False);
            Assert.That(marks, Has.None.NaN);
            Assert.That(marks, Is.Ordered.Ascending);
            Assert.That(
                marks.Zip(numbers, (mark, number) =>
                    box.Left + mark + 12 < BoundsOf(panel, number).Right - number.TextLayout.Width
                ),
                Is.All.True
            );
        });
    }

    [AvaloniaTest]
    public async Task A_drag_from_any_place_of_a_field_changes_a_number()
    {
        using PointerLockScope pointer = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        var shadow = new DropShadow { Position = { Value = new(0, 6) }, Sigma = { Value = new(8, 8) } };
        var shape = new RoundedRectShape { CornerRadius = { Value = new(25, 25, 0, 0) } };
        using Panel_ panel = await Panel_.OpenAsync(() => WithEffects(shape, shadow));
        Beutl.Controls.ControlConfiguration.SetConfiguration(panel.Window, TestShell.Configuration);
        OpenHeadings(panel.View);
        await panel.RestAsync();
        var dead = new List<string>();
        foreach (
            (IProperty property, Func<object> read) in new (IProperty, Func<object>)[]
            {
                (shadow.Position, () => shadow.Position.Value),
                (shadow.Sigma, () => shadow.Sigma.Value),
                (shape.CornerRadius, () => shape.CornerRadius.Value),
            }
        )
        {
            Rect box = BoundsOf(panel, FieldBorder(panel.Field(property)));
            // To the button at the end, which is for keyframes.
            for (double x = 2; x < box.Width - 34; x += 18)
            {
                foreach (double y in new[] { 2, box.Height - 3 })
                {
                    object before = read();
                    Drag(panel, box.Position + new Point(x, y), new Vector(15, 0));
                    if (read().Equals(before))
                        dead.Add($"{property.Name} at {x}, {y}");
                }
            }
        }

        Assert.That(dead, Is.Empty);
    }

    [AvaloniaTest]
    public async Task The_name_of_a_place_drags_it_in_two_dimensions_and_that_of_a_size_all_its_sides()
    {
        using PointerLockScope pointer = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        var shadow = new DropShadow { Position = { Value = new(0, 6) }, Sigma = { Value = new(8, 8) } };
        using Panel_ panel = await Panel_.OpenAsync(() => WithEffects(new RectShape(), shadow));
        Beutl.Controls.ControlConfiguration.SetConfiguration(panel.Window, TestShell.Configuration);
        OpenHeadings(panel.View);
        await panel.RestAsync();
        int steps = panel.History.UndoCount;

        Drag(
            panel,
            BoundsOf(panel, FieldBorder(panel.Field(shadow.Position))).Position + new Point(20, 16),
            new Vector(20, -10)
        );
        Drag(
            panel,
            BoundsOf(panel, FieldBorder(panel.Field(shadow.Sigma))).Position + new Point(20, 16),
            new Vector(20, -10)
        );
        Assert.Multiple(() =>
        {
            Assert.That(shadow.Position.Value, Is.EqualTo(new Graphics.Point(20, -4)));
            Assert.That(shadow.Sigma.Value, Is.EqualTo(new Graphics.Size(28, 28)));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 2));
        });
    }

    [AvaloniaTest]
    public async Task The_number_that_a_drag_would_change_lights_up_and_says_what_it_is()
    {
        var shadow = new DropShadow { Position = { Value = new(0, 6) } };
        using Panel_ panel = await Panel_.OpenAsync(() => WithEffects(new RectShape(), shadow));
        OpenHeadings(panel.View);
        await panel.RestAsync();
        var field = (VectorEditorBase)panel.Field(shadow.Position);
        Assert.That(Lights(), Is.EqualTo((0, (string?)null)));

        panel.Window.MouseMove(BoundsOf(panel, Boxes(field)[1]).Center);
        HeadlessTestHelpers.Render(2);
        Assert.That(Lights(), Is.EqualTo((1, "Y")));

        panel.Window.MouseMove(BoundsOf(panel, FieldBorder(field)).Position + new Point(20, 16));
        HeadlessTestHelpers.Render(2);
        Assert.That(Lights(), Is.EqualTo((2, "X Y")));

        (int, string?) Lights()
        {
            VectorFieldPanel inside = field.GetVisualDescendants().OfType<VectorFieldPanel>().Single();
            return (
                inside.GetVisualChildren().OfType<Border>().Count(light => light.IsVisible),
                inside
                    .GetVisualChildren()
                    .OfType<TextBlock>()
                    .SingleOrDefault(text => text.IsVisible && text.Text != VectorFieldPanel.Separator)
                    ?.Text
            );
        }
    }

    [AvaloniaTest]
    public async Task A_size_is_one_number_until_its_sides_differ_and_again_when_asked_for()
    {
        var shadow = new DropShadow { Sigma = { Value = new(8, 8) } };
        using Panel_ panel = await Panel_.OpenAsync(() => WithEffects(new RectShape(), shadow));
        OpenHeadings(panel.View);
        await panel.RestAsync();
        Assert.That(Boxes(panel.Field(shadow.Sigma)), Has.Length.EqualTo(1));

        panel.Type(shadow.Sigma, "8, 4");
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(shadow.Sigma.Value, Is.EqualTo(new Graphics.Size(8, 4)));
            Assert.That(Boxes(panel.Field(shadow.Sigma)).Select(box => box.Text), Is.EqualTo(new[] { "8", "4" }));
        });

        int steps = panel.History.UndoCount;
        ((IConfigureUniformEditor)panel.Editor(shadow.Sigma)).IsUniformEditorEnabled.Value = true;
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(shadow.Sigma.Value, Is.EqualTo(new Graphics.Size(8, 8)));
            Assert.That(Boxes(panel.Field(shadow.Sigma)), Has.Length.EqualTo(1));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
        });

        panel.History.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(shadow.Sigma.Value, Is.EqualTo(new Graphics.Size(8, 4)));
            Assert.That(Boxes(panel.Field(shadow.Sigma)), Has.Length.EqualTo(2));
        });
    }

    [AvaloniaTest]
    public async Task Only_the_numbers_that_differ_between_elements_are_mixed()
    {
        using Panel_ panel = await Panel_.OpenAsync(
            () => new RoundedRectShape { CornerRadius = { Value = new(25, 20, 0, 0) } },
            () => new RoundedRectShape { CornerRadius = { Value = new(25, 10, 0, 0) } }
        );
        IProperty<CornerRadius> radius = ((RoundedRectShape)panel.Object).CornerRadius;
        PropertyEditor field = panel.Field(radius);
        Assert.Multiple(() =>
        {
            Assert.That(Boxes(field).Select(box => box.Opacity), Is.EqualTo(new[] { 1, 0, 1, 1 }));
            Assert.That(
                field
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Count(text => text.IsVisible && text.Text == Strings.PropertyPanel_Mixed),
                Is.EqualTo(1)
            );
        });

        HeadlessTestHelpers.Click(Boxes(field)[1]);
        panel.Window.KeyTextInput("5");
        panel.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(
                panel.Elements.Select(element => ((RoundedRectShape)element.Objects[0]).CornerRadius.Value),
                Is.All.EqualTo(new CornerRadius(25, 5, 0, 0))
            );
            Assert.That(Boxes(field).Select(box => box.Opacity), Is.All.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Numbers_without_the_room_for_their_decimals_give_them_up_until_they_are_edited()
    {
        var shadow = new DropShadow { Position = { Value = new(-120.25f, 120.25f) } };
        using Panel_ panel = await Panel_.OpenAsync(() => WithEffects(new RectShape(), shadow));
        OpenHeadings(panel.View);
        await panel.RestAsync();
        PropertyEditor field = panel.Field(shadow.Position);
        Assert.Multiple(() =>
        {
            Assert.That(Boxes(field).Select(box => box.Text), Is.EqualTo(new[] { "-120", "120" }));
            Assert.That(field.IsNameCut, Is.False);
        });

        HeadlessTestHelpers.Click(Boxes(field)[1]);
        HeadlessTestHelpers.Render(2);
        Assert.That(Boxes(field)[1].Text, Is.EqualTo("120.25"));

        panel.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        // In half a row no longer.
        panel.Window.Width = 290;
        HeadlessTestHelpers.Render(4);
        Assert.Multiple(() =>
        {
            Assert.That(Boxes(field).Select(box => box.Text), Is.EqualTo(new[] { "-120.25", "120.25" }));
            Assert.That(shadow.Position.Value, Is.EqualTo(new Graphics.Point(-120.25f, 120.25f)));
        });
    }

    // Or the first number, and those of the rows around, would move to and fro in a drag of the second.
    [AvaloniaTest]
    public async Task A_number_keeps_its_room_while_it_changes_and_gives_it_back_later()
    {
        int settle = VectorFieldPanel.SettleMilliseconds;
        VectorFieldPanel.SettleMilliseconds = 60_000;
        try
        {
            var shift = new ColorShift();
            using Panel_ panel = await Panel_.OpenAsync(() => WithEffects(new RectShape(), shift));
            OpenHeadings(panel.View);
            await panel.RestAsync();
            double rest = FirstEnd(shift.RedOffset);

            double wide = After(12345);
            Assert.That(wide, Is.LessThan(rest));
            Assert.That(After(5), Is.EqualTo(wide));
            Assert.That(FirstEnd(shift.BlueOffset), Is.EqualTo(wide));

            VectorFieldPanel.SettleMilliseconds = 0;
            Assert.That(After(66), Is.EqualTo(rest));

            double After(int y)
            {
                shift.RedOffset.Value = new(0, y);
                HeadlessTestHelpers.Render(3);
                return FirstEnd(shift.RedOffset);
            }

            double FirstEnd(IProperty property) => Ends(panel, panel.Field(property))[0];
        }
        finally
        {
            VectorFieldPanel.SettleMilliseconds = settle;
        }
    }

    [AvaloniaTest]
    public async Task Enter_ends_the_edit_of_a_number_and_Tab_goes_on_to_the_next()
    {
        var shape = new RoundedRectShape { CornerRadius = { Value = new(25, 25, 0, 0) } };
        using Panel_ panel = await Panel_.OpenAsync(() => shape);
        TextBox[] boxes = Boxes(panel.Field(shape.CornerRadius));

        HeadlessTestHelpers.Click(boxes[0]);
        panel.Window.KeyTextInput("5");
        panel.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Assert.That(boxes.Select(box => box.IsKeyboardFocusWithin), Is.EqualTo(new[] { false, true, false, false }));

        panel.Window.KeyTextInput("6");
        panel.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.Multiple(() =>
        {
            Assert.That(boxes.Select(box => box.IsKeyboardFocusWithin), Is.All.False);
            Assert.That(shape.CornerRadius.Value, Is.EqualTo(new CornerRadius(5, 6, 0, 0)));
            Assert.That(panel.History.HasPendingOperations, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task The_first_and_the_last_value_of_a_movement_share_a_row_unless_they_are_a_table()
    {
        var shadow = new DropShadow();
        var shape = new RoundedRectShape();
        using Panel_ panel = await Panel_.OpenAsync(() => WithEffects(shape, shadow));
        OpenHeadings(panel.View);
        Animate(shadow.Position, (0, new Graphics.Point(0, 6)), (1, new Graphics.Point(40, 30)));
        Animate(shape.CornerRadius, (0, new CornerRadius(5, 5, 0, 0)), (1, new CornerRadius(25, 25, 0, 0)));

        var tops = new List<(PropertyEditor Field, double Top)>();
        PropertyEditor[] position = Fields(shadow.Position);
        PropertyEditor[] radius = Fields(shape.CornerRadius);
        Assert.Multiple(() =>
        {
            Assert.That(position[1].Bounds.Width, Is.EqualTo(position[0].Bounds.Width));
            Assert.That(position.Select(Top), Is.All.EqualTo(Top(position[0])));
            Assert.That(
                position
                    .SelectMany(field => field.GetVisualDescendants().OfType<PropertyEditorMenu>())
                    .Select(menu => menu.Bounds.Width),
                Is.All.Zero,
                "A value at a keyframe has no keyframes."
            );
            Assert.That(
                radius[1].Bounds.Width,
                Is.EqualTo(radius[0].Bounds.Width).And.GreaterThan(position[0].Bounds.Width * 2)
            );
            Assert.That(Top(radius[1]), Is.GreaterThan(Top(radius[0])));
            Assert.That(
                radius.Select(field => field.GetVisualDescendants().OfType<VectorLetters>().First().Bounds.Height),
                Is.EqualTo(new[] { VectorLetters.LineHeight, 0 })
            );
        });

        PropertyEditor[] Fields(IProperty property)
        {
            using var movement = new MovementViewModel(panel.Editor(property));
            var window = new Window { Content = new MovementView { DataContext = movement } };
            window.Show();
            HeadlessTestHelpers.Render(4);
            PropertyEditor[] fields = [.. window.GetVisualDescendants().OfType<PropertyEditor>()];
            tops.AddRange(fields.Select(field => (field, field.TranslatePoint(default, window)!.Value.Y)));
            window.Close();
            return fields;
        }

        double Top(PropertyEditor field) => tops.Single(top => top.Field == field).Top;
    }

    // Its number stands where other fields have their name, and drags it.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_pin_that_moves_has_the_button_that_changes_how(bool isLinked)
    {
        var pin = new PuppetPin();
        var shadow = new DropShadow();
        Animate(
            isLinked ? shadow.Position : pin.Position,
            (0, new Graphics.Point(0.1f, 0.2f)),
            (1, new Graphics.Point(0.55f, 0.75f))
        );
        using Panel_ panel = await Panel_.OpenAsync(() =>
            WithEffects(new RectShape(), new Puppet { Pins = { pin, new PuppetPin() } }, shadow)
        );
        if (isLinked)
            pin.Position.Expression = new ReferenceExpression<Graphics.Point>(
                shadow.Id.Value,
                nameof(DropShadow.Position)
            );
        OpenHeadings(panel.View);
        await panel.RestAsync();
        VectorEditorBase[] pins =
        [
            .. panel
                .View.GetVisualDescendants()
                .OfType<VectorEditorBase>()
                .Where(editor => editor.IsEffectivelyVisible && editor.Classes.Contains("numbered-list-item")),
        ];
        Assert.That(
            pins.Select(row => row.GetVisualDescendants().OfType<MovementButton>().Single().IsVisible),
            Is.EqualTo(new[] { true, false })
        );
        VectorEditorBase field = pins[0];
        MovementButton button = field.GetVisualDescendants().OfType<MovementButton>().Single();
        TextBlock number = field.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "NumberText");
        Assert.Multiple(() =>
        {
            Assert.That(field.GetVisualDescendants().OfType<PropertyEditorMenu>().Single().IsField, Is.True);
            Assert.That(BoundsOf(panel, button).Left, Is.GreaterThanOrEqualTo(BoundsOf(panel, number).Right));
            Assert.That(BoundsOf(panel, button).Right, Is.LessThan(BoundsOf(panel, Boxes(field)[0]).Right));
            Assert.That(
                field.InputHitTest(number.TranslatePoint(new Point(2, 8), field)!.Value),
                Is.SameAs(field.ReorderHandle)
            );
        });
    }

    private static T WithEffects<T>(T shape, params FilterEffect[] effects)
        where T : Shape
    {
        var group = new FilterEffectGroup();
        group.Children.AddRange(effects);
        shape.FilterEffect.Value = group;
        return shape;
    }

    private static Control FieldBorder(Control field) =>
        field.GetVisualDescendants().OfType<Border>().First(border => border.Name == "FieldBorder");

    private static TextBox[] Boxes(Control field) => [.. field.GetVisualDescendants().OfType<TextBox>()];

    private static Rect BoundsOf(Panel_ panel, Control control) =>
        new(control.TranslatePoint(default, panel.View)!.Value, control.Bounds.Size);

    // Where the numbers of a field end.
    private static double[] Ends(Panel_ panel, Control field) =>
        [
            .. field
                .GetVisualDescendants()
                .OfType<TextPresenter>()
                .Select(number => Math.Round(BoundsOf(panel, number).Right)),
        ];

    private static void Drag(Panel_ panel, Point from, Vector by)
    {
        panel.Window.MouseMove(from);
        panel.Window.MouseDown(from, MouseButton.Left);
        for (int i = 1; i <= 5; i++)
            panel.Window.MouseMove(from + by * i / 5, RawInputModifiers.LeftMouseButton);
        panel.Window.MouseUp(from + by, MouseButton.Left);
        HeadlessTestHelpers.Render(2);
    }
}
