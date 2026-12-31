using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.Media.Mattes;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

// Correcting the removal of a background with the brush of the preview. The model keeps the left half of the picture.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task What_the_brush_paints_is_kept_or_removed_and_each_stroke_is_one_step()
    {
        using var theme = new DarkBorderTheme();
        using var picking = await Picking.OpenAsync();
        await StartBrushAsync(picking);
        CutoutBrushSession session = picking.Editor.Player.CutoutBrush.Value!;
        await picking.UntilAsync(() => session.Settled.IsCompleted && Session(picking.Panel).IsSettled);
        picking.Hover(s_box.X, s_box.Y);
        picking.Capture("brush-before");

        picking.Drag((0.7f, 0.45f), (0.8f, 0.55f), lifts: false);
        picking.Capture("brush-painting");
        Assert.That(picking.Effect.Strokes.Value, Is.Empty, "not before the brush is lifted");
        picking.Drag((0.7f, 0.45f), (0.8f, 0.55f));
        // Alt turns the brush round, and the switch does so for good.
        picking.Drag(s_disc, (0.27f, 0.5f), RawInputModifiers.Alt);
        await picking.UntilAsync(() => Session(picking.Panel).IsSettled && session.Progress == null && session.Settled.IsCompleted);
        picking.Capture("brush-after");

        BackgroundRemovalStroke[] strokes = [.. picking.Effect.Strokes.Value];
        Assert.Multiple(() =>
        {
            Assert.That(strokes.Select(stroke => (stroke.Keeps, stroke.Reach, stroke.Frame)),
                Is.EqualTo(new[] { (true, 25, 0), (false, 0, 0) }), "what is missing is followed, and what is too much is not");
            Assert.That(strokes[0].Points[0].X, Is.EqualTo(0.7).Within(0.01));
            Assert.That(strokes[0].Points[^1].Y, Is.EqualTo(0.55).Within(0.01));
            Assert.That(strokes[0].RadiusX * 640, Is.EqualTo(strokes[0].RadiusY * 360).Within(0.1), "a circle on the picture");
        });

        picking.Key(Key.Enter, PhysicalKey.Enter);
        await CaptureAsync(picking.Panel, "brush-panel");
        Assert.Multiple(() =>
        {
            Assert.That(picking.Editor.Player.CutoutBrush.Value, Is.Null);
            Assert.That(Model(picking.Panel).BrushPlaces.Value, Is.EqualTo("2か所"));
        });

        picking.Editor.HistoryManager.Undo();
        Assert.That(picking.Effect.Strokes.Value, Has.Count.EqualTo(1));
        ElementPanelTests.Click(picking.Panel, "clearBrushButton");
        Assert.Multiple(() =>
        {
            Assert.That(picking.Effect.Strokes.Value, Is.Empty);
            Assert.That(View(picking.Panel).GetVisualDescendants().OfType<Border>().Single(row => row.Name == "brushFixes").IsVisible, Is.False);
        });
        picking.Editor.HistoryManager.Undo();
        Assert.That(picking.Effect.Strokes.Value, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task Escape_drops_the_stroke_that_is_painted_and_then_takes_back_those_of_this_painting()
    {
        using var picking = await Picking.OpenAsync();
        await StartBrushAsync(picking);
        picking.Drag(s_box, (0.8f, 0.5f));
        picking.Key(Key.Enter, PhysicalKey.Enter);
        await StartBrushAsync(picking);
        picking.Drag(s_disc, (0.3f, 0.5f));
        picking.Drag(s_disc, (0.3f, 0.6f), lifts: false);

        picking.Key(Key.Escape, PhysicalKey.Escape);
        picking.Lift((0.3f, 0.6f));
        Assert.Multiple(() =>
        {
            Assert.That(picking.Editor.Player.CutoutBrush.Value, Is.Not.Null);
            Assert.That(picking.Effect.Strokes.Value, Has.Count.EqualTo(2));
        });
        picking.Press(picking.Find<Button>("brushUndoButton"));
        Assert.That(picking.Effect.Strokes.Value, Has.Count.EqualTo(1));
        picking.Drag(s_disc, (0.3f, 0.5f));
        picking.Key(Key.Escape, PhysicalKey.Escape);

        Assert.Multiple(() =>
        {
            Assert.That(picking.Editor.Player.CutoutBrush.Value, Is.Null);
            Assert.That(picking.Effect.Strokes.Value, Has.Count.EqualTo(1), "what was painted before this stays");
        });

        // Enter keeps the stroke that is still being painted, and what the panel took back does not return with Escape.
        await StartBrushAsync(picking);
        picking.Drag(s_disc, (0.3f, 0.5f), lifts: false);
        picking.Key(Key.Enter, PhysicalKey.Enter);
        picking.Lift((0.3f, 0.5f));
        Assert.That(picking.Effect.Strokes.Value, Has.Count.EqualTo(2));
        await StartBrushAsync(picking);
        picking.Drag(s_disc, (0.3f, 0.6f));
        Model(picking.Panel).ClearBrushFixes();
        picking.Editor.Player.CancelBrush();
        Assert.That(picking.Effect.Strokes.Value, Is.Empty);
    }

    [AvaloniaTest]
    public async Task The_bar_has_a_reach_for_each_kind_and_the_brush_turns_round_where_the_effect_does()
    {
        using var picking = await Picking.OpenAsync();
        picking.Effect.Invert.Value = true;
        await StartBrushAsync(picking);
        var reach = picking.Find<ComboBox>("brushReach");
        var kind = picking.Find<TabStrip>("brushKind");
        Assert.That(reach.SelectedIndex, Is.EqualTo(1));

        picking.Press(picking.Find<TabStripItem>("brushRemoves"));
        Assert.That(kind.SelectedIndex, Is.EqualTo(1));
        Assert.That(reach.SelectedIndex, Is.Zero);
        reach.SelectedIndex = 2;
        double size = picking.Find<Slider>("brushSize").Value;
        picking.Key(Key.OemCloseBrackets, PhysicalKey.BracketRight);
        picking.Drag(s_box, (0.8f, 0.5f));

        BackgroundRemovalStroke stroke = picking.Effect.Strokes.Value.Single();
        Assert.Multiple(() =>
        {
            Assert.That(picking.Find<Slider>("brushSize").Value, Is.GreaterThan(size));
            Assert.That(stroke.Reach, Is.EqualTo(BackgroundRemovalStroke.WholeVideo));
            // An inverted effect removes what the matte keeps.
            Assert.That(stroke.Keeps, Is.True);
        });
        kind.SelectedIndex = 0;
        Assert.That(reach.SelectedIndex, Is.EqualTo(1), "that of the other kind is as it was");
    }

    [AvaloniaTest]
    public async Task Picking_subjects_and_the_brush_end_each_other()
    {
        using var picking = await Picking.OpenAsync();
        await StartBrushAsync(picking);
        picking.Drag(s_box, (0.8f, 0.5f));

        await picking.PressSwitchAsync(BackgroundRemovalSubjects.Picked);
        await picking.ShownAsync();
        Assert.That(picking.Editor.Player.CutoutBrush.Value, Is.Null);
        await StartBrushAsync(picking);
        Assert.Multiple(() =>
        {
            Assert.That(picking.Editor.Player.SubjectPicking.Value, Is.Null);
            Assert.That(picking.Effect.Strokes.Value, Has.Count.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Locking_the_element_ends_the_painting_and_a_locked_one_starts_none()
    {
        using var picking = await Picking.OpenAsync();
        await StartBrushAsync(picking);
        picking.Drag(s_box, (0.8f, 0.5f), lifts: false);

        picking.Panel.Element.IsLocked.Value = true;
        HeadlessTestHelpers.Render();
        picking.Lift((0.8f, 0.5f));
        Assert.Multiple(() =>
        {
            Assert.That(picking.Editor.Player.CutoutBrush.Value, Is.Null);
            Assert.That(picking.Effect.Strokes.Value, Is.Empty);
        });

        picking.Editor.Player.StartBrush(picking.Effect);
        Assert.That(picking.Editor.Player.CutoutBrush.Value, Is.Null);
    }

    [AvaloniaTest, SetCulture("de-DE"), SetUICulture("de-DE")]
    public async Task The_bar_of_the_brush_fits_a_narrow_preview()
    {
        using var theme = new DarkBorderTheme();
        using var picking = await Picking.OpenAsync(width: 340);
        await StartBrushAsync(picking);
        HeadlessTestHelpers.Render(30);
        picking.Capture("brush-narrow");

        var bar = picking.Find<Border>("cutoutBrushBar");
        Avalonia.Rect Within(Control control) => new(
            Avalonia.VisualExtensions.TranslatePoint(control, default, picking.Viewport)!.Value, control.Bounds.Size);
        Avalonia.Rect area = Within(bar);
        Assert.Multiple(() =>
        {
            Assert.That(area.Left, Is.GreaterThanOrEqualTo(0));
            Assert.That(area.Right, Is.LessThanOrEqualTo(picking.Viewport.Bounds.Width));
            foreach (string name in new[] { "brushKind", "brushSize", "brushReach", "brushUndoButton", "brushCancelButton", "brushDoneButton" })
                Assert.That(area.Inflate(0.5).Contains(Within(picking.Find<Control>(name))), Is.True, name);
        });
    }

    private static async Task StartBrushAsync(Picking picking)
    {
        await picking.AnalysedAsync();
        ElementPanelTests.Click(picking.Panel, "brushButton");
        await picking.UntilAsync(() => picking.Find<CutoutBrushOverlay>("cutoutBrushOverlay").Scene != null
            && picking.Editor.Player.CutoutBrush.Value is { Settled.IsCompleted: true });
        // Until the bar has come in.
        HeadlessTestHelpers.Render(20);
    }
}
